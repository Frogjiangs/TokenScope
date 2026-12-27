using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Configuration;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private T3CodeAnalyticsService _t3CodeAnalytics = new();
    private FixtureSources? _fixtureSources;

    /// <summary>Sets fixture paths before the Codex and Claude ledgers are attached.</summary>
    public void AttachFixtureSources(FixtureSources fixture)
    {
        _fixtureSources = fixture;
        _t3CodeAnalytics = new T3CodeAnalyticsService(fixture: fixture);
    }

    private void MapT3CodeEndpoints(WebApplication app)
    {
        _t3CodeAnalytics.Metrics = _runtimeMetrics;
        app.MapGet("/api/v1/t3/antigravity/limits", async (CancellationToken token) =>
            Results.Ok(await _t3CodeAnalytics.GetAntigravityLimitsAsync(token)));

        app.MapGet("/api/v1/t3/overview",
            async Task<IResult> (string? range, string? tz, string? supplier, CancellationToken token) =>
            {
                if (!T3CodeAnalyticsService.IsSupportedRange(range))
                    return Results.BadRequest(new { error = "请选择 24h、48h、7d、30d 或 all 范围。" });
                if (!T3CodeAnalyticsService.IsSupportedSupplier(supplier))
                    return Results.BadRequest(new { error = "请选择 OpenAI、Anthropic、Google、其他或全部。" });
                try
                {
                    return Results.Ok(await _t3CodeAnalytics.GetOverviewAsync(range, token, tz, supplier));
                }
                catch (ArgumentException e) when (e.ParamName == "tz")
                {
                    return Results.BadRequest(new { error = e.Message });
                }
            });
    }
}
