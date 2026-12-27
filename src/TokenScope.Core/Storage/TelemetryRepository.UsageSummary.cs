using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static readonly (string Key, string Label)[] UsageSummaryPeriods =
    [
        ("today", "Today"),
        ("yesterday", "Yesterday"),
        ("7d", "7 days"),
        ("30d", "30 days"),
        ("lifetime", "Lifetime")
    ];

    public async Task<UsageSummarySnapshot> GetUsageSummaryAsync(
        DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default)
    {
        await StartupReadAhead.WaitAsync(cancellationToken);
        var now = generatedAt ?? DateTimeOffset.UtcNow;
        var (today, yesterday, sevenDays, thirtyDays) = GetUsageSummaryBoundaries(now);

        await using var connection = await OpenAsync(cancellationToken);
        var layers = await ReadUsageSummaryLayersAsync(
            connection,
            now,
            today,
            yesterday,
            sevenDays,
            thirtyDays,
            cancellationToken);
        return BuildUsageSummarySnapshot(
            now,
            today,
            yesterday,
            sevenDays,
            thirtyDays,
            layers.Exact,
            layers.Estimated);
    }

    private static (DateTimeOffset Today, DateTimeOffset Yesterday, DateTimeOffset SevenDays, DateTimeOffset ThirtyDays)
        GetUsageSummaryBoundaries(DateTimeOffset now)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
        var localToday = DateTime.SpecifyKind(
            localNow.Date,
            DateTimeKind.Unspecified);
        return (
            ToUtcOffset(localToday),
            ToUtcOffset(localToday.AddDays(-1)),
            ToUtcOffset(localToday.AddDays(-6)),
            ToUtcOffset(localToday.AddDays(-29)));
    }

    private static UsageSummarySnapshot BuildUsageSummarySnapshot(
        DateTimeOffset now,
        DateTimeOffset today,
        DateTimeOffset yesterday,
        DateTimeOffset sevenDays,
        DateTimeOffset thirtyDays,
        IReadOnlyDictionary<string, TokenUsage> exact,
        IReadOnlyDictionary<string, TokenUsage> estimated)
    {
        var layers = (Exact: exact, Estimated: estimated);
        var boundaries = new Dictionary<string, DateTimeOffset?>
        {
            ["today"] = today,
            ["yesterday"] = yesterday,
            ["7d"] = sevenDays,
            ["30d"] = thirtyDays,
            ["lifetime"] = null
        };
        var periodEnds = new Dictionary<string, DateTimeOffset>
        {
            ["today"] = now,
            ["yesterday"] = today,
            ["7d"] = now,
            ["30d"] = now,
            ["lifetime"] = now
        };
        var periods = UsageSummaryPeriods
            .Select(period => new UsagePeriodSummary(
                period.Key,
                period.Label,
                boundaries[period.Key],
                periodEnds[period.Key],
                layers.Exact.GetValueOrDefault(
                    period.Key,
                    TokenUsage.Empty),
                layers.Estimated.GetValueOrDefault(
                    period.Key,
                    TokenUsage.Empty)))
            .ToArray();

        return new UsageSummarySnapshot(
            now,
            TimeZoneInfo.Local.Id,
            AccountingHistoryReadModel.ContractId,
            periods);
    }

    private static async Task<(
        IReadOnlyDictionary<string, TokenUsage> Exact,
        IReadOnlyDictionary<string, TokenUsage> Estimated)>
        ReadUsageSummaryLayersAsync(
            SqliteConnection connection,
            DateTimeOffset now,
            DateTimeOffset today,
            DateTimeOffset yesterday,
            DateTimeOffset sevenDays,
            DateTimeOffset thirtyDays,
            CancellationToken cancellationToken)
    {
        var periodConditions = new[]
        {
            ("today", "observed_at >= $today"),
            (
                "yesterday",
                "observed_at >= $yesterday AND observed_at < $today"),
            ("7d", "observed_at >= $seven_days"),
            ("30d", "observed_at >= $thirty_days"),
            ("lifetime", "1 = 1")
        };
        var componentColumns = new[]
        {
            "input_tokens",
            "cached_input_tokens",
            "cache_write_input_tokens",
            "output_tokens",
            "reasoning_output_tokens",
            "total_tokens"
        };
        var aggregates = string.Join(
            ",\n                ",
            periodConditions.SelectMany(
                period => componentColumns.Select(
                    component =>
                        $"COALESCE(SUM(CASE WHEN {period.Item2} "
                        + $"THEN {component} ELSE 0 END), 0)")));
        var exactRows = BuildCodexUsageRowsSql(
            windowEndParameter: "$now");
        var estimatedEligibility =
            BuildLegacyUnknownTokenEligibilitySql("summary_samples");
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH classified AS (
                SELECT
                    observed_at, delta_input_tokens AS input_tokens,
                    delta_cached_input_tokens AS cached_input_tokens,
                    delta_cache_write_input_tokens AS cache_write_input_tokens,
                    delta_output_tokens AS output_tokens,
                    delta_reasoning_output_tokens AS reasoning_output_tokens,
                    delta_total_tokens AS total_tokens,
                    1 AS accounting_layer
                FROM ({exactRows})
                UNION ALL
                SELECT
                    observed_at,
                    COALESCE(delta_input_tokens, 0) AS input_tokens,
                    COALESCE(delta_cached_input_tokens, 0) AS cached_input_tokens,
                    COALESCE(delta_cache_write_input_tokens, 0)
                        AS cache_write_input_tokens,
                    COALESCE(delta_output_tokens, 0) AS output_tokens,
                    COALESCE(delta_reasoning_output_tokens, 0)
                        AS reasoning_output_tokens,
                    COALESCE(delta_total_tokens, 0) AS total_tokens,
                    2 AS accounting_layer
                FROM token_samples AS summary_samples
                WHERE summary_samples.provider = 'codex'
                  AND summary_samples.quality_epoch = $quality_epoch
                  AND summary_samples.observed_at < $now
                  AND {estimatedEligibility}
            )
            SELECT
                accounting_layer,
                {aggregates}
            FROM classified
            GROUP BY accounting_layer;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$now", now.UtcDateTime.ToString("O"));
        AddParameter(command, "$today", today.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$yesterday",
            yesterday.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$seven_days",
            sevenDays.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$thirty_days",
            thirtyDays.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$legacy_unknown",
            TokenAccountingContract.LegacyUnknownAuditProvenance);
        var exact = new Dictionary<string, TokenUsage>(StringComparer.Ordinal);
        var estimated =
            new Dictionary<string, TokenUsage>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var target = reader.GetInt32(0) == 1 ? exact : estimated;
            var column = 1;
            foreach (var period in periodConditions)
            {
                target[period.Item1] = new TokenUsage(
                    reader.GetInt64(column++),
                    reader.GetInt64(column++),
                    reader.GetInt64(column++),
                    reader.GetInt64(column++),
                    reader.GetInt64(column++),
                    reader.GetInt64(column++));
            }
        }

        return (exact, estimated);
    }

    private static DateTimeOffset ToUtcOffset(DateTime localTime)
    {
        var unspecified = DateTime.SpecifyKind(
            localTime,
            DateTimeKind.Unspecified);
        for (var attempt = 0;
             attempt < 180 && TimeZoneInfo.Local.IsInvalidTime(unspecified);
             attempt++)
        {
            unspecified = unspecified.AddMinutes(1);
        }

        if (TimeZoneInfo.Local.IsInvalidTime(unspecified))
        {
            throw new InvalidOperationException(
                $"The local calendar boundary '{localTime:O}' could not be resolved.");
        }

        if (TimeZoneInfo.Local.IsAmbiguousTime(unspecified))
        {
            var earlierUtcOffset = TimeZoneInfo.Local
                .GetAmbiguousTimeOffsets(unspecified)
                .Max();
            return new DateTimeOffset(
                    unspecified,
                    earlierUtcOffset)
                .ToUniversalTime();
        }

        return new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(
                unspecified,
                TimeZoneInfo.Local),
            TimeSpan.Zero);
    }
}
