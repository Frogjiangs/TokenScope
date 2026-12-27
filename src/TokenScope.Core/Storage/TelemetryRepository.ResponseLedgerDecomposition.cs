using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

/// <summary>
/// Per-bucket decomposition of the legacy ledger (token_samples, generation 1)
/// against the per-response ledger and the single effective view
/// (generation 2). Every bucket satisfies
/// effective − legacy = Σ additions + value differences − Σ subtractions,
/// and the residual of that identity is reported, so a switch of totals can
/// be explained item by item (D-01 gate, "口径更新说明").
/// Each generation keeps its own timestamp. Pairing explains an amount,
/// not which side of local midnight the original counter was observed on.
/// </summary>
public sealed partial class TelemetryRepository
{
    public async Task<CodexUsageDecompositionSnapshot> GetCodexUsageDecompositionAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);
        return await ReadCodexUsageDecompositionAsync(connection, transaction, from, to, timeZone, cancellationToken);
    }

    private static async Task<CodexUsageDecompositionSnapshot> ReadCodexUsageDecompositionAsync(
        SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset from, DateTimeOffset to,
        TimeZoneInfo timeZone, CancellationToken cancellationToken)
    {
        var buckets = new Dictionary<(string Day, string? Model, string? Tier), CodexUsageDecompositionBucket>();
        CodexUsageDecompositionBucket Bucket(DateTimeOffset at, string? model, string? tier)
        {
            var key = (TimeZoneInfo.ConvertTime(at, timeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), model, tier);
            if (!buckets.TryGetValue(key, out var bucket))
            {
                buckets[key] = bucket = new CodexUsageDecompositionBucket { Day = key.Item1, Model = model, ServiceTier = tier };
            }

            return bucket;
        }

        var consumedLegacy = new HashSet<long>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"""
                SELECT
                    usage.observed_at,
                    usage.model,
                    usage.service_tier,
                    usage.total_tokens,
                    usage.is_compaction,
                    usage.session_kind,
                    pair.token_count_observed_at,
                    matched.rowid,
                    matched.delta_total_tokens,
                    COALESCE(usage.model, {BuildLegacySampleModelSql("matched")}) AS counter_model
                FROM ({BuildCodexResponseUsageSql()}) AS usage
                LEFT JOIN codex_response_token_pairs AS pair
                    ON pair.issuer = usage.issuer AND pair.response_id = usage.response_id
                   AND pair.session_id = usage.session_id
                LEFT JOIN token_samples AS matched ON matched.rowid = (
                SELECT legacy.rowid FROM token_samples AS legacy
                 WHERE legacy.provider = 'codex'
                   AND legacy.quality_epoch = {CurrentQualityEpoch}
                   AND legacy.session_id = pair.session_id
                   AND legacy.observed_at = pair.token_count_observed_at
                   AND {BuildCanonicalExactTokenEligibilitySql("legacy")}
                 ORDER BY legacy.event_key LIMIT 1)
                WHERE (usage.observed_at >= $from AND usage.observed_at < $to)
                   OR (pair.token_count_observed_at >= $from AND pair.token_count_observed_at < $to);
                """;
            AddParameter(command, "$from", from.UtcDateTime.ToString("O"));
            AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var at = ParseStoredTimestamp(reader.GetString(0));
                var tier = reader.IsDBNull(2) ? null : reader.GetString(2);
                var bucket = at >= from && at < to
                    ? Bucket(at, reader.IsDBNull(1) ? null : reader.GetString(1), tier)
                    : null;
                var total = reader.GetInt64(3);
                if (bucket is not null)
                {
                    bucket.LedgerTokens += total;
                    bucket.LedgerResponses++;
                    bucket.EffectiveTokens += total;
                }

                if (!reader.IsDBNull(7) && consumedLegacy.Add(reader.GetInt64(7)))
                {
                    var counterAt = ParseStoredTimestamp(reader.GetString(6));
                    var original = counterAt >= from && counterAt < to
                        ? Bucket(counterAt, reader.IsDBNull(9) ? null : reader.GetString(9), tier)
                        : null;
                    var legacyTotal = reader.GetInt64(8);
                    if (original is not null)
                    {
                        original.LegacyTokens += legacyTotal;
                        original.LegacySamples++;
                        original.MatchedLegacyTokens += legacyTotal;
                        if (original != bucket)
                        {
                            original.MovedOutTokens += legacyTotal;
                            original.MovedOutResponses++;
                        }
                    }
                    if (bucket is null) continue;
                    bucket.MatchedLedgerTokens += total;
                    bucket.MatchedResponses++;
                    if (original != bucket)
                    {
                        bucket.MovedInTokens += legacyTotal;
                        bucket.MovedInResponses++;
                    }
                    if (total > legacyTotal)
                    {
                        bucket.HigherMatchedTokens += total - legacyTotal;
                        bucket.HigherMatchedResponses++;
                    }
                    else if (total < legacyTotal)
                    {
                        bucket.LowerMatchedTokens += legacyTotal - total;
                        bucket.LowerMatchedResponses++;
                    }
                    continue;
                }
                if (bucket is null) continue;

                // A response the legacy ledger does not hold.
                if (reader.GetInt64(4) == 1)
                {
                    bucket.AddedCompactionTokens += total;
                    bucket.AddedCompactionResponses++;
                }
                else if (reader.IsDBNull(6))
                {
                    bucket.AddedUnpairedRecordTokens += total;
                    bucket.AddedUnpairedRecordResponses++;
                }
                else if (reader.GetString(5) is "fork" or "subagent")
                {
                    bucket.AddedForkOrSubagentTokens += total;
                    bucket.AddedForkOrSubagentResponses++;
                }
                else
                {
                    bucket.AddedOtherMissingTokens += total;
                    bucket.AddedOtherMissingResponses++;
                }
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"""
                SELECT
                    samples.rowid, samples.observed_at, samples.delta_total_tokens,
                    EXISTS (
                        SELECT 1 FROM codex_response_ledger_sources AS decomposition_rs
                        WHERE {BuildCodexResponseSourceCoversSql("decomposition_rs", "samples")}) AS covered
                FROM token_samples AS samples
                WHERE samples.provider = 'codex'
                  AND samples.quality_epoch = {CurrentQualityEpoch}
                  AND samples.observed_at >= $from AND samples.observed_at < $to
                  AND {BuildCanonicalExactTokenEligibilitySql("samples")};
                """;
            AddParameter(command, "$from", from.UtcDateTime.ToString("O"));
            AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
            // Only rows without a matched response need the legacy fallback.
            // Resolve their model and tier on demand instead of repeating the
            // attribution subqueries for hundreds of thousands of matched rows.
            await using var fallback = connection.CreateCommand();
            fallback.Transaction = transaction;
            fallback.CommandText = $"""
                SELECT s.event_model, {BuildLegacySampleTierSql("s", "s.event_model")}
                FROM (SELECT sample.session_id, sample.observed_at,
                             {BuildLegacySampleModelSql("sample")} AS event_model
                      FROM token_samples AS sample WHERE sample.rowid = $id) AS s;
                """;
            var id = fallback.Parameters.Add("$id", SqliteType.Integer);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var rowId = reader.GetInt64(0);
                if (consumedLegacy.Contains(rowId)) continue;
                id.Value = rowId;
                await using var detail = await fallback.ExecuteReaderAsync(cancellationToken);
                await detail.ReadAsync(cancellationToken);
                var total = reader.GetInt64(2);
                var bucket = Bucket(ParseStoredTimestamp(reader.GetString(1)),
                    detail.IsDBNull(0) ? null : detail.GetString(0),
                    detail.IsDBNull(1) ? null : detail.GetString(1));
                bucket.LegacyTokens += total;
                bucket.LegacySamples++;
                if (reader.GetInt64(3) == 1)
                {
                    // Inside a scanned span but no response wrote it: a
                    // token_count without its own response (page-start
                    // replays, post-compaction counters). Not in the
                    // effective view.
                    bucket.SubtractedTokenCountWithoutResponseTokens += total;
                    bucket.SubtractedTokenCountWithoutResponseSamples++;
                }
                else
                {
                    bucket.UncoveredLegacyTokens += total;
                    bucket.UncoveredLegacySamples++;
                    bucket.EffectiveTokens += total;
                }
            }
        }

        foreach (var bucket in buckets.Values)
        {
            bucket.Residual =
                bucket.EffectiveTokens - bucket.LegacyTokens
                - bucket.Changes().Sum(source => source.DeltaTokens);
        }

        var rows = buckets.Values
            .OrderBy(static bucket => bucket.Day, StringComparer.Ordinal)
            .ThenByDescending(static bucket => bucket.EffectiveTokens)
            .ToList();
        var totals = new CodexUsageDecompositionBucket { Day = "total" };
        foreach (var bucket in rows)
        {
            totals.Accumulate(bucket);
        }

        return new CodexUsageDecompositionSnapshot(
            DateTimeOffset.UtcNow,
            timeZone.Id,
            from,
            to,
            ActiveCodexUsageLedgerGeneration,
            rows,
            totals);
    }
}
