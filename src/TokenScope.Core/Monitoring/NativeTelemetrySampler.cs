using System.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Monitoring;

/// <summary>
/// Immutable read model shared by the native compact and overlay views.
/// Project identity is resolved before the snapshot crosses the Core/App boundary.
/// </summary>
public sealed record NativeTelemetrySnapshot(
    DateTimeOffset GeneratedAt,
    double? QuotaUsedPercent,
    DateTimeOffset? QuotaResetsAt,
    ProvenanceGrade QuotaProvenance,
    IReadOnlyList<QuotaWindowStatus> QuotaWindows,
    long ExactDeltaTokensToday,
    int ActiveSessionCount,
    double MaxActiveContextPercent,
    ProjectIdentity Project,
    string Model,
    DateTimeOffset? LastSessionEventAt,
    double TotalCpuPercent,
    long TotalWorkingSetBytes,
    long TotalPrivateMemoryBytes,
    int RootProcessCount,
    int DescendantProcessCount,
    int ProcessCount)
{
    public QuotaAssessment QuotaAssessment { get; init; } =
        QuotaAssessment.Empty;
}

internal sealed record NativeTelemetryCacheEntry(
    NativeTelemetrySnapshot Snapshot,
    long PublishedAt);

internal sealed class NativeTelemetryCache
{
    private NativeTelemetryCacheEntry? _entry;

    public NativeTelemetryCacheEntry? Read()
    {
        return Volatile.Read(ref _entry);
    }

    public void Publish(NativeTelemetrySnapshot snapshot, long publishedAt)
    {
        Volatile.Write(
            ref _entry,
            new NativeTelemetryCacheEntry(snapshot, publishedAt));
    }
}

/// <summary>
/// Owns the read-only repository/process merge used by native monitoring views.
/// Coalescing here prevents UI surfaces from acquiring storage dependencies or
/// independently recomputing project identity.
/// </summary>
public sealed class NativeTelemetrySampler
{
    private static readonly TimeSpan DefaultCacheLifetime =
        TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ActivityLifetime =
        TimeSpan.FromSeconds(30);

    private readonly DashboardSnapshotProvider _dashboardSnapshots;
    private readonly Func<QuickLookSnapshot?>? _quickLook;
    private readonly CodexProcessMonitor _processMonitor;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly NativeTelemetryCache _cache = new();
    private readonly Func<CancellationToken, Task<SessionActivity>> _readActivity;
    private SessionActivity? _activity;
    private long _activityReadAt;

    public NativeTelemetrySampler(
        TelemetryRepository repository,
        CodexProcessMonitor processMonitor)
        : this(new DashboardSnapshotProvider(repository), processMonitor, activity: repository.GetSessionActivityAsync)
    {
    }

    public NativeTelemetrySampler(
        DashboardSnapshotProvider dashboardSnapshots,
        CodexProcessMonitor processMonitor,
        Func<QuickLookSnapshot?>? quickLook = null,
        Func<CancellationToken, Task<SessionActivity>>? activity = null)
    {
        _dashboardSnapshots = dashboardSnapshots;
        _processMonitor = processMonitor;
        _quickLook = quickLook;
        _readActivity = activity ?? (static _ => Task.FromResult(new SessionActivity(0, 0)));
    }

    public QuickLookSnapshot? PeekQuickLook() => _quickLook?.Invoke();

    public async Task<NativeTelemetrySnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken,
        TimeSpan? maximumAge = null)
    {
        var cacheLifetime = NormalizeMaximumAge(
            maximumAge,
            DefaultCacheLifetime);
        var cacheEntry = _cache.Read();
        if (cacheEntry is not null
            && Stopwatch.GetElapsedTime(cacheEntry.PublishedAt)
            < cacheLifetime)
        {
            return cacheEntry.Snapshot;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            cacheEntry = _cache.Read();
            if (cacheEntry is not null
                && Stopwatch.GetElapsedTime(cacheEntry.PublishedAt)
                < cacheLifetime)
            {
                return cacheEntry.Snapshot;
            }

            var dashboardTask = _dashboardSnapshots.GetSnapshotAsync(
                cancellationToken,
                cacheLifetime);
            var processTask = Task.Run(
                _processMonitor.Sample,
                cancellationToken);
            await Task.WhenAll(dashboardTask, processTask);

            var summary = (await dashboardTask).Native;
            var process = await processTask;
            var project = summary.RecentRootProject
                ?? ProjectIdentityResolver.Resolve(
                    summary.RecentRootProjectPath,
                    summary.RecentRootSessionId ?? "native-empty",
                    summary.RecentRootProjectName);
            var model = string.IsNullOrWhiteSpace(summary.RecentRootModel)
                ? "\u7B49\u5F85\u6A21\u578B\u6837\u672C"
                : summary.RecentRootModel!;

            var snapshot = new NativeTelemetrySnapshot(
                summary.GeneratedAt,
                summary.QuotaUsedPercent,
                summary.QuotaResetsAt,
                summary.QuotaProvenance,
                summary.QuotaWindows,
                summary.ExactDeltaTokensToday,
                summary.ActiveRootSessionCount,
                summary.MaxActiveRootContextPercent,
                project,
                model,
                summary.RecentRootLastEventAt,
                process.TotalCpuPercent,
                process.TotalWorkingSetBytes,
                process.TotalPrivateMemoryBytes,
                process.RootProcessCount,
                process.DescendantProcessCount,
                process.Processes.Count)
            {
                QuotaAssessment = Windows(PeekQuickLook()?.Quota ?? [])
            };
            _cache.Publish(snapshot, Stopwatch.GetTimestamp());
            return snapshot;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    // The strip and the details speak of the windows of Codex. They are made from the figures, so that no view can show another number.
    private static QuotaAssessment Windows(QuotaFigure[] figures) => QuotaAssessmentPolicy.Assess(
        [.. figures.Where(static figure => figure is { Provider: "openai", Left: not null, ReadAt: not null }).Select(static figure =>
        {
            var old = figure.State is not ("current" or "idle");
            return new QuotaWindowStatus(figure.WindowName ?? "primary", 100 - figure.Left!.Value, figure.Minutes, figure.ResetsAt, null, figure.Source,
                figure.ReadAt!.Value, figure.ReadAt.Value, old, figure.Hold is not null, figure.State == "conflict",
                old ? ProvenanceGrade.StaleOrUnknown : ProvenanceGrade.OfficialLive);
        })], null, null, ProvenanceGrade.StaleOrUnknown, DateTimeOffset.UtcNow);

    /// <summary>The quota comes from memory, the same as in the small windows at the same moment.</summary>
    public async Task<TraySummary> GetTraySummaryAsync(CancellationToken cancellationToken)
    {
        if (_activity is null || Stopwatch.GetElapsedTime(_activityReadAt) >= ActivityLifetime)
        {
            // SQLite may answer on the thread that asks, and that is the one that draws.
            _activity = await Task.Run(() => _readActivity(cancellationToken), cancellationToken);
            _activityReadAt = Stopwatch.GetTimestamp();
        }
        return new(_activity.Sessions, _activity.MaxContextPercent,
            [.. (PeekQuickLook()?.Quota ?? []).Where(figure => figure.Provider == "openai")]);
    }

    internal static TimeSpan NormalizeMaximumAge(
        TimeSpan? requested,
        TimeSpan fallback)
    {
        var value = requested ?? fallback;
        return value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }
}
