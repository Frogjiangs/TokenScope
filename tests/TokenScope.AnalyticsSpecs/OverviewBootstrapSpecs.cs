using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

internal static class OverviewBootstrapSpecs
{
    private static readonly DateTimeOffset At = new(DateTime.UtcNow.Date.AddDays(-2).AddHours(12));
    private static readonly OverviewQuery Utc = new("bootstrap", TimeZoneInfo.Utc);
    private static readonly OverviewQuota None = new([], []);

    public static async Task RunAsync()
    {
        NativeOpenAiWindow();
        await ReadingDuringTheCalculationAsync();
        await ReadLedgerValuesAsync();
        await CachedModelsAsync();
        await SessionRefreshAsync();
        await LedgerAsync();
        await FixtureOpenCodeAsync();
        DeepSeek();
        Calendar();
        FrozenDays();
        ClosedWindows();
        Queries();
        await PublicationAsync();
    }

    private static void NativeOpenAiWindow()
    {
        var observed = At.AddSeconds(-40);
        var lead = new QuotaWindowStatus("primary", 18, 10080, At.AddDays(1), "pro",
            QuotaSources.CodexLocalJsonl, observed, observed, false, false, false, ProvenanceGrade.LocalExact)
            { AccountKey = "verified-test-account" };
        var direct = LocalDashboardHost.NativeOpenAiBalances(lead, At);
        Check(direct.Length == 2 && direct.All(b => b is { Basis: "native", State: "active", PoolKey: "primary",
            ScopeKey: "current", RemainingPercent: 82, FullTokens: null, RemainingTokens: null }),
            "A verified official percentage must not wait for, or fabricate, a model calibration.");
        Check(direct.Select(b => b.Model).SequenceEqual(OverviewUsageProjector.MissingBalances("openai").Select(b => b.Model)),
            "The native reading must not change the two model slots.");
        Check(!JsonSerializer.Serialize(direct).Contains(lead.AccountKey!, StringComparison.Ordinal), "No account identifier on the wire.");
        var anonymous = lead with { AccountKey = null, Source = QuotaSources.CodexAppServerV2 };
        var paired = anonymous with { VerifiedPeer = ("verified-test-account", At.AddMinutes(-12)) };
        var corroborated = LocalDashboardHost.NativeOpenAiBalances(paired, At);
        Check(corroborated.All(b => b.ValidUntil == At.AddMinutes(3) && b.ObservedAt == observed && b.RemainingPercent == 82),
            "The older matching witness limits the lifetime without replacing the observation.");
        Check(LocalDashboardHost.NativeOpenAiBalances(lead with { UsedPercent = 100, ResetsAt = At.AddMinutes(1) }, At)
            .All(b => b.RemainingPercent == 0 && b.ValidUntil == At.AddMinutes(1)), "Real zero and the earlier reset are both meaningful.");
        foreach (var invalid in new QuotaWindowStatus?[] { null, anonymous, lead with { AccountKey = "local" },
            lead with { HasConflict = true }, lead with { IsStale = true }, lead with { IsLastGood = true },
            lead with { ResetsAt = At }, lead with { UsedPercent = double.NaN }, lead with { UsedPercent = -1 },
            lead with { Source = QuotaSources.LegacyFlat }, lead with { ObservedAt = At.AddSeconds(1) },
            lead with { ObservedAt = At.AddMinutes(-15) }, paired with { VerifiedPeer = ("test", At.AddMinutes(-15)) },
            paired with { VerifiedPeer = ("test", observed.AddSeconds(1)) } })
            Check(LocalDashboardHost.NativeOpenAiBalances(invalid, At).All(b => b.RemainingPercent is null),
                "An expired, conflicting, unverified or future receipt cannot supply current quota.");
    }

