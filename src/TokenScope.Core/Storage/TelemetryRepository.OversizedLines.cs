namespace TokenScope.Core.Storage;

public sealed record OversizedHistoryLineCounts(
    long NonTokenRecordsSkipped,
    long TokenCapableChunks,
    long FailClosedSources);

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Makes skipped &gt;16 MiB records visible in the backfill status. Records
    /// proven non-token (compaction histories etc.) are skipped without
    /// breaking the exact chain; possibly token-bearing ones rebase the chain
    /// (ordinary replay) or keep a strict root replay fail-closed. All three
    /// are counted from the history issue log, which records each occurrence.
    /// </summary>
    public async Task<OversizedHistoryLineCounts> GetOversizedHistoryLineCountsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COALESCE(SUM(CASE WHEN kind = 'oversized_non_token_line' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN kind = 'oversized_line' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN kind = 'targeted_root_oversized_token_capable_line' THEN 1 ELSE 0 END), 0)
            FROM history_backfill_issues
            WHERE kind IN (
                'oversized_non_token_line',
                'oversized_line',
                'targeted_root_oversized_token_capable_line');
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new OversizedHistoryLineCounts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
            : new OversizedHistoryLineCounts(0, 0, 0);
    }
}
