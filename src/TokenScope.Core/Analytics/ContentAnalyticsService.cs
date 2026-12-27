using System.Text.RegularExpressions;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Analytics;

public sealed partial class ContentAnalyticsService
{
    public const int DefaultWindowHours = 24 * 30;
    public const int MaximumWindowHours = 24 * 90;
    public const int MaximumDimensionLimit = 50;
    public const int MaximumSessionLimit = 100;
    public const int MaximumKeywordCount = 8;
    public const int MaximumKeywordLength = 64;

    private readonly TelemetryRepository _repository;
    private readonly SettingsStore _settings;

    public ContentAnalyticsService(TelemetryRepository repository, SettingsStore settings)
    {
        _repository = repository;
        _settings = settings;
    }

    public async Task<ContentAnalyticsSnapshot> GetSnapshotAsync(
        int? hours = null,
        int? dimensionLimit = null,
        int? sessionLimit = null,
        string? keywords = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedHours = Math.Clamp(hours ?? DefaultWindowHours, 1, MaximumWindowHours);
        if (!_settings.Current.CaptureMessageContent)
        {
            return DisabledSnapshot(normalizedHours);
        }

        var normalizedDimensionLimit = Math.Clamp(dimensionLimit ?? 12, 1, MaximumDimensionLimit);
        var normalizedSessionLimit = Math.Clamp(sessionLimit ?? 24, 1, MaximumSessionLimit);
        var since = DateTimeOffset.UtcNow.AddHours(-normalizedHours);
        var data = await _repository.GetContentAnalyticsAsync(
            since,
            normalizedDimensionLimit,
            normalizedSessionLimit,
            cancellationToken);
        var normalizedKeywords = NormalizeKeywords(keywords);
        KeywordSearchSummary? search = null;
        if (normalizedKeywords.Count > 0)
        {
            var searchData = await _repository.GetKeywordSearchSummaryAsync(
                BuildFtsQuery(normalizedKeywords),
                since,
                normalizedDimensionLimit,
                cancellationToken);
            search = new KeywordSearchSummary(
                normalizedKeywords,
                searchData.MessageCount,
                searchData.SessionCount,
                searchData.ProjectCount,
                searchData.FirstObservedAt,
                searchData.LastObservedAt,
                searchData.Roles)
            {
                SearchMode = searchData.SearchMode,
                SearchNotice = searchData.SearchNotice
            };
        }

        var hasMessages = data.Totals.MessageCount > 0;
        return new ContentAnalyticsSnapshot(
            DateTimeOffset.UtcNow,
            true,
            hasMessages ? "available" : "empty",
            hasMessages
                ? "分析仅返回本地聚合计数；消息正文不会包含在此响应或写入日志。"
                : "内容采集已开启，但选定时间范围内没有已索引消息。",
            normalizedHours,
            data.Totals.MessageCount,
            data.Totals.SessionCount,
            data.Totals.CharacterCount,
            data.Totals.FirstObservedAt,
            data.Totals.LastObservedAt,
            data.Projects,
            data.Models,
            data.Roles,
            data.Sessions,
            search);
    }

    public async Task<ContentAnalyticsSessionsSnapshot> GetSessionSummariesAsync(
        int? hours = null,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedHours = Math.Clamp(hours ?? DefaultWindowHours, 1, MaximumWindowHours);
        if (!_settings.Current.CaptureMessageContent)
        {
            return new ContentAnalyticsSessionsSnapshot(
                DateTimeOffset.UtcNow,
                false,
                "disabled",
                "内容采集已关闭；本次查询未读取或返回任何已存储消息正文。",
                normalizedHours,
                Array.Empty<SessionContentSummary>());
        }

        var normalizedLimit = Math.Clamp(limit ?? 24, 1, MaximumSessionLimit);
        var sessions = await _repository.GetSessionContentSummariesAsync(
            DateTimeOffset.UtcNow.AddHours(-normalizedHours),
            normalizedLimit,
            cancellationToken);
        return new ContentAnalyticsSessionsSnapshot(
            DateTimeOffset.UtcNow,
            true,
            sessions.Count > 0 ? "available" : "empty",
            sessions.Count > 0
                ? "结果仅包含会话级聚合，不包含消息正文或片段。"
                : "内容采集已开启，但选定时间范围内没有已索引消息。",
            normalizedHours,
            sessions);
    }

    public static IReadOnlyList<string> NormalizeKeywords(string? keywords)
    {
        if (string.IsNullOrWhiteSpace(keywords))
        {
            return Array.Empty<string>();
        }

        return KeywordSeparator()
            .Split(keywords)
            .Select(keyword => UnsupportedKeywordCharacters().Replace(keyword, " "))
            .Select(keyword => RepeatedWhitespace().Replace(keyword, " ").Trim())
            .Where(keyword => keyword.Length > 0)
            .Select(keyword => keyword.Length <= MaximumKeywordLength
                ? keyword
                : keyword[..MaximumKeywordLength].Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaximumKeywordCount)
            .ToArray();
    }

    private static ContentAnalyticsSnapshot DisabledSnapshot(int hours)
    {
        return new ContentAnalyticsSnapshot(
            DateTimeOffset.UtcNow,
            false,
            "disabled",
            "内容采集已关闭；本次查询未读取或返回任何已存储消息正文。",
            hours,
            0,
            0,
            0,
            null,
            null,
            Array.Empty<MessageDimensionSummary>(),
            Array.Empty<MessageDimensionSummary>(),
            Array.Empty<MessageDimensionSummary>(),
            Array.Empty<SessionContentSummary>(),
            null);
    }

    private static string BuildFtsQuery(IEnumerable<string> keywords)
    {
        return string.Join(" OR ", keywords.Select(keyword => $"\"{keyword}\""));
    }

    [GeneratedRegex(@"[,;\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex KeywordSeparator();

    [GeneratedRegex(@"[^\p{L}\p{N}_\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsupportedKeywordCharacters();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedWhitespace();
}
