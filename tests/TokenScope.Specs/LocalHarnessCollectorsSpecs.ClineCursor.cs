using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Harnesses.Collectors;

internal static partial class LocalHarnessCollectorsSpecs
{
    public static async Task ClineRooAndCursorAsync()
    {
        await ClineAndRooStreamingFixturesAsync().ConfigureAwait(false);
        await ClineTieringAndFailureAsync().ConfigureAwait(false);
        await CursorRowIdIncrementalFixtureAsync().ConfigureAwait(false);
        await CursorPartialUpgradeAndInPlaceUpdateFixtureAsync().ConfigureAwait(false);
        await CursorSchemaDegradationAsync().ConfigureAwait(false);
        await CursorProbeOnlyWslFixtureAsync().ConfigureAwait(false);
    }

    private static async Task ClineAndRooStreamingFixturesAsync()
    {
        // Constructor must reject unsupported harness IDs.
        var rejectedInvalidHarness = false;
        try
        {
            _ = new ClineRooCollector(HarnessIds.Cursor);
        }
        catch (ArgumentException)
        {
            rejectedInvalidHarness = true;
        }

        CcExpect(rejectedInvalidHarness, "ClineRooCollector must reject harness IDs other than Cline and RooCode.");

        var root = CcCreateTempRoot("cline-roo-stream");
        try
        {
            var dbPath = Path.Combine(root, "tokenscope.db");
            var realStore = new HarnessUsageStore(dbPath);
            var store = new ClineCursorRecordingStore(realStore);

            var clineStorage = Path.Combine(root, "globalStorage", ClineRooCollector.ClineExtensionId);
            var task1Dir = Path.Combine(clineStorage, "tasks", "task-1");
            var taskNoMetaDir = Path.Combine(clineStorage, "tasks", "task-no-meta");
            Directory.CreateDirectory(task1Dir);
            Directory.CreateDirectory(taskNoMetaDir);

            const string FourMiBSentinel = "SENTINEL_4MB_BODY_DO_NOT_LEAK";
            var fourMiBBody = FourMiBSentinel + new string('A', (4 * 1024 * 1024) - FourMiBSentinel.Length);
            var apiReq1Text = """{"request":"hello","tokensIn":1000,"tokensOut":200,"cacheWrites":100,"cacheReads":300,"cost":0.0123}""";
            var apiReq2Text = """{"request":"second","tokensIn":500,"tokensOut":100}""";
            var apiReq3Text = """{"request":"third","tokensIn":400,"tokensOut":80,"cacheWrites":40,"cacheReads":60,"cost":0.0045}""";

            var task1UiPath = Path.Combine(task1Dir, "ui_messages.json");
            CcWriteUiMessages(
                task1UiPath,
                [
                    (1766224790000L, "say", "text", fourMiBBody),
                    (1766224800000L, "say", "api_req_started", apiReq1Text),
                    (1766224860000L, "say", "api_req_started", apiReq2Text)
                ]);
            await File.WriteAllTextAsync(
                Path.Combine(task1Dir, "task_metadata.json"),
                """{"model":"claude-3-7-sonnet","provider":"openrouter"}""").ConfigureAwait(false);

            var taskNoMetaUiPath = Path.Combine(taskNoMetaDir, "ui_messages.json");
            CcWriteUiMessages(
                taskNoMetaUiPath,
                [
                    (1766224900000L, "say", "api_req_started", """{"tokensIn":200,"tokensOut":50,"cacheWrites":0,"cacheReads":0}""")
                ]);

            var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
            var clockMs = 1_000L;
            await using var clineCollector = new ClineRooCollector(
                HarnessIds.Cline,
                new ClineRooCollectorOptions
                {
                    GlobalStorageRootOverrides = [clineStorage],
                    MonotonicMilliseconds = () => clockMs,
                    CheckpointFlushInterval = TimeSpan.FromSeconds(30)
                });

            var discovery = CcCreateDiscovery(now);
            var probe = await clineCollector.ProbeAsync(discovery).ConfigureAwait(false);
            CcExpect(
                probe.HarnessId == HarnessIds.Cline
                && probe.InstanceSlot == "windows"
                && probe.PlatformEnv == HarnessPlatformEnvs.Windows
                && probe.InstallState is HarnessInstallState.InstalledIdle or HarnessInstallState.Active
                && probe.RootLocatorHash is { Length: 64 },
                $"Cline ProbeAsync returned unexpected result: {probe}");

            var collect1 = await clineCollector.CollectOnceAsync(
                new HarnessCollectContext(now, store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collect1.EventsRead == 3
                && collect1.EventsInserted == 3
                && collect1.ErrorCode is null
                && collect1.CheckpointsUpdated == 0,
                $"Cline first collect expected 3 read / 3 inserted / 0 immediate checkpoint flushes, got {collect1}");

            var task1Events = await realStore.GetEventsBySessionAsync(HarnessIds.Cline, "task-1").ConfigureAwait(false);
            CcExpect(task1Events.Count == 2, $"Expected 2 task-1 events, got {task1Events.Count}");

            var ev1 = task1Events.Single(static e => e.SourcePosition == "api_req:0");
            CcExpect(
                ev1.HarnessId == HarnessIds.Cline
                && ev1.HarnessSourceTier == HarnessSourceTier.WrapperHarnessTurn
                && ev1.BillingProviderId == BillingProviderIds.OpenRouter
                && ev1.BillingMode == BillingMode.ApiMetered
                && ev1.QuotaPoolRef is null
                && ev1.SessionId == "task-1"
                && ev1.ModelRaw == "claude-3-7-sonnet"
                && ev1.ModelNormalized == "claude-3-7-sonnet"
                && ev1.FreshInputTokens == 600
                && ev1.CachedInputTokens == 300
                && ev1.CacheWrite5mTokens == 100
                && ev1.CacheWrite1hTokens == 0
                && ev1.OutputTokens == 200
                && ev1.TotalTokens == 1_200
                && ev1.CostUsd == 0.0123m
                && ev1.Exactness == HarnessExactness.Exact
                && !ev1.EventKey.Contains(FourMiBSentinel, StringComparison.Ordinal)
                && !ev1.EventKey.Contains(root, StringComparison.OrdinalIgnoreCase),
                $"Cline event 1 fields did not match expected breakdown/attribution: {ev1}");

            var ev2 = task1Events.Single(static e => e.SourcePosition == "api_req:1");
            CcExpect(
                ev2.Exactness == HarnessExactness.Partial
                && ev2.FreshInputTokens == 500
                && ev2.CachedInputTokens == 0
                && ev2.CacheWrite5mTokens == 0
                && ev2.OutputTokens == 100
                && ev2.TotalTokens == 600,
                $"Cline event 2 without cache fields must be Partial: {ev2}");

            var noMetaEvents = await realStore.GetEventsBySessionAsync(HarnessIds.Cline, "task-no-meta").ConfigureAwait(false);
            CcExpect(
                noMetaEvents.Count == 1
                && noMetaEvents[0].ModelRaw is null
                && noMetaEvents[0].Exactness == HarnessExactness.Exact
                && noMetaEvents[0].TotalTokens == 250,
                "Missing task_metadata.json should leave ModelRaw null without failing.");
            CcExpect(task1Events.All(e => !e.ToString().Contains(FourMiBSentinel, StringComparison.Ordinal)
                    && e.SourceLocatorHash == HarnessFingerprints.HashLocator(task1UiPath))
                && ev1.ObservedAt == DateTimeOffset.FromUnixTimeMilliseconds(1766224800000L)
                && ev1.TurnId == "task-1:0" && ev1.EventKey == "cline:windows:task-1:0:1766224800000",
                "Only bounded usage fields and stable source identifiers may leave the parser.");

            // Unchanged second pass must produce 0 events and 0 store writes.
            store.ResetCounts();
            clockMs += 5_000;
            var collectUnchanged = await clineCollector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(5), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collectUnchanged.EventsRead == 0
                && store.UpsertUsageEventsCalls == 0
                && store.UpsertCheckpointsCalls == 0,
                "Unchanged Cline pass must emit 0 events and perform 0 store writes.");

            // Append a new api_req_started to task-1 -> only 1 new event read/inserted.
            CcWriteUiMessages(
                task1UiPath,
                [
                    (1766224790000L, "say", "text", fourMiBBody),
                    (1766224800000L, "say", "api_req_started", apiReq1Text),
                    (1766224860000L, "say", "api_req_started", apiReq2Text),
                    (1766224920000L, "say", "api_req_started", apiReq3Text)
                ]);
            store.ResetCounts();
            clockMs += 5_000;
            var collectAppend = await clineCollector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(10), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collectAppend.EventsRead == 1
                && collectAppend.EventsInserted == 1
                && store.UpsertCheckpointsCalls == 0,
                $"Appending one api_req_started must yield 1 event without premature checkpoint flush: {collectAppend}");

            var overviewBeforeTrunc = await realStore.GetUsageOverviewAsync().ConfigureAwait(false);
            CcExpect(overviewBeforeTrunc.IsExactConserved, "Overview exact tokens must be conserved before truncation.");

            // Truncate/rewrite task-1 back to only the first api_req_started -> resets cleanly, 0 double-count.
            CcWriteUiMessages(
                task1UiPath,
                [
                    (1766224800000L, "say", "api_req_started", apiReq1Text)
                ]);
            store.ResetCounts();
            clockMs += 5_000;
            var collectTrunc = await clineCollector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(15), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collectTrunc.EventsRead == 1
                && collectTrunc.EventsInserted == 0,
                $"Truncated/rewritten task-1 must reset cleanly without double-counting existing EventKey: {collectTrunc}");

            var overviewAfterTrunc = await realStore.GetUsageOverviewAsync().ConfigureAwait(false);
            CcExpect(
                overviewAfterTrunc.GlobalExactTokens == overviewBeforeTrunc.GlobalExactTokens
                && overviewAfterTrunc.IsExactConserved,
                "Truncation reset must not change conserved exact totals.");

