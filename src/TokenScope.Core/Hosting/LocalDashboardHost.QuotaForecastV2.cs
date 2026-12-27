using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    // Both parts are taken before the read snapshot opens.
    private readonly record struct ForecastStamp(long InputRevision, long Generation);
    private readonly SharedRead<ForecastStamp, QuotaForecastV2> _forecastReads = new();
    private QuotaForecastV2Service? _liveForecast;
    private readonly object _quotaPublication = new();
    private sealed record ForecastCacheEntry(QuotaForecastV2 Value, long InputRevision, long Generation);
    private ForecastCacheEntry? _cachedQuotaV2;
    // The input covered by a snapshot that an idle release dropped, or -1. Its display seed is kept.
    private long _releasedForecastRevision = -1;
    private sealed record DisplaySeed(DateTimeOffset GeneratedAt, ForecastWindow Window, CodexCapacity? Capacity,
        IReadOnlyList<long> RawResetSeconds, OpenAiPerModelCalibration? Fit = null)
    {
        public static DisplaySeed From(QuotaForecastV2 snapshot) =>
            new(snapshot.GeneratedAt, snapshot.Window with { Unsettled = null, LocalReserve = null },
                snapshot.Capacity, snapshot.Diagnostics.RawResetSeconds);
    }
    private DisplaySeed? _lastDisplay;

    private Task? _quotaCalibrationTask;
    private static readonly TimeSpan ForecastViewerWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ForecastUnviewedInterval = TimeSpan.FromMinutes(5);

    // With nobody looking, a changed input is recomputed at most every five minutes. The page
    // asks for a current forecast itself when it opens, and a viewer restores the minute cadence.
    internal static bool ForecastRefreshDue(bool hasForecast, bool inputChanged, bool viewerSeen, TimeSpan sinceLastRun) =>
        !hasForecast
        || inputChanged && (viewerSeen || sinceLastRun < TimeSpan.Zero || sinceLastRun >= ForecastUnviewedInterval);

    // Prime the existing in-memory snapshot even before the first tab opens.
    // This uses the same local reader and single-flight gate as a full request.
    private async Task RunQuotaCalibrationAsync(CancellationToken token)
    {
        await Task.Yield();
        await _repository.StartupReadAhead.WaitAsync(token);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        long? lastRunAt = null;
        try
        {
            do
            {
                try
                {
                    // An idle release drops the large snapshot, not the seed computed from it. That is
                    // not a missing forecast, and unchanged input is not worth another full read.
                    var covered = Volatile.Read(ref _cachedQuotaV2)?.InputRevision
                        ?? Interlocked.Read(ref _releasedForecastRevision);
                    var sinceLastRun = lastRunAt is { } at
                        ? TimeSpan.FromMilliseconds(Environment.TickCount64 - at)
                        : TimeSpan.MaxValue;
                    if (ForecastRefreshDue(
                            covered >= 0,
                            covered >= 0 && covered < _repository.ForecastInputRevision,
                            _overviewSnapshots?.ViewerSeenWithin(ForecastViewerWindow) ?? true,
                            sinceLastRun))
                    {
                        lastRunAt = Environment.TickCount64;
                        await GetQuotaForecastAsync(token);
                    }
                    await OverviewHeroEstimates.RenewKeptClaudeFiguresAsync(_runtimeMetrics, token);
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
                {
                    using var metric = _runtimeMetrics.Measure("quota.capacity.storage_error");
                    metric.MarkFailed();
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void MapQuotaForecastV2(WebApplication app)
    {
        // Reopening a tab must not queue behind session, ledger or graph reads.
        // Read only the current official windows, then match the small projection.
        app.MapGet("/api/v1/analytics/quota-preview", async (CancellationToken token) =>
        {
            var windows = await _repository.GetQuotaWindowsAsync(cancellationToken: token);
            var lead = QuotaAssessmentPolicy.Assess(windows, null, null,
                ProvenanceGrade.StaleOrUnknown, DateTimeOffset.UtcNow).Lead;
            return Results.Ok(new { lead, preview = LatestCapacity(lead) });
        });
        app.MapGet("/api/v1/analytics/quota-forecast",
            async Task<IResult> (HttpContext context, string? provider, string? account, CancellationToken token) =>
            {
                if (string.Equals(provider, "claude", StringComparison.OrdinalIgnoreCase))
                    return await ClaudeQuotaForecastAsync(account, token);
                if (!string.Equals(provider, "codex", StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { error = "Specify provider=codex or provider=claude." });
                var speculative = context.Request.Headers["X-TokenScope-Prewarm"] == "1";
                return Results.Ok(await GetQuotaForecastAsync(token, speculative));
            });
    }

    // A preview is not a cache hit on the full endpoint. Never wait behind a
    // ledger scan or use a previous account's snapshot to fill the new one.
    private CapacityPreview? LatestCapacity(QuotaWindowStatus? lead)
    {
        var display = Volatile.Read(ref _lastDisplay);
        return display is null ? null : MatchCapacityPreview(display, lead, DateTimeOffset.UtcNow);
    }

    internal static CapacityPreview? MatchCapacityPreview(
        QuotaForecastV2 snapshot, QuotaWindowStatus? lead, DateTimeOffset now) =>
        MatchCapacityPreview(DisplaySeed.From(snapshot), lead, now);

    private static CapacityPreview? MatchCapacityPreview(
        DisplaySeed snapshot, QuotaWindowStatus? lead, DateTimeOffset now)
    {
        var w = snapshot.Window;
        if (lead is not { IsStale: false, IsLastGood: false, HasConflict: false }) return null;
        var peer = lead.AccountKey is null ? lead.VerifiedPeer : null;
        if ((lead.AccountKey ?? peer?.Account) is not { } account ||
            (peer is { } witness && (witness.At > now || witness.At > lead.ObservedAt ||
                now - witness.At >= QuotaForecastV2Service.ReadingLifetime || w.ResetsAt != lead.ResetsAt)) ||
            snapshot.Capacity is not { Version: 1 } capacity ||
            w is not { AccountKeySource: "codex_account_id", LimitId: "codex", HasConflict: false,
                WindowKey: not null, Freshness.State: "fresh", Phase: "active" or "credits" or "exhausted" } ||
            w.AccountKey != account || w.Plan != lead.PlanType ||
            w.WindowName != lead.WindowName || w.WindowMinutes != lead.WindowMinutes ||
            w.UsedPercent != lead.UsedPercent || w.RemainingPercent is null ||
            w.ResetsAt is not { } reset || lead.ResetsAt is not { } liveReset || reset <= now || liveReset <= now ||
            (reset != liveReset && (lead.AccountKey is null ||
                lead.Source is not (QuotaSources.CodexLocalJsonl or QuotaSources.CodexAppServerV2) ||
                lead.ObservedAt > now || now - lead.ObservedAt >= QuotaForecastV2Service.ReadingLifetime ||
                liveReset.Ticks % TimeSpan.TicksPerSecond != 0 ||
                !snapshot.RawResetSeconds.Contains(liveReset.ToUnixTimeSeconds()))) ||
            w.ObservedAt is not { } observed || now < snapshot.GeneratedAt ||
            observed > snapshot.GeneratedAt || now - observed >= QuotaForecastV2Service.ReadingLifetime ||
            !capacity.Models.Any(m => m.HistoryMix is not null || m.Metered is not null)) return null;

        return new(snapshot.GeneratedAt, w, capacity, peer?.At)
        {
            MatchedResetAt = reset == liveReset ? null : liveReset
        };
    }

    private QuotaForecastV2? FindForecast(long requiredRevision)
    {
        var entry = Volatile.Read(ref _cachedQuotaV2);
        if (entry?.Value.Capacity is not { Version: 1 } || entry.InputRevision < requiredRevision
            || entry.Generation != Interlocked.Read(ref _usageCapacityInvalidationGeneration))
            return null;
        var cached = entry.Value;
        var now = DateTimeOffset.UtcNow;
        return now >= cached.GeneratedAt && now < cached.GeneratedAt.AddSeconds(60)
            && !cached.Windows.Any(w => cached.GeneratedAt < w.ResetsAt && now >= w.ResetsAt ||
                w.Freshness.State == "fresh" && now > w.ObservedAt + QuotaForecastV2Service.ReadingLifetime)
            ? cached : null;
    }

    private async Task<QuotaForecastV2> GetQuotaForecastAsync(CancellationToken token, bool speculative = false)
    {
        // Concurrent callers already waiting for the same input can share one
        // result. A caller arriving after a commit must see at least that revision.
        // A speculative read has nobody looking at it yet: it takes the current
        // minute's forecast or the one being computed, and starts one only if there is neither.
        await _repository.StartupReadAhead.WaitAsync(token);
        var requested = speculative ? long.MinValue : _repository.ForecastInputRevision;
        if (FindForecast(requested) is { } ready) return ready;
        return await _forecastReads.JoinAsync(
            covers: taken => taken.InputRevision >= requested
                && taken.Generation == Interlocked.Read(ref _usageCapacityInvalidationGeneration),
            // Tag before opening the read snapshot, never after computation:
            // commits during the scan must not make old values look current.
            stamp: () => new ForecastStamp(
                _repository.ForecastInputRevision,
                Interlocked.Read(ref _usageCapacityInvalidationGeneration)),
            read: ComputeForecastAsync,
            lifetime: _sharedReadLifetime,
            caller: token);
    }

    private async Task<QuotaForecastV2> ComputeForecastAsync(ForecastStamp taken, CancellationToken token)
    {
        // The read this one waited behind may already include the current input.
        if (FindForecast(taken.InputRevision) is { } cached) return cached;
        var now = DateTimeOffset.UtcNow;
        var service = _liveForecast ??= new QuotaForecastV2Service(_repository);
        var (snapshot, fit) = await _runtimeMetrics.MeasureAsync("dashboard.query.quota_forecast_v2",
            () => service.GetSnapshotWithHeroAsync(now, token));
        lock (_quotaPublication)
        {
            if (taken.Generation == Interlocked.Read(ref _usageCapacityInvalidationGeneration))
            {
                Volatile.Write(ref _cachedQuotaV2, new ForecastCacheEntry(snapshot, taken.InputRevision, taken.Generation));
                Volatile.Write(ref _lastDisplay, DisplaySeed.From(snapshot) with { Fit = fit });
            }
            else
            {
                // Discarded unseen, seed included. The next minute starts over, as it always did.
                Interlocked.Exchange(ref _releasedForecastRevision, -1);
            }
        }
        return snapshot;
    }
}
