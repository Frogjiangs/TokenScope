using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public const string QuotaRetentionPolicyVersion =
        "quota-retention-preview-v1";

    /// <summary>
    /// Returns a non-destructive proof of the quota rows protected by the
    /// current policy. No purge is implemented here: app-server observations
    /// are bounded at ingestion to a UTC-minute identity, JSONL observations
    /// remain raw audit evidence, and every provider row is retained
    /// until a post-G7/G8 copy rehearsal proves an aggregation policy.
    /// </summary>
    public async Task<QuotaRetentionPreview> PreviewQuotaRetentionAsync(
        string provider = "codex",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var generatedAt = DateTimeOffset.UtcNow;
        var runwaySince = generatedAt.AddHours(-24);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH all_rows AS (
                SELECT
                    event_key,
                    window_name,
                    source,
                    resets_at,
                    observed_at,
                    COALESCE(fetched_at, observed_at) AS effective_at,
                    quality_epoch
                FROM quota_samples
                WHERE provider = $provider
            ),
            current_rows AS (
                SELECT
                    event_key,
                    window_name,
                    source,
                    resets_at,
                    observed_at,
                    effective_at,
                    ROW_NUMBER() OVER (
                        PARTITION BY LOWER(window_name), LOWER(source)
                        ORDER BY
                            effective_at DESC,
                            observed_at DESC,
                            event_key DESC
                    ) AS latest_rank
                FROM all_rows
                WHERE quality_epoch = $quality_epoch
            ),
            aggregate_all AS (
                SELECT
                    COUNT(*) AS total_rows,
                    COALESCE(SUM(
                        CASE
                            WHEN resets_at IS NOT NULL AND resets_at > $now
                                THEN 1
                            ELSE 0
                        END), 0) AS unfinished_reset_rows,
                    COALESCE(SUM(
                        CASE WHEN LOWER(source) = LOWER($app_server) THEN 1 ELSE 0 END), 0)
                        AS app_server_rows,
                    COALESCE(SUM(
                        CASE WHEN LOWER(source) = LOWER($jsonl) THEN 1 ELSE 0 END), 0)
                        AS jsonl_rows
                FROM all_rows
            ),
            aggregate_current AS (
                SELECT
                    COALESCE(SUM(CASE WHEN latest_rank = 1 THEN 1 ELSE 0 END), 0)
                        AS latest_rows,
                    COALESCE(SUM(
                        CASE WHEN effective_at >= $runway_since THEN 1 ELSE 0 END), 0)
                        AS runway_rows
                FROM current_rows
            )
            SELECT
                aggregate_all.total_rows,
                aggregate_current.latest_rows,
                aggregate_all.unfinished_reset_rows,
                aggregate_current.runway_rows,
                aggregate_all.total_rows,
                aggregate_all.app_server_rows,
                aggregate_all.jsonl_rows
            FROM aggregate_all
            CROSS JOIN aggregate_current;
            """;
        AddParameter(command, "$provider", provider.Trim());
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$now", generatedAt.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$runway_since",
            runwaySince.UtcDateTime.ToString("O"));
        AddParameter(command, "$app_server", QuotaSources.CodexAppServerV2);
        AddParameter(command, "$jsonl", QuotaSources.CodexLocalJsonl);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Quota retention preview did not return an aggregate row.");
        }

        var totalRows = reader.GetInt64(0);
        return new QuotaRetentionPreview(
            QuotaRetentionPolicyVersion,
            generatedAt,
            provider.Trim(),
            totalRows,
            totalRows,
            EligibleDeleteRows: 0,
            LatestWindowSourceRows: reader.GetInt64(1),
            UnfinishedResetCycleRows: reader.GetInt64(2),
            RunwayInputRows: reader.GetInt64(3),
            AuditEvidenceRows: reader.GetInt64(4),
            MinuteBucketedAppServerRows: reader.GetInt64(5),
            RawJsonlRows: reader.GetInt64(6),
            DestructiveActionExecuted: false,
            BackupRequiredBeforePurge: true,
            Strategy:
                "Keep every raw quota row for this provider. Lead-source and Runway inputs use only the current quality epoch; app-server polling is idempotent per UTC minute, and JSONL remains raw audit evidence. No hourly compaction or purge is allowed before a verified post-G7/G8 copy rehearsal and backup.");
    }
}
