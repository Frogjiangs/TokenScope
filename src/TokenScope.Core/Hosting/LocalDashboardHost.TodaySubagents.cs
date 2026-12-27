using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private void MapTodaySubagentEndpoints(WebApplication app)
    {
        app.MapGet("/api/v1/usage/today-subagents",
            async Task<IResult> (DateTimeOffset? asOf, CancellationToken token) =>
            {
                var now = DateTimeOffset.UtcNow;
                var to = (asOf ?? now).ToUniversalTime();
                if (to > now) return Results.BadRequest(new { error = "截止时间不能晚于当前时间" });
                if (to.LocalDateTime.Date != now.LocalDateTime.Date)
                    return Results.Conflict(new { error = "已跨本地日，请重新读取今日用量" });

                var showTitles = _settings.Current.SessionTitleDisplayMode != "stable";
                var detail = await _repository.GetTodaySubagentUsageAsync(to, showTitles, token);
                return Results.Ok(detail);
            });
    }
}
