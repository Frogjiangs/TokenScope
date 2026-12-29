using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

/// <summary>
/// Resume point of the rate-limit observation scan for one rollout file
/// (bookkeeping table <c>codex_rate_limit_scan_files</c>; mutable, not part of
/// the append-only observation ledger).
/// </summary>
public sealed record CodexRateLimitScanCheckpoint
{
    public long FileId { get; init; }

    public required string SourcePath { get; init; }

    public required string RootKind { get; init; }

    public required string Format { get; init; }

    public long FileLength { get; init; }

    public DateTimeOffset LastWriteUtc { get; init; }

    public long DecodedOffset { get; init; }

    public long LinesConsumed { get; init; }

    public string? ContinuityFingerprint { get; init; }

    public string? ThreadId { get; init; }

    public string? PageId { get; init; }

    public string? ForkedFromThreadId { get; init; }

    public long? ForkedFromOrdinalExclusive { get; init; }

    public string? IdentityWarning { get; init; }

    public long TokenCountEvents { get; init; }

    public long RateLimitObservations { get; init; }

    public long NullRateLimits { get; init; }

    public long InsertedObservations { get; init; }

    public long ParseErrors { get; init; }

    public long OversizedLines { get; init; }

    public long Restarts { get; init; }

    public required string State { get; init; }

