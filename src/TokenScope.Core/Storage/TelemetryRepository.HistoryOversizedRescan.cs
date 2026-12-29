using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // v1 only matched completed checkpoints; a source that grew after its
    // first replay sits in "pending" and was missed, so v2 runs once more.
    private const string OversizedNonTokenRescanKey =
        "history.oversized_non_token_rescan.v2";

    /// <summary>
    /// One-time repair for history checkpoints replayed before oversized
    /// non-token records (Codex compaction histories above 16 MiB) were
    /// recognised. Those replays rebased the exact-delta chain at the skipped
    /// record and left every later token as a baseline, whether the source
    /// then completed or kept growing. Re-opening them from byte zero is
    /// idempotent: rows already published keep their logical keys, and only
    /// the previously untrusted suffix gains exact deltas. The claim is
    /// durable, so a source whose oversized record is genuinely ambiguous is
    /// not replayed again on every batch.
    /// </summary>
    internal async Task<int> ReopenOversizedHistoryCheckpointsOnceAsync(
        CancellationToken cancellationToken = default)
    {
        await FlushSourceProgressAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (Microsoft.Data.Sqlite.SqliteTransaction)
            await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        await using (var claim = connection.CreateCommand())
        {
            claim.Transaction = transaction;
            claim.CommandText =
                """
                INSERT INTO settings (key, value, updated_at)
                VALUES ($key, 'claimed', $now)
                ON CONFLICT(key) DO NOTHING;
                """;
            AddParameter(claim, "$key", OversizedNonTokenRescanKey);
            AddParameter(claim, "$now", now);
            if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return 0;
            }
        }

        // Invalidated checkpoints (continuity breaks, targeted deferrals and
        // conflicts) keep their own fail-closed handling and are not touched.
        const string candidates =
            """
            quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
              AND state IN ('complete', 'pending', 'paused')
              AND skipped_oversized_lines > 0
              AND parse_errors = 0
            """;
        await using (var clearMarkers = connection.CreateCommand())
        {
            // The history marker sits at the old end of file; a checkpoint
            // re-opened at byte zero must not read as a rewritten source.
            clearMarkers.Transaction = transaction;
            clearMarkers.CommandText =
                $"""
                DELETE FROM source_continuity_markers
                WHERE scope = 'history'
                  AND source_path IN (
                      SELECT source_path
                      FROM history_backfill_files
                      WHERE {candidates});
                """;
            AddParameter(clearMarkers, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                clearMarkers,
                "$replay_contract_version",
                CurrentHistoryReplayContract);
            await clearMarkers.ExecuteNonQueryAsync(cancellationToken);
        }

        int reopened;
        await using (var reopen = connection.CreateCommand())
        {
            reopen.Transaction = transaction;
            reopen.CommandText =
                $"""
                UPDATE history_backfill_files
                SET byte_offset = 0,
                    state = 'pending',
                    pending_reason = 'oversized_non_token_rescan',
                    previous_input_tokens = NULL,
                    previous_cached_input_tokens = NULL,
                    previous_cache_write_input_tokens = NULL,
                    previous_output_tokens = NULL,
                    previous_reasoning_output_tokens = NULL,
                    previous_total_tokens = NULL,
                    sequence_trusted = 1,
                    token_events = 0,
                    exact_samples = 0,
                    parse_errors = 0,
                    skipped_oversized_lines = 0,
                    completed_at = NULL,
                    next_token_ordinal = 0,
                    token_ordinal_contract = $ordinal_contract,
                    updated_at = $now
                WHERE {candidates};
                """;
            AddParameter(reopen, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                reopen,
                "$replay_contract_version",
                CurrentHistoryReplayContract);
            AddParameter(
                reopen,
                "$ordinal_contract",
                CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
            AddParameter(reopen, "$now", now);
            reopened = await reopen.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var record = connection.CreateCommand())
        {
            record.Transaction = transaction;
            record.CommandText =
                "UPDATE settings SET value = $value, updated_at = $now WHERE key = $key;";
            AddParameter(record, "$key", OversizedNonTokenRescanKey);
            AddParameter(record, "$value", $"reopened={reopened}");
            AddParameter(record, "$now", now);
            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return reopened;
    }
}
