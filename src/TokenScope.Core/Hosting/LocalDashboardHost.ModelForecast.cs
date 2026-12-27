using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Analytics;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private void MapModelForecastEndpoints(WebApplication app)
    {
        app.MapGet("/api/v1/analytics/model-forecast", async (CancellationToken token) =>
            Results.Ok(QuotaCompatibility.ModelForecast(await GetQuotaForecastAsync(token))));
    }
}
