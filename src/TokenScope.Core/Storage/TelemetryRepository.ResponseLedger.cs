using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;

namespace TokenScope.Core.Storage;

internal sealed record CodexResponseLedgerCheckpoint(
    string SourcePath,
    long ByteOffset,
    long FileLength,
    DateTime LastWriteUtc,
    long RecordsSeen,
    bool Completed);

/// <summary>One whole row of codex_response_ledger_sources.</summary>
internal sealed record CodexResponseLedgerSourceRow(
    string SourcePath, string FileName, string SessionId, string SessionKind, bool Compressed,
    long ByteOffset, long FileLength, DateTime LastWriteUtc, bool Completed,
    long RecordsSeen, long RecordsInvalid, long RecordsForeignThread, long CopiedPrefixLinesSkipped,
    long TurnContextsSeen, long SettingsSeen, long CompactionMarkers, long TokenCountsPaired,
    long OversizedLinesSkipped, bool OwnerMetadataMismatch, DateTimeOffset? FirstRecordAt,
    DateTimeOffset? LastEventAt, string UpdatedAt);

internal sealed record CodexResponseLedgerWriteResult(
    int ResponsesInserted,
    int ResponsesAlreadyPresent,
    int ResponseConflicts,
    int TurnContextsInserted,
    int CompactionsInserted,
    int PairsInserted,
    CodexResponseLedgerCheckpoint Checkpoint);

/// <summary>
/// Codex per-response ledger (WS-E). One row per API response, identified by
/// the issuer namespace (the rollout's model provider) and the
/// <c>response_id</c> of its <c>token_usage_record</c>. The tables are new and
/// append-only: rows are inserted once (<c>INSERT OR IGNORE</c>) and never
/// updated; no existing table is modified. A response id seen again with
/// different content is kept as a second variant (conflict evidence); the
/// effective views pick one variant by content fingerprint, independent of
/// which file was read first. Model, service tier and compaction are resolved
/// from the stored evidence by <see cref="BuildCodexResponseUsageSql"/>.
/// </summary>
public sealed partial class TelemetryRepository
{
    /// <summary>Version of the per-response derivation rules.</summary>
    public const int CodexResponseLedgerEpoch = 1;

    /// <summary>
    /// Ledger generation read by every Codex usage aggregation through
    /// <see cref="BuildCodexUsageRowsSql"/>.
    /// 1 = exact <c>token_samples</c> totals (unchanged), each sample
    /// attributed to the model that served its response;
    /// 2 = the single effective view (each API response once).
    /// D-01 allows the switch to 2 only after .zst is readable, the per-bucket
    /// decomposition closes with zero residual, the 30 snapshot-only rows are
    /// explained, and all consumers read through this one switch.
    /// </summary>
#if CODEX_RESPONSE_LEDGER_V2
    public const int ActiveCodexUsageLedgerGeneration = 2;
#else
    public const int ActiveCodexUsageLedgerGeneration = 1;
#endif

    private int _responseLedgerSchemaReady;

