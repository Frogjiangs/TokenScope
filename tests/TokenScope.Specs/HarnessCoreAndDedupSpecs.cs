using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Storage;

public static partial class HarnessCoreAndDedupSpecs
{
    public static async Task RunAllAsync()
    {
        OrthogonalModelAndTokenBreakdownAlignment();
        await V12LegacyDatabaseZeroBreakingUpgradeAsync();
        await Level1ResponseDedupAndConflictArbitrationAsync();
        await Level2WrapperAttributionConservationAndLineageAsync();
        await Level3CliPlusOtlpAntiDoubleCountAndTraceSpanDedupAsync();
        await UsageStoreRegressionAsync();
        DedupBoundaryRobustnessChecks();
        await ExplainQueryPlanZeroFullTableScanAsync();
    }

    private static void OrthogonalModelAndTokenBreakdownAlignment()
    {
        // 1) Orthogonal normalization across BillingProviderIds and HarnessIds.
        Expect(
            BillingProviderIds.Normalize("aws.bedrock") == BillingProviderIds.AwsBedrock
            && BillingProviderIds.Normalize("gcp.gemini") == BillingProviderIds.Google
            && BillingProviderIds.Normalize("gcp.vertex_ai") == BillingProviderIds.GcpVertex
            && BillingProviderIds.Normalize("az.ai.inference") == BillingProviderIds.AzureOpenAi
            && BillingProviderIds.Normalize("openrouter") == BillingProviderIds.OpenRouter
            && BillingProviderIds.Resolve(null, "deepseek-reasoner") == BillingProviderIds.DeepSeek
            && BillingProviderIds.Resolve("anthropic", "deepseek-chat") == BillingProviderIds.Anthropic,
            "BillingProviderIds normalization/resolution did not preserve orthogonality.");

        Expect(
            HarnessIds.FromOtlpService("my-custom-agent") == "otlp:my_custom_agent"
            && HarnessIds.FromOtlpService("ignored", "claude-code") == HarnessIds.ClaudeCode
            && HarnessIds.FromOtlpService("gemini-cli") == HarnessIds.GeminiCli
            && HarnessIds.FromCodexOriginator("Codex Desktop") == HarnessIds.CodexDesktop
            && HarnessIds.FromCodexOriginator("codex_vscode") == HarnessIds.CodexIde
            && HarnessIds.FromCodexOriginator("codex_cli_rs") == HarnessIds.CodexCli
            && HarnessIds.FromClaudeEntrypoint("claude-desktop") == HarnessIds.ClaudeDesktop
            && HarnessIds.FromClaudeEntrypoint("cli") == HarnessIds.ClaudeCode,
            "HarnessIds normalization did not map OTLP services, Codex originators, or Claude entrypoints.");

        // 2) 5-tuple disaggregated token breakdown aligned bit-for-bit with r47 UnifiedCall.
        var fromCodex = HarnessTokenBreakdown.FromInclusiveInputUsage(
            totalInputIncludingCache: 1_000,
            cachedInputTokens: 600,
            cacheWrite5mTokens: 100,
            cacheWrite1hTokens: 50,
            outputTokens: 300,
            reasoningOutputTokens: 120);
        var fromClaude = HarnessTokenBreakdown.FromDisaggregatedUsage(
            freshInputTokens: 250,
            cachedInputTokens: 600,
            cacheWrite5mTokens: 100,
            cacheWrite1hTokens: 50,
            outputTokens: 300,
            reasoningOutputTokens: 120);
        Expect(
            fromCodex == fromClaude
            && fromCodex.FreshInputTokens == 250
            && fromCodex.CacheWriteTotalTokens == 150
            && fromCodex.TotalTokens == 1_300,
            "5-tuple token breakdown did not align inclusive/disaggregated usage or double-counted reasoning tokens.");

        // 3) Non-subscription API calls must never attach a QuotaPoolRef, and T4 estimates must never be Exact.
        var deepSeekViaClaude = CrossHarnessDeduplicator.NormalizeEvent(new HarnessUsageEvent
        {
            EventKey = "norm-ds-claude",
            HarnessId = HarnessIds.ClaudeCode,
            HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
            BillingProviderId = BillingProviderIds.DeepSeek,
            BillingMode = BillingMode.ApiMetered,
            QuotaPoolRef = new QuotaPoolRef(BillingProviderIds.Anthropic, "acct-hash", "max", "5h"),
            SessionId = "s-ds-1",
            ObservedAt = DateTimeOffset.Parse("2026-12-20T10:00:00Z", CultureInfo.InvariantCulture),
            ModelRaw = "deepseek-reasoner",
            FreshInputTokens = 400,
            OutputTokens = 100
        });
        Expect(
            deepSeekViaClaude.QuotaPoolRef is null
            && deepSeekViaClaude.BillingProviderId == BillingProviderIds.DeepSeek
            && deepSeekViaClaude.HarnessId == HarnessIds.ClaudeCode,
            "API-metered DeepSeek call under Claude Code leaked a subscription QuotaPoolRef.");

        var aiderFallback = CrossHarnessDeduplicator.NormalizeEvent(new HarnessUsageEvent
        {
            EventKey = "norm-aider-t4",
            HarnessId = HarnessIds.Aider,
            HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
            BillingProviderId = BillingProviderIds.OpenAi,
            SessionId = "s-aider-1",
            ObservedAt = DateTimeOffset.Parse("2026-12-20T10:00:00Z", CultureInfo.InvariantCulture),
            FreshInputTokens = 1_000,
            OutputTokens = 200,
            Exactness = HarnessExactness.Exact
        });
        Expect(
            aiderFallback.Exactness == HarnessExactness.Estimated,
            "Tier 4 fallback event was allowed to remain Exact.");

        // 4) Optional Source Doctor classification defaults.
        Expect(
            HarnessRegistryDefaults.IsOptionalSourceId("harness:cursor")
            && HarnessRegistryDefaults.IsOptionalSourceId("otel:my_agent")
            && !HarnessRegistryDefaults.IsOptionalSourceId("codex-local")
            && HarnessRegistryDefaults.IsNeutralOptionalInstallState(HarnessInstallState.NotInstalled)
            && HarnessRegistryDefaults.IsNeutralOptionalInstallState(HarnessInstallState.InstalledIdle),
            "HarnessRegistryDefaults optional Source Doctor helpers disagreed with r48 contract.");
    }

