using Microsoft.AspNetCore.Http;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private async Task<IResult> ClaudeQuotaForecastAsync(string? account, CancellationToken token)
    {
        if (_claudeQuotaSignals is not { } signals)
            return Results.Ok(new ClaudeUnavailable("observations_missing", "Claude 原生额度来源尚未接入。"));
        using var metric = _runtimeMetrics.Measure("dashboard.query.claude_quota_forecast");
        try
        {
            return Results.Ok(await ClaudeQuotaSignalStore.ReadCapacityAsync(signals, account, token));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            metric.MarkFailed();
            return Results.Json(new ClaudeUnavailable("observations_missing", "本次无法核对 Claude 额度证据，请重试。"),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