    internal async Task EnsureResponseLedgerSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _responseLedgerSchemaReady) == 1)
        {
            return;
        }

        // Sample-level model attribution falls back to codex_model_events.
        await EnsureServiceTierSchemaAsync(connection, cancellationToken);
        await using (var transaction =
                     (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                CREATE TABLE IF NOT EXISTS codex_response_ledger (
                    issuer TEXT NOT NULL,
                    response_id TEXT NOT NULL,
                    content_fingerprint TEXT NOT NULL,
                    ledger_epoch INTEGER NOT NULL,
                    session_id TEXT NOT NULL,
                    root_session_id TEXT,
                    turn_id TEXT,
                    root_turn_id TEXT,
                    observed_at TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    source_ordinal INTEGER,
                    source_line_offset INTEGER NOT NULL,
                    input_tokens INTEGER NOT NULL,
                    cached_input_tokens INTEGER NOT NULL,
                    cache_write_input_tokens INTEGER NOT NULL,
                    output_tokens INTEGER NOT NULL,
                    reasoning_output_tokens INTEGER NOT NULL,
                    total_tokens INTEGER NOT NULL,
                    record_model TEXT,
                    turn_context_model TEXT,
                    settings_model TEXT,
                    settings_service_tier TEXT,
                    settings_observed_at TEXT,
                    session_kind TEXT NOT NULL,
                    parent_session_id TEXT,
                    model_provider TEXT,
                    originator TEXT,
                    inserted_at TEXT NOT NULL,
                    PRIMARY KEY (issuer, response_id, content_fingerprint)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_codex_response_ledger_time
                    ON codex_response_ledger(observed_at);
                CREATE INDEX IF NOT EXISTS ix_codex_response_ledger_session_time
                    ON codex_response_ledger(session_id, observed_at);
                CREATE INDEX IF NOT EXISTS ix_codex_response_ledger_turn
                    ON codex_response_ledger(turn_id);

                CREATE TABLE IF NOT EXISTS codex_response_turn_contexts (
                    turn_id TEXT NOT NULL PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    model TEXT,
                    effort TEXT,
                    observed_at TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    source_ordinal INTEGER
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_codex_response_turn_contexts_time
                    ON codex_response_turn_contexts(session_id, observed_at);

                CREATE TABLE IF NOT EXISTS codex_response_compactions (
                    issuer TEXT NOT NULL,
                    response_id TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    marker_kind TEXT NOT NULL,
                    marker_observed_at TEXT,
                    source_path TEXT NOT NULL,
                    marker_ordinal INTEGER,
                    PRIMARY KEY (issuer, response_id)
                ) WITHOUT ROWID;

                CREATE TABLE IF NOT EXISTS codex_response_token_pairs (
                    issuer TEXT NOT NULL,
                    response_id TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    token_count_observed_at TEXT NOT NULL,
                    token_count_ordinal INTEGER,
                    source_path TEXT NOT NULL,
                    PRIMARY KEY (issuer, response_id)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_codex_response_token_pairs_sample
                    ON codex_response_token_pairs(session_id, token_count_observed_at);

                CREATE TABLE IF NOT EXISTS codex_response_ledger_sources (
                    source_path TEXT NOT NULL PRIMARY KEY,
                    file_name TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    session_kind TEXT NOT NULL,
                    compressed INTEGER NOT NULL,
                    byte_offset INTEGER NOT NULL,
                    file_length INTEGER NOT NULL,
                    last_write_utc TEXT NOT NULL,
                    completed INTEGER NOT NULL,
                    records_seen INTEGER NOT NULL,
                    records_invalid INTEGER NOT NULL,
                    records_foreign_thread INTEGER NOT NULL,
                    copied_prefix_lines_skipped INTEGER NOT NULL,
                    turn_contexts_seen INTEGER NOT NULL,
                    settings_seen INTEGER NOT NULL,
                    compaction_markers INTEGER NOT NULL,
                    token_counts_paired INTEGER NOT NULL,
                    oversized_lines_skipped INTEGER NOT NULL,
                    owner_metadata_mismatch INTEGER NOT NULL,
                    first_record_at TEXT,
                    last_event_at TEXT,
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_codex_response_ledger_sources_session
                    ON codex_response_ledger_sources(session_id, first_record_at);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Volatile.Write(ref _responseLedgerSchemaReady, 1);
    }

    internal Task<Dictionary<string, CodexResponseLedgerCheckpoint>>
        GetCodexResponseLedgerCheckpointsAsync(CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(() => QueryCodexResponseLedgerCheckpointsAsync(cancellationToken));

    private async Task<Dictionary<string, CodexResponseLedgerCheckpoint>>
        QueryCodexResponseLedgerCheckpointsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source_path, byte_offset, file_length, last_write_utc, records_seen, completed
            FROM codex_response_ledger_sources;
            """;
        var result = new Dictionary<string, CodexResponseLedgerCheckpoint>(
            StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = new CodexResponseLedgerCheckpoint(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                DateTime.Parse(
                    reader.GetString(3),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                reader.GetInt64(4),
                reader.GetInt64(5) == 1);
        }

        foreach (var (stored, current) in _progress.Rows<CodexResponseLedgerSourceRow>(SourceProgressBuffer.Responses))
        {
            if (result.TryGetValue(stored.SourcePath, out var known) && known == Position(stored))
                result[stored.SourcePath] = Position(current);
        }

        static CodexResponseLedgerCheckpoint Position(CodexResponseLedgerSourceRow row) =>
            new(row.SourcePath, row.ByteOffset, row.FileLength, row.LastWriteUtc, row.RecordsSeen, row.Completed);

        return result;
    }

    /// <summary>
    /// Writes one tracker pass and advances the file checkpoint in the same
    /// transaction, so a crash can only repeat work, never skip it.
    /// </summary>
    internal async Task<CodexResponseLedgerWriteResult> ApplyCodexResponseLedgerBatchAsync(
        CodexResponseLedgerTracker tracker,
        CodexResponseLedgerBatch batch,
        long fileLength,
        DateTime lastWriteUtc,
        bool completed,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        var inserted = 0;
        var present = 0;
        var conflicts = 0;
        // Whose usage this batch can change. The overview reads these sessions
        // again and keeps what it has of all others.
        var touched = new HashSet<string>(StringComparer.Ordinal) { tracker.OwnerSessionId };
        if (batch.Responses.Count > 0)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT OR IGNORE INTO codex_response_ledger (
                    issuer, response_id, content_fingerprint, ledger_epoch, session_id,
                    root_session_id, turn_id, root_turn_id,
                    observed_at, source_path, source_ordinal, source_line_offset,
                    input_tokens, cached_input_tokens, cache_write_input_tokens,
                    output_tokens, reasoning_output_tokens, total_tokens,
                    record_model, turn_context_model, settings_model, settings_service_tier,
                    settings_observed_at, session_kind, parent_session_id, model_provider,
                    originator, inserted_at)
                VALUES (
                    $issuer, $response_id, $fingerprint, $epoch, $session_id,
                    $root_session_id, $turn_id, $root_turn_id,
                    $observed_at, $source_path, $source_ordinal, $line_end,
                    $input, $cached, $cache_write, $output, $reasoning, $total,
                    $record_model, $turn_context_model, $settings_model, $settings_tier,
                    $settings_at, $session_kind, $parent, $provider, $originator, $now);
                """;
            foreach (var name in new[]
                     {
                         "$issuer", "$response_id", "$fingerprint", "$epoch", "$session_id",
                         "$root_session_id", "$turn_id", "$root_turn_id", "$observed_at",
                         "$source_path", "$source_ordinal", "$line_end", "$input", "$cached",
                         "$cache_write", "$output", "$reasoning", "$total", "$record_model",
                         "$turn_context_model", "$settings_model", "$settings_tier", "$settings_at",
                         "$session_kind", "$parent", "$provider", "$originator", "$now"
                     })
            {
                insert.Parameters.Add(new SqliteParameter(name, DBNull.Value));
            }

            // Of all variants of a response one counts, and an older counter
            // takes its model from the response it was paired with. Both can
            // belong to another session.
            await using var variants = connection.CreateCommand();
            variants.Transaction = transaction;
            variants.CommandText =
                """
                SELECT session_id, content_fingerprint <> $fingerprint FROM codex_response_ledger
                WHERE issuer = $issuer AND response_id = $response_id
                UNION ALL
                SELECT session_id, 0 FROM codex_response_token_pairs
                WHERE issuer = $issuer AND response_id = $response_id;
                """;
            variants.Parameters.Add(new SqliteParameter("$issuer", DBNull.Value));
            variants.Parameters.Add(new SqliteParameter("$response_id", DBNull.Value));
            variants.Parameters.Add(new SqliteParameter("$fingerprint", DBNull.Value));

            insert.Parameters["$epoch"].Value = CodexResponseLedgerEpoch;
            insert.Parameters["$now"].Value = now;
            foreach (var entry in batch.Responses)
            {
                insert.Parameters["$issuer"].Value = entry.Issuer;
                insert.Parameters["$response_id"].Value = entry.ResponseId;
                insert.Parameters["$fingerprint"].Value = entry.ContentFingerprint;
                insert.Parameters["$session_id"].Value = entry.SessionId;
                insert.Parameters["$root_session_id"].Value = (object?)entry.RootSessionId ?? DBNull.Value;
                insert.Parameters["$turn_id"].Value = (object?)entry.TurnId ?? DBNull.Value;
                insert.Parameters["$root_turn_id"].Value = (object?)entry.RootTurnId ?? DBNull.Value;
                insert.Parameters["$observed_at"].Value = entry.ObservedAt.UtcDateTime.ToString("O");
                insert.Parameters["$source_path"].Value = entry.SourcePath;
                insert.Parameters["$source_ordinal"].Value = (object?)entry.SourceOrdinal ?? DBNull.Value;
                insert.Parameters["$line_end"].Value = entry.SourceLineOffset;
                insert.Parameters["$input"].Value = entry.Usage.InputTokens;
                insert.Parameters["$cached"].Value = entry.Usage.CachedInputTokens;
                insert.Parameters["$cache_write"].Value = entry.Usage.CacheWriteInputTokens;
                insert.Parameters["$output"].Value = entry.Usage.OutputTokens;
                insert.Parameters["$reasoning"].Value = entry.Usage.ReasoningOutputTokens;
                insert.Parameters["$total"].Value = entry.Usage.ReportedTotalTokens;
                insert.Parameters["$record_model"].Value = (object?)entry.RecordModel ?? DBNull.Value;
                insert.Parameters["$turn_context_model"].Value = (object?)entry.TurnContextModel ?? DBNull.Value;
                insert.Parameters["$settings_model"].Value = (object?)entry.Settings?.Model ?? DBNull.Value;
                insert.Parameters["$settings_tier"].Value = (object?)entry.Settings?.ServiceTier ?? DBNull.Value;
                insert.Parameters["$settings_at"].Value = entry.Settings is { } settings
                    ? settings.ObservedAt.UtcDateTime.ToString("O")
                    : DBNull.Value;
                insert.Parameters["$session_kind"].Value = entry.SessionKind;
                insert.Parameters["$parent"].Value = (object?)entry.ParentSessionId ?? DBNull.Value;
                insert.Parameters["$provider"].Value = (object?)entry.ModelProvider ?? DBNull.Value;
                insert.Parameters["$originator"].Value = (object?)entry.Originator ?? DBNull.Value;
                if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1)
                {
                    inserted++;
                    variants.Parameters["$issuer"].Value = entry.Issuer;
                    variants.Parameters["$response_id"].Value = entry.ResponseId;
                    variants.Parameters["$fingerprint"].Value = entry.ContentFingerprint;
                    var conflict = false;
                    await using var related = await variants.ExecuteReaderAsync(cancellationToken);
                    while (await related.ReadAsync(cancellationToken))
                    {
                        touched.Add(related.GetString(0));
                        conflict |= related.GetInt64(1) != 0;
                    }
                    if (conflict) conflicts++;
                }
                else
                {
                    present++;
                }
            }
        }

        var turnContextsInserted = 0;
        var resolvedExistingResponse = false;
        if (batch.TurnContexts.Count > 0)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT OR IGNORE INTO codex_response_turn_contexts (
                    turn_id, session_id, model, effort, observed_at, source_path, source_ordinal)
                VALUES ($turn_id, $session_id, $model, $effort, $observed_at, $source_path, $ordinal);
                """;
            foreach (var name in new[] { "$turn_id", "$session_id", "$model", "$effort", "$observed_at", "$source_path", "$ordinal" })
            {
                insert.Parameters.Add(new SqliteParameter(name, DBNull.Value));
            }

            // The model a context supplies to a response also reaches the
            // counters that were paired with it in another session.
            await using var paired = connection.CreateCommand();
            paired.Transaction = transaction;
            paired.CommandText =
                """
                SELECT pair.session_id FROM codex_response_ledger AS own
                INNER JOIN codex_response_token_pairs AS pair
                    ON pair.issuer = own.issuer AND pair.response_id = own.response_id
                WHERE own.turn_id = $turn_id AND own.session_id = $session_id AND pair.session_id <> own.session_id;
                """;
            paired.Parameters.Add(new SqliteParameter("$turn_id", DBNull.Value));
            paired.Parameters.Add(new SqliteParameter("$session_id", DBNull.Value));

            // A late context may supply a model or expose a counter-only turn.
            // A context alone (no unpaired increment) is not a new forecast input.
            using var affected = connection.CreateCommand();
            affected.Transaction = transaction;
            var counterOnly = ActiveCodexUsageLedgerGeneration == 2 ? $"""
                UNION ALL
                SELECT 1 FROM token_samples AS late
                WHERE late.quality_epoch = {CurrentQualityEpoch} AND late.provider = 'codex'
                  AND late.session_id = $session_id AND late.observed_at >= $at
                  AND {BuildCanonicalExactTokenEligibilitySql("late")}
                  AND NOT EXISTS (SELECT 1 FROM codex_response_token_pairs AS p
                      WHERE p.session_id = late.session_id AND p.token_count_observed_at = late.observed_at)
                """ : "";
            affected.CommandText = $"""
                SELECT 1 FROM codex_response_ledger
                WHERE turn_id = $turn_id AND session_id = $session_id AND ledger_epoch = $epoch
                  AND COALESCE(record_model, '') = '' AND COALESCE(turn_context_model, '') = ''
                  AND COALESCE(settings_model, '') <> $model
                {counterOnly}
                LIMIT 1
                """;
            AddParameter(affected, "$epoch", CodexResponseLedgerEpoch);
            var turn = affected.Parameters.Add("$turn_id", SqliteType.Text);
            var session = affected.Parameters.Add("$session_id", SqliteType.Text);
            var model = affected.Parameters.Add("$model", SqliteType.Text);
            var at = counterOnly.Length > 0 ? affected.Parameters.Add("$at", SqliteType.Text) : null;
            foreach (var context in batch.TurnContexts)
            {
                insert.Parameters["$turn_id"].Value = context.TurnId;
                insert.Parameters["$session_id"].Value = context.SessionId;
                insert.Parameters["$model"].Value = (object?)context.Model ?? DBNull.Value;
                insert.Parameters["$effort"].Value = (object?)context.Effort ?? DBNull.Value;
                insert.Parameters["$observed_at"].Value = context.ObservedAt.UtcDateTime.ToString("O");
                insert.Parameters["$source_path"].Value = context.SourcePath;
                insert.Parameters["$ordinal"].Value = (object?)context.SourceOrdinal ?? DBNull.Value;
                if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0) continue;
                turnContextsInserted++;
                touched.Add(context.SessionId);
                paired.Parameters["$turn_id"].Value = context.TurnId;
                paired.Parameters["$session_id"].Value = context.SessionId;
                await using (var counters = await paired.ExecuteReaderAsync(cancellationToken))
                    while (await counters.ReadAsync(cancellationToken)) touched.Add(counters.GetString(0));
                // Even a model-less newer context ends a counter-only turn.
                if (inserted != 0 || resolvedExistingResponse || at is null && string.IsNullOrEmpty(context.Model)) continue;
                turn.Value = context.TurnId;
                session.Value = context.SessionId;
                model.Value = string.IsNullOrEmpty(context.Model) ? DBNull.Value : context.Model;
                if (at is not null) at.Value = context.ObservedAt.UtcDateTime.ToString("O");
                resolvedExistingResponse = await affected.ExecuteScalarAsync(cancellationToken) is not null;
            }
        }

        var compactionsInserted = 0;
        if (batch.Compactions.Count > 0)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT OR IGNORE INTO codex_response_compactions (
                    issuer, response_id, session_id, marker_kind, marker_observed_at, source_path, marker_ordinal)
                VALUES ($issuer, $response_id, $session_id, $kind, $observed_at, $source_path, $ordinal);
                """;
            foreach (var name in new[] { "$issuer", "$response_id", "$session_id", "$kind", "$observed_at", "$source_path", "$ordinal" })
            {
                insert.Parameters.Add(new SqliteParameter(name, DBNull.Value));
            }

            foreach (var compaction in batch.Compactions)
            {
                insert.Parameters["$issuer"].Value = compaction.Issuer;
                insert.Parameters["$response_id"].Value = compaction.ResponseId;
                insert.Parameters["$session_id"].Value = compaction.SessionId;
                insert.Parameters["$kind"].Value = compaction.MarkerKind;
                insert.Parameters["$observed_at"].Value = compaction.MarkerObservedAt is { } at
                    ? at.UtcDateTime.ToString("O")
                    : DBNull.Value;
                insert.Parameters["$source_path"].Value = compaction.SourcePath;
                insert.Parameters["$ordinal"].Value = (object?)compaction.MarkerOrdinal ?? DBNull.Value;
                compactionsInserted += await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        var pairsInserted = 0;
        if (batch.Pairs.Count > 0)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT OR IGNORE INTO codex_response_token_pairs (
                    issuer, response_id, session_id, token_count_observed_at, token_count_ordinal, source_path)
                VALUES ($issuer, $response_id, $session_id, $observed_at, $ordinal, $source_path);
                """;
            foreach (var name in new[] { "$issuer", "$response_id", "$session_id", "$observed_at", "$ordinal", "$source_path" })
            {
                insert.Parameters.Add(new SqliteParameter(name, DBNull.Value));
            }

            foreach (var pair in batch.Pairs)
            {
                insert.Parameters["$issuer"].Value = pair.Issuer;
                insert.Parameters["$response_id"].Value = pair.ResponseId;
                insert.Parameters["$session_id"].Value = pair.SessionId;
                insert.Parameters["$observed_at"].Value = pair.TokenCountObservedAt.UtcDateTime.ToString("O");
                insert.Parameters["$ordinal"].Value = (object?)pair.TokenCountOrdinal ?? DBNull.Value;
                insert.Parameters["$source_path"].Value = pair.SourcePath;
                if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0) continue;
                pairsInserted++;
                touched.Add(pair.SessionId);
            }
        }

        bool coverageChanged = false;
        var stats = tracker.Stats;
        var position = new CodexResponseLedgerSourceRow(
            tracker.SourcePath, Path.GetFileName(tracker.SourcePath), tracker.OwnerSessionId, tracker.SessionKind,
            tracker.SourcePath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase), tracker.ProcessedOffset, fileLength,
            DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc), completed, stats.RecordsSeen, stats.RecordsInvalid,
            stats.RecordsForeignThread, stats.CopiedPrefixLinesSkipped, stats.TurnContextsSeen, stats.SettingsSeen,
            stats.CompactionMarkers, stats.TokenCountsPaired, stats.OversizedLinesSkipped, stats.OwnerMetadataMismatch,
            stats.FirstRecordAt, stats.LastEventAt, now);
        // The forecast finds new rows of the response ledgers by the time on this row (ReadMovedSessionsAsync), so the
        // row moves in the transaction that adds any. Only a read that booked nothing may leave its position waiting.
        var booked = inserted + turnContextsInserted + compactionsInserted + pairsInserted > 0;
        var known = booked || !HoldsSourceProgress ? null
            : _progress.Read(SourceProgressBuffer.Responses, position.SourcePath, SourceProgressBuffer.Position,
                await ReadStoredResponseLedgerSourceAsync(connection, transaction, position.SourcePath, cancellationToken), locked: true);
        var positionWaits = MayWait(known, position);
        if (!positionWaits)
        {
            await using var checkpoint = connection.CreateCommand();
            checkpoint.Transaction = transaction;
            // Cursor progress does not change the session index. Assigning
            // its two keys even to their old values dirties a SQLite index
            // page on every append. Keep both paths in the response transaction.
            const string sameSource = $"""
                UPDATE codex_response_ledger_sources SET {ResponseLedgerSourceProgressSql}
                WHERE source_path = $source_path
                  AND session_id = $session_id AND first_record_at IS $first_record_at
                """;
            // Crossing zero changes whether this source covers older cumulative
            // samples. A positive-to-positive cursor advance still costs one UPDATE.
            checkpoint.CommandText = sameSource + " AND (first_record_at IS NULL OR (records_seen > 0) = ($seen > 0));";
            AddResponseLedgerSourceParameters(checkpoint, position);
            var advanced = await checkpoint.ExecuteNonQueryAsync(cancellationToken);
            if (advanced == 0 && stats.FirstRecordAt is not null)
            {
                checkpoint.CommandText = sameSource;
                advanced = await checkpoint.ExecuteNonQueryAsync(cancellationToken);
                coverageChanged = advanced != 0;
            }
            if (advanced == 0)
            {
                // New source, reassigned file, or first evidence appearing /
                // disappearing on replay. Update the indexed identity as well.
                coverageChanged = stats.FirstRecordAt is not null && stats.RecordsSeen > 0;
                checkpoint.CommandText = """
                    SELECT session_id FROM codex_response_ledger_sources WHERE source_path = $source_path
                    AND first_record_at IS NOT NULL AND records_seen > 0;
                    """;
                if (await checkpoint.ExecuteScalarAsync(cancellationToken) is string covered)
                {
                    coverageChanged = true;
                    touched.Add(covered);
                }
                checkpoint.CommandText = $"""
                    INSERT INTO codex_response_ledger_sources (
                        source_path, file_name, session_id, session_kind, compressed, byte_offset, file_length,
                        last_write_utc, completed, records_seen, records_invalid, records_foreign_thread,
                        copied_prefix_lines_skipped, turn_contexts_seen, settings_seen,
                        compaction_markers, token_counts_paired, oversized_lines_skipped,
                        owner_metadata_mismatch, first_record_at, last_event_at, updated_at)
                    VALUES (
                        $source_path, $file_name, $session_id, $session_kind, $compressed, $offset, $length,
                        $last_write, $completed, $seen, $invalid, $foreign, $copied, $contexts, $settings,
                        $markers, $paired, $oversized, $mismatch, $first_record_at, $last_event_at, $now)
                    ON CONFLICT(source_path) DO UPDATE SET
                        session_id = excluded.session_id,
                        first_record_at = excluded.first_record_at,
                        {ResponseLedgerSourceProgressSql};
                    """;
                await checkpoint.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        bool changed = inserted > 0 || resolvedExistingResponse || compactionsInserted > 0 || pairsInserted > 0 ||
            coverageChanged && ActiveCodexUsageLedgerGeneration == 2;
        await CommitWithPositionAsync(
            () => CommitOverviewAsync(transaction, changed, cancellationToken, touched),
            SourceProgressBuffer.Responses, position.SourcePath,
            positionWaits ? [(SourceProgressBuffer.Position, known!, position)] : []);
        if (changed) MarkCodexCommitted();
        return new CodexResponseLedgerWriteResult(
            inserted, present, conflicts, turnContextsInserted, compactionsInserted, pairsInserted,
            new CodexResponseLedgerCheckpoint(tracker.SourcePath, tracker.ProcessedOffset, fileLength,
                DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc), tracker.Stats.RecordsSeen, completed));
    }

    private const string ResponseLedgerSourceProgressSql = """
        file_name = $file_name,
        session_kind = $session_kind,
        compressed = $compressed,
        byte_offset = $offset,
        file_length = $length,
        last_write_utc = $last_write,
        completed = $completed,
        records_seen = $seen,
        records_invalid = $invalid,
        records_foreign_thread = $foreign,
        copied_prefix_lines_skipped = $copied,
        turn_contexts_seen = $contexts,
        settings_seen = $settings,
        compaction_markers = $markers,
        token_counts_paired = $paired,
        oversized_lines_skipped = $oversized,
        owner_metadata_mismatch = $mismatch,
        last_event_at = $last_event_at,
        updated_at = $now
        """;

    private static void AddResponseLedgerSourceParameters(SqliteCommand command, CodexResponseLedgerSourceRow row)
    {
        AddParameter(command, "$source_path", row.SourcePath);
        AddParameter(command, "$file_name", row.FileName);
        AddParameter(command, "$session_id", row.SessionId);
        AddParameter(command, "$session_kind", row.SessionKind);
        AddParameter(command, "$compressed", row.Compressed ? 1 : 0);
        AddParameter(command, "$completed", row.Completed ? 1 : 0);
        AddParameter(command, "$offset", row.ByteOffset);
        AddParameter(command, "$length", row.FileLength);
        AddParameter(command, "$last_write", row.LastWriteUtc.ToString("O"));
        AddParameter(command, "$seen", row.RecordsSeen);
        AddParameter(command, "$invalid", row.RecordsInvalid);
        AddParameter(command, "$foreign", row.RecordsForeignThread);
        AddParameter(command, "$copied", row.CopiedPrefixLinesSkipped);
        AddParameter(command, "$contexts", row.TurnContextsSeen);
        AddParameter(command, "$settings", row.SettingsSeen);
        AddParameter(command, "$markers", row.CompactionMarkers);
        AddParameter(command, "$paired", row.TokenCountsPaired);
        AddParameter(command, "$oversized", row.OversizedLinesSkipped);
        AddParameter(command, "$mismatch", row.OwnerMetadataMismatch ? 1 : 0);
        AddParameter(command, "$first_record_at", row.FirstRecordAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$last_event_at", row.LastEventAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$now", row.UpdatedAt);
    }

    private static async Task UpdateCodexResponseLedgerSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction, CodexResponseLedgerSourceRow row, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE codex_response_ledger_sources SET {ResponseLedgerSourceProgressSql} WHERE source_path = $source_path;";
        AddResponseLedgerSourceParameters(command, row);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<CodexResponseLedgerSourceRow?> ReadStoredResponseLedgerSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction, string path, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT source_path, file_name, session_id, session_kind, compressed, byte_offset, file_length,
                last_write_utc, completed, records_seen, records_invalid, records_foreign_thread,
                copied_prefix_lines_skipped, turn_contexts_seen, settings_seen, compaction_markers,
                token_counts_paired, oversized_lines_skipped, owner_metadata_mismatch, first_record_at,
                last_event_at, updated_at
            FROM codex_response_ledger_sources WHERE source_path = $path;
            """;
        AddParameter(command, "$path", path);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        DateTimeOffset? At(int column) => reader.IsDBNull(column) ? null : ParseStoredTimestamp(reader.GetString(column));
        return new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetInt64(4) != 0, reader.GetInt64(5), reader.GetInt64(6), ParseStoredTimestamp(reader.GetString(7)).UtcDateTime,
            reader.GetInt64(8) != 0, reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11), reader.GetInt64(12),
            reader.GetInt64(13), reader.GetInt64(14), reader.GetInt64(15), reader.GetInt64(16), reader.GetInt64(17),
            reader.GetInt64(18) != 0, At(19), At(20), reader.GetString(21));
    }

    /// <summary>
    /// Resolved model for one response: record → same-turn turn_context seen
    /// before it → same turn_id turn_context from any file → the turn's frozen
    /// thread settings. Aliases: ledger <paramref name="ledger"/>, turn
    /// contexts <paramref name="turnContexts"/>.
    /// </summary>
    internal static string BuildCodexResponseModelSql(string ledger, string turnContexts) =>
        $"""
        COALESCE(
            NULLIF({ledger}.record_model, ''),
            NULLIF({ledger}.turn_context_model, ''),
            NULLIF({turnContexts}.model, ''),
            NULLIF({ledger}.settings_model, ''))
        """;

    internal static string BuildCodexResponseModelSourceSql(string ledger, string turnContexts) =>
        $"""
        CASE
            WHEN COALESCE({ledger}.record_model, '') <> '' THEN 'record'
            WHEN COALESCE({ledger}.turn_context_model, '') <> '' THEN 'turn_context'
            WHEN COALESCE({turnContexts}.model, '') <> '' THEN 'turn_context_deferred'
            WHEN COALESCE({ledger}.settings_model, '') <> '' THEN 'thread_settings_prior_turn'
            ELSE 'unknown'
        END
        """;

    /// <summary>
    /// Service tier only from the turn's frozen thread settings, and only when
    /// those settings name the model that actually served the response.
    /// </summary>
    internal static string BuildCodexResponseServiceTierSql(string ledger, string turnContexts) =>
        $"""
        CASE
            WHEN COALESCE({ledger}.settings_service_tier, '') <> ''
                 AND COALESCE({ledger}.settings_model, '') <> ''
                 AND {ledger}.settings_model = {BuildCodexResponseModelSql(ledger, turnContexts)}
                THEN {ledger}.settings_service_tier
            ELSE NULL
        END
        """;

    internal static string BuildCodexResponseServiceTierSourceSql(string ledger, string turnContexts) =>
        $"""
        CASE
            WHEN {ledger}.settings_observed_at IS NULL THEN 'no_prior_settings'
            WHEN COALESCE({ledger}.settings_service_tier, '') = '' THEN 'settings_without_tier'
            WHEN COALESCE({ledger}.settings_model, '') = '' THEN 'settings_without_model'
            WHEN {ledger}.settings_model <> COALESCE({BuildCodexResponseModelSql(ledger, turnContexts)}, '')
                THEN 'settings_model_mismatch'
            ELSE 'thread_settings_prior_turn'
        END
        """;

    // Turn contexts are a fallback behind both response-local fields. A
    // NULL join key skips the turn lookup entirely when either field won.
    private static string DeferredModelTurnSql(string ledger) =>
        $"CASE WHEN COALESCE({ledger}.record_model, '') = '' AND COALESCE({ledger}.turn_context_model, '') = '' THEN {ledger}.turn_id END";

    /// <summary>The variant of a response id counted by the effective views.</summary>
    private static string BuildCodexResponseSelectedVariantSql(string ledger) =>
        $"""
        NOT EXISTS (
            SELECT 1
            FROM codex_response_ledger AS variant
            WHERE variant.issuer = {ledger}.issuer
              AND variant.response_id = {ledger}.response_id
              AND variant.ledger_epoch = {ledger}.ledger_epoch
              AND variant.content_fingerprint < {ledger}.content_fingerprint)
        """;

    /// <summary>
    /// The per-response usage read model: one row per (issuer, response_id)
    /// with model, service tier and compaction resolved from stored evidence.
    /// Columns: issuer, response_id, observed_at, session_id, root_session_id,
    /// turn_id, model, model_source, service_tier, service_tier_source,
    /// input_tokens, cached_input_tokens, cache_write_input_tokens,
    /// output_tokens, reasoning_output_tokens, total_tokens, is_compaction,
    /// session_kind, model_provider, source_path, source_ordinal,
    /// variant_count (&gt; 1 marks conflicting content for one id).
    /// </summary>
    public static string BuildCodexResponseUsageSql() =>
        $"""
        SELECT
            rl.issuer,
            rl.response_id,
            rl.observed_at,
            rl.session_id,
            rl.root_session_id,
            rl.turn_id,
            {BuildCodexResponseModelSql("rl", "rtc")} AS model,
            {BuildCodexResponseModelSourceSql("rl", "rtc")} AS model_source,
            {BuildCodexResponseServiceTierSql("rl", "rtc")} AS service_tier,
            {BuildCodexResponseServiceTierSourceSql("rl", "rtc")} AS service_tier_source,
            rl.input_tokens,
            rl.cached_input_tokens,
            rl.cache_write_input_tokens,
            rl.output_tokens,
            rl.reasoning_output_tokens,
            rl.total_tokens,
            CASE WHEN rcp.response_id IS NULL THEN 0 ELSE 1 END AS is_compaction,
            rl.session_kind,
            rl.model_provider,
            rl.source_path,
            rl.source_ordinal,
            (
                SELECT COUNT(*)
                FROM codex_response_ledger AS variant
                WHERE variant.issuer = rl.issuer
                  AND variant.response_id = rl.response_id
                  AND variant.ledger_epoch = rl.ledger_epoch
            ) AS variant_count
        FROM codex_response_ledger AS rl
        LEFT JOIN codex_response_turn_contexts AS rtc
            ON rtc.turn_id = {DeferredModelTurnSql("rl")} AND rtc.session_id = rl.session_id
        LEFT JOIN codex_response_compactions AS rcp
            ON rcp.issuer = rl.issuer AND rcp.response_id = rl.response_id
        WHERE rl.ledger_epoch = {CodexResponseLedgerEpoch}
          AND {BuildCodexResponseSelectedVariantSql("rl")}
        """;

    /// <summary>
    /// A legacy token sample is covered by the per-response ledger when the
    /// same session already has per-response evidence at or before the
    /// sample's time (any scanned rollout page of the session with records).
    /// A source can switch to cumulative-only logging on a new turn. Only
    /// reopen coverage for a proven continuation of the same counter chain.
    /// A page-start replay, a compaction counter or a missing pair alone is
    /// not such evidence. A subsequently paired response always wins.
    /// </summary>
    private static string BuildCodexResponseSourceCoversSql(string sourceAlias, string sampleAlias) =>
        $"""
        (
            {sourceAlias}.session_id = {sampleAlias}.session_id
            AND {sourceAlias}.records_seen > 0
            AND {sourceAlias}.first_record_at <= {sampleAlias}.observed_at
            AND (EXISTS (
                SELECT 1 FROM codex_response_token_pairs AS exact_pair
                WHERE exact_pair.session_id = {sampleAlias}.session_id
                  AND exact_pair.token_count_observed_at = {sampleAlias}.observed_at)
                OR NOT {CounterOnlyTurnSql(sampleAlias)})
        )
        """;

    // A positive, canonical sample is tested by the caller. Require a new
    // owner turn after an actual pair in the same file, not just a later
    // timestamp. Bound the exclusion by turn, so later ordinary turns do not
    // make independent older increments disappear after a restart.
    private static string CounterOnlyTurnSql(string s) =>
        $"""
        EXISTS (
            SELECT 1 FROM codex_response_turn_contexts AS ctx
            WHERE ctx.session_id = {s}.session_id AND ctx.observed_at <= {s}.observed_at
              AND ctx.model IS NOT NULL AND {s}.delta_total_tokens > 0
              AND NOT EXISTS (
                  SELECT 1 FROM codex_response_turn_contexts AS newer
                  WHERE newer.session_id = ctx.session_id AND newer.turn_id <> ctx.turn_id
                    AND newer.observed_at BETWEEN ctx.observed_at AND {s}.observed_at)
              AND EXISTS (
                  SELECT 1 FROM codex_response_token_pairs AS anchor
                  WHERE anchor.session_id = ctx.session_id AND anchor.source_path = ctx.source_path
                    AND anchor.token_count_observed_at < ctx.observed_at
                    AND anchor.token_count_ordinal < ctx.source_ordinal)
              AND NOT EXISTS (
                  SELECT 1 FROM codex_response_ledger AS native
                  WHERE native.turn_id = ctx.turn_id AND native.session_id = ctx.session_id)
              AND NOT EXISTS (
                  SELECT 1 FROM codex_response_ledger AS concurrent
                  WHERE concurrent.session_id = ctx.session_id
                    AND concurrent.observed_at BETWEEN ctx.observed_at AND {s}.observed_at)
              AND EXISTS (
                  SELECT 1 FROM token_samples AS prev
                  WHERE prev.provider = {s}.provider AND prev.quality_epoch = {s}.quality_epoch
                    AND prev.session_id = {s}.session_id AND prev.token_ordinal = {s}.token_ordinal - 1
                    AND prev.observed_at < {s}.observed_at
                    AND prev.total_tokens + {s}.delta_total_tokens = {s}.total_tokens
                    AND prev.input_tokens + {s}.delta_input_tokens = {s}.input_tokens
                    AND prev.cached_input_tokens + {s}.delta_cached_input_tokens = {s}.cached_input_tokens
                    AND prev.cache_write_input_tokens + {s}.delta_cache_write_input_tokens = {s}.cache_write_input_tokens
                    AND prev.output_tokens + {s}.delta_output_tokens = {s}.output_tokens
                    AND prev.reasoning_output_tokens + {s}.delta_reasoning_output_tokens = {s}.reasoning_output_tokens))
        """;

    /// <summary>
    /// Legacy model evidence for an exact <c>token_samples</c> row with no
    /// paired response: the per-event model observation in force at the
    /// sample time (<c>codex_model_events</c>, only when one model was
    /// observed at that instant). It never reads the session's current model.
    /// </summary>
    private static string BuildLegacySampleModelSql(string sampleAlias) =>
        $"""
        (
            SELECT CASE WHEN COUNT(DISTINCT legacy_me.model) = 1
                        THEN MIN(legacy_me.model) END
            FROM codex_model_events AS legacy_me
            WHERE legacy_me.quality_epoch = {CurrentQualityEpoch}
              AND legacy_me.session_id = {sampleAlias}.session_id
              AND TRIM(legacy_me.model) <> ''
              AND legacy_me.observed_at = (
                  SELECT MAX(legacy_me_at.observed_at)
                  FROM codex_model_events AS legacy_me_at
                  WHERE legacy_me_at.quality_epoch = {CurrentQualityEpoch}
                    AND legacy_me_at.session_id = {sampleAlias}.session_id
                    AND legacy_me_at.observed_at <= {sampleAlias}.observed_at)
        )
        """;

    // An unpaired legacy sample may have a model/tier observation but no
    // response record. Retain that evidence only for the same executing model.
    private static string BuildLegacySampleTierSql(string alias, string modelSql) =>
        $"""
        (
            SELECT CASE WHEN COUNT(*) = 1 AND MIN(t.model) = {modelSql}
                        THEN NULLIF(MIN(t.service_tier), 'conflicting') END
            FROM codex_model_events AS t
            WHERE t.quality_epoch = {CurrentQualityEpoch}
              AND t.session_id = {alias}.session_id
              AND t.service_tier <> ''
              AND t.observed_at = (
                  SELECT MAX(at.observed_at)
                  FROM codex_model_events AS at
                  WHERE at.quality_epoch = {CurrentQualityEpoch}
                    AND at.session_id = {alias}.session_id
                    AND at.service_tier <> ''
                    AND at.observed_at <= {alias}.observed_at)
        )
        """;

    /// <summary>
    /// The response a legacy token sample reports, through the token_count
    /// pairing (same session, same token_count time). Returns one resolved
    /// column of that response (<paramref name="column"/>: model or tier).
    /// </summary>
    private static string BuildPairedResponseSql(string sampleAlias, string column, string? forecastTuple = null)
    {
        var expression = forecastTuple ?? column switch
        {
            "tier" => BuildCodexResponseServiceTierSql("paired_rl", "paired_rtc"),
            "session_kind" => "paired_rl.session_kind",
            _ => BuildCodexResponseModelSql("paired_rl", "paired_rtc")
        };
        return
            $"""
            (
                SELECT {expression}
                FROM codex_response_token_pairs AS paired
                INNER JOIN codex_response_ledger AS paired_rl
                    ON paired_rl.issuer = paired.issuer
                   AND paired_rl.response_id = paired.response_id
                   AND paired_rl.ledger_epoch = {CodexResponseLedgerEpoch}
                LEFT JOIN codex_response_turn_contexts AS paired_rtc
                    ON paired_rtc.turn_id = {DeferredModelTurnSql("paired_rl")}
                   AND paired_rtc.session_id = paired_rl.session_id
                   {(forecastTuple is null ? "" : "AND paired_rtc.observed_at <= $until")}
                WHERE paired.session_id = {sampleAlias}.session_id
                  AND paired.token_count_observed_at = {sampleAlias}.observed_at
                  {(forecastTuple is null ? "" : "AND +paired_rl.session_id=paired.session_id AND paired_rl.observed_at <= $until AND (NOT $live OR paired_rl.inserted_at <= $until)")}
                ORDER BY paired_rl.content_fingerprint
                LIMIT 1
            )
            """;
    }

    /// <summary>
    /// Codex usage rows of the active ledger generation; every aggregation of
    /// Codex usage reads through this one switch, so a generation change is
    /// atomic for all of them. Columns: origin, usage_key, provider,
    /// session_id, observed_at, model, model_source, service_tier,
    /// service_tier_source, delta_input_tokens, delta_cached_input_tokens,
    /// delta_cache_write_input_tokens, delta_output_tokens,
    /// delta_reasoning_output_tokens, delta_total_tokens, is_compaction,
    /// session_kind, token_count_observed_at. The latter is an exact quota
    /// pairing key; pricing and bucketing always use observed_at.
    /// </summary>
    internal static string BuildCodexUsageRowsSql(
        string? windowStartParameter = null,
        string? windowEndParameter = null,
        string? sessionIdExpression = null,
        bool includeTurnId = false)
    {
        var effective = ActiveCodexUsageLedgerGeneration == 2;
        string Filter(string alias) =>
            (windowStartParameter is null ? "" : $" AND {alias}.observed_at >= {windowStartParameter}")
            + (windowEndParameter is null ? "" : $" AND {alias}.observed_at < {windowEndParameter}")
            + (sessionIdExpression is null ? "" : $" AND {alias}.session_id = {sessionIdExpression}");

        // Both generations apply exactly the same canonical eligibility gate.
        // In generation 2 the legacy side contributes only uncovered samples.
        var uncovered = effective ? $"""
            AND NOT EXISTS (
                SELECT 1 FROM codex_response_ledger_sources AS legacy_rs
                WHERE {BuildCodexResponseSourceCoversSql("legacy_rs", "legacy_samples")})
            """ : "";
        var legacy = $"""
            SELECT
                'legacy_sample' AS origin,
                a.event_key AS usage_key,
                a.provider,
                a.session_id,
                a.observed_at,
                COALESCE(a.paired_model, a.event_model) AS model,
                CASE WHEN a.paired_model IS NOT NULL THEN 'response'
                     WHEN a.event_model IS NOT NULL THEN 'model_event'
                     ELSE 'unknown' END AS model_source,
                CASE WHEN a.paired_kind IS NOT NULL THEN a.paired_tier
                     ELSE {BuildLegacySampleTierSql("a", "a.event_model")} END AS service_tier,
                CASE WHEN a.paired_tier IS NOT NULL THEN 'response'
                     WHEN a.paired_kind IS NULL AND {BuildLegacySampleTierSql("a", "a.event_model")} IS NOT NULL
                     THEN 'model_event' ELSE 'unknown' END AS service_tier_source,
                a.delta_input_tokens,
                a.delta_cached_input_tokens,
                a.delta_cache_write_input_tokens,
                a.delta_output_tokens,
                a.delta_reasoning_output_tokens,
                a.delta_total_tokens,
                0 AS is_compaction,
                COALESCE(a.paired_kind, (
                    SELECT s.session_kind FROM sessions AS s
                    WHERE s.provider = a.provider AND s.session_id = a.session_id
                      AND s.quality_epoch = {CurrentQualityEpoch})) AS session_kind,
                a.observed_at AS token_count_observed_at{(includeTurnId ? ", NULL AS turn_id" : "")}
            FROM (
                SELECT
                    legacy_samples.event_key,
                    legacy_samples.provider,
                    legacy_samples.session_id,
                    legacy_samples.observed_at,
                    legacy_samples.delta_input_tokens,
                    legacy_samples.delta_cached_input_tokens,
                    legacy_samples.delta_cache_write_input_tokens,
                    legacy_samples.delta_output_tokens,
                    legacy_samples.delta_reasoning_output_tokens,
                    legacy_samples.delta_total_tokens,
                    {BuildPairedResponseSql("legacy_samples", "model")} AS paired_model,
                    {BuildPairedResponseSql("legacy_samples", "tier")} AS paired_tier,
                    {BuildPairedResponseSql("legacy_samples", "session_kind")} AS paired_kind,
                    {BuildLegacySampleModelSql("legacy_samples")} AS event_model
                FROM token_samples AS legacy_samples
                WHERE legacy_samples.provider = 'codex'
                  AND legacy_samples.quality_epoch = {CurrentQualityEpoch}
                  AND {BuildCanonicalExactTokenEligibilitySql("legacy_samples")}{Filter("legacy_samples")}
                  {uncovered}
            ) AS a
            """;
        if (!effective) return legacy;

        return $"""
            SELECT
                'response' AS origin,
                r.issuer || ':' || r.response_id AS usage_key,
                'codex' AS provider,
                r.session_id,
                r.observed_at,
                r.model,
                r.model_source,
                r.service_tier,
                r.service_tier_source,
                r.input_tokens AS delta_input_tokens,
                r.cached_input_tokens AS delta_cached_input_tokens,
                r.cache_write_input_tokens AS delta_cache_write_input_tokens,
                r.output_tokens AS delta_output_tokens,
                r.reasoning_output_tokens AS delta_reasoning_output_tokens,
                r.total_tokens AS delta_total_tokens,
                r.is_compaction,
                r.session_kind,
                (SELECT pair.token_count_observed_at FROM codex_response_token_pairs AS pair
                 WHERE pair.issuer = r.issuer AND pair.response_id = r.response_id
                   AND pair.session_id = r.session_id) AS token_count_observed_at{(includeTurnId ? ", r.turn_id AS turn_id" : "")}
            FROM ({BuildCodexResponseUsageSql()}) AS r
            WHERE 1 = 1{Filter("r")}
            UNION ALL
            {legacy}
            """;
    }

    /// <summary>
    /// The CTE usage_of_sessions(<paramref name="group"/>, tokens): the exact
    /// tokens of the sessions in the CTE <paramref name="sessions"/>, which has
    /// session_id and <paramref name="group"/>. It adds up exactly the rows of
    /// <see cref="BuildCodexUsageRowsSql"/>, without looking up the model, tier
    /// and compaction of each. A sample that has a pair and is not older than
    /// the first record of its session is always covered; two indexes tell that,
    /// so only the few others are read and put to the full test.
    /// Of the variants of a response the first one counts, as in
    /// <see cref="BuildCodexResponseSelectedVariantSql"/>; its row is read once.
    /// </summary>
    private static string BuildCodexUsageOfSessionsSql(string sessions, string group)
    {
        var effective = ActiveCodexUsageLedgerGeneration == 2;
        var maybeUncovered = effective ? $"""
            WHERE usage_sessions.first_record_at IS NULL
               OR sample.observed_at < usage_sessions.first_record_at
               OR NOT EXISTS (
                    SELECT 1 FROM codex_response_token_pairs AS pair
                    WHERE pair.session_id = sample.session_id
                      AND pair.token_count_observed_at = sample.observed_at)
            """ : "";
        var uncovered = effective ? $"""
            AND NOT EXISTS (
                SELECT 1 FROM codex_response_ledger_sources AS covering
                WHERE {BuildCodexResponseSourceCoversSql("covering", "counted")})
            """ : "";
        var responses = effective ? $"""
                SELECT
                    usage_sessions.{group},
                    (
                        SELECT SUM((
                            SELECT CASE WHEN variant.content_fingerprint = response.content_fingerprint
                                        THEN variant.total_tokens END
                            FROM codex_response_ledger AS variant
                            WHERE variant.issuer = response.issuer
                              AND variant.response_id = response.response_id
                              AND variant.ledger_epoch = {CodexResponseLedgerEpoch}
                            ORDER BY variant.content_fingerprint
                            LIMIT 1))
                        FROM codex_response_ledger AS response
                        WHERE response.session_id = usage_sessions.session_id
                    ) AS tokens
                FROM usage_sessions
                UNION ALL
            """ : "";
        return $"""
            usage_sessions AS MATERIALIZED (
                SELECT
                    listed.session_id,
                    listed.{group},
                    (
                        SELECT MIN(source.first_record_at)
                        FROM codex_response_ledger_sources AS source
                        WHERE source.session_id = listed.session_id
                          AND source.records_seen > 0
                    ) AS first_record_at
                FROM {sessions} AS listed
            ),
            usage_samples AS MATERIALIZED (
                SELECT usage_sessions.{group}, sample.rowid AS sample_id
                FROM usage_sessions
                CROSS JOIN token_samples AS sample
                    INDEXED BY ix_token_samples_quality_session_time
                  ON sample.quality_epoch = {CurrentQualityEpoch}
                 AND sample.provider = 'codex'
                 AND sample.session_id = usage_sessions.session_id
                {maybeUncovered}
            ),
            usage_of_sessions AS (
                {responses}
                SELECT usage_samples.{group}, counted.delta_total_tokens AS tokens
                FROM usage_samples
                CROSS JOIN token_samples AS counted
                  ON counted.rowid = usage_samples.sample_id
                WHERE {BuildCanonicalExactTokenEligibilitySql("counted")}
                  {uncovered}
            )
            """;
    }

    /// <summary>Per-response rows for a window, for forecasting (WS-B) and audits.</summary>
    public async Task<IReadOnlyList<CodexResponseUsage>> GetCodexResponseUsageAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                usage.response_id, usage.observed_at, usage.session_id, usage.root_session_id,
                usage.turn_id, usage.model, usage.model_source, usage.service_tier,
                usage.service_tier_source, usage.input_tokens, usage.cached_input_tokens,
                usage.cache_write_input_tokens, usage.output_tokens, usage.reasoning_output_tokens,
                usage.total_tokens, usage.is_compaction, usage.session_kind, usage.model_provider,
                usage.issuer, usage.variant_count
            FROM ({BuildCodexResponseUsageSql()}) AS usage
            WHERE usage.observed_at >= $from AND usage.observed_at < $to
            ORDER BY usage.observed_at, usage.session_id, usage.source_ordinal;
            """;
        AddParameter(command, "$from", from.UtcDateTime.ToString("O"));
        AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
        var rows = new List<CodexResponseUsage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CodexResponseUsage(
                reader.GetString(0),
                ParseStoredTimestamp(reader.GetString(1)),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.GetInt64(11),
                reader.GetInt64(12),
                reader.GetInt64(13),
                reader.GetInt64(14),
                reader.GetInt64(15) == 1,
                reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17))
            {
                Issuer = reader.GetString(18),
                VariantCount = reader.GetInt32(19)
            });
        }

        return rows;
    }

    /// <summary>
    /// Per native turn totals for the given (thread, turn) pairs: response
    /// count, tokens, compaction tokens and the served models.
    /// </summary>
    public async Task<IReadOnlyDictionary<(string ThreadId, string TurnId), TokenScope.Core.T3Code.CodexTurnLedgerTotals>>
        GetCodexTurnLedgerTotalsAsync(
            IReadOnlyCollection<(string ThreadId, string TurnId)> turns,
            CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<(string, string), TokenScope.Core.T3Code.CodexTurnLedgerTotals>();
        if (turns.Count == 0)
        {
            return result;
        }

        var wanted = turns.ToHashSet();
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        foreach (var chunk in turns.Select(static turn => turn.TurnId).Distinct(StringComparer.Ordinal).Chunk(400))
        {
            await using var command = connection.CreateCommand();
            var names = new List<string>(chunk.Length);
            for (var index = 0; index < chunk.Length; index++)
            {
                var name = "$turn" + index.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                AddParameter(command, name, chunk[index]);
            }

            command.CommandText = BuildTurnTotalsSql($"usage.turn_id IN ({string.Join(", ", names)})");
            await ReadTurnTotalsAsync(command, wanted, result, cancellationToken);
        }

        return result;
    }

    /// <summary>Per native turn totals of the responses inside a window.</summary>
    public async Task<IReadOnlyList<TokenScope.Core.T3Code.CodexTurnLedgerTotals>> GetCodexTurnLedgerTotalsInWindowAsync(
        DateTimeOffset? from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = BuildTurnTotalsSql(
            "($from IS NULL OR usage.observed_at >= $from) AND usage.observed_at < $to");
        AddParameter(command, "$from", from?.UtcDateTime.ToString("O"));
        AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
        var result = new Dictionary<(string, string), TokenScope.Core.T3Code.CodexTurnLedgerTotals>();
        await ReadTurnTotalsAsync(command, null, result, cancellationToken);
        return result.Values.ToList();
    }

    private static string BuildTurnTotalsSql(string filter) =>
        $"""
        SELECT
            usage.session_id,
            COALESCE(usage.turn_id, ''),
            COUNT(*),
            COALESCE(SUM(usage.total_tokens), 0),
            COALESCE(SUM(CASE WHEN usage.is_compaction = 1 THEN usage.total_tokens ELSE 0 END), 0),
            GROUP_CONCAT(DISTINCT usage.model),
            MAX(usage.session_kind),
            SUM(usage.input_tokens),
            SUM(usage.output_tokens),
            SUM(usage.cached_input_tokens),
            SUM(usage.reasoning_output_tokens),
            SUM(usage.cache_write_input_tokens)
        FROM ({BuildCodexResponseUsageSql()}) AS usage
        WHERE {filter}
        GROUP BY usage.session_id, COALESCE(usage.turn_id, '');
        """;

    private static async Task ReadTurnTotalsAsync(
        SqliteCommand command,
        HashSet<(string ThreadId, string TurnId)>? wanted,
        Dictionary<(string, string), TokenScope.Core.T3Code.CodexTurnLedgerTotals> result,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (reader.GetString(0), reader.GetString(1));
            if (wanted is not null && !wanted.Contains(key))
            {
                continue;
            }

            var models = reader.IsDBNull(5)
                ? Array.Empty<string>()
                : reader.GetString(5).Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Order(StringComparer.Ordinal).ToArray();
            result[key] = new TokenScope.Core.T3Code.CodexTurnLedgerTotals(
                key.Item1,
                key.Item2,
                reader.GetInt32(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                models,
                reader.IsDBNull(6) ? "root" : reader.GetString(6))
            {
                InputTokens = reader.GetInt64(7),
                OutputTokens = reader.GetInt64(8),
                CachedInputTokens = reader.GetInt64(9),
                ReasoningTokens = reader.GetInt64(10),
                CacheWriteTokens = reader.GetInt64(11)
            };
        }
    }

    private const string OversizedKindRereadKey = "response_ledger.oversized_kind_reread.v1";

    /// <summary>
    /// Once: files read before over-long lines were told apart by their kind go back to their first byte and are read
    /// again, so that a skipped compaction history no longer counts as unread. Responses, turns and markers are
    /// inserted once and stay as they are. The rows stay too, with a new time: a kept forecast looks at them again.
    /// A file that is gone keeps its position.
    /// </summary>
    internal async Task<int> RereadOversizedResponseSourcesOnceAsync(CancellationToken cancellationToken = default)
    {
        await FlushSourceProgressAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        AddParameter(command, "$key", OversizedKindRereadKey);
        command.CommandText = "SELECT 1 FROM settings WHERE key = $key;";
        if (await command.ExecuteScalarAsync(cancellationToken) is not null) return 0;

        var paths = new List<string>();
        command.CommandText = "SELECT source_path FROM codex_response_ledger_sources WHERE oversized_lines_skipped > 0;";
        await using (var row = await command.ExecuteReaderAsync(cancellationToken))
            while (await row.ReadAsync(cancellationToken))
                if (File.Exists(row.GetString(0))) paths.Add(row.GetString(0));

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        command.Transaction = transaction;
        AddParameter(command, "$value", $"files={paths.Count}");
        AddParameter(command, "$now", DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        command.CommandText = "INSERT INTO settings (key, value, updated_at) VALUES ($key, $value, $now) ON CONFLICT(key) DO NOTHING;";
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) return 0;
        var path = command.CreateParameter();
        path.ParameterName = "$path";
        command.Parameters.Add(path);
        command.CommandText = "UPDATE codex_response_ledger_sources SET byte_offset = 0, file_length = 0, completed = 0, updated_at = $now WHERE source_path = $path;";
        foreach (var one in paths)
        {
            path.Value = one;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return paths.Count;
    }

    internal async Task<long> GetCodexResponseLedgerOversizedLinesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(SUM(oversized_lines_skipped), 0) FROM codex_response_ledger_sources;";
        return (await AddWaitingResponseRowsAsync(
            async () => [Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken))],
            static row => row.OversizedLinesSkipped))[0];
    }

    internal async Task<CodexResponseLedgerCounts> GetCodexResponseLedgerCountsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN usage.model IS NOT NULL THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(usage.is_compaction), 0),
                COALESCE(SUM(CASE WHEN usage.variant_count > 1 THEN 1 ELSE 0 END), 0),
                MIN(usage.observed_at),
                MAX(usage.observed_at)
            FROM ({BuildCodexResponseUsageSql()}) AS usage;
            """;
        var counts = new CodexResponseLedgerCounts();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                counts.Responses = reader.GetInt64(0);
                counts.WithModel = reader.GetInt64(1);
                counts.Compactions = reader.GetInt64(2);
                counts.ConflictingIds = reader.GetInt64(3);
                counts.First = reader.IsDBNull(4) ? null : ParseStoredTimestamp(reader.GetString(4));
                counts.Last = reader.IsDBNull(5) ? null : ParseStoredTimestamp(reader.GetString(5));
            }
        }

        await using var sources = connection.CreateCommand();
        sources.CommandText =
            """
            SELECT COALESCE(SUM(records_invalid), 0),
                   COALESCE(SUM(copied_prefix_lines_skipped), 0),
                   COALESCE(SUM(records_foreign_thread), 0),
                   COALESCE(SUM(oversized_lines_skipped), 0)
            FROM codex_response_ledger_sources;
            """;
        var totals = await AddWaitingResponseRowsAsync(async () =>
        {
            await using var reader = await sources.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return [reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)];
        }, static row => row.RecordsInvalid, static row => row.CopiedPrefixLinesSkipped,
            static row => row.RecordsForeignThread, static row => row.OversizedLinesSkipped);
        (counts.Invalid, counts.Copied, counts.Foreign, counts.Oversized) = (totals[0], totals[1], totals[2], totals[3]);
        return counts;
    }

    /// <summary>
    /// Per local day × model × service tier totals from the response ledger,
    /// and, separately, the exact legacy samples that no scanned rollout
    /// covers (pre-record rollouts and rollouts compressed before they were
    /// scanned). The two parts never overlap and are never summed here.
    /// </summary>
    internal async Task<(IReadOnlyList<CodexResponseLedgerDailyRow> Rows, IReadOnlyList<CodexResponseLedgerDailyRow> Residual)>
        GetCodexResponseLedgerDailyAsync(
            DateTimeOffset from,
            DateTimeOffset to,
            TimeZoneInfo timeZone,
            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        var rows = new Dictionary<(string Day, string? Model, string? Tier), long[]>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                SELECT substr(usage.observed_at, 1, 13) AS utc_hour,
                       usage.model, usage.service_tier,
                       COUNT(*), SUM(usage.is_compaction),
                       SUM(usage.input_tokens), SUM(usage.cached_input_tokens),
                       SUM(usage.cache_write_input_tokens), SUM(usage.output_tokens),
                       SUM(usage.reasoning_output_tokens), SUM(usage.total_tokens)
                FROM ({BuildCodexResponseUsageSql()}) AS usage
                WHERE usage.observed_at >= $from AND usage.observed_at < $to
                GROUP BY utc_hour, usage.model, usage.service_tier;
                """;
            AddParameter(command, "$from", from.UtcDateTime.ToString("O"));
            AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var day = LocalDayOfUtcHour(reader.GetString(0), timeZone);
                var key = (day, reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
                if (!rows.TryGetValue(key, out var sums))
                {
                    rows[key] = sums = new long[8];
                }

                for (var index = 0; index < 8; index++)
                {
                    sums[index] += reader.GetInt64(index + 3);
                }
            }
        }

        var residual = new Dictionary<(string Day, string? Model, string? Tier), long[]>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                SELECT substr(samples.observed_at, 1, 13) AS utc_hour,
                       COUNT(*), 0,
                       SUM(samples.delta_input_tokens), SUM(samples.delta_cached_input_tokens),
                       SUM(samples.delta_cache_write_input_tokens), SUM(samples.delta_output_tokens),
                       SUM(samples.delta_reasoning_output_tokens), SUM(samples.delta_total_tokens)
                FROM token_samples AS samples
                WHERE samples.provider = 'codex'
                  AND samples.quality_epoch = $quality_epoch
                  AND samples.observed_at >= $from AND samples.observed_at < $to
                  AND {BuildCanonicalExactTokenEligibilitySql("samples")}
                  AND NOT EXISTS (
                      SELECT 1 FROM codex_response_ledger_sources AS residual_rs
                      WHERE {BuildCodexResponseSourceCoversSql("residual_rs", "samples")})
                GROUP BY utc_hour;
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(command, "$from", from.UtcDateTime.ToString("O"));
            AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = (LocalDayOfUtcHour(reader.GetString(0), timeZone), (string?)null, (string?)null);
                if (!residual.TryGetValue(key, out var sums))
                {
                    residual[key] = sums = new long[8];
                }

                for (var index = 0; index < 8; index++)
                {
                    sums[index] += reader.IsDBNull(index + 1) ? 0 : reader.GetInt64(index + 1);
                }
            }
        }

        return (ToDailyRows(rows), ToDailyRows(residual));
    }

    private static IReadOnlyList<CodexResponseLedgerDailyRow> ToDailyRows(
        Dictionary<(string Day, string? Model, string? Tier), long[]> source) =>
        source
            .OrderBy(static item => item.Key.Day, StringComparer.Ordinal)
            .ThenByDescending(static item => item.Value[7])
            .Select(static item => new CodexResponseLedgerDailyRow(
                item.Key.Day,
                item.Key.Model,
                item.Key.Tier,
                item.Value[0],
                item.Value[1],
                item.Value[2],
                item.Value[3],
                item.Value[4],
                item.Value[5],
                item.Value[6],
                item.Value[7]))
            .ToList();

    private static string LocalDayOfUtcHour(string utcHour, TimeZoneInfo timeZone)
    {
        var instant = DateTime.ParseExact(
            utcHour,
            "yyyy-MM-dd'T'HH",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return TimeZoneInfo.ConvertTimeFromUtc(instant, timeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset ParseStoredTimestamp(string value) =>
        DateTimeOffset.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}

internal sealed class CodexResponseLedgerCounts
{
    public long Responses { get; set; }
    public long WithModel { get; set; }
    public long Compactions { get; set; }
    public long ConflictingIds { get; set; }
    public long Invalid { get; set; }
    public long Copied { get; set; }
    public long Foreign { get; set; }
    public long Oversized { get; set; }
    public DateTimeOffset? First { get; set; }
    public DateTimeOffset? Last { get; set; }
}
