using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using ZstdSharp;

/// <summary>
/// WS-E: the per-response ledger built from token_usage_record, its evidence
/// order for model and service tier, copied-prefix exclusion, compaction,
/// idempotent resumable sweeps, and the single effective usage view.
/// </summary>
public static class CodexResponseLedgerSpecs
{
    private const string ThreadA = "11111111-1111-4111-8111-111111111111";
    private const string ThreadB = "22222222-2222-4222-8222-222222222222";
    private const string LegacyOnly = "33333333-3333-4333-8333-333333333333";
    private const string ThreadC = "44444444-4444-4444-8444-444444444444";
    private const string ThreadD = "55555555-5555-4555-8555-555555555555";
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(
        DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60 - 3600);

    public static Task CheckpointWritesAsync() => WithTieredLedgerAsync(true, async (sessions, repository, _, _) =>
    {
        var file = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
        var tracker = new CodexResponseLedgerTracker(file);
        var database = Path.GetFullPath(Path.Combine(sessions, "..", "usage.db"));
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        await db.OpenAsync();
        async Task<long> Scalar(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task Save(long offset, CodexResponseLedgerBatch? batch = null)
        {
            tracker.ProcessedOffset = offset;
            tracker.Stats.RecordsSeen = offset / 10;
            var write = await repository.ApplyCodexResponseLedgerBatchAsync(tracker, batch ?? new(), offset, T0.UtcDateTime, true);
            var stored = (await repository.GetCodexResponseLedgerCheckpointsAsync())[file];
            Expect(write.Checkpoint == stored, "The returned progress did not match the committed checkpoint.");
        }
        await Save(10);
        await Scalar("PRAGMA wal_checkpoint(TRUNCATE);");
        for (int i = 2; i <= 13; ++i) await Save(i * 10);
        var wal = new FileInfo(database + "-wal").Length;
        Console.WriteLine($"12 same-session advances: {wal} WAL bytes.");
        Expect(await Scalar("SELECT records_seen FROM codex_response_ledger_sources") == 13, "Progress with no first record was lost.");
        // UPDATE OF fires when an indexed column is assigned, even to the same
        // value. Detect that regression without relying on a fixed page size.
        await Scalar("""
            CREATE TRIGGER redundant_identity BEFORE UPDATE OF session_id, first_record_at ON codex_response_ledger_sources
            WHEN OLD.session_id IS NEW.session_id AND OLD.first_record_at IS NEW.first_record_at
            BEGIN SELECT RAISE(ABORT, 'redundant session index assignment'); END;
            """);
        await Save(140);
        var effective = TelemetryRepository.ActiveCodexUsageLedgerGeneration == 2;
        var usageBeforeCoverage = repository.OverviewUsageRevision;
        var forecastBeforeCoverage = repository.ForecastInputRevision;
        tracker.Stats.FirstRecordAt = T0;
        await Save(150);
        Expect((repository.OverviewUsageRevision > usageBeforeCoverage) == effective &&
               (repository.ForecastInputRevision > forecastBeforeCoverage) == effective,
            "First source evidence without a new response did not invalidate the old cumulative usage.");
        var covered = repository.OverviewUsageRevision;
        await Save(160);
        Expect(covered == repository.OverviewUsageRevision, "An ordinary cursor advance reloaded the overview.");
        tracker.Stats.RecordsSeen = 0;
        await repository.ApplyCodexResponseLedgerBatchAsync(tracker, new(), 160, T0.UtcDateTime, true);
        Expect((repository.OverviewUsageRevision > covered) == effective, "A source lost coverage without a revision.");
        var cleared = repository.OverviewUsageRevision;
        await Save(160);
        Expect((repository.OverviewUsageRevision > cleared) == effective, "A source regained coverage without a revision.");
        await Scalar("UPDATE codex_response_ledger_sources SET session_id='other-session';");
        await Save(170);
        Expect(await Scalar($"SELECT count(*) FROM codex_response_ledger_sources WHERE session_id='{ThreadA}' AND first_record_at IS NOT NULL AND byte_offset=170") == 1,
            "A genuine change of session identity or first observation was lost.");
        var identityChanged = repository.OverviewUsageRevision;
        tracker.Stats.FirstRecordAt = null;
        await Save(180);
        Expect((repository.OverviewUsageRevision > identityChanged) == effective, "Clearing the first record kept the previous usage.");
        Expect(await Scalar("SELECT count(*) FROM codex_response_ledger_sources WHERE first_record_at IS NULL") == 1,
            "A replay that cleared the first observation restored stale evidence.");
        await Scalar("""
            CREATE TRIGGER fail_checkpoint BEFORE UPDATE ON codex_response_ledger_sources
            WHEN NEW.byte_offset = 190 BEGIN SELECT RAISE(ABORT, 'simulated checkpoint failure'); END;
            """);
        var next = new CodexResponseLedgerBatch();
        next.Responses.Add(new("codex", new string('a',64), "checkpoint-retry", ThreadA, null, "turn", null,
            T0, file, 1, 1, new TokenUsage(10,0,0,0,0,10), "gpt-test", null, null, "root", null, null, null));
        try { await Save(190, next); throw new InvalidOperationException("Expected an interrupted transaction."); }
        catch (SqliteException e) when (e.Message.Contains("simulated checkpoint failure", StringComparison.Ordinal)) { }
        Expect(await Scalar("SELECT COUNT(*) FROM codex_response_ledger") == 0 &&
            await Scalar("SELECT byte_offset FROM codex_response_ledger_sources") == 180, "A failed checkpoint committed part of a batch.");
        await Save(200, next);
        await Save(200, next);
        var reopened = new TelemetryRepository(database);
        var rows = await reopened.GetCodexResponseLedgerCheckpointsAsync();
        Expect(rows.Count == 1 && rows[file].FileLength == 200 && await Scalar("SELECT COUNT(*) FROM codex_response_ledger") == 1,
            "Reopening or replaying the recovered checkpoint duplicated a response.");
    });

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-response-ledger-specs", Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(root, "sessions", "2026", "12", "01");
        var archived = Path.Combine(root, "archived_sessions");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archived);
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root, "usage.db"));
            await repository.InitializeAsync();
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            var fileB = Path.Combine(sessions, $"rollout-2026-12-01T10-05-00-{ThreadB}.jsonl");
            await File.WriteAllTextAsync(fileA, RootRollout(includeTail: false));
            await File.WriteAllTextAsync(fileB, SubagentRollout());
            // A compressed rollout the plain reader cannot open is counted.
            await File.WriteAllBytesAsync(Path.Combine(archived, "rollout-2026-11-01T00-00-00-44444444-4444-4444-8444-444444444444.jsonl.zst"), [0x28, 0xB5, 0x2F, 0xFD]);

            var service = new CodexResponseLedgerService(repository, new[] { Path.Combine(root, "sessions"), archived });
            var first = await service.SweepOnceAsync();
            Expect(first.ResponsesInserted == 5, $"First sweep inserted {first.ResponsesInserted} responses, expected 5 (4 own in A + 1 own in B).");
            Expect(first.CompactionsInserted == 1, "The compaction call was not recorded.");

            var rows = (await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                .ToDictionary(static row => row.ResponseId);
            Expect(rows.Count == 5, $"Ledger holds {rows.Count} responses, expected 5.");
            Expect(rows["resp_a1"] is { Model: "gpt-x", ModelSource: "turn_context", ServiceTier: "default" },
                "R1 must take the turn_context model and the settings frozen before the turn.");
            Expect(rows["resp_a2"] is { Model: "gpt-x", ServiceTier: "default", ServiceTierSource: "thread_settings_prior_turn" },
                "A settings change written mid-turn changed the running turn (E-04).");
            Expect(rows["resp_a3"] is { Model: "gpt-y", ModelSource: "record", ServiceTier: "priority" },
                "R3 must take the record model and the next turn's settings.");
            Expect(rows["resp_a4"] is { IsCompaction: true, Model: "gpt-y", TotalTokens: 789_168 },
                "The compaction response was not counted as its own response.");
            Expect(rows["resp_b1"] is { Model: "gpt-sub", ServiceTier: "default", SessionId: ThreadB, SessionKind: "subagent", RootSessionId: ThreadA },
                "The sub-agent response was not attributed to its own thread and turn.");
            Expect(!rows.ContainsKey("resp_parent_copy") && !rows.ContainsKey("resp_foreign"),
                "Copied-prefix or foreign-thread records entered the ledger.");

            var status = await service.GetStatusAsync();
            // Copied evidence lines: session_meta, turn_context and the copied
            // record (task_started is never decoded; the copied compacted
            // marker precedes every own response and attaches to none).
            Expect(status.CopiedPrefixLinesSkipped == 3, $"Copied prefix evidence lines skipped = {status.CopiedPrefixLinesSkipped}, expected 3.");
            Expect(status.ForeignThreadRecordsSkipped == 1, "The foreign-thread record was not counted.");
            Expect(first.FilesFailed == 1 && status.FailedSources == 1 && status.CompressedFilesUnread == 1 && status.CompressedFilesSeen == 1,
                "A corrupt compressed rollout must fail alone and stay reported as unread.");
            Expect(status.ResponsesInLedger == 5 && status.CompactionResponses == 1, "Status counts disagree with the ledger.");

            // Unchanged sources are not re-read; nothing is inserted twice.
            var idle = await service.SweepOnceAsync();
            Expect(idle.FilesRead == 0 && idle.ResponsesInserted == 0, "An unchanged rollout was read again.");

            // Live append: the turn_context of T3 arrives after its first
            // response; the deferred turn context still decides its model.
            await File.AppendAllTextAsync(fileA, RootTail());
            var live = await service.SweepOnceAsync();
            Expect(live.ResponsesInserted == 1, $"Live append inserted {live.ResponsesInserted}, expected 1.");
            var r5 = (await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                .Single(static row => row.ResponseId == "resp_a5");
            Expect(r5 is { Model: "gpt-z", ModelSource: "turn_context_deferred", ServiceTier: null, ServiceTierSource: "settings_model_mismatch" },
                $"Deferred turn context or tier constraint was not applied: {r5}.");

            // A fresh process re-reads changed files from the start; the
            // primary key keeps that idempotent. An archived copy adds nothing.
            File.Copy(fileA, Path.Combine(archived, Path.GetFileName(fileA)));
            await File.AppendAllTextAsync(fileB, "\n");
            var restarted = new CodexResponseLedgerService(repository, new[] { Path.Combine(root, "sessions"), archived });
            var replay = await restarted.SweepOnceAsync();
            Expect(replay.ResponsesInserted == 0 && replay.ResponsesAlreadyPresent >= 6,
                $"A replay after restart inserted {replay.ResponsesInserted} duplicate responses.");
            var total = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(total.Count == 6 && total.Select(static row => row.ResponseId).Distinct().Count() == 6,
                "The ledger is not one row per response.");

            // Legacy samples: one is resp_a1's own token_count (paired), one is
            // a token_count without a response inside thread A's scanned span
            // (a replay), one belongs to a thread with no rollout at all.
            await repository.UpsertSessionAsync(Session(ThreadA, "gpt-current-label"));
            await repository.UpsertSessionAsync(Session(LegacyOnly, "gpt-current-label"));
            await repository.UpsertSessionAsync(Session(ThreadB, "gpt-current-label"));
            await repository.InsertTokenSampleAsync(Sample("legacy-inside-a", ThreadA, T0.AddSeconds(6), 110));
            await repository.InsertTokenSampleAsync(Sample("legacy-replay-a", ThreadA, T0.AddSeconds(7), 999));
            await repository.InsertTokenSampleAsync(Sample("legacy-only-1", LegacyOnly, T0.AddMinutes(30), 1_000));
            await RecordModelEventAsync(Path.Combine(root, "usage.db"), LegacyOnly, T0.AddMinutes(1), "gpt-legacy");

            // Same fixture in both builds: paired 110 + replay 999 + uncovered
            // 1000 vs six unique responses (including compaction) + uncovered 1000.
            var reset = T0.AddDays(1);
            await repository.InsertQuotaSampleAsync("paired-meter", "codex", ThreadA, T0.AddSeconds(6),
                new QuotaWindow("primary", 7, 10080, reset, "pro", ProvenanceGrade.OfficialLive));
            await repository.InsertTokenSampleAsync(Sample("baseline-at-b", ThreadB, T0.AddSeconds(9), 77)
                with { IsBaseline = true });
            var generation = TelemetryRepository.ActiveCodexUsageLedgerGeneration;
            var expected = generation == 1 ? 2_109L : 790_960L;
            var until = T0.AddMinutes(40);
            await repository.RebuildDerivedReadModelsAsync();
            Expect((await repository.GetDerivedReadModelStatusAsync()).IsReady,
                "The fixture did not exercise the materialized attribution path.");
            var report = await repository.GetUsageReportAsync(new UsageReportQuery(
                T0.AddDays(-1), T0.AddDays(1), Period: "total", GroupBy: "model"));
            var reportTotal = report.Rows.Sum(static row => row.TotalTokens);
            Expect(reportTotal == expected, $"Generation {generation}: report total {reportTotal}, expected {expected}.");
            Expect(report.Rows.Any(row => row.DimensionKey == "gpt-x" && row.TotalTokens == (generation == 1 ? 110 : 330)),
                "The paired legacy sample did not take its response's served model.");
            Expect(report.Rows.Any(static row => row.DimensionKey == "gpt-legacy" && row.TotalTokens == 1_000),
                "The unpaired legacy sample did not use the model event in force.");
            Expect(report.Rows.Any(static row => row.DimensionKey == "(unattributed-model)" && row.TotalTokens == 999)
                   == (generation == 1), "The replay must be unattributed in generation 1 and excluded in generation 2.");
            Expect(report.Rows.All(static row => row.DimensionKey != "gpt-current-label"),
                "Usage was attributed to the session's current model (sessions.model).");
            var analytics = await repository.GetUsageAnalyticsAsync(hours: 0, limit: 50);
            Expect(analytics.Models.Sum(static item => item.AttributedIndexedTokens) == expected
                   && analytics.Projects.Sum(static item => item.AttributedIndexedTokens) == expected
                   && analytics.Models.All(static item => item.Label != "gpt-current-label"),
                "Usage analytics model totals or attribution are wrong.");

            var summary = await repository.GetUsageSummaryAsync(until);
            var exact = summary.Periods.Single(p => p.Key == "lifetime").Exact;
            Expect(exact.ReportedTotalTokens == expected && exact.CachedInputTokens == (generation == 1 ? 0 : 784_656),
                "Summary components came from a different generation.");
            var liveSnapshot = await repository.GetDashboardLiveSnapshotAsync();
            Expect(liveSnapshot.Codex.TotalIndexedTokens == expected, "Live overview retained legacy totals.");
            var history = await repository.GetHistoryAsync(24);
            Expect(history.Sum(row => row.TotalTokens) == expected, "Hourly history diverged from the usage summary.");
            var flow = await repository.GetTokenFlowSeriesRangeAsync(from: T0, to: until, includeEmptyBuckets: false);
            Expect(flow.Points.Sum(row => row.TotalTokens) == expected
                   && flow.ExactCoverageStart == T0.AddSeconds(generation == 1 ? 6 : 5),
                "Token-flow buckets or their coverage came from a different generation.");
            var runway = await new RunwayAnalyticsService(repository).GetSnapshotAsync(generatedAt: until);
            Expect(runway.TokenBurn.Single(row => row.WindowMinutes == 60).TotalTokens == expected,
                "Runway's advanced flow did not follow the ledger switch.");
            var recent = await repository.GetRecentLedgerAsync(until, CancellationToken.None);
            Expect(recent.Models.Sum(m => m.Tokens) == expected &&
                   recent.Models.Sum(m => m.SubagentTokens) == (generation == 1 ? 0 : 77) &&
                   recent.Models.Any(m => m.ModelId is null && m.Tokens == 999) == (generation == 1),
                "Per-model evidence must retain unassigned usage and isolate the subagent subset.");
            var inputs = await repository.GetModelQuotaForecastInputsAsync(T0, until, 60);
            Expect(inputs.Tokens.Sum(row => row.TotalTokens) == expected
                   && inputs.Tokens.Sum(row => row.SubagentTokens) == (generation == 1 ? 0 : 77)
                   && inputs.Tokens.Where(row => row.ServiceTier == "priority").Sum(row => row.TotalTokens)
                      == (generation == 1 ? 0 : 789_498),
                "Forecast inputs lost the ledger generation, execution tier or subagent evidence.");
            Expect(inputs.SourceGapBuckets.Count == (generation == 1 ? 1 : 0),
                "A baseline recovered by an exact response must no longer mark a gap.");
#if QUOTA_FORECAST_V2
            var forecast = await repository.ReadQuotaForecastAsync(until, CancellationToken.None);
            Expect(forecast.Readings.Single().ResponseLag == TimeSpan.FromSeconds(1),
                "The count at second 6 must use its own response at second 5, in both generations.");
            var metered = forecast.Calls.Single(call => call.PairedReset == reset);
            Expect(forecast.Calls.Sum(call => call.Tokens) == expected
                   && forecast.Calls.Where(call => call.Subagent).Sum(call => call.Tokens) == (generation == 1 ? 0 : 77)
                   && forecast.Calls.Where(call => call.Tier == "fast").Sum(call => call.Tokens) == (generation == 1 ? 0 : 789_498)
                   && forecast.Gaps.Count == (generation == 1 ? 1 : 0)
                   && metered.Tokens == 110 && metered.At == T0.AddSeconds(generation == 1 ? 6 : 5),
                "QuotaForecastV2 did not use the shared source, subagent, tier and paired meter time.");
            Console.WriteLine($"QuotaForecastV2 generation {generation}: calls={forecast.Calls.Count}, tokens={expected}, reset pairs=1");
#endif
            var sessionsPage = await repository.GetSessionCatalogAsync(new SessionCatalogQuery { Sort = "exactDelta" });
            Expect(sessionsPage.Items.Sum(row => row.ExactDeltaTokens ?? 0) == expected,
                "Session catalog exact aggregates retained a different ledger.");
            var hidden = await repository.GetSessionCatalogAsync(new SessionCatalogQuery { VisibleTitledOnly = true });
            Expect(hidden.ArchivedAndOther?.ExactDeltaTokens == expected,
                "Archived/other exact aggregates did not follow the ledger switch.");
            Console.WriteLine($"Ledger generation {generation}: summary/live/history/projects/models/flow/runway/capacity/forecast/catalog={expected}");

            // Decomposition toward the single effective view (generation 2).
            var decomposition = await repository.GetCodexUsageDecompositionAsync(T0.AddDays(-1), T0.AddDays(1), TimeZoneInfo.Utc);
            var totals = decomposition.Totals;
            var ledgerTotal = total.Sum(static row => row.TotalTokens);
            Expect(totals.LedgerTokens == ledgerTotal && totals.EffectiveTokens == ledgerTotal + 1_000,
                $"Effective view {totals.EffectiveTokens} is not ledger {ledgerTotal} + uncovered legacy 1000.");
            Expect(totals.LegacyTokens == 2_109 && totals.MatchedResponses == 1 && totals.MatchedLegacyTokens == 110,
                "The paired legacy sample was not matched to its response.");
            Expect(totals.AddedCompactionTokens == 789_168 && totals.AddedForkOrSubagentTokens == 77
                   && totals.AddedOtherMissingTokens == 605 && totals.SubtractedTokenCountWithoutResponseTokens == 999
                   && totals.UncoveredLegacyTokens == 1_000,
                $"Decomposition categories are wrong: {System.Text.Json.JsonSerializer.Serialize(totals)}.");
            Expect(decomposition.ActiveLedgerGeneration == generation
                   && decomposition.Buckets.All(static bucket => bucket.Residual == 0) && totals.Residual == 0,
                "The per-bucket decomposition left a residual.");

            var change = await repository.GetCodexLedgerChangeAsync(until);
            foreach (var period in new[] { change.Lifetime, change.Last7Days })
                Expect(period is { Generation1Tokens: 2_109, Generation2Tokens: 790_960, DeltaTokens: 788_851, ResidualTokens: 0 }
                       && period.ActiveTokens == expected
                       && period.Sources.Sum(row => row.DeltaTokens) == period.DeltaTokens
                       && period.Sources.Single(row => row.Key == "withoutResponse").DeltaTokens == -999,
                    "The ledger-change card mixed totals or omitted a deduction.");

            // Each side owns its own timestamp, even when token_count is just
            // across midnight or the edge of the requested half-open period.
            var split = T0.AddSeconds(6);
            var before = await repository.GetCodexUsageDecompositionAsync(T0, split, TimeZoneInfo.Utc);
            var after = await repository.GetCodexUsageDecompositionAsync(split, T0.AddSeconds(7), TimeZoneInfo.Utc);
            Expect(before.Totals is { LegacyTokens: 0, EffectiveTokens: 110, MovedInTokens: 110, Residual: 0 }
                   && after.Totals is { LegacyTokens: 110, EffectiveTokens: 0, MovedOutTokens: 110, Residual: 0 },
                "A cross-boundary response was backdated into the counter's period or counted twice.");
#if QUOTA_FORECAST_V2
            // A distinct response in the same session reporting at the exact
            // same count instant makes the crossing ambiguous, even at equal lag.
            await File.AppendAllTextAsync(fileA,
                Record(5, 23, "resp_other", ThreadA, ThreadA, "turn-3", null, 70, 0, 3, 0, 73) + "\n" +
                TokenCount(6, 24, (70, 0, 3, 0, 73)) + "\n");
            await restarted.SweepOnceAsync();
            var ambiguous = await repository.ReadQuotaForecastAsync(until, CancellationToken.None);
            Expect(ambiguous.Readings.Single().ResponseLag is null,
                "Two responses for one token_count must not produce a delay observation.");
#endif
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    public static Task MixedTurnAppendAsync() => MixedTurnAsync("append");

    public static Task MixedTurnLateResponseAsync() => MixedTurnAsync("late response");

    public static async Task MixedTurnExclusionsAsync()
    {
        foreach (var scenario in new[] { "old turn", "no turn", "other file", "ordinal gap", "counter reset" })
            await MixedTurnAsync(scenario);
    }

    private static async Task MixedTurnAsync(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-mixed-turn-");
        var database = Path.Combine(root.FullName, "usage.db");
        var repository = new TelemetryRepository(database);
        try
        {
            await repository.InitializeAsync();
            var sessions = root.CreateSubdirectory("sessions").FullName;
            var file = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            var ledger = new CodexResponseLedgerService(repository, [sessions]);
            var options = new HistoryBackfillOptions { SessionsRoot = sessions, Enabled = true, MinimumFileAge = TimeSpan.Zero };
            const string model = "gpt-6.2-astra";
            var meta = Line(0, 0, "session_meta", new { id = ThreadA, session_id = ThreadA, thread_source = "user" });
            static string Turn(int at, string id) => Line(at, at, "turn_context", new { turn_id = id, model });
            static object Usage(long input, long cached, long output, long reasoning) => new
            {
                input_tokens = input, cached_input_tokens = cached, cache_write_input_tokens = 0,
                output_tokens = output, reasoning_output_tokens = reasoning, total_tokens = input + output
            };
            static string Count(int at, object total, object last) => Line(at, at, "event_msg", new
            {
                type = "token_count",
                info = new { total_token_usage = total, last_token_usage = last, last_usage_includes_reasoning = true }
            });

            async Task AppendAsync(params string[] lines)
            {
                await File.AppendAllTextAsync(file, string.Join("\n", lines) + "\n");
                var history = new CodexHistoryBackfill(new CodexEventParser(), repository);
                var batch = await history.RunBatchAsync(options, isSystemIdle: true);
                Expect(batch.ParseErrors == 0 && (await ledger.SweepOnceAsync()).FilesFailed == 0,
                    $"{scenario}: failed to ingest the rollout.");
            }

            async Task CheckAsync(string phase, long legacy, long native, int pairs, long extra, int extras, int legacyCount)
            {
                var to = T0.AddMinutes(1);
                var totals = (await repository.GetCodexUsageDecompositionAsync(T0, to, TimeZoneInfo.Utc)).Totals;
                var generation = TelemetryRepository.ActiveCodexUsageLedgerGeneration;
                var expected = generation == 1 ? legacy : native + extra;
                var report = await repository.GetUsageReportAsync(new UsageReportQuery(T0, to, Period: "total", GroupBy: "model"));
                var burn = await repository.GetExactTokenBurnPointsAsync(T0, to, 1, 60);
                var actual = report.Rows.Sum(row => row.TotalTokens);
                var label = $"{scenario}/{phase} G{generation}: raw={totals.LegacyTokens}, native={totals.LedgerTokens}, " +
                    $"uncovered={totals.UncoveredLegacyTokens}, report={actual}, expected={expected}";
                Expect(totals.LegacyTokens == legacy && totals.LegacySamples == legacyCount
                       && totals.LedgerTokens == native && totals.MatchedResponses == pairs, label);
                Expect(report.Rows.Count == 1 && report.Rows.Single().DimensionKey == model && actual == expected
                       && report.Rows.Single().SampleCount == (generation == 1 ? legacyCount : totals.LedgerResponses + extras)
                       && burn.Sum(p => p.TotalTokens) == expected, label);
                Expect(totals.UncoveredLegacyTokens == extra && totals.UncoveredLegacySamples == extras
                       && totals.EffectiveTokens == native + extra && totals.Residual == 0, label);
            }

            await AppendAsync(meta, Turn(1, "original"),
                Record(2, 2, "resp_original", ThreadA, ThreadA, "original", model, 100, 40, 10, 5, 110),
                TokenCount(3, 3, (100, 40, 10, 5, 110)));
            await CheckAsync("paired", 110, 110, 1, 0, 0, 1);

            var settings = Line(4, 4, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadA,
                thread_settings = new { model, service_tier = "default" } });
            var next = Turn(5, "counter-only");
            if (scenario == "append")
            {
                // S11 P2: the four observed deltas, rebased on the paired 110 above.
                await AppendAsync(settings, next,
                    Count(6, Usage(128508, 119195, 1522, 685), Usage(128408, 119155, 1512, 680)),
                    Count(7, Usage(211563, 191600, 3165, 1424), Usage(83055, 72405, 1643, 739)),
                    Count(8, Usage(344965, 307715, 5818, 2617), Usage(133402, 116115, 2653, 1193)),
                    Count(9, Usage(426355, 379628, 8142, 3662), Usage(81390, 71913, 2324, 1045)));
                await CheckAsync("live", 434497, 110, 1, 434387, 4, 5);
                await AppendAsync(Turn(10, "later"),
                    Record(11, 11, "resp_later", ThreadA, ThreadA, "later", model, 60, 20, 6, 3, 66),
                    Count(12, Usage(426415, 379648, 8148, 3665), Usage(60, 20, 6, 3)));
                repository = new TelemetryRepository(database);
                await repository.InitializeAsync();
                await CheckAsync("reopened after next turn", 434563, 176, 2, 434387, 4, 6);
                var tail = await repository.GetExactTokenBurnPointsAsync(T0.AddSeconds(6), T0.AddSeconds(10), 1, 5);
                Expect(tail.Select(p => p.TotalTokens).SequenceEqual(new long[] { 129920, 84698, 136055, 83714 })
                       && tail.Sum(p => p.CachedInputTokens) == 379588, "S11: wrong per-second deltas or cached input.");
                return;
            }

            var count = Count(6, Usage(150, 50, 15, 6), Usage(50, 10, 5, 1));
            switch (scenario)
            {
                case "late response":
                    await AppendAsync(settings, next, count);
                    await CheckAsync("before response", 165, 110, 1, 55, 1, 2);
                    await AppendAsync(Record(7, 7, "resp_late", ThreadA, ThreadA, "counter-only", model, 50, 10, 5, 1, 55));
                    await CheckAsync("after response", 165, 165, 1, 0, 0, 2);
                    var responseTime = await repository.GetExactTokenBurnPointsAsync(T0.AddSeconds(7), T0.AddSeconds(8), 1, 2);
                    Expect(responseTime.Sum(p => p.TotalTokens) == (TelemetryRepository.ActiveCodexUsageLedgerGeneration == 1 ? 0 : 55),
                        "Only generation 2 should replace the counter timestamp with the late native timestamp.");
                    return;
                case "old turn":
                    await AppendAsync(settings, Turn(5, "original"),
                        Count(6, Usage(200, 80, 20, 10), Usage(100, 40, 10, 5)));
                    await CheckAsync("repeated native usage", 220, 110, 1, 0, 0, 2);
                    return;
                case "no turn":
                    await AppendAsync(settings, count);
                    break;
                case "other file":
                    var other = Path.Combine(sessions, $"rollout-2026-12-01T10-05-00-{ThreadA}_{ThreadB}.jsonl");
                    await File.WriteAllTextAsync(other, meta + "\n" + next + "\n");
                    await AppendAsync(settings, count);
                    break;
                case "ordinal gap":
                    // A zero delta advances the token ordinal but creates no exact row.
                    await AppendAsync(TokenCount(4, 4, (100, 40, 10, 5, 110)), next, count);
                    break;
                case "counter reset":
                    await AppendAsync(settings, next, Count(6, Usage(80, 20, 8, 4), Usage(50, 10, 5, 1)));
                    break;
            }
            await CheckAsync("excluded", 165, 110, 1, 0, 0, 2);
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    public static async Task BurnWindowsFollowLedgerAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-burn-generation-");
        var repository = new TelemetryRepository(Path.Combine(root.FullName, "usage.db"));
        try
        {
            await repository.InitializeAsync();
            var sessions = root.CreateSubdirectory("sessions");
            await File.WriteAllTextAsync(Path.Combine(sessions.FullName, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl"),
                RootRollout(includeTail: true));
            var ledger = new CodexResponseLedgerService(repository, [sessions.FullName]);
            await ledger.SweepOnceAsync();
            await repository.UpsertSessionAsync(Session(ThreadA, "gpt-current-label"));
            await repository.UpsertSessionAsync(Session(LegacyOnly, "gpt-legacy"));
            await repository.InsertTokenSampleAsync(Sample("paired", ThreadA, T0.AddSeconds(6), 110));
            await repository.InsertTokenSampleAsync(Sample("replayed", ThreadA, T0.AddSeconds(7), 999));
            await repository.InsertTokenSampleAsync(Sample("uncovered", LegacyOnly, T0.AddSeconds(19), 1_000));

            // The compaction at second 15 belongs only to the second window.
            var generation = TelemetryRepository.ActiveCodexUsageLedgerGeneration;
            foreach (var (from, to, legacy, effective) in new[] { (5, 15, 1_109, 660), (15, 21, 1_000, 790_223) })
            {
                var start = T0.AddSeconds(from);
                var end = T0.AddSeconds(to);
                var fast = await repository.GetExactTokenBurnPointsAsync(start, end, 1, 60);
                var flow = await repository.GetAdvancedTokenFlowAsync(new TokenFlowQuery(
                    start, end, BucketSeconds: 1, IncludeEmptyBuckets: false, GroupBy: "none", SeriesLimit: 1, PointLimit: 60));
                var reference = flow.Series.SelectMany(s => s.Points).Where(p => p.HasSamples).OrderBy(p => p.BucketStart);
                static object Counters(TokenFlowAnalysisPoint p) => new
                {
                    p.BucketStart, p.BucketSeconds, p.SampleCount, p.InputTokens, p.CachedInputTokens,
                    p.CacheWriteInputTokens, p.OutputTokens, p.ReasoningOutputTokens, p.TotalTokens
                };
                Expect(fast.Sum(p => p.TotalTokens) == (generation == 1 ? legacy : effective)
                       && fast.Select(Counters).SequenceEqual(reference.Select(Counters)),
                    $"Generation {generation} burn buckets differ from the effective ledger over [{from}, {to}).");
            }
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// E-04: a session that switched model keeps its earlier usage on the
    /// earlier model even though sessions.model now names the new one.
    /// </summary>
    public static async Task RunModelSwitchAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-model-switch-specs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var databasePath = Path.Combine(root, "usage.db");
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await repository.UpsertSessionAsync(Session(LegacyOnly, "gpt-new") with { LastEventAt = now });
            await repository.GetCodexResponseUsageAsync(now.AddDays(-1), now);
            await RecordModelEventAsync(databasePath, LegacyOnly, now.AddHours(-3), "gpt-old");
            await RecordModelEventAsync(databasePath, LegacyOnly, now.AddHours(-1), "gpt-new");
            await repository.InsertTokenSampleAsync(Sample("before-switch", LegacyOnly, now.AddHours(-2), 100));
            await repository.InsertTokenSampleAsync(Sample("after-switch", LegacyOnly, now.AddMinutes(-30), 200));

            await RecordModelEventAsync(databasePath, LegacyOnly, now.AddMinutes(-10), "gpt-conflict-a");
            await RecordModelEventAsync(databasePath, LegacyOnly, now.AddMinutes(-10), "gpt-conflict-b");
            foreach (var minutes in new[] { -210, -180, -61, -60, -30, -5 })
                await repository.InsertMessageAsync(new MessageObservation(
                    "msg-" + minutes, "codex", LegacyOnly, now.AddMinutes(minutes), "assistant", "test", null));
            var content = await repository.GetContentAnalyticsAsync(now.AddDays(-1));
            var byModel = content.Models.ToDictionary(row => row.Key, row => row.MessageCount);
            Expect(byModel.Count == 3 && byModel["gpt-old"] == 2 && byModel["gpt-new"] == 2
                   && byModel["未知模型"] == 2,
                "Messages used the current model, future evidence or conflicting evidence.");

            var analytics = await repository.GetUsageAnalyticsAsync(hours: 24, limit: 50);
            Expect(analytics.Models.Single(static item => item.Label == "gpt-old").PeriodExactDeltaTokens == 100,
                "Usage before the switch was moved to the session's current model.");
            Expect(analytics.Models.Single(static item => item.Label == "gpt-new").PeriodExactDeltaTokens == 200,
                "Usage after the switch is not on the new model.");
            var capacityRows = await repository.GetUsageReportAsync(new UsageReportQuery(
                now.AddDays(-1), now, Period: "total", GroupBy: "model"));
            Expect(capacityRows.Rows.Single(static row => row.DimensionKey == "gpt-old").TotalTokens == 100,
                "The usage report moved pre-switch usage to the session's current model.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Cold-file tiering: the RunAsync loop alternates full and hot sweeps
    /// under the documented rules while SweepOnceAsync stays a full sweep.
    /// </summary>
    public static async Task CoverageNamesOnlyRealGapsAsync()
    {
        var old = DateTime.UtcNow.AddDays(-1);
        string Long(string type) => Line(6, 6, type, new { text = new string('x', 17 * 1024 * 1024) }) + "\n";
        foreach (var (type, lost) in new[] { ("compacted", 0), ("response_item", 0), ("turn_context", 1), ("something_new", 1) })
            await WithTieredLedgerAsync(true, async (sessions, repository, service, _) =>
            {
                await WriteRolloutAsync(Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadC}.jsonl"),
                    SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31) + Long(type), old);
                await StepAsync(service, expectedFull: true, "gaps/" + type);
                var coverage = await service.GetCoverageAsync();
                Expect(coverage.UnreadFiles.CodexOversizedLines == lost && coverage.Sources.All(x => x.Status == "ok"),
                    $"gaps/{type}: {coverage.UnreadFiles.CodexOversizedLines} lines called unread, expected {lost}.");
            });

        // What an earlier version counted is read once more; the responses stay as they are.
        await WithTieredLedgerAsync(true, async (sessions, repository, service, _) =>
        {
            var file = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadC}.jsonl");
            await WriteRolloutAsync(file, SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31) + Long("compacted"), old);
            await StepAsync(service, expectedFull: true, "gaps/before");
            var database = Path.GetFullPath(Path.Combine(sessions, "..", "usage.db"));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            await db.OpenAsync();
            async Task<long> Scalar(string sql)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            var gone = Path.Combine(sessions, "gone.jsonl").Replace("'", "''");
            await Scalar($"""
                UPDATE codex_response_ledger_sources SET oversized_lines_skipped = 1;
                CREATE TEMP TABLE one AS SELECT * FROM codex_response_ledger_sources;
                UPDATE one SET source_path = '{gone}';
                INSERT INTO codex_response_ledger_sources SELECT * FROM one;
                DELETE FROM settings WHERE key LIKE 'response_ledger.oversized%';
                SELECT 0;
                """);
            for (int run = 1; run <= 2; run++)
            {
                var again = new CodexResponseLedgerService(repository, [sessions], long.MaxValue) { ColdFileTiering = true };
                var step = await StepAsync(again, expectedFull: true, "gaps/again");
                Expect(step.FilesRead == (run == 1 ? 1 : 0) && step.ResponsesInserted == 0, $"gaps/again {run}: {step}.");
            }
            Expect(await Scalar("SELECT SUM(oversized_lines_skipped) FROM codex_response_ledger_sources") == 1
                && await Scalar("SELECT COUNT(*) FROM codex_response_ledger_sources") == 2
                && await Scalar("SELECT COUNT(*) FROM codex_response_ledger") == 1,
                "gaps/again: the count was not renewed, the row of a missing file went, or a response came twice.");
        });

        await WithTieredLedgerAsync(true, async (sessions, _, service, clock) =>
        {
            await WriteRolloutAsync(Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadC}.jsonl"),
                SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31), old);
            var zeros = Path.Combine(sessions, $"rollout-2026-12-01T10-00-01-{ThreadD}.jsonl");
            await WriteRolloutAsync(zeros, new string('\0', 20_000), old);
            async Task<SourceCoverageEntry> Plain(string label)
            {
                await StepAsync(service, expectedFull: true, label);
                return (await service.GetCoverageAsync()).Sources.Single(x => x.Source == "codex_jsonl");
            }
            var blank = await Plain("gaps/zeros");
            Expect(blank.Status == "ok" && blank.Detail.Contains("1/2") && blank.Detail.Contains("空字节"), $"gaps/zeros: {blank}.");
            clock.Advance(10_000);
            blank = await Plain("gaps/zeros again");
            Expect(blank.Status == "ok", $"gaps/zeros again: {blank}.");
            // Zero bytes and then text without a newline is a line that is not finished.
            await WriteRolloutAsync(zeros, new string('\0', 20_000) + "{\"type\"", old.AddMinutes(1));
            clock.Advance(10_000);
            var half = await Plain("gaps/half");
            Expect(half.Status == "partial", $"gaps/half: {half}.");
        });
    }

    public static async Task ColdFileTieringAsync()
    {
        await FailedReplacementCoverageAsync();
        await ColdFileTieringSwitchOffAsync();
        await ColdFileTieringFullAndHotAsync();
        await ColdFileTieringHotAppendMatchesFullSweepAsync();
        await ColdFileTieringColdFileWaitsForFullSweepAsync();
        await ColdFileTieringNamedColdFileReadsInHotSweepAsync();
        await ColdFileTieringNewFilesAsync();
        await ColdFileTieringRetriesAfterPendingWorkAndFailureAsync();
        await ColdFileTieringClockRollbackForcesFullSweepAsync();
        await ColdFileTieringCompressedArchivesAsync();
        await ArchiveProbeRotationAsync();
        await ColdFileTieringIncompleteLineDoesNotRewriteProgressAsync();
        await ColdFileTieringQuietUnterminatedTailIsNotReadAgainAsync();
    }

    private static async Task ColdFileTieringCompressedArchivesAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var cold = DateTime.UtcNow.AddMinutes(-30);
            var plain = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            var archive = Path.Combine(sessions, "rollout-archived.jsonl.zst");
            await WriteRolloutAsync(plain, RootRollout(includeTail: false), cold);
            await WriteArchiveAsync(archive, SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31), cold);
            var originalLength = new FileInfo(archive).Length;
            var first = await StepAsync(service, expectedFull: true, "archive/first");
            Expect(first.FilesExamined == 2 && first.FilesRead == 2 && first.ResponsesInserted == 5 && first.FilesFailed == 0,
                $"archive/first: valid compressed archive was not read once {first}.");
            clock.Advance(10_000);
            var idle = await StepAsync(service, expectedFull: true, "archive/idle");
            Expect(idle.FilesExamined == 2 && idle.FilesRead == 0 && idle.ResponsesInserted == 0 && idle.ResponsesAlreadyPresent == 0,
                $"archive/idle: a repeated full round reread an unchanged rollout or archive {idle}.");
            // A replacement differs in both physical length and write time (the checkpoint identity).
            var noise = string.Concat(Enumerable.Range(0, 1024).Select(static i => ((uint)i * 2654435761u >> 16).ToString("x4")));
            var replacement = SingleResponseRollout(ThreadD, "resp_d1", "gpt-x", 32)
                + Line(5, 5, "event_msg", new { type = "task_started", turn_id = noise }) + "\n";
            await WriteArchiveAsync(archive, replacement, cold.AddMinutes(1));
            clock.Advance(10_000);
            var replaced = await StepAsync(service, expectedFull: true, "archive/replaced");
            Expect(new FileInfo(archive).Length != originalLength && replaced.FilesExamined == 2 && replaced.FilesRead == 1
                && replaced.ResponsesInserted == 1 && replaced.ResponsesAlreadyPresent == 0 && replaced.FilesFailed == 0,
                $"archive/replaced: only the changed archive should be read and inserted {replaced}.");
            var rows = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(rows.Count == 6 && rows.Count(static row => row.ResponseId.StartsWith("resp_a", StringComparison.Ordinal)) == 4
                && rows.Any(static row => row.ResponseId == "resp_c1") && rows.Any(static row => row.ResponseId == "resp_d1"),
                "archive/replaced: new archive facts were not written once with the plain rollout unchanged.");
            var broken = Path.Combine(sessions, "rollout-broken.jsonl.zst");
            await File.WriteAllBytesAsync(broken, [0x28, 0xB5, 0x2F, 0xFD]);
            File.SetLastWriteTimeUtc(broken, cold);
            clock.Advance(10_000);
            var failed = await StepAsync(service, expectedFull: true, "archive/failed");
            Expect(failed.FilesExamined == 3 && failed.FilesRead == 0 && failed.FilesFailed == 1,
                $"archive/failed: invalid archive did not fail alone {failed}.");
            await WriteArchiveAsync(broken, SingleResponseRollout(ThreadC, "resp_c2", "gpt-x", 33), cold.AddMinutes(2));
            clock.Advance(1_000);
            var recovered = await StepAsync(service, expectedFull: false, "archive/recovered");
            Expect(recovered.FilesRead == 1 && recovered.ResponsesInserted == 1 && recovered.ResponsesAlreadyPresent == 0
                && recovered.FilesFailed == 0,
                $"archive/recovered: repaired archive was not read in the failed-source retry {recovered}.");
            rows = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(rows.Count == 7 && rows.Any(static row => row.ResponseId == "resp_c2"),
                "archive/recovered: repaired archive fact was not written exactly once.");
        });
    }

    private static async Task ArchiveProbeRotationAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var drive = new DriveInfo(Path.GetPathRoot(sessions)!);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") return;
            var cold = DateTime.UtcNow.AddHours(-1);
            var path = Path.Combine(sessions, "cold.jsonl.zst");
            var plain = Path.Combine(sessions, "cold.jsonl");
            var fresh = Path.Combine(sessions, "recently-copied.jsonl.zst");
            await WriteArchiveAsync(path, SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31), cold);
            await WriteRolloutAsync(plain, RootRollout(includeTail: false), cold);
            await WriteArchiveAsync(fresh, SingleResponseRollout(ThreadD, "resp_d1", "gpt-x", 32), cold);
            File.SetCreationTimeUtc(path, cold);
            File.SetCreationTimeUtc(plain, cold);
            var first = await StepAsync(service, true, "rotation/first");
            Expect(first.ArchiveListingsReused == 0 && first.FilesRead == 3 && first.FilesFailed == 0,
                "The first round must verify every source.");
            int reused = 0;
            for (int i = 0; i < 6; i++)
            {
                if (i >= 3) repository.NotifyActiveSource(path);
                clock.Advance(10_000);
                var idle = await StepAsync(service, true, "rotation/idle");
                Expect(idle.FilesRead == 0 && idle.FilesFailed == 0 &&
                    idle.ArchiveListingsReused <= (i >= 3 ? 0 : 1),
                    "Named, plain and newly copied archives must get direct checks.");
                reused += idle.ArchiveListingsReused;
            }
            Expect(reused == 2 && (await service.SweepOnceAsync()).ArchiveListingsReused == 0,
                "Verify each old archive once per three full rounds and on explicit sweeps.");

            // With the handle still open NTFS directory metadata may describe
            // the previous contents. A live append must make this very round.
            using var writer = new FileStream(plain, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            await writer.WriteAsync(Encoding.UTF8.GetBytes(RootTail()));
            await writer.FlushAsync();
            clock.Advance(10_000);
            var appended = await StepAsync(service, true, "rotation/open-writer");
            Expect(appended is { ResponsesInserted: 1, FilesRead: 1, FilesFailed: 0 },
                $"A direct check missed an append with an open handle {appended}.");

            using var archive = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var compressor = new Compressor(3);
            var replacement = SingleResponseRollout(ThreadC, "resp_c2_longer", "gpt-y", 41)
                + Line(5, 5, "event_msg", new { type = "task_started", turn_id = "replacement" }) + "\n";
            var bytes = compressor.Wrap(Encoding.UTF8.GetBytes(replacement)).ToArray();
            Expect(bytes.Length != archive.Length, "Setup must change the physical archive length.");
            archive.SetLength(bytes.Length);
            await archive.WriteAsync(bytes);
            await archive.FlushAsync();
            int inserted = 0;
            for (int i = 0; i < 3; i++)
            {
                clock.Advance(10_000);
                var round = await StepAsync(service, true, "rotation/pending-archive");
                Expect(round.FilesFailed == 0, $"Open archive could not be inspected {round}.");
                inserted += round.ResponsesInserted;
            }
            Expect(inserted == 1, "A stale directory entry hid a changed archive for an entire rotation.");
        });
    }

    private static async Task ColdFileTieringSwitchOffAsync()
    {
        await WithTieredLedgerAsync(false, async (sessions, repository, service, clock) =>
        {
            Expect(!service.ColdFileTiering, "ColdFileTiering must default to off.");
            service.Metrics = new TokenScope.Core.Monitoring.RuntimeOperationMetrics();
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false));
            var first = await StepAsync(service, expectedFull: true, "off/first");
            Expect(first.FilesExamined == 1 && first.FilesRead == 1 && first.ResponsesInserted == 4,
                $"off/first: unexpected result {first}.");
            clock.Advance(1_000);
            var second = await StepAsync(service, expectedFull: true, "off/second");
            Expect(second.FilesExamined == 1 && second.FilesRead == 0,
                $"off/second: an unchanged round was not a full no-op {second}.");
            var phases = service.Metrics.Snapshot().Operations.ToDictionary(entry => entry.Operation);
            Expect(phases["response_ledger.list_files"].Count == 2 &&
                phases["response_ledger.compare_files"].Count == 2 &&
                phases["response_ledger.full_file"].Count == 1 &&
                phases["response_ledger.checkpoints"].Count == 1,
                "With tiering off, full sweeps still list and compare files but reuse committed checkpoints.");
            var fileB = Path.Combine(sessions, $"rollout-2026-12-01T10-05-00-{ThreadB}.jsonl");
            await WriteRolloutAsync(fileB, SubagentRollout());
            clock.Advance(500);
            var third = await StepAsync(service, expectedFull: true, "off/third");
            Expect(third.FilesExamined == 2 && third.FilesRead == 1 && third.ResponsesInserted == 1,
                $"off/third: a new file was not read by the next full sweep {third}.");
        });
    }

    private static async Task FailedReplacementCoverageAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var archive = Path.Combine(sessions, "replacement.jsonl.zst");
            var cold = DateTime.UtcNow.AddHours(-1);
            var contents = SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31);
            await WriteArchiveAsync(archive, contents, cold);
            var first = await StepAsync(service, true, "coverage/first");
            Expect(first.ResponsesInserted == 1, "Expected a valid initial archive.");
            await File.WriteAllBytesAsync(archive, [0x28, 0xB5, 0x2F, 0xFD]);
            clock.Advance(10_000);
            var failed = await StepAsync(service, true, "coverage/bad");
            var status = await service.GetStatusAsync();
            Expect(failed.FilesFailed == 1 && status is { FailedSources: 1, RolloutFilesPending: 1, CompressedFilesUnread: 1 },
                "A failed replacement inherited the previous archive's completed flag.");
            // Restoring the last good file with its original length and timestamp must clear the failure.
            await WriteArchiveAsync(archive, contents, cold);
            clock.Advance(1_000);
            var restored = await StepAsync(service, false, "coverage/restored");
            status = await service.GetStatusAsync();
            Expect(restored is { FilesRead: 1, ResponsesInserted: 0, FilesFailed: 0 } &&
                status is { FailedSources: 0, RolloutFilesPending: 0, CompressedFilesUnread: 0, ResponsesInLedger: 1 },
                "A restored archive was skipped or duplicated after a failed replacement.");

            await File.WriteAllBytesAsync(archive, [0x28, 0xB5, 0x2F, 0xFD]);
            clock.Advance(10_000);
            var badAgain = await StepAsync(service, true, "coverage/bad-again");
            Expect(badAgain.FilesFailed == 1, "Expected a failure before the invalid source moved.");
            File.Move(archive, Path.ChangeExtension(archive, "retired"));
            clock.Advance(10_000);
            await StepAsync(service, true, "coverage/retired");
            status = await service.GetStatusAsync();
            Expect(status is { FailedSources: 0, RolloutFilesSeen: 0, CompressedFilesUnread: 0, ResponsesInLedger: 1 },
                "A retired source remained in the failure list or removed an existing response.");
        });
    }

    private static async Task ColdFileTieringFullAndHotAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false));
            var first = await StepAsync(service, expectedFull: true, "on/first");
            Expect(first.FilesExamined == 1 && first.FilesRead == 1 && first.ResponsesInserted == 4,
                $"on/first: the first round was not a full sweep {first}.");
            clock.Advance(2_000);
            var hot = await StepAsync(service, expectedFull: false, "on/hot");
            Expect(hot.FilesExamined == 1 && hot.FilesRead == 0 && hot.ResponsesInserted == 0,
                $"on/hot: the second round within ten seconds was not a hot no-op {hot}.");
            clock.Advance(7_999);
            var stillHot = await StepAsync(service, expectedFull: false, "on/before-interval");
            Expect(stillHot.FilesRead == 0 && stillHot.FilesExamined == 1,
                $"on/before-interval: 9.999 seconds after the full sweep was not hot {stillHot}.");
            clock.Advance(1);
            var full = await StepAsync(service, expectedFull: true, "on/after-interval");
            Expect(full.FilesExamined == 1 && full.FilesRead == 0,
                $"on/after-interval: ten seconds after the full sweep was not full {full}.");
            var status = await service.GetStatusAsync();
            Expect(status.RolloutFilesSeen == 1 && status.RolloutFilesPending == 0 && status.State == "watching",
                "on/status: sweep status diverged after hot rounds.");
        });
    }

    private static async Task ColdFileTieringHotAppendMatchesFullSweepAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false));
            await StepAsync(service, expectedFull: true, "append/first");
            await AppendRolloutAsync(fileA, RootTail());
            clock.Advance(2_000);
            var hot = await StepAsync(service, expectedFull: false, "append/hot");
            Expect(hot.FilesExamined == 1 && hot.FilesRead == 1 && hot.ResponsesInserted == 1
                && hot.FilesFailed == 0,
                $"append/hot: the hot sweep did not read the appended tail {hot}.");
            var hotRows = (await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                .ToDictionary(static row => row.ResponseId);
            Expect(hotRows.Count == 5 && hotRows["resp_a5"] is
                {
                    Model: "gpt-z",
                    ModelSource: "turn_context_deferred",
                    ServiceTier: null,
                    ServiceTierSource: "settings_model_mismatch"
                },
                "append/hot: the appended response was not booked like a full sweep.");

            await WithTieredLedgerAsync(false, async (fullSessions, fullRepository, fullService, _) =>
            {
                var fullFile = Path.Combine(fullSessions, Path.GetFileName(fileA));
                await WriteRolloutAsync(fullFile, RootRollout(includeTail: true));
                var full = await fullService.SweepOnceAsync();
                Expect(full.ResponsesInserted == 5 && full.FilesRead == 1,
                    $"append/full: the reference full sweep failed {full}.");
                var fullRows = (await fullRepository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                    .ToDictionary(static row => row.ResponseId);
                static object Projection(CodexResponseUsage row) => new
                {
                    row.ResponseId,
                    row.ObservedAt,
                    row.SessionId,
                    row.RootSessionId,
                    row.TurnId,
                    row.Model,
                    row.ModelSource,
                    row.ServiceTier,
                    row.ServiceTierSource,
                    row.InputTokens,
                    row.CachedInputTokens,
                    row.CacheWriteInputTokens,
                    row.OutputTokens,
                    row.ReasoningOutputTokens,
                    row.TotalTokens,
                    row.IsCompaction,
                    row.SessionKind,
                    row.ModelProvider,
                    row.Issuer,
                    row.VariantCount
                };
                Expect(hotRows.Count == fullRows.Count
                    && hotRows.All(pair => fullRows.TryGetValue(pair.Key, out var expected)
                        && Equals(Projection(pair.Value), Projection(expected))),
                    "append/hot: ledger rows differ from a full sweep over the same rollout.");
            });
        });
    }

    private static async Task ColdFileTieringColdFileWaitsForFullSweepAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false), DateTime.UtcNow.AddMinutes(-30));
            var first = await StepAsync(service, expectedFull: true, "cold/first");
            Expect(first.FilesRead == 1 && first.ResponsesInserted == 4,
                $"cold/first: the initial full sweep did not read the cold rollout {first}.");
            // The append is recent, but the hot set was fixed by the full sweep,
            // when this completed rollout was already older than ten minutes.
            await AppendRolloutAsync(fileA, RootTail());
            clock.Advance(2_000);
            var hot = await StepAsync(service, expectedFull: false, "cold/hot");
            Expect(hot.FilesExamined == 1 && hot.FilesRead == 0 && hot.ResponsesInserted == 0,
                $"cold/hot: a cold completed rollout was read inside the full-sweep interval {hot}.");
            var rowsBefore = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(rowsBefore.Count == 4 && rowsBefore.All(static row => row.ResponseId != "resp_a5"),
                "cold/hot: the cold append was booked before the full sweep.");
            clock.Advance(8_000);
            var full = await StepAsync(service, expectedFull: true, "cold/full");
            Expect(full.FilesExamined == 1 && full.FilesRead == 1 && full.ResponsesInserted == 1,
                $"cold/full: the full sweep did not read the appended cold rollout {full}.");
            var rowsAfter = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(rowsAfter.Count == 5 && rowsAfter.Any(static row => row.ResponseId == "resp_a5"),
                "cold/full: the appended cold rollout was not booked after ten seconds.");
        });
    }

    private static async Task ColdFileTieringNamedColdFileReadsInHotSweepAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false), DateTime.UtcNow.AddMinutes(-30));
            await StepAsync(service, expectedFull: true, "named/first");
            await AppendRolloutAsync(fileA, RootTail());
            var outside = Path.Combine(Directory.GetParent(sessions)!.FullName, "outside.jsonl");
            await WriteRolloutAsync(outside, SingleResponseRollout(ThreadC, "resp_outside", "gpt-x", 21));
            var otherExtension = Path.Combine(sessions, "rollout-notes.jsonl.txt");
            await WriteRolloutAsync(otherExtension, SingleResponseRollout(ThreadD, "resp_txt", "gpt-x", 22));
            repository.NotifyActiveSource(outside);
            repository.NotifyActiveSource(otherExtension);
            clock.Advance(2_000);
            var ignored = await StepAsync(service, expectedFull: false, "named/ignored");
            Expect(ignored.FilesExamined == 1 && ignored.FilesRead == 0 && ignored.ResponsesInserted == 0
                && ignored.FilesFailed == 0,
                $"named/ignored: named paths outside the roots or with another extension were not ignored {ignored}.");
            repository.NotifyActiveSource(fileA);
            clock.Advance(1_000);
            var hot = await StepAsync(service, expectedFull: false, "named/hot");
            Expect(hot.FilesExamined == 1 && hot.FilesRead == 1 && hot.ResponsesInserted == 1,
                $"named/hot: a named cold rollout was not read by the hot sweep {hot}.");
            var rows = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(rows.Count == 5 && rows.Any(static row => row.ResponseId == "resp_a5"),
                "named/hot: the named append was not booked.");
        });
    }

    private static async Task ColdFileTieringNewFilesAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false), DateTime.UtcNow.AddMinutes(-30));
            await StepAsync(service, expectedFull: true, "new/first");
            var namedFile = Path.Combine(sessions, $"rollout-2026-12-01T11-00-00-{ThreadC}.jsonl");
            var unnamedFile = Path.Combine(sessions, $"rollout-2026-12-01T11-05-00-{ThreadD}.jsonl");
            await WriteRolloutAsync(namedFile, SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31));
            await WriteRolloutAsync(unnamedFile, SingleResponseRollout(ThreadD, "resp_d1", "gpt-x", 32));
            repository.NotifyActiveSource(Path.Combine(sessions, "rollout-not-created.jsonl"));
            repository.NotifyActiveSource(namedFile);
            clock.Advance(2_000);
            var hot = await StepAsync(service, expectedFull: false, "new/hot");
            Expect(hot.FilesExamined == 1 && hot.FilesRead == 1 && hot.ResponsesInserted == 1
                && hot.FilesFailed == 0,
                $"new/hot: a named new rollout was not the only file read {hot}.");
            var rows = (await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                .ToDictionary(static row => row.ResponseId);
            Expect(rows.ContainsKey("resp_c1") && !rows.ContainsKey("resp_d1"),
                "new/hot: the named new rollout was not booked or the unnamed one was read.");
            var status = await service.GetStatusAsync();
            Expect(status.RolloutFilesSeen == 1,
                $"new/hot: a hot sweep changed the full-sweep file count to {status.RolloutFilesSeen}.");
            clock.Advance(3_000);
            var hotAgain = await StepAsync(service, expectedFull: false, "new/hot-again");
            Expect(hotAgain.FilesExamined == 1 && hotAgain.FilesRead == 0 && hotAgain.FilesFailed == 0,
                $"new/hot-again: the unnamed new rollout was read before the next full sweep {hotAgain}.");
            clock.Advance(5_000);
            var full = await StepAsync(service, expectedFull: true, "new/full");
            Expect(full.FilesExamined == 3 && full.FilesRead == 1 && full.ResponsesInserted == 1,
                $"new/full: the next full sweep did not read exactly the unnamed new rollout {full}.");
            var allRows = (await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                .ToDictionary(static row => row.ResponseId);
            Expect(allRows.Count == 6 && allRows.ContainsKey("resp_d1"),
                "new/full: the unnamed new rollout was not booked by the next full sweep.");
        });
    }

    private static async Task ColdFileTieringRetriesAfterPendingWorkAndFailureAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false));
            await File.WriteAllBytesAsync(
                Path.Combine(sessions, "rollout-corrupt.jsonl.zst"), [0x28, 0xB5, 0x2F, 0xFD]);
            var first = await StepAsync(service, expectedFull: true, "failed/first");
            Expect(first.FilesFailed == 1 && first.FilesRead == 1 && first.ResponsesInserted == 4,
                $"failed/first: the corrupt rollout did not fail alone {first}.");
            clock.Advance(1_000);
            // The failed source is retried by the hot sweep; it does not force full sweeps forever.
            var second = await StepAsync(service, expectedFull: false, "failed/second");
            Expect(second.FilesFailed == 1 && second.FilesRead == 0,
                $"failed/second: the hot sweep did not retry the failed rollout {second}.");
            clock.Advance(10_000);
            var third = await StepAsync(service, expectedFull: true, "failed/third");
            Expect(third.FilesFailed == 1 && third.FilesRead == 0,
                $"failed/third: the full sweep did not retry the failed rollout {third}.");
        });

        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var smallFile = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            var bigFile = Path.Combine(sessions, $"rollout-2026-12-01T10-05-00-{ThreadC}.jsonl");
            await WriteRolloutAsync(smallFile, RootRollout(includeTail: false), DateTime.UtcNow.AddMinutes(-5));
            await WriteBigRolloutAsync(bigFile, SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31));
            var first = await StepAsync(service, expectedFull: true, "pending/first");
            Expect(first.MoreWorkPending && first.FilesRead == 1 && first.ResponsesInserted == 1,
                $"pending/first: the byte budget did not leave the older rollout pending {first}.");
            clock.Advance(1_000);
            var second = await StepAsync(service, expectedFull: true, "pending/second");
            Expect(!second.MoreWorkPending && second.FilesRead == 1 && second.ResponsesInserted == 4,
                $"pending/second: the forced full sweep did not finish the backlog {second}.");
            var rows = (await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1)))
                .ToDictionary(static row => row.ResponseId);
            Expect(rows.Count == 5 && rows.ContainsKey("resp_c1"),
                "pending/second: the backlog was not booked by the forced full sweep.");
        }, maximumBytesPerSweep: 64L * 1024 * 1024);
    }

    private static async Task ColdFileTieringClockRollbackForcesFullSweepAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            var fileA = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadA}.jsonl");
            await WriteRolloutAsync(fileA, RootRollout(includeTail: false));
            await StepAsync(service, expectedFull: true, "rollback/first");
            clock.Advance(1_000);
            await StepAsync(service, expectedFull: false, "rollback/hot");
            clock.Advance(-1_500);
            var full = await StepAsync(service, expectedFull: true, "rollback/full");
            Expect(full.FilesExamined == 1 && full.FilesRead == 0,
                $"rollback/full: a clock rollback did not force a full sweep {full}.");
            clock.Advance(500);
            await StepAsync(service, expectedFull: false, "rollback/hot-again");
        });
    }

    private static async Task ColdFileTieringIncompleteLineDoesNotRewriteProgressAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            service.Metrics = new TokenScope.Core.Monitoring.RuntimeOperationMetrics();
            var file = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadC}.jsonl");
            // Leave the response record as the unterminated last line.
            var complete = SingleResponseRollout(ThreadC, "resp_c1", "gpt-x", 31);
            await WriteRolloutAsync(file, complete[..complete.LastIndexOf('\n', complete.Length - 2)]);
            var first = await StepAsync(service, expectedFull: true, "partial/first");
            Expect(first is { FilesExamined: 1, FilesRead: 1, ResponsesInserted: 0, FilesFailed: 0 },
                $"partial/first: unexpected result {first}.");
            var before = (await repository.GetCodexResponseLedgerCheckpointsAsync())[file];
            Expect(!before.Completed, "partial/checkpoint: the unterminated rollout was not left incomplete.");
            var database = Path.GetFullPath(Path.Combine(sessions, "..", "usage.db"));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            await db.OpenAsync();
            async Task ExecuteAsync(string sql)
            {
                await using var command = db.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
            await ExecuteAsync("CREATE TRIGGER reject_ledger_source_update BEFORE UPDATE ON codex_response_ledger_sources BEGIN SELECT RAISE(ABORT, 'unexpected ledger source update'); END;");
            // No new bytes: neither round may UPDATE the checkpoint; the service may swallow the trigger error as FilesFailed.
            clock.Advance(2_000);
            var hot = await StepAsync(service, expectedFull: false, "partial/hot-unchanged");
            Expect(hot is { FilesExamined: 1, FilesFailed: 0, ResponsesInserted: 0, ResponsesAlreadyPresent: 0 },
                $"partial/hot-unchanged: an unchanged incomplete rollout wrote progress or failed {hot}.");
            clock.Advance(8_000);
            var full = await StepAsync(service, expectedFull: true, "partial/full-unchanged");
            Expect(full is { FilesExamined: 1, FilesFailed: 0, ResponsesInserted: 0, ResponsesAlreadyPresent: 0 },
                $"partial/full-unchanged: an unchanged incomplete rollout wrote progress or failed {full}.");
            var after = (await repository.GetCodexResponseLedgerCheckpointsAsync())[file];
            Expect(!after.Completed && after.ByteOffset == before.ByteOffset && after.RecordsSeen == before.RecordsSeen
                && after.FileLength == before.FileLength, "partial/unchanged: the incomplete checkpoint moved without new bytes.");
            await ExecuteAsync("DROP TRIGGER reject_ledger_source_update;");
            await AppendRolloutAsync(file, "\n");
            clock.Advance(2_000);
            var resumed = await StepAsync(service, expectedFull: false, "partial/hot-newline");
            Expect(resumed is { FilesRead: 1, ResponsesInserted: 1, ResponsesAlreadyPresent: 0, FilesFailed: 0 },
                $"partial/hot-newline: completing the last line did not insert its response {resumed}.");
            Expect((await repository.GetCodexResponseLedgerCheckpointsAsync())[file].Completed,
                "partial/hot-newline: the completed rollout was not marked complete.");
            clock.Advance(8_000);
            var repeated = await StepAsync(service, expectedFull: true, "partial/full-repeat");
            Expect(repeated is { FilesExamined: 1, FilesRead: 0, ResponsesInserted: 0, ResponsesAlreadyPresent: 0, FilesFailed: 0 },
                $"partial/full-repeat: the completed rollout was read or repeated {repeated}.");
            var reads = service.Metrics.Snapshot().Operations.Single(item => item.Operation == "response_ledger.checkpoints");
            Expect(reads.Count == 1, "Only the first full sweep needs to load the progress table when no read failed.");
            var rows = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(rows.Count == 1 && rows.Any(static row => row.ResponseId == "resp_c1"),
                "partial/full-repeat: the response was not stored exactly once.");
        });
    }

    // The live case: a rollout whose only line has no newline yet (ledger cursor 0, 163392
    // bytes, no progress for a day). Once one read has seen every remaining byte of one on-disk
    // generation without a newline, neither hot nor full rounds may read it again until that
    // generation changes, and it stays unfinished throughout. The first read and the read of new
    // bytes are such reads: they count the tail, and the next round, hot or full, reads nothing.
    // A same-length, same-time rewrite, a replacement, a failed read, a restart and new bytes
    // must each be looked at again.
    private static async Task ColdFileTieringQuietUnterminatedTailIsNotReadAgainAsync()
    {
        await WithTieredLedgerAsync(true, async (sessions, repository, service, clock) =>
        {
            const int length = 163_392;
            var file = Path.Combine(sessions, $"rollout-2026-12-01T10-00-00-{ThreadD}.jsonl");
            var stamp = DateTime.UtcNow.AddDays(-1);
            // A trailing blank lets a later same-length rewrite end the line.
            await WriteRolloutAsync(file, PaddedSessionMeta(ThreadD, length - 1, 'i') + " ", stamp);
            async Task<CodexResponseLedgerCheckpoint> CheckpointAsync() =>
                (await repository.GetCodexResponseLedgerCheckpointsAsync())[file];
            void ExpectSameGenerationFixture(long expectedLength, DateTime expectedWrite, string label)
            {
                var info = new FileInfo(file);
                Expect(info.Length == expectedLength && info.LastWriteTimeUtc == expectedWrite,
                    $"{label}: the fixture did not keep length and last-write time.");
            }

            var first = await StepAsync(service, expectedFull: true, "quiet/first");
            Expect(first is { FilesExamined: 1, FilesRead: 1, FilesFailed: 0, ResponsesInserted: 0 }
                   && first.BytesRead == length,
                $"quiet/first: unexpected result, or the tail it read was not counted {first}.");
            var opened = await CheckpointAsync();
            Expect(opened is { Completed: false, ByteOffset: 0, FileLength: length },
                $"quiet/first: the unterminated rollout did not keep cursor 0 and stay incomplete {opened}.");

            var database = Path.GetFullPath(Path.Combine(sessions, "..", "usage.db"));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            await db.OpenAsync();
            async Task ExecuteAsync(string sql)
            {
                await using var command = db.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
            // Until new bytes arrive, nothing may rewrite the progress row.
            await ExecuteAsync("CREATE TRIGGER reject_quiet_source_update BEFORE UPDATE ON codex_response_ledger_sources BEGIN SELECT RAISE(ABORT, 'unexpected ledger source update'); END;");

            clock.Advance(1_000);
            var seen = await StepAsync(service, expectedFull: false, "quiet/hot-first");
            clock.Advance(1_000);
            var hot = await StepAsync(service, expectedFull: false, "quiet/hot-repeat");
            clock.Advance(8_000);
            var full = await StepAsync(service, expectedFull: true, "quiet/full-repeat");
            Expect(hot is { FilesRead: 0, BytesRead: 0, FilesFailed: 0 }
                   && full is { FilesExamined: 1, FilesRead: 0, BytesRead: 0, FilesFailed: 0 },
                $"quiet/repeat: an unchanged unterminated rollout was read again: hot {hot}; full {full}.");
            Expect(seen is { FilesRead: 0, BytesRead: 0, FilesFailed: 0 },
                $"quiet/hot-first: the tail the first read had already seen in full was scanned again {seen}.");
            var status = await service.GetStatusAsync();
            Expect(status is { RolloutFilesSeen: 1, RolloutFilesFullyScanned: 0, RolloutFilesPending: 1 }
                   && await CheckpointAsync() == opened,
                $"quiet/full-repeat: the waiting rollout was reported finished or its progress moved {status}.");

            // Same length and last-write time, new content: a new generation of the file.
            await Task.Delay(100); // File times tick coarsely: let the rewrite land in a later tick.
            await File.WriteAllTextAsync(file, PaddedSessionMeta(ThreadD, length - 1, 'j') + " ");
            File.SetLastWriteTimeUtc(file, stamp);
            ExpectSameGenerationFixture(length, stamp, "quiet/rewrite");
            clock.Advance(1_000);
            var rewritten = await StepAsync(service, expectedFull: false, "quiet/rewrite");
            clock.Advance(1_000);
            var afterRewrite = await StepAsync(service, expectedFull: false, "quiet/rewrite-repeat");
            Expect(rewritten is { FilesRead: 1, FilesFailed: 0 } && rewritten.BytesRead == length
                   && afterRewrite is { FilesRead: 0, FilesFailed: 0 } && await CheckpointAsync() == opened,
                $"quiet/rewrite: a same-length, same-time rewrite was not checked once: {rewritten}; then {afterRewrite}.");

            // Another file renamed over the path, same bytes, length and last-write time.
            var replacement = Path.Combine(sessions, "replacement.tmp");
            await File.WriteAllTextAsync(replacement, PaddedSessionMeta(ThreadD, length - 1, 'j') + " ");
            File.SetLastWriteTimeUtc(replacement, stamp);
            File.Move(replacement, file, overwrite: true);
            ExpectSameGenerationFixture(length, stamp, "quiet/replace");
            clock.Advance(1_000);
            var replaced = await StepAsync(service, expectedFull: false, "quiet/replace");
            clock.Advance(1_000);
            var afterReplace = await StepAsync(service, expectedFull: false, "quiet/replace-repeat");
            Expect(replaced is { FilesRead: 1, FilesFailed: 0 } && replaced.BytesRead == length
                   && afterReplace is { FilesRead: 0, FilesFailed: 0 } && await CheckpointAsync() == opened,
                $"quiet/replace: a replaced file was not checked once: {replaced}; then {afterReplace}.");

            // A read that fails is a failure, not a quiet file; the next round looks again.
            await using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                clock.Advance(1_000);
                var locked = await StepAsync(service, expectedFull: false, "quiet/locked");
                Expect(locked is { FilesRead: 0, FilesFailed: 1 },
                    $"quiet/locked: an unreadable waiting rollout was not reported as a failed read {locked}.");
            }
            clock.Advance(1_000);
            var retried = await StepAsync(service, expectedFull: false, "quiet/retry");
            clock.Advance(1_000);
            var afterRetry = await StepAsync(service, expectedFull: false, "quiet/retry-repeat");
            Expect(retried is { FilesRead: 1, FilesFailed: 0 } && retried.BytesRead == length
                   && afterRetry is { FilesRead: 0, FilesFailed: 0 } && await CheckpointAsync() == opened,
                $"quiet/retry: the failed rollout was not checked again once: {retried}; then {afterRetry}.");

            // A restart remembers nothing: it checks the tail once and still writes nothing.
            var restarted = new CodexResponseLedgerService(
                repository, [sessions, Path.Combine(Path.GetDirectoryName(sessions)!, "archived_sessions")])
            {
                ColdFileTiering = true,
                MonotonicMilliseconds = clock.Read
            };
            var reopened = await StepAsync(restarted, expectedFull: true, "quiet/restart");
            clock.Advance(1_000);
            var afterRestart = await StepAsync(restarted, expectedFull: false, "quiet/restart-repeat");
            Expect(reopened is { FilesRead: 1, FilesFailed: 0 } && reopened.BytesRead == length
                   && afterRestart is { FilesRead: 0, FilesFailed: 0 } && await CheckpointAsync() == opened,
                $"quiet/restart: a restart did not check the tail once: {reopened}; then {afterRestart}.");

            await ExecuteAsync("DROP TRIGGER reject_quiet_source_update;");
            // New bytes, still no newline: read and counted once, and quiet from the next round on.
            await AppendRolloutAsync(file, "  ");
            clock.Advance(1_000);
            var appended = await StepAsync(restarted, expectedFull: false, "quiet/append");
            var grown = await CheckpointAsync();
            clock.Advance(8_000);
            var appendCheck = await StepAsync(restarted, expectedFull: true, "quiet/append-check");
            clock.Advance(1_000);
            var afterAppend = await StepAsync(restarted, expectedFull: false, "quiet/append-repeat");
            Expect(appended is { FilesRead: 1, FilesFailed: 0 } && appended.BytesRead == length + 2
                   && grown is { Completed: false, ByteOffset: 0, FileLength: length + 2 }
                   && appendCheck is { FilesExamined: 1, FilesRead: 0, BytesRead: 0, FilesFailed: 0 }
                   && afterAppend is { FilesRead: 0, FilesFailed: 0 },
                $"quiet/append: appended bytes were not read and counted, or the grown tail was read again: {appended}; {grown}; then {appendCheck}; {afterAppend}.");

            // A same-length, same-time rewrite that ends the line is read and completes the file.
            var grownStamp = File.GetLastWriteTimeUtc(file);
            await Task.Delay(100);
            await File.WriteAllTextAsync(file, PaddedSessionMeta(ThreadD, length - 1, 'j') + "  \n");
            File.SetLastWriteTimeUtc(file, grownStamp);
            ExpectSameGenerationFixture(length + 2, grownStamp, "quiet/newline");
            clock.Advance(1_000);
            var ended = await StepAsync(restarted, expectedFull: false, "quiet/newline");
            var completed = await CheckpointAsync();
            Expect(ended is { FilesRead: 1, FilesFailed: 0 } && completed is { Completed: true, ByteOffset: length + 2 },
                $"quiet/newline: a rewrite that ended the line was not read: {ended}; {completed}.");

            // The rest of the session follows; its response is booked once.
            await AppendRolloutAsync(file, string.Join(
                "\n",
                Line(1, 1, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadD, thread_settings = new { model = "gpt-x", service_tier = "default" } }),
                Line(2, 2, "turn_context", new { turn_id = "turn-1", model = "gpt-x" }),
                Record(3, 3, "resp_d_quiet", ThreadD, ThreadD, "turn-1", null, 41, 0, 0, 0, 41),
                TokenCount(4, 4, (41, 0, 0, 0, 41))) + "\n");
            clock.Advance(1_000);
            var booked = await StepAsync(restarted, expectedFull: false, "quiet/booked");
            clock.Advance(10_000);
            var settled = await StepAsync(restarted, expectedFull: true, "quiet/settled");
            var rows = await repository.GetCodexResponseUsageAsync(T0.AddDays(-1), T0.AddDays(1));
            Expect(booked is { ResponsesInserted: 1, FilesFailed: 0 }
                   && settled is { FilesExamined: 1, FilesRead: 0, ResponsesInserted: 0, FilesFailed: 0 }
                   && rows.Count(static row => row.ResponseId == "resp_d_quiet") == 1
                   && (await CheckpointAsync()).Completed,
                $"quiet/booked: the completed session was not booked exactly once: {booked}; then {settled}.");
        });
    }

    // A session_meta record of exactly the given UTF-8 length, with no newline.
    private static string PaddedSessionMeta(string threadId, int bytes, char fill)
    {
        string Build(int pad) => Line(0, 0, "session_meta", new
        {
            id = threadId,
            session_id = threadId,
            thread_source = "user",
            model_provider = "openai",
            originator = "spec",
            base_instructions = new string(fill, pad)
        });
        var text = Build(bytes - Encoding.UTF8.GetByteCount(Build(0)));
        Expect(Encoding.UTF8.GetByteCount(text) == bytes && !text.Contains('\n'),
            "The padded session_meta fixture has the wrong length.");
        return text;
    }

    private static async Task WithTieredLedgerAsync(
        bool coldFileTiering,
        Func<string, TelemetryRepository, CodexResponseLedgerService, ManualClock, Task> run,
        long maximumBytesPerSweep = 2L * 1024 * 1024 * 1024)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-ledger-tier-");
        var sessions = root.CreateSubdirectory("sessions").FullName;
        var archived = root.CreateSubdirectory("archived_sessions").FullName;
        var repository = new TelemetryRepository(Path.Combine(root.FullName, "usage.db"));
        var clock = new ManualClock();
        try
        {
            await repository.InitializeAsync();
            var service = new CodexResponseLedgerService(
                repository, [sessions, archived], maximumBytesPerSweep)
            {
                ColdFileTiering = coldFileTiering,
                MonotonicMilliseconds = clock.Read
            };
            await run(sessions, repository, service, clock);
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private sealed class ManualClock
    {
        private long _milliseconds = 1_000_000;

        public long Read() => _milliseconds;

        public void Advance(long delta) => _milliseconds += delta;
    }

    private static async Task<CodexResponseLedgerSweepResult> StepAsync(
        CodexResponseLedgerService service, bool expectedFull, string label)
    {
        var (result, full) = await service.SweepLoopStepAsync();
        Expect(full == expectedFull,
            $"{label}: expected a {(expectedFull ? "full" : "hot")} sweep, got {(full ? "full" : "hot")} ({result}).");
        return result;
    }

    private static async Task WriteRolloutAsync(string path, string text, DateTime? lastWriteUtc = null)
    {
        await File.WriteAllTextAsync(path, text);
        if (lastWriteUtc is { } lastWrite)
            File.SetLastWriteTimeUtc(path, lastWrite);
    }

    private static async Task WriteArchiveAsync(string path, string text, DateTime lastWriteUtc)
    {
        using var compressor = new Compressor(3);
        await File.WriteAllBytesAsync(path, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }

    private static async Task AppendRolloutAsync(string path, string text) =>
        await File.AppendAllTextAsync(path, text);

    // A rollout larger than the 64 MiB minimum sweep budget: a tiny header
    // followed by complete, filter-rejected padding lines.
    private static async Task WriteBigRolloutAsync(string path, string header)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(header));
        var padding = new byte[1024 * 1024];
        Array.Fill(padding, (byte)'x');
        padding[^1] = (byte)'\n';
        for (var index = 0; index < 66; index++)
            await stream.WriteAsync(padding);
    }

    private static string SingleResponseRollout(string threadId, string responseId, string model, long total) =>
        string.Join(
            "\n",
            Line(0, 0, "session_meta", new { id = threadId, session_id = threadId, thread_source = "user", model_provider = "openai", originator = "spec" }),
            Line(1, 1, "event_msg", new { type = "thread_settings_applied", thread_id = threadId, thread_settings = new { model, service_tier = "default" } }),
            Line(2, 2, "turn_context", new { turn_id = "turn-1", model }),
            Record(3, 3, responseId, threadId, threadId, "turn-1", null, total, 0, 0, 0, total),
            TokenCount(4, 4, (total, 0, 0, 0, total))) + "\n";

    private static string RootRollout(bool includeTail)
    {
        var lines = new List<string>
        {
            Line(0, 0, "session_meta", new { id = ThreadA, session_id = ThreadA, thread_source = "user", model_provider = "openai", originator = "spec" }),
            Line(1, 1, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadA, thread_settings = new { model = "gpt-x", service_tier = "default" } }),
            Line(2, 2, "event_msg", new { type = "task_started", turn_id = "turn-1" }),
            Line(3, 3, "turn_context", new { turn_id = "turn-1", model = "gpt-x", effort = "high" }),
            Line(4, 4, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadA, thread_settings = new { model = "gpt-x", service_tier = "default" } }),
            Record(5, 5, "resp_a1", ThreadA, ThreadA, "turn-1", null, 100, 40, 10, 5, 110),
            TokenCount(6, 6, (100, 40, 10, 5, 110)),
            // The user switches model and Fast mode while turn-1 is running.
            Line(7, 7, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadA, thread_settings = new { model = "gpt-y", service_tier = "priority" } }),
            Record(8, 8, "resp_a2", ThreadA, ThreadA, "turn-1", null, 200, 150, 20, 0, 220),
            TokenCount(9, 9, (200, 150, 20, 0, 220)),
            Line(10, 10, "event_msg", new { type = "task_started", turn_id = "turn-2" }),
            Line(11, 11, "turn_context", new { turn_id = "turn-2", model = "gpt-y" }),
            Line(12, 12, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadA, thread_settings = new { model = "gpt-y", service_tier = "priority" } }),
            Record(13, 13, "resp_a3", ThreadA, ThreadA, "turn-2", "gpt-y", 300, 200, 30, 10, 330),
            TokenCount(14, 14, (300, 200, 30, 10, 330)),
            // Context compaction: the record is followed by the history
            // replacement before any token_count.
            Record(15, 15, "resp_a4", ThreadA, ThreadA, "turn-2", null, 785_163, 784_256, 4_005, 0, 789_168),
            Line(16, 16, "compacted", new { message = "summary", replacement_history = Array.Empty<object>() }),
            Line(17, 17, "turn_context", new { turn_id = "turn-2", model = "gpt-y" }),
            Line(18, 18, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadA, thread_settings = new { model = "gpt-y", service_tier = "priority" } }),
            TokenCount(19, 19, (0, 0, 0, 0, 48_882))
        };
        var text = string.Join("\n", lines) + "\n";
        return includeTail ? text + RootTail() : text;
    }

    private static string RootTail() =>
        string.Join(
            "\n",
            // turn-3's first response precedes its turn_context.
            Record(20, 20, "resp_a5", ThreadA, ThreadA, "turn-3", null, 50, 0, 5, 0, 55),
            Line(21, 21, "turn_context", new { turn_id = "turn-3", model = "gpt-z" }),
            TokenCount(22, 22, (50, 0, 5, 0, 55))) + "\n";

    private static string SubagentRollout()
    {
        var lines = new List<string>
        {
            Line(0, 0, "session_meta", new
            {
                id = ThreadB,
                session_id = ThreadA,
                thread_source = "subagent",
                subagent_history_start_ordinal = 6,
                source = new { subagent = new { thread_spawn = new { parent_thread_id = ThreadA, depth = 1 } } },
                model_provider = "openai"
            }),
            // Copied parent history (ordinals 1..5 < 6).
            Line(1, 1, "session_meta", new { id = ThreadA, thread_source = "user" }),
            Line(2, 2, "turn_context", new { turn_id = "turn-parent", model = "gpt-parent" }),
            Line(3, 3, "event_msg", new { type = "task_started", turn_id = "turn-parent" }),
            Line(4, 4, "compacted", new { message = "copied" }),
            Record(5, 5, "resp_parent_copy", ThreadA, ThreadA, "turn-parent", "gpt-parent", 1, 0, 1, 0, 2),
            // Own history.
            Line(6, 6, "event_msg", new { type = "thread_settings_applied", thread_id = ThreadB, thread_settings = new { model = "gpt-sub", service_tier = "default" } }),
            Line(7, 7, "turn_context", new { turn_id = "turn-sub", model = "gpt-sub" }),
            Record(8, 8, "resp_b1", ThreadB, ThreadA, "turn-sub", null, 70, 10, 7, 0, 77),
            TokenCount(9, 9, (70, 10, 7, 0, 77)),
            Record(10, 10, "resp_foreign", ThreadA, ThreadA, "turn-sub", null, 1, 0, 1, 0, 2)
        };
        return string.Join("\n", lines) + "\n";
    }

    private static string Line(int second, long ordinal, string type, object payload) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["timestamp"] = T0.AddSeconds(second).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["ordinal"] = ordinal,
            ["type"] = type,
            ["payload"] = payload
        });

    private static string Record(
        int second, long ordinal, string responseId, string threadId, string sessionId, string turnId,
        string? model, long input, long cached, long output, long reasoning, long total)
    {
        var usage = new { input_tokens = input, cached_input_tokens = cached, cache_write_input_tokens = 0, output_tokens = output, reasoning_output_tokens = reasoning, total_tokens = total };
        var payload = new Dictionary<string, object?>
        {
            ["thread_id"] = threadId,
            ["turn_id"] = turnId,
            ["session_id"] = sessionId,
            ["root_turn_id"] = turnId,
            ["response_id"] = responseId,
            ["usage"] = usage,
            ["turn_token_usage"] = usage,
            ["thread_token_usage"] = usage
        };
        if (model is not null)
        {
            payload["model"] = model;
        }

        return Line(second, ordinal, "token_usage_record", payload);
    }

    private static string TokenCount(int second, long ordinal, (long Input, long Cached, long Output, long Reasoning, long Total) last) =>
        Line(second, ordinal, "event_msg", new
        {
            type = "token_count",
            info = new
            {
                total_token_usage = new { input_tokens = last.Input, cached_input_tokens = last.Cached, cache_write_input_tokens = 0, output_tokens = last.Output, reasoning_output_tokens = last.Reasoning, total_tokens = last.Total },
                last_token_usage = new { input_tokens = last.Input, cached_input_tokens = last.Cached, cache_write_input_tokens = 0, output_tokens = last.Output, reasoning_output_tokens = last.Reasoning, total_tokens = last.Total }
            }
        });

    private static SessionSnapshot Session(string sessionId, string model) => new()
    {
        Provider = "codex",
        SessionId = sessionId,
        SourcePath = sessionId + ".jsonl",
        ProjectName = "ledger",
        ProjectPath = @"C:\work\ledger",
        Model = model,
        StartedAt = T0,
        LastEventAt = T0.AddHours(1),
        TotalUsage = new TokenUsage(0, 0, 0, 0, 0, 0),
        Coverage = "test",
        Provenance = ProvenanceGrade.LocalExact,
        ThreadSource = "user"
    };

    private static TokenSample Sample(string key, string sessionId, DateTimeOffset at, long delta)
    {
        var total = new TokenUsage(delta, 0, 0, 0, 0, delta);
        var ordinal = at.UtcTicks;
        return new TokenSample(key, "codex", sessionId, at, total, total, false, ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", sessionId, ordinal),
            TokenOrdinal = ordinal,
            SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, total, total, null)
        };
    }

    internal static async Task RecordModelEventAsync(string databasePath, string sessionId, DateTimeOffset at, string model)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS codex_model_events (
                quality_epoch INTEGER NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                model TEXT NOT NULL,
                service_tier TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (quality_epoch, session_id, observed_at, model)
            ) WITHOUT ROWID;
            INSERT INTO codex_model_events (quality_epoch, session_id, observed_at, model, service_tier)
            VALUES (1, $session, $at, $model, '');
            """;
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$model", model);
        await command.ExecuteNonQueryAsync();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
