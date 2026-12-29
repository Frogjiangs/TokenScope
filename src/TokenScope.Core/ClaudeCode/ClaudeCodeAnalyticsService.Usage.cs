namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeCodeAnalyticsService
{
    // GetMessagesAsync joins one effective decision to each unique message_key.
    // Keep the stored model ID (including a pinned version), not its price-card alias.
    private static ClaudeRollingUsage RollingUsage(
        DateTimeOffset generatedAt,
        int hours,
        string? account,
        ClaudeUsageRows recentMessages,
        ClaudeCodeCollectorStatus status)
    {
        var to = generatedAt.ToUniversalTime();
        var from = to.AddHours(-hours);
        var window = recentMessages.Between(from, to);
        var unassigned = window.Of(ClaudeDesktopAccounts.Unassigned).Exact();
        var groups = window.ByAccount().Where(group => account is null || group.Key == account)
            .Select(group => new ClaudeExactAccount(group.Key, group.Rows.Exact()!, ExactModels(group.Rows)))
            .OrderByDescending(group => group.Totals.TotalTokens)
            .ThenBy(group => group.AccountKey, StringComparer.Ordinal)
            .ToArray();
        var totals = groups.Length == 1 ? groups[0].Totals : account is null ? window.Exact() : null;
        var models = groups.Length == 1 ? groups[0].Models : account is null ? ExactModels(window) : [];

        var (state, detail) = account == UnavailableAccount
            ? ("unavailable", "无法唯一确定所选账户，请选择一个已识别的账户。")
            : status.TranscriptScanPending || status.LastScanAt is null
                ? ("partial", "原生转录还在扫描，只统计已入账的响应。")
            : !status.LogsRead
                ? ("partial", "部分原生来源未读完，只统计已入账的响应。")
            : IsNamedAccount(account) && unassigned is { Messages: > 0 }
                ? ("partial", $"另有 {unassigned.Messages} 条响应未归属，不计入本账户。")
            : totals is null
                ? ("empty", "此范围内没有记录到原生响应。")
                : ("observed", "按原生响应计数，含子代理。");

        return new ClaudeRollingUsage(generatedAt, from, to, account ?? "all", state, detail,
            totals, models, groups, unassigned);
    }

    private static ClaudeExactModel[] ExactModels(ClaudeUsageRows rows) =>
        rows.ExactByModel()
            .Select(group => new ClaudeExactModel(group.Model, ModelLabel(group.Model), group.Totals))
            .OrderByDescending(model => model.Totals.TotalTokens)
            .ThenBy(model => model.Model, StringComparer.Ordinal)
            .ToArray();
}