    // Reading the ledgers takes seconds, and Codex stores a reading every few seconds while it works.
    private static async Task ReadingDuringTheCalculationAsync()
    {
        var root = Directory.CreateTempSubdirectory("overview-quota-clock-");
        try
        {
            var fixture = FixtureSources.Open(root.FullName);
            Directory.CreateDirectory(fixture.CodexSessionsRoot);
            var db = new TelemetryRepository(Path.Combine(root.FullName, "ledger.db"));
            await db.InitializeAsync();
            await using var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = fixture.CodexSessionsRoot, CaptureMessageContent = false },
                new TelemetryIngestor(new CodexEventParser(), db), db);
            await using var host = new LocalDashboardHost(db, collector,
                new SettingsStore(Path.Combine(root.FullName, "settings.json")), new CodexProcessMonitor(), root.FullName,
                sessionTitleIndex: new CodexSessionTitleIndex(db, fixture.CodexSessionIndex));
            host.AttachFixtureSources(fixture);
            var read = typeof(LocalDashboardHost).GetMethod("ReadOverviewAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .CreateDelegate<Func<OverviewQuery, DateTimeOffset, CancellationToken, Task<OverviewRead>>>(host);
            var clock = DateTimeOffset.UtcNow;
            var reset = clock.AddDays(3).ToUnixTimeSeconds();
            async Task Store(DateTimeOffset at, int used)
            {
                var native = JsonSerializer.Serialize(new { accountId = "11111111-1111-4111-8111-111111111111",
                    rateLimitsByLimitId = new { codex = new { planType = "pro",
                        primary = new { usedPercent = used, windowDurationMins = 10080, resetsAt = reset } } } });
                var seen = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(native, at, at);
                var poll = CodexAppServerQuotaClient.ParseRateLimitsResult(native, at) with
                {
                    AccountScopeHash = new string('a', 64),
                    AccountScopeProvenance = TelemetryRepository.AccountReadEmailScopeSourceV12,
                    RateLimitObservations = seen.Observations, RateLimitAccountLinks = seen.AccountLinks
                };
                await new CodexQuotaCollector(db, _ => Task.FromResult(poll)).CollectOnceAsync();
            }
            async Task Shows(DateTimeOffset asked, DateTimeOffset at, int left, string why)
            {
                var packet = await read(Utc, asked, default);
                var rows = packet.Views.Overview.Balances.Where(b => b.Provider == "openai").ToArray();
                Check(rows.Length == 2 && rows.All(b => b.State == "active" && b.RemainingPercent == left && b.ObservedAt == at), why);
                Check(packet.QuickLook is { } look && look.AsOf == asked && look.Rows.Single(r => r.Provider == "openai")
                    is { State: "current" } window && window.RemainingPercent == left && window.ObservedAt == at, "Quick look: " + why);
            }

            var first = clock.AddMinutes(-3);
            await Store(first, 40);
            await Shows(clock, first, 60, "A reading from before the calculation is its balance.");
            var second = clock.AddMinutes(-1);
            await Store(second, 41);
            await Shows(second.AddSeconds(-4), second, 59,
                "A reading stored while the ledgers were read is the newest there is, not one from the future.");
            var lead = await db.ReadOverviewLeadAsync(second.AddSeconds(-4), default);
            Check(lead is { IsStale: false, HasConflict: false, UsedPercent: 41, AccountKey: not null } && lead.ObservedAt == second,
                "A reading stored after the caller took its time lost its account.");
            Check((await db.ReadOverviewLeadAsync(clock.AddMinutes(20), default))?.IsStale == true,
                "An old reading must still age by the time it is asked for.");
            await Store(DateTimeOffset.UtcNow.AddMinutes(5), 42);
            var future = await read(Utc, DateTimeOffset.UtcNow, default);
            Check(future.Views.Overview.Balances.Where(b => b.Provider == "openai").All(b => b.RemainingPercent is null),
                "A reading ahead of the real clock cannot supply current quota.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static void DeepSeek()
    {
        const string flash = "deepseek-v4.1-flash:1214";
        var at = At.AddMinutes(-5);
        var claude = new OverviewLedger([new(at, "claude-opus-5-5", 7, "s")], [], true)
        {
            DeepSeek = [new(at, "s", DeepSeekUsage.Label(flash), 3, 5, 2),
                new(at.AddDays(-1), "s2", DeepSeekUsage.Label(flash), 1, 10, 9)]
        };
        OverviewTurn Turn(string session, string instance, bool go = true) =>
            new OverviewTurn("deepseek", instance, session, session, "id-" + session, at, flash,
                100, true, false, 20, 70, 10) { OpenCode = go };
        var source = new OverviewT3([Turn("s", "claudeAgent", false), Turn("s2", "claudeAgent_ollama_1", false),
            Turn("g", "opencode"), Turn("h", "opencode_go_2"), Turn("i", "opencode_2") with { Complete = false }], true)
        {
            OpenCode = new([new(at, "g", DeepSeekUsage.Label("opencode-go/deepseek-v4.1-flash"), 1, 2, 3)], ["g"], false)
        };
        var views = OverviewUsageProjector.Build(Utc, At, new([], [], true), claude, source, None);
        var unknown = OverviewUsageProjector.Build(Utc, At, new([], [], true), new([], [], true),
            new([], false), None);
        Check(unknown.Deepseek.Usage[0].Exact is null,
            "An incomplete DeepSeek source with no measured calls became verified zero.");
        var quiet = OverviewUsageProjector.Build(Utc, At, new([], [], true), new([], [], true),
            new([], true), None);
        Check(quiet.Deepseek.Usage[0].Exact == 0, "A covered quiet day must remain an explicit zero.");
        Check(views.Anthropic.Balances.Count(b => b.Model == "claude-opus-5-6") == 2
            && views.Anthropic.Models48h.Single().Model == "claude-opus-5-5",
            "Current Opus cards should not rename the historical 5.5 ledger.");
        var ds = views.Deepseek;
        var today = ds.Usage[0].Parts.Single();
        Check(today is { Exact: 116, NativeExact: 16, T3Unique: 100, Coverage: "partial" } &&
            today.Details!.Single(d => d.Channel == "O1").Exact == 10 &&
            today.Details!.Single(d => d.Channel == "G1").Exact == 6 &&
            today.Details!.Single(d => d.Channel == "G3").Missing == 1 &&
            ds.Usage[1].Exact == 20 && ds.Usage[^1].Exact == 136 &&
            ds.Usage[^1].Parts.Single().Details!.Length == 5, "DeepSeek duplicate, fallback or window.");
        Check(views.Anthropic.Usage[0].Exact == 7 && views.Overview.Usage[0].Exact == 123 &&
            ds.Models48h.Single().Exact == 136 && ds.TokenFlow.Single().Buckets.Sum(b => b.Exact) == 116 &&
            ds.Balances.Length == 0 && ds.QuotaHistory.Length == 0, "Separate usage without invented quota.");
        Check(DeepSeekUsage.IsModel("  DEEPSEEK-v4.1-flash:1214") && !DeepSeekUsage.IsModel("not-deepseek-v4")
            && DeepSeekUsage.Label("deepseek-v4.1-flash-fast") != DeepSeekUsage.Label(flash), "Model boundaries.");
    }

    private static void ClosedWindows()
    {
        var reset = DateTimeOffset.Parse("2026-11-04T15:00:00Z");
        var at = reset.AddHours(-1);
        var pool = new QuotaForecastV2Service.ClosedPool();
        QuotaRuler Project(string account, DateTimeOffset stamp, bool native = false)
        {
            var ruler = new QuotaRuler
            {
                Start = at, Reset = reset,
                Readings = [new ForecastReading(stamp, at, reset, 10, "codex_app_server", HasNativeAccountId: native)]
            };
            var next = new QuotaForecastV2Service.ClosedPool();
            List<QuotaRuler> windows = [ruler];
            QuotaForecastV2Service.PriceWindows(windows, [], "round", TimeSpan.Zero, [],
                false, pool, next, reset, account);
            pool = next;
            return windows[0];
        }
        var first = Project("a", at);
        Check(ReferenceEquals(first, Project("a", at)), "Identical closed window was not reused.");
        var second = Project("b", at);
        Check(!ReferenceEquals(first, second), "Anonymous readings crossed account scopes.");
        var verified = Project("b", at, native: true);
        Check(!ReferenceEquals(second, verified) && pool.Windows.Keys.Single().HasNativeAccountId,
            "An anonymous meter and a native identity shared a key.");
        var shifted = Project("b", at.ToOffset(TimeSpan.FromHours(2)));
        Check(shifted.First.At.Offset == TimeSpan.FromHours(2), "A cached UTC timestamp replaced a different offset.");
    }

    private static void FrozenDays()
    {
        var now = DateTimeOffset.Parse("2026-11-04T15:20:00Z");
        var zone = AnalyticsCalendar.Resolve("America/New_York");
        var rows = Enumerable.Range(0, 100).SelectMany(i => new[]
        {
            new OverviewNativeRow(now.AddDays(-i).AddHours(-15), "model", 11, "local"),
            new OverviewNativeRow(now.AddDays(-i).AddHours(-2), "model", 4, "local"),
            new OverviewNativeRow(now.AddDays(-i).AddHours(-3), null, 8, "local", Estimated:true)
        }).ToArray();
        var late = new OverviewNativeRow(now.AddDays(-25), "model", 13, "local");
        var full = new OverviewLedger([late, .. rows], [], true);
        var raw = full.Rows;
        foreach (var (hours, seconds) in new[] { (1, 60), (168, 3600), (2160, 43200) })
        {
            var query = new OverviewQuery("bootstrap", zone, Hours: hours, BucketSeconds: seconds);
            var panel = OverviewUsageProjector.Build(query, now, full, OverviewLedger.Missing,
                OverviewT3.Missing, None).Openai;
            foreach (var period in panel.Usage)
            {
                var facts = raw.Where(r => !(r.At < period.From) && r.At < period.To).ToArray();
                Check(period.Exact == facts.Where(r => !r.Estimated).Sum(r => r.Tokens)
                    && period.OpenaiEstimatedDelta == facts.Where(r => r.Estimated).Sum(r => r.Tokens),
                    "A whole-day subtotal changed a DST cut, backfill or rolling window.");
            }
        }
    }

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private static async Task ReadLedgerValuesAsync()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        var values = new SqliteReadText();
        string[] names = ["A-会话", "a-会话", "é", "e\u0301", "A-会话"];
        string? first = null;
        for (var i = 0; i < names.Length; ++i)
        {
            var at = At.AddMilliseconds(i + 123);
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT $name, $ms, $precise, $offset";
            command.Parameters.AddWithValue("$name", names[i]);
            command.Parameters.AddWithValue("$ms", ClaudeCodeStore.Format(at));
            command.Parameters.AddWithValue("$precise", at.AddTicks(7).UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$offset", at.AddTicks(3).ToOffset(TimeSpan.FromHours(2)).ToString("O"));
            await using var reader = await command.ExecuteReaderAsync();
            Check(await reader.ReadAsync(), "Missing fixture.");
            var name = values.Read(reader, 0);
            first ??= name;
            Check(name == names[i] && (i != names.Length - 1 || ReferenceEquals(name, first)), "Meter identity changed.");
            Check(SqliteReadText.Timestamp(reader, 1).EqualsExact(at) &&
                SqliteReadText.Timestamp(reader, 2).EqualsExact(at.AddTicks(7)) &&
                SqliteReadText.Timestamp(reader, 3).EqualsExact(at.AddTicks(3)), "Ledger precision or UTC conversion changed.");
        }
    }

    private static async Task CachedModelsAsync()
    {
        var root = Directory.CreateTempSubdirectory("overview-model-window-");
        var path = Path.Combine(root.FullName, "fixture.db");
        var repository = new TelemetryRepository(path);
        try
        {
            await repository.InitializeAsync();
            await using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await db.OpenAsync();
                foreach (var (name, hours, amount) in new[] { ("old", -49, 1), ("edge", -48, 2), ("middle", -36, 4),
                    ("now", -1, 8), ("ahead", 1, 16) })
                {
                    await using var sql = db.CreateCommand();
                    sql.CommandText = """
                        INSERT INTO codex_response_ledger
                          (issuer,response_id,content_fingerprint,ledger_epoch,session_id,turn_id,observed_at,
                           source_path,source_ordinal,source_line_offset,input_tokens,cached_input_tokens,
                           cache_write_input_tokens,output_tokens,reasoning_output_tokens,total_tokens,
                           session_kind,inserted_at,record_model)
                        VALUES ('issuer',$id,'fp',$epoch,'Session','Turn',$at,'file',$amount,$amount,$amount,0,
                                0,0,0,$amount,'main',$at,'gpt-6.3-astra');
                        """;
                    sql.Parameters.AddWithValue("$epoch", TelemetryRepository.CodexResponseLedgerEpoch);
                    sql.Parameters.AddWithValue("$at", At.AddHours(hours).UtcDateTime.ToString("O"));
                    sql.Parameters.AddWithValue("$id", name);
                    sql.Parameters.AddWithValue("$amount", amount);
                    await sql.ExecuteNonQueryAsync();
                }
            }
            var ledger = await repository.ReadOverviewCodexForCacheAsync(At, default);
            var model = OverviewUsageProjector.Build(Utc, At, ledger with { Complete = true },
                OverviewLedger.Missing, OverviewT3.Missing, None).Openai.Models48h;
            Check(model.Length == 1 && model.Single() is { Model: "gpt-6.3-astra", Exact: 14 },
                "The extra cache day must not discard the first 24 hours of the model breakdown.");
            Check(ledger.Anchors.Count == 1 && ledger.Anchors[("session","turn")].Tokens == 31,
                "Every native response still contributes to the turn anchor.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive:true);
        }
    }

    private static async Task SessionRefreshAsync()
    {
        var ledgerVersion = TelemetryRepository.ActiveCodexUsageLedgerGeneration;
        if (ledgerVersion != 2) return;
        var root = Directory.CreateTempSubdirectory("overview-refresh-");
        try
        {
            var fixture = FixtureSources.Open(root.FullName);
            Directory.CreateDirectory(fixture.CodexSessionsRoot);
            var db = new TelemetryRepository(Path.Combine(root.FullName, "ledger.db"));
            await db.InitializeAsync();
            await using var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = fixture.CodexSessionsRoot, CaptureMessageContent = false },
                new TelemetryIngestor(new CodexEventParser(), db), db);
            await using var host = new LocalDashboardHost(db, collector,
                new SettingsStore(Path.Combine(root.FullName, "settings.json")), new CodexProcessMonitor(), root.FullName,
                sessionTitleIndex: new CodexSessionTitleIndex(db, fixture.CodexSessionIndex));
            host.AttachFixtureSources(fixture);
            var read = typeof(LocalDashboardHost).GetMethod("ReadCachedCodexLedgerAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .CreateDelegate<Func<DateTimeOffset, CancellationToken, Task<OverviewLedger>>>(host);
            CodexResponseLedgerTracker Tracker(string key) => new(Path.Combine(fixture.CodexSessionsRoot,
                "rollout-2026-12-01T10-00-00-" + key + ".jsonl"));
            var a = Tracker("aaaaaaaa-1111-4111-8111-111111111111");
            var b = Tracker("bbbbbbbb-2222-4222-8222-222222222222");
            async Task Append(CodexResponseLedgerTracker t, string id, int amount, string fp = "b",
                string? model = "gpt-6.3-astra", string? alias = null)
            {
                var stamp = id == "kept" && t == b ? At.AddHours(-48).AddMinutes(1)
                    : At.AddHours(-3).AddMinutes(t.Stats.RecordsSeen);
                t.Stats.FirstRecordAt ??= stamp;
                t.Stats.RecordsSeen++;
                t.ProcessedOffset += 100;
                var batch = new CodexResponseLedgerBatch();
                batch.Responses.Add(new("test", fp, id, alias ?? t.OwnerSessionId, null, id, null, stamp,
                    t.SourcePath, t.Stats.RecordsSeen, t.ProcessedOffset, new(amount, 0, 0, 0, 0, amount),
                    model, null, null, "main", null, null, null));
                await db.ApplyCodexResponseLedgerBatchAsync(t, batch, t.ProcessedOffset, At.UtcDateTime, true);
            }
            async Task<OverviewLedger> Verify(int minutes)
            {
                var now = At.AddMinutes(minutes);
                var actual = await read(now, default);
                var full = await db.ReadOverviewCodexForCacheAsync(now, default);
                static IEnumerable<OverviewNativeRow> Rows(OverviewLedger value) => value.Rows
                    .OrderBy(r => r.Session, StringComparer.Ordinal).ThenBy(r => r.At).ThenBy(r => r.Tokens);
                Check(Rows(actual).SequenceEqual(Rows(full))
                    && actual.Anchors.Count == full.Anchors.Count
                    && full.Anchors.All(kv => actual.Anchors.GetValueOrDefault(kv.Key) == kv.Value),
                    $"Session refresh changed a usage row or turn anchor at {minutes}.");
                return actual;
            }

            await Append(a, "first", 100);
            await Append(b, "kept", 250);
            var before = await Verify(0);
            await Append(a, "second", 40, model: null);
            var after = await Verify(1);
            Check(before.Rows.Length == 2 && before.Anchors.Count == 2, "Updating the cache mutated the prior snapshot.");
            var kept = before.Rows.Single(r => r.Session == b.OwnerSessionId);
            Check(ReferenceEquals(kept, after.Rows.Single(r => r.Session == b.OwnerSessionId)),
                "Appending one response rebuilt the unchanged session.");
            // Real collector path. A later model-less context can supersede
            // a counter-only turn even when there is no new native response.
            var file = a.SourcePath;
            TokenSample Counter(int n, string session)
            {
                var total = new TokenUsage(16 * (n + 1), 0, 0, 0, 0, 16 * (n + 1));
                var delta = new TokenUsage(16, 0, 0, 0, 0, 16);
                var id = "counter-" + session + n;
                return new(id, "codex", session, At.AddMinutes(-20 + 5 * n), total, delta, false, ProvenanceGrade.LocalExact)
                    { LogicalEventKey = id, TokenOrdinal = n, SemanticFingerprint = id };
            }
            var counter = Counter(0, "counter-only");
            var version = db.OverviewUsageRevision;
            await db.CommitCollectorTokenBatchAsync([counter], new(file, 100, 100, At, null, At),
                new("codex", file, 100, "one", At));
            var withTail = await Verify(1);
            Check(withTail.Rows.Any(r => r.Session == counter.SessionId && r.Tokens == 16)
                && ReferenceEquals(kept, withTail.Rows.Single(r => r.Session == b.OwnerSessionId)),
                "Collector missed new tokens or replaced a clean session.");
            var tailVersion = db.OverviewUsageRevision;
            Check(db.ChangedOverviewSessions(version, tailVersion)?.SetEquals([counter.SessionId]) == true,
                "Collector did not publish the one changed owner.");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    await db.CommitCollectorTokenBatchAsync([Counter(1, counter.SessionId)],
                        new(file, 200, 200, At, null, At), new("codex", file, 200, "cancel", At), cancelled.Token);
                    throw new InvalidOperationException("Cancelled collector batch was accepted.");
                }
                catch (OperationCanceledException) { }
                Check(db.OverviewUsageRevision == tailVersion && ReferenceEquals(withTail, await read(At.AddMinutes(1), default)),
                    "Cancelled collector batch invalidated the cache.");
            }
            var firstCount = Counter(0, a.OwnerSessionId);
            var nextCount = Counter(1, a.OwnerSessionId);
            await db.CommitCollectorTokenBatchAsync([firstCount, nextCount], new(file, 200, 200, At, null, At),
                new("codex", file, 200, "two", At));
            var pair = new CodexResponseLedgerBatch();
            pair.Pairs.Add(new("test", "first", a.OwnerSessionId, firstCount.Timestamp, 1, file));
            pair.TurnContexts.Add(new("without-response", a.OwnerSessionId, "gpt-6.2-sol", null, At.AddMinutes(-19), file, 2));
            await db.ApplyCodexResponseLedgerBatchAsync(a, pair, a.ProcessedOffset, At.UtcDateTime, true);
            var uncovered = await Verify(1);
            Check(uncovered.Rows.Any(r => r.Session == a.OwnerSessionId && r.At == nextCount.Timestamp && r.Tokens == 16),
                "Counter-only turn fixture was never visible.");
            var late = new CodexResponseLedgerBatch();
            late.TurnContexts.Add(new("later", a.OwnerSessionId, null, null, At.AddMinutes(-17), file, 3));
            await db.ApplyCodexResponseLedgerBatchAsync(a, late, a.ProcessedOffset, At.UtcDateTime, true);
            Check(!(await Verify(1)).Rows.Any(r => r.Session == a.OwnerSessionId && r.At == nextCount.Timestamp),
                "An older context still exposed a counter after a model-less turn replaced it.");

            var evidence = new CodexResponseLedgerBatch();
            evidence.TurnContexts.Add(new("second", a.OwnerSessionId, "gpt-6.2-sol", null, At, a.SourcePath, 1));
            await db.ApplyCodexResponseLedgerBatchAsync(a, evidence, a.ProcessedOffset, At.UtcDateTime, true);
            var atTwo = await Verify(2);
            Check(atTwo.Rows.Any(r => r.Model == "gpt-6.2-sol"), "Late model evidence was missed.");
            Check(kept.Model is not null && atTwo.Rows.Single(r => r.Session == b.OwnerSessionId).Model is null,
                "A retained model crossed the 48-hour cutoff or the old ledger was mutated.");
            await Append(a, "third", 10);
            await Append(b, "fourth", 12);
            var beforeVariant = await Verify(3);
            var expected = db.OverviewUsageRevision;
            await Append(a, "local", 25);
            var scheduled = db.OverviewUsageRevision;
            var owners = db.ChangedOverviewSessions(expected, scheduled);
            Check(owners?.SetEquals([a.OwnerSessionId]) == true, "Local refresh was not scheduled.");
            // A different commit wins between choosing sessions and opening the read transaction.
            await Append(a, "kept", 300, fp: "a");
            var activity = db.CollectorMetrics!;
            long Count(string operation) => activity.Snapshot().Operations.SingleOrDefault(
                entry => entry.Operation == "overview.usage.codex." + operation)?.Count ?? 0;
            var priorFull = Count("read");
            var priorPartial = Count("sessions");
            var racing = await db.ReadOverviewCodexAsync(At.AddMinutes(4), default, At.AddDays(1),
                beforeVariant, owners, scheduled);
            Check(!racing.Anchors.ContainsKey((b.OwnerSessionId, "kept")),
                "A stale set of dirty sessions counted the displaced owner twice.");
            Check(priorFull > 0 && priorPartial > 0 && Count("read") == priorFull && Count("sessions") == priorPartial + 1,
                "A commit that came in between had the whole ledger read, or the read disappeared from the timings.");
            Check(!(await Verify(4)).Anchors.ContainsKey((b.OwnerSessionId, "kept")),
                "The old owner kept an anchor after a cross-session variant won.");
            // An old baseline need not be visible in the cached rows. A
            // logical-key promotion can retain its original, mixed-case owner.
            var promoted = Counter(0, "legacy-owner");
            var baseline = promoted with { IsBaseline = true, Delta = null, SessionId = "LEGACY-OWNER" };
            await db.InsertTokenSampleWithOutcomeAsync(baseline);
            await using (var writer = new SqliteConnection($"Data Source={Path.Combine(root.FullName, "ledger.db")};Pooling=False"))
            {
                await writer.OpenAsync();
                await using var sql = writer.CreateCommand();
                sql.CommandText = "UPDATE token_samples SET event_key='legacy-input' WHERE session_id='LEGACY-OWNER'";
                Check(await sql.ExecuteNonQueryAsync() == 1, "Missing upgraded baseline fixture.");
            }
            var cold = await Verify(4);
            Check(cold.CanReplaceSessions && !cold.Rows.Any(r => r.Session == promoted.SessionId),
                "An invisible baseline should not be part of the usage ledger.");
            await db.CommitCollectorTokenBatchAsync([promoted], new(file, 300, 300, At, null, At),
                new("collector", file, 300, "promotion", At));
            var restored = await Verify(5);
            Check(!restored.CanReplaceSessions && restored.Rows.Count(r => r.Session == promoted.SessionId && r.Tokens == 16) == 1,
                "The original spelling was lost or an upgraded baseline was omitted.");
            await Append(a, "alias", 25, alias: a.OwnerSessionId.ToUpperInvariant());
            await Verify(5);
            await Append(a, "fifth", 20);
            await Verify(6);
            await Verify(0);
            await Verify(24 * 60 + 1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task LedgerAsync()
    {
        var root = Directory.CreateTempSubdirectory("overview-w4-");
        var path = Path.Combine(root.FullName, "codex.db");
        var repository = new TelemetryRepository(path);
        var claudePath = Path.Combine(root.FullName, "claude.db");
        try
        {
            var time = At.AddMinutes(-5);
            await repository.InitializeAsync();
            await using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await db.OpenAsync();
                await using var sql = db.CreateCommand();
                sql.CommandText = """
                    INSERT INTO codex_response_ledger
                        (issuer,response_id,content_fingerprint,ledger_epoch,session_id,turn_id,observed_at,
                         source_path,source_ordinal,source_line_offset,input_tokens,cached_input_tokens,
                         cache_write_input_tokens,output_tokens,reasoning_output_tokens,total_tokens,session_kind,inserted_at)
                    VALUES ('issuer','r1','fp',$epoch,'s','t',$at,'file',1,0,80,30,0,20,8,100,'main',$at),
                           ('issuer','r2','fp',$epoch,'s',NULL,$at,'file',2,1,0,0,0,0,0,0,'main',$at),
                           ('issuer','r3','fp',$epoch,'s','',$at,'file',3,2,0,0,0,0,0,0,'main',$at);
                    INSERT INTO token_samples
                        (event_key,provider,session_id,observed_at,input_tokens,cached_input_tokens,
                         cache_write_input_tokens,output_tokens,reasoning_output_tokens,total_tokens,
                         delta_input_tokens,delta_output_tokens,delta_total_tokens,is_baseline,provenance,quality_epoch)
                    VALUES ('estimate','codex','s',$at,7,0,0,2,0,9,7,2,9,0,$estimate,$quality);
                    """;
                sql.Parameters.AddWithValue("$epoch", TelemetryRepository.CodexResponseLedgerEpoch);
                sql.Parameters.AddWithValue("$quality", TelemetryRepository.CurrentQualityEpoch);
                sql.Parameters.AddWithValue("$estimate", TokenAccountingContract.LegacyUnknownAuditProvenance);
                sql.Parameters.AddWithValue("$at", time.UtcDateTime.ToString("O"));
                await sql.ExecuteNonQueryAsync();
            }
            var codex = await repository.ReadOverviewCodexAsync(At, default);
            Check(codex.Anchors.Count == 1 && codex.Anchors[("s", "t")].Tokens == 100, "Empty native id matched.");
            var store = new ClaudeCodeStore(claudePath);
            await store.InitializeAsync();
            var record = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "c", time)
            {
                MessageKey = "m", RecordUuid = "u", Model = "observed", InputTokens = 3, CacheReadTokens = 4,
                CacheWrite5mTokens = 5, CacheWrite1hTokens = 7, OutputTokens = 1
            };
            await store.ApplyAsync(Path.Combine(root.FullName, "test.jsonl"), "c", "project", false,
                [record, record with { MessageKey = "m2", RecordUuid = "v" }], 2, 2, time);
            var fixture = FixtureSources.Open(root.FullName);
            await CreateTurnsAsync(fixture.T3Home, time);
            var service = new T3CodeAnalyticsService(fixture: fixture);
            service.AttachClaudeLedger(store, () => new("ready", [], 1, time, time, 2, null));
            var claude = await service.ReadOverviewClaudeAsync(At, default);
            Check(claude.Rows.Length == 2 && claude.Rows.All(r => r.Tokens == 20), "Claude message components.");
            var tracker = new SnapshotRevisionTracker();
            await service.RefreshOverviewTurnsAsync(tracker, default);
            var before = tracker.Capture();
            await service.RefreshOverviewTurnsAsync(tracker, default);
            Check(before == tracker.Capture() && before.InputRevisions.T3 == 1, "Replay advanced T3.");
            var turns = service.OverviewTurns;
            Check(turns.Turns.Count(t => t.Provider == "google") == 1, "Restored copy counted twice.");
            OverviewViews Build(OverviewAbsence[] proofs, OverviewT3? source = null, OverviewLedger? native = null) =>
                OverviewUsageProjector.Build(Utc, At, native ?? codex, claude, source ?? turns, None, proofs);
            var proof = new OverviewAbsence("openai", "i", "absent", time, At, true, true);
            var views = Build([proof]);
            var today = views.Overview.Usage[0];
            var ai = today.Parts[0];
            Check(today.Exact == 177 && today.OpenaiEstimatedDelta == 9 && ai.NativeExact == 100 && ai.T3Unique == 30
                && ai.Exact == 130 && ai.PendingKnown == 20 && ai.MismatchCount == 1, "177 exact / +9 / pending 20.");
            Check(today.Parts[1] is { Exact: 40, PendingKnown: 0, MismatchCount: 0 } &&
                today.Parts[2] is { NativeExact: null, T3Unique: 7, Exact: 7 }, "Claude overlap or Google.");
            Check(today.Parts.Take(2).All(p => p.Reasons.Contains("t3_overlap_excluded")), "Missing exclusion reason.");
            Check(views.Openai.TokenFlow.Single().Buckets.Sum(b => b.Exact) == 130 &&
                views.Openai.TokenFlow.Single().Buckets.Sum(b => b.OpenaiEstimatedDelta) == 9 &&
                views.Google.TokenFlow.Single() is { BucketSeconds: 60, Buckets.Length: 60 } &&
                views.Anthropic.TokenFlow.Single().Buckets.All(b => b.OpenaiEstimatedDelta is null), "Series boundaries.");
            var google = turns.Turns.Single(t => t.Provider == "google");
            var spread = Build([], turns with { Turns = turns.Turns.Select(t => t.Provider == "google"
                ? t with { StartedAt = time.AddMinutes(-5) } : t).ToArray() }).Google.TokenFlow.Single().Buckets;
            Check(google.StartedAt == time.AddDays(-1) && spread.Count(b => b.Exact > 0) > 1 &&
                spread.Sum(b => b.Exact) == google.Known, "Google turn not spread over its T3 start/completion.");
            Check(views.Overview.Models48h.Sum(m => m.Exact) == 177 && views.Openai.Models48h.Any(m => m.Model is null),
                "48h reconciliation and unknown model.");
            Check(Build([]).Overview.Usage[0].Exact == 147 &&
                Build([proof with { CompleteLedgerAndIndex = false }]).Overview.Usage[0].Exact == 147 &&
                Build([proof with { CoveredThrough = time.AddTicks(-1) }]).Overview.Usage[0].Exact == 147,
                "No closed coverage proof.");
            var late = codex with { Rows = [.. codex.Rows, new(time, null, 30, "absent")] };
            Check(Build([proof], native: late).Openai.Usage[0].Parts[0] is { NativeExact: 130, Exact: 130 },
                "Late native backfill must revoke prior independence.");
            var partial = turns with { Turns = turns.Turns.Select(t => t.Provider == "google"
                ? t with { Complete = false, Known = 5 } : t).ToArray() };
            Check(Build([], partial).Overview.Usage[0] is { Exact: 140, Coverage: "partial" }, "Partial Google became exact.");
            var snapshot = new OverviewSnapshot(before, 1, At, new(views, new(time, time, time, null)), "ready", false);
            var json = JsonSerializer.SerializeToElement(snapshot.Payload(Utc), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Check(json.GetProperty("defaultView").GetString() == "overview" &&
                json.GetProperty("views").EnumerateObject().Count() == 5 && json.GetProperty("views").TryGetProperty("deepseek", out _), "Bootstrap views.");
            VerifyCapacityFields(json, false);
            await HttpAsync(fixture, repository, store);
            await store.ApplyAsync(Path.Combine(root.FullName, "ollama.jsonl"), "c", "project", false,
                [record with { MessageKey = "ds", RecordUuid = "ds1", Model = "deepseek-v4.1-flash:1214" }], 1, 1, time);
            var split = await service.ReadOverviewClaudeAsync(At, default);
            Check(split.Rows.Length == 2 && split.DeepSeek.Single().Total == 20 &&
                (await store.GetTotalsAsync()).Messages == 2 && (await store.GetTotalsAsync(includeAllModels: true)).Messages == 3 &&
                (await store.GetSessionAggregatesAsync()).Single() is { Messages: 2, HasOtherProvider: true },
                "Mixed-session native Claude and DeepSeek separation.");
            var metrics = new RuntimeOperationMetrics();
            try
            {
                var empty = await service.ReadClaudePassAsync(At, metrics, default, new OverviewT3([], true));
                Check(empty.Anchors.Count == 0 && empty.Rows.SequenceEqual(split.Rows)
                    && empty.DeepSeek.SequenceEqual(split.DeepSeek),
                    "No matching T3 session should require zero Claude aliases, with all native rows preserved.");
                var scoped = await service.ReadClaudePassAsync(At, metrics, default, turns);
                Check(scoped.Anchors.Count == 1 && scoped.Anchors[("c", "v")].Tokens == 40
                    && scoped.Rows.SequenceEqual(split.Rows) && scoped.DeepSeek.SequenceEqual(split.DeepSeek),
                    "A newly visible T3 session must recover the cumulative earlier responses even on the same database version.");
                var repeat = await service.ReadClaudePassAsync(At.AddSeconds(1), metrics, default, turns);
                Check(ReferenceEquals(repeat.Usage, scoped.Usage)
                    && ReferenceEquals(repeat.Usage.Days(), scoped.Usage.Days())
                    && ReferenceEquals(repeat.Usage.Turns, scoped.Usage.Turns)
                    && repeat.Rows.SequenceEqual(scoped.Rows)
                    && repeat.Anchors.Count == scoped.Anchors.Count
                    && scoped.Anchors.All(p => repeat.Anchors.GetValueOrDefault(p.Key) == p.Value),
                    "An unchanged scoped pass lost its reusable ledger.");
                var all = await service.ReadClaudePassAsync(At.AddSeconds(2), metrics, default);
                Check(all.Anchors.Count == split.Anchors.Count && split.Anchors.All(p =>
                    all.Anchors.GetValueOrDefault(p.Key) == p.Value), "Unscoped readers still need all aliases.");
                Check(JsonSerializer.Serialize(OverviewUsageProjector.Build(Utc, At, codex, scoped, turns, None)) ==
                    JsonSerializer.Serialize(OverviewUsageProjector.Build(Utc, At, codex, split, turns, None)),
                    "Selective lookup changed a user-facing fact.");
            }
            finally { service.CloseClaudePass(); }
            CheckOpenCode(Path.Combine(root.FullName, "open-code.db"));
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            using var marker = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = claudePath, Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Default, Pooling = true
            }.ToString());
            SqliteConnection.ClearPool(marker);
            using var readMarker = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = claudePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
            SqliteConnection.ClearPool(readMarker);
            root.Delete(recursive: true);
        }
    }

    private static void CheckOpenCode(string path)
    {
        using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE session_v2(id TEXT PRIMARY KEY, time_updated,tokens_input,tokens_output,tokens_cache_read,tokens_reasoning,tokens_cache_write);
            CREATE TABLE session_message(session_id,type,seq,time_updated,data,time_created DEFAULT 500);
            INSERT INTO session_v2 VALUES ('g',1,1,2,3,4,5);
            INSERT INTO session_message(session_id,type,seq,time_updated,data) VALUES ('g','assistant',1,1000,
              '{"model":{"id":"deepseek-v4.1-flash"},"tokens":{"input":1,"output":2,"cache":{"read":3,"write":5},"reasoning":4}}'),
              ('g','assistant',2,1100,'{"model":{"id":"other"},"tokens":{"input":77}}'),
              ('g','assistant',3,1200,'{"model":{"id":"deepseek-v4.1-flash"}}');
            """;
        cmd.ExecuteNonQuery();
        var reader = new OpenCodeUsageReader(path);
        var read = reader.Read(["g"], default);
        Check(read.Complete && read.Covered.Contains("g") && read.Rows.Length == 2 &&
            read.Rows[0] is { Input: 6, Cached: 3, Output: 6, Total: 15 } && read.Rows[1].Total is null &&
            ReferenceEquals(read, reader.Read(["g"], default)), "OpenCode counter mapping, gaps or reuse.");
    }

    private static async Task FixtureOpenCodeAsync()
    {
        var root = Directory.CreateTempSubdirectory("overview-fixture-opencode-");
        try
        {
            var t3Home = Path.Combine(root.FullName, "t3_home");
            var t3Path = Path.Combine(Directory.CreateDirectory(Path.Combine(t3Home, "userdata")).FullName, "statev2.sqlite");
            var at = At.AddMinutes(-10);
            await using (var db = new SqliteConnection($"Data Source={t3Path};Pooling=False"))
            {
                await db.OpenAsync();
                await using var sql = db.CreateCommand();
                sql.CommandText = """
                    CREATE TABLE orchestration_v2_projection_provider_threads (
                        provider_thread_id TEXT PRIMARY KEY, driver TEXT, provider_instance_id TEXT, payload_json TEXT);
                    CREATE TABLE orchestration_v2_projection_provider_turns (
                        provider_turn_id TEXT PRIMARY KEY, provider_thread_id TEXT, run_attempt_id TEXT,
                        status TEXT, started_at TEXT, completed_at TEXT, payload_json TEXT);
                    CREATE TABLE orchestration_v2_projection_run_attempts (attempt_id TEXT, run_id TEXT);
                    CREATE TABLE orchestration_v2_projection_runs (run_id TEXT, payload_json TEXT);
                    INSERT INTO orchestration_v2_projection_provider_threads VALUES ('oc1','opencode','opencode',$thread);
                    INSERT INTO orchestration_v2_projection_provider_turns VALUES ('oc1','oc1',NULL,'completed',$at,$at,$payload);
                    """;
                sql.Parameters.AddWithValue("$at", at.ToString("O"));
                sql.Parameters.AddWithValue("$thread", JsonSerializer.Serialize(new { nativeThreadRef = new { nativeId = "oc-sess-1" } }));
                sql.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new
                {
                    nativeTurnRef = new { nativeId = "oc-turn-1" },
                    observedModels = new[] { "opencode-go/deepseek-v4.1-flash" },
                    turnTokenUsage = new { usageScope = "main_agent", usageStatus = "complete", inputTokens = 100, outputTokens = 20, cachedInputTokens = 50 }
                }));
                await sql.ExecuteNonQueryAsync();
            }

            var fixture = FixtureSources.Open(root.FullName);
            var service = new T3CodeAnalyticsService(fixture: fixture);
            var tracker = new SnapshotRevisionTracker();

            // 1. Without fixture opencode.db: stays Unavailable and never reads host profile.
            await service.RefreshOverviewTurnsAsync(tracker, default);
            var missing = service.OverviewTurns.OpenCode;
            Check(!missing.Complete && missing.Rows.Length == 0 && missing.Covered.Count == 0,
                "Fixture mode without fixture opencode.db must keep OpenCode Unavailable.");

            // 2. With fixture opencode.db in both rollback and WAL modes: loads strictly read-only without sidecar files.
            var ocDir = Directory.CreateDirectory(Path.Combine(root.FullName, ".local", "share", "opencode")).FullName;
            var ocDb = Path.Combine(ocDir, "opencode.db");
            foreach (var journalMode in new[] { "DELETE", "WAL" })
            {
                SqliteConnection.ClearAllPools();
                foreach (var leftover in Directory.GetFiles(ocDir)) File.Delete(leftover);
                await using (var db = new SqliteConnection($"Data Source={ocDb};Pooling=False"))
                {
                    await db.OpenAsync();
                    await using var sql = db.CreateCommand();
                    sql.CommandText = "PRAGMA journal_mode=" + journalMode + ";\n" + """
                        CREATE TABLE session_v2(id TEXT PRIMARY KEY, time_updated,tokens_input,tokens_output,tokens_cache_read,tokens_reasoning,tokens_cache_write);
                        CREATE TABLE session_message(session_id,type,seq,time_updated,data,time_created DEFAULT 500);
                        INSERT INTO session_v2 VALUES ('oc-sess-1',1,10,20,30,40,50);
                        INSERT INTO session_message(session_id,type,seq,time_updated,data) VALUES
                          ('oc-sess-1','assistant',1,$ms,'{"model":{"id":"opencode-go/deepseek-v4.1-flash"},"tokens":{"input":10,"output":20,"cache":{"read":30,"write":50},"reasoning":40}}');
                        """;
                    sql.Parameters.AddWithValue("$ms", at.ToUnixTimeMilliseconds());
                    await sql.ExecuteNonQueryAsync();
                }
                SqliteConnection.ClearAllPools();
                var beforeFiles = Directory.GetFiles(ocDir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Check(beforeFiles.SequenceEqual(["opencode.db"]), $"Setup ({journalMode}) expected only opencode.db.");
                var beforeWrite = File.GetLastWriteTimeUtc(ocDb);
                var modeService = new T3CodeAnalyticsService(fixture: fixture);
                await modeService.RefreshOverviewTurnsAsync(new SnapshotRevisionTracker(), default);
                var loaded = modeService.OverviewTurns.OpenCode;
                Check(loaded.Complete && loaded.Covered.Contains("oc-sess-1") && loaded.Rows.Length == 1
                    && loaded.Rows[0] is { Input: 60, Cached: 30, Output: 60, Total: 150 },
                    $"Fixture mode ({journalMode}) did not load DeepSeek readings from <fixtureRoot>\\.local\\share\\opencode\\opencode.db.");
                var afterFiles = Directory.GetFiles(ocDir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Check(afterFiles.SequenceEqual(beforeFiles) && File.GetLastWriteTimeUtc(ocDb) == beforeWrite,
                    $"Fixture OpenCode read ({journalMode}) created sidecar files or modified the db: {string.Join(", ", afterFiles)}");
            }

            // 3. Removing fixture opencode.db falls back to Unavailable cleanly.
            await service.RefreshOverviewTurnsAsync(tracker, default);
            Check(service.OverviewTurns.OpenCode.Complete && service.OverviewTurns.OpenCode.Rows.Length == 1,
                "Reused service did not load fixture opencode.db.");
            SqliteConnection.ClearAllPools();
            File.Delete(ocDb);
            await service.RefreshOverviewTurnsAsync(tracker, default);
            var removed = service.OverviewTurns.OpenCode;
            Check(!removed.Complete && removed.Rows.Length == 0,
                "Removing fixture opencode.db must fall back to Unavailable.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task HttpAsync(FixtureSources fixture, TelemetryRepository repository, ClaudeCodeStore store)
    {
        Directory.CreateDirectory(fixture.CodexSessionsRoot);
        var web = Directory.CreateDirectory(Path.Combine(fixture.Root, "web"));
        await using var collector = new CodexCollector(new CodexCollectorOptions
            { SessionsRoot = fixture.CodexSessionsRoot, CaptureMessageContent = false },
            new TelemetryIngestor(new CodexEventParser(), repository), repository);
        await using var claude = new ClaudeCodeCollector(store, Array.Empty<string>());
        await using var host = new LocalDashboardHost(repository, collector,
            new SettingsStore(Path.Combine(fixture.Root, "settings.json")), new CodexProcessMonitor(), web.FullName,
            sessionTitleIndex: new CodexSessionTitleIndex(repository, fixture.CodexSessionIndex));
        host.AttachFixtureSources(fixture);
        host.AttachClaudeQuotaSignals(new ClaudeQuotaSignalCollector(new ClaudeQuotaSignalStore(store.DatabasePath),
            fixture.ClaudeSignalOptions()));
        host.AttachClaudeCode(store, claude);
        await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(host.BaseUri!, "api/v1/overview/") };
        using var unauth = await client.GetAsync("bootstrap");
        Check((int)unauth.StatusCode == 401, "Overview bypassed local authorization.");
        client.DefaultRequestHeaders.Add("X-TokenScope-Token", host.GetDashboardUri().Fragment["#token=".Length..]);
        using var bad = await client.GetAsync("bootstrap?tz=UTC&tz=UTC");
        Check((int)bad.StatusCode == 400 && await bad.Content.ReadAsStringAsync() == "{\"error\":\"invalid_query\"}",
            "Duplicate query not rejected.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<JsonElement> Get(string url)
        {
            using var response = await client.GetAsync(url, timeout.Token);
            response.EnsureSuccessStatusCode();
            Check(response.Headers.CacheControl?.NoStore == true, "Missing no-store.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return json.RootElement.Clone();
        }
        var result = await Get("bootstrap?tz=UTC");
        while (result.GetProperty("refreshPending").GetBoolean() ||
               result.GetProperty("inputRevisions").GetProperty("t3").GetInt64() == 0)
        {
            await Task.Delay(25, timeout.Token);
            result = await Get("bootstrap?tz=UTC");
        }
        var usageList = result.GetProperty("views").GetProperty("overview").GetProperty("usage");
        var period90d = usageList.EnumerateArray().Single(p => p.GetProperty("period").GetString() == "90d");
        var all = usageList.EnumerateArray().Single(p => p.GetProperty("period").GetString() == "all");
        Check(result.GetProperty("refreshState").GetString() == "ready" &&
              usageList.GetArrayLength() == 7 &&
              period90d.GetProperty("exact").GetInt64() == 147 && period90d.GetProperty("openaiEstimatedDelta").GetInt64() == 9 &&
              all.GetProperty("exact").GetInt64() == 147 && all.GetProperty("openaiEstimatedDelta").GetInt64() == 9,
            "Wired HTTP bootstrap did not reconcile all native + T3 ledgers.");
        Check((await Get("snapshot?view=google&tz=UTC")).GetProperty("panel").GetProperty("usage").GetArrayLength() == 7 &&
              (await Get("quota-history?days=2&tz=UTC")).GetProperty("quotaHistory").GetArrayLength() >= 3 &&
              (await Get("token-flow?range=6h&view=openai&tz=UTC")).GetProperty("tokenFlow")[0]
                  .GetProperty("buckets").GetArrayLength() is 72 or 73, "Expanded route shape.");
    }

    private static async Task CreateTurnsAsync(string root, DateTimeOffset time)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "userdata")).FullName, "statev2.sqlite");
        await using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        await db.OpenAsync();
        await using var sql = db.CreateCommand();
        sql.CommandText = """
            CREATE TABLE orchestration_v2_projection_provider_threads (
                provider_thread_id TEXT PRIMARY KEY, driver TEXT, provider_instance_id TEXT, payload_json TEXT);
            CREATE TABLE orchestration_v2_projection_provider_turns (
                provider_turn_id TEXT PRIMARY KEY, provider_thread_id TEXT, run_attempt_id TEXT,
                status TEXT, started_at TEXT, completed_at TEXT, payload_json TEXT);
            CREATE TABLE orchestration_v2_projection_run_attempts (attempt_id TEXT, run_id TEXT);
            CREATE TABLE orchestration_v2_projection_runs (run_id TEXT, payload_json TEXT);
            """;
        await sql.ExecuteNonQueryAsync();
        async Task Turn(string id, string driver, string session, string? turn, int input, int output, DateTimeOffset instant)
        {
            sql.Parameters.Clear();
            sql.CommandText = """
                INSERT INTO orchestration_v2_projection_provider_threads VALUES ($id,$driver,'i',$thread);
                INSERT INTO orchestration_v2_projection_provider_turns VALUES ($id,$id,NULL,'completed',$at,$at,$payload);
                """;
            sql.Parameters.AddWithValue("$driver", driver);
            sql.Parameters.AddWithValue("$id", id);
            sql.Parameters.AddWithValue("$at", instant.ToString("O"));
            sql.Parameters.AddWithValue("$thread", JsonSerializer.Serialize(new { nativeThreadRef = new { nativeId = session } }));
            sql.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new
            {
                nativeTurnRef = new { nativeId = turn },
                turnTokenUsage = new { usageScope = "main_agent", usageStatus = "complete", inputTokens = input,
                    outputTokens = output, cachedInputTokens = 2, otherUsage = new { outputTokens = 99 } }
            }));
            await sql.ExecuteNonQueryAsync();
        }
        await Turn("one", "codex", "s", "t", 90, 20, time);
        await Turn("two", "codex", "s", null, 4, 1, time);
        await Turn("three", "codex", "s", "", 4, 1, time);
        await Turn("four", "codex", "s", "  ", 4, 1, time);
        await Turn("five", "codex", "s", "missing", 4, 1, time);
        await Turn("six", "codex", "absent", "valid", 20, 10, time);
        await Turn("seven", "claudeAgent", "c", "v", 35, 5, time);
        await Turn("eight", "antigravity", "g", "g1", 5, 2, time.AddDays(-1));
        await Turn("nine", "antigravity", "g", "g1", 5, 2, time);
    }

    private static void VerifyCapacityFields(JsonElement element, bool balance)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) VerifyCapacityFields(item, balance);
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in element.EnumerateObject())
        {
            var key = prop.Name.ToLowerInvariant();
            if (key.Contains("remaining") || key.Contains("capacity") || key.Contains("full"))
                Check(balance && key is "remainingpercent" or "remainingtokens" or "fulltokens", "Illegal capacity field.");
            VerifyCapacityFields(prop.Value, key == "balances");
        }
    }

    private static void Calendar()
    {
        var rows = new OverviewLedger([
            new(At.AddHours(-18), null, 1), new(At.AddHours(-11.5), null, 2), new(At.AddHours(-1), null, 4),
            new(At.AddHours(-11.5), null, 9, Estimated: true), new(At, null, 100)], [], true);
        OverviewPeriod[] Periods(string id, DateTimeOffset instant) => OverviewUsageProjector.Build(
            Utc with { Zone = AnalyticsCalendar.Resolve(id) }, instant, rows, OverviewLedger.Missing,
            new([], true), None).Openai.Usage;
        var ny = Periods("America/New_York", At);
        var sh = Periods("Asia/Shanghai", At);
        var utc = Periods("UTC", At);
        Check(ny[0].Exact == 4 && ny[1].Exact == 3 && ny[1].OpenaiEstimatedDelta == 9 &&
            sh[0].Exact == 7 && sh[1].Exact == 0 && utc[0].Exact == 6 && utc[1].Exact == 1 &&
            utc[0].OpenaiEstimatedDelta == 9 && utc[5].Exact == 7, "Calendar and half-open boundaries.");
        foreach (var (date, hours) in new[] { ("2026-03-09", 23), ("2026-11-02", 25) })
        {
            var prior = Periods("America/New_York", DateTimeOffset.Parse(date + "T12:00:00Z"))[1];
            Check(prior.To - prior.From == TimeSpan.FromHours(hours), "DST day length.");
        }
        var priorDay = At.AddHours(-13);
        var main = new OverviewLedger([new(priorDay, null, 10, "s"), new(At.AddMinutes(-1), null, 30, "s")],
            new() { [("s", "first")] = new(priorDay, 10), [("s", "second")] = new(At.AddMinutes(-1), 40) });
        var spans = new OverviewT3([
            new("anthropic", "i", "s", "first", "1", priorDay, null, 10, true),
            new("anthropic", "i", "s", "second", "2", At.AddMinutes(-1), null, 30, true)], true);
        var cross = OverviewUsageProjector.Build(Utc, At, OverviewLedger.Missing, main, spans, None);
        Check(cross.Anthropic.Usage[0].Parts[0] is { Exact: 30, MismatchCount: 0, PendingKnown: 0 },
            "Claude lost the previous day's anchor.");
        var capacity = new OverviewBalance("openai", "current", null, "primary", "gpt-6.3-astra", At.AddMinutes(-5),
            At.AddMinutes(1), 75, 25, 400, 100, [], "active", "full", At.AddMinutes(1), []);
        var timed = OverviewUsageProjector.Build(Utc, At, rows, main, spans, new([capacity], []));
        var current = new OverviewSnapshot(new("b", 0, InputRevisions.Zero), 1, At,
            new(timed, new(null, null, null, null)), "ready", false);
        var expired = current.WithdrawExpired(At.AddMinutes(1));
        Check(expired.Data.Views.Openai.Balances[0] is { RemainingTokens: null, RemainingPercent: null, UsedPercent: 75, State: "expired" } &&
              expired.Data.Views.Overview.Usage[0].Exact == current.Data.Views.Overview.Usage[0].Exact &&
              current.Data.Views.Openai.Balances[0].RemainingTokens == 100, "Expired balance or in-place mutation.");
        var money = new OverviewLedger([new(At.AddMinutes(-1), null, OverviewUsageProjector.MaxSafe + 1)], []);
        var overflow = OverviewUsageProjector.Build(Utc, At, money, OverviewLedger.Missing, OverviewT3.Missing, None);
        Check(overflow.Overview.Usage[0].Exact is null && overflow.Overview.Reasons.Contains("overflow"), "Unsafe JSON count.");
        var line = new OverviewLine("openai", null, "pool",
            [new(At.AddMinutes(-1), 5, At.AddHours(1), null), new(At.AddHours(-1), 85, At.AddMinutes(-5), null),
             new(At, 12, null, null)], []);
        var history = OverviewUsageProjector.Build(Utc, At, rows, OverviewLedger.Missing,
            OverviewT3.Missing, new([], [line])).Openai.QuotaHistory.Single();
        Check(history.Points is [{ UsedPercent: 85 }, { UsedPercent: 5, Gap: "reset" }], "History/reset ordering.");
    }

    private static void Queries()
    {
        static OverviewQuery? Parse(string route, string text)
        {
            var context = new DefaultHttpContext();
            context.Request.QueryString = new QueryString(text);
            return OverviewQuery.Parse(route, context.Request.Query);
        }
        Check(Parse("snapshot", "?tz=UTC") is null && Parse("snapshot", "?view=google&scope=one") is null &&
              Parse("bootstrap", "?tz=UTC&tz=UTC") is null && Parse("bootstrap", "?view=google") is null &&
              Parse("bootstrap", "?tz=Bad%2FZone") is null && Parse("bootstrap", "?tz=Eastern%20Standard%20Time") is null &&
              Parse("token-flow", "?range=1h&bucketSeconds=3600") is null && Parse("quota-history", "?days=91") is null &&
              Parse("quota-history", "?days=90")?.Days == 90 && Parse("token-flow", "?range=90d")?.BucketSeconds == 43200 &&
              Parse("quota-history", "?days=0") is null && Parse("token-flow", "?range=6h")?.BucketSeconds == 300 &&
              Parse("bootstrap", "?tz=America%2FNew_York")?.Zone.Id == "America/New_York", "Query validation.");
        Check(OverviewQuery.LocalZone().Id.Length > 0, "Local IANA zone.");
    }

    private static async Task PublicationAsync()
    {
        var tracker = new SnapshotRevisionTracker("boot");
        var gates = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var starts = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var count = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var service = new OverviewSnapshotService(tracker, async (query, at, token) =>
        {
            int i = Interlocked.Increment(ref count) - 1;
            starts[i].SetResult();
            await gates[i].Task.WaitAsync(token);
            return OverviewRead.Empty(query, at);
        }, stop.Token);
        var cold = service.Get(Utc);
        await starts[0].Task.WaitAsync(stop.Token);
        Check(cold.RefreshPending && cold.Data.Views.Overview.Usage.All(p => p.Exact is null) &&
            cold.Data.Views.Overview.TokenFlow.Length == 4 && cold.Data.Views.Overview.Balances.Length == 7,
            "Missing-source startup should have four structured panels and no synthetic zeros.");
        for (int i = 0; i < 2; ++i)
        {
            var captured = tracker.Capture();
            await Task.Delay(1010, stop.Token);
            for (int j = 0; j < 8; ++j)
            {
                tracker.Advance(SnapshotSource.Codex | SnapshotSource.Claude);
                service.Prewarm(Utc);
            }
            gates[i].SetResult();
            await starts[i + 1].Task.WaitAsync(stop.Token);
            var snapshot = service.Get(Utc);
            Check(snapshot.SnapshotSeq == cold.SnapshotSeq + i + 1 && snapshot.Fence == captured &&
                snapshot.RefreshPending && snapshot.RefreshState == "refreshing" && count == i + 2,
                "Continuous ingestion starved publication or failed to coalesce.");
        }
        gates[2].SetResult();
        while (service.Get(Utc).RefreshPending) await Task.Delay(5, stop.Token);
        var ready = service.Get(Utc);
        Check(count == 3 && ready.Fence == tracker.Capture() && service.Get(Utc).SnapshotSeq == ready.SnapshotSeq,
            "Final revision or cache hit.");
        var old = tracker.Capture();
        static void Never(long seq, bool pending) => throw new InvalidOperationException("Stale publication.");
        Check(!tracker.TryPublish(Utc.Key, old with { InputRevisions = old.InputRevisions with { Claude = 0, Codex = 200 } }, Never),
            "Regressed component accepted.");
        var delayed = Task.Delay(600, stop.Token);
        tracker.Advance(SnapshotSource.None, true);
        tracker.Advance(SnapshotSource.None, true);
        var changed = service.Get(Utc);
        gates[3].SetResult();
        await delayed;
        Check(changed.Fence.ScopeEpoch == 2 && changed.RefreshPending && !tracker.TryPublish(Utc.Key, old, Never)
              && !tracker.TryPublish(Utc.Key, old with { ScopeEpoch = 3 }, Never)
              && !new SnapshotRevisionTracker("new").TryPublish(Utc.Key, old, Never), "Delayed A-B-A/boot rejection.");
    }
}
