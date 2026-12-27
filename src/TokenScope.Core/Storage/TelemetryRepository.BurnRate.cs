using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Exact token burn per bucket for the unfiltered runway card. The
    /// unfiltered, ungrouped advanced token flow is the same sum over the same
    /// effective ledger rows, but it materializes task, project and tool
    /// attribution for every Codex sample first (1.2-5 s per call on the
    /// real ledger, called every 30 s by the page). Push the same half-open
    /// window into both ledger generations before bucketing.
    /// </summary>
    public async Task<IReadOnlyList<TokenFlowAnalysisPoint>> GetExactTokenBurnPointsAsync(
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        int requestedBucketSeconds,
        int pointLimit,
        CancellationToken cancellationToken = default)
    {
        if (windowStart >= windowEnd)
        {
            windowStart = windowEnd.AddSeconds(-1);
        }

        // Same bucket sizing as GetAdvancedTokenFlowAsync for one series.
        var totalBoundedPointLimit = Math.Max(
            2,
            Math.Min(
                Math.Clamp(pointLimit, 2, MaximumAdvancedTokenFlowPointsPerSeries),
                MaximumAdvancedTokenFlowTotalPoints));
        var durationSeconds = Math.Max(1, (windowEnd - windowStart).TotalSeconds);
        var minimumBucketSeconds = Math.Max(
            1,
            (int)Math.Ceiling(durationSeconds / Math.Max(1, totalBoundedPointLimit - 1)));
        var bucketSeconds = Math.Max(
            Math.Clamp(requestedBucketSeconds, 1, 24 * 60 * 60),
            minimumBucketSeconds);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                CAST(strftime('%s', samples.observed_at) AS INTEGER)
                    / $bucket_seconds AS bucket_index,
                SUM(samples.delta_input_tokens),
                SUM(samples.delta_cached_input_tokens),
                SUM(samples.delta_cache_write_input_tokens),
                SUM(samples.delta_output_tokens),
                SUM(samples.delta_reasoning_output_tokens),
                SUM(samples.delta_total_tokens),
                COUNT(*)
            FROM ({BuildCodexUsageRowsSql("$window_start", "$window_end")}) AS samples
            WHERE samples.delta_total_tokens IS NOT NULL
            GROUP BY bucket_index
            ORDER BY bucket_index;
            """;
        AddParameter(command, "$bucket_seconds", bucketSeconds);
        AddParameter(command, "$window_start", windowStart.UtcDateTime.ToString("O"));
        AddParameter(command, "$window_end", windowEnd.UtcDateTime.ToString("O"));
        var points = new List<TokenFlowAnalysisPoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var bucketIndex = reader.GetInt64(0);
            points.Add(new TokenFlowAnalysisPoint(
                DateTimeOffset.FromUnixTimeSeconds(bucketIndex * bucketSeconds),
                bucketSeconds,
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                (int)Math.Min(int.MaxValue, reader.GetInt64(7)),
                HasSamples: true,
                GapReason: null,
                Coverage: "exact_ledger",
                ProvenanceGrade.LocalExact));
        }

        return points;
    }
}
