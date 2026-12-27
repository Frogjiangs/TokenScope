using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

/// <summary>WS-F reliability contracts (startup transparency, sampling, freshness, oversized lines).</summary>
internal static class WsfReliabilitySpecs
{
    public static async Task RunAllAsync()
    {
        QuotaSamplingFollowsTheServiceNotThePage();
        await UnfilteredBurnPointsEqualTheAdvancedFlowAsync();
        await OversizedNonTokenEventIsSkippedWithoutBreakingTheChainAsync();
        await RuntimeJournalExplainsEveryGapAsync();
        await RuntimeJournalGapSummariesAvoidUnchangedWritesAsync();
        StartupStatusReaderReportsTheLauncherReceipt();
        await HistoryInventorySeparatesCompressionFromUnfinishedReplayAsync();
    }

    private static async Task HistoryInventorySeparatesCompressionFromUnfinishedReplayAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tokenscope-wsf-inventory-{Guid.NewGuid():N}");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var archive = Directory.CreateDirectory(Path.Combine(root, "archive")).FullName;
        var repository = new TelemetryRepository(Path.Combine(root, "tokenscope.db"));
        try
        {
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var now = DateTimeOffset.UtcNow;

            async Task<string> CheckpointAsync(string directory, Guid id, bool complete)
            {
                var path = Path.Combine(directory, $"rollout-2026-12-11T12-00-00-{id:D}.jsonl");
                var file = new FileInfo(path);
                var length = file.Exists ? file.Length : 100;
                await repository.UpsertHistoryBackfillCheckpointAsync(new HistoryBackfillCheckpoint(
                    path, complete ? length : 0, length, file.Exists ? file.LastWriteTimeUtc : now,
                    complete ? "complete" : "pending", null, id.ToString("D"), null,
                    true, 0, 0, 0, 0, now, complete ? now : null));
                return path;
            }

            var compressed = await CheckpointAsync(sessions, Guid.NewGuid(), complete: true);
            await File.WriteAllTextAsync(compressed + ".zst", "listing fixture");
            var archivedCompressed = await CheckpointAsync(sessions, Guid.NewGuid(), complete: true);
            await File.WriteAllTextAsync(Path.Combine(archive, Path.GetFileName(archivedCompressed) + ".zst"), "listing fixture");
            await CheckpointAsync(sessions, Guid.NewGuid(), complete: false); // no replacement
            var recoverableId = Guid.NewGuid();
            var moved = await CheckpointAsync(sessions, recoverableId, complete: false);
            await File.WriteAllTextAsync(Path.Combine(archive, Path.GetFileName(moved)), "{}\n");

            var replay = new CodexHistoryBackfill(new CodexEventParser(), repository);
            var options = new HistoryBackfillOptions
            {
                Enabled = true,
                SessionsRoot = sessions,
                AdditionalSessionsRoots = [archive]
            };
            await replay.RunBatchAsync(options, isSystemIdle: true);
            Expect(replay.SourceInventory is
                { CheckpointedSourcesMissing: 4, CompletedBeforeCompression: 2, UnfinishedRelocations: 2, UnfinishedWithoutReplacement: 1 },
                "Inventory did not distinguish completed compression, missing sources and pending replacement replay.");

            await CheckpointAsync(archive, recoverableId, complete: true);
            await replay.RunBatchAsync(options, isSystemIdle: true);
            Expect(replay.SourceInventory is
                { CheckpointedSourcesMissing: 4, CompletedBeforeCompression: 2, UnfinishedRelocations: 1, UnfinishedWithoutReplacement: 1 },
                "Replay at the replacement path did not clear the formerly pending source.");
            var summary = LocalDashboardHost.DescribeHistorySourceInventory(replay.SourceInventory);
            Expect(summary is not null
                && summary.Contains("回放完成后才被 Codex 压缩的原文件：2 个，已入账数据不受影响", StringComparison.Ordinal)
                && summary.Contains("仍未完成回放的来源：1 个（其中 1 个找不到替代文件）", StringComparison.Ordinal),
                "User-facing coverage did not report the two counts separately.");
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void QuotaSamplingFollowsTheServiceNotThePage()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        var processActive = false;
        var repository = new TelemetryRepository(Path.Combine(Path.GetTempPath(), "tokenscope-wsf-cadence-" + Guid.NewGuid().ToString("N") + ".db"));
        var collector = new CodexQuotaCollector(
            repository,
            _ => throw new InvalidOperationException("Policy test must not fetch."),
            isCodexActive: () => processActive,
            timeProvider: time,
            runtimeMetrics: new RuntimeOperationMetrics(),
            isQuotaDemanded: () => false);
        Expect(!collector.GetDemandState().ShouldFetch, "The first baseline sample did not wait for the start-up delay.");
        time.Now = time.Now.AddMinutes(2);
        var first = collector.GetDemandState();
        Expect(first.ShouldFetch && first.IsScheduledBaseline && first.Reason == "scheduled_no_process",
            "Without page or process the service did not take its own baseline sample.");
        collector.RecordAttempt(first, retryPending: false);
        time.Now = time.Now.AddMinutes(14);
        Expect(!collector.GetDemandState().ShouldFetch, "The no-process cadence was shorter than 15 minutes.");
        time.Now = time.Now.AddMinutes(1);
        Expect(collector.GetDemandState() is { ShouldFetch: true, Reason: "scheduled_no_process" },
            "The no-process cadence did not fire after 15 minutes.");
        processActive = true;
        var activation = collector.GetDemandState();
        collector.RecordAttempt(activation, retryPending: false);
        time.Now = time.Now.AddMinutes(4);
        Expect(!collector.GetDemandState().ShouldFetch, "An idle Codex process sampled faster than every 5 minutes.");
        time.Now = time.Now.AddMinutes(1);
        Expect(collector.GetDemandState() is { ShouldFetch: true, Reason: "scheduled_process_idle" },
            "An idle Codex process was not sampled every 5 minutes.");

        var options = new CodexQuotaCollectorOptions();
        Expect(CodexQuotaCollector.SelectSuccessDelay(new CodexQuotaDemandState(false, true, true, "quota_consumer_active"), options)
                   == (TimeSpan.FromMinutes(1), "active")
               && CodexQuotaCollector.SelectSuccessDelay(new CodexQuotaDemandState(true, false, true, "x") { HasNewActivity = true }, options)
                   == (TimeSpan.FromMinutes(1), "active")
               && CodexQuotaCollector.SelectSuccessDelay(new CodexQuotaDemandState(true, false, true, "x"), options)
                   == (TimeSpan.FromMinutes(5), "process_idle")
               && CodexQuotaCollector.SelectSuccessDelay(new CodexQuotaDemandState(false, false, true, "x"), options)
                   == (TimeSpan.FromMinutes(15), "no_process"),
            "The 1 / 5 / 15 minute cadence mapping drifted.");
    }

