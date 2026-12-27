using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    /// <summary>
    /// Progress of the Codex rate-limit observation scan (backfill + follow) and
    /// the observation table summary (contract codex-rate-limit-observations v0.2).
    /// Protected by the same token middleware as every /api/v1 route.
    /// </summary>
    private void MapRateLimitObservationEndpoints(WebApplication app)
    {
        app.MapGet(
            "/api/v1/codex/rate-limit-observations/status",
            async (CancellationToken token) =>
            {
                var collector = _collector.RateLimitObservations;
                var table = await _repository.GetCodexRateLimitObservationStatsAsync(token);
                return Results.Ok(new
                {
                    collector = collector?.GetStatus(),
                    collectorState = collector is null ? "disabled_by_options" : "attached",
                    table
                });
            });
    }
}
