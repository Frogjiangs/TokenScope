namespace TokenScope.Core.Hosting;

/// <summary>
/// Runs one expensive local read for every caller that needs it. The read belongs to the host, not to
/// the request that happened to ask first: a page that closes after a short look stops waiting, and
/// the next page picks up the same read instead of paying for it from the beginning.
/// </summary>
internal sealed class SharedRead<TStamp, TResult>
    where TStamp : struct
{
    private sealed class Flight
    {
        // Set when the read opens its snapshot. Until then it can still serve any caller.
        public TStamp? Stamp;
        public long Generation;
        public Task<TResult> Task = null!;
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private Flight? _open;

    /// <param name="covers">Whether a read that began at this stamp includes everything the caller has seen.</param>
    /// <param name="stamp">Describes the input. Taken right before the read starts, never after it.</param>
    /// <param name="read">The shared work. It only ever sees <paramref name="lifetime"/>.</param>
    /// <param name="lifetime">Ends the work when the host stops.</param>
    /// <param name="caller">Ends this caller's wait and nothing else.</param>
    /// <param name="generation">Optional generation barrier preventing callers from joining queued flights of an older generation.</param>
    /// <param name="onFlightStarted">Optional callback invoked after this caller starts/queues a new flight.</param>
    public async Task<TResult> JoinAsync(
        Func<TStamp, bool> covers,
        Func<TStamp> stamp,
        Func<TStamp, CancellationToken, Task<TResult>> read,
        CancellationToken lifetime,
        CancellationToken caller,
        long generation = 0,
        Action? onFlightStarted = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            caller.ThrowIfCancellationRequested();
            Flight flight;
            var started = false;
            lock (_gate)
            {
                if (_open is not { } open
                    || open.Generation != generation
                    || open.Stamp is { } taken && !covers(taken))
                {
                    open = Start(stamp, read, lifetime, generation);
                    _open = open;
                    started = true;
                }
                flight = open;
            }

            if (started)
                onFlightStarted?.Invoke();

            try
            {
                return await flight.Task.WaitAsync(caller);
            }
            catch (Exception) when (attempt == 0 && !started && flight.Task.IsFaulted)
            {
                // Somebody else's read failed. This caller still gets one attempt of its own.
            }
        }
    }

    /// <summary>
    /// After the lifetime token is cancelled, waits until a running read has left the database, but
    /// no longer than <paramref name="limit"/>. Returns false when the read was still running.
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan limit)
    {
        if (!await _turn.WaitAsync(limit)) return false;
        _turn.Release();
        return true;
    }

    private Flight Start(
        Func<TStamp> stamp,
        Func<TStamp, CancellationToken, Task<TResult>> read,
        CancellationToken lifetime,
        long generation)
    {
        var flight = new Flight { Generation = generation };
        flight.Task = Task.Run(() => RunAsync(flight, stamp, read, lifetime), CancellationToken.None);
        // Every caller may be gone by the time it fails; the next one simply starts another read.
        _ = flight.Task.ContinueWith(
            static task => { _ = task.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return flight;
    }

    private async Task<TResult> RunAsync(
        Flight flight,
        Func<TStamp> stamp,
        Func<TStamp, CancellationToken, Task<TResult>> read,
        CancellationToken lifetime)
    {
        var entered = false;
        try
        {
            // One read at a time, as before. A second one waits here and serves everybody who
            // arrives before it starts.
            await _turn.WaitAsync(lifetime);
            entered = true;
            TStamp taken;
            lock (_gate)
            {
                taken = stamp();
                flight.Stamp = taken;
            }
            return await read(taken, lifetime);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_open, flight)) _open = null;
            }
            if (entered) _turn.Release();
        }
    }
}
