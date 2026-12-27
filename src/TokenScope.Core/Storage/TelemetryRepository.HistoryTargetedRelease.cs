using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    internal const string TargetedRootReleasedReason = "targeted_root_released";

    /// <summary>
    /// Returns a targeted-root deferral to ordinary history replay after its
    /// source left strict root scope. The deferral only guards a source that
    /// a parentless root session still names; once a newer page takes over
    /// that session, keeping it left the page unresolved forever, and every
    /// fork child waiting for its parent with it. The update is conditional
    /// on the exact deferral row, so a concurrent state change wins.
    /// </summary>
    internal async Task<bool> ReleaseTargetedRootDeferralAsync(
        string sourcePath,
        string deferredReason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(deferredReason);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (Microsoft.Data.Sqlite.SqliteTransaction)
            await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        int released;
        await using (var release = connection.CreateCommand())
        {
            release.Transaction = transaction;
            release.CommandText =
                """
                UPDATE history_backfill_files
                SET byte_offset = 0,
                    state = 'pending',
                    pending_reason = $released_reason,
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
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path
                  AND state = 'invalidated'
                  AND pending_reason = $deferred_reason
                  AND byte_offset = 0
                  AND token_events = 0
                  AND exact_samples = 0;
                """;
            AddParameter(release, "$released_reason", TargetedRootReleasedReason);
            AddParameter(
                release,
                "$ordinal_contract",
                CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
            AddParameter(release, "$now", now);
            AddParameter(release, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                release,
                "$replay_contract_version",
                CurrentHistoryReplayContract);
            AddParameter(release, "$source_path", sourcePath);
            AddParameter(release, "$deferred_reason", deferredReason);
            released = await release.ExecuteNonQueryAsync(cancellationToken);
        }

        if (released == 1)
        {
            // A deferral never publishes a History marker; drop any stale one
            // so a replay from byte zero cannot read as a rewritten source.
            await using var clearMarker = connection.CreateCommand();
            clearMarker.Transaction = transaction;
            clearMarker.CommandText =
                """
                DELETE FROM source_continuity_markers
                WHERE scope = 'history'
                  AND source_path = $source_path
                  AND quality_epoch = $quality_epoch;
                """;
            AddParameter(clearMarker, "$source_path", sourcePath);
            AddParameter(clearMarker, "$quality_epoch", CurrentQualityEpoch);
            await clearMarker.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return released == 1;
    }
}
