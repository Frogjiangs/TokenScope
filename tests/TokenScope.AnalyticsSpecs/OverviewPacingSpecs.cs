using System.Collections;
using System.Reflection;
using TokenScope.Core.Analytics;
using TokenScope.Core.Hosting;

internal static class OverviewPacingSpecs
{
    private static readonly OverviewQuery Utc = new("bootstrap", TimeZoneInfo.Utc);
    private static readonly OverviewRebuildPacing Pacing = new(
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3));
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AfterGrace = Start.AddMinutes(4);
    private static readonly FieldInfo GateField = typeof(OverviewSnapshotService)
        .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo CacheField = typeof(OverviewSnapshotService)
        .GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private sealed class Clock(DateTimeOffset at) : TimeProvider
    {
        public DateTimeOffset At { get; set; } = at;
        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class Counter
    {
        private int _value;
        public int Current => Volatile.Read(ref _value);
        public int Next() => Interlocked.Increment(ref _value);
    }

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private static bool IsRunning(OverviewSnapshotService service)
    {
        lock (GateField.GetValue(service)!)
        {
            var cache = (IDictionary)CacheField.GetValue(service)!;
            if (!cache.Contains(Utc.Key)) return false;
            var entry = cache[Utc.Key]!;
            return (bool)entry.GetType().GetField("Running", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(entry)!;
        }
    }

    private static async Task WaitIdleAsync(OverviewSnapshotService service, CancellationToken token)
    {
        while (IsRunning(service))
            await Task.Delay(1, token);
    }

    private static Func<OverviewQuery, DateTimeOffset, CancellationToken, Task<OverviewRead>> FixedRead(
        Counter counter) => (query, at, _) =>
    {
        counter.Next();
        return Task.FromResult(OverviewRead.Empty(query, at));
    };

    private static Func<OverviewQuery, DateTimeOffset, CancellationToken, Task<OverviewRead>> BalanceRead(
        Counter counter, Func<DateTimeOffset, DateTimeOffset> validUntil) => (query, at, _) =>
    {
        counter.Next();
        var quota = new OverviewQuota(
            [new OverviewBalance("openai", "current", null, "primary", "gpt-6.3-astra", at, at.AddMinutes(5),
                50, 50, 1000, 500, [], "active", "full", validUntil(at), [])], []);
        return Task.FromResult(new OverviewRead(
            OverviewUsageProjector.Build(query, at, OverviewLedger.Missing, OverviewLedger.Missing,
                OverviewT3.Missing, quota),
            new(null, null, null, null)));
    };

    // 1. Nobody watching: routine revisions advance every second, prewarm every 4s; 60s simulated.
    public static async Task IdleAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-idle");
        var reads = new Counter();
        var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        for (int second = 0; second <= 60; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            if (second > 0) tracker.Advance(SnapshotSource.Codex);
            if (second % 4 != 0) continue;
            service.Prewarm(Utc);
            await WaitIdleAsync(service, stop.Token);
        }
        Check(reads.Current is 2 or 3, $"Idle pacing rebuilt {reads.Current} times in 60s.");
    }

    // 2. Someone watching: a viewer: true Get every 5s, revisions keep advancing; 60s simulated.
    public static async Task ViewedAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-viewed");
        var reads = new Counter();
        var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        for (int second = 0; second <= 60; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            if (second > 0) tracker.Advance(SnapshotSource.Codex);
            if (second % 5 != 0) continue;
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
        }
        Check(reads.Current is >= 5 and <= 7, $"Viewed pacing rebuilt {reads.Current} times in 60s.");
    }

    // 3. Idle then opened: 12s after the last rebuild with revisions ahead, a viewer: true Get
    //    starts the rebuild immediately and returns the old snapshot without waiting.
    public static async Task AfterIdleAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-after-idle");
        var reads = new Counter();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at)
        {
            await gate.Task;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1) return Task.FromResult(OverviewRead.Empty(query, at));
            started.TrySetResult();
            return BlockedRead(query, at);
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 1, "Initial idle rebuild did not run.");
        var previous = service.Get(Utc, viewer: false);
        var fence = tracker.Capture();
        for (int second = 1; second <= 12; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            tracker.Advance(SnapshotSource.Codex);
        }
        var returned = service.Get(Utc, viewer: true);
        // The same data is returned at once; since the request started a rebuild it is
        // republished as pending (a newer sequence) so the page comes back in seconds.
        Check(returned.AsOf == AfterGrace && returned.Fence == fence && returned.SnapshotSeq > previous.SnapshotSeq
              && returned.RefreshPending && returned.RefreshState == "refreshing",
            "A viewer request after idle did not return the old snapshot immediately, marked as pending.");
        await started.Task.WaitAsync(stop.Token);
        Check(IsRunning(service), "A viewer request after idle did not start a rebuild.");
        gate.SetResult();
        await WaitIdleAsync(service, stop.Token);
        var latest = service.Get(Utc, viewer: false);
        Check(reads.Current == 2 && latest.AsOf == clock.At && latest.Fence == tracker.Capture() && !latest.RefreshPending,
            "The rebuild after idle did not publish the new snapshot.");
    }

    // 4. Urgent reasons are not paced: only 1s after the last rebuild each must rebuild immediately.
    public static async Task UrgentAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Scope epoch change.
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-urgent-scope");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
            clock.At = AfterGrace;
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            Check(reads.Current == 1, "Baseline rebuild did not run.");
            clock.At = AfterGrace.AddSeconds(1);
            tracker.Advance(SnapshotSource.None, scopeChanged: true);
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            var latest = service.Get(Utc, viewer: false);
            Check(reads.Current == 2 && latest.AsOf == clock.At && latest.Fence.ScopeEpoch == 1 && !latest.RefreshPending,
                "A scope epoch change did not rebuild immediately.");
        }

        // Display change via Prewarm.
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-urgent-display");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
            clock.At = AfterGrace;
            service.Prewarm(Utc);
            await WaitIdleAsync(service, stop.Token);
            Check(reads.Current == 1, "Baseline rebuild did not run.");
            clock.At = AfterGrace.AddSeconds(1);
            service.Prewarm(Utc, displayChanged: true);
            await WaitIdleAsync(service, stop.Token);
            var latest = service.Get(Utc, viewer: false);
            Check(reads.Current == 2 && latest.AsOf == clock.At && !latest.RefreshPending,
                "A display change did not rebuild immediately.");
        }

        // A balance about to expire (within the 3s window, past AsOf + 3s).
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-urgent-soon");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker,
                BalanceRead(reads, at => at.AddSeconds(3.5)), stop.Token, clock, pacing: Pacing);
            clock.At = AfterGrace;
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            var first = service.Get(Utc, viewer: false);
            Check(reads.Current == 1 && first.ValidUntil == AfterGrace.AddSeconds(3.5),
                "Fixture validity was not published.");
            clock.At = AfterGrace.AddSeconds(1);
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            Check(reads.Current == 2, "A balance nearing expiry did not rebuild immediately.");
        }

        // A balance already expired.
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-urgent-expired");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker,
                BalanceRead(reads, at => at.AddSeconds(1)), stop.Token, clock, pacing: Pacing);
            clock.At = AfterGrace;
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            var first = service.Get(Utc, viewer: false);
            Check(reads.Current == 1 && first.ValidUntil == AfterGrace.AddSeconds(1),
                "Fixture validity was not published.");
            clock.At = AfterGrace.AddSeconds(1);
            var during = service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            Check(during.RefreshPending && reads.Current == 2, "An expired balance did not rebuild immediately.");
        }
    }

    // 5. No back-to-back rebuilds: revisions advance during a rebuild; after publication
    //    Running is false, the reader is not invoked again immediately, and the snapshot is
    //    published as ready rather than pending.
    public static async Task NoChainingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-no-chain");
        var reads = new Counter();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at)
        {
            await gate.Task;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1)
            {
                started.TrySetResult();
                return BlockedRead(query, at);
            }
            return Task.FromResult(OverviewRead.Empty(query, at));
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        var before = tracker.Capture();
        service.Get(Utc, viewer: true);
        await started.Task.WaitAsync(stop.Token);
        tracker.Advance(SnapshotSource.Codex);
        gate.SetResult();
        await WaitIdleAsync(service, stop.Token);
        Check(!IsRunning(service) && reads.Current == 1,
            "Publication during an advancing revision chained another rebuild immediately.");
        var snap = service.Get(Utc, viewer: true);
        Check(!snap.RefreshPending && snap.RefreshState == "ready" && snap.AsOf == AfterGrace && snap.Fence == before,
            "Paced publication was not visible as ready or was rebuilt immediately.");
        await Task.Delay(50, stop.Token);
        Check(reads.Current == 1 && !IsRunning(service),
            "A follow-up rebuild started immediately after publication.");
    }

    // 6. Disabled: without pacing, the same scenario as test 1 keeps the original behavior.
    public static async Task DisabledAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-disabled");
        var reads = new Counter();
        var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock);
        for (int second = 0; second <= 60; ++second)
        {
            clock.At = Start.AddSeconds(second);
            if (second > 0) tracker.Advance(SnapshotSource.Codex);
            if (second % 4 != 0) continue;
            service.Prewarm(Utc);
            await WaitIdleAsync(service, stop.Token);
        }
        Check(reads.Current == 16, $"Default path rebuilt {reads.Current} times in 60s instead of the original 16.");
    }

    // A reverse case: RefreshDisplay set during a paced read still chains one more rebuild,
    // and the first publication is marked refreshing.
    public static async Task DisplayChangeDuringReadAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-display-during-read");
        var reads = new Counter();
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at, Task gate)
        {
            await gate;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            int n = reads.Next();
            if (n == 1)
            {
                started1.TrySetResult();
                return BlockedRead(query, at, gate1.Task);
            }
            if (n == 2)
            {
                started2.TrySetResult();
                return BlockedRead(query, at, gate2.Task);
            }
            return Task.FromResult(OverviewRead.Empty(query, at));
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Get(Utc, viewer: true);
        await started1.Task.WaitAsync(stop.Token);
        service.Prewarm(Utc, displayChanged: true);
        gate1.SetResult();
        await started2.Task.WaitAsync(stop.Token);
        var mid = service.Get(Utc, viewer: false);
        Check(mid.RefreshPending && mid.RefreshState == "refreshing",
            "A display change during a read did not mark the first publication refreshing.");
        gate2.SetResult();
        await WaitIdleAsync(service, stop.Token);
        var latest = service.Get(Utc, viewer: false);
        Check(reads.Current == 2 && latest.RefreshState == "ready" && !latest.RefreshPending && !IsRunning(service),
            "A display change during a read did not rebuild once more.");
    }

    // B: during the 3 minute startup grace pacing behaves like pacing disabled; after the
    // grace the same scenario follows the idle interval.
    public static async Task StartupGraceAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int graceReads;
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-grace-on");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
            var baseAt = Start.AddMinutes(1);
            for (int second = 0; second <= 60; ++second)
            {
                clock.At = baseAt.AddSeconds(second);
                if (second > 0) tracker.Advance(SnapshotSource.Codex);
                if (second % 4 != 0) continue;
                service.Prewarm(Utc);
                await WaitIdleAsync(service, stop.Token);
            }
            graceReads = reads.Current;
        }
        int disabledReads;
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-grace-off");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock);
            var baseAt = Start.AddMinutes(1);
            for (int second = 0; second <= 60; ++second)
            {
                clock.At = baseAt.AddSeconds(second);
                if (second > 0) tracker.Advance(SnapshotSource.Codex);
                if (second % 4 != 0) continue;
                service.Prewarm(Utc);
                await WaitIdleAsync(service, stop.Token);
            }
            disabledReads = reads.Current;
        }
        Check(graceReads == disabledReads && graceReads == 16,
            $"Startup grace rebuilt {graceReads} times instead of the unpaced {disabledReads}.");
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-grace-over");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
            clock.At = AfterGrace;
            for (int second = 0; second <= 60; ++second)
            {
                clock.At = AfterGrace.AddSeconds(second);
                if (second > 0) tracker.Advance(SnapshotSource.Codex);
                if (second % 4 != 0) continue;
                service.Prewarm(Utc);
                await WaitIdleAsync(service, stop.Token);
            }
            Check(reads.Current is 2 or 3, $"After the startup grace pacing rebuilt {reads.Current} times in 60s.");
        }
    }

    // Counterexample StartupAsync fixed: a source arriving during the first read is caught up
    // immediately rather than waiting out the routine interval.
    public static async Task StartupSourceArrivalAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-startup-source");
        var reads = new Counter();
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1) tracker.Advance(SnapshotSource.T3);
            return Task.FromResult(OverviewRead.Empty(query, at));
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 2, $"Startup source arrival ended with {reads.Current} reads instead of 2.");
        var after = service.Get(Utc, viewer: false);
        Check(after.Fence == tracker.Capture() && after.RefreshState == "ready" && !after.RefreshPending,
            "Startup source arrival did not publish the caught-up snapshot.");
        clock.At = Start.AddSeconds(4);
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 2, "A redundant rebuild followed the caught-up startup snapshot.");
    }

    // C: a backward clock step must not stall routine rebuilds.
    public static async Task ClockBackAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Roll back 1 hour from two hours after start (outside the startup grace).
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-clock-back");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
            clock.At = Start.AddHours(2);
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            Check(reads.Current == 1, "Baseline rebuild did not run.");
            clock.At = Start.AddHours(1);
            tracker.Advance(SnapshotSource.Codex);
            service.Get(Utc, viewer: true);
            await WaitIdleAsync(service, stop.Token);
            var latest = service.Get(Utc, viewer: false);
            Check(reads.Current == 2 && latest.AsOf == Start.AddHours(1) && latest.Fence == tracker.Capture()
                  && !latest.RefreshPending, "A backward clock step did not rebuild immediately on the next Get.");
        }

        // Counterexample ClockBackAsync fixed: roll back 1 hour right after startup and keep
        // prewarming for two simulated minutes; routine rebuilds must still happen.
        {
            var clock = new Clock(Start);
            var tracker = new SnapshotRevisionTracker("pacing-clock-back-loop");
            var reads = new Counter();
            var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
            service.Prewarm(Utc);
            await WaitIdleAsync(service, stop.Token);
            Check(reads.Current == 1, "Initial rebuild did not run.");
            clock.At = Start.AddHours(-1);
            for (int i = 0; i < 30; ++i)
            {
                tracker.Advance(SnapshotSource.Codex);
                clock.At = clock.At.AddSeconds(4);
                service.Prewarm(Utc);
                await WaitIdleAsync(service, stop.Token);
            }
            Check(reads.Current > 1, "No routine rebuild happened within two minutes after the clock rolled back.");
        }
    }

    // Counterexample FailureRetryAsync: after a failed rebuild the retry waits for RetryAt (5s)
    // and then runs immediately, unaffected by the routine interval.
    public static async Task FailureRetryAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-failure-retry");
        var reads = new Counter();
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 2) throw new IOException("fixture");
            return Task.FromResult(OverviewRead.Empty(query, at));
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Get(Utc, viewer: true);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 1, "Baseline rebuild did not run.");
        clock.At = AfterGrace.AddSeconds(1);
        service.Prewarm(Utc, displayChanged: true);
        await WaitIdleAsync(service, stop.Token);
        Check(service.Get(Utc, viewer: false).RefreshState == "failed" && reads.Current == 2,
            "Failure state was not published.");
        clock.At = AfterGrace.AddSeconds(5);
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 2, "Retry ran before RetryAt.");
        clock.At = AfterGrace.AddSeconds(7);
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        var latest = service.Get(Utc, viewer: false);
        Check(reads.Current == 3 && latest.RefreshState == "ready" && !latest.RefreshPending,
            "A failed rebuild was not retried immediately after RetryAt.");
    }

    // D1: a viewer request that starts a paced rebuild returns the old snapshot marked pending,
    // and a later request after the rebuild sees ready with fresh data.
    public static async Task ViewerPendingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-viewer-pending");
        var reads = new Counter();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at)
        {
            await gate.Task;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1) return Task.FromResult(OverviewRead.Empty(query, at));
            started.TrySetResult();
            return BlockedRead(query, at);
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 1, "Initial idle rebuild did not run.");
        for (int second = 1; second <= 40; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            tracker.Advance(SnapshotSource.Codex);
        }
        var returned = service.Get(Utc, viewer: true);
        Check(returned.RefreshPending && returned.RefreshState == "refreshing" && returned.AsOf == AfterGrace,
            "A viewer-triggered paced rebuild did not mark the returned snapshot pending.");
        await started.Task.WaitAsync(stop.Token);
        Check(IsRunning(service), "The viewer request did not start a paced rebuild.");
        var receipt = $"{returned.Fence.BootId}/{returned.Fence.ScopeEpoch}/{returned.SnapshotSeq}";
        var retry = service.AfterPendingAsync(Utc, receipt, stop.Token);
        Check(!retry.IsCompleted && reads.Current == 2, "A pending retry repeated a read instead of joining it.");
        var other = service.AfterPendingAsync(Utc, "other/0/0", stop.Token);
        Check(other.IsCompletedSuccessfully && (await other) == returned,
            "The first read of a different generation was made to wait.");
        using var cancel = new CancellationTokenSource();
        var abandoned = service.AfterPendingAsync(Utc, receipt, cancel.Token);
        cancel.Cancel();
        try { await abandoned; throw new InvalidOperationException("Cancellation was ignored."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        gate.SetResult();
        await WaitIdleAsync(service, stop.Token);
        var latest = service.Get(Utc, viewer: true);
        Check(await retry == latest && reads.Current == 2, "A waiting page missed the publication or retriggered its producer.");
        Check(latest.RefreshState == "ready" && !latest.RefreshPending && latest.AsOf == clock.At
              && latest.Fence == tracker.Capture(),
            "The rebuild after the pending response did not publish fresh data.");
    }

    // D2: a prewarm-started rebuild already in flight also marks a lagging viewer response pending.
    public static async Task ViewerPendingDuringPrewarmAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-viewer-pending-prewarm");
        var reads = new Counter();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at)
        {
            await gate.Task;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1) return Task.FromResult(OverviewRead.Empty(query, at));
            started.TrySetResult();
            return BlockedRead(query, at);
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        Check(reads.Current == 1, "Initial idle rebuild did not run.");
        for (int second = 1; second <= 40; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            tracker.Advance(SnapshotSource.Codex);
        }
        service.Prewarm(Utc);
        await started.Task.WaitAsync(stop.Token);
        Check(IsRunning(service), "Prewarm did not start the paced rebuild.");
        var returned = service.Get(Utc, viewer: true);
        Check(returned.RefreshPending && returned.RefreshState == "refreshing" && reads.Current == 2,
            "A viewer request during an in-flight prewarm rebuild was not marked pending.");
        gate.SetResult();
        await WaitIdleAsync(service, stop.Token);
        var latest = service.Get(Utc, viewer: false);
        Check(latest.RefreshState == "ready" && !latest.RefreshPending && latest.AsOf == clock.At,
            "The in-flight prewarm rebuild did not publish fresh data.");
    }

    // D3: a lagging viewer response stays ready when the interval has not elapsed and no rebuild runs.
    public static async Task ViewerNotPendingWithoutRebuildAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-viewer-fresh");
        var reads = new Counter();
        var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        for (int second = 1; second <= 3; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            tracker.Advance(SnapshotSource.Codex);
        }
        var returned = service.Get(Utc, viewer: true);
        Check(!returned.RefreshPending && returned.RefreshState == "ready" && returned.Fence != tracker.Capture(),
            "A lagging viewer response was marked pending without a running rebuild.");
        await Task.Delay(20, stop.Token);
        Check(reads.Current == 1 && !IsRunning(service),
            "A viewer request inside the interval started a rebuild.");
    }

    // D4: a non-viewer Get that starts a rebuild leaves the returned snapshot ready.
    public static async Task PrewarmNotPendingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-prewarm-not-pending");
        var reads = new Counter();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at)
        {
            await gate.Task;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1) return Task.FromResult(OverviewRead.Empty(query, at));
            started.TrySetResult();
            return BlockedRead(query, at);
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock, pacing: Pacing);
        clock.At = AfterGrace;
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        for (int second = 1; second <= 40; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            tracker.Advance(SnapshotSource.Codex);
        }
        var returned = service.Get(Utc, viewer: false);
        Check(!returned.RefreshPending && returned.RefreshState == "ready",
            "A non-viewer Get marked the returned snapshot pending.");
        await started.Task.WaitAsync(stop.Token);
        Check(IsRunning(service), "The non-viewer Get did not start a rebuild.");
        gate.SetResult();
        await WaitIdleAsync(service, stop.Token);
    }

    // D5: with pacing disabled the same scenario returns the unchanged ready snapshot.
    public static async Task DisabledViewerNotPendingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-disabled-viewer");
        var reads = new Counter();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<OverviewRead> BlockedRead(OverviewQuery query, DateTimeOffset at)
        {
            await gate.Task;
            return OverviewRead.Empty(query, at);
        }
        Task<OverviewRead> Read(OverviewQuery query, DateTimeOffset at, CancellationToken _)
        {
            if (reads.Next() == 1) return Task.FromResult(OverviewRead.Empty(query, at));
            started.TrySetResult();
            return BlockedRead(query, at);
        }
        var service = new OverviewSnapshotService(tracker, Read, stop.Token, clock);
        clock.At = AfterGrace;
        service.Prewarm(Utc);
        await WaitIdleAsync(service, stop.Token);
        for (int second = 1; second <= 40; ++second)
        {
            clock.At = AfterGrace.AddSeconds(second);
            tracker.Advance(SnapshotSource.Codex);
        }
        var returned = service.Get(Utc, viewer: true);
        Check(!returned.RefreshPending && returned.RefreshState == "ready",
            "The unpaced viewer response changed its pending flag.");
        await started.Task.WaitAsync(stop.Token);
        Check(IsRunning(service), "The unpaced viewer request did not start a rebuild.");
        gate.SetResult();
        await WaitIdleAsync(service, stop.Token);
        var latest = service.Get(Utc, viewer: false);
        Check(latest.RefreshState == "ready" && latest.AsOf == clock.At,
            "The unpaced rebuild did not finish.");
    }

    // E1: ViewerSeenWithin ignores non-viewer reads, honors the window edge and treats a backward clock step as seen.
    public static Task ViewerSeenWithinAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new Clock(Start);
        var tracker = new SnapshotRevisionTracker("pacing-viewer-seen");
        var reads = new Counter();
        var service = new OverviewSnapshotService(tracker, FixedRead(reads), stop.Token, clock);
        var window = TimeSpan.FromSeconds(20);
        Check(!service.ViewerSeenWithin(window), "A service with no page request reported a viewer within the window.");
        service.Get(Utc, viewer: false);
        Check(!service.ViewerSeenWithin(window), "A non-viewer Get counted as a page request.");
        clock.At = Start.AddSeconds(5);
        service.Get(Utc, viewer: true);
        Check(service.ViewerSeenWithin(window), "A page request inside the window was not seen.");
        clock.At = Start.AddSeconds(25);
        Check(service.ViewerSeenWithin(window), "A page request at the window edge was not seen.");
        clock.At = Start.AddSeconds(25).AddMilliseconds(1);
        Check(!service.ViewerSeenWithin(window), "A page request beyond the window was still seen.");
        clock.At = Start.AddSeconds(4);
        Check(service.ViewerSeenWithin(window), "A backward clock step did not count as seen.");
        return Task.CompletedTask;
    }

    // E2: scanned at the viewed cadence while a viewer is seen, at the idle cadence otherwise, and at once when the clock steps back.
    public static Task OverviewTurnsRefreshDueAsync()
    {
        Check(!LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(14.9), viewerSeen: true),
            "A viewed scan was due before 15 seconds.");
        Check(LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(15), viewerSeen: true),
            "A viewed scan was not due at 15 seconds.");
        Check(!LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(59.9), viewerSeen: false),
            "An idle scan was due before 60 seconds.");
        Check(LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(60), viewerSeen: false),
            "An idle scan was not due at 60 seconds.");
        Check(LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromMilliseconds(-1), viewerSeen: false)
              && LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromMilliseconds(-1), viewerSeen: true),
            "A backward monotonic clock step was not treated as due.");
        // While T3's event log can be followed, a scan costs only the news and runs every few seconds.
        Check(!LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(1.9), viewerSeen: true, followed: true)
              && LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(2), viewerSeen: true, followed: true)
              && !LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(4.9), viewerSeen: false, followed: true)
              && LocalDashboardHost.OverviewTurnsRefreshDue(TimeSpan.FromSeconds(5), viewerSeen: false, followed: true),
            "A followed scan did not run at two seconds viewed and five seconds idle.");
        return Task.CompletedTask;
    }

    // E3: the forecast prewarm follows every input change while someone is looking, and at most
    // every five minutes otherwise; the first forecast and a backward clock step are never held back.
    public static Task ForecastRefreshDueAsync()
    {
        static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);
        Check(LocalDashboardHost.ForecastRefreshDue(hasForecast: false, inputChanged: false, viewerSeen: false, M(0)),
            "The first forecast was held back.");
        Check(!LocalDashboardHost.ForecastRefreshDue(true, inputChanged: false, viewerSeen: true, M(60)),
            "An unchanged input was recomputed.");
        Check(LocalDashboardHost.ForecastRefreshDue(true, inputChanged: true, viewerSeen: true, M(0.5)),
            "A changed input was not recomputed while someone was looking.");
        Check(!LocalDashboardHost.ForecastRefreshDue(true, inputChanged: true, viewerSeen: false, M(4.9)),
            "A changed input was recomputed before five minutes with nobody looking.");
        Check(LocalDashboardHost.ForecastRefreshDue(true, inputChanged: true, viewerSeen: false, M(5)),
            "A changed input was not recomputed after five minutes with nobody looking.");
        Check(LocalDashboardHost.ForecastRefreshDue(true, inputChanged: true, viewerSeen: false, TimeSpan.MaxValue),
            "A loop that has not run yet held a changed input back.");
        Check(LocalDashboardHost.ForecastRefreshDue(true, inputChanged: true, viewerSeen: false, M(-1)),
            "A backward clock step held a changed input back.");
        return Task.CompletedTask;
    }
}
