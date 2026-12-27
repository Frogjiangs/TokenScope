using System.Diagnostics;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Hosting;

/// <summary>
/// The runway card is polled every 30 s per visible page. Its snapshot is
/// cached per filter, committed filter inputs and shared quota snapshot.
/// Its burn windows are relative to "now", so a hit is also limited
/// to 15 s: an unchanged ledger still produces a fresh decay of the
/// last-minute rate instead of an indefinitely frozen value.
/// </summary>
public sealed partial class LocalDashboardHost
{
    private static readonly TimeSpan RunwayCacheMaxAge = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _runwayCacheGate = new(1, 1);
    private RunwayCacheEntry? _runwayCacheEntry;
    private long _ingestRevision;

    private sealed record RunwayCacheEntry(
        string Key,
        long? FilterRevision,
        long CachedAtTimestamp,
        RunwayAnalyticsSnapshot Snapshot);

    /// <summary>Monotonic count of accepted data changes seen by the host.</summary>
    public long IngestRevision => Interlocked.Read(ref _ingestRevision);

    private void MarkIngestRevision() => Interlocked.Increment(ref _ingestRevision);

    private async Task<RunwayAnalyticsSnapshot> GetCachedRunwayAsync(
        TokenAnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        var key = string.Join(
            "\u001f",
            filter.SessionId,
            filter.ProjectId,
            filter.Model,
            filter.Tool,
            filter.Agent);
        if (TryGetRunwayCache(key) is { } hit)
        {
            return hit;
        }

        await _runwayCacheGate.WaitAsync(cancellationToken);
        try
        {
            if (TryGetRunwayCache(key) is { } coalesced)
            {
                return coalesced;
            }

            long? revision = RunwayAnalyticsService.IsUnfiltered(filter)
                ? null : _repository.RunwayFilterRevision;
            var snapshot = await _runtimeMetrics.MeasureAsync(
                "dashboard.query.runway",
                async () => await _runwayAnalytics.GetSnapshotAsync(
                    filter,
                    cancellationToken: cancellationToken));
            Volatile.Write(
                ref _runwayCacheEntry,
                new RunwayCacheEntry(key, revision, Stopwatch.GetTimestamp(), snapshot));
            return snapshot;
        }
        finally
        {
            _runwayCacheGate.Release();
        }
    }

    private RunwayAnalyticsSnapshot? TryGetRunwayCache(string key)
    {
        var entry = Volatile.Read(ref _runwayCacheEntry);
        return entry is not null
               && string.Equals(entry.Key, key, StringComparison.Ordinal)
               && (entry.FilterRevision is null || entry.FilterRevision == _repository.RunwayFilterRevision)
               && Stopwatch.GetElapsedTime(entry.CachedAtTimestamp) < RunwayCacheMaxAge
               // The observation scanner can commit after the collector event.
               // Runway borrows the exact pace object of the shared forecast.
               && FindForecast(_repository.ForecastInputRevision) is { } forecast
               && ReferenceEquals(entry.Snapshot.Quota.Pace, forecast.Pace)
            ? entry.Snapshot
            : null;
    }
}