    public string? LastError { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Storage of contract v0.3 (REVIEW\contracts\codex-rate-limit-observations.md):
/// <c>codex_rate_limit_observations</c> and <c>codex_rate_limit_account_links</c>
/// are append-only — written with INSERT OR IGNORE only, never updated or
/// deleted; corrections are new <c>revokes</c> links.
/// </summary>
public sealed partial class TelemetryRepository
{
    public const string CodexRateLimitObservationsTable = "codex_rate_limit_observations";
    public const string CodexRateLimitAccountLinksTable = "codex_rate_limit_account_links";
    public const string CodexRateLimitScanFilesTable = "codex_rate_limit_scan_files";
    public const string CodexRateLimitScopesView = "codex_rate_limit_observation_scopes_v2";

    private const string CodexRateLimitObservationColumns =
        """
        source_event_key, equivalence_key, source, thread_id, page_id, origin_thread_id,
        event_ordinal, line_number, line_offset, collection_item, first_event_key, first_scan_file_id,
        observed_at, observed_at_raw, fetched_at, ingested_at, limit_id, limit_name, plan_type,
        primary_used_percent, primary_window_minutes, primary_resets_at_unix,
        secondary_used_percent, secondary_window_minutes, secondary_resets_at_unix,
        credits_balance_text, credits_balance_e10, credits_has_credits, credits_unlimited,
        rate_limit_reached_type, spend_control_reached_json, individual_limit_json,
        extra_json, parse_warnings
        """;

    // An active link asserts an account for an observation directly or for the
    // observations of one rollout file identity (thread|page) from a position
    // onwards, and has not been revoked by a later link.
    private const string CodexRateLimitScopePredicate =
        """
        ((a.scope_kind = 'observation' AND a.scope_ref = o.source_event_key)
             OR (a.scope_kind = 'thread_page' AND a.scope_ref = o.thread_id || '|' || COALESCE(o.page_id, '')
                 AND (a.effective_from_ordinal IS NULL OR o.event_ordinal >= a.effective_from_ordinal)))
        """;

    // A closed singleton range is equality. It still seeks when ANALYZE has seen
    // only null revocation targets and estimates an equality would match every link.
    private const string CodexRateLimitActiveLinkPredicate =
        $"""
        a.relation = 'asserts'
        AND NOT EXISTS (
            SELECT 1 FROM codex_rate_limit_account_links AS r
            WHERE r.relation = 'revokes' AND r.revokes_link_key BETWEEN a.link_key AND a.link_key)
        AND {CodexRateLimitScopePredicate}
        """;

    private sealed record CodexObservationLayoutCache(
        int LayoutVersion,
        WeakReference<SQLitePCL.sqlite3>? ConnectionHandle,
        DatabaseFileStamp? FileStamp,
        long PoolClearGeneration);

    private CodexObservationLayoutCache? _codexRateLimitObservationLayout;

    // Deterministic test hook invoked inside the write transaction after Ensure has
    // confirmed a layout version, before the INSERT columns are chosen.
    internal Func<CancellationToken, Task>? BeforeCodexRateLimitObservationInsertAsync { get; set; }

    private static bool IsSameDatabaseFileForLayout(DatabaseFileStamp previous, DatabaseFileStamp current)
    {
        if (current.Length < previous.Length)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return previous.WindowsIdentity is not null
                && current.WindowsIdentity is not null
                && string.Equals(previous.WindowsIdentity, current.WindowsIdentity, StringComparison.Ordinal)
                && previous.CreationUtcTicks == current.CreationUtcTicks
                && previous.SqliteChangeCounter is { } previousCounter
                && current.SqliteChangeCounter is { } currentCounter
                && currentCounter >= previousCounter
                && previous.SqliteSchemaCookie is { } previousCookie
                && current.SqliteSchemaCookie is { } currentCookie
                && currentCookie == previousCookie;
        }

        return current.LastWriteUtcTicks >= previous.LastWriteUtcTicks;
    }

    public Task EnsureCodexRateLimitObservationSchemaAsync(
        CancellationToken cancellationToken = default) =>
        EnsureCodexRateLimitObservationSchemaVersionAsync(cancellationToken);

    internal async Task<int> EnsureCodexRateLimitObservationSchemaVersionAsync(
        CancellationToken cancellationToken = default)
    {
        var poolClearGeneration = Volatile.Read(ref _databasePoolClearGeneration);
        var currentStamp = TryReadDatabaseFileStamp();
        var cachedLayout = Volatile.Read(ref _codexRateLimitObservationLayout);
        if (cachedLayout is not null
            && cachedLayout.LayoutVersion != 0
            && cachedLayout.PoolClearGeneration == poolClearGeneration
            && IsHandleAlive(cachedLayout.ConnectionHandle)
            && currentStamp is { } stamp
            && cachedLayout.FileStamp is { } cachedStamp
            && IsSameDatabaseFileForLayout(cachedStamp, stamp))
        {
            return cachedLayout.LayoutVersion;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CodexRateLimitPackedTableSql;
        await command.ExecuteNonQueryAsync(cancellationToken);

        // v0.2 ran on sandboxes before this layout. Leave any such ledger
        // and its indexes intact; the first release starts on a pristine DB.
        command.CommandText = """
            SELECT COUNT(*) FROM pragma_table_xinfo('codex_rate_limit_observations') WHERE name = '_observed_ms';
            """;
        var packed = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
        if (packed)
        {
            command.CommandText = CodexRateLimitPackedIndexSql;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        command.CommandText =
            $"""
            CREATE TABLE IF NOT EXISTS codex_rate_limit_account_links (
                link_key               TEXT PRIMARY KEY,
                scope_kind             TEXT NOT NULL,
                scope_ref              TEXT NOT NULL,
                effective_from_ordinal INTEGER,
                account_scope_hash     TEXT NOT NULL,
                evidence_type          TEXT NOT NULL,
                evidence_ref           TEXT,
                evidence_observed_at   TEXT,
                relation               TEXT NOT NULL,
                revokes_link_key       TEXT,
                recorded_at            TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crlal_scope
                ON codex_rate_limit_account_links(scope_kind, scope_ref);
            CREATE INDEX IF NOT EXISTS ix_crlal_revokes
                ON codex_rate_limit_account_links(revokes_link_key);
            CREATE INDEX IF NOT EXISTS ix_crlal_revokes_nonnull
                ON codex_rate_limit_account_links(revokes_link_key)
                WHERE revokes_link_key IS NOT NULL;
            CREATE TABLE IF NOT EXISTS codex_rate_limit_scan_files (
                file_id                       INTEGER PRIMARY KEY,
                source_path                   TEXT NOT NULL COLLATE NOCASE UNIQUE,
                root_kind                     TEXT NOT NULL,
                format                        TEXT NOT NULL,
                file_length                   INTEGER NOT NULL,
                last_write_utc                TEXT NOT NULL,
                decoded_offset                INTEGER NOT NULL,
                lines_consumed                INTEGER NOT NULL,
                continuity_fingerprint        TEXT,
                thread_id                     TEXT,
                page_id                       TEXT,
                forked_from_thread_id         TEXT,
                forked_from_ordinal_exclusive INTEGER,
                identity_warning              TEXT,
                token_count_events            INTEGER NOT NULL,
                rate_limit_observations       INTEGER NOT NULL,
                null_rate_limits              INTEGER NOT NULL,
                inserted_observations         INTEGER NOT NULL,
                parse_errors                  INTEGER NOT NULL,
                oversized_lines               INTEGER NOT NULL,
                restarts                      INTEGER NOT NULL,
                state                         TEXT NOT NULL,
                last_error                    TEXT,
                updated_at                    TEXT NOT NULL
            );
            CREATE VIEW IF NOT EXISTS codex_rate_limit_observation_scopes_v2 AS
            SELECT
                s.source_event_key,
                CASE WHEN s.account_count = 1 THEN s.account_min END AS account_scope_hash,
                CASE WHEN s.account_count = 0 THEN 'unscoped'
                     WHEN s.account_count = 1 THEN 'scoped'
                     ELSE 'conflict' END AS account_state,
                s.evidence_types,
                s.equivalence_key || '|' ||
                    CASE WHEN s.account_count = 1 THEN s.account_min
                         ELSE 'unscoped:' || COALESCE(s.origin_thread_id, s.source_event_key) END
                    AS analysis_group_key
            FROM (
                SELECT
                    o.source_event_key,
                    o.equivalence_key,
                    o.origin_thread_id,
                    (SELECT COUNT(DISTINCT a.account_scope_hash) FROM codex_rate_limit_account_links AS a
                     WHERE {CodexRateLimitActiveLinkPredicate}) AS account_count,
                    (SELECT MIN(a.account_scope_hash) FROM codex_rate_limit_account_links AS a
                     WHERE {CodexRateLimitActiveLinkPredicate}) AS account_min,
                    (SELECT GROUP_CONCAT(DISTINCT a.evidence_type) FROM codex_rate_limit_account_links AS a
                     WHERE {CodexRateLimitActiveLinkPredicate}) AS evidence_types
                FROM codex_rate_limit_observations AS o
            ) AS s;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var layoutVersion = packed ? 3 : 2;
        Volatile.Write(
            ref _codexRateLimitObservationLayout,
            new CodexObservationLayoutCache(
                layoutVersion,
                CaptureHandle(connection),
                TryReadDatabaseFileStamp(),
                poolClearGeneration));
        return layoutVersion;
    }

    /// <summary>INSERT OR IGNORE in one transaction; returns the number of new rows.</summary>
    public async Task<int> InsertCodexRateLimitObservationsAsync(
        IReadOnlyList<CodexRateLimitObservation> observations,
        CancellationToken cancellationToken = default)
    {
        if (observations.Count == 0)
        {
            return 0;
        }

        var layoutVersion = await EnsureCodexRateLimitObservationSchemaVersionAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var inserted = await InsertCodexRateLimitObservationsCoreAsync(
            connection, transaction, observations, layoutVersion, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (inserted > 0) MarkCodexCommitted();
        return inserted;
    }

    /// <summary>INSERT OR IGNORE of account links (append-only); returns the number of new rows.</summary>
    public async Task<int> InsertCodexRateLimitAccountLinksAsync(
        IReadOnlyList<CodexRateLimitAccountLink> links,
        CancellationToken cancellationToken = default)
    {
        if (links.Count == 0)
        {
            return 0;
        }

        await EnsureCodexRateLimitObservationSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var inserted = await InsertCodexRateLimitAccountLinksCoreAsync(connection, transaction, links, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (inserted > 0) MarkCodexCommitted();
        return inserted;
    }

    /// <summary>
    /// Observations with <c>from &lt;= observed_at &lt; to</c>, oldest first, with the
    /// resolved account scope and analysis group key of contract v0.2 §4.2. Empty
    /// when the table does not exist yet.
    /// </summary>
    public async Task<IReadOnlyList<CodexRateLimitObservation>> GetCodexRateLimitObservationsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? limitId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (!await CodexRateLimitSchemaObjectExistsAsync(connection, CodexRateLimitScopesView, cancellationToken))
        {
            return Array.Empty<CodexRateLimitObservation>();
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT o.source_event_key, o.equivalence_key, o.source, o.thread_id, o.page_id, o.origin_thread_id,
                   o.event_ordinal, o.line_number, o.line_offset, o.collection_item, o.first_event_key, o.first_scan_file_id,
                   o.observed_at, o.observed_at_raw, o.fetched_at, o.ingested_at, o.limit_id, o.limit_name, o.plan_type,
                   o.primary_used_percent, o.primary_window_minutes, o.primary_resets_at_unix,
                   o.secondary_used_percent, o.secondary_window_minutes, o.secondary_resets_at_unix,
                   o.credits_balance_text, o.credits_balance_e10, o.credits_has_credits, o.credits_unlimited,
                   o.rate_limit_reached_type, o.spend_control_reached_json, o.individual_limit_json,
                   o.extra_json, o.parse_warnings,
                   s.account_scope_hash, s.account_state, s.analysis_group_key
            FROM codex_rate_limit_observations AS o
            JOIN codex_rate_limit_observation_scopes_v2 AS s ON s.source_event_key = o.source_event_key
            WHERE o.observed_at >= $from
              AND o.observed_at < $to
              AND ($limit_id IS NULL OR o.limit_id = $limit_id)
            ORDER BY o.observed_at, o.source, o.source_event_key;
            """;
        AddParameter(command, "$from", CodexRateLimitObservationExtractor.FormatUtcMilliseconds(from));
        AddParameter(command, "$to", CodexRateLimitObservationExtractor.FormatUtcMilliseconds(to));
        AddParameter(command, "$limit_id", limitId);
        var results = new List<CodexRateLimitObservation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadCodexRateLimitObservation(reader) with
            {
                AccountScopeHash = reader.IsDBNull(34) ? null : reader.GetString(34),
                AccountState = reader.IsDBNull(35) ? null : reader.GetString(35),
                AnalysisGroupKey = reader.IsDBNull(36) ? null : reader.GetString(36)
            });
        }

        return results;
    }

    private const string CodexRateLimitScanFileSql = """
        SELECT file_id, source_path, root_kind, format, file_length, last_write_utc, decoded_offset,
               lines_consumed, continuity_fingerprint, thread_id, page_id, forked_from_thread_id,
               forked_from_ordinal_exclusive, identity_warning, token_count_events, rate_limit_observations,
               null_rate_limits, inserted_observations, parse_errors, oversized_lines, restarts,
               state, last_error, updated_at
        FROM codex_rate_limit_scan_files
        """;

    internal Task<Dictionary<string, CodexRateLimitScanCheckpoint>> GetCodexRateLimitScanCheckpointsAsync(
        CancellationToken cancellationToken) =>
        ReadPositionsAsync(() => QueryCodexRateLimitScanCheckpointsAsync(cancellationToken));

    private async Task<Dictionary<string, CodexRateLimitScanCheckpoint>> QueryCodexRateLimitScanCheckpointsAsync(
        CancellationToken cancellationToken)
    {
        await EnsureCodexRateLimitObservationSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = CodexRateLimitScanFileSql;
        var results = new Dictionary<string, CodexRateLimitScanCheckpoint>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var checkpoint = ReadCodexRateLimitScanCheckpoint(reader);
            results[checkpoint.SourcePath] = _progress.Read(SourceProgressBuffer.Observations, checkpoint.SourcePath,
                SourceProgressBuffer.Position, checkpoint, locked: false)!;
        }

        return results;
    }