            // 30s checkpoint coalescing flush, then 60 consecutive idle rounds with 0 store writes.
            store.ResetCounts();
            clockMs += 20_000;
            var collectFlush = await clineCollector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(35), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collectFlush.CheckpointsUpdated >= 1 && store.UpsertCheckpointsCalls == 1,
                $"Dirty checkpoints must flush once >= 30s elapsed, got updated={collectFlush.CheckpointsUpdated}, calls={store.UpsertCheckpointsCalls}");

            store.ResetCounts();
            for (var i = 1; i <= 60; i++)
            {
                clockMs += 30_000;
                var idle = await clineCollector.CollectOnceAsync(
                    new HarnessCollectContext(now.AddSeconds(35 + (i * 30)), store, discovery, probe)).ConfigureAwait(false);
                CcExpect(idle.EventsRead == 0 && idle.CheckpointsUpdated == 0, $"Idle round {i} emitted unexpected data.");
            }

            CcExpect(
                store.UpsertUsageEventsCalls == 0 && store.UpsertCheckpointsCalls == 0,
                $"60 idle rounds must perform 0 store writes, got events={store.UpsertUsageEventsCalls}, checkpoints={store.UpsertCheckpointsCalls}");

            // Roo Code fixture.
            var rooStorage = Path.Combine(root, "globalStorage", ClineRooCollector.RooCodeExtensionId);
            var rooTaskDir = Path.Combine(rooStorage, "tasks", "task-roo");
            Directory.CreateDirectory(rooTaskDir);
            CcWriteUiMessages(
                Path.Combine(rooTaskDir, "ui_messages.json"),
                [
                    (1766224800000L, "say", "api_req_started", """{"tokensIn":800,"tokensOut":150,"cacheWrites":50,"cacheReads":250,"cost":0.005}""")
                ]);
            await File.WriteAllTextAsync(
                Path.Combine(rooTaskDir, "task_metadata.json"),
                """{"model":"claude-sonnet-4","apiProvider":"anthropic"}""").ConfigureAwait(false);

            await using var rooCollector = new ClineRooCollector(
                HarnessIds.RooCode,
                new ClineRooCollectorOptions
                {
                    GlobalStorageRootOverrides = [rooStorage]
                });
            CcExpect(rooCollector.DisplayName == "Roo Code", "RooCode collector DisplayName must be 'Roo Code'.");
            var rooProbe = await rooCollector.ProbeAsync(discovery).ConfigureAwait(false);
            var rooCollect = await rooCollector.CollectOnceAsync(
                new HarnessCollectContext(now, store, discovery, rooProbe)).ConfigureAwait(false);
            CcExpect(rooCollect.EventsRead == 1 && rooCollect.EventsInserted == 1, $"Roo collect failed: {rooCollect}");
            var rooEvents = await realStore.GetEventsBySessionAsync(HarnessIds.RooCode, "task-roo").ConfigureAwait(false);
            CcExpect(
                rooEvents.Count == 1
                && rooEvents[0].HarnessId == HarnessIds.RooCode
                && rooEvents[0].BillingProviderId == BillingProviderIds.Anthropic
                && rooEvents[0].FreshInputTokens == 500
                && rooEvents[0].CachedInputTokens == 250
                && rooEvents[0].CacheWrite5mTokens == 50
                && rooEvents[0].OutputTokens == 150
                && rooEvents[0].TotalTokens == 950
                && rooEvents[0].Exactness == HarnessExactness.Exact,
                "Roo Code event fields did not match expected contract.");

            // 10 MiB streaming allocation budget test (containing 4 MiB single text body + oversized >64 KiB api_req_started).
            var tenMiBPath = Path.Combine(root, "ten-mib-ui-messages.json");
            CcWriteTenMiBStreamingFixture(tenMiBPath);
            CcExpect(new FileInfo(tenMiBPath).Length >= 10L * 1024 * 1024, "Streaming fixture must be at least 10 MiB.");

            // Warm up once before measuring managed allocations.
            var warmupCount = 0;
            using (var warmupStream = File.OpenRead(tenMiBPath))
            {
                var warmupResult = ClineRooCollector.ParseUiMessages(
                    warmupStream,
                    rec =>
                    {
                        if (rec.HasUsage && !rec.IsInvalidOrTruncated)
                        {
                            warmupCount++;
                        }
                    });
                CcExpect(
                    warmupResult.Succeeded && warmupCount == 2 && warmupResult.SkippedInvalidApiReqCount == 1,
                    $"10 MiB warmup parse unexpected: {warmupResult}, valid={warmupCount}");
            }

            var measuredCount = 0;
            ClineRooCollector.ClineUiMessagesParseResult measuredResult;
            long allocatedBytes;
            using (var measuredStream = File.OpenRead(tenMiBPath))
            {
                var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
                measuredResult = ClineRooCollector.ParseUiMessages(
                    measuredStream,
                    rec =>
                    {
                        if (rec.HasUsage && !rec.IsInvalidOrTruncated)
                        {
                            measuredCount++;
                        }
                    });
                allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
            }

            CcExpect(
                measuredResult.Succeeded
                && measuredCount == 2
                && measuredResult.SkippedInvalidApiReqCount == 1
                && allocatedBytes < 1_048_576L,
                $"10 MiB streaming parse exceeded < 1 MiB budget or failed: result={measuredResult}, valid={measuredCount}, alloc={allocatedBytes} bytes");

            CcVerifyStreamingBoundaries();
            await CcVerifyPendingRequestsAsync(root, store, realStore, discovery).ConfigureAwait(false);

            // A persisted cursor must survive restart without replaying previous turns.
            await using var restarted = new ClineRooCollector(HarnessIds.Cline,
                new ClineRooCollectorOptions { GlobalStorageRootOverrides = [clineStorage] });
            store.ResetCounts();
            var afterRestart = await restarted.CollectOnceAsync(
                new HarnessCollectContext(now.AddHours(1), store, discovery, probe, FullScan: true)).ConfigureAwait(false);
            var truncatedCheckpoint = await realStore.GetCheckpointAsync(HarnessIds.Cline, task1UiPath).ConfigureAwait(false);
            CcExpect(afterRestart.EventsRead == 0 && store.GetCheckpointCalls == 2
                && store.UpsertUsageEventsCalls == 0 && store.UpsertCheckpointsCalls == 0
                && truncatedCheckpoint is { RecordsSeen: 1, Completed: true }
                && truncatedCheckpoint.FileLength == new FileInfo(task1UiPath).Length
                && truncatedCheckpoint.CursorToken?.StartsWith("count:1:last:1766224800000:", StringComparison.Ordinal) == true,
                "A truncated file must persist its reset prefix and resume without writes.");

            // LRU <= 64 cap check across 66 tasks.
            var lruStorage = Path.Combine(root, "lru-storage");
            for (var i = 0; i < 66; i++)
            {
                var dir = Path.Combine(lruStorage, "tasks", $"task-{i:D3}");
                Directory.CreateDirectory(dir);
                CcWriteUiMessages(
                    Path.Combine(dir, "ui_messages.json"),
                    [(1766224800000L + i, "say", "api_req_started", """{"tokensIn":10,"tokensOut":5,"cacheWrites":0,"cacheReads":0}""")]);
            }

            await using var lruCollector = new ClineRooCollector(
                HarnessIds.Cline,
                new ClineRooCollectorOptions { GlobalStorageRootOverrides = [lruStorage] });
            var lruProbe = await lruCollector.ProbeAsync(discovery).ConfigureAwait(false);
            _ = await lruCollector.CollectOnceAsync(new HarnessCollectContext(now, store, discovery, lruProbe)).ConfigureAwait(false);
            CcExpect(
                lruCollector.CachedSessionCount <= 64,
                $"ClineRooCollector LRU cache must stay <= 64, got {lruCollector.CachedSessionCount}");

            store.ResetCounts();
            var revisit = await lruCollector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(1), store, discovery, lruProbe, FullScan: true)).ConfigureAwait(false);
            CcExpect(revisit.EventsRead == 0 && store.TotalCalls == 0 && lruCollector.CachedSessionCount <= 64,
                "Eviction must not replay a dirty task or reload its old checkpoint.");

            // Multi-host IDE + WSL candidate path verification (pure string, no UNC I/O).
            await using var candidateCollector = new ClineRooCollector(HarnessIds.Cline);
            var multiHostDiscovery = new HarnessDiscoveryContext(
                NowUtc: now,
                UserProfileDirectory: Path.Combine(root, "user"),
                LocalAppDataDirectory: Path.Combine(root, "local"),
                RoamingAppDataDirectory: Path.Combine(root, "roaming"),
                WslHomes: [new WslDistroHome("Ubuntu", @"\\wsl.localhost\Ubuntu\home\dev", IsReachable: true)],
                KnownProjectRoots: [],
                DisabledHarnesses: new HashSet<string>(StringComparer.Ordinal));
            var candidates = candidateCollector.BuildCandidateRoots(multiHostDiscovery);
            CcExpect(
                candidates.Any(static c => c.HostIde == "Code" && c.PlatformEnv == HarnessPlatformEnvs.Windows)
                && candidates.Any(static c => c.HostIde == "Code - Insiders" && c.PlatformEnv == HarnessPlatformEnvs.Windows)
                && candidates.Any(static c => c.HostIde == "Cursor" && c.PlatformEnv == HarnessPlatformEnvs.Windows)
                && candidates.Any(static c => c.HostIde == "Windsurf" && c.PlatformEnv == HarnessPlatformEnvs.Windows)
                && candidates.Any(static c => c.StorageRoot == @"\\wsl.localhost\Ubuntu\home\dev\.vscode-server\data\User\globalStorage\saoudrizwan.claude-dev" && c.PlatformEnv == HarnessPlatformEnvs.Wsl)
                && candidates.Any(static c => c.StorageRoot == @"\\wsl.localhost\Ubuntu\home\dev\.cursor-server\data\User\globalStorage\saoudrizwan.claude-dev" && c.PlatformEnv == HarnessPlatformEnvs.Wsl),
                "Cline candidate roots must cover all 4 Windows host IDEs plus WSL .vscode-server and .cursor-server.");
        }
        finally
        {
            CcCleanupTempRoot(root);
        }
    }

    private static void CcVerifyStreamingBoundaries()
    {
        const string Prefix = """{"tokensIn":81,"tokensOut":9,"request":""";
        var exact = Prefix + "\"" + new string('x', 64 * 1024 - Prefix.Length - 3) + "\"}";
        var over = exact.Insert(exact.Length - 2, "y");
        var data = JsonSerializer.SerializeToUtf8Bytes(new object[]
        {
            new { text = exact, ts = "2026-12-20T10:00:00Z", say = "api_req_started" },
            new { say = "api_req_started", text = over },
            new { type = "ask", say = "api_req_started", text = exact },
            new { say = "text", text = exact, diff = new[] { new { text = exact } } },
            new { say = "api_req_started", text = """{"tokensIn":true,"tokensOut":"20","cacheReads":-1}""" },
            new { say = "api_req_started", text = """{"tokensIn":8,"tokensOut":-1,"cost":-0.001}""" },
            new { say = "api_req_started", text = """{"cacheReads":5}""" },
            new { say = "api_req_started", text = """{"cacheWrites":3}""" }
        });
        var records = new List<ClineRooCollector.ClineApiRequestRecord>();
        using var stream = new MemoryStream(data, writable: false);
        var parsed = ClineRooCollector.ParseUiMessages(stream, records.Add);
        CcExpect(parsed.Succeeded && parsed.TotalApiReqStartedCount == 6 && parsed.SkippedInvalidApiReqCount == 1
            && parsed.HasPendingApiReq && records.Count == 6 && records[0].HasValidTimestamp
            && records[0].TokensIn == 81 && records[0].TokensOut == 9
            && records[1].IsInvalidOrTruncated && !records[1].HasUsage && !records[2].HasUsage
            && records[3].TokensIn == 8 && records[3].TokensOut is null && records[3].CostUsd is null
            && records[4].HasUsage && records[5].HasUsage,
            "Limit decoded text to 64 KiB, accept out-of-order fields and reject non-numeric or negative counts.");
    }

    private static async Task CcVerifyPendingRequestsAsync(string root, ClineCursorRecordingStore store,
        HarnessUsageStore realStore, HarnessDiscoveryContext discovery)
    {
        var storage = Path.Combine(root, "pending");
        var task = Directory.CreateDirectory(Path.Combine(storage, "tasks", "pending-task"));
        var path = Path.Combine(task.FullName, "ui_messages.json");
        await File.WriteAllTextAsync(Path.Combine(task.FullName, "task_metadata.json"),
            """{"model_usage":[{"model_id":"claude-sonnet-4","model_provider_id":"openrouter"}]}""").ConfigureAwait(false);
        const string Pending = """{"request":"running"}""";
        const string Placeholder = """{"tokensIn":0,"tokensOut":0,"cacheReads":0,"cacheWrites":0}""";
        const string Done = """{"tokensIn":25,"tokensOut":4,"requestId":"req-done","model":"gpt-4.1","provider":"openai"}""";
        const string Later = """{"tokensIn":9,"tokensOut":3,"cacheReads":1,"cacheWrites":0}""";
        CcWriteUiMessages(path, [(1, "say", "api_req_started", Pending), (2, "say", "api_req_started", Later)]);
        await using var collector = new ClineRooCollector(HarnessIds.Cline, new ClineRooCollectorOptions
        {
            GlobalStorageRootOverrides = [storage],
            CheckpointFlushInterval = TimeSpan.Zero
        });
        var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
        var context = new HarnessCollectContext(discovery.NowUtc, store, discovery, probe);
        store.ResetCounts();
        store.FailNextUsageWrite = true;
        try
        {
            await collector.CollectOnceAsync(context).ConfigureAwait(false);
            throw new InvalidOperationException("Expected the injected store failure.");
        }
        catch (IOException) { }
        CcExpect(store.UpsertCheckpointsCalls == 0, "A failed event write must not advance the checkpoint.");
        var retry = await collector.CollectOnceAsync(context).ConfigureAwait(false);
        var pending = await realStore.GetCheckpointAsync(HarnessIds.Cline, path).ConfigureAwait(false);
        var later = await realStore.GetEventByKeyAsync("cline:windows:pending-task:1:2").ConfigureAwait(false);
        CcExpect(retry.EventsRead == 1 && retry.EventsInserted == 1
            && later is { ModelRaw: "claude-sonnet-4", BillingProviderId: "openrouter" }
            && pending is { Completed: false, RecordsSeen: 0 },
            "A later completed request must survive a gap without advancing the settled prefix.");

        CcWriteUiMessages(path, [(1, "say", "api_req_started", Placeholder), (2, "say", "api_req_started", Later)]);
        store.ResetCounts();
        var placeholder = await collector.CollectOnceAsync(context).ConfigureAwait(false);
        var unsettled = await realStore.GetCheckpointAsync(HarnessIds.Cline, path).ConfigureAwait(false);
        CcExpect(placeholder is { EventsRead: 0, ErrorCode: null } && store.UpsertUsageEventsCalls == 0
            && unsettled is { Completed: false, RecordsSeen: 0 } && unsettled.ByteOffset == new FileInfo(path).Length
            && await realStore.GetEventByKeyAsync("cline:windows:pending-task:0:1").ConfigureAwait(false) is null,
            "All-zero Cline counts must leave the request pending without reserving its event key.");

        CcWriteUiMessages(path, [(1, "say", "api_req_started", Done), (2, "say", "api_req_started", Later)]);
        var completed = await collector.CollectOnceAsync(context).ConfigureAwait(false);
        var saved = await realStore.GetCheckpointAsync(HarnessIds.Cline, path).ConfigureAwait(false);
        var finished = await realStore.GetEventByKeyAsync("cline:windows:pending-task:0:1").ConfigureAwait(false);
        CcExpect(completed.EventsRead == 1 && completed.EventsInserted == 1
            && saved is { Completed: true, RecordsSeen: 2 } && saved.ByteOffset == new FileInfo(path).Length
            && finished is { ResponseId: "req-done", BillingProviderId: "openai", ModelRaw: "gpt-4.1", TotalTokens: 29 },
            "Finishing a pending request must not replay the settled turn after it.");
    }

    private static async Task ClineTieringAndFailureAsync()
    {
        var root = CcCreateTempRoot("cline-tiering");
        try
        {
            var dbPath = Path.Combine(root, "tokenscope.db");
            var realStore = new HarnessUsageStore(dbPath);
            var store = new ClineCursorRecordingStore(realStore);

            var storage = Path.Combine(root, "globalStorage", ClineRooCollector.ClineExtensionId);
            var hotDir = Path.Combine(storage, "tasks", "task-hot");
            var coldDir = Path.Combine(storage, "tasks", "task-cold");
            var coldNamedDir = Path.Combine(storage, "tasks", "task-cold-named");
            Directory.CreateDirectory(hotDir);
            Directory.CreateDirectory(coldDir);
            Directory.CreateDirectory(coldNamedDir);

            var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
            var hotUi = Path.Combine(hotDir, "ui_messages.json");
            var coldUi = Path.Combine(coldDir, "ui_messages.json");
            var coldNamedUi = Path.Combine(coldNamedDir, "ui_messages.json");

            const string Req1 = """{"tokensIn":100,"tokensOut":20,"cacheWrites":0,"cacheReads":0}""";
            const string Req2 = """{"tokensIn":200,"tokensOut":40,"cacheWrites":0,"cacheReads":0}""";
            const string Req3 = """{"tokensIn":300,"tokensOut":60,"cacheWrites":0,"cacheReads":0}""";

            CcWriteUiMessages(hotUi, [(1766224800000L, "say", "api_req_started", Req1)]);
            CcWriteUiMessages(coldUi, [(1766224800000L, "say", "api_req_started", Req1)]);
            CcWriteUiMessages(coldNamedUi, [(1766224800000L, "say", "api_req_started", Req1)]);
            File.SetLastWriteTimeUtc(hotUi, now.AddMinutes(-1).UtcDateTime);
            File.SetLastWriteTimeUtc(coldUi, now.AddMinutes(-30).UtcDateTime);
            File.SetLastWriteTimeUtc(coldNamedUi, now.AddMinutes(-30).UtcDateTime);

            var clockMs = 0L;
            await using var collector = new ClineRooCollector(
                HarnessIds.Cline,
                new ClineRooCollectorOptions
                {
                    GlobalStorageRootOverrides = [storage],
                    ColdFileTiering = true,
                    MonotonicMilliseconds = () => clockMs,
                    FullScanInterval = TimeSpan.FromSeconds(30),
                    HotWindow = TimeSpan.FromMinutes(10),
                    CheckpointFlushInterval = TimeSpan.FromMinutes(10)
                });

            var discovery = CcCreateDiscovery(now);
            var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);

            // Round 1 (t=0ms): first round is Full, reads all 3 files.
            var r1 = await collector.CollectOnceAsync(new HarnessCollectContext(now, store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                r1.EventsRead == 3 && collector.DirectoryEnumerationCount == 1,
                $"First round must be Full and read 3 events, got {r1}, enumCount={collector.DirectoryEnumerationCount}");

            // Round 2 (t=30_000ms): Full round with no reads settles cold files out of the hot set (Contract #6).
            clockMs = 30_000L;
            store.ResetCounts();
            var r2 = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(30), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                r2.EventsRead == 0
                && collector.DirectoryEnumerationCount == 2
                && store.UpsertUsageEventsCalls == 0
                && store.UpsertCheckpointsCalls == 0,
                "Second full round with no changes must emit 0 events and 0 store writes.");

            // Hot round at t=35_000ms (< 30s): create a brand new task -> NOT visible until next Full round.
            var newTaskDir = Path.Combine(storage, "tasks", "task-new");
            Directory.CreateDirectory(newTaskDir);
            CcWriteUiMessages(
                Path.Combine(newTaskDir, "ui_messages.json"),
                [(1766224810000L, "say", "api_req_started", Req1)]);

            clockMs = 35_000L;
            var rHotNew = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(35), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rHotNew.EventsRead == 0 && collector.DirectoryEnumerationCount == 2,
                $"Hot round must not enumerate directories or discover new task before 30s interval: {rHotNew}, enumCount={collector.DirectoryEnumerationCount}");

            // Hot round at t=40_000ms: append to hot file -> read immediately without directory enumeration.
            CcWriteUiMessages(
                hotUi,
                [
                    (1766224800000L, "say", "api_req_started", Req1),
                    (1766224820000L, "say", "api_req_started", Req2)
                ]);
            File.SetLastWriteTimeUtc(hotUi, now.AddSeconds(40).UtcDateTime);

            clockMs = 40_000L;
            var rHotAppend = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(40), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rHotAppend.EventsRead == 1 && collector.DirectoryEnumerationCount == 2,
                $"Hot file append must be read during hot round without directory enumeration: {rHotAppend}, enumCount={collector.DirectoryEnumerationCount}");

            // Hot round at t=45_000ms: append to cold file -> deferred until Full round.
            CcWriteUiMessages(
                coldUi,
                [
                    (1766224800000L, "say", "api_req_started", Req1),
                    (1766224830000L, "say", "api_req_started", Req2)
                ]);
            File.SetLastWriteTimeUtc(coldUi, now.AddMinutes(-25).UtcDateTime);

            clockMs = 45_000L;
            var rColdDeferred = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(45), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rColdDeferred.EventsRead == 0 && collector.DirectoryEnumerationCount == 2,
                "Cold file append must be deferred until next full round.");

            // Named cold file (Contract #4) is picked up during hot round without directory enumeration.
            CcWriteUiMessages(
                coldNamedUi,
                [
                    (1766224800000L, "say", "api_req_started", Req1),
                    (1766224835000L, "say", "api_req_started", Req2)
                ]);
            collector.NameTaskFile(coldNamedUi);
            clockMs = 50_000L;
            var rNamed = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(50), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rNamed.EventsRead == 1 && collector.DirectoryEnumerationCount == 2,
                $"Named cold file must be read on hot round without enumerating directories: {rNamed}");

            // At t=60_000ms: Full round discovers task-new AND coldUi's deferred append (2 events).
            clockMs = 60_000L;
            var rFullDiscover = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(60), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rFullDiscover.EventsRead == 2 && collector.DirectoryEnumerationCount == 3,
                $"Full round at 30s interval must discover new task + cold append (2 events), got {rFullDiscover}, enumCount={collector.DirectoryEnumerationCount}");

            // Clock rollback (Contract #7): 65_000 -> 10_000 forces Full round.
            clockMs = 10_000L;
            var rRollback = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(65), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rRollback.EventsRead == 0 && collector.DirectoryEnumerationCount == 4,
                $"Monotonic clock rollback must trigger a Full round, enumCount={collector.DirectoryEnumerationCount}");

            // Truncated/corrupt JSON on hot file -> Unfinished + RequireFull, no crash, old cache preserved!
            await File.WriteAllTextAsync(hotUi, """[{"ts":1766224800000,"type":"say","say":"api_req_started","text":"{\"tokensIn\":100""").ConfigureAwait(false);
            File.SetLastWriteTimeUtc(hotUi, now.AddSeconds(70).UtcDateTime);

            clockMs = 15_000L;
            store.ResetCounts();
            var rBroken = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(70), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rBroken.EventsRead == 0
                && rBroken.ErrorCode == "json_parse_failed"
                && store.UpsertUsageEventsCalls == 0
                && store.UpsertCheckpointsCalls == 0,
                $"Truncated JSON must fail gracefully with 0 writes: {rBroken}");

            clockMs = 16_000L;
            var stillBroken = await collector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(71), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(stillBroken.ErrorCode == "json_parse_failed" && collector.IsUnfinished(hotUi)
                && collector.DirectoryEnumerationCount == 5 && store.TotalCalls == 0,
                "The forced full round must retain the unfinished task and its last good checkpoint.");

            // The first complete snapshot after repair must resume from the prior prefix.
            CcWriteUiMessages(
                hotUi,
                [
                    (1766224800000L, "say", "api_req_started", Req1),
                    (1766224820000L, "say", "api_req_started", Req2),
                    (1766224890000L, "say", "api_req_started", Req3)
                ]);
            File.SetLastWriteTimeUtc(hotUi, now.AddSeconds(72).UtcDateTime);

            clockMs = 17_000L;
            var rRecovered = await collector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(72), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                rRecovered.EventsRead == 1
                && rRecovered.EventsInserted == 1
                && rRecovered.ErrorCode is null
                && collector.DirectoryEnumerationCount == 6 && !collector.IsUnfinished(hotUi),
                $"Recovery after truncated JSON must run Full round and preserve prior cache (1 new event), got {rRecovered}, enumCount={collector.DirectoryEnumerationCount}");

            // Replace a request but preserve both size and mtime.
            var originalTime = File.GetLastWriteTimeUtc(hotUi);
            var originalLength = new FileInfo(hotUi).Length;
            CcWriteUiMessages(hotUi,
                [(1766224800000L, "say", "api_req_started", Req1),
                 (1766224820000L, "say", "api_req_started", Req2),
                 (1766224891000L, "say", "api_req_started", Req3)]);
            File.SetLastWriteTimeUtc(hotUi, originalTime);
            var replaced = await collector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(73), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(new FileInfo(hotUi).Length == originalLength && replaced.EventsRead == 3 && replaced.EventsInserted == 1,
                $"Equal-size rewrite with preserved mtime must reset and deduplicate stable keys: {replaced}");

            File.Delete(hotUi);
            var missing = await collector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(74), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(missing.EventsRead == 0 && collector.DirectoryEnumerationCount == 6,
                "A missing hot file cannot trigger directory enumeration in the current round.");
            var afterMissing = await collector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(75), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(afterMissing.EventsRead == 0 && collector.DirectoryEnumerationCount == 7,
                "A missing hot file must force the next full scan.");

            // ColdFileTiering = false must run Full scan on every round.
            await using var fullOnlyCollector = new ClineRooCollector(
                HarnessIds.Cline,
                new ClineRooCollectorOptions
                {
                    GlobalStorageRootOverrides = [storage],
                    ColdFileTiering = false,
                    MonotonicMilliseconds = () => 1_000L
                });
            _ = await fullOnlyCollector.CollectOnceAsync(new HarnessCollectContext(now, store, discovery, probe)).ConfigureAwait(false);
            _ = await fullOnlyCollector.CollectOnceAsync(new HarnessCollectContext(now.AddSeconds(1), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                fullOnlyCollector.DirectoryEnumerationCount == 2,
                $"ColdFileTiering=false must run Full scan every pass, got enumCount={fullOnlyCollector.DirectoryEnumerationCount}");
        }
        finally
        {
            CcCleanupTempRoot(root);
        }
    }

    private static async Task CursorRowIdIncrementalFixtureAsync()
    {
        var root = CcCreateTempRoot("cursor-rowid");
        try
        {
            var tokenScopeDbPath = Path.Combine(root, "tokenscope.db");
            // Keep a real WAL open so an absent log cannot pass the no-growth assertion.
            using var walConnection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tokenScopeDbPath, Pooling = false
            }.ToString());
            walConnection.Open();
            using (var walCommand = walConnection.CreateCommand())
            {
                walCommand.CommandText = "PRAGMA journal_mode=WAL;";
                CcExpect(walCommand.ExecuteScalar() is "wal", "The fixture store must run in WAL mode.");
            }
            var realStore = new HarnessUsageStore(tokenScopeDbPath);
            var store = new ClineCursorRecordingStore(realStore);

            var vscdbPath = Path.Combine(root, "state.vscdb");
            CcExecuteSqliteNonQuery(
                vscdbPath,
                """
                CREATE TABLE cursorDiskKV (
                    key TEXT UNIQUE,
                    value BLOB
                );
                """);

            const string Bubble1Json =
                """{"type":2,"tokenCount":{"inputTokens":1000,"outputTokens":200,"cacheReadTokens":300,"cacheWriteTokens":100},"modelConfig":{"modelName":"claude-3.7-sonnet"},"createdAt":"2026-12-20T10:00:00Z"}""";
            const string Bubble2Json =
                """{"type":2,"usageData":{"inputTokens":500,"outputTokens":50},"modelInfo":{"modelName":"gpt-4.1"},"timestamp":1766224860000}""";
            const string Bubble3Json =
                """{"type":1,"text":"user prompt with no usage","createdAt":"2026-12-20T10:02:00Z"}""";
            var bigComposerJson = """{"composerId":"comp-1","conversation":" """ + new string('X', 512 * 1024) + """ "}""";

            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:b1", Bubble1Json, asUtf8Blob: false);
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:b2", Bubble2Json, asUtf8Blob: true);
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:b3", Bubble3Json, asUtf8Blob: false);
            CcInsertCursorKvRow(vscdbPath, "composerData:comp-1", bigComposerJson, asUtf8Blob: false);

            var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
            var discovery = CcCreateDiscovery(now);

            await using var collector = new CursorUsageCollector(new CursorUsageCollectorOptions
            {
                DatabasePathOverride = vscdbPath,
                CheckpointFlushInterval = TimeSpan.FromSeconds(30)
            });

            var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
            CcExpect(
                probe.HarnessId == HarnessIds.Cursor
                && probe.InstanceSlot == "windows"
                && probe.PlatformEnv == HarnessPlatformEnvs.Windows
                && probe.InstallState is HarnessInstallState.InstalledIdle or HarnessInstallState.Active
                && collector.SqliteOpenCount == 0,
                $"Cursor ProbeAsync must not open SQLite: probe={probe}, openCount={collector.SqliteOpenCount}");

            // Collect #1: reads b1 (Exact) and b2 (Partial), skips b3 and composerData.
            var collect1 = await collector.CollectOnceAsync(
                new HarnessCollectContext(now, store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collect1.EventsRead == 2
                && collect1.EventsInserted == 2
                && collect1.ErrorCode is null
                && collect1.CheckpointsUpdated == 0
                && collector.SqliteOpenCount == 1,
                $"Cursor first collect unexpected: {collect1}, openCount={collector.SqliteOpenCount}");

            var events = await realStore.GetEventsBySessionAsync(HarnessIds.Cursor, "comp-1").ConfigureAwait(false);
            CcExpect(events.Count == 2, $"Expected 2 Cursor events for comp-1, got {events.Count}");

            var b1 = events.Single(static e => e.TurnId == "b1");
            CcExpect(
                b1.HarnessId == HarnessIds.Cursor
                && b1.HarnessSourceTier == HarnessSourceTier.WrapperHarnessTurn
                && b1.BillingProviderId == BillingProviderIds.Anthropic
                && b1.BillingMode == BillingMode.ApiMetered
                && b1.QuotaPoolRef is null
                && b1.SessionId == "comp-1"
                && b1.TurnId == "b1"
                && b1.ModelRaw == "claude-3.7-sonnet"
                && b1.FreshInputTokens == 600
                && b1.CachedInputTokens == 300
                && b1.CacheWrite5mTokens == 100
                && b1.CacheWrite1hTokens == 0
                && b1.OutputTokens == 200
                && b1.TotalTokens == 1_200
                && b1.CostUsd is null
                && b1.Exactness == HarnessExactness.Exact
                && b1.SourcePosition == "rowid:1",
                $"Cursor b1 event mismatch: {b1}");

            var b2 = events.Single(static e => e.TurnId == "b2");
            CcExpect(
                b2.BillingProviderId == BillingProviderIds.OpenAi
                && b2.FreshInputTokens == 500
                && b2.CachedInputTokens == 0
                && b2.CacheWrite5mTokens == 0
                && b2.OutputTokens == 50
                && b2.TotalTokens == 550
                && b2.Exactness == HarnessExactness.Partial
                && b2.SourcePosition == "rowid:2",
                $"Cursor b2 event mismatch: {b2}");

            var overview = await realStore.GetUsageOverviewAsync().ConfigureAwait(false);
            CcExpect(overview.IsExactConserved, "Cursor usage overview must be exact-conserved.");

            // Flush initial dirty checkpoint at +30s (same signature -> 0 new SQLite opens!).
            store.ResetCounts();
            var flushPass = await collector.CollectOnceAsync(
                new HarnessCollectContext(now.AddSeconds(30), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                flushPass.EventsRead == 0
                && flushPass.CheckpointsUpdated == 1
                && collector.SqliteOpenCount == 1
                && store.UpsertUsageEventsCalls == 0
                && store.UpsertCheckpointsCalls == 1,
                $"Expected single 30s checkpoint flush without reopening SQLite: {flushPass}, opens={collector.SqliteOpenCount}");

            // 60 consecutive idle rounds with same signature: 0 SQLite opens, 0 store writes, WAL does not grow.
            var walPath = tokenScopeDbPath + "-wal";
            var walSizeBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
            store.ResetCounts();
            for (var i = 1; i <= 60; i++)
            {
                var idle = await collector.CollectOnceAsync(
                    new HarnessCollectContext(now.AddSeconds(30 + (i * 30)), store, discovery, probe)).ConfigureAwait(false);
                CcExpect(
                    idle.EventsRead == 0 && idle.CheckpointsUpdated == 0 && idle.ErrorCode is null,
                    $"Cursor idle round {i} returned unexpected result: {idle}");
            }

            var walSizeAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
            CcExpect(
                collector.SqliteOpenCount == 1
                && store.UpsertUsageEventsCalls == 0
                && store.UpsertCheckpointsCalls == 0
                && walSizeBefore > 0 && walSizeAfter == walSizeBefore,
                $"60 idle rounds violated zero-reopen/zero-write budget: opens={collector.SqliteOpenCount}, evCalls={store.UpsertUsageEventsCalls}, cpCalls={store.UpsertCheckpointsCalls}, walBefore={walSizeBefore}, walAfter={walSizeAfter}");

            // Insert rowid 5 (bubbleId:comp-1:b4) -> only b4 is read with SourcePosition == "rowid:5".
            const string Bubble4Json =
                """{"type":2,"tokenCount":{"inputTokens":400,"outputTokens":100,"cacheReadTokens":100,"cacheWriteTokens":50},"modelConfig":{"modelName":"claude-3.7-sonnet"},"createdAt":"2026-12-20T10:05:00Z"}""";
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:b4", Bubble4Json, asUtf8Blob: false);

            store.ResetCounts();
            var collectIncremental = await collector.CollectOnceAsync(
                new HarnessCollectContext(now.AddMinutes(40), store, discovery, probe)).ConfigureAwait(false);
            CcExpect(
                collectIncremental.EventsRead == 1
                && collectIncremental.EventsInserted == 1
                && collector.SqliteOpenCount == 2,
                $"Incremental insert must read only 1 new bubble: {collectIncremental}, opens={collector.SqliteOpenCount}");

            var b4 = await realStore.GetEventByKeyAsync("cursor:windows:comp-1:b4").ConfigureAwait(false);
            CcExpect(
                b4 is not null
                && b4.SourcePosition == "rowid:5"
                && b4.FreshInputTokens == 250
                && b4.CachedInputTokens == 100
                && b4.CacheWrite5mTokens == 50
                && b4.OutputTokens == 100
                && b4.TotalTokens == 500,
                $"Incremental b4 event mismatch: {b4}");

            // Dispose flushes the dirty checkpoint (rowid:5) and holds no external SQLite pool handle.
            await collector.DisposeAsync().ConfigureAwait(false);
            var savedCheckpoint = await realStore.GetCheckpointAsync(HarnessIds.Cursor, vscdbPath).ConfigureAwait(false);
            CcExpect(
                savedCheckpoint is not null
                && savedCheckpoint.CursorToken == "rowid:5"
                && savedCheckpoint.RecordsSeen == 3,
                $"DisposeAsync must flush updated Cursor checkpoint to rowid:5, got {savedCheckpoint}");

            // A new collector must resume at rowid 5. A one-row budget makes
            // malformed rows, the final full page, and retry behavior observable.
            CcInsertCursorKvRow(vscdbPath, "bubbleId:invalid:key:extra", Bubble4Json, asUtf8Blob: false);
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:broken", "{", asUtf8Blob: false);
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:missing-time",
                """{"tokenCount":{"inputTokens":1,"outputTokens":2},"createdAt":"not-a-date"}""", asUtf8Blob: false);
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:wrong-type",
                """{"tokenCount":{"inputTokens":true,"outputTokens":"2"},"timestamp":1766224860000}""", asUtf8Blob: false);
            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:b5",
                """{"tokenCount":{"inputTokens":true},"usageData":{"inputTokens":40,"outputTokens":5},"providerName":"openrouter","timestamp":1766224860000}""",
                asUtf8Blob: true);
            await using var resumed = new CursorUsageCollector(new CursorUsageCollectorOptions
            {
                DatabasePathOverride = vscdbPath, MaxRowsPerBatch = 1, MaxBatchesPerCollect = 1,
                CheckpointFlushInterval = TimeSpan.Zero
            });
            store.ResetCounts();
            var resumeContext = new HarnessCollectContext(now.AddHours(1), store, discovery, probe);
            for (var id = 6; id <= 9; id++)
            {
                var skipped = await resumed.CollectOnceAsync(resumeContext).ConfigureAwait(false);
                var cursor = await realStore.GetCheckpointAsync(HarnessIds.Cursor, vscdbPath).ConfigureAwait(false);
                CcExpect(skipped.EventsRead == 0 && skipped.ErrorCode is null && cursor?.CursorToken == $"rowid:{id}"
                    && store.UpsertUsageEventsCalls == 0 && store.GetCheckpointCalls == 1,
                    $"Skipped row {id} must advance the cursor without emitting usage.");
            }

            store.FailNextUsageWrite = true;
            var failed = await resumed.CollectOnceAsync(resumeContext).ConfigureAwait(false);
            var prior = await realStore.GetCheckpointAsync(HarnessIds.Cursor, vscdbPath).ConfigureAwait(false);
            CcExpect(failed.ErrorCode == "io_error" && prior?.CursorToken == "rowid:9",
                "An unsuccessful write must leave the last committed cursor intact.");
            var retried = await resumed.CollectOnceAsync(resumeContext).ConfigureAwait(false);
            var b5 = await realStore.GetEventByKeyAsync("cursor:windows:comp-1:b5").ConfigureAwait(false);
            CcExpect(retried.EventsInserted == 1 && retried.EventsRead == 1
                && b5 is { SourcePosition: "rowid:10", BillingProviderId: "openrouter", TotalTokens: 45 },
                $"The last page must retry and use usageData when tokenCount is invalid: {retried}");
            var opens = resumed.SqliteOpenCount;
            store.ResetCounts();
            var finalIdle = await resumed.CollectOnceAsync(resumeContext).ConfigureAwait(false);
            CcExpect(finalIdle.EventsRead == 0 && resumed.SqliteOpenCount == opens && store.TotalCalls == 0,
                "A full final page must not reopen the database on the next idle pass.");

            CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-1:b_stream",
                """{"type":2,"tokenCount":{"inputTokens":0,"outputTokens":0},"timestamp":1766224920000}""", asUtf8Blob: false);
            var placeholder = await resumed.CollectOnceAsync(resumeContext).ConfigureAwait(false);
            var skippedCursor = await realStore.GetCheckpointAsync(HarnessIds.Cursor, vscdbPath).ConfigureAwait(false);
            const string StreamKey = "cursor:windows:comp-1:b_stream";
            CcExpect(placeholder is { EventsRead: 0, ErrorCode: null } && store.UpsertUsageEventsCalls == 0
                && skippedCursor?.CursorToken == "rowid:11"
                && await realStore.GetEventByKeyAsync(StreamKey).ConfigureAwait(false) is null,
                "A zero-token bubble must advance the rowid cursor without reserving its event key.");
            CcExecuteSqliteNonQuery(vscdbPath, """
                INSERT OR REPLACE INTO cursorDiskKV (key, value) VALUES
                  ('bubbleId:comp-1:b_stream','{"type":2,"tokenCount":{"inputTokens":400,"outputTokens":100},"timestamp":1766224920000}');
                """);
            var completed = await resumed.CollectOnceAsync(resumeContext).ConfigureAwait(false);
            var persisted = await realStore.GetEventByKeyAsync(StreamKey).ConfigureAwait(false);
            CcExpect(completed is { EventsRead: 1, EventsInserted: 1 }
                && persisted is { SourcePosition: "rowid:12", TotalTokens: 500 },
                "Replacing a zero-token Cursor bubble must persist the real counts under the original key.");

            // Verify Pooling=false leaves no file lock on external state.vscdb.
            File.Delete(vscdbPath);
            CcExpect(!File.Exists(vscdbPath), "External state.vscdb must be deletable immediately (Pooling=false).");
        }
        finally
        {
            CcCleanupTempRoot(root);
        }
    }

    private static async Task CursorPartialUpgradeAndInPlaceUpdateFixtureAsync()
    {
        var root = CcCreateTempRoot("cursor-partial-update");
        try
        {
            var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
            var discovery = CcCreateDiscovery(now);

            // 1) Non-zero partial -> INSERT OR REPLACE (new rowid) finalized exact 12, replay & restart.
            {
                var caseDir = Directory.CreateDirectory(Path.Combine(root, "partial-replace")).FullName;
                var store = new HarnessUsageStore(Path.Combine(caseDir, "tokenscope.db"));
                var vscdbPath = Path.Combine(caseDir, "state.vscdb");
                CcExecuteSqliteNonQuery(vscdbPath, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);");
                CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-r:b1",
                    """{"type":2,"tokenCount":{"inputTokens":5,"outputTokens":2},"modelConfig":{"modelName":"claude-3.7-sonnet"},"createdAt":"2026-12-20T10:00:00Z"}""",
                    asUtf8Blob: false);

                var options = new CursorUsageCollectorOptions
                {
                    DatabasePathOverride = vscdbPath,
                    CheckpointFlushInterval = TimeSpan.Zero
                };
                await using (var collector = new CursorUsageCollector(options))
                {
                    var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
                    var ctx = new HarnessCollectContext(now, store, discovery, probe);
                    var first = await collector.CollectOnceAsync(ctx).ConfigureAwait(false);
                    var ov1 = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(first is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                        && ov1.ActiveEventCount == 1 && ov1.GlobalPartialTokens.TotalTokens == 7
                        && ov1.GlobalExactTokens.IsZero,
                        $"Cursor initial partial collect mismatch: {first}, partial={ov1.GlobalPartialTokens.TotalTokens}");

                    CcExecuteSqliteNonQuery(vscdbPath, """
                        INSERT OR REPLACE INTO cursorDiskKV (key, value) VALUES
                          ('bubbleId:comp-r:b1', '{"type":2,"tokenCount":{"inputTokens":10,"outputTokens":2,"cacheReadTokens":3,"cacheWriteTokens":1},"modelConfig":{"modelName":"claude-3.7-sonnet"},"createdAt":"2026-12-20T10:00:00Z"}');
                        """);
                    CcExpect(CcQueryCursorRowId(vscdbPath, "bubbleId:comp-r:b1") == 2,
                        "INSERT OR REPLACE must allocate a new rowid.");

                    var finalized = await collector.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(10) }).ConfigureAwait(false);
                    var row = await store.GetEventByKeyAsync("cursor:windows:comp-r:b1").ConfigureAwait(false);
                    var ov2 = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(finalized is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                        && row is { Exactness: HarnessExactness.Exact, FreshInputTokens: 6, CachedInputTokens: 3, CacheWrite5mTokens: 1, OutputTokens: 2, TotalTokens: 12, SourcePosition: "rowid:2" }
                        && ov2.IsExactConserved && ov2.ActiveEventCount == 1
                        && ov2.GlobalExactTokens.TotalTokens == 12 && ov2.GlobalPartialTokens.IsZero,
                        $"Cursor partial->REPLACE exact upgrade failed: {finalized}, row={row}, exact={ov2.GlobalExactTokens.TotalTokens}, partial={ov2.GlobalPartialTokens.TotalTokens}");

                    var opensBeforeIdle = collector.SqliteOpenCount;
                    var idle = await collector.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(20) }).ConfigureAwait(false);
                    CcExpect(idle is { EventsRead: 0, ErrorCode: null } && collector.SqliteOpenCount == opensBeforeIdle,
                        $"Unchanged Cursor DB after REPLACE finalization reopened SQLite: {idle}, opens={collector.SqliteOpenCount}");
                    var full = await collector.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(30), FullScan = true }).ConfigureAwait(false);
                    CcExpect(full is { EventsRead: 0, ErrorCode: null } && collector.SqliteOpenCount == opensBeforeIdle + 1,
                        $"FullScan after Cursor REPLACE finalization produced duplicate work: {full}");
                }

                await using (var restarted = new CursorUsageCollector(options))
                {
                    var probe = await restarted.ProbeAsync(discovery).ConfigureAwait(false);
                    var afterRestart = await restarted.CollectOnceAsync(
                        new HarnessCollectContext(now.AddMinutes(1), store, discovery, probe)).ConfigureAwait(false);
                    var ov3 = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(afterRestart is { EventsRead: 0, EventsInserted: 0, ErrorCode: null }
                        && ov3.IsExactConserved && ov3.ActiveEventCount == 1
                        && ov3.GlobalExactTokens.TotalTokens == 12 && ov3.GlobalPartialTokens.IsZero,
                        $"Restart after Cursor REPLACE finalization changed totals: {afterRestart}, exact={ov3.GlobalExactTokens.TotalTokens}");
                }
            }

            // 2) Zero-token placeholder -> same-rowid UPDATE finalized exact 12 across restart.
            {
                var caseDir = Directory.CreateDirectory(Path.Combine(root, "zero-update")).FullName;
                var store = new HarnessUsageStore(Path.Combine(caseDir, "tokenscope.db"));
                var vscdbPath = Path.Combine(caseDir, "state.vscdb");
                CcExecuteSqliteNonQuery(vscdbPath, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);");
                CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-z:b1",
                    """{"type":2,"tokenCount":{"inputTokens":0,"outputTokens":0},"timestamp":1766224920000}""",
                    asUtf8Blob: true);

                var options = new CursorUsageCollectorOptions
                {
                    DatabasePathOverride = vscdbPath,
                    CheckpointFlushInterval = TimeSpan.Zero
                };
                await using (var collector = new CursorUsageCollector(options))
                {
                    var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
                    var ctx = new HarnessCollectContext(now, store, discovery, probe);
                    var first = await collector.CollectOnceAsync(ctx).ConfigureAwait(false);
                    CcExpect(first is { EventsRead: 0, EventsInserted: 0, ErrorCode: null }
                        && await store.GetEventByKeyAsync("cursor:windows:comp-z:b1").ConfigureAwait(false) is null,
                        $"Zero-token Cursor bubble must not emit or reserve its event key: {first}");
                }

                CcExecuteSqliteNonQuery(vscdbPath, """
                    UPDATE cursorDiskKV
                    SET value = '{"type":2,"tokenCount":{"inputTokens":8,"outputTokens":4,"cacheReadTokens":0,"cacheWriteTokens":0},"modelConfig":{"modelName":"gpt-4.1"},"timestamp":1766224920000}'
                    WHERE key = 'bubbleId:comp-z:b1';
                    """);
                CcExpect(CcQueryCursorRowId(vscdbPath, "bubbleId:comp-z:b1") == 1,
                    "In-place UPDATE must preserve rowid 1.");

                await using (var restarted = new CursorUsageCollector(options))
                {
                    var probe = await restarted.ProbeAsync(discovery).ConfigureAwait(false);
                    var ctx = new HarnessCollectContext(now.AddSeconds(15), store, discovery, probe);
                    var updated = await restarted.CollectOnceAsync(ctx).ConfigureAwait(false);
                    var row = await store.GetEventByKeyAsync("cursor:windows:comp-z:b1").ConfigureAwait(false);
                    var ov = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(updated is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                        && row is { Exactness: HarnessExactness.Exact, FreshInputTokens: 8, OutputTokens: 4, TotalTokens: 12, SourcePosition: "rowid:1" }
                        && ov.IsExactConserved && ov.ActiveEventCount == 1
                        && ov.GlobalExactTokens.TotalTokens == 12 && ov.GlobalPartialTokens.IsZero,
                        $"Cursor zero->same-rowid UPDATE after restart failed: {updated}, row={row}, exact={ov.GlobalExactTokens.TotalTokens}, partial={ov.GlobalPartialTokens.TotalTokens}");

                    var repeat = await restarted.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(30), FullScan = true }).ConfigureAwait(false);
                    var ovAfter = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(repeat is { EventsRead: 0, EventsInserted: 0, ErrorCode: null }
                        && ovAfter.ActiveEventCount == 1 && ovAfter.GlobalExactTokens.TotalTokens == 12 && ovAfter.GlobalPartialTokens.IsZero,
                        $"Repeat scan after Cursor same-rowid UPDATE changed totals: {repeat}");
                }
            }

            // 3) Non-zero partial -> same-rowid UPDATE exact 12, AND zero -> UPDATE partial -> UPDATE exact 12 across restart.
            {
                var caseDir = Directory.CreateDirectory(Path.Combine(root, "partial-update")).FullName;
                var store = new HarnessUsageStore(Path.Combine(caseDir, "tokenscope.db"));
                var vscdbPath = Path.Combine(caseDir, "state.vscdb");
                CcExecuteSqliteNonQuery(vscdbPath, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);");
                CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-u:b1",
                    """{"type":2,"usageData":{"inputTokens":4,"outputTokens":2},"modelInfo":{"modelName":"claude-3.7-sonnet"},"timestamp":1766224920000}""",
                    asUtf8Blob: false);
                CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-u:b2",
                    """{"type":2,"tokenCount":{"inputTokens":0,"outputTokens":0},"timestamp":1766224921000}""",
                    asUtf8Blob: false);

                var options = new CursorUsageCollectorOptions
                {
                    DatabasePathOverride = vscdbPath,
                    CheckpointFlushInterval = TimeSpan.Zero
                };
                await using (var collector = new CursorUsageCollector(options))
                {
                    var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
                    var r1 = await collector.CollectOnceAsync(new HarnessCollectContext(now, store, discovery, probe)).ConfigureAwait(false);
                    var ov1 = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(r1 is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                        && ov1.ActiveEventCount == 1 && ov1.GlobalPartialTokens.TotalTokens == 6 && ov1.GlobalExactTokens.IsZero,
                        $"Initial partial+zero Cursor collect failed: {r1}");
                }

                CcExecuteSqliteNonQuery(vscdbPath, """
                    UPDATE cursorDiskKV
                    SET value = '{"type":2,"tokenCount":{"inputTokens":9,"outputTokens":3,"cacheReadTokens":2,"cacheWriteTokens":0},"modelConfig":{"modelName":"claude-3.7-sonnet"},"timestamp":1766224920000}'
                    WHERE key = 'bubbleId:comp-u:b1';
                    UPDATE cursorDiskKV
                    SET value = '{"type":2,"tokenCount":{"inputTokens":3,"outputTokens":2},"modelConfig":{"modelName":"gpt-4.1"},"timestamp":1766224921000}'
                    WHERE key = 'bubbleId:comp-u:b2';
                    """);
                CcExpect(CcQueryCursorRowId(vscdbPath, "bubbleId:comp-u:b1") == 1
                    && CcQueryCursorRowId(vscdbPath, "bubbleId:comp-u:b2") == 2,
                    "In-place UPDATE must preserve rowids 1 and 2.");

                await using (var restarted = new CursorUsageCollector(options))
                {
                    var probe = await restarted.ProbeAsync(discovery).ConfigureAwait(false);
                    var ctx = new HarnessCollectContext(now.AddSeconds(20), store, discovery, probe);
                    var r2 = await restarted.CollectOnceAsync(ctx).ConfigureAwait(false);
                    var ov2 = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(r2 is { EventsRead: 2, EventsInserted: 1, ErrorCode: null }
                        && ov2.IsExactConserved && ov2.ActiveEventCount == 2
                        && ov2.GlobalExactTokens.TotalTokens == 12 && ov2.GlobalPartialTokens.TotalTokens == 5,
                        $"Same-rowid partial->exact and zero->partial transitions failed: {r2}, exact={ov2.GlobalExactTokens.TotalTokens}, partial={ov2.GlobalPartialTokens.TotalTokens}");

                    // Unrelated new row must not re-emit unchanged partial b2.
                    CcInsertCursorKvRow(vscdbPath, "bubbleId:comp-u:b3",
                        """{"type":2,"tokenCount":{"inputTokens":7,"outputTokens":3,"cacheReadTokens":0,"cacheWriteTokens":0},"modelConfig":{"modelName":"gpt-4.1"},"timestamp":1766224922000}""",
                        asUtf8Blob: false);
                    var r3 = await restarted.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(30) }).ConfigureAwait(false);
                    CcExpect(r3 is { EventsRead: 1, EventsInserted: 1, ErrorCode: null },
                        $"Unchanged pending partial b2 must not be re-emitted when b3 arrives: {r3}");

                    // Finalize b2 in place at rowid 2 -> partial drops to 0, exact becomes 12 + 10 + 12 = 34.
                    CcExecuteSqliteNonQuery(vscdbPath, """
                        UPDATE cursorDiskKV
                        SET value = '{"type":2,"tokenCount":{"inputTokens":8,"outputTokens":4,"cacheReadTokens":1,"cacheWriteTokens":1},"modelConfig":{"modelName":"gpt-4.1"},"timestamp":1766224921000}'
                        WHERE key = 'bubbleId:comp-u:b2';
                        """);
                    var r4 = await restarted.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(40) }).ConfigureAwait(false);
                    var b2 = await store.GetEventByKeyAsync("cursor:windows:comp-u:b2").ConfigureAwait(false);
                    var ov4 = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(r4 is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                        && b2 is { Exactness: HarnessExactness.Exact, TotalTokens: 12, SourcePosition: "rowid:2" }
                        && ov4.IsExactConserved && ov4.ActiveEventCount == 3
                        && ov4.GlobalExactTokens.TotalTokens == 34 && ov4.GlobalPartialTokens.IsZero,
                        $"Second in-place partial->exact transition failed: {r4}, exact={ov4.GlobalExactTokens.TotalTokens}, partial={ov4.GlobalPartialTokens.TotalTokens}");
                }
            }

            // 4) Bounded pending set (> 64 historical partial rows + live zero rowid 71) and read-only integrity.
            {
                var caseDir = Directory.CreateDirectory(Path.Combine(root, "bounded-pending")).FullName;
                var store = new HarnessUsageStore(Path.Combine(caseDir, "tokenscope.db"));
                var vscdbPath = Path.Combine(caseDir, "state.vscdb");
                CcExecuteSqliteNonQuery(vscdbPath, """
                    CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);
                    WITH RECURSIVE ids(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM ids WHERE n < 70)
                    INSERT INTO cursorDiskKV (key, value)
                    SELECT 'bubbleId:comp-b:p' || n,
                           '{"type":2,"usageData":{"inputTokens":8,"outputTokens":2},"timestamp":1766224920000}'
                    FROM ids;
                    INSERT INTO cursorDiskKV (key, value) VALUES
                      ('bubbleId:comp-b:live', '{"type":2,"tokenCount":{"inputTokens":0,"outputTokens":0},"timestamp":1766224921000}');
                    """);

                var originalBytes = await File.ReadAllBytesAsync(vscdbPath).ConfigureAwait(false);
                var options = new CursorUsageCollectorOptions
                {
                    DatabasePathOverride = vscdbPath,
                    CheckpointFlushInterval = TimeSpan.Zero
                };
                await using (var collector = new CursorUsageCollector(options))
                {
                    var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
                    var ctx = new HarnessCollectContext(now, store, discovery, probe);
                    var r1 = await collector.CollectOnceAsync(ctx).ConfigureAwait(false);
                    var cp = await store.GetCheckpointAsync(HarnessIds.Cursor, vscdbPath).ConfigureAwait(false);
                    CcExpect(r1 is { EventsRead: 70, EventsInserted: 70, ErrorCode: null }
                        && cp is { CursorToken: "rowid:71", FileIdentity: not null },
                        $"Bounded pending initial scan failed: {r1}, cp={cp}");

                    using var doc = JsonDocument.Parse(cp!.FileIdentity!);
                    var pendingItems = doc.RootElement.GetProperty("p");
                    CcExpect(pendingItems.GetArrayLength() == 64
                        && pendingItems.EnumerateArray().Any(static item => item.GetProperty("r").GetInt64() == 71),
                        $"Pending recheck list must stay bounded at 64 and retain newest live rowid 71: {cp.FileIdentity}");

                    // Idle pass must not reopen SQLite or touch external DB files.
                    var opens = collector.SqliteOpenCount;
                    var idle = await collector.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(10) }).ConfigureAwait(false);
                    CcExpect(idle is { EventsRead: 0, ErrorCode: null } && collector.SqliteOpenCount == opens
                        && originalBytes.SequenceEqual(await File.ReadAllBytesAsync(vscdbPath).ConfigureAwait(false))
                        && !File.Exists(vscdbPath + "-wal") && !File.Exists(vscdbPath + "-shm"),
                        "Read-only Cursor scan altered external DB or reopened unchanged database.");

                    // Finalize live rowid 71 in place; none of the 70 historical partial rows may be re-emitted.
                    CcExecuteSqliteNonQuery(vscdbPath, """
                        UPDATE cursorDiskKV
                        SET value = '{"type":2,"tokenCount":{"inputTokens":10,"outputTokens":2,"cacheReadTokens":2,"cacheWriteTokens":0},"modelConfig":{"modelName":"gpt-4.1"},"timestamp":1766224921000}'
                        WHERE key = 'bubbleId:comp-b:live';
                        """);
                    var r2 = await collector.CollectOnceAsync(ctx with { NowUtc = now.AddSeconds(20) }).ConfigureAwait(false);
                    var ov = await store.GetUsageOverviewAsync().ConfigureAwait(false);
                    CcExpect(r2 is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                        && ov.IsExactConserved && ov.ActiveEventCount == 71
                        && ov.GlobalExactTokens.TotalTokens == 12 && ov.GlobalPartialTokens.TotalTokens == 700,
                        $"Live in-place update beyond 64 historical partials failed: {r2}, exact={ov.GlobalExactTokens.TotalTokens}, partial={ov.GlobalPartialTokens.TotalTokens}");
                }

                File.Delete(vscdbPath);
                CcExpect(!File.Exists(vscdbPath), "External Cursor DB must remain unlocked and deletable.");
            }

            await CursorLateMetadataAsync(root, discovery);
            await CursorLegacyCheckpointAsync(root, discovery);
        }
        finally
        {
            CcCleanupTempRoot(root);
        }
    }

    private static async Task CursorLateMetadataAsync(string root, HarnessDiscoveryContext discovery)
    {
        const string key = "cursor:windows:comp-late:b1";
        var span = new HarnessUsageEvent
        {
            EventKey = "otlp-cursor-chat", HarnessId = HarnessIds.Cursor,
            HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi, PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
            OperationName = "chat", TraceId = "0123456789abcdef0123456789abcdef", SpanId = "1111111111111111",
            SessionId = "comp-late", ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(1766224920000),
            BillingProviderId = BillingProviderIds.OpenAi, ModelRaw = "gpt-4.1", FreshInputTokens = 10, OutputTokens = 2
        };
        foreach (var spanFirst in new[] { false, true })
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, $"late-model-{spanFirst}")).FullName;
            var store = new HarnessUsageStore(Path.Combine(dir, "tokenscope.db"));
            var path = Path.Combine(dir, "state.vscdb");
            CcExecuteSqliteNonQuery(path, """
                CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);
                INSERT INTO cursorDiskKV VALUES ('bubbleId:comp-late:b1',
                    '{"tokenCount":{"inputTokens":4,"outputTokens":0},"timestamp":1766224920000}');
                """);
            await using var collector = new CursorUsageCollector(new() { DatabasePathOverride = path });
            var ctx = new HarnessCollectContext(discovery.NowUtc, store, discovery, await collector.ProbeAsync(discovery));
            await collector.CollectOnceAsync(ctx);
            var initial = await store.GetEventByKeyAsync(key);
            CcExpect(initial is { Exactness: HarnessExactness.Partial, TotalTokens: 4, ModelNormalized: "unknown",
                BillingProviderId: BillingProviderIds.Unknown }, $"Unexpected provisional Cursor row: {initial}");

            if (spanFirst) await store.UpsertUsageEventsAsync([span]);
            CcExecuteSqliteNonQuery(path, """
                UPDATE cursorDiskKV SET value =
                    '{"tokenCount":{"inputTokens":10,"outputTokens":2,"cacheReadTokens":0,"cacheWriteTokens":0},"modelInfo":{"modelName":"GPT-4.1"},"providerName":"openai","timestamp":1766224920000}';
                """);
            var result = await collector.CollectOnceAsync(ctx with { FullScan = true });
            var final = await store.GetEventByKeyAsync(key);
            CcExpect(result is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && final is { ModelRaw: "GPT-4.1", ModelNormalized: "gpt-4.1", BillingProviderId: BillingProviderIds.OpenAi,
                    Exactness: HarnessExactness.Exact, SourcePosition: "rowid:1", FreshInputTokens: 10, OutputTokens: 2 }
                && final.ContentFingerprint == HarnessFingerprints.ComputeContentFingerprint(span)
                && final.DedupFingerprint == initial!.DedupFingerprint
                && final.SupersedeState == (spanFirst ? HarnessSupersedeState.SupersededByHigherTier : HarnessSupersedeState.Active),
                $"Cursor metadata or reconciliation missing at finalization (spanFirst={spanFirst}): {final}");

            if (!spanFirst) await store.UpsertUsageEventsAsync([span]);
            var linked = await store.GetEventByKeyAsync(key);
            var overview = await store.GetUsageOverviewAsync();
            CcExpect(linked is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, Exactness: HarnessExactness.Exact }
                && linked.SupersededByKey == span.EventKey && linked.ContentFingerprint == final!.ContentFingerprint
                && await store.GetEventByKeyAsync(span.EventKey) is { SupersedeState: HarnessSupersedeState.Active }
                && overview.ActiveEventCount == 1 && overview.GlobalPartialTokens.IsZero && overview.GlobalExactTokens.TotalTokens == 12
                && overview.ByBillingProvider.Single() is { BillingProviderId: BillingProviderIds.OpenAi, ExactTokens.TotalTokens: 12 },
                $"Cursor and span must count once under OpenAI (spanFirst={spanFirst}): {linked}, {overview}");
            var replay = await store.UpsertUsageEventsAsync([initial!, span]);
            CcExpect(replay is { InsertedCount: 0, UpdatedCount: 0, ExistingRowsSuperseded: 0 }
                && await store.GetEventByKeyAsync(key) == linked, $"Replay changed the finalized Cursor row: {replay}");
        }
    }

    private static async Task CursorLegacyCheckpointAsync(string root, HarnessDiscoveryContext discovery)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "legacy-checkpoint")).FullName;
        var path = Path.Combine(dir, "state.vscdb");
        var db = Path.Combine(dir, "tokenscope.db");
        var store = new HarnessUsageStore(db);
        CcExecuteSqliteNonQuery(path, """
            CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);
            INSERT INTO cursorDiskKV VALUES
                ('bubbleId:old:b1','{"tokenCount":{"inputTokens":4,"outputTokens":0},"modelConfig":{"modelName":"claude-3"},"providerName":"openrouter","timestamp":1766224920000}'),
                ('bubbleId:old:b2','{"tokenCount":{"inputTokens":0,"outputTokens":0},"timestamp":1766224920000}'),
                ('bubbleId:old:b3','{"type":2,"timestamp":1766224920000}');
            """);
        await using (var seed = new CursorUsageCollector(new() { DatabasePathOverride = path, CheckpointFlushInterval = TimeSpan.Zero }))
        {
            await seed.CollectOnceAsync(new(discovery.NowUtc, store, discovery, await seed.ProbeAsync(discovery)));
        }
        // Old collectors stored just the rowid watermark, including for zero-token placeholders.
        CcExecuteSqliteNonQuery(db, "UPDATE harness_checkpoints SET file_identity = NULL WHERE harness_id = 'cursor';");
        CcExpect(await store.GetCheckpointAsync(HarnessIds.Cursor, path) is { CursorToken: "rowid:3", FileIdentity: null, RecordsSeen: 1 }
            && (await store.GetUsageOverviewAsync()).GlobalPartialTokens.TotalTokens == 4, "Missing legacy Cursor fixture.");
        CcExecuteSqliteNonQuery(path, """
            UPDATE cursorDiskKV SET value =
                '{"tokenCount":{"inputTokens":10,"outputTokens":2,"cacheReadTokens":0,"cacheWriteTokens":0},"modelConfig":{"modelName":"gpt-4.1"},"providerName":"openai","timestamp":1766224920000}'
            WHERE rowid IN (1, 2);
            """);
        var options = new CursorUsageCollectorOptions
        {
            DatabasePathOverride = path, CheckpointFlushInterval = TimeSpan.Zero, MaxRowsPerBatch = 1, MaxBatchesPerCollect = 1
        };
        var recording = new ClineCursorRecordingStore(store) { FailNextUsageWrite = true };
        await using (var upgrade = new CursorUsageCollector(options))
        {
            var ctx = new HarnessCollectContext(discovery.NowUtc, recording, discovery, await upgrade.ProbeAsync(discovery));
            CcExpect((await upgrade.CollectOnceAsync(ctx)).ErrorCode == "io_error"
                && await store.GetCheckpointAsync(HarnessIds.Cursor, path) is { CursorToken: "rowid:3", FileIdentity: null },
                "Failed migration advanced the legacy watermark.");
            var first = await upgrade.CollectOnceAsync(ctx);
            var row = await store.GetEventByKeyAsync("cursor:windows:old:b1");
            CcExpect(first is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && await store.GetCheckpointAsync(HarnessIds.Cursor, path) is { CursorToken: "rowid:1", Completed: false, FileIdentity: not null }
                && row is { Exactness: HarnessExactness.Exact, TotalTokens: 12, ModelRaw: "claude-3", ModelNormalized: "claude-3",
                    BillingProviderId: BillingProviderIds.OpenRouter } && row.ContentFingerprint == HarnessFingerprints.ComputeContentFingerprint(row),
                $"First migrated page must preserve known Cursor attribution: {first}, {row}");
        }
        await using (var resumed = new CursorUsageCollector(options))
        {
            var ctx = new HarnessCollectContext(discovery.NowUtc, store, discovery, await resumed.ProbeAsync(discovery));
            var second = await resumed.CollectOnceAsync(ctx);
            var third = await resumed.CollectOnceAsync(ctx);
            var overview = await store.GetUsageOverviewAsync();
            CcExpect(second is { EventsRead: 1, EventsInserted: 1, ErrorCode: null } && third is { EventsRead: 0, ErrorCode: null }
                && await store.GetEventByKeyAsync("cursor:windows:old:b2") is { SourcePosition: "rowid:2", TotalTokens: 12 }
                && await store.GetCheckpointAsync(HarnessIds.Cursor, path) is { CursorToken: "rowid:3", Completed: true, RecordsSeen: 2 }
                && overview.ActiveEventCount == 2 && overview.GlobalExactTokens.TotalTokens == 24 && overview.GlobalPartialTokens.IsZero,
                $"Migration did not resume at the next page: {second}, {third}, {overview}");
        }
        CcExecuteSqliteNonQuery(path, "UPDATE cursorDiskKV SET value = (SELECT value FROM cursorDiskKV WHERE rowid = 2) WHERE rowid = 3;");
        await using (var restarted = new CursorUsageCollector(options))
        {
            var ctx = new HarnessCollectContext(discovery.NowUtc, store, discovery, await restarted.ProbeAsync(discovery));
            var pending = await restarted.CollectOnceAsync(ctx);
            var full = await restarted.CollectOnceAsync(ctx with { FullScan = true });
            CcExpect(pending is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && full is { EventsRead: 0, CheckpointsUpdated: 0, ErrorCode: null }
                && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 36,
                $"Migration must retain pending bubbles and stop replaying history: {pending}, {full}");
        }
    }

    private static long CcQueryCursorRowId(string databasePath, string key)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT rowid FROM cursorDiskKV WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static async Task CursorSchemaDegradationAsync()
    {
        var root = CcCreateTempRoot("cursor-schema-degrade");
        try
        {
            var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
            var discovery = CcCreateDiscovery(now);

            var variants = new (string Name, Action<string> Seed)[]
            {
                (
                    "missing_table",
                    static path => CcExecuteSqliteNonQuery(path, "CREATE TABLE ItemTable (key TEXT UNIQUE, value BLOB);")
                ),
                (
                    "missing_key_column",
                    static path => CcExecuteSqliteNonQuery(path, "CREATE TABLE cursorDiskKV (name TEXT UNIQUE, value BLOB);")
                ),
                (
                    "missing_value_column",
                    static path => CcExecuteSqliteNonQuery(path, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE, payload TEXT);")
                ),
                (
                    "without_rowid",
                    static path => CcExecuteSqliteNonQuery(
                        path,
                        """
                        CREATE TABLE cursorDiskKV (key TEXT PRIMARY KEY, value BLOB) WITHOUT ROWID;
                        INSERT INTO cursorDiskKV (key, value) VALUES ('bubbleId:c1:b1', '{"tokenCount":{"inputTokens":10,"outputTokens":5}}');
                        """)
                ),
                (
                    "only_anchor_after_sample",
                    static path => CcExecuteSqliteNonQuery(path, """
                        CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);
                        WITH RECURSIVE ids(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM ids WHERE n < 16)
                        INSERT INTO cursorDiskKV SELECT 'bubbleId:c1:' || n, '{"foo":"unknown"}' FROM ids;
                        INSERT INTO cursorDiskKV VALUES ('bubbleId:c1:17', '{"type":2}');
                        """)
                ),
                (
                    "unknown_json_anchors",
                    static path =>
                    {
                        CcExecuteSqliteNonQuery(path, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);");
                        CcInsertCursorKvRow(path, "bubbleId:c1:b1", """{"tokenCountV2":{"in":100},"foo":"bar"}""", asUtf8Blob: false);
                    }
                )
            };

            foreach (var (name, seed) in variants)
            {
                var variantDbPath = Path.Combine(root, $"state-{name}.vscdb");
                seed(variantDbPath);

                var strictStore = new ClineCursorRecordingStore(inner: null, throwOnAnyWrite: true);
                await using var collector = new CursorUsageCollector(new CursorUsageCollectorOptions
                {
                    DatabasePathOverride = variantDbPath
                });

                var probe = await collector.ProbeAsync(discovery).ConfigureAwait(false);
                CcExpect(
                    probe.InstallState is HarnessInstallState.InstalledIdle or HarnessInstallState.Active
                    && collector.SqliteOpenCount == 0,
                    $"Schema variant '{name}': ProbeAsync must report Installed without opening SQLite.");

                var collect1 = await collector.CollectOnceAsync(
                    new HarnessCollectContext(now, strictStore, discovery, probe)).ConfigureAwait(false);
                CcExpect(
                    collect1.ErrorCode == "unsupported_schema"
                    && collect1.EventsRead == 0
                    && collect1.EventsInserted == 0
                    && collect1.CheckpointsUpdated == 0
                    && collector.SqliteOpenCount == 1
                    && strictStore.UpsertUsageEventsCalls == 0
                    && strictStore.UpsertCheckpointsCalls == 0
                    && strictStore.GetCheckpointCalls == 0,
                    $"Schema variant '{name}' first collect must degrade honestly: {collect1}, opens={collector.SqliteOpenCount}");

                // Same signature on second call must NOT reopen SQLite.
                var collect2 = await collector.CollectOnceAsync(
                    new HarnessCollectContext(now.AddSeconds(30), strictStore, discovery, probe)).ConfigureAwait(false);
                CcExpect(
                    collect2.ErrorCode == "unsupported_schema"
                    && collect2.EventsRead == 0
                    && collector.SqliteOpenCount == 1
                    && strictStore.UpsertUsageEventsCalls == 0
                    && strictStore.UpsertCheckpointsCalls == 0,
                    $"Schema variant '{name}' second collect with unchanged signature must not reopen SQLite: opens={collector.SqliteOpenCount}");

                var forced = await collector.CollectOnceAsync(
                    new HarnessCollectContext(now.AddMinutes(1), strictStore, discovery, probe, FullScan: true)).ConfigureAwait(false);
                CcExpect(forced.ErrorCode == "unsupported_schema" && collector.SqliteOpenCount == 1 && strictStore.TotalCalls == 0,
                    $"Schema variant '{name}' must remain cached on a discovery retry.");

                // Verify no connection leaked on unsupported_schema path.
                File.Delete(variantDbPath);
                CcExpect(!File.Exists(variantDbPath), $"Schema variant '{name}' DB must be deletable after degradation.");
            }
        }
        finally
        {
            CcCleanupTempRoot(root);
        }
    }

    private static async Task CursorProbeOnlyWslFixtureAsync()
    {
        var root = CcCreateTempRoot("cursor-wsl-probe");
        try
        {
            var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z", CultureInfo.InvariantCulture);
            var wslDiscovery = new HarnessDiscoveryContext(
                NowUtc: now,
                UserProfileDirectory: Path.Combine(root, "user"),
                LocalAppDataDirectory: Path.Combine(root, "local"),
                RoamingAppDataDirectory: Path.Combine(root, "roaming-empty"),
                WslHomes: [new WslDistroHome("Ubuntu", @"\\wsl.localhost\Ubuntu\home\dev", IsReachable: true)],
                KnownProjectRoots: [],
                DisabledHarnesses: new HashSet<string>(StringComparer.Ordinal));

            // 1) Pure string WSL candidate construction (no UNC I/O).
            var unsafeDiscovery = wslDiscovery with
            {
                RoamingAppDataDirectory = @"\\server\share",
                WslHomes =
                [
                    new("Ubuntu", @"\\server\share\home\dev", true),
                    new("Other", @"\\wsl.localhost\Ubuntu\home\dev", true),
                    new("Ubuntu", @"\\wsl.localhost\Ubuntu\home\dev\..\evil", true),
                    new("Ubuntu", @"\\wsl.localhost\Ubuntu\home\dev", false)
                ]
            };
            await using var invalidCline = new ClineRooCollector(HarnessIds.Cline);
            CcExpect(CursorUsageCollector.BuildWslProbeCandidates(unsafeDiscovery).Count == 0
                && invalidCline.BuildCandidateRoots(unsafeDiscovery).Count == 0,
                "Unreachable, mismatched and untrusted UNC roots must be rejected before I/O.");
            var wslCandidates = CursorUsageCollector.BuildWslProbeCandidates(wslDiscovery);
            CcExpect(
                wslCandidates.Count == 1
                && wslCandidates[0].DistroName == "Ubuntu"
                && wslCandidates[0].CursorDirectoryPath == @"\\wsl.localhost\Ubuntu\home\dev\.cursor",
                "Only Ubuntu/.cursor may be considered for a WSL probe.");

            // 2) WSL-only (no Windows state.vscdb) -> wsl:Ubuntu probe-only, 0 events, 0 SQLite opens, 0 store calls.
            var strictStore = new ClineCursorRecordingStore(inner: null, throwOnAnyWrite: true);
            await using var wslOnlyCollector = new CursorUsageCollector
            {
                WslDirectoryExistsOverride = static path =>
                    string.Equals(path, @"\\wsl.localhost\Ubuntu\home\dev\.cursor", StringComparison.OrdinalIgnoreCase)
            };

            var wslProbe = await wslOnlyCollector.ProbeAsync(wslDiscovery).ConfigureAwait(false);
            CcExpect(
                wslProbe.InstanceSlot == "wsl:Ubuntu"
                && wslProbe.InstallState == HarnessInstallState.InstalledIdle
                && wslProbe.DiscoveryKind == HarnessDiscoveryKind.WslProbe
                && wslProbe.PlatformEnv == HarnessPlatformEnvs.Wsl
                && wslProbe.WslDistro == "Ubuntu"
                && wslProbe.MetadataJson == """{"collector":"probe_only"}"""
                && wslOnlyCollector.SqliteOpenCount == 0,
                $"WSL-only Cursor probe mismatch: {wslProbe}");

            var wslCollect = await wslOnlyCollector.CollectOnceAsync(
                new HarnessCollectContext(now, strictStore, wslDiscovery, wslProbe)).ConfigureAwait(false);
            CcExpect(
                wslCollect.EventsRead == 0
                && wslCollect.ErrorCode is null
                && wslOnlyCollector.SqliteOpenCount == 0
                && strictStore.TotalCalls == 0,
                $"WSL probe-only Cursor collect must be a no-op: {wslCollect}, opens={wslOnlyCollector.SqliteOpenCount}, storeCalls={strictStore.TotalCalls}");

            // 3) Windows state.vscdb takes priority over WSL .cursor when both exist.
            var winRoaming = Path.Combine(root, "roaming-present");
            var winDbPath = Path.Combine(winRoaming, "Cursor", "User", "globalStorage", "state.vscdb");
            Directory.CreateDirectory(Path.GetDirectoryName(winDbPath)!);
            CcExecuteSqliteNonQuery(winDbPath, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE, value BLOB);");

            var bothDiscovery = wslDiscovery with { RoamingAppDataDirectory = winRoaming };
            var bothProbe = await wslOnlyCollector.ProbeAsync(bothDiscovery).ConfigureAwait(false);
            CcExpect(
                bothProbe.InstanceSlot == "windows"
                && bothProbe.DiscoveryKind == HarnessDiscoveryKind.LocalProbe
                && bothProbe.PlatformEnv == HarnessPlatformEnvs.Windows
                && bothProbe.WslDistro is null
                && wslOnlyCollector.SqliteOpenCount == 0,
                $"Windows state.vscdb must take priority over WSL .cursor: {bothProbe}");

            var emptyContext = new HarnessCollectContext(now, strictStore, bothDiscovery, bothProbe);
            var empty = await wslOnlyCollector.CollectOnceAsync(emptyContext).ConfigureAwait(false);
            var repeat = await wslOnlyCollector.CollectOnceAsync(emptyContext).ConfigureAwait(false);
            CcExpect(empty.ErrorCode is null && repeat.ErrorCode is null && empty.EventsRead == 0 && repeat.EventsRead == 0
                && wslOnlyCollector.SqliteOpenCount == 1 && strictStore.TotalCalls == 0,
                "An empty bubble table is supported and must not create a checkpoint.");

            // 4) Neither Windows DB nor WSL .cursor exists -> NotInstalled, 0 store calls.
            await using var absentCollector = new CursorUsageCollector
            {
                WslDirectoryExistsOverride = static _ => false
            };
            var absentProbe = await absentCollector.ProbeAsync(wslDiscovery).ConfigureAwait(false);
            CcExpect(
                absentProbe.InstallState == HarnessInstallState.NotInstalled
                && absentProbe.InstanceSlot == "windows",
                $"Absent Cursor must report NotInstalled: {absentProbe}");
            var absentCollect = await absentCollector.CollectOnceAsync(
                new HarnessCollectContext(now, strictStore, wslDiscovery, absentProbe)).ConfigureAwait(false);
            CcExpect(
                absentCollect.EventsRead == 0
                && absentCollector.SqliteOpenCount == 0
                && strictStore.TotalCalls == 0,
                "NotInstalled Cursor collect must perform 0 opens and 0 store calls.");
        }
        finally
        {
            CcCleanupTempRoot(root);
        }
    }

    private static void CcWriteUiMessages(
        string path,
        IReadOnlyList<(long Ts, string Type, string Say, string Text)> messages)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartArray();
        foreach (var (ts, type, say, text) in messages)
        {
            writer.WriteStartObject();
            writer.WriteNumber("ts", ts);
            writer.WriteString("type", type);
            writer.WriteString("say", say);
            writer.WriteString("text", text);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.Flush();
    }

    private static void CcWriteTenMiBStreamingFixture(string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 64 * 1024);

        writer.Write('[');

        // 1) 4 MiB single non-api_req_started text body with escaped quotes/newlines/unicode.
        writer.Write("""{"ts":1766224790000,"type":"say","say":"text","text":"prefix \"escaped\" \n \u4e2d\u6587 """);
        var chunk = new string('B', 64 * 1024);
        for (var i = 0; i < 64; i++)
        {
            writer.Write(chunk);
        }

        writer.Write('"');
        writer.Write(""","diff":{"files":[{"patch":"small"}]}}""");

        // 2) Valid api_req_started #1 (standard property order).
        writer.Write(',');
        writer.Write("""{"ts":1766224800000,"type":"say","say":"api_req_started","text":"{\"tokensIn\":1000,\"tokensOut\":200,\"cacheWrites\":100,\"cacheReads\":300,\"cost\":0.0123}"}""");

        // 3) ~6 MiB of additional non-api_req_started diff/content payloads.
        var bigChunk = new string('C', 64 * 1024);
        for (var m = 0; m < 12; m++)
        {
            writer.Write(',');
            writer.Write("""{"ts":1766224805000,"type":"say","say":"command_output","content":""");
            writer.Write('"');
            for (var k = 0; k < 8; k++)
            {
                writer.Write(bigChunk);
            }

            writer.Write('"');
            writer.Write(""","text":"ignored"}""");
        }

        // 4) Oversized (> 64 KiB) api_req_started text -> must be skipped as invalid without retaining memory.
        writer.Write(',');
        writer.Write("""{"ts":1766224850000,"type":"say","say":"api_req_started","text":"{\"request\":""");
        writer.Write("\\\"");
        var overChunk = new string('D', 16 * 1024);
        for (var k = 0; k < 5; k++)
        {
            writer.Write(overChunk);
        }

        writer.Write("\\\",\\\"tokensIn\\\":999,\\\"tokensOut\\\":99}\"}");

        // 5) Valid api_req_started #2 with "text" appearing BEFORE "say" (out-of-order properties).
        writer.Write(',');
        writer.Write("""{"ts":1766224900000,"text":"{\"tokensIn\":500,\"tokensOut\":100,\"cacheWrites\":0,\"cacheReads\":50}","say":"api_req_started","type":"say"}""");

        writer.Write(']');
        writer.Flush();
    }

    private static void CcExecuteSqliteNonQuery(string databasePath, string sql)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void CcInsertCursorKvRow(string databasePath, string key, string jsonValue, bool asUtf8Blob)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO cursorDiskKV (key, value) VALUES ($k, $v);";
        cmd.Parameters.AddWithValue("$k", key);
        if (asUtf8Blob)
        {
            cmd.Parameters.Add("$v", SqliteType.Blob).Value = Encoding.UTF8.GetBytes(jsonValue);
        }
        else
        {
            cmd.Parameters.AddWithValue("$v", jsonValue);
        }

        cmd.ExecuteNonQuery();
    }

    private static HarnessDiscoveryContext CcCreateDiscovery(DateTimeOffset nowUtc) =>
        new(
            NowUtc: nowUtc,
            UserProfileDirectory: null,
            LocalAppDataDirectory: null,
            RoamingAppDataDirectory: null,
            WslHomes: Array.Empty<WslDistroHome>(),
            KnownProjectRoots: Array.Empty<string>(),
            DisabledHarnesses: new HashSet<string>(StringComparer.Ordinal));

    private static string CcCreateTempRoot(string prefix)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"tokenscope-r48-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CcCleanupTempRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static void CcExpect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class ClineCursorRecordingStore(IHarnessUsageStore? inner, bool throwOnAnyWrite = false) : IHarnessUsageStore
    {
        private readonly IHarnessUsageStore? _inner = inner;
        private readonly bool _throwOnAnyWrite = throwOnAnyWrite;

        public bool FailNextUsageWrite { get; set; }
        public int UpsertUsageEventsCalls { get; private set; }
        public int UpsertCheckpointsCalls { get; private set; }
        public int GetCheckpointCalls { get; private set; }
        public int OtherCalls { get; private set; }
        public int TotalCalls => UpsertUsageEventsCalls + UpsertCheckpointsCalls + GetCheckpointCalls + OtherCalls;

        public void ResetCounts()
        {
            UpsertUsageEventsCalls = 0;
            UpsertCheckpointsCalls = 0;
            GetCheckpointCalls = 0;
            OtherCalls = 0;
        }

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            return _inner is not null
                ? _inner.EnsureSchemaAsync(cancellationToken)
                : Task.CompletedTask;
        }

        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            GuardWrite();
            return _inner is not null
                ? _inner.UpsertRegistryEntryAsync(entry, cancellationToken)
                : Task.CompletedTask;
        }

        public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            GuardWrite();
            return _inner is not null
                ? _inner.UpsertRegistryEntriesAsync(entries, cancellationToken)
                : Task.CompletedTask;
        }

        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            return _inner is not null
                ? _inner.GetRegistryEntriesAsync(includeNotInstalled, cancellationToken)
                : Task.FromResult<IReadOnlyList<HarnessRegistryEntry>>(Array.Empty<HarnessRegistryEntry>());
        }

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default)
        {
            UpsertUsageEventsCalls++;
            GuardWrite();
            if (FailNextUsageWrite)
            {
                FailNextUsageWrite = false;
                throw new IOException("Injected usage store failure.");
            }
            return _inner is not null
                ? _inner.UpsertUsageEventsAsync(events, cancellationToken)
                : Task.FromResult(new HarnessUsageWriteResult(events.Count, 0, 0, 0, 0, 0, 0, 0, 0));
        }

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default)
        {
            UpsertUsageEventsCalls++;
            GuardWrite();
            return _inner is not null
                ? _inner.UpsertUsageEventsAsync(events, dedupContext, cancellationToken)
                : Task.FromResult(new HarnessUsageWriteResult(events.Count, 0, 0, 0, 0, 0, 0, 0, 0));
        }

        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            GuardWrite();
            return _inner is not null
                ? _inner.ReconcileHigherTierEventsAsync(higherTierEvents, cancellationToken)
                : Task.FromResult(0);
        }

        public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default)
        {
            GetCheckpointCalls++;
            return _inner is not null
                ? _inner.GetCheckpointAsync(harnessId, sourcePath, cancellationToken)
                : Task.FromResult<HarnessCheckpoint?>(null);
        }

        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            UpsertCheckpointsCalls++;
            GuardWrite();
            return _inner is not null
                ? _inner.UpsertCheckpointAsync(checkpoint, cancellationToken)
                : Task.CompletedTask;
        }

        public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default)
        {
            UpsertCheckpointsCalls++;
            GuardWrite();
            return _inner is not null
                ? _inner.UpsertCheckpointsAsync(checkpoints, cancellationToken)
                : Task.CompletedTask;
        }

        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            if (_inner is null)
            {
                throw new InvalidOperationException("Inner store is required for overview queries.");
            }

            return _inner.GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken);
        }

        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            return _inner is not null
                ? _inner.GetUsageByHarnessAsync(fromUtc, toUtc, cancellationToken)
                : Task.FromResult<IReadOnlyList<HarnessUsageBreakdownRow>>(Array.Empty<HarnessUsageBreakdownRow>());
        }

        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default)
        {
            OtherCalls++;
            return _inner is not null
                ? _inner.GetUsageByBillingProviderAsync(fromUtc, toUtc, cancellationToken)
                : Task.FromResult<IReadOnlyList<BillingProviderUsageBreakdownRow>>(Array.Empty<BillingProviderUsageBreakdownRow>());
        }

        private void GuardWrite()
        {
            if (_throwOnAnyWrite)
            {
                throw new InvalidOperationException("Unexpected store write in strict read-only/degraded test.");
            }
        }
    }
}
