namespace TokenScope.Core.T3Code;

internal sealed class AntigravityObservationWorker(
    T3CodeAnalyticsService analytics, AntigravityObservationStore store)
{
    // Monitor only files validated by the existing reader. Capture before the
    // read so an atomic replacement during a poll is detected on the next tick.
    private Dictionary<string, (long Length, DateTime Modified)?> _watched = [];
    private long _polledAt;

    private static (long, DateTime)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal async Task PollAsync(CancellationToken token)
    {
        var watched = new Dictionary<string, (long, DateTime)?>();
        var poll = await analytics.ReadAntigravityObservationsAsync(token, path => watched[path] = Stamp(path));
        store.Apply(poll, token);
        _watched = watched;
        _polledAt = Environment.TickCount64;
    }

    internal async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        bool first = true;
        try
        {
            do
            {
                try
                {
                    // Keep the original minute reconciliation for a missed
                    // notification, a newly configured source or a preserved mtime.
                    if (first || Environment.TickCount64 - _polledAt >= 60_000 ||
                        _watched.Any(f => Stamp(f.Key) != f.Value))
                    {
                        first = false;
                        await PollAsync(token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Keep the background observation loop alive across transient local errors
                    // and never let an unhandled fault break host shutdown/publisher disposal.
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}