    private static async Task<CodexRateLimitScanCheckpoint?> ReadStoredRateLimitScanFileAsync(
        SqliteConnection connection, SqliteTransaction transaction, string path, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CodexRateLimitScanFileSql + " WHERE source_path = $path;";
        AddParameter(command, "$path", path);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCodexRateLimitScanCheckpoint(reader) : null;
    }

    private static CodexRateLimitScanCheckpoint ReadCodexRateLimitScanCheckpoint(SqliteDataReader reader)
    {
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        return new CodexRateLimitScanCheckpoint
        {
            FileId = reader.GetInt64(0),
            SourcePath = reader.GetString(1),
            RootKind = reader.GetString(2),
            Format = reader.GetString(3),
            FileLength = reader.GetInt64(4),
            LastWriteUtc = ParseRoundTrip(reader.GetString(5)),
            DecodedOffset = reader.GetInt64(6),
            LinesConsumed = reader.GetInt64(7),
            ContinuityFingerprint = Text(8),
            ThreadId = Text(9),
            PageId = Text(10),
            ForkedFromThreadId = Text(11),
            ForkedFromOrdinalExclusive = reader.IsDBNull(12) ? null : reader.GetInt64(12),
            IdentityWarning = Text(13),
            TokenCountEvents = reader.GetInt64(14),
            RateLimitObservations = reader.GetInt64(15),
            NullRateLimits = reader.GetInt64(16),
            InsertedObservations = reader.GetInt64(17),
            ParseErrors = reader.GetInt64(18),
            OversizedLines = reader.GetInt64(19),
            Restarts = reader.GetInt64(20),
            State = reader.GetString(21),
            LastError = Text(22),
            UpdatedAt = ParseRoundTrip(reader.GetString(23))
        };
    }

