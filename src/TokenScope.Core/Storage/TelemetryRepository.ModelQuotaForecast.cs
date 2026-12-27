using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Reads the evidence for the per-model quota forecast: official quota
    /// samples of the leading window (one row per minute and reset target),
    /// exact token deltas per model in fixed buckets, and the buckets that
    /// contain source gaps (baseline rows), which the fit must skip.
    /// </summary>
    public async Task<ModelQuotaForecastInputs> GetModelQuotaForecastInputsAsync(
        DateTimeOffset since,
        DateTimeOffset until,
        int bucketSeconds,
        CancellationToken cancellationToken = default)
    {
        bucketSeconds = Math.Clamp(bucketSeconds, 60, 3600);
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        var sinceText = since.UtcDateTime.ToString("O");
        var untilText = until.UtcDateTime.ToString("O");

        string? windowName = null;
        string? accountScope = null;
        string? planType = null;
        int? windowMinutes = null;
        await using (var leadCommand = connection.CreateCommand())
        {
            leadCommand.CommandText = """
                WITH latest_account AS (
                    SELECT account_scope_hash
                    FROM admitted_quota_samples_v12
                    WHERE provider='codex' AND quality_epoch=$quality_epoch
                      AND provenance='OfficialLive' AND source=$official_source
                      AND account_scope_hash IS NOT NULL AND series_key IS NOT NULL
                      AND observed_at >= $since AND observed_at < $until
                    ORDER BY observed_at DESC, event_key DESC LIMIT 1
                )
                SELECT window_name, account_scope_hash, plan_type, window_minutes
                FROM admitted_quota_samples_v12
                WHERE provider='codex' AND quality_epoch=$quality_epoch
                  AND provenance='OfficialLive' AND source=$official_source
                  AND account_scope_hash=(SELECT account_scope_hash FROM latest_account)
                  AND series_key IS NOT NULL
                  AND observed_at >= $since AND observed_at < $until
                ORDER BY CASE lower(trim(window_name))
                    WHEN 'primary' THEN 0 WHEN 'secondary' THEN 1 ELSE 2 END,
                    observed_at DESC, event_key DESC LIMIT 1;
                """;
            AddParameter(leadCommand, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(leadCommand, "$official_source", QuotaSources.CodexAppServerV2);
            AddParameter(leadCommand, "$since", sinceText);
            AddParameter(leadCommand, "$until", untilText);
            await using var reader = await leadCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                windowName = reader.GetString(0);
                accountScope = reader.GetString(1);
                planType = reader.IsDBNull(2) ? null : reader.GetString(2).Trim().ToLowerInvariant();
                windowMinutes = reader.IsDBNull(3) ? null : reader.GetInt32(3);
            }
        }

        var quota = new List<QuotaRunwayObservation>();
        if (windowName is not null && accountScope is not null)
        {
            await using var quotaCommand = connection.CreateCommand();
            quotaCommand.CommandText = """
                WITH minutes AS (
                    SELECT observed_at, used_percent, window_minutes, resets_at,
                           plan_type, source, fetched_at, series_key,
                           MAX(break_before) OVER (
                               PARTITION BY series_key, strftime('%Y-%m-%dT%H:%M', observed_at), resets_at) AS has_break,
                           ROW_NUMBER() OVER (
                               PARTITION BY series_key, strftime('%Y-%m-%dT%H:%M', observed_at), resets_at
                               ORDER BY COALESCE(fetched_at,observed_at) DESC,
                                        observed_at DESC, event_key DESC) AS minute_rank
                    FROM admitted_quota_samples_v12
                    WHERE provider='codex' AND quality_epoch=$quality_epoch
                      AND provenance='OfficialLive' AND source=$official_source
                      AND account_scope_hash=$account_scope AND series_key IS NOT NULL
                      AND lower(trim(plan_type)) IS $plan_type AND window_minutes IS $window_minutes
                      AND window_name=$window_name COLLATE NOCASE
                      AND observed_at >= $since AND observed_at < $until
                )
                SELECT observed_at, used_percent, window_minutes, resets_at, plan_type, source, fetched_at, series_key, has_break
                FROM minutes WHERE minute_rank=1 ORDER BY observed_at;
                """;
            AddParameter(quotaCommand, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(quotaCommand, "$official_source", QuotaSources.CodexAppServerV2);
            AddParameter(quotaCommand, "$account_scope", accountScope);
            AddParameter(quotaCommand, "$plan_type", planType);
            AddParameter(quotaCommand, "$window_minutes", windowMinutes);
            AddParameter(quotaCommand, "$window_name", windowName);
            AddParameter(quotaCommand, "$since", sinceText);
            AddParameter(quotaCommand, "$until", untilText);
            await using var reader = await quotaCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                quota.Add(new QuotaRunwayObservation(DateTimeOffset.Parse(reader.GetString(0)),
                    windowName, reader.GetDouble(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3)),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
                    reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6)), ProvenanceGrade.OfficialLive)
                {
                    SeriesKey = reader.GetString(7),
                    BreakBefore = reader.GetInt32(8) != 0
                });
        }

        var tokens = new List<ModelTokenBucket>();
        await using (var tokenCommand = connection.CreateCommand())
        {
            tokenCommand.CommandText =
                $"""
                SELECT
                    bucket_index,
                    model_key,
                    service_tier,
                    SUM(delta_input_tokens),
                    SUM(delta_cached_input_tokens),
                    SUM(delta_output_tokens),
                    SUM(delta_total_tokens),
                    SUM(subagent_tokens)
                FROM (
                    SELECT
                        CAST(strftime('%s', samples.observed_at) AS INTEGER)
                            / $bucket_seconds AS bucket_index,
                        COALESCE(samples.model, '') AS model_key,
                        COALESCE(samples.service_tier, '') AS service_tier,
                        samples.delta_input_tokens,
                        samples.delta_cached_input_tokens,
                        samples.delta_output_tokens,
                        samples.delta_total_tokens,
                        CASE WHEN samples.session_kind = 'subagent'
                            THEN samples.delta_total_tokens ELSE 0 END AS subagent_tokens
                    FROM ({BuildCodexUsageRowsSql("$since", "$until")}) AS samples)
                GROUP BY bucket_index, model_key, service_tier
                ORDER BY bucket_index;
                """;
            AddParameter(tokenCommand, "$bucket_seconds", bucketSeconds);
            AddParameter(tokenCommand, "$since", sinceText);
            AddParameter(tokenCommand, "$until", untilText);
            await using var reader =
                await tokenCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var serviceTier = reader.GetString(2);
                tokens.Add(
                    new ModelTokenBucket(
                        DateTimeOffset.FromUnixTimeSeconds(
                            reader.GetInt64(0) * bucketSeconds),
                        reader.GetString(1),
                        reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                        reader.IsDBNull(4) ? 0 : reader.GetInt64(4),
                        reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                        reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
                        serviceTier.Length == 0 ? null : serviceTier)
                    {
                        SubagentTokens = reader.IsDBNull(7) ? 0 : reader.GetInt64(7)
                    });
            }
        }

        var gaps = new List<DateTimeOffset>();
        await using (var gapCommand = connection.CreateCommand())
        {
            gapCommand.CommandText =
                $"""
                SELECT DISTINCT
                    CAST(strftime('%s', observed_at) AS INTEGER) / $bucket_seconds
                FROM token_samples
                WHERE provider = 'codex'
                  AND quality_epoch = $quality_epoch
                  AND is_baseline = 1
                  AND {BuildUnsupersededBaselineSql("token_samples")}
                  AND observed_at >= $since
                  AND observed_at < $until;
                """;
            AddParameter(gapCommand, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(gapCommand, "$bucket_seconds", bucketSeconds);
            AddParameter(gapCommand, "$since", sinceText);
            AddParameter(gapCommand, "$until", untilText);
            await using var reader =
                await gapCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                gaps.Add(
                    DateTimeOffset.FromUnixTimeSeconds(
                        reader.GetInt64(0) * bucketSeconds));
            }
        }

        return new ModelQuotaForecastInputs(quota, tokens, gaps, bucketSeconds);
    }
}
