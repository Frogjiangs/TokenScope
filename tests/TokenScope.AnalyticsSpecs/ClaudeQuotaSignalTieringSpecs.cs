using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// Cold-file tiering for the Claude quota signal collector's provider logs.
/// Full rounds list the log directory; rounds inside the sixty-second interval
/// only revisit the hot set and keep the last full round's file count and state.
/// </summary>
internal static class ClaudeQuotaSignalTieringSpecs
{
    private const string SessionA = "aaaaaaaa-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset At = new(2026, 12, 8, 21, 4, 8, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await SwitchOffAlwaysFullAsync();
        await FirstFullThenHotWithinSixtySecondsAsync();
        await HotAppendReadsInHotRoundAsync();
        await NewLogFileReadAtNextFullRoundAsync();
        await UnfinishedFullRoundIsFollowedByFullRoundAsync();
        await StartupBacklogDoesNotWaitForTheNextRegularPollAsync();
        SmallLogReadsDoNotAllocatePerFileMegabytes();
        await ClockRollbackForcesFullRoundAsync();
    }

    private static Task SwitchOffAlwaysFullAsync() => WithCollectorAsync(false, async (fixture, store, collector, clock) =>
    {
        Expect(!new ClaudeQuotaSignalOptions().ColdFileTiering, "ColdFileTiering must default to off.");
        var first = fixture.WriteLog("events.thread-1.log", LogLine(At, "claude-school", "e-1", "0.07"));
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddMinutes(-30));
        Expect(await collector.RunOnceAsync(), "off/first: the first pass did not catch up.");
        Expect(await StoredAsync(store) == 1, $"off/first: expected one stored event ({await StoredAsync(store)}).");
        clock.Advance(1_000);
        var second = fixture.WriteLog("events.thread-2.log", LogLine(At.AddMinutes(1), "claude-school", "e-2", "0.08"));
        File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddMinutes(-30));
        Expect(await collector.RunOnceAsync(), "off/second: the second pass did not catch up.");
        Expect(await StoredAsync(store) == 2,
            $"off/second: a new cold log file was not read by the next pass ({await StoredAsync(store)}).");
        Expect(collector.GetStatus().Logs.Single().Files == 2, "off/second: the file count did not include the new log file.");
    });

    private static Task FirstFullThenHotWithinSixtySecondsAsync() => WithCollectorAsync(true, async (fixture, store, collector, clock) =>
    {
        var cold = fixture.WriteLog("events.thread-1.log", LogLine(At, "claude-school", "e-1", "0.07"));
        File.SetLastWriteTimeUtc(cold, DateTime.UtcNow.AddMinutes(-30));
        var started = clock.Read();
        Expect(await collector.RunOnceAsync(), "on/first: the first pass did not catch up.");
        Expect(await StoredAsync(store) == 1,
            $"on/first: the first round did not read the cold log file ({await StoredAsync(store)}).");
        fixture.WriteLog("events.thread-2.log", LogLine(At.AddMinutes(1), "claude-school", "e-2", "0.08"));
        clock.Set(started + 2_000);
        Expect(await collector.RunOnceAsync(), "on/hot: the hot pass did not stay caught up.");
        Expect(await StoredAsync(store) == 1,
            $"on/hot: a new log file was listed inside the full-round interval ({await StoredAsync(store)}).");
        Expect(collector.GetStatus().Logs.Single().Files == 1,
            "on/hot: the hot round changed the full round's file count.");
        clock.Set(started + 59_999);
        Expect(await collector.RunOnceAsync(), "on/before-interval: the hot pass did not stay caught up.");
        Expect(await StoredAsync(store) == 1,
            $"on/before-interval: 59.999 seconds after the full round was not hot ({await StoredAsync(store)}).");
        clock.Set(started + 60_000);
        Expect(await collector.RunOnceAsync(), "on/after-interval: the full pass did not catch up.");
        Expect(await StoredAsync(store) == 2,
            $"on/after-interval: sixty seconds after the full round was not full ({await StoredAsync(store)}).");
        Expect(collector.GetStatus().Logs.Single().Files == 2,
            "on/after-interval: the full round did not refresh the file count.");
    });

    private static Task HotAppendReadsInHotRoundAsync() => WithCollectorAsync(true, async (fixture, store, collector, clock) =>
    {
        var path = fixture.WriteLog("events.thread-1.log", LogLine(At, "claude-school", "e-1", "0.07"));
        Expect(await collector.RunOnceAsync(), "append/first: the first pass did not catch up.");
        Expect(await StoredAsync(store) == 1, $"append/first: expected one stored event ({await StoredAsync(store)}).");
        File.AppendAllText(path, LogLine(At.AddMinutes(1), "claude-school", "e-2", "0.08") + "\n");
        clock.Advance(2_000);
        Expect(await collector.RunOnceAsync(), "append/hot: the hot pass did not catch up.");
        Expect(await StoredAsync(store) == 2,
            $"append/hot: the hot round did not store the appended event ({await StoredAsync(store)}).");
        var rows = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(Source: ClaudeQuotaSources.T3ProviderLog, Limit: 100));
        Expect(rows.Any(static row => row.UsedPercent == 7d) && rows.Any(static row => row.UsedPercent == 8d),
            "append/hot: the appended event did not reach the store.");
        clock.Advance(1_000);
        Expect(await collector.RunOnceAsync(), "append/hot-again: the next hot pass did not stay caught up.");
        Expect(await StoredAsync(store) == 2, $"append/hot-again: the same bytes were stored twice ({await StoredAsync(store)}).");
    });

    private static Task NewLogFileReadAtNextFullRoundAsync() => WithCollectorAsync(true, async (fixture, store, collector, clock) =>
    {
        fixture.WriteLog("events.thread-1.log", LogLine(At, "claude-school", "e-1", "0.07"));
        var started = clock.Read();
        Expect(await collector.RunOnceAsync(), "new/first: the first pass did not catch up.");
        Expect(await StoredAsync(store) == 1, $"new/first: expected one stored event ({await StoredAsync(store)}).");
        fixture.WriteLog("events.thread-2.log", LogLine(At.AddMinutes(1), "claude-school", "e-2", "0.08"));
        clock.Set(started + 2_000);
        Expect(await collector.RunOnceAsync(), "new/hot: the hot pass did not stay caught up.");
        Expect(await StoredAsync(store) == 1,
            $"new/hot: a new log file was stored before the next full round ({await StoredAsync(store)}).");
        Expect(collector.GetStatus().Logs.Single().Files == 1,
            "new/hot: the hot round changed the full round's file count.");
        clock.Set(started + 60_000);
        Expect(await collector.RunOnceAsync(), "new/full: the full pass did not catch up.");
        Expect(await StoredAsync(store) == 2,
            $"new/full: the next full round did not read the new log file ({await StoredAsync(store)}).");
    });

    // Review F4-4: a full round that ran out of budget is not caught up; only a full round can say
    // so again, and it must be the next round, not one a whole interval later.
    private static Task UnfinishedFullRoundIsFollowedByFullRoundAsync()
    {
        var one = LogLine(At, "claude-school", "e-1", "0.07");
        var two = LogLine(At.AddMinutes(1), "claude-school", "e-2", "0.08");
        return WithCollectorAsync(true, async (fixture, store, collector, clock) =>
        {
            fixture.WriteLog("events.thread-1.log", one + "\n" + two);
            Expect(!await collector.RunOnceAsync(), "budget/first: a round that ran out of budget reported caught up.");
            Expect(await StoredAsync(store) == 1,
                $"budget/first: expected the first event only ({await StoredAsync(store)}).");
            fixture.WriteLog("events.thread-2.log", LogLine(At.AddMinutes(2), "claude-school", "e-3", "0.09"));
            clock.Advance(2_000);
            await collector.RunOnceAsync();
            Expect(collector.GetStatus().Logs.Single().Files == 2,
                "budget/second: the round after an unfinished full round was not a full round.");
        }, budget: (one.Length + 1) * 3L / 2);
    }

    private static Task StartupBacklogDoesNotWaitForTheNextRegularPollAsync()
    {
        var lines = Enumerable.Range(0, 3)
            .Select(i => LogLine(At.AddMinutes(i), "claude-school", $"event-{i}", $"0.0{i + 1}")).ToArray();
        return WithCollectorAsync(true, async (fixture, store, collector, clock) =>
        {
            fixture.WriteLog("events.start.log", string.Join("\n", lines));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var rounds = 0;
            collector.DataChanged += (_, _) =>
            {
                rounds++;
                if (collector.GetStatus().State == "watching") stop.Cancel();
            };
            try { await collector.RunAsync(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Expect(rounds == 3 && await StoredAsync(store) == 3,
                $"startup backlog stopped after {rounds} of three budgeted slices.");
        }, budget: (lines[0].Length + 1) * 3L / 2);
    }

    private static void SmallLogReadsDoNotAllocatePerFileMegabytes()
    {
        var path = Path.GetTempFileName();
        try
        {
            var line = LogLine(At, "claude-school", "tiny", "0.05") + "\n";
            File.WriteAllText(path, line + "partial");
            var ids = new ClaudeQuotaIdentities();
            var events = new List<ClaudeRateLimitEvent>();
            long Read() => ClaudeQuotaSignalCollector.ReadEventLines(path, 0, line.Length + 7, events, out _, ids);
            Read();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 8; i++) Expect(Read() == line.Length, "A partial last line advanced the cursor.");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Expect(events.Count == 9 && allocated < 2 * 1024 * 1024,
                $"Eight short reads allocated {allocated} bytes for {events.Count} complete events.");
        }
        finally { File.Delete(path); }
    }

    private static Task ClockRollbackForcesFullRoundAsync() => WithCollectorAsync(true, async (fixture, store, collector, clock) =>
    {
        fixture.WriteLog("events.thread-1.log", LogLine(At, "claude-school", "e-1", "0.07"));
        Expect(await collector.RunOnceAsync(), "rollback/first: the first pass did not catch up.");
        Expect(await StoredAsync(store) == 1, $"rollback/first: expected one stored event ({await StoredAsync(store)}).");
        clock.Advance(1_000);
        Expect(await collector.RunOnceAsync(), "rollback/hot: the hot pass did not stay caught up.");
        fixture.WriteLog("events.thread-2.log", LogLine(At.AddMinutes(1), "claude-school", "e-2", "0.08"));
        clock.Advance(-1_500);
        Expect(await collector.RunOnceAsync(), "rollback/full: the pass after a backward clock step did not catch up.");
        Expect(await StoredAsync(store) == 2,
            $"rollback/full: a backward clock step did not make the full round due ({await StoredAsync(store)}).");
        clock.Advance(500);
        Expect(await collector.RunOnceAsync(), "rollback/hot-again: the hot pass did not stay caught up.");
        Expect(await StoredAsync(store) == 2,
            $"rollback/hot-again: the same bytes were stored twice ({await StoredAsync(store)}).");
    });

    private sealed class Fixture
    {
        public required string Root { get; init; }

        public required string LogDirectory { get; init; }

        public string WriteLog(string name, string line)
        {
            var path = Path.Combine(LogDirectory, name);
            File.WriteAllText(path, line + "\n");
            return path;
        }
    }

    private static async Task WithCollectorAsync(
        bool coldFileTiering,
        Func<Fixture, ClaudeQuotaSignalStore, ClaudeQuotaSignalCollector, ManualClock, Task> run,
        long budget = 64L * 1024 * 1024)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-claude-quota-tiering-").FullName;
        var clock = new ManualClock();
        try
        {
            var t3 = Path.Combine(root, "t3");
            var logs = Path.Combine(t3, "userdata", "logs", "provider");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(Path.Combine(t3, "userdata"));
            File.WriteAllText(Path.Combine(t3, "userdata", "settings.json"), "{\"providerInstances\":{}}");
            var fixture = new Fixture { Root = root, LogDirectory = logs };
            var store = new ClaudeQuotaSignalStore(Path.Combine(root, "data", "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeQuotaSignalCollector(store, new ClaudeQuotaSignalOptions
            {
                T3Homes = [t3],
                LogByteBudgetPerPass = budget,
                ColdFileTiering = coldFileTiering,
                MonotonicMilliseconds = clock.Read
            });
            await run(fixture, store, collector, clock);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ManualClock
    {
        private long _milliseconds = 1_000_000;

        public long Read() => _milliseconds;

        public void Set(long value) => _milliseconds = value;

        public void Advance(long delta) => _milliseconds += delta;
    }

    private static async Task<long> StoredAsync(ClaudeQuotaSignalStore store) =>
        (await store.GetTotalsAsync())
        .Where(static total => total.Source == ClaudeQuotaSources.T3ProviderLog)
        .Sum(static total => total.Observations);

    private static string LogLine(DateTimeOffset at, string instance, string uuid, string utilization)
    {
        var written = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        const long resets = 1796781600;
        return $"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"protocol\":\"claude-agent-sdk.query\",\"kind\":\"protocol\","
               + $"\"providerSessionId\":\"provider-session:provider-instance:{instance}:thread:t%3Ax:{SessionA}\","
               + "\"event\":{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{\"type\":\"rate_limit_event\","
               + $"\"rate_limit_info\":{{\"status\":\"allowed\",\"resetsAt\":{resets},\"rateLimitType\":\"five_hour\","
               + "\"overageStatus\":\"rejected\",\"overageDisabledReason\":\"org_level_disabled\",\"isUsingOverage\":false,"
               + $"\"unifiedWindows\":{{\"five_hour\":{{\"utilization\":{utilization},\"resetsAt\":{resets},\"status\":\"allowed\"}}}}}},"
               + $"\"uuid\":\"{uuid}\",\"session_id\":\"{SessionA}\",\"written_at\":\"{written}\"}}}}}}";
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
