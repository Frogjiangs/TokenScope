using System.Globalization;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Hosting;

internal static class TokenAnalyticsApiQueryParser
{
    public static TokenFlowQuery ParseFlow(
        IQueryCollection query,
        DateTimeOffset? now = null)
    {
        var generatedAt = now ?? DateTimeOffset.UtcNow;
        var end = ParseTimestamp(query["to"], generatedAt);
        var lastSeconds = ParseInt(
            query["lastSeconds"],
            60 * 60,
            1,
            TelemetryRepository.MaximumAdvancedTokenFlowWindowDays * 24 * 60 * 60);
        var start = ParseTimestamp(
            query["from"],
            end.AddSeconds(-lastSeconds));
        return new TokenFlowQuery(
            start,
            end,
            ParseInt(query["bucketSeconds"], 5, 1, 24 * 60 * 60),
            ParseBool(query["fill"], true),
            ParseText(query["groupBy"]) ?? "none",
            ParseInt(
                query["seriesLimit"],
                12,
                1,
                TelemetryRepository.MaximumAdvancedTokenFlowSeries),
            ParseInt(
                query["pointLimit"],
                600,
                2,
                TelemetryRepository.MaximumAdvancedTokenFlowPointsPerSeries),
            ParseFilter(query));
    }

    public static UsageReportQuery ParseReport(
        IQueryCollection query,
        DateTimeOffset? now = null)
    {
        var generatedAt = now ?? DateTimeOffset.UtcNow;
        var end = ParseTimestamp(query["to"], generatedAt);
        var start = ParseTimestamp(query["from"], end.AddDays(-30));
        var zone = ParseText(query["tz"]);
        return new UsageReportQuery(
            start,
            end,
            ParseText(query["period"]) ?? "day",
            ParseText(query["groupBy"]) ?? "none",
            ParseInt(
                query["dimensionLimit"],
                50,
                1,
                TelemetryRepository.MaximumUsageReportDimensions),
            ParseInt(
                query["rowLimit"],
                TelemetryRepository.MaximumUsageReportRows,
                1,
                TelemetryRepository.MaximumUsageReportRows),
            ParseFilter(query),
            zone is null ? ParseInt(query["tzOffsetMinutes"], 0, -14 * 60, 14 * 60) : 0,
            zone);
    }

    public static TokenAnalyticsFilter ParseFilter(IQueryCollection query)
    {
        return new TokenAnalyticsFilter(
            ParseText(query["sessionId"]),
            ParseText(query["projectId"]),
            ParseText(query["model"]),
            ParseText(query["tool"]),
            ParseText(query["agent"]));
    }

    public static string ParseFormat(IQueryCollection query)
    {
        return string.Equals(
            ParseText(query["format"]),
            "csv",
            StringComparison.OrdinalIgnoreCase)
            ? "csv"
            : "json";
    }

    private static DateTimeOffset ParseTimestamp(
        string? value,
        DateTimeOffset fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        if (!DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
                    | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new ArgumentException(
                $"Invalid ISO-8601 timestamp: {value}",
                nameof(value));
        }

        return parsed;
    }

    private static int ParseInt(
        string? value,
        int fallback,
        int minimum,
        int maximum)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        if (!int.TryParse(
                value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed))
        {
            throw new ArgumentException(
                $"Invalid integer query value: {value}",
                nameof(value));
        }

        return Math.Clamp(parsed, minimum, maximum);
    }

    private static bool ParseBool(string? value, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        if (!bool.TryParse(value, out var parsed))
        {
            throw new ArgumentException(
                $"Invalid Boolean query value: {value}",
                nameof(value));
        }

        return parsed;
    }

    private static string? ParseText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        const int maximumLength = 256;
        var trimmed = value.Trim();
        return trimmed.Length <= maximumLength
            ? trimmed
            : trimmed[..maximumLength];
    }
}
