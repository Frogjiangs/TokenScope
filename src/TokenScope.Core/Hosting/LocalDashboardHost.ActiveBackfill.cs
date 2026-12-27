using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.History;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private readonly object _activePublication = new();
    private sealed record ActiveEnvelope(int SchemaVersion, string BootId, long ScopeEpoch,
        long SnapshotSeq, InputRevisions InputRevisions, DateTimeOffset AsOf, DateTimeOffset? ValidUntil,
        string Coverage, string RefreshState, bool RefreshPending, string[] Reasons,
        DateTimeOffset? ManifestAt, bool LaneEnabled, ActiveHistoryTrack Token, ActiveHistoryTrack Quota);

    private ActiveEnvelope? _activeEnvelope;
    private bool _activeRefreshQueued;

    private void MapActiveBackfillEndpoints(WebApplication app)
    {
        app.MapGet("/api/v1/backfill/active", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.QueryString.HasValue)
                return Results.BadRequest(new { error = "invalid_query" });
            return ReadActiveEnvelope() is { } envelope
                ? Results.Ok(envelope)
                : Results.Json(new { error = "overflow" }, statusCode: 500);
        });
    }

    private ActiveEnvelope? ReadActiveEnvelope()
    {
        const long max = 9_007_199_254_740_991;
        lock (_activePublication)
        {
            while (true)
            {
                var captured = _snapshotRevisions.Capture();
                var revisions = captured.InputRevisions;
                if (captured.ScopeEpoch > max || revisions.Codex > max || revisions.Claude > max
                    || revisions.T3 > max || revisions.Ag > max || revisions.Backfill > max) return null;
                var enabled = _settings.Current.HistoryBackfillEnabled;
                var manifest = _repository.ActiveManifest;
                if (manifest.ScopeEpoch != captured.ScopeEpoch) manifest = ActiveHistoryManifest.Empty;
                var scheduler = _getHistoryBackfillSchedulerStatus?.Invoke();
                var running = enabled && scheduler?.State == "running";
                var failed = enabled && scheduler?.State == "failed";
                var cold = enabled && manifest.ManifestAt is null && !failed;
                var now = DateTimeOffset.UtcNow;
                ActiveHistoryTrack Track(ActiveHistoryTrack track)
                {
                    if (!enabled) return track with { State = "disabled", Reason = null, NextAttemptAt = null };
                    if (running && track.FileCount.HasValue) return track with { State = "running", Reason = null };
                    if (track.State != "complete" && scheduler?.NextAttemptAt is { } next)
                        return track with { NextAttemptAt = next };
                    return track;
                }
                var token = Track(manifest.Token);
                var quota = Track(manifest.Quota);
                var coverage = manifest.ManifestAt is null || manifest.Overflow ? "unavailable"
                    : manifest.PendingBaseline || token.State != "complete" || quota.State != "complete"
                        ? "partial" : "complete";
                if (_activeEnvelope is { } cache && cache.BootId == captured.BootId
                    && cache.ScopeEpoch == captured.ScopeEpoch && cache.InputRevisions == revisions
                    && cache.LaneEnabled == enabled && cache.ManifestAt == manifest.ManifestAt
                    && cache.Token == token && cache.Quota == quota
                    && (cache.RefreshState == "failed") == failed
                    && cache.RefreshPending == (cold || running))
                {
                    if (_snapshotRevisions.Capture().ScopeEpoch == captured.ScopeEpoch) return cache;
                    continue;
                }

                var reasons = new[] { token.Reason, quota.Reason,
                    manifest.PendingBaseline ? "pending_baseline_promotion" : null,
                    manifest.Overflow ? "overflow" : null }
                    .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                var followUp = false;
                if (!_snapshotRevisions.TryPublish("/api/v1/backfill/active", captured, (seq, ahead) =>
                {
                    var pending = ahead || cold || running;
                    _activeEnvelope = seq > max ? null : new(2, captured.BootId, captured.ScopeEpoch,
                        seq, revisions, now, null, coverage, failed ? "failed" : pending ? "refreshing" : "ready",
                        pending, reasons, manifest.ManifestAt, enabled, token, quota);
                    followUp = ahead;
                })) continue;
                if (followUp && !_activeRefreshQueued)
                {
                    _activeRefreshQueued = true;
                    _ = Task.Run(() =>
                    {
                        lock (_activePublication)
                        {
                            _activeRefreshQueued = false;
                            ReadActiveEnvelope();
                        }
                    });
                }
                if (_snapshotRevisions.Capture().ScopeEpoch == captured.ScopeEpoch) return _activeEnvelope;
            }
        }
    }
}