    private static TokenSample Exact(string key, string session, DateTimeOffset at, long tokens) =>
        new(key, "codex", session, at, new TokenUsage(tokens, 0, 0, 0, 0, tokens), new TokenUsage(tokens, 0, 0, 0, 0, tokens), false, ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = key,
            TokenOrdinal = 1,
            SemanticFingerprint = key
        };

    private static async Task UnfilteredBurnPointsEqualTheAdvancedFlowAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "tokenscope-wsf-burn-" + Guid.NewGuid().ToString("N") + ".db");
        var repository = new TelemetryRepository(path);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 40; index++)
        {
            await repository.InsertTokenSampleAsync(Exact("burn-" + index, "burn-session-" + (index % 3), now.AddSeconds(-index * 83 - 5), 100 + index));
        }

        var points = await repository.GetExactTokenBurnPointsAsync(now.AddMinutes(-60), now, 1, TelemetryRepository.MaximumAdvancedTokenFlowPointsPerSeries);
        var flow = await repository.GetAdvancedTokenFlowAsync(new TokenFlowQuery(
            now.AddMinutes(-60), now, BucketSeconds: 1, IncludeEmptyBuckets: false, GroupBy: "none", SeriesLimit: 1,
            PointLimit: TelemetryRepository.MaximumAdvancedTokenFlowPointsPerSeries, Filter: new TokenAnalyticsFilter()));
        var flowPoints = flow.Series.SelectMany(series => series.Points).Where(point => point.HasSamples).OrderBy(point => point.BucketStart).ToArray();
        Expect(points.Count == flowPoints.Length
               && points.Zip(flowPoints).All(pair => pair.First.BucketStart == pair.Second.BucketStart
                   && pair.First.BucketSeconds == pair.Second.BucketSeconds
                   && pair.First.TotalTokens == pair.Second.TotalTokens
                   && pair.First.SampleCount == pair.Second.SampleCount),
            $"Runway burn points ({points.Count}) differ from the advanced flow ({flowPoints.Length}).");
        repository.ClearIdleConnectionPool();
    }

    private static async Task OversizedNonTokenEventIsSkippedWithoutBreakingTheChainAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "tokenscope-wsf-oversized-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var filler = new string('x', 6000);
            var lines = new[]
            {
                "{\"timestamp\":\"2026-12-11T00:00:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"" + filler + "\"}}",
                "{\"timestamp\":\"2026-12-11T00:00:01Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"total_tokens\":5}}}}",
                "{\"timestamp\":\"2026-12-11T00:00:02Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"note\":\"" + filler + "\"}}}",
                "{\"timestamp\":\"2026-12-11T00:00:03Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"total_tokens\":9}}}}"
            };
            await File.WriteAllTextAsync(path, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
            var read = await SharedJsonlReader.ReadCompleteLinesAsync(path, 0, 1 << 20, maxLineBytes: 2048);
            Expect(read.SkippedNonTokenOversizedLines == 1
                   && read.NonTokenOversizedLineBoundaries.Single().RecordType == "event_msg:user_message",
                "An oversized user_message was not proven non-token from its head.");
            Expect(read.SkippedOversizedLines == 1 && read.OversizedLineBoundaries.SequenceEqual(new[] { 1 }),
                "An oversized token_count was not kept as a token-chain boundary.");
            Expect(read.Lines.Count == 2, "Normal lines around oversized records were not kept.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task RuntimeJournalExplainsEveryGapAsync()
    {
        var start = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var time = new ManualTime(start);
        var path = Path.Combine(Path.GetTempPath(), "tokenscope-wsf-journal-" + Guid.NewGuid().ToString("N") + ".db");
        var journal = new RuntimeJournal(path, time);
        await journal.StartRunAsync("run-1", 1234, "test", "default");
        async Task Attempt(int minute, bool ok, string cadence, int nextMinutes, string? code = null)
        {
            time.Now = start.AddMinutes(minute);
            await journal.RecordQuotaAttemptAsync(new QuotaPollAttemptRecord(
                time.Now, time.Now, "test", false, true, false, ok, code, ok ? 1 : 0, TimeSpan.FromMinutes(nextMinutes), cadence));
        }

        async Task Beat(int minute)
        {
            time.Now = start.AddMinutes(minute);
            await journal.HeartbeatAsync();
        }

        // Liveness is independent of quota polling. Leave heartbeats missing
        // only across the intended suspension from minute 31 to minute 40.
        for (var minute = 1; minute <= 31; minute++)
        {
            await Beat(minute);
            if (minute is 2 or 6 or 12 or 30)
            {
                await Attempt(minute, true, "process_idle", 5);
            }
            else if (minute is 8 or 10)
            {
                await Attempt(minute, false, "failure_backoff", minute == 8 ? 1 : 2, "quota_fetch_timeout");
            }
        }

        await Beat(40);
        await Beat(41);
        await Attempt(41, true, "process_idle", 5);
        await Beat(42);
        var coverage = await journal.GetQuotaSamplingCoverageAsync(
            start.AddHours(-1),
            start.AddMinutes(42),
            new QuotaSamplingCadence(60, 300, 900));
        var states = coverage.Gaps.Select(gap => $"{gap.State}@{(gap.Start - start).TotalMinutes:0}-{(gap.End - start).TotalMinutes:0}").ToArray();
        Expect(coverage.Gaps.Any(gap => gap.State == "before_journal" && gap.Detail.StartsWith("未查明", StringComparison.Ordinal)),
            "Time before the journal was not reported as unexplained: " + string.Join(", ", states));
        Expect(coverage.Gaps.Any(gap => gap.State == "not_sampled" && gap.Reason == "process_idle"),
            "A scheduled 4-minute interval was not labelled as not sampled by schedule: " + string.Join(", ", states));
        Expect(coverage.Gaps.Any(gap => gap.State == "collection_failed" && gap.FailedAttempts == 2 && gap.FailureCodes.Contains("quota_fetch_timeout")),
            "Failed attempts were not reported as a collection failure: " + string.Join(", ", states));
        Expect(coverage.Gaps.Any(gap => gap.State == "unexplained" && gap.Detail.StartsWith("未查明", StringComparison.Ordinal)),
            "A missing attempt while running was not marked 未查明: " + string.Join(", ", states));
        Expect(coverage.Gaps.Any(gap => gap.State == "service_not_running" && gap.Reason == "service_suspended"),
            "A heartbeat gap was not reported as the service not running: " + string.Join(", ", states));
        Expect(coverage.Attempts == 7 && coverage.FailedAttempts == 2, "Attempt totals drifted.");
        time.Now = start.AddMinutes(50);
        Expect(await journal.SummarizeGapsAsync(new QuotaSamplingCadence(60, 300, 900)) > 0, "No 30-day gap summary was written.");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private static async Task RuntimeJournalGapSummariesAvoidUnchangedWritesAsync()
    {
        var start = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var cadence = new QuotaSamplingCadence(60, 300, 900);
        var time = new ManualTime(start);
        var root = Directory.CreateTempSubdirectory("gap-summary-");
        var path = Path.Combine(root.FullName, "runtime-journal.db");
        try
        {
            var journal = new RuntimeJournal(path, time);
            async Task Poll(int minute, string? failure = null)
            {
                var at = start.AddMinutes(minute);
                await journal.RecordQuotaAttemptAsync(new QuotaPollAttemptRecord(
                    at, at, "test", false, true, false, failure is null, failure, failure is null ? 1 : 0,
                    TimeSpan.FromMinutes(failure is null ? 4 : 1), failure is null ? "process_idle" : "failure_backoff"));
            }

            // Two fixed intervals, one outage and one failed poll between successful polls.
            await journal.StartRunAsync("one", 1234, "test", "default");
            await Poll(2);
            time.Now = start.AddMinutes(3);
            await journal.StopRunAsync("test_stop");
            time.Now = start.AddMinutes(30);
            await journal.StartRunAsync("two", 5678, "test", "default");
            for (int minute = 30; minute <= 60; minute++)
            {
                time.Now = start.AddMinutes(minute);
                await journal.HeartbeatAsync();
                if (minute == 32) await Poll(minute, "quota_fetch_timeout");
                if (minute == 30 || minute >= 35) await Poll(minute);
            }
            await using var observer = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await observer.OpenAsync();
            long Scalar(string sql)
            {
                using var cmd = observer.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
            async Task Summarize(int minute, int expected)
            {
                time.Now = start.AddMinutes(minute);
                long before = Scalar("PRAGMA data_version");
                int writes = await journal.SummarizeGapsAsync(cadence);
                Expect(writes == expected && (Scalar("PRAGMA data_version") != before) == (expected > 0),
                    $"Minute {minute} wrote {writes} closed gaps, expected {expected}.");
            }
            await Summarize(60, 2);
            await Summarize(70, 0);
            await Poll(34); // Late success shortens only the failed interval.
            await Summarize(70, 1);
            await Poll(33, "quota_rate_limited"); // Same endpoints, changed payload.
            await Summarize(70, 1);
            journal = new RuntimeJournal(path, time);
            await journal.StartRunAsync("restart", 9012, "test", "default");
            await Summarize(70, 0);

            // After the detail expires, the two summaries are the only evidence.
            time.Now = start.AddDays(8);
            var result = await journal.GetQuotaSamplingCoverageAsync(start, start.AddMinutes(40), cadence);
            Expect(result.Gaps.Any(g => g.State == "service_not_running" && g.Start == start.AddMinutes(3)
                    && g.End == start.AddMinutes(30)) && result.Gaps.Any(g => g.State == "collection_failed"
                    && g.Start == start.AddMinutes(30) && g.End == start.AddMinutes(34) && g.FailedAttempts == 2
                    && g.FailureCodes.SequenceEqual(["quota_fetch_timeout", "quota_rate_limited"])),
                "The stored outage or the corrected failure payload did not survive restart.");
            foreach (var (minute, left) in new[] { (30, 2), (36, 0) })
            {
                time.Now = start.AddDays(30).AddMinutes(minute);
                await journal.StartRunAsync("retention-" + minute, 9013, "test", "default");
                Expect(Scalar("SELECT count(*) FROM quota_gap_summaries") == left, "Retention moved away from gap_end.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static void StartupStatusReaderReportsTheLauncherReceipt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-wsf-startup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var failure = new
            {
                attemptId = "b", startedAt = "2026-12-01T22:58:00Z", finishedAt = "2026-12-01T22:58:07Z", elapsedMs = 7000,
                mode = "interactive", isolatedInstance = false, outcome = "failed", failureKind = "code_integrity_blocked",
                exitCode = (long?)null, exitCodeKnown = false,
                message = "Windows 智能应用控制暂时没有放行这个 TokenScope 版本（0x800711C7）。 http://127.0.0.1:48271/#token=secret-value",
                retryAfter = "2026-12-02T01:03:07Z",
                codeIntegrityEvents = new { time = "2026-12-01T22:58:06Z", id = 3077, file = "TokenScope.dll" },
                claudeConfigDir = "C:\\T3\\claude;C:\\other"
            };
            var success = new { attemptId = "a", finishedAt = "2026-11-30T09:47:09Z", outcome = "ready", elapsedMs = 1222 };
            var document = new { schemaVersion = 1, updatedAt = "2026-12-01T22:58:07Z", lastAttempt = failure, lastSuccess = success, lastFailure = failure, recent = failure };
            File.WriteAllText(Path.Combine(directory, StartupStatusReader.FileName), "\uFEFF" + JsonSerializer.Serialize(document));
            var status = StartupStatusReader.Read(directory);
            Expect(status.Available && status.LastFailure?.FailureKind == "code_integrity_blocked"
                   && status.LastFailure.CodeIntegrityBlockedFiles.SequenceEqual(new[] { "TokenScope.dll" })
                   && status.LastFailure.ClaudeConfigDirectories.Count == 2
                   && status.Recent.Count == 1,
                "The launcher receipt (single-object PowerShell arrays included) was not read.");
            Expect(status.LastFailure?.Message is { } message
                   && message.Contains("#[REDACTED]", StringComparison.Ordinal)
                   && !message.Contains("secret-value", StringComparison.Ordinal),
                "A dashboard URL fragment leaked out of the startup receipt.");
            var diagnostic = StartupStatusReader.BuildDiagnostic(status, DateTimeOffset.Parse("2026-12-02T04:11:43Z"), DateTimeOffset.Parse("2026-12-02T04:12:00Z"));
            Expect(diagnostic.SourceId == "tokenscope-startup" && diagnostic.Message.Contains("智能应用控制", StringComparison.Ordinal)
                   && diagnostic.Message.Contains("TokenScope.dll", StringComparison.Ordinal),
                "The diagnostics row did not explain the last Code Integrity refusal.");
            Expect(!StartupStatusReader.Read(Path.Combine(directory, "missing")).Available, "A missing receipt was reported as available.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