    /// <summary>
    /// Inserts one chunk of observations and account links (INSERT OR IGNORE) and
    /// stores the file's resume point in the same transaction, so the resume
    /// point never passes rows that were not committed. Returns the checkpoint
    /// with its file id and the counts of new rows.
    /// </summary>
    internal async Task<(CodexRateLimitScanCheckpoint Checkpoint, int InsertedObservations, int InsertedLinks)>
        PublishCodexRateLimitScanChunkAsync(
            IReadOnlyList<CodexRateLimitObservation> observations,
            IReadOnlyList<CodexRateLimitAccountLink> links,
            CodexRateLimitScanCheckpoint checkpoint,
            CancellationToken cancellationToken)
    {
        var layoutVersion = await EnsureCodexRateLimitObservationSchemaVersionAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        var insertedObservations = await InsertCodexRateLimitObservationsCoreAsync(
            connection, transaction, observations, layoutVersion, cancellationToken);
        var insertedLinks = await InsertCodexRateLimitAccountLinksCoreAsync(connection, transaction, links, cancellationToken);
        var next = checkpoint with { InsertedObservations = checkpoint.InsertedObservations + insertedObservations };
        var known = !HoldsSourceProgress || checkpoint.FileId == 0 ? null
            : _progress.Read(SourceProgressBuffer.Observations, checkpoint.SourcePath, SourceProgressBuffer.Position,
                await ReadStoredRateLimitScanFileAsync(connection, transaction, checkpoint.SourcePath, cancellationToken), locked: true);
        var positionWaits = known?.SourcePath == checkpoint.SourcePath && MayWait(known, next);
        if (!positionWaits)
            next = next with { FileId = await UpsertCodexRateLimitScanFileCoreAsync(connection, transaction, next, cancellationToken) };
        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken),
            SourceProgressBuffer.Observations, checkpoint.SourcePath,
            positionWaits ? [(SourceProgressBuffer.Position, known!, next)] : []);
        if (insertedObservations > 0 || insertedLinks > 0) MarkCodexCommitted();
        return (next, insertedObservations, insertedLinks);
    }

    /// <summary>Creates or refreshes the bookkeeping row of a file and returns its id.</summary>
    internal async Task<CodexRateLimitScanCheckpoint> SaveCodexRateLimitScanFileAsync(
        CodexRateLimitScanCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        await EnsureCodexRateLimitObservationSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        var fileId = await UpsertCodexRateLimitScanFileCoreAsync(connection, transaction, checkpoint, cancellationToken);
        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken),
            SourceProgressBuffer.Observations, checkpoint.SourcePath);
        return checkpoint with { FileId = fileId };
    }

    private static async Task<long> UpsertCodexRateLimitScanFileCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CodexRateLimitScanCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO codex_rate_limit_scan_files (
                source_path, root_kind, format, file_length, last_write_utc, decoded_offset, lines_consumed,
                continuity_fingerprint, thread_id, page_id, forked_from_thread_id, forked_from_ordinal_exclusive,
                identity_warning, token_count_events, rate_limit_observations, null_rate_limits,
                inserted_observations, parse_errors, oversized_lines, restarts, state, last_error, updated_at
            ) VALUES (
                $source_path, $root_kind, $format, $file_length, $last_write_utc, $decoded_offset, $lines_consumed,
                $continuity_fingerprint, $thread_id, $page_id, $forked_from_thread_id, $forked_from_ordinal_exclusive,
                $identity_warning, $token_count_events, $rate_limit_observations, $null_rate_limits,
                $inserted_observations, $parse_errors, $oversized_lines, $restarts, $state, $last_error, $updated_at
            )
            ON CONFLICT(source_path) DO UPDATE SET
                root_kind = excluded.root_kind, format = excluded.format, file_length = excluded.file_length,
                last_write_utc = excluded.last_write_utc, decoded_offset = excluded.decoded_offset,
                lines_consumed = excluded.lines_consumed, continuity_fingerprint = excluded.continuity_fingerprint,
                thread_id = excluded.thread_id, page_id = excluded.page_id,
                forked_from_thread_id = excluded.forked_from_thread_id,
                forked_from_ordinal_exclusive = excluded.forked_from_ordinal_exclusive,
                identity_warning = excluded.identity_warning, token_count_events = excluded.token_count_events,
                rate_limit_observations = excluded.rate_limit_observations,
                null_rate_limits = excluded.null_rate_limits, inserted_observations = excluded.inserted_observations,
                parse_errors = excluded.parse_errors, oversized_lines = excluded.oversized_lines,
                restarts = excluded.restarts, state = excluded.state, last_error = excluded.last_error,
                updated_at = excluded.updated_at
            RETURNING file_id;
            """;
        AddParameter(command, "$source_path", checkpoint.SourcePath);
        AddParameter(command, "$root_kind", checkpoint.RootKind);
        AddParameter(command, "$format", checkpoint.Format);
        AddParameter(command, "$file_length", checkpoint.FileLength);
        AddParameter(command, "$last_write_utc", checkpoint.LastWriteUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$decoded_offset", checkpoint.DecodedOffset);
        AddParameter(command, "$lines_consumed", checkpoint.LinesConsumed);
        AddParameter(command, "$continuity_fingerprint", checkpoint.ContinuityFingerprint);
        AddParameter(command, "$thread_id", checkpoint.ThreadId);
        AddParameter(command, "$page_id", checkpoint.PageId);
        AddParameter(command, "$forked_from_thread_id", checkpoint.ForkedFromThreadId);
        AddParameter(command, "$forked_from_ordinal_exclusive", checkpoint.ForkedFromOrdinalExclusive);
        AddParameter(command, "$identity_warning", checkpoint.IdentityWarning);
        AddParameter(command, "$token_count_events", checkpoint.TokenCountEvents);
        AddParameter(command, "$rate_limit_observations", checkpoint.RateLimitObservations);
        AddParameter(command, "$null_rate_limits", checkpoint.NullRateLimits);
        AddParameter(command, "$inserted_observations", checkpoint.InsertedObservations);
        AddParameter(command, "$parse_errors", checkpoint.ParseErrors);
        AddParameter(command, "$oversized_lines", checkpoint.OversizedLines);
        AddParameter(command, "$restarts", checkpoint.Restarts);
        AddParameter(command, "$state", checkpoint.State);
        AddParameter(command, "$last_error", checkpoint.LastError);
        AddParameter(command, "$updated_at", checkpoint.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private async Task<int> InsertCodexRateLimitObservationsCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<CodexRateLimitObservation> observations,
        int confirmedLayoutVersion,
        CancellationToken cancellationToken)
    {
        if (observations.Count == 0)
        {
            return 0;
        }

        string[] names =
        [
            "$source_event_key", "$equivalence_key", "$source", "$thread_id", "$page_id", "$origin_thread_id",
            "$event_ordinal", "$line_number", "$line_offset", "$collection_item", "$first_event_key", "$first_scan_file_id",
            "$observed_at", "$observed_at_raw", "$fetched_at", "$ingested_at", "$limit_id", "$limit_name", "$plan_type",
            "$primary_used_percent", "$primary_window_minutes", "$primary_resets_at_unix",
            "$secondary_used_percent", "$secondary_window_minutes", "$secondary_resets_at_unix",
            "$credits_balance_text", "$credits_balance_e10", "$credits_has_credits", "$credits_unlimited",
            "$rate_limit_reached_type", "$spend_control_reached_json", "$individual_limit_json",
            "$extra_json", "$parse_warnings"
        ];
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (BeforeCodexRateLimitObservationInsertAsync is { } beforeInsert)
        {
            await beforeInsert(cancellationToken);
        }

        var layoutVersion = await ResolveCodexRateLimitObservationLayoutVersionAsync(
            command, confirmedLayoutVersion, cancellationToken);
        var packed = layoutVersion == 3;
        command.CommandText = packed
            ? $"INSERT OR IGNORE INTO codex_rate_limit_observations ({CodexRateLimitPackedColumns}) VALUES ({CodexRateLimitPackedValues});"
            : $"INSERT OR IGNORE INTO codex_rate_limit_observations ({CodexRateLimitObservationColumns}) VALUES ({string.Join(", ", names)});";
        foreach (var name in names)
        {
            command.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        var inserted = 0;
        foreach (var o in observations)
        {
            object?[] values =
            [
                o.SourceEventKey, o.EquivalenceKey, o.Source, o.ThreadId, o.PageId, o.OriginThreadId,
                o.EventOrdinal, o.LineNumber, o.LineOffset, o.CollectionItem, o.FirstEventKey, o.FirstScanFileId,
                CodexRateLimitObservationExtractor.FormatUtcMilliseconds(o.ObservedAt),
                o.ObservedAtRaw,
                o.FetchedAt is { } fetched ? CodexRateLimitObservationExtractor.FormatUtcMilliseconds(fetched) : null,
                CodexRateLimitObservationExtractor.FormatUtcMilliseconds(o.IngestedAt),
                o.LimitId, o.LimitName, o.PlanType,
                o.PrimaryUsedPercent, o.PrimaryWindowMinutes, o.PrimaryResetsAtUnix,
                o.SecondaryUsedPercent, o.SecondaryWindowMinutes, o.SecondaryResetsAtUnix,
                o.CreditsBalanceText, o.CreditsBalanceE10,
                o.CreditsHasCredits is { } hasCredits ? (hasCredits ? 1 : 0) : null,
                o.CreditsUnlimited is { } unlimited ? (unlimited ? 1 : 0) : null,
                o.RateLimitReachedType, o.SpendControlReachedJson, o.IndividualLimitJson,
                o.ExtraJson, o.ParseWarnings
            ];
            for (var index = 0; index < values.Length; index++)
            {
                command.Parameters[index].Value = values[index] ?? DBNull.Value;
            }

            inserted += await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return inserted;
    }

    private async Task<int> ResolveCodexRateLimitObservationLayoutVersionAsync(
        SqliteCommand command,
        int confirmedLayoutVersion,
        CancellationToken cancellationToken)
    {
        var shared = Volatile.Read(ref _codexRateLimitObservationLayout);
        var poolClearGeneration = Volatile.Read(ref _databasePoolClearGeneration);
        if (shared is not null
            && shared.LayoutVersion == confirmedLayoutVersion
            && shared.PoolClearGeneration == poolClearGeneration
            && IsHandleAlive(shared.ConnectionHandle))
        {
            return confirmedLayoutVersion;
        }

        // A concurrent history rebuild or pool clear can empty the shared cache
        // between Ensure and this INSERT. Re-probe the committed table layout on
        // this write transaction's own connection instead of guessing v2 columns.
        command.Parameters.Clear();
        command.CommandText = """
            SELECT COUNT(*) FROM pragma_table_xinfo('codex_rate_limit_observations') WHERE name = '_observed_ms';
            """;
        var packed = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
        return packed ? 3 : 2;
    }

    private static async Task<int> InsertCodexRateLimitAccountLinksCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<CodexRateLimitAccountLink> links,
        CancellationToken cancellationToken)
    {
        if (links.Count == 0)
        {
            return 0;
        }

        string[] names =
        [
            "$link_key", "$scope_kind", "$scope_ref", "$effective_from_ordinal", "$account_scope_hash",
            "$evidence_type", "$evidence_ref", "$evidence_observed_at", "$relation", "$revokes_link_key", "$recorded_at"
        ];
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR IGNORE INTO codex_rate_limit_account_links (
                link_key, scope_kind, scope_ref, effective_from_ordinal, account_scope_hash,
                evidence_type, evidence_ref, evidence_observed_at, relation, revokes_link_key, recorded_at
            ) VALUES (
                $link_key, $scope_kind, $scope_ref, $effective_from_ordinal, $account_scope_hash,
                $evidence_type, $evidence_ref, $evidence_observed_at, $relation, $revokes_link_key, $recorded_at
            );
            """;
        foreach (var name in names)
        {
            command.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        var inserted = 0;
        foreach (var link in links)
        {
            object?[] values =
            [
                link.LinkKey, link.ScopeKind, link.ScopeRef, link.EffectiveFromOrdinal, link.AccountScopeHash,
                link.EvidenceType, link.EvidenceRef,
                link.EvidenceObservedAt is { } evidenceAt ? CodexRateLimitObservationExtractor.FormatUtcMilliseconds(evidenceAt) : null,
                link.Relation, link.RevokesLinkKey,
                CodexRateLimitObservationExtractor.FormatUtcMilliseconds(link.RecordedAt)
            ];
            for (var index = 0; index < values.Length; index++)
            {
                command.Parameters[index].Value = values[index] ?? DBNull.Value;
            }

            inserted += await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return inserted;
    }

    private static CodexRateLimitObservation ReadCodexRateLimitObservation(SqliteDataReader reader)
    {
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        long? Integer(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
        double? Real(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
        bool? Flag(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;
        var fetched = Text(14);
        return new CodexRateLimitObservation
        {
            SourceEventKey = reader.GetString(0),
            EquivalenceKey = reader.GetString(1),
            Source = reader.GetString(2),
            ThreadId = Text(3),
            PageId = Text(4),
            OriginThreadId = Text(5),
            EventOrdinal = Integer(6),
            LineNumber = Integer(7),
            LineOffset = Integer(8),
            CollectionItem = Text(9),
            FirstEventKey = Text(10),
            FirstScanFileId = Integer(11),
            ObservedAt = CodexRateLimitObservationExtractor.ParseUtcMilliseconds(reader.GetString(12)),
            ObservedAtRaw = reader.GetString(13),
            FetchedAt = fetched is null ? null : CodexRateLimitObservationExtractor.ParseUtcMilliseconds(fetched),
            IngestedAt = CodexRateLimitObservationExtractor.ParseUtcMilliseconds(reader.GetString(15)),
            LimitId = Text(16),
            LimitName = Text(17),
            PlanType = Text(18),
            PrimaryUsedPercent = Real(19),
            PrimaryWindowMinutes = Integer(20),
            PrimaryResetsAtUnix = Integer(21),
            SecondaryUsedPercent = Real(22),
            SecondaryWindowMinutes = Integer(23),
            SecondaryResetsAtUnix = Integer(24),
            CreditsBalanceText = Text(25),
            CreditsBalanceE10 = Integer(26),
            CreditsHasCredits = Flag(27),
            CreditsUnlimited = Flag(28),
            RateLimitReachedType = Text(29),
            SpendControlReachedJson = Text(30),
            IndividualLimitJson = Text(31),
            ExtraJson = Text(32),
            ParseWarnings = Text(33)
        };
    }

    private static DateTimeOffset ParseRoundTrip(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static async Task<bool> CodexRateLimitSchemaObjectExistsAsync(
        SqliteConnection connection,
        string name,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = $name LIMIT 1;";
        AddParameter(command, "$name", name);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }
}
