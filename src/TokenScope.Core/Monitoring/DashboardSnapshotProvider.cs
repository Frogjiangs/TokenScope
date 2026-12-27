using System.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Monitoring;

internal sealed record DashboardSnapshot(
    DateTimeOffset GeneratedAt,
    DashboardLiveSnapshot Live,
    UsageSummarySnapshot Usage,
    NativeTelemetrySummary Native);

/// <summary>
/// Single-flight publisher for the immutable dashboard contract shared by Web,
/// tray, compact, and overlay surfaces. Presentation layers may filter or sort
/// the result, but do not reconstruct accounting, quota, or task identity.
/// </summary>
public sealed class DashboardSnapshotProvider
{
    private const int GenerationConsistencyAttempts = 3;
    public static readonly TimeSpan DefaultCacheLifetime =
        TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ConsistencyRetryThrottle =
        TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaximumLastGoodAge =
        TimeSpan.FromSeconds(30);

    private readonly Func<bool, CancellationToken, Task<DashboardSnapshot>>
        _snapshotLoader;
    private readonly Func<bool> _includeDetailedTitles;
    private readonly Func<long> _timestampProvider;
    private readonly TimeSpan _consistencyRetryThrottle;
    private readonly TimeSpan _maximumLastGoodAge;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private DashboardSnapshotCacheEntry? _cache;
    private DashboardSnapshotCacheEntry? _lastGood;
    private Task<DashboardSnapshot>? _refreshTask;
    private DashboardSnapshotConsistencyException? _lastConsistencyFailure;
    private long _consistencyRetryNotBefore;
    private long _generation;
    private bool _stopped;

    public DashboardSnapshotProvider(
        TelemetryRepository repository,
        Func<bool>? includeDetailedTitles = null)
        : this(
            repository.GetConsistentDashboardSnapshotAsync,
            includeDetailedTitles)
    {
    }

    internal DashboardSnapshotProvider(
        Func<bool, CancellationToken, Task<DashboardSnapshot>> snapshotLoader,
        Func<bool>? includeDetailedTitles = null,
        Func<long>? timestampProvider = null,
        TimeSpan? consistencyRetryThrottle = null,
        TimeSpan? maximumLastGoodAge = null)
    {
        _snapshotLoader = snapshotLoader;
        _includeDetailedTitles = includeDetailedTitles ?? (() => false);
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
        _consistencyRetryThrottle = consistencyRetryThrottle
                                    ?? ConsistencyRetryThrottle;
        _maximumLastGoodAge = maximumLastGoodAge ?? MaximumLastGoodAge;
    }

    internal async Task<DashboardSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default,
        TimeSpan? maximumAge = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped), this);
        var cacheLifetime = NormalizeMaximumAge(maximumAge);
        var includeDetailedTitles = _includeDetailedTitles();
        var cache = Volatile.Read(ref _cache);
        var now = _timestampProvider();
        if (IsReusable(cache, includeDetailedTitles, cacheLifetime, now))
        {
            return cache!.Snapshot;
        }

        Task<DashboardSnapshot> refreshTask;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            includeDetailedTitles = _includeDetailedTitles();
            cache = _cache;
            now = _timestampProvider();
            if (IsReusable(cache, includeDetailedTitles, cacheLifetime, now))
            {
                return cache!.Snapshot;
            }

            if (_lastConsistencyFailure is not null
                && now < _consistencyRetryNotBefore)
            {
                if (IsReusable(
                        _lastGood,
                        includeDetailedTitles,
                        _maximumLastGoodAge,
                        now))
                {
                    return _lastGood!.Snapshot;
                }

                throw _lastConsistencyFailure;
            }

            if (_refreshTask is null || _refreshTask.IsCompleted)
            {
                // SQLite can complete synchronously. Publish a single shared task
                // before running the loader, off the UI thread and outside this lock.
                _refreshTask = Task.Run(() => RefreshAsync(_lifetime.Token), _lifetime.Token);
            }

            refreshTask = _refreshTask;
        }

        return await refreshTask.WaitAsync(cancellationToken);
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _generation++;
            Volatile.Write(ref _cache, null);
        }
    }

    public async Task StopAsync()
    {
        Task<DashboardSnapshot>? refreshTask;
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _lifetime.Cancel();
            refreshTask = _refreshTask;
        }

        if (refreshTask is not null)
        {
            try
            {
                await refreshTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task<DashboardSnapshot> RefreshAsync(
        CancellationToken cancellationToken)
    {
        var includeDetailedTitles = _includeDetailedTitles();
        var generationAttempts = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var generation = Interlocked.Read(ref _generation);
                includeDetailedTitles = _includeDetailedTitles();
                var snapshot = await _snapshotLoader(
                    includeDetailedTitles,
                    cancellationToken);

                lock (_sync)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != _generation
                        || includeDetailedTitles != _includeDetailedTitles())
                    {
                        generationAttempts++;
                        if (generationAttempts
                            >= GenerationConsistencyAttempts)
                        {
                            throw new DashboardSnapshotConsistencyException(
                                "Dashboard source invalidated three consecutive snapshot generations.");
                        }

                        continue;
                    }

                    var entry = new DashboardSnapshotCacheEntry(
                        snapshot,
                        _timestampProvider(),
                        includeDetailedTitles);
                    _lastGood = entry;
                    _lastConsistencyFailure = null;
                    _consistencyRetryNotBefore = 0;
                    Volatile.Write(ref _cache, entry);
                    return snapshot;
                }
            }
        }
        catch (DashboardSnapshotConsistencyException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                var now = _timestampProvider();
                _lastConsistencyFailure = exception;
                _consistencyRetryNotBefore = AddDuration(
                    now,
                    _consistencyRetryThrottle);
                if (IsReusable(
                        _lastGood,
                        includeDetailedTitles,
                        _maximumLastGoodAge,
                        now))
                {
                    return _lastGood!.Snapshot;
                }
            }

            throw;
        }
        finally
        {
            lock (_sync)
            {
                _refreshTask = null;
            }
        }
    }

    private static bool IsReusable(
        DashboardSnapshotCacheEntry? cache,
        bool includeDetailedTitles,
        TimeSpan maximumAge,
        long now)
    {
        return cache is not null
               && cache.IncludeDetailedTitles == includeDetailedTitles
               && Stopwatch.GetElapsedTime(cache.PublishedAt, now) < maximumAge;
    }

    private static long AddDuration(long timestamp, TimeSpan duration)
    {
        var delta = checked(
            (long)Math.Ceiling(duration.TotalSeconds * Stopwatch.Frequency));
        return checked(timestamp + Math.Max(0, delta));
    }

    private static TimeSpan NormalizeMaximumAge(TimeSpan? requested)
    {
        var value = requested ?? DefaultCacheLifetime;
        return value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    private sealed record DashboardSnapshotCacheEntry(
        DashboardSnapshot Snapshot,
        long PublishedAt,
        bool IncludeDetailedTitles);
}