    private static async Task V12LegacyDatabaseZeroBreakingUpgradeAsync()
    {
        var root = CreateRoot("tokenscope-r48-v12-upgrade");
        try
        {
            var dbPath = Path.Combine(root, "tokenscope.db");

            // Initialize a canonical v12 database and seed pre-existing Codex ledger rows.
            var repo = new TelemetryRepository(dbPath);
            await repo.InitializeAsync(runAccountingQualityDiagnostic: false);
            var seededAt = DateTimeOffset.Parse("2026-12-20T09:00:00Z", CultureInfo.InvariantCulture);
            const string legacySession = "10000000-0000-0000-0000-000000000001";
            await repo.UpsertSessionAsync(new SessionSnapshot
            {
                Provider = "codex",
                SessionId = legacySession,
                SourcePath = Path.Combine(root, "legacy-rollout.jsonl"),
                LastEventAt = seededAt,
                TotalUsage = new TokenUsage(300, 100, 0, 100, 20, 500),
                LastUsage = new TokenUsage(300, 100, 0, 100, 20, 500),
                Coverage = "full_history",
                Provenance = ProvenanceGrade.LocalExact
            });
            await repo.InsertTokenSampleAsync(new TokenSample(
                "legacy-v12-sample-1",
                "codex",
                legacySession,
                seededAt,
                new TokenUsage(300, 100, 0, 100, 20, 500),
                new TokenUsage(300, 100, 0, 100, 20, 500),
                IsBaseline: false,
                ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = "legacy-v12-logical-1",
                TokenOrdinal = 1,
                SemanticFingerprint = new string('b', 64)
            });

            Expect(await ScalarLongAsync(dbPath, "PRAGMA user_version;") == 12,
                "Baseline TelemetryRepository did not initialize at user_version 12.");

            // Apply r48 sidecar DDL idempotently on the live v12 database.
            var store = new HarnessUsageStore(dbPath);
            await store.EnsureSchemaAsync();
            var schemaVersionAfterFirst = await ScalarLongAsync(dbPath, "PRAGMA schema_version;");
            await store.EnsureSchemaAsync();

            // Second independent instance should also be a pure idempotent no-op on schema_version and user_version.
            var store2 = new HarnessUsageStore(dbPath);
            await store2.EnsureSchemaAsync();
            var schemaVersionAfterSecond = await ScalarLongAsync(dbPath, "PRAGMA schema_version;");

            Expect(await ScalarLongAsync(dbPath, "PRAGMA user_version;") == 12,
                "HarnessUsageStore modified PRAGMA user_version on a v12 database.");
            Expect(schemaVersionAfterFirst == schemaVersionAfterSecond,
                "Repeated HarnessUsageStore.EnsureSchemaAsync mutated SQLite schema_version.");

            // Persist registry, events, and checkpoints into sidecar tables.
            await store.UpsertRegistryEntryAsync(new HarnessRegistryEntry(
                HarnessId: HarnessIds.GeminiCli,
                InstanceSlot: "windows",
                DisplayName: "Gemini CLI",
                SourceTier: HarnessSourceTier.NativeResponseLedger,
                DiscoveryKind: HarnessDiscoveryKind.LocalProbe,
                InstallState: HarnessInstallState.Active,
                PlatformEnv: HarnessPlatformEnvs.Windows,
                WslDistro: null,
                RootLocatorHash: HarnessFingerprints.HashLocator("synthetic:gemini"),
                LastProbeAt: seededAt,
                LastActivityAt: seededAt));

            var writeResult = await store.UpsertUsageEventsAsync(
            [
                new HarnessUsageEvent
                {
                    EventKey = "gemini-ev-1",
                    HarnessId = HarnessIds.GeminiCli,
                    HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                    BillingProviderId = BillingProviderIds.Google,
                    BillingMode = BillingMode.FreeTier,
                    SessionId = "gem-sess-1",
                    ResponseId = "gem_resp_001",
                    ObservedAt = seededAt.AddMinutes(5),
                    ModelRaw = "gemini-2.5-pro",
                    FreshInputTokens = 1_200,
                    CachedInputTokens = 300,
                    OutputTokens = 400,
                    ReasoningOutputTokens = 150,
                    SourcePosition = "msg:1"
                }
            ]);
            Expect(writeResult.InsertedCount == 1 && writeResult.ActiveCount == 1,
                "Sidecar insert into v12 database did not persist the active event.");

            var checkpoint = new HarnessCheckpoint(
                HarnessId: HarnessIds.GeminiCli,
                SourcePath: @"C:\synthetic\.gemini\tmp\h1\chats\session-1.json",
                ByteOffset: 4096,
                FileLength: 4096,
                LastWriteUtc: seededAt.AddMinutes(5),
                FileIdentity: "vol1:idx42",
                CursorToken: "msg:1",
                RecordsSeen: 1,
                Completed: true,
                UpdatedAt: seededAt.AddMinutes(6));
            await store.UpsertCheckpointAsync(checkpoint);
            var reloadedCp = await store.GetCheckpointAsync(
                HarnessIds.GeminiCli,
                @"c:\SYNTHETIC\.GEMINI\TMP\H1\CHATS\SESSION-1.JSON");
            Expect(
                reloadedCp is not null
                && reloadedCp.ByteOffset == 4096
                && reloadedCp.CursorToken == "msg:1"
                && reloadedCp.Completed,
                "Harness checkpoint NOCASE lookup failed on v12 database.");

            // Re-opening via TelemetryRepository (simulating an older v12 reader/writer) must succeed cleanly
            // with untouched canonical ledger counts and user_version == 12.
            var repoAfter = new TelemetryRepository(dbPath);
            await repoAfter.InitializeAsync(runAccountingQualityDiagnostic: false);
            Expect(await ScalarLongAsync(dbPath, "PRAGMA user_version;") == 12,
                "Re-opening v12 database after sidecar writes changed user_version.");
            Expect(
                await ScalarLongAsync(dbPath, "SELECT COUNT(*) FROM token_samples;") == 1
                && await ScalarLongAsync(dbPath, "SELECT SUM(total_tokens) FROM token_samples;") == 500,
                "Sidecar harness writes altered pre-existing token_samples rows.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task Level1ResponseDedupAndConflictArbitrationAsync()
    {
        var root = CreateRoot("tokenscope-r48-l1-dedup");
        try
        {
            var dbPath = Path.Combine(root, "l1.db");
            var store = new HarnessUsageStore(dbPath);
            var at = DateTimeOffset.Parse("2026-12-20T11:00:00Z", CultureInfo.InvariantCulture);

            // Batch 1: T2 OTLP arrives BEFORE T1 native ledger for the same upstream response_id.
            var t2Event = new HarnessUsageEvent
            {
                EventKey = "l1-t2-otlp",
                HarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-l1",
                ResponseId = "resp_L1_Shared",
                ObservedAt = at,
                ModelRaw = "gpt-5",
                FreshInputTokens = 900,
                CachedInputTokens = 100,
                OutputTokens = 250,
                CostUsd = 0.012m,
                SourcePosition = "otlp:batch1:0"
            };
            var res1 = await store.UpsertUsageEventsAsync([t2Event], HarnessDedupContext.Empty);
            Expect(res1.ActiveCount == 1 && res1.InsertedCount == 1,
                "Initial T2 OTLP event should be Active when no T1 exists.");

            // Batch 2: T1 native ledger arrives for the same response_id (different casing!) + T3 wrapper + T1 exact duplicate + T1 conflicting variant.
            var t1Primary = new HarnessUsageEvent
            {
                EventKey = "l1-t1-native",
                HarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-l1",
                ResponseId = "RESP_l1_shared",
                ObservedAt = at.AddSeconds(1),
                ModelRaw = "gpt-5",
                FreshInputTokens = 920,
                CachedInputTokens = 80,
                OutputTokens = 260,
                ReasoningOutputTokens = 60,
                CostUsd = 0.013m,
                SourcePosition = "opencode.db:rowid:10"
            };
            var t1Duplicate = t1Primary with
            {
                EventKey = "l1-t1-native-dup",
                SourcePosition = "opencode.db:rowid:11"
            };
            var t1Conflict = t1Primary with
            {
                EventKey = "l1-t1-native-conflict",
                // ContentFingerprint("content:v1|openai|gpt-5|995|80|0|0|260|60|exact") = f3fcdba...
                // strictly greater than t1Primary's cb6b3824..., keeping t1Primary as deterministic winner.
                FreshInputTokens = 995,
                SourcePosition = "opencode.db:rowid:12"
            };
            var t3Lower = new HarnessUsageEvent
            {
                EventKey = "l1-t3-wrapper",
                HarnessId = HarnessIds.Cursor,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                BillingProviderId = BillingProviderIds.OpenAi,
                SessionId = "sess-l1",
                ResponseId = "resp_l1_shared",
                ObservedAt = at.AddSeconds(2),
                ModelRaw = "gpt-5",
                FreshInputTokens = 800,
                OutputTokens = 200,
                SourcePosition = "cursor:rowid:5"
            };

            var res2 = await store.UpsertUsageEventsAsync(
                [t3Lower, t1Conflict, t1Duplicate, t1Primary],
                HarnessDedupContext.Empty);

            Expect(res2.ActiveCount == 1 && res2.ExistingRowsSuperseded == 1,
                "T1 arrival did not supersede existing T2 row or failed to keep exactly one Active winner.");
            Expect(res2.SupersededCount == 1 && res2.DuplicateCount == 1 && res2.ConflictCount == 1,
                "Expected 1 superseded (T3), 1 duplicate (same-tier identical), and 1 conflict (same-tier divergent).");

            var persistedT2 = await store.GetEventByKeyAsync("l1-t2-otlp");
            Expect(
                persistedT2 is not null
                && persistedT2.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
                && persistedT2.SupersededByKey == t1Primary.EventKey,
                "Persisted T2 OTLP row did not transition to superseded_by_higher_tier linked to deterministic T1 winner.");

            // Order-independence check: deterministic winner by ContentFingerprint regardless of input order.
            var inMemA = CrossHarnessDeduplicator.Deduplicate([t1Primary, t1Conflict], HarnessDedupContext.Empty);
            var inMemB = CrossHarnessDeduplicator.Deduplicate([t1Conflict, t1Primary], HarnessDedupContext.Empty);
            var winnerA = inMemA.Events.Single(static e => e.SupersedeState == HarnessSupersedeState.Active);
            var winnerB = inMemB.Events.Single(static e => e.SupersedeState == HarnessSupersedeState.Active);
            Expect(
                winnerA.EventKey == t1Primary.EventKey
                && winnerB.EventKey == t1Primary.EventKey
                && string.CompareOrdinal(
                    winnerA.ContentFingerprint,
                    HarnessFingerprints.ComputeContentFingerprint(t1Conflict)) < 0
                && inMemA.GlobalActiveExactTokens == inMemB.GlobalActiveExactTokens,
                "Same-tier L1 conflict arbitration depended on input order or failed to pick t1Primary deterministically.");

            // Full-batch forward vs reverse order check: unique deterministic winner and identical state breakdown.
            var forwardBatch = CrossHarnessDeduplicator.Deduplicate(
                [t1Primary, t1Duplicate, t1Conflict, t3Lower],
                HarnessDedupContext.Empty);
            var reverseBatch = CrossHarnessDeduplicator.Deduplicate(
                [t3Lower, t1Conflict, t1Duplicate, t1Primary],
                HarnessDedupContext.Empty);
            var forwardWinner = forwardBatch.Events.Single(static e => e.SupersedeState == HarnessSupersedeState.Active);
            var reverseWinner = reverseBatch.Events.Single(static e => e.SupersedeState == HarnessSupersedeState.Active);
            Expect(
                forwardWinner.EventKey == t1Primary.EventKey
                && reverseWinner.EventKey == t1Primary.EventKey
                && forwardBatch.Events.Count(static e => e.SupersedeState == HarnessSupersedeState.Duplicate) == 1
                && reverseBatch.Events.Count(static e => e.SupersedeState == HarnessSupersedeState.Duplicate) == 1
                && forwardBatch.Events.Count(static e => e.SupersedeState == HarnessSupersedeState.Conflict) == 1
                && reverseBatch.Events.Count(static e => e.SupersedeState == HarnessSupersedeState.Conflict) == 1
                && forwardBatch.Events.Count(static e => e.SupersedeState == HarnessSupersedeState.SupersededByHigherTier) == 1
                && reverseBatch.Events.Count(static e => e.SupersedeState == HarnessSupersedeState.SupersededByHigherTier) == 1
                && forwardBatch.GlobalActiveExactTokens == reverseBatch.GlobalActiveExactTokens
                && forwardBatch.GlobalActiveExactTokens == t1Primary.Tokens,
                "Full L1 batch arbitration was not order-independent or did not pick unique winner t1Primary.");

            // Idempotent re-upsert must produce zero updates and keep exact totals invariant.
            var overviewBeforeReplay = await store.GetUsageOverviewAsync();
            var replayResult = await store.UpsertUsageEventsAsync(
                [t1Primary, t1Duplicate, t1Conflict, t3Lower],
                HarnessDedupContext.Empty);
            var overviewAfterReplay = await store.GetUsageOverviewAsync();
            Expect(
                replayResult.InsertedCount == 0
                && overviewBeforeReplay.GlobalExactTokens == overviewAfterReplay.GlobalExactTokens
                && overviewAfterReplay.ActiveEventCount == 1
                && overviewAfterReplay.IsExactConserved,
                "Idempotent replay altered totals or active row count.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task Level2WrapperAttributionConservationAndLineageAsync()
    {
        var root = CreateRoot("tokenscope-r48-l2-wrapper-lineage");
        try
        {
            var dbPath = Path.Combine(root, "wrapper.db");
            var store = new HarnessUsageStore(dbPath);
            var at = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);

            // 1) T3 Code wrapping Codex CLI: two T1 responses in one turn + one subagent + one grandchild subagent.
            //    Insert T1 native rows FIRST, then T3 wrapper turn summary in a separate batch!
            var codexTurnCall1 = new HarnessUsageEvent
            {
                EventKey = "codex-t1-call-1",
                HarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.SubscriptionPool,
                QuotaPoolRef = new QuotaPoolRef(BillingProviderIds.OpenAi, "acct-oa-1", "pro", "5h"),
                SessionId = "codex-root-sess",
                TurnId = "turn-001",
                ResponseId = "resp_codex_1",
                ObservedAt = at,
                ModelRaw = "gpt-5-codex",
                FreshInputTokens = 1_000,
                CachedInputTokens = 2_000,
                OutputTokens = 300,
                ReasoningOutputTokens = 100
            };
            var codexTurnCall2 = new HarnessUsageEvent
            {
                EventKey = "codex-t1-call-2",
                HarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.SubscriptionPool,
                QuotaPoolRef = new QuotaPoolRef(BillingProviderIds.OpenAi, "acct-oa-1", "pro", "5h"),
                SessionId = "codex-root-sess",
                TurnId = "turn-001",
                ResponseId = "resp_codex_2",
                ObservedAt = at.AddSeconds(8),
                ModelRaw = "gpt-5-codex",
                FreshInputTokens = 500,
                CachedInputTokens = 2_500,
                OutputTokens = 200,
                ReasoningOutputTokens = 50
            };
            var codexSubagent = new HarnessUsageEvent
            {
                EventKey = "codex-t1-subagent-1",
                HarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.SubscriptionPool,
                SessionId = "codex-sub-sess-1",
                ParentSessionId = "codex-root-sess",
                RootSessionId = "codex-root-sess",
                TurnId = "sub-turn-1",
                ResponseId = "resp_codex_sub_1",
                ObservedAt = at.AddSeconds(12),
                ModelRaw = "gpt-5-codex",
                FreshInputTokens = 400,
                CachedInputTokens = 600,
                OutputTokens = 150
            };
            var codexGrandchildFork = new HarnessUsageEvent
            {
                EventKey = "codex-t1-grandchild-1",
                HarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.SubscriptionPool,
                SessionId = "codex-sub-sess-2",
                ParentSessionId = "codex-sub-sess-1",
                RootSessionId = "codex-root-sess",
                TurnId = "sub-turn-2",
                ResponseId = "resp_codex_sub_2",
                ObservedAt = at.AddSeconds(16),
                ModelRaw = "gpt-5-codex",
                FreshInputTokens = 200,
                CachedInputTokens = 100,
                OutputTokens = 50
            };

            await store.UpsertUsageEventsAsync(
                [codexTurnCall1, codexTurnCall2, codexSubagent, codexGrandchildFork],
                HarnessDedupContext.Empty);

            // Now T3 Code wrapper turn arrives for (codex_cli, codex-root-sess, turn-001) with slightly approximate counts.
            var t3CodexWrapper = new HarnessUsageEvent
            {
                EventKey = "t3-wrap-codex-turn-001",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                BillingProviderId = BillingProviderIds.OpenAi,
                SessionId = "codex-root-sess",
                TurnId = "turn-001",
                ObservedAt = at.AddSeconds(9),
                ModelRaw = "gpt-5-codex",
                FreshInputTokens = 1_450,
                CachedInputTokens = 4_400,
                OutputTokens = 490
            };
            var wrapRes = await store.UpsertUsageEventsAsync([t3CodexWrapper], HarnessDedupContext.Empty);
            Expect(wrapRes.SupersededCount == 1 && wrapRes.ActiveCount == 0,
                "T3 wrapper turn should yield to higher-tier T1 Codex responses.");

            // Verify both T1 responses AND subagent + grandchild fork inherited t3_code while preserving inner_harness_id and lineage!
            foreach (var key in new[] { "codex-t1-call-1", "codex-t1-call-2", "codex-t1-subagent-1", "codex-t1-grandchild-1" })
            {
                var row = await store.GetEventByKeyAsync(key);
                Expect(
                    row is not null
                    && row.SupersedeState == HarnessSupersedeState.Active
                    && row.HarnessId == HarnessIds.T3Code
                    && row.InnerHarnessId == HarnessIds.CodexCli,
                    $"Row {key} did not retain Active T1 status with t3_code outer attribution and codex_cli inner harness.");
            }

            var persistedGrandchild = await store.GetEventByKeyAsync("codex-t1-grandchild-1");
            Expect(
                persistedGrandchild is not null
                && persistedGrandchild.ParentSessionId == "codex-sub-sess-1"
                && persistedGrandchild.RootSessionId == "codex-root-sess",
                "Grandchild fork/subagent lineage was lost during outer attribution propagation.");

            // 2) T3 Code wrapping Claude Code running DeepSeek (orthogonal BillingProviderId = deepseek!), arriving via explicit WrapperAnchor.
            var claudeDeepSeek = new HarnessUsageEvent
            {
                EventKey = "claude-ds-1",
                HarnessId = HarnessIds.ClaudeCode,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.DeepSeek,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "claude-ds-sess",
                TurnId = "uuid-claude-1",
                ResponseId = "msg_ds_001",
                ObservedAt = at.AddMinutes(1),
                ModelRaw = "deepseek-chat",
                FreshInputTokens = 800,
                CachedInputTokens = 200,
                CacheWrite5mTokens = 100,
                CacheWrite1hTokens = 50,
                OutputTokens = 350
            };
            var anchorCtx = new HarnessDedupContext
            {
                WrapperAnchors =
                [
                    new HarnessWrapperAnchor(
                        OuterHarnessId: HarnessIds.T3Code,
                        InnerHarnessId: HarnessIds.ClaudeCode,
                        CanonicalSessionId: "claude-ds-sess",
                        NativeTurnId: "uuid-claude-1")
                ]
            };
            await store.UpsertUsageEventsAsync([claudeDeepSeek], anchorCtx);

            // 3) T3 Code wrapping OpenCode (session-level wrapper arrives FIRST, then T1 OpenCode arrives SECOND)
            //    PLUS a standalone OpenCode session running Anthropic (NOT wrapped by T3).
            var t3OpenCodeSessionWrapper = new HarnessUsageEvent
            {
                EventKey = "t3-wrap-opencode-sess",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                BillingProviderId = BillingProviderIds.DeepSeek,
                SessionId = "opencode-t3-sess",
                ObservedAt = at.AddMinutes(2),
                ModelRaw = "deepseek-reasoner",
                FreshInputTokens = 300,
                OutputTokens = 100
            };
            await store.UpsertUsageEventsAsync([t3OpenCodeSessionWrapper], HarnessDedupContext.Empty);

            var openCodeT1Wrapped = new HarnessUsageEvent
            {
                EventKey = "opencode-t1-wrapped",
                HarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.DeepSeek,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "opencode-t3-sess",
                ResponseId = "oc_msg_1",
                ObservedAt = at.AddMinutes(2).AddSeconds(2),
                ModelRaw = "deepseek-reasoner",
                FreshInputTokens = 350,
                CachedInputTokens = 150,
                OutputTokens = 120,
                ReasoningOutputTokens = 40
            };
            var openCodeT1Standalone = new HarnessUsageEvent
            {
                EventKey = "opencode-t1-standalone",
                HarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.Anthropic,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "opencode-standalone-sess",
                ResponseId = "oc_msg_2",
                ObservedAt = at.AddMinutes(3),
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 700,
                CachedInputTokens = 300,
                CacheWrite5mTokens = 200,
                OutputTokens = 250
            };
            var ocRes = await store.UpsertUsageEventsAsync(
                [openCodeT1Wrapped, openCodeT1Standalone],
                HarnessDedupContext.Empty);
            Expect(ocRes.ExistingRowsSuperseded == 1 && ocRes.ActiveCount == 2,
                "T1 OpenCode arrival did not supersede earlier session-level T3 wrapper.");

            // 4) Independent Cursor event via OpenRouter (standalone T3 wrapper with no T1).
            var cursorOpenRouter = new HarnessUsageEvent
            {
                EventKey = "cursor-or-1",
                HarnessId = HarnessIds.Cursor,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                BillingProviderId = BillingProviderIds.OpenRouter,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "cursor-sess-1",
                TurnId = "bubble-1",
                ObservedAt = at.AddMinutes(4),
                ModelRaw = "anthropic/claude-3.7-sonnet",
                FreshInputTokens = 600,
                CachedInputTokens = 100,
                OutputTokens = 180
            };
            await store.UpsertUsageEventsAsync([cursorOpenRouter], HarnessDedupContext.Empty);

            // 5) Verify read-only overview conservation: Σ(ByHarness) == GlobalExact == Σ(ByBillingProvider)!
            var overview = await store.GetUsageOverviewAsync();
            Expect(overview.IsExactConserved, "Overview failed exact conservation check.");

            // Expected totals (from exact T1 + standalone Cursor, zero T3 wrapper double-count):
            // Codex under T3: (1000+500+400+200)=2100 fresh, (2000+2500+600+100)=5200 cached, 0 cw, (300+200+150+50)=700 out -> 8000 total
            // Claude-DeepSeek under T3: 800 fresh, 200 cached, 100 cw5m, 50 cw1h, 350 out -> 1500 total
            // OpenCode-DeepSeek under T3: 350 fresh, 150 cached, 0 cw, 120 out -> 620 total
            // => T3 total = 8000 + 1500 + 620 = 10120
            // OpenCode standalone (Anthropic): 700 + 300 + 200 + 250 = 1450
            // Cursor (OpenRouter): 600 + 100 + 180 = 880
            // Global exact total = 10120 + 1450 + 880 = 12450
            Expect(overview.GlobalExactTokens.TotalTokens == 12_450,
                $"Expected global exact total 12450, got {overview.GlobalExactTokens.TotalTokens}.");

            var t3Row = overview.ByHarness.Single(static r => r.HarnessId == HarnessIds.T3Code);
            var openCodeRow = overview.ByHarness.Single(static r => r.HarnessId == HarnessIds.OpenCode);
            var cursorRow = overview.ByHarness.Single(static r => r.HarnessId == HarnessIds.Cursor);
            Expect(
                t3Row.ExactTokens.TotalTokens == 10_120
                && t3Row.InnerHarnessIds.Contains(HarnessIds.CodexCli)
                && t3Row.InnerHarnessIds.Contains(HarnessIds.ClaudeCode)
                && t3Row.InnerHarnessIds.Contains(HarnessIds.OpenCode)
                && openCodeRow.ExactTokens.TotalTokens == 1_450
                && cursorRow.ExactTokens.TotalTokens == 880,
                "By-Harness breakdown did not match expected dual-layer attribution conservation.");

            var openAiRow = overview.ByBillingProvider.Single(static r => r.BillingProviderId == BillingProviderIds.OpenAi);
            var deepSeekRow = overview.ByBillingProvider.Single(static r => r.BillingProviderId == BillingProviderIds.DeepSeek);
            var anthropicRow = overview.ByBillingProvider.Single(static r => r.BillingProviderId == BillingProviderIds.Anthropic);
            var openRouterRow = overview.ByBillingProvider.Single(static r => r.BillingProviderId == BillingProviderIds.OpenRouter);
            Expect(
                openAiRow.ExactTokens.TotalTokens == 8_000
                && deepSeekRow.ExactTokens.TotalTokens == 2_120
                && anthropicRow.ExactTokens.TotalTokens == 1_450
                && openRouterRow.ExactTokens.TotalTokens == 880,
                "By-BillingProvider breakdown did not match orthogonal billing attribution.");

            // Direct single-provider covering query must agree identically with overview.
            var deepSeekDirect = await store.GetUsageForBillingProviderAsync(BillingProviderIds.DeepSeek);
            Expect(deepSeekDirect.ExactTokens == deepSeekRow.ExactTokens,
                "Single-provider covering query disagreed with overview breakdown.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task Level3CliPlusOtlpAntiDoubleCountAndTraceSpanDedupAsync()
    {
        var root = CreateRoot("tokenscope-r48-l3-otlp-trace");
        try
        {
            var dbPath = Path.Combine(root, "otlp.db");
            var store = new HarnessUsageStore(dbPath);
            var at = DateTimeOffset.Parse("2026-12-20T13:00:04Z", CultureInfo.InvariantCulture);

            // Register Claude Code T1 as Active on Windows (NOT on WSL).
            await store.UpsertRegistryEntryAsync(new HarnessRegistryEntry(
                HarnessId: HarnessIds.ClaudeCode,
                InstanceSlot: "windows",
                DisplayName: "Claude Code",
                SourceTier: HarnessSourceTier.NativeResponseLedger,
                DiscoveryKind: HarnessDiscoveryKind.Builtin,
                InstallState: HarnessInstallState.Active,
                PlatformEnv: HarnessPlatformEnvs.Windows,
                WslDistro: null,
                RootLocatorHash: HarnessFingerprints.HashLocator("win-claude"),
                LastProbeAt: at,
                LastActivityAt: at));

            // 1) Local loopback OTLP for Claude Code arrives while Windows T1 is Active -> gated to corroboration_only!
            var winOtlpEvent = new HarnessUsageEvent
            {
                EventKey = "claude-otlp-win-1",
                HarnessId = HarnessIds.ClaudeCode,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.Anthropic,
                SessionId = "cc-win-sess",
                ObservedAt = at,
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 500,
                CachedInputTokens = 1_500,
                CacheWrite5mTokens = 200,
                OutputTokens = 300,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = "otlp:logs:0"
            };
            var gateRes = await store.UpsertUsageEventsAsync([winOtlpEvent]);
            Expect(gateRes.CorroborationOnlyCount == 1 && gateRes.ActiveCount == 0,
                "Local OTLP event for an active Tier-1 harness was not gated to corroboration_only.");

            var afterGate = await store.GetUsageOverviewAsync();
            Expect(afterGate.GlobalExactTokens.IsZero,
                "Corroboration-only OTLP event leaked into global exact totals.");

            // 2) Unmounted WSL OTLP for Claude Code arrives (no active T1 on WSL) -> promoted to Active!
            var wslOtlpEvent = new HarnessUsageEvent
            {
                EventKey = "claude-otlp-wsl-1",
                HarnessId = HarnessIds.ClaudeCode,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.Anthropic,
                SessionId = "cc-wsl-sess",
                ObservedAt = at, // 13:00:04Z (bucket N)
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 1_100,
                CachedInputTokens = 400,
                CacheWrite5mTokens = 250,
                OutputTokens = 350,
                PlatformEnv = HarnessPlatformEnvs.Wsl,
                SourcePosition = "otlp:logs:1"
            };
            var wslRes = await store.UpsertUsageEventsAsync([wslOtlpEvent]);
            Expect(wslRes.ActiveCount == 1 && wslRes.CorroborationOnlyCount == 0,
                "Unmounted WSL OTLP event should be promoted to Active when WSL T1 is not active.");
            Expect((await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 2_100,
                "Active WSL OTLP event did not contribute to global exact totals.");

            // 3) Later, WSL directory is mounted and T1 Claude Code transcript replays the SAME call with a msg_ ID
            //    at 13:00:07Z (+3s, crossing the 5-second bucket boundary from :04 to :07!).
            //    L3 ±5s exact 4-token-tuple reconciliation must supersede the earlier T2 OTLP row (zero double-count!).
            var wslT1Replay = new HarnessUsageEvent
            {
                EventKey = "claude-t1-wsl-1",
                HarnessId = HarnessIds.ClaudeCode,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.Anthropic,
                SessionId = "cc-wsl-sess",
                ResponseId = "msg_01WSLReplay",
                ObservedAt = at.AddSeconds(3), // 13:00:07Z (bucket N+1, |Δt| = 3s <= 5s)
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 1_100,
                CachedInputTokens = 400,
                CacheWrite5mTokens = 200,
                CacheWrite1hTokens = 50, // CacheWriteTotal = 250 matches OTLP's 250!
                OutputTokens = 350,
                PlatformEnv = HarnessPlatformEnvs.Wsl,
                SourcePosition = "jsonl:offset:128"
            };
            var replayRes = await store.UpsertUsageEventsAsync([wslT1Replay]);
            Expect(replayRes.ActiveCount == 1 && replayRes.ExistingRowsSuperseded == 1,
                "T1 replay across a 5s bucket boundary did not supersede the earlier T2 OTLP row via L3 tuple.");

            var persistedWslOtlp = await store.GetEventByKeyAsync("claude-otlp-wsl-1");
            Expect(
                persistedWslOtlp is not null
                && persistedWslOtlp.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
                && persistedWslOtlp.SupersededByKey == "claude-t1-wsl-1",
                "Earlier WSL OTLP row was not linked as superseded_by_higher_tier -> claude-t1-wsl-1.");
            Expect((await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 2_100,
                "T1 replay + earlier T2 OTLP double-counted tokens.");

            // 4) ReconcileHigherTierEventsAsync directly supersedes an active T2 OTLP event without re-inserting T1 into sidecar.
            var externalOtlp = new HarnessUsageEvent
            {
                EventKey = "codex-otlp-ext-1",
                HarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.OpenAi,
                SessionId = "codex-remote-sess",
                ResponseId = "resp_ext_99",
                ObservedAt = at.AddMinutes(1),
                ModelRaw = "gpt-5",
                FreshInputTokens = 600,
                OutputTokens = 100,
                PlatformEnv = HarnessPlatformEnvs.Remote
            };
            await store.UpsertUsageEventsAsync([externalOtlp]);
            var reconciled = await store.ReconcileHigherTierEventsAsync(
            [
                new HarnessUsageEvent
                {
                    EventKey = "codex-ledger-99",
                    HarnessId = HarnessIds.CodexCli,
                    HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    SessionId = "codex-remote-sess",
                    ResponseId = "resp_ext_99",
                    ObservedAt = at.AddMinutes(1),
                    ModelRaw = "gpt-5",
                    FreshInputTokens = 600,
                    OutputTokens = 100
                }
            ]);
            Expect(reconciled == 1, "ReconcileHigherTierEventsAsync did not supersede matching lower-tier OTLP event.");

            // 5) OTel trace leaf-LLM-first suppression: parent invoke_agent rollup span yields to child leaf chat spans
            //    (tested cross-batch: parent span arrives first, two distinct parallel leaf chat spans arrive second!).
            var parentRollupSpan = new HarnessUsageEvent
            {
                EventKey = "otel-span-parent-agent",
                HarnessId = "otlp:my_agent",
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.AwsBedrock,
                SessionId = "agent-sess-1",
                TraceId = "0123456789abcdef0123456789abcdef",
                SpanId = "aaaa1111bbbb2222",
                AgentName = "planner",
                OperationName = "invoke_agent",
                IsLeafLlmOperation = false,
                ObservedAt = at.AddMinutes(2),
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 1_000,
                OutputTokens = 400
            };
            await store.UpsertUsageEventsAsync([parentRollupSpan]);
            Expect((await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 2_100 + 1_400,
                "Standalone parent agent span without leaf spans should initially be Active.");

            // Two parallel leaf LLM calls under the same parent span (identical timestamp & tokens, distinct SpanIds) must BOTH survive!
            var leafSpan1 = new HarnessUsageEvent
            {
                EventKey = "otel-span-leaf-1",
                HarnessId = "otlp:my_agent",
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.AwsBedrock,
                SessionId = "agent-sess-1",
                TraceId = "0123456789abcdef0123456789abcdef",
                SpanId = "cccc3333dddd4444",
                ParentSpanId = "aaaa1111bbbb2222",
                OperationName = "chat",
                IsLeafLlmOperation = true,
                ObservedAt = at.AddMinutes(2),
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 500,
                OutputTokens = 200
            };
            var leafSpan2 = leafSpan1 with
            {
                EventKey = "otel-span-leaf-2",
                SpanId = "eeee5555ffff6666"
            };
            var leafRes = await store.UpsertUsageEventsAsync([leafSpan1, leafSpan2]);
            Expect(leafRes.ActiveCount == 2 && leafRes.ExistingRowsSuperseded == 1,
                "Leaf LLM spans did not supersede parent invoke_agent span or falsely collapsed parallel sibling spans.");

            var persistedParent = await store.GetEventByKeyAsync("otel-span-parent-agent");
            Expect(
                persistedParent is not null
                && persistedParent.SupersedeState == HarnessSupersedeState.SupersededByHigherTier,
                "Parent invoke_agent span remained Active alongside child leaf LLM spans.");

            // 6) Tier 4 fallback estimate stays isolated from exact totals.
            await store.UpsertUsageEventsAsync(
            [
                new HarnessUsageEvent
                {
                    EventKey = "aider-est-1",
                    HarnessId = HarnessIds.Aider,
                    HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    SessionId = "aider-s1",
                    ObservedAt = at.AddMinutes(3),
                    ModelRaw = "gpt-5",
                    FreshInputTokens = 9_000,
                    OutputTokens = 1_000,
                    Exactness = HarnessExactness.Exact
                }
            ]);

            var finalOverview = await store.GetUsageOverviewAsync();
            // Active exact: 2100 (wslT1Replay) + 700 (leafSpan1) + 700 (leafSpan2) = 3500; estimated = 10000.
            Expect(
                finalOverview.IsExactConserved
                && finalOverview.GlobalExactTokens.TotalTokens == 3_500
                && finalOverview.GlobalEstimatedTokens.TotalTokens == 10_000,
                $"Expected exact=3500 and estimated=10000, got exact={finalOverview.GlobalExactTokens.TotalTokens}, est={finalOverview.GlobalEstimatedTokens.TotalTokens}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void DedupBoundaryRobustnessChecks()
    {
        var at = DateTimeOffset.Parse("2026-12-20T14:00:00Z", CultureInfo.InvariantCulture);

        // 1) Trace graph ancestor with a non-standard OperationName is downgraded to non-leaf to prevent double-count.
        var customParent = new HarnessUsageEvent
        {
            EventKey = "trace-custom-parent",
            HarnessId = "otlp:custom_agent",
            HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
            BillingProviderId = BillingProviderIds.OpenAi,
            SessionId = "trace-s1",
            TraceId = "abcdef0123456789abcdef0123456789",
            SpanId = "1111222233334444",
            OperationName = "custom_orchestrator",
            ObservedAt = at,
            ModelRaw = "gpt-5",
            FreshInputTokens = 1_000,
            OutputTokens = 200
        };
        var childLeaf = new HarnessUsageEvent
        {
            EventKey = "trace-child-leaf",
            HarnessId = "otlp:custom_agent",
            HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
            BillingProviderId = BillingProviderIds.OpenAi,
            SessionId = "trace-s1",
            TraceId = "abcdef0123456789abcdef0123456789",
            SpanId = "5555666677778888",
            ParentSpanId = "1111222233334444",
            OperationName = "chat",
            ObservedAt = at.AddSeconds(1),
            ModelRaw = "gpt-5",
            FreshInputTokens = 1_000,
            OutputTokens = 200
        };
        var traceDedup = CrossHarnessDeduplicator.Deduplicate([customParent, childLeaf], HarnessDedupContext.Empty);
        var resolvedParent = traceDedup.Events.Single(static e => e.EventKey == "trace-custom-parent");
        var resolvedLeaf = traceDedup.Events.Single(static e => e.EventKey == "trace-child-leaf");
        Expect(
            !resolvedParent.IsLeafLlmOperation
            && resolvedParent.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
            && resolvedParent.SupersededByKey == "trace-child-leaf"
            && resolvedLeaf.SupersedeState == HarnessSupersedeState.Active
            && traceDedup.GlobalActiveExactTokens.TotalTokens == 1_200,
            "Non-standard parent span in trace graph was not downgraded to non-leaf or double-counted with child leaf.");

        // 2) Session-level wrapper arbitration filters higherList to Active rows before picking winner/applying attribution.
        var t2InTurn = new HarnessUsageEvent
        {
            EventKey = "wrap-t2-turn",
            HarnessId = HarnessIds.OpenCode,
            HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
            BillingProviderId = BillingProviderIds.Anthropic,
            SessionId = "sess-wrap-filter",
            TurnId = "t-1",
            ObservedAt = at,
            ModelRaw = "claude-sonnet-4",
            FreshInputTokens = 300,
            OutputTokens = 100
        };
        var t1InTurn = new HarnessUsageEvent
        {
            EventKey = "wrap-t1-turn",
            HarnessId = HarnessIds.OpenCode,
            HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
            BillingProviderId = BillingProviderIds.Anthropic,
            SessionId = "sess-wrap-filter",
            TurnId = "t-1",
            ObservedAt = at,
            ModelRaw = "claude-sonnet-4",
            FreshInputTokens = 300,
            OutputTokens = 100
        };
        var t3SessionWrapper = new HarnessUsageEvent
        {
            EventKey = "wrap-t3-sess",
            HarnessId = HarnessIds.T3Code,
            InnerHarnessId = HarnessIds.OpenCode,
            HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
            BillingProviderId = BillingProviderIds.Anthropic,
            SessionId = "sess-wrap-filter",
            ObservedAt = at.AddSeconds(1),
            ModelRaw = "claude-sonnet-4",
            FreshInputTokens = 300,
            OutputTokens = 100
        };
        var wrapDedup = CrossHarnessDeduplicator.Deduplicate(
            [t2InTurn, t1InTurn, t3SessionWrapper],
            HarnessDedupContext.Empty);
        var resolvedT2 = wrapDedup.Events.Single(static e => e.EventKey == "wrap-t2-turn");
        var resolvedT1 = wrapDedup.Events.Single(static e => e.EventKey == "wrap-t1-turn");
        var resolvedWrapper = wrapDedup.Events.Single(static e => e.EventKey == "wrap-t3-sess");
        Expect(
            resolvedT1.SupersedeState == HarnessSupersedeState.Active
            && resolvedT1.HarnessId == HarnessIds.T3Code
            && resolvedT1.InnerHarnessId == HarnessIds.OpenCode
            && resolvedT2.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
            && resolvedT2.HarnessId == HarnessIds.OpenCode
            && resolvedT2.InnerHarnessId is null
            && resolvedWrapper.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
            && resolvedWrapper.SupersededByKey == "wrap-t1-turn",
            "Session-level wrapper arbitration did not filter non-Active rows from higherList.");

        // 3) IsTier1ActiveFor matches otlp_loopback against any active local Tier-1 platform (windows or wsl).
        var wslOnlyT1Context = new HarnessDedupContext
        {
            ActiveTier1ByPlatform = new HashSet<(string HarnessId, string PlatformEnv)>
            {
                (HarnessIds.ClaudeCode, HarnessPlatformEnvs.Wsl)
            }
        };
        Expect(
            wslOnlyT1Context.IsTier1ActiveFor(HarnessIds.ClaudeCode, HarnessPlatformEnvs.OtlpLoopback)
            && wslOnlyT1Context.IsTier1ActiveFor(HarnessIds.ClaudeCode, HarnessPlatformEnvs.Wsl)
            && !wslOnlyT1Context.IsTier1ActiveFor(HarnessIds.ClaudeCode, HarnessPlatformEnvs.Windows)
            && !wslOnlyT1Context.IsTier1ActiveFor(HarnessIds.ClaudeCode, HarnessPlatformEnvs.Remote)
            && !wslOnlyT1Context.IsTier1ActiveFor(HarnessIds.ClaudeCode, HarnessPlatformEnvs.Container),
            "IsTier1ActiveFor did not match otlp_loopback against an active local WSL Tier-1 harness.");

        var loopbackUnderWslT1 = CrossHarnessDeduplicator.Deduplicate(
            [
                new HarnessUsageEvent
                {
                    EventKey = "wsl-t1-loopback-gate",
                    HarnessId = HarnessIds.ClaudeCode,
                    HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                    BillingProviderId = BillingProviderIds.Anthropic,
                    SessionId = "cc-loopback-wsl",
                    ObservedAt = at,
                    ModelRaw = "claude-sonnet-4",
                    FreshInputTokens = 250,
                    OutputTokens = 50,
                    PlatformEnv = HarnessPlatformEnvs.OtlpLoopback
                }
            ],
            wslOnlyT1Context);
        Expect(
            loopbackUnderWslT1.Events.Single().SupersedeState == HarnessSupersedeState.CorroborationOnly
            && loopbackUnderWslT1.GlobalActiveExactTokens.IsZero,
            "Loopback OTLP event was not gated to corroboration_only when local WSL Tier-1 was active.");
    }

    private static async Task ExplainQueryPlanZeroFullTableScanAsync()
    {
        var root = CreateRoot("tokenscope-r48-eqp");
        try
        {
            var dbPath = Path.Combine(root, "eqp.db");
            var store = new HarnessUsageStore(dbPath);
            await store.EnsureSchemaAsync();

            var baseTime = DateTimeOffset.Parse("2026-12-20T00:00:00Z", CultureInfo.InvariantCulture);

            // Seed diverse synthetic rows across harnesses, providers, sessions, traces, and lineage
            // so SQLite's planner sees realistic cardinality both BEFORE and AFTER ANALYZE.
            var registryEntries = new List<HarnessRegistryEntry>
            {
                new(HarnessIds.CodexCli, "windows", "Codex CLI", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active, HarnessPlatformEnvs.Windows, null, HarnessFingerprints.HashLocator("r1"), baseTime, baseTime),
                new(HarnessIds.ClaudeCode, "windows", "Claude Code", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active, HarnessPlatformEnvs.Windows, null, HarnessFingerprints.HashLocator("r2"), baseTime, baseTime),
                new(HarnessIds.GeminiCli, "wsl:Ubuntu", "Gemini CLI", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.WslProbe, HarnessInstallState.InstalledIdle, HarnessPlatformEnvs.Wsl, "Ubuntu", HarnessFingerprints.HashLocator("r3"), baseTime, null),
                new(HarnessIds.Cursor, "windows", "Cursor", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active, HarnessPlatformEnvs.Windows, null, HarnessFingerprints.HashLocator("r4"), baseTime, baseTime),
                new(HarnessIds.Aider, "windows", "Aider", HarnessSourceTier.FallbackEstimate, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled, HarnessPlatformEnvs.Windows, null, null, baseTime, null),
                new("otlp:goose_agent", "otlp", "OTLP (goose_agent)", HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active, HarnessPlatformEnvs.OtlpLoopback, null, HarnessFingerprints.HashLocator("r6"), baseTime, baseTime)
            };
            await store.UpsertRegistryEntriesAsync(registryEntries);

            var harnesses = new[] { HarnessIds.T3Code, HarnessIds.OpenCode, HarnessIds.GeminiCli, HarnessIds.Cursor, HarnessIds.Cline, "otlp:goose_agent" };
            var providers = new[] { BillingProviderIds.OpenAi, BillingProviderIds.Anthropic, BillingProviderIds.Google, BillingProviderIds.DeepSeek, BillingProviderIds.OpenRouter, BillingProviderIds.AwsBedrock };
            var events = new List<HarnessUsageEvent>(48);
            for (var i = 0; i < 48; i++)
            {
                var harness = harnesses[i % harnesses.Length];
                var provider = providers[i % providers.Length];
                var tier = harness == HarnessIds.Cursor || harness == HarnessIds.Cline || harness == HarnessIds.T3Code
                    ? HarnessSourceTier.WrapperHarnessTurn
                    : harness.StartsWith(HarnessIds.OtlpPrefix, StringComparison.Ordinal)
                        ? HarnessSourceTier.VerifiedOtlpGenAi
                        : HarnessSourceTier.NativeResponseLedger;
                events.Add(new HarnessUsageEvent
                {
                    EventKey = $"eqp-ev-{i:D3}",
                    HarnessId = harness,
                    InnerHarnessId = harness == HarnessIds.T3Code ? HarnessIds.CodexCli : null,
                    HarnessSourceTier = tier,
                    BillingProviderId = provider,
                    BillingMode = BillingMode.ApiMetered,
                    SessionId = $"eqp-sess-{i % 16:D2}",
                    ParentSessionId = i >= 16 ? $"eqp-sess-{(i - 16) % 16:D2}" : null,
                    RootSessionId = i >= 16 ? $"eqp-sess-{i % 8:D2}" : null,
                    TurnId = $"turn-{i % 24:D2}",
                    ResponseId = $"resp_eqp_{i:D3}",
                    TraceId = $"trace{i % 16:D2}000000000000000000000000",
                    SpanId = $"span{i:D4}00000000",
                    ObservedAt = baseTime.AddMinutes(i * 5),
                    ModelRaw = "synthetic-model",
                    FreshInputTokens = 100 + i,
                    CachedInputTokens = 50,
                    OutputTokens = 40,
                    SourcePosition = $"pos:{i}"
                });
            }

            await store.UpsertUsageEventsAsync(events, HarnessDedupContext.Empty);

            var checkpoints = new List<HarnessCheckpoint>(8);
            for (var i = 0; i < 8; i++)
            {
                checkpoints.Add(new HarnessCheckpoint(
                    HarnessId: harnesses[i % harnesses.Length],
                    SourcePath: $@"C:\synthetic\file-{i}.jsonl",
                    ByteOffset: 1024 * (i + 1),
                    FileLength: 1024 * (i + 1),
                    LastWriteUtc: baseTime.AddMinutes(i),
                    FileIdentity: $"fid-{i}",
                    CursorToken: $"cur-{i}",
                    RecordsSeen: i + 1,
                    Completed: true,
                    UpdatedAt: baseTime.AddMinutes(i)));
            }

            await store.UpsertCheckpointsAsync(checkpoints);

            // Assert EXPLAIN QUERY PLAN before ANALYZE and after ANALYZE.
            await AssertAllQueryPlansAreIndexedAsync(dbPath, "before-ANALYZE", baseTime);
            await ExecuteAsync(dbPath, "ANALYZE;");
            await AssertAllQueryPlansAreIndexedAsync(dbPath, "after-ANALYZE", baseTime);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertAllQueryPlansAreIndexedAsync(
        string dbPath,
        string phase,
        DateTimeOffset baseTime)
    {
        var fromIso = baseTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var toIso = baseTime.AddHours(2).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var fp = HarnessFingerprints.ComputeLevel1ResponseFingerprint(BillingProviderIds.OpenAi, "resp_eqp_000");

        var queries = new (string Name, string Sql, string ExpectedIndex, (string Key, object Value)[] Params)[]
        {
            (
                "QueryActiveUsageRangeSql",
                HarnessUsageStore.QueryActiveUsageRangeSql,
                "ix_hue_active_time",
                [("$from_utc", fromIso), ("$to_utc", toIso)]
            ),
            (
                "QuerySingleBillingProviderRangeSql",
                HarnessUsageStore.QuerySingleBillingProviderRangeSql,
                "ix_hue_provider_time",
                [("$billing_provider_id", BillingProviderIds.OpenAi), ("$from_utc", fromIso), ("$to_utc", toIso)]
            ),
            (
                "QueryDedupByFingerprintSql",
                HarnessUsageStore.QueryDedupByFingerprintSql,
                "ix_hue_dedup_tier",
                [("$dedup_fingerprint", fp)]
            ),
            (
                "QueryDedupByResponseIdSql",
                HarnessUsageStore.QueryDedupByResponseIdSql,
                "ix_hue_response_id",
                [("$billing_provider_id", BillingProviderIds.OpenAi), ("$response_id", "resp_eqp_000")]
            ),
            (
                "QueryResponseSignalsSql",
                HarnessUsageStore.QueryResponseSignalsSql,
                "ix_otlp_usage_signals_resp",
                [("$provider", BillingProviderIds.OpenAi), ("$response", "resp_eqp_000")]
            ),
            (
                "QueryLinkedResponsesSql",
                HarnessUsageStore.QueryLinkedResponsesSql,
                "ix_hue_superseded_by",
                [("$key", "eqp-ev-000"), ("$tier", 10)]
            ),
            (
                "QueryGeminiPeerSql",
                HarnessUsageStore.QueryGeminiPeerSql,
                "ix_otlp_gemini_peer",
                [("$key", "eqp-ev-000")]
            ),
            (
                "QuerySessionTurnSql",
                HarnessUsageStore.QuerySessionTurnSql,
                "ix_hue_session_turn",
                [("$session_id", "eqp-sess-00"), ("$turn_id", "turn-00")]
            ),
            (
                "QuerySessionWindowSql",
                HarnessUsageStore.QuerySessionWindowSql,
                "ix_hue_session_window",
                [("$session_id", "eqp-sess-00"), ("$from_utc", fromIso), ("$to_utc", toIso)]
            ),
            (
                "QueryMatchedLowerSql",
                HarnessUsageStore.QueryMatchedLowerSql,
                "ix_hue_superseded_by",
                [("$higher_key", "eqp-ev-000"), ("$higher_tier", 10)]
            ),
            (
                "QueryHarnessSessionRangeSql",
                HarnessUsageStore.QueryHarnessSessionRangeSql,
                "ix_hue_session_time",
                [("$harness_id", HarnessIds.T3Code), ("$session_id", "eqp-sess-00"), ("$from_utc", fromIso), ("$to_utc", toIso)]
            ),
            (
                "QueryTraceSpansSql",
                HarnessUsageStore.QueryTraceSpansSql,
                "ix_hue_trace_span",
                [("$trace_id", "trace00000000000000000000000000")]
            ),
            (
                "QueryChildSessionsByParentSql",
                HarnessUsageStore.QueryChildSessionsByParentSql,
                "ix_hue_parent_session",
                [("$parent_session_id", "eqp-sess-00")]
            ),
            (
                "QueryChildSessionsByRootSql",
                HarnessUsageStore.QueryChildSessionsByRootSql,
                "ix_hue_root_session",
                [("$root_session_id", "eqp-sess-00")]
            ),
            (
                "QueryEventByKeySql",
                HarnessUsageStore.QueryEventByKeySql,
                "PRIMARY KEY",
                [("$event_key", "eqp-ev-000")]
            ),
            (
                "QueryActiveTier1RegistrySql",
                HarnessUsageStore.QueryActiveTier1RegistrySql,
                "ix_harness_registry_active_t1",
                [("$min_key", ""), ("$max_key", "\uFFFF")]
            ),
            (
                "QueryVisibleRegistrySql",
                HarnessUsageStore.QueryVisibleRegistrySql,
                "ix_harness_registry_visible",
                [("$min_tier", 10), ("$max_tier", 40)]
            ),
            (
                "QueryAllRegistrySql",
                HarnessUsageStore.QueryAllRegistrySql,
                "PRIMARY KEY",
                [("$min_key", ""), ("$max_key", "\uFFFF")]
            ),
            (
                "QueryCheckpointSql",
                HarnessUsageStore.QueryCheckpointSql,
                "PRIMARY KEY",
                [("$harness_id", HarnessIds.T3Code), ("$source_path", @"C:\synthetic\file-0.jsonl")]
            )
        };

        await using var connection = Open(dbPath);
        await connection.OpenAsync();

        foreach (var (name, sql, expectedIndex, parameters) in queries)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            foreach (var (key, value) in parameters)
            {
                cmd.Parameters.AddWithValue(key, value);
            }

            var details = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                details.Add(reader.GetString(3));
            }

            var joined = string.Join(" | ", details);
            Expect(
                details.Count > 0
                && details.All(static line => !line.StartsWith("SCAN ", StringComparison.OrdinalIgnoreCase))
                && details.Any(static line => line.Contains("SEARCH ", StringComparison.OrdinalIgnoreCase))
                && joined.Contains(expectedIndex, StringComparison.OrdinalIgnoreCase),
                $"[{phase}] Query {name} failed zero-SCAN index assertion (expected '{expectedIndex}'): {joined}");
        }
    }

    private static async Task<long> ScalarLongAsync(string dbPath, string sql)
    {
        await using var connection = Open(dbPath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(string dbPath, string sql)
    {
        await using var connection = Open(dbPath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static SqliteConnection Open(string dbPath) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            ForeignKeys = true
        }.ToString());

    private static string CreateRoot(string prefix)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            prefix,
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
