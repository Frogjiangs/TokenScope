using TokenScope.Core.Hosting;

// A glance lasts about five seconds and some reads take longer. These cover who owns such a read,
// who may share it, and what happens to it when the page or the host goes away.
internal static class SharedReadSpecs
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CancelledAsync(Task wait, string message)
    {
        try
        {
            await wait.WaitAsync(Patience);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    public static async Task ClosedPageAsync()
    {
        var reads = new SharedRead<long, int>();
        using var page = new CancellationTokenSource();
        var started = Signal();
        var release = Signal();
        var runs = 0;
        async Task<int> Read(long stamp, CancellationToken token)
        {
            Interlocked.Increment(ref runs);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return 42;
        }
        Task<int> Ask(CancellationToken caller) =>
            reads.JoinAsync(static stamp => stamp >= 1, static () => 1L, Read, CancellationToken.None, caller);

        var first = Ask(page.Token);
        await started.Task.WaitAsync(Patience);
        await page.CancelAsync();
        await CancelledAsync(first, "A closed page kept waiting for the shared read.");
        var second = Ask(CancellationToken.None);
        release.SetResult();
        Check(await second.WaitAsync(Patience) == 42 && Volatile.Read(ref runs) == 1,
            "Closing the first page sent the next one back to the start of the read.");
    }

    public static async Task NewerCommitAsync()
    {
        var reads = new SharedRead<long, long>();
        var revision = 1L;
        var started = new[] { Signal(), Signal() };
        var release = new[] { Signal(), Signal() };
        var runs = 0;
        async Task<long> Read(long stamp, CancellationToken token)
        {
            var index = Interlocked.Increment(ref runs) - 1;
            Check(index < 2, "Three callers needed more than two reads.");
            started[index].TrySetResult();
            await release[index].Task.WaitAsync(token);
            return stamp;
        }
        Task<long> Ask()
        {
            var requested = Interlocked.Read(ref revision);
            return reads.JoinAsync(stamp => stamp >= requested, () => Interlocked.Read(ref revision),
                Read, CancellationToken.None, CancellationToken.None);
        }

        var before = Ask();
        await started[0].Task.WaitAsync(Patience);
        Interlocked.Increment(ref revision);
        var after = Ask();
        // This one arrives while the second read is still waiting for its turn, so it needs no third.
        Interlocked.Increment(ref revision);
        var last = Ask();
        release[0].SetResult();
        await started[1].Task.WaitAsync(Patience);
        release[1].SetResult();
        Check(await before.WaitAsync(Patience) == 1, "The running read did not keep its own stamp.");
        Check(await after.WaitAsync(Patience) == 3 && await last.WaitAsync(Patience) == 3,
            "A caller received a read that began before the commit it had already seen.");
        Check(Volatile.Read(ref runs) == 2, "Waiting callers did not share one following read.");
    }

    public static async Task FailedReadAsync()
    {
        var reads = new SharedRead<long, int>();
        var started = Signal();
        var fail = Signal();
        var runs = 0;
        async Task<int> Read(long stamp, CancellationToken token)
        {
            if (Interlocked.Increment(ref runs) > 1) return 7;
            started.TrySetResult();
            await fail.Task.WaitAsync(token);
            throw new IOException("The database was busy.");
        }
        Task<int> Ask() => reads.JoinAsync(static _ => true, static () => 1L, Read,
            CancellationToken.None, CancellationToken.None);

        var owner = Ask();
        await started.Task.WaitAsync(Patience);
        var joined = Ask();
        fail.SetResult();
        var told = false;
        try
        {
            await owner.WaitAsync(Patience);
        }
        catch (IOException)
        {
            told = true;
        }
        Check(told, "The caller that started a failing read was not told.");
        Check(await joined.WaitAsync(Patience) == 7 && Volatile.Read(ref runs) == 2,
            "Somebody else's failed read was handed to a caller that had only joined it.");
    }

    public static async Task HostStopAsync()
    {
        var reads = new SharedRead<long, int>();
        using var stopping = new CancellationTokenSource();
        var started = Signal();
        var leave = Signal();
        var left = false;
        async Task<int> Read(long stamp, CancellationToken token)
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                await leave.Task;
                Volatile.Write(ref left, true);
            }
            return 0;
        }
        Task<int> Ask() => reads.JoinAsync(static _ => true, static () => 1L, Read,
            stopping.Token, CancellationToken.None);

        var page = Ask();
        await started.Task.WaitAsync(Patience);
        await stopping.CancelAsync();
        Check(!await reads.DrainAsync(TimeSpan.FromMilliseconds(50)), "The exit had no time limit on a read that will not leave.");
        var drained = reads.DrainAsync(Patience);
        Check(!drained.IsCompleted, "The host did not wait for a read that was still in the database.");
        leave.SetResult();
        Check(await drained.WaitAsync(Patience), "The drain reported a read that had already left.");
        Check(Volatile.Read(ref left), "The drain finished before the read had left.");
        await CancelledAsync(page, "A stopped host answered a page that was still waiting.");
        await CancelledAsync(Ask(), "A stopped host started another read.");
    }
}
