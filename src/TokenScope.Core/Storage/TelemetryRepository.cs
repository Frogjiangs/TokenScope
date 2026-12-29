using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using TokenScope.Core.Accounting;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public enum TokenSampleWriteOutcome
{
    Applied,
    Duplicate,
    SemanticConflict
}

internal sealed record TokenSampleBatchItem(
    TokenSample Sample,
    bool Persist, long LineEnd = 0);

internal sealed record TokenSampleBatchWriteResult(
    int SamplesChanged,
    int ExactSamplesChanged,
    TokenSample? SemanticConflict);

internal sealed class HistoryCandidateChangedException
    : InvalidOperationException;

public sealed partial class TelemetryRepository
{
    internal const int CurrentSchemaVersion = 12;
    public const int CurrentQualityEpoch = 1;
    public const int CurrentHistoryReplayContract =
        TokenAccountingContract.HistoryReplayVersion;

    private static string BuildCanonicalExactTokenEligibilitySql(
        string tokenAlias)
    {
        return TokenAccountingContract.BuildCanonicalExactEligibilitySql(
            tokenAlias);
    }

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly string _readOnlyConnectionString;
    private readonly Func<string, long?> _availableFreeSpaceReader;
    private readonly BackgroundMaintenanceCoordinator? _maintenanceCoordinator;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private static readonly TimeSpan AccountingDiagnosticMinimumInterval =
        TimeSpan.FromSeconds(30);
    private const int WalAutoCheckpointPages = 8192;
    private long _lastAccountingDiagnosticTimestamp;
    private int _accountingDiagnosticDeferred;

    internal ISnapshotRevisionTracker? SnapshotRevisions { get; set; }

    internal TelemetryRepository(string databasePath, ISnapshotRevisionTracker? snapshotRevisions,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator = null)
        : this(databasePath, availableFreeSpaceReader: null, maintenanceCoordinator)
    {
        SnapshotRevisions = snapshotRevisions;
    }

    private void MarkCodexCommitted()
    {
        MarkForecastInputCommitted();
        SnapshotRevisions?.Advance(SnapshotSource.Codex);
    }

    private void MarkHistoryCommitted(bool codexChanged)
    {
        if (codexChanged) MarkForecastInputCommitted();
        SnapshotRevisions?.Advance(codexChanged
            ? SnapshotSource.Codex | SnapshotSource.Backfill : SnapshotSource.Backfill);
    }

    public TelemetryRepository(
        string databasePath,
        Func<string, long?>? availableFreeSpaceReader = null,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator = null)
    {
        var fullPath = Path.GetFullPath(databasePath);
        _databasePath = fullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
        _readOnlyConnectionString = new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        _availableFreeSpaceReader = availableFreeSpaceReader ?? ReadAvailableFreeSpace;
        _maintenanceCoordinator = maintenanceCoordinator;
        SourceProgressDelay = maintenanceCoordinator is null ? TimeSpan.Zero : ServiceSourceProgressDelay;
    }

    /// <summary>
    /// Releases only this database's idle pooled SQLite connections (both the
    /// primary ReadWriteCreate pool and the dedicated ReadOnly status pool).
    /// Connections that are currently executing remain valid and are disposed
    /// instead of returning to the old pool generation when they close.
    /// </summary>
    public void ClearIdleConnectionPool()
    {
        ClearPoolForConnectionString(_connectionString);
        ClearPoolForConnectionString(_readOnlyConnectionString);
        InvalidateDatabaseSessionCaches();
    }

    private static void ClearPoolForConnectionString(string connectionString)
    {
        using var poolMarker = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(poolMarker);
    }

    public async Task InitializeAsync(
        CancellationToken cancellationToken = default,
        bool runAccountingQualityDiagnostic = true)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var schemaVersion = 0;
        await using (var readVersion = connection.CreateCommand())
        {
            readVersion.CommandText = "PRAGMA user_version;";
            schemaVersion = Convert.ToInt32(
                await readVersion.ExecuteScalarAsync(cancellationToken));
        }

        if (schemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"TokenScope database schema {schemaVersion} is newer than supported version {CurrentSchemaVersion}.");
        }

        if (schemaVersion > 0 && schemaVersion < CurrentSchemaVersion)
        {
            var migrationPreflight = await GetMaintenancePreflightAsync(
                DatabaseMaintenanceOperations.Migration,
                cancellationToken);
            if (!migrationPreflight.IsReady)
            {
                throw new IOException(
                    "Database migration was blocked before configuring WAL or "
                    + "opening a write transaction because "
                    + migrationPreflight.Message);
            }
        }

        await using (var pragmaCommand = connection.CreateCommand())
        {
            pragmaCommand.CommandText =
                """
                PRAGMA journal_mode=WAL;
                PRAGMA foreign_keys=ON;
                PRAGMA busy_timeout=5000;
                PRAGMA secure_delete=ON;
                """;
            await pragmaCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (schemaVersion == CurrentSchemaVersion
            && await HasCurrentSchemaStartupContractAsync(
                connection,
                cancellationToken))
        {
            await UpgradeWriteIndexesAsync(connection, cancellationToken);
            await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
            await EnsureQuotaGuardsAsync(connection, cancellationToken);
            if (runAccountingQualityDiagnostic)
            {
                await WriteAccountingQualityDiagnosticAsync(
                    connection,
                    cancellationToken,
                    force: true);
                Volatile.Write(ref _accountingDiagnosticDeferred, 0);
            }
            else
            {
                Volatile.Write(ref _accountingDiagnosticDeferred, 1);
            }

            return;
        }

        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.Transaction = transaction;
            versionCommand.CommandText = "PRAGMA user_version;";
            schemaVersion =
                Convert.ToInt32(await versionCommand.ExecuteScalarAsync(cancellationToken));
            if (schemaVersion > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"TokenScope database schema {schemaVersion} is newer than supported version {CurrentSchemaVersion}.");
            }

            if (schemaVersion > 0 && schemaVersion < CurrentSchemaVersion)
            {
                var migrationPreflight = await GetMaintenancePreflightAsync(
                    DatabaseMaintenanceOperations.Migration,
                    cancellationToken);
                if (!migrationPreflight.IsReady)
                {
                    throw new IOException(
                        "Database migration was blocked after the transactional "
                        + "recheck and before schema writes because "
                        + migrationPreflight.Message);
                }
            }
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            CREATE TABLE IF NOT EXISTS sessions (
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                source_path TEXT NOT NULL,
                project_path TEXT,
                project_name TEXT,
                model TEXT,
                cli_version TEXT,
                started_at TEXT,
                last_event_at TEXT NOT NULL,
                input_tokens INTEGER NOT NULL DEFAULT 0,
                cached_input_tokens INTEGER NOT NULL DEFAULT 0,
                cache_write_input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0,
                reasoning_output_tokens INTEGER NOT NULL DEFAULT 0,
                total_tokens INTEGER NOT NULL DEFAULT 0,
                last_input_tokens INTEGER,
                last_cached_input_tokens INTEGER,
                last_cache_write_input_tokens INTEGER,
                last_output_tokens INTEGER,
                last_reasoning_output_tokens INTEGER,
                last_total_tokens INTEGER,
                context_window INTEGER,
                quota_used_percent REAL,
                quota_window_minutes INTEGER,
                quota_resets_at TEXT,
                plan_type TEXT,
                coverage TEXT NOT NULL,
                provenance TEXT NOT NULL,
                parent_session_id TEXT,
                session_kind TEXT NOT NULL DEFAULT 'root',
                thread_source TEXT,
                agent_nickname TEXT,
                agent_role TEXT,
                agent_path TEXT,
                agent_depth INTEGER,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (provider, session_id)
            );

            CREATE INDEX IF NOT EXISTS ix_sessions_last_event
                ON sessions(last_event_at DESC);

            CREATE TABLE IF NOT EXISTS token_samples (
                event_key TEXT PRIMARY KEY,
                raw_event_key TEXT,
                logical_event_key TEXT,
                token_ordinal INTEGER,
                semantic_fingerprint TEXT,
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_output_tokens INTEGER NOT NULL,
                total_tokens INTEGER NOT NULL,
                delta_input_tokens INTEGER,
                delta_cached_input_tokens INTEGER,
                delta_cache_write_input_tokens INTEGER,
                delta_output_tokens INTEGER,
                delta_reasoning_output_tokens INTEGER,
                delta_total_tokens INTEGER,
                is_baseline INTEGER NOT NULL,
                provenance TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS logical_token_conflicts (
                quality_epoch INTEGER NOT NULL,
                provider TEXT NOT NULL,
                logical_event_key TEXT NOT NULL,
                existing_fingerprint TEXT NOT NULL,
                incoming_fingerprint TEXT NOT NULL,
                incoming_raw_event_key TEXT,
                first_seen_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL,
                occurrences INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (
                    quality_epoch,
                    provider,
                    logical_event_key,
                    existing_fingerprint,
                    incoming_fingerprint
                )
            );

            CREATE INDEX IF NOT EXISTS ix_token_samples_time
                ON token_samples(observed_at);
            CREATE INDEX IF NOT EXISTS ix_token_samples_session_time
                ON token_samples(provider, session_id, observed_at);

            CREATE TABLE IF NOT EXISTS quota_samples (
                event_key TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                session_id TEXT,
                observed_at TEXT NOT NULL,
                window_name TEXT NOT NULL,
                used_percent REAL NOT NULL,
                window_minutes INTEGER,
                resets_at TEXT,
                plan_type TEXT,
                provenance TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'codex_jsonl',
                fetched_at TEXT,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS tool_events (
                event_key TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                tool_name TEXT NOT NULL,
                tool_namespace TEXT,
                call_id TEXT,
                duration_ms INTEGER,
                project_path TEXT,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS messages (
                event_key TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                project_path TEXT,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS ix_messages_time
                ON messages(observed_at DESC);
            CREATE INDEX IF NOT EXISTS ix_messages_session_time
                ON messages(provider, session_id, observed_at DESC);
            CREATE INDEX IF NOT EXISTS ix_messages_session_role_time
                ON messages(provider, session_id, role, observed_at);
            CREATE INDEX IF NOT EXISTS ix_messages_project_time
                ON messages(project_path, observed_at DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
                content,
                role UNINDEXED,
                provider UNINDEXED,
                session_id UNINDEXED,
                content='messages',
                content_rowid='rowid'
            );

            CREATE TRIGGER IF NOT EXISTS messages_ai AFTER INSERT ON messages BEGIN
                INSERT INTO messages_fts(rowid, content, role, provider, session_id)
                VALUES (new.rowid, new.content, new.role, new.provider, new.session_id);
            END;

            CREATE TRIGGER IF NOT EXISTS messages_ad AFTER DELETE ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, content, role, provider, session_id)
                VALUES ('delete', old.rowid, old.content, old.role, old.provider, old.session_id);
            END;

            CREATE TRIGGER IF NOT EXISTS messages_au AFTER UPDATE ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, content, role, provider, session_id)
                VALUES ('delete', old.rowid, old.content, old.role, old.provider, old.session_id);
                INSERT INTO messages_fts(rowid, content, role, provider, session_id)
                VALUES (new.rowid, new.content, new.role, new.provider, new.session_id);
            END;

            CREATE TABLE IF NOT EXISTS collector_checkpoints (
                source_path TEXT PRIMARY KEY,
                byte_offset INTEGER NOT NULL,
                file_length INTEGER NOT NULL,
                last_write_at TEXT NOT NULL,
                pending_reason TEXT,
                next_token_ordinal INTEGER,
                token_ordinal_contract TEXT NOT NULL DEFAULT '{CodexSemanticContract.UntrustedTokenOrdinalContractId}',
                updated_at TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS source_continuity_markers (
                scope TEXT NOT NULL,
                source_path TEXT NOT NULL,
                byte_offset INTEGER NOT NULL,
                fingerprint TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (scope, source_path)
            );

            CREATE TABLE IF NOT EXISTS source_lifecycle (
                source_path TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                state TEXT NOT NULL CHECK (state IN ('present', 'missing', 'unknown')),
                last_seen_at TEXT,
                missing_since TEXT,
                consecutive_missing_scans INTEGER NOT NULL DEFAULT 0
                    CHECK (consecutive_missing_scans >= 0)
            );

            CREATE INDEX IF NOT EXISTS ix_source_lifecycle_state
                ON source_lifecycle(state, consecutive_missing_scans, missing_since);

            CREATE TABLE IF NOT EXISTS history_backfill_files (
                source_path TEXT NOT NULL,
                byte_offset INTEGER NOT NULL,
                file_length INTEGER NOT NULL,
                last_write_at TEXT NOT NULL,
                state TEXT NOT NULL,
                pending_reason TEXT,
                session_id TEXT NOT NULL,
                previous_input_tokens INTEGER,
                previous_cached_input_tokens INTEGER,
                previous_cache_write_input_tokens INTEGER,
                previous_output_tokens INTEGER,
                previous_reasoning_output_tokens INTEGER,
                previous_total_tokens INTEGER,
                sequence_trusted INTEGER NOT NULL,
                token_events INTEGER NOT NULL,
                exact_samples INTEGER NOT NULL,
                parse_errors INTEGER NOT NULL,
                skipped_oversized_lines INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                completed_at TEXT,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                replay_contract_version INTEGER NOT NULL DEFAULT 2,
                next_token_ordinal INTEGER,
                token_ordinal_contract TEXT NOT NULL DEFAULT '{CodexSemanticContract.TokenOrdinalContractId}',
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path)
            );

            CREATE INDEX IF NOT EXISTS ix_history_backfill_state
                ON history_backfill_files(state, updated_at);

            CREATE TABLE IF NOT EXISTS history_backfill_issues (
                source_path TEXT NOT NULL,
                byte_offset INTEGER NOT NULL,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                replay_contract_version INTEGER NOT NULL DEFAULT 2,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    byte_offset,
                    kind)
            );

            CREATE TABLE IF NOT EXISTS history_token_fingerprints (
                source_path TEXT NOT NULL,
                token_ordinal INTEGER NOT NULL,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_output_tokens INTEGER NOT NULL,
                total_tokens INTEGER NOT NULL,
                last_input_tokens INTEGER,
                last_cached_input_tokens INTEGER,
                last_cache_write_input_tokens INTEGER,
                last_output_tokens INTEGER,
                last_reasoning_output_tokens INTEGER,
                last_total_tokens INTEGER,
                context_window INTEGER,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                replay_contract_version INTEGER NOT NULL DEFAULT 2,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    token_ordinal)
            );

            CREATE TABLE IF NOT EXISTS accounting_quality_epochs (
                epoch INTEGER PRIMARY KEY,
                contract TEXT NOT NULL UNIQUE,
                activated_at TEXT,
                app_version TEXT,
                notes TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS source_diagnostics (
                source_id TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                state TEXT NOT NULL,
                message TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                parsed_events INTEGER NOT NULL,
                parse_errors INTEGER NOT NULL,
                skipped_oversized_lines INTEGER NOT NULL,
                coverage_percent REAL NOT NULL,
                last_attempt_at TEXT,
                last_success_at TEXT,
                last_failure_code TEXT
            );

            CREATE TABLE IF NOT EXISTS otel_events (
                event_key TEXT PRIMARY KEY,
                observed_at TEXT NOT NULL,
                event_name TEXT NOT NULL,
                conversation_id TEXT NOT NULL,
                model TEXT,
                slug TEXT,
                app_version TEXT,
                originator TEXT,
                terminal_type TEXT,
                duration_ms INTEGER,
                success INTEGER,
                http_status_code INTEGER,
                attempt INTEGER,
                event_kind TEXT,
                provider_name TEXT,
                reasoning_effort TEXT,
                context_window INTEGER,
                approval_policy TEXT,
                sandbox_policy TEXT,
                prompt_length INTEGER,
                tool_name TEXT,
                call_id TEXT,
                decision TEXT,
                decision_source TEXT,
                input_tokens INTEGER,
                cached_input_tokens INTEGER,
                cache_write_input_tokens INTEGER,
                output_tokens INTEGER,
                reasoning_output_tokens INTEGER,
                total_tokens INTEGER,
                ttft_ms INTEGER,
                service_tier TEXT,
                model_reasoning_effort TEXT,
                provenance TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_otel_events_time
                ON otel_events(observed_at DESC);
            CREATE INDEX IF NOT EXISTS ix_otel_events_conversation_time
                ON otel_events(conversation_id, observed_at DESC);
            CREATE INDEX IF NOT EXISTS ix_otel_events_name_time
                ON otel_events(event_name, observed_at DESC);
            CREATE INDEX IF NOT EXISTS ix_otel_events_retention
                ON otel_events(observed_at, event_key);

            CREATE TABLE IF NOT EXISTS session_titles (
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                official_title TEXT,
                official_source TEXT,
                official_updated_at TEXT,
                official_line_ordinal INTEGER,
                manual_alias TEXT,
                manual_alias_updated_at TEXT,
                PRIMARY KEY (provider, session_id)
            );

            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureSourceLifecycleNoCaseAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);
        await InitializeSessionCatalogSchemaAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);

        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "history_backfill_files",
            "sequence_trusted",
            cancellationToken);

        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "sessions",
            "parent_session_id",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "sessions",
            "session_kind",
            cancellationToken);
        foreach (var column in new[]
                 {
                     "thread_source",
                     "agent_nickname",
                     "agent_role",
                     "agent_path",
                     "agent_depth"
                 })
        {
            await EnsureColumnAsync(
                connection,
                (SqliteTransaction)transaction,
                "sessions",
                column,
                cancellationToken);
        }

        foreach (var table in new[]
                 {
                     "sessions",
                     "token_samples",
                     "quota_samples",
                     "tool_events",
                     "messages",
                     "collector_checkpoints",
                     "source_continuity_markers",
                     "history_backfill_files",
                     "history_backfill_issues",
                     "history_token_fingerprints"
                 })
        {
            await EnsureColumnAsync(
                connection,
                (SqliteTransaction)transaction,
                table,
                "quality_epoch",
                cancellationToken);
        }

        await EnsureHistoryReplayContractSchemaAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);
        await InitializeDerivedReadModelsAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);
        await InitializeHistoryFingerprintV10SchemaAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);
        await InitializeCanonicalMeteringSchemaAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);
        await InitializeServiceTierSchemaAsync(
            connection,
            (SqliteTransaction)transaction,
            cancellationToken);

        foreach (var column in new[]
                 {
                     "raw_event_key",
                     "logical_event_key",
                     "token_ordinal",
                     "semantic_fingerprint"
                 })
        {
            await EnsureColumnAsync(
                connection,
                (SqliteTransaction)transaction,
                "token_samples",
                column,
                cancellationToken);
        }

        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "collector_checkpoints",
            "next_token_ordinal",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "collector_checkpoints",
            "token_ordinal_contract",
            cancellationToken);

        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "quota_samples",
            "source",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            (SqliteTransaction)transaction,
            "quota_samples",
            "fetched_at",
            cancellationToken);
        foreach (var column in new[]
                 {
                     "last_attempt_at",
                     "last_success_at",
                     "last_failure_code"
                 })
        {
            await EnsureColumnAsync(
                connection,
                (SqliteTransaction)transaction,
                "source_diagnostics",
                column,
                cancellationToken);
        }

        await using (var migrationCommand = connection.CreateCommand())
        {
            migrationCommand.Transaction = (SqliteTransaction)transaction;
            migrationCommand.CommandText =
                $"""
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_last_event
                    ON sessions(quality_epoch, provider, last_event_at DESC);
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_kind_last_event
                    ON sessions(quality_epoch, provider, session_kind, last_event_at DESC);
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_parent
                    ON sessions(quality_epoch, provider, parent_session_id);
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_identity_nocase
                    ON sessions(
                        quality_epoch,
                        provider,
                        session_id COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_parent_nocase
                    ON sessions(
                        quality_epoch,
                        provider,
                        parent_session_id COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_identity_key
                    ON sessions(
                        quality_epoch,
                        provider,
                        LOWER(session_id));
                CREATE INDEX IF NOT EXISTS ix_sessions_quality_parent_key
                    ON sessions(
                        quality_epoch,
                        provider,
                        LOWER(parent_session_id));
                CREATE INDEX IF NOT EXISTS ix_token_samples_quality_provenance_time
                    ON token_samples(
                        quality_epoch,
                        provider,
                        is_baseline,
                        provenance,
                        observed_at);
                DROP INDEX IF EXISTS ix_token_samples_canonical_exact_aggregate;
                DROP INDEX IF EXISTS ix_token_samples_canonical_exact_aggregate_v2;
                CREATE INDEX IF NOT EXISTS ix_token_samples_quality_session_time
                    ON token_samples(quality_epoch, provider, session_id, observed_at);
                DROP INDEX IF EXISTS ux_token_samples_logical_event;
                CREATE UNIQUE INDEX ux_token_samples_logical_event
                    ON token_samples(
                        quality_epoch,
                        provider,
                        logical_event_key)
                    WHERE logical_event_key IS NOT NULL;
                CREATE INDEX IF NOT EXISTS ix_logical_token_conflicts_time
                    ON logical_token_conflicts(last_seen_at DESC);
                CREATE INDEX IF NOT EXISTS ix_quota_samples_quality_time
                    ON quota_samples(quality_epoch, provider, observed_at DESC);
                CREATE INDEX IF NOT EXISTS ix_quota_samples_quality_session_time
                    ON quota_samples(
                        quality_epoch,
                        provider,
                        session_id,
                        observed_at);
                CREATE INDEX IF NOT EXISTS ix_quota_samples_quality_freshness
                    ON quota_samples(
                        quality_epoch,
                        provider,
                        COALESCE(fetched_at, observed_at) DESC,
                        observed_at DESC);
                CREATE INDEX IF NOT EXISTS ix_quota_samples_window_source_time
                    ON quota_samples(
                        quality_epoch,
                        provider,
                        window_name,
                        source,
                        fetched_at DESC,
                        observed_at DESC);
                CREATE INDEX IF NOT EXISTS ix_tool_events_quality_time
                    ON tool_events(quality_epoch, provider, observed_at DESC);
                CREATE INDEX IF NOT EXISTS ix_tool_events_quality_session_time
                    ON tool_events(quality_epoch, provider, session_id, observed_at);
                CREATE INDEX IF NOT EXISTS ix_messages_quality_time
                    ON messages(quality_epoch, provider, observed_at DESC);
                CREATE INDEX IF NOT EXISTS ix_messages_quality_session_role_time
                    ON messages(quality_epoch, provider, session_id, role, observed_at);
                CREATE INDEX IF NOT EXISTS ix_history_backfill_quality_state
                    ON history_backfill_files(
                        quality_epoch,
                        replay_contract_version,
                        state,
                        updated_at);
                CREATE INDEX IF NOT EXISTS ix_history_backfill_quality_session
                    ON history_backfill_files(
                        quality_epoch,
                        replay_contract_version,
                        session_id);
                CREATE INDEX IF NOT EXISTS ix_history_backfill_quality_session_nocase
                    ON history_backfill_files(
                        quality_epoch,
                        replay_contract_version,
                        session_id COLLATE NOCASE);

                DROP TRIGGER IF EXISTS token_samples_logical_conflict_bi;
                CREATE TRIGGER token_samples_logical_conflict_bi
                BEFORE INSERT ON token_samples
                WHEN NEW.logical_event_key IS NOT NULL
                  AND NEW.semantic_fingerprint IS NOT NULL
                  AND EXISTS (
                      SELECT 1
                      FROM token_samples AS existing
                      WHERE existing.quality_epoch = NEW.quality_epoch
                        AND existing.provider = NEW.provider
                        AND existing.logical_event_key = NEW.logical_event_key
                        AND existing.semantic_fingerprint
                            IS NOT NEW.semantic_fingerprint
                  )
                BEGIN
                    INSERT INTO logical_token_conflicts (
                        quality_epoch,
                        provider,
                        logical_event_key,
                        existing_fingerprint,
                        incoming_fingerprint,
                        incoming_raw_event_key,
                        first_seen_at,
                        last_seen_at,
                        occurrences
                    )
                    SELECT
                        NEW.quality_epoch,
                        NEW.provider,
                        NEW.logical_event_key,
                        COALESCE(existing.semantic_fingerprint, ''),
                        NEW.semantic_fingerprint,
                        NEW.raw_event_key,
                        CURRENT_TIMESTAMP,
                        CURRENT_TIMESTAMP,
                        1
                    FROM token_samples AS existing
                    WHERE existing.quality_epoch = NEW.quality_epoch
                      AND existing.provider = NEW.provider
                      AND existing.logical_event_key = NEW.logical_event_key
                    LIMIT 1
                    ON CONFLICT(
                        quality_epoch,
                        provider,
                        logical_event_key,
                        existing_fingerprint,
                        incoming_fingerprint
                    ) DO UPDATE SET
                        incoming_raw_event_key =
                            excluded.incoming_raw_event_key,
                        last_seen_at = excluded.last_seen_at,
                        occurrences =
                            logical_token_conflicts.occurrences + 1;
                    INSERT INTO source_diagnostics (
                        source_id,
                        provider,
                        state,
                        message,
                        updated_at,
                        parsed_events,
                        parse_errors,
                        skipped_oversized_lines,
                        coverage_percent
                    ) VALUES (
                        'codex-accounting-quality',
                        NEW.provider,
                        'degraded',
                        'A canonical token ordinal had conflicting semantic observations; the conflicting observation was quarantined and excluded from exact usage.',
                        CURRENT_TIMESTAMP,
                        0,
                        1,
                        0,
                        0
                    )
                    ON CONFLICT(source_id) DO UPDATE SET
                        provider = excluded.provider,
                        state = excluded.state,
                        message = excluded.message,
                        updated_at = excluded.updated_at,
                        parse_errors =
                            source_diagnostics.parse_errors + 1,
                        coverage_percent = excluded.coverage_percent;
                    SELECT RAISE(IGNORE);
                END;

                INSERT OR IGNORE INTO accounting_quality_epochs (
                    epoch, contract, activated_at, app_version, notes
                ) VALUES (
                    0,
                    'legacy-pre-rc1-unverified',
                    NULL,
                    NULL,
                    'Rows created before the fork-exclusive accounting contract; retained but excluded from user-visible accounting.'
                );
                INSERT OR IGNORE INTO accounting_quality_epochs (
                    epoch, contract, activated_at, app_version, notes
                ) VALUES (
                    1,
                    'rc1-fork-exclusive-v1',
                    $activated_at,
                    NULL,
                    'Only fork-safe non-baseline deltas are additive exact usage; session totals remain non-consumption snapshots.'
                );
                UPDATE sessions
                SET session_kind = 'fork_ambiguous'
                WHERE quality_epoch = $quality_epoch
                  AND coverage = 'fork_partial'
                  AND (session_kind IS NULL OR session_kind = 'root');
                UPDATE collector_checkpoints
                SET pending_reason = CASE
                        WHEN pending_reason IS NULL
                            THEN 'schema_v4_metadata_replay'
                        ELSE pending_reason
                    END,
                    quality_epoch = $quality_epoch,
                    updated_at = $activated_at
                WHERE $requires_v4_replay = 1;
                UPDATE source_continuity_markers
                SET quality_epoch = $quality_epoch
                WHERE $requires_v4_replay = 1
                  AND scope = 'collector';
                UPDATE source_diagnostics
                SET state = 'partial'
                WHERE source_id = 'codex-source-continuity'
                  AND state = 'degraded'
                  AND message = 'A JSONL source became shorter or changed without append continuity; the new generation was rebased and the uncertain interval was not counted as exact.';
                UPDATE token_samples AS candidate
                SET provenance = CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM token_samples AS canonical
                        WHERE canonical.quality_epoch = $quality_epoch
                          AND {BuildCanonicalExactTokenEligibilitySql("canonical")}
                          AND canonical.provider = candidate.provider
                          AND canonical.session_id = candidate.session_id
                          AND canonical.observed_at = candidate.observed_at
                          AND canonical.input_tokens = candidate.input_tokens
                          AND canonical.cached_input_tokens = candidate.cached_input_tokens
                          AND canonical.cache_write_input_tokens =
                              candidate.cache_write_input_tokens
                          AND canonical.output_tokens = candidate.output_tokens
                          AND canonical.reasoning_output_tokens =
                              candidate.reasoning_output_tokens
                          AND canonical.total_tokens = candidate.total_tokens
                          AND canonical.delta_input_tokens
                              IS candidate.delta_input_tokens
                          AND canonical.delta_cached_input_tokens
                              IS candidate.delta_cached_input_tokens
                          AND canonical.delta_cache_write_input_tokens
                              IS candidate.delta_cache_write_input_tokens
                          AND canonical.delta_output_tokens
                              IS candidate.delta_output_tokens
                          AND canonical.delta_reasoning_output_tokens
                              IS candidate.delta_reasoning_output_tokens
                          AND canonical.delta_total_tokens
                              IS candidate.delta_total_tokens
                    )
                        THEN $superseded_exact_audit
                    ELSE $legacy_unknown_audit
                END
                WHERE $requires_v9_audit_classification = 1
                  AND candidate.quality_epoch = $quality_epoch
                  AND candidate.is_baseline = 0
                  AND candidate.provenance = 'LocalExact'
                  AND NOT ({BuildCanonicalExactTokenEligibilitySql("candidate")});
                PRAGMA user_version = 11;
                """;
            AddParameter(
                migrationCommand,
                "$activated_at",
                DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
            AddParameter(
                migrationCommand,
                "$quality_epoch",
                CurrentQualityEpoch);
            AddParameter(
                migrationCommand,
                "$requires_v4_replay",
                schemaVersion < 4 ? 1 : 0);
            AddParameter(
                migrationCommand,
                "$requires_v9_audit_classification",
                schemaVersion < 9 ? 1 : 0);
            AddParameter(
                migrationCommand,
                "$superseded_exact_audit",
                TokenAccountingContract.SupersededExactAuditProvenance);
            AddParameter(
                migrationCommand,
                "$legacy_unknown_audit",
                TokenAccountingContract.LegacyUnknownAuditProvenance);
            await migrationCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await InitializeMeteringIntegrityV12Async(
            connection,
            (SqliteTransaction)transaction,
            schemaVersion,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await EnsureQuotaGuardsAsync(connection, cancellationToken);
        await EnsureCjkTrigramShadowIndexAsync(connection, cancellationToken);
        if (runAccountingQualityDiagnostic)
        {
            await WriteAccountingQualityDiagnosticAsync(
                connection,
                cancellationToken,
                force: true);
            Volatile.Write(ref _accountingDiagnosticDeferred, 0);
        }
        else
        {
            Volatile.Write(ref _accountingDiagnosticDeferred, 1);
        }
    }

    public async Task RefreshAccountingQualityDiagnosticAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction =
                connection.BeginTransaction(deferred: false);
            await WriteAccountingQualityDiagnosticAsync(
                connection,
                cancellationToken,
                transaction,
                force: true);
            Volatile.Write(ref _accountingDiagnosticDeferred, 0);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _accountingDiagnosticDeferred, 0);
        }
    }

    // These are only secondary indexes. Keep v12 readable by the previous
    // program. No change to data, uniqueness, admission triggers or epochs.
    private const string CompactWriteIndexesSql = """
        DROP INDEX IF EXISTS ix_sessions_project;
        DROP INDEX IF EXISTS ix_tool_events_provider_time;
        DROP INDEX IF EXISTS ix_tool_events_session_time;
        DROP INDEX IF EXISTS ix_quota_samples_time;
        DROP INDEX IF EXISTS ix_token_samples_quality_time;
        DROP INDEX IF EXISTS ix_quota_admissions_series_time;
        DROP INDEX IF EXISTS ix_quota_admissions_scope;

        -- Exact and estimated rows already use the provenance/time index.
        CREATE INDEX IF NOT EXISTS ix_token_samples_baseline_time
            ON token_samples(quality_epoch, provider, is_baseline, observed_at)
            WHERE is_baseline = 1;
        -- Active backfill ordinal lookups probe one session's token_ordinal values.
        CREATE INDEX IF NOT EXISTS ix_token_samples_codex_ordinal
            ON token_samples(provider, session_id, token_ordinal)
            WHERE provider = 'codex' AND token_ordinal IS NOT NULL;
        -- Legacy and unresolved rows are still present in the base table.
        CREATE INDEX IF NOT EXISTS ix_quota_admissions_known_series
            ON quota_sample_admissions(series_key, admission_state, event_key)
            WHERE series_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_quota_admissions_known_scope
            ON quota_sample_admissions(account_scope_hash, admission_state)
            WHERE account_scope_hash IS NOT NULL;
        """;

    private static async Task<bool> HasWriteIndexesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        // An older program repairing v12 can recreate the retired indexes.
        command.CommandText = """
            SELECT NOT EXISTS (
                SELECT 1 FROM sqlite_schema WHERE type = 'index' AND name IN (
                    'ix_sessions_project', 'ix_tool_events_session_time', 'ix_tool_events_provider_time',
                    'ix_quota_samples_time', 'ix_token_samples_quality_time',
                    'ix_quota_admissions_series_time', 'ix_quota_admissions_scope'))
              AND (SELECT count(*) FROM pragma_index_list('token_samples')
                   WHERE name IN ('ix_token_samples_baseline_time', 'ix_token_samples_codex_ordinal')
                     AND partial = 1) = 2
              AND (SELECT count(*) FROM pragma_index_list('quota_sample_admissions')
                   WHERE name IN ('ix_quota_admissions_known_series', 'ix_quota_admissions_known_scope')
                     AND partial = 1) = 2;
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task ApplyWriteIndexesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        command.CommandText = CompactWriteIndexesSql;
        await command.ExecuteNonQueryAsync(cancellationToken);

        // Without fresh selectivity, the planner can read a whole account
        // instead of the requested time range. Preserve the first full ANALYZE
        // on new databases by not creating sqlite_stat1 here.
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='sqlite_stat1';";
        if (await command.ExecuteScalarAsync(cancellationToken) is not null)
        {
            command.CommandText = """
                ANALYZE ix_token_samples_baseline_time;
                ANALYZE ix_token_samples_codex_ordinal;
                ANALYZE ix_quota_admissions_known_series;
                ANALYZE ix_quota_admissions_known_scope;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task UpgradeWriteIndexesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateCommand();
            if (await HasWriteIndexesAsync(command, cancellationToken))
            {
                return;
            }

            var preflight = await GetMaintenancePreflightAsync(
                DatabaseMaintenanceOperations.Migration, cancellationToken);
            if (!preflight.IsReady)
            {
                return;
            }

            await using var transaction = connection.BeginTransaction(deferred: false);
            command.Transaction = transaction;
            if (await HasWriteIndexesAsync(command, cancellationToken))
            {
                return;
            }

            await ApplyWriteIndexesAsync(command, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            // Optional on existing v12 databases. Retry on the next startup after BUSY/LOCKED.
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static async Task<bool> HasCurrentSchemaStartupContractAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH expected(object_type, object_name) AS (
                VALUES
                    ('table', 'sessions'),
                    ('table', 'token_samples'),
                    ('table', 'quota_samples'),
                    ('table', 'collector_checkpoints'),
                    ('table', 'source_continuity_markers'),
                    ('table', 'history_backfill_files'),
                    ('table', 'history_fingerprint_v10_meta'),
                    ('table', 'history_fingerprint_v10_sources'),
                    ('table', 'history_fingerprint_v10_chunks'),
                    ('table', 'history_fingerprint_v10_delta'),
                    ('table', 'source_lifecycle'),
                    ('table', 'derived_read_model_state'),
                    ('table', 'session_attribution_read_model'),
                    ('table', 'source_observations'),
                    ('table', 'canonical_token_events'),
                    ('table', 'event_evidence'),
                    ('table', 'metering_anomalies'),
                    ('table', 'quota_sample_admissions'),
                    ('table', 'confirmed_quota_resets'),
                    ('view', 'admitted_quota_samples_v12'),
                    ('view', 'canonical_exact_token_events'),
                    ('index', 'ux_token_samples_logical_event'),
                    ('index', 'ix_history_backfill_quality_state'),
                    ('index', 'ix_history_fingerprint_v10_chunks_source'),
                    ('index', 'ix_source_lifecycle_state'),
                    ('trigger', 'token_samples_logical_conflict_bi'),
                    ('trigger', 'quota_samples_v12_pending_ai'),
                    ('trigger', 'source_observations_v12_bounds_bi'),
                    ('trigger', 'canonical_token_events_contract_bi')
            )
            SELECT NOT EXISTS (
                SELECT 1
                FROM expected
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM sqlite_schema AS schema
                    WHERE schema.type = expected.object_type
                      AND schema.name = expected.object_name
                )
            )
            AND EXISTS (
                SELECT 1
                FROM pragma_index_list('token_samples') AS index_list
                WHERE index_list.name = 'ux_token_samples_logical_event'
                  AND index_list."unique" = 1
                  AND index_list.partial = 1
            )
            AND (
                SELECT COUNT(*)
                FROM pragma_index_info('ux_token_samples_logical_event')
            ) = 3
            AND EXISTS (
                SELECT 1
                FROM pragma_index_info('ux_token_samples_logical_event')
                WHERE seqno = 0 AND name = 'quality_epoch'
            )
            AND EXISTS (
                SELECT 1
                FROM pragma_index_info('ux_token_samples_logical_event')
                WHERE seqno = 1 AND name = 'provider'
            )
            AND EXISTS (
                SELECT 1
                FROM pragma_index_info('ux_token_samples_logical_event')
                WHERE seqno = 2 AND name = 'logical_event_key'
            );
            """;
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public async Task UpsertSessionAsync(SessionSnapshot session, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await UpsertSessionCoreAsync(
            connection,
            transaction: null,
            session,
            updateSourceLifecycle: true,
            cancellationToken);
        MarkRunwayFilterCommitted();
    }

    public async Task UpsertHistoricalSessionAsync(
        SessionSnapshot session,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await UpsertSessionCoreAsync(
            connection,
            transaction: null,
            session,
            updateSourceLifecycle: false,
            cancellationToken);
        MarkRunwayFilterCommitted();
    }

    private static async Task UpsertSessionCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        SessionSnapshot session,
        bool updateSourceLifecycle,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var sourceLifecycleSql = updateSourceLifecycle
            ?
            """
            INSERT INTO source_lifecycle (
                source_path,
                state,
                last_seen_at,
                missing_since,
                consecutive_missing_scans
            ) VALUES (
                $source_path,
                'present',
                $source_present_at,
                NULL,
                0
            )
            ON CONFLICT(source_path) DO UPDATE SET
                state = 'present',
                last_seen_at = excluded.last_seen_at,
                missing_since = NULL,
                consecutive_missing_scans = 0
            WHERE source_lifecycle.state <> 'present'
               OR source_lifecycle.last_seen_at IS NULL
               OR source_lifecycle.missing_since IS NOT NULL
               OR source_lifecycle.consecutive_missing_scans <> 0;
            """
            : string.Empty;
        // SQLite maintains every index mentioning an assigned column even
        // when the expression returns its old value. On the transactionally
        // fenced live path avoid rewriting the five parent/identity indexes.
        bool stableIdentity = false;
        if (transaction is not null)
        {
            command.CommandText = """
                SELECT 1 FROM sessions
                WHERE provider=$provider AND session_id=$session_id AND quality_epoch=$quality_epoch
                  AND (parent_session_id IS $parent_session_id
                       OR ($parent_session_id IS NULL AND session_kind <> 'fork_ambiguous'));
                """;
            AddParameter(command, "$provider", session.Provider);
            AddParameter(command, "$session_id", session.SessionId);
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(command, "$parent_session_id", session.ParentSessionId);
            stableIdentity = await command.ExecuteScalarAsync(cancellationToken) is not null;
            command.Parameters.Clear();
        }
        // A history pass often follows the live commit for the same chunk.
        // Only a usage-only tail can be covered this way. Let the normal
        // merge handle metadata, forks, moves and a newer accounting epoch.
        var coveredTail = transaction is not null && !updateSourceLifecycle
            && session is
            {
                Coverage: "tail_snapshot", SessionKind: "root", ParentSessionId: null,
                ThreadSource: null, AgentNickname: null, AgentRole: null, AgentPath: null,
                AgentDepth: null, ProjectPath: null, ProjectName: null, Model: null,
                CliVersion: null, StartedAt: null, PrimaryQuota: null
            }
            ? """
              AND NOT (
                  sessions.quality_epoch IS excluded.quality_epoch
                  AND sessions.source_path IS excluded.source_path
                  AND sessions.coverage IN ('full', 'live_exact', 'full_history', 'canonical_metadata', 'tail_snapshot')
                  AND (sessions.input_tokens, sessions.cached_input_tokens, sessions.cache_write_input_tokens,
                       sessions.output_tokens, sessions.reasoning_output_tokens, sessions.total_tokens)
                   IS (excluded.input_tokens, excluded.cached_input_tokens, excluded.cache_write_input_tokens,
                       excluded.output_tokens, excluded.reasoning_output_tokens, excluded.total_tokens)
                  AND (excluded.last_event_at < sessions.last_event_at OR (
                      excluded.last_event_at IS sessions.last_event_at
                      AND excluded.provenance IS sessions.provenance
                      AND (excluded.context_window IS NULL OR excluded.context_window IS sessions.context_window)
                      AND (excluded.last_input_tokens, excluded.last_cached_input_tokens,
                           excluded.last_cache_write_input_tokens, excluded.last_output_tokens,
                           excluded.last_reasoning_output_tokens, excluded.last_total_tokens)
                       IS (sessions.last_input_tokens, sessions.last_cached_input_tokens,
                           sessions.last_cache_write_input_tokens, sessions.last_output_tokens,
                           sessions.last_reasoning_output_tokens, sessions.last_total_tokens)
                  ))
              )
              """
            : string.Empty;
        var epochAssignment = stableIdentity ? "" : ", quality_epoch = excluded.quality_epoch";
        var parentAssignment = stableIdentity ? "" : """
                parent_session_id = CASE
                    WHEN sessions.session_kind = 'fork_ambiguous'
                         AND excluded.session_kind = 'root'
                         AND excluded.parent_session_id IS NULL
                         AND excluded.coverage IN (
                             'canonical_metadata', 'live_exact', 'full_history')
                        THEN NULL
                    ELSE COALESCE(
                        excluded.parent_session_id,
                        sessions.parent_session_id)
                END,
                """;
        command.CommandText =
            $"""
            INSERT INTO sessions (
                provider, session_id, source_path, project_path, project_name, model, cli_version,
                started_at, last_event_at, input_tokens, cached_input_tokens, cache_write_input_tokens,
                output_tokens, reasoning_output_tokens, total_tokens, last_input_tokens,
                last_cached_input_tokens, last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window, quota_used_percent,
                quota_window_minutes, quota_resets_at, plan_type, coverage, provenance, quality_epoch
                , parent_session_id, session_kind, thread_source, agent_nickname, agent_role,
                agent_path, agent_depth
            ) VALUES (
                $provider, $session_id, $source_path, $project_path, $project_name, $model, $cli_version,
                $started_at, $last_event_at, $input_tokens, $cached_input_tokens, $cache_write_input_tokens,
                $output_tokens, $reasoning_output_tokens, $total_tokens, $last_input_tokens,
                $last_cached_input_tokens, $last_cache_write_input_tokens, $last_output_tokens,
                $last_reasoning_output_tokens, $last_total_tokens, $context_window, $quota_used_percent,
                $quota_window_minutes, $quota_resets_at, $plan_type, $coverage, $provenance, $quality_epoch
                , $parent_session_id, $session_kind, $thread_source, $agent_nickname, $agent_role,
                $agent_path, $agent_depth
            )
            ON CONFLICT(provider, session_id) DO UPDATE SET
                source_path = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.source_path
                    WHEN excluded.last_event_at >= sessions.last_event_at THEN excluded.source_path
                    ELSE sessions.source_path
                END,
                project_path = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.project_path
                    WHEN (excluded.coverage = 'canonical_metadata'
                          OR sessions.session_kind = 'fork_ambiguous')
                         AND excluded.project_path IS NOT NULL
                        THEN excluded.project_path
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.project_path, sessions.project_path)
                    ELSE sessions.project_path
                END,
                project_name = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.project_name
                    WHEN (excluded.coverage = 'canonical_metadata'
                          OR sessions.session_kind = 'fork_ambiguous')
                         AND excluded.project_name IS NOT NULL
                        THEN excluded.project_name
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.project_name, sessions.project_name)
                    ELSE sessions.project_name
                END,
                model = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.model
                    WHEN (excluded.coverage = 'canonical_metadata'
                          OR sessions.session_kind = 'fork_ambiguous')
                         AND excluded.model IS NOT NULL
                        THEN excluded.model
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.model, sessions.model)
                    -- An older observation must not replace a newer model, but
                    -- it may fill one that was never recorded (sub-agent turn
                    -- context often predates the row's latest token event).
                    ELSE COALESCE(sessions.model, excluded.model)
                END,
                cli_version = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.cli_version
                    WHEN (excluded.coverage = 'canonical_metadata'
                          OR sessions.session_kind = 'fork_ambiguous')
                         AND excluded.cli_version IS NOT NULL
                        THEN excluded.cli_version
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.cli_version, sessions.cli_version)
                    ELSE COALESCE(sessions.cli_version, excluded.cli_version)
                END,
                started_at = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.started_at
                    ELSE COALESCE(sessions.started_at, excluded.started_at)
                END,
                last_event_at = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_event_at
                    ELSE MAX(sessions.last_event_at, excluded.last_event_at)
                END,
                input_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.input_tokens
                    WHEN excluded.total_tokens >= sessions.total_tokens THEN excluded.input_tokens
                    ELSE sessions.input_tokens
                END,
                cached_input_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.cached_input_tokens
                    WHEN excluded.total_tokens >= sessions.total_tokens THEN excluded.cached_input_tokens
                    ELSE sessions.cached_input_tokens
                END,
                cache_write_input_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.cache_write_input_tokens
                    WHEN excluded.total_tokens >= sessions.total_tokens THEN excluded.cache_write_input_tokens
                    ELSE sessions.cache_write_input_tokens
                END,
                output_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.output_tokens
                    WHEN excluded.total_tokens >= sessions.total_tokens THEN excluded.output_tokens
                    ELSE sessions.output_tokens
                END,
                reasoning_output_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.reasoning_output_tokens
                    WHEN excluded.total_tokens >= sessions.total_tokens THEN excluded.reasoning_output_tokens
                    ELSE sessions.reasoning_output_tokens
                END,
                total_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.total_tokens
                    ELSE MAX(sessions.total_tokens, excluded.total_tokens)
                END,
                last_input_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_input_tokens
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.last_input_tokens, sessions.last_input_tokens)
                    ELSE sessions.last_input_tokens
                END,
                last_cached_input_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_cached_input_tokens
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.last_cached_input_tokens, sessions.last_cached_input_tokens)
                    ELSE sessions.last_cached_input_tokens
                END,
                last_cache_write_input_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_cache_write_input_tokens
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.last_cache_write_input_tokens, sessions.last_cache_write_input_tokens)
                    ELSE sessions.last_cache_write_input_tokens
                END,
                last_output_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_output_tokens
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.last_output_tokens, sessions.last_output_tokens)
                    ELSE sessions.last_output_tokens
                END,
                last_reasoning_output_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_reasoning_output_tokens
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.last_reasoning_output_tokens, sessions.last_reasoning_output_tokens)
                    ELSE sessions.last_reasoning_output_tokens
                END,
                last_total_tokens = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.last_total_tokens
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.last_total_tokens, sessions.last_total_tokens)
                    ELSE sessions.last_total_tokens
                END,
                context_window = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.context_window
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.context_window, sessions.context_window)
                    ELSE sessions.context_window
                END,
                quota_used_percent = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.quota_used_percent
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.quota_used_percent, sessions.quota_used_percent)
                    ELSE sessions.quota_used_percent
                END,
                quota_window_minutes = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.quota_window_minutes
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.quota_window_minutes, sessions.quota_window_minutes)
                    ELSE sessions.quota_window_minutes
                END,
                quota_resets_at = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.quota_resets_at
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.quota_resets_at, sessions.quota_resets_at)
                    ELSE sessions.quota_resets_at
                END,
                plan_type = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.plan_type
                    WHEN excluded.last_event_at >= sessions.last_event_at
                        THEN COALESCE(excluded.plan_type, sessions.plan_type)
                    ELSE sessions.plan_type
                END,
                coverage = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.coverage
                    WHEN sessions.coverage = 'full' THEN sessions.coverage
                    WHEN sessions.coverage IN ('live_exact', 'full_history')
                         AND excluded.coverage IN ('canonical_metadata', 'tail_snapshot')
                        THEN sessions.coverage
                    WHEN sessions.coverage = 'canonical_metadata'
                         AND excluded.coverage = 'tail_snapshot'
                        THEN sessions.coverage
                    ELSE excluded.coverage
                END,
                provenance = CASE
                    WHEN excluded.quality_epoch > sessions.quality_epoch THEN excluded.provenance
                    WHEN excluded.last_event_at < sessions.last_event_at THEN sessions.provenance
                    WHEN (
                        CASE excluded.provenance
                            WHEN 'OfficialLive' THEN 0
                            WHEN 'LocalExact' THEN 1
                            WHEN 'DerivedEstimate' THEN 2
                            WHEN 'StaleOrUnknown' THEN 3
                            ELSE 99
                        END
                    ) < (
                        CASE sessions.provenance
                            WHEN 'OfficialLive' THEN 0
                            WHEN 'LocalExact' THEN 1
                            WHEN 'DerivedEstimate' THEN 2
                            WHEN 'StaleOrUnknown' THEN 3
                            ELSE 99
                        END
                    ) THEN excluded.provenance
                    ELSE sessions.provenance
                END,
                {parentAssignment}
                session_kind = CASE
                    WHEN excluded.session_kind <> 'root' THEN excluded.session_kind
                    WHEN sessions.session_kind = 'fork_ambiguous'
                         AND excluded.parent_session_id IS NULL
                         AND excluded.coverage IN (
                             'canonical_metadata', 'live_exact', 'full_history')
                        THEN 'root'
                    WHEN sessions.session_kind <> 'root' THEN sessions.session_kind
                    ELSE excluded.session_kind
                END,
                thread_source = COALESCE(excluded.thread_source, sessions.thread_source),
                agent_nickname = COALESCE(excluded.agent_nickname, sessions.agent_nickname),
                agent_role = COALESCE(excluded.agent_role, sessions.agent_role),
                agent_path = COALESCE(excluded.agent_path, sessions.agent_path),
                agent_depth = COALESCE(excluded.agent_depth, sessions.agent_depth)
                {epochAssignment}
            WHERE excluded.quality_epoch >= sessions.quality_epoch
            {coveredTail};

            {sourceLifecycleSql}
            """;
        AddParameter(command, "$provider", session.Provider);
        AddParameter(command, "$session_id", session.SessionId);
        AddParameter(command, "$source_path", session.SourcePath);
        AddParameter(command, "$project_path", session.ProjectPath);
        AddParameter(command, "$project_name", session.ProjectName);
        AddParameter(command, "$model", session.Model);
        AddParameter(command, "$cli_version", session.CliVersion);
        AddParameter(command, "$started_at", session.StartedAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$last_event_at", session.LastEventAt.UtcDateTime.ToString("O"));
        AddTokenUsageParameters(command, session.TotalUsage, string.Empty);
        AddTokenUsageParameters(command, session.LastUsage, "last_");
        AddParameter(command, "$context_window", session.ContextWindow);
        AddParameter(command, "$quota_used_percent", session.PrimaryQuota?.UsedPercent);
        AddParameter(command, "$quota_window_minutes", session.PrimaryQuota?.WindowMinutes);
        AddParameter(command, "$quota_resets_at", session.PrimaryQuota?.ResetsAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$plan_type", session.PrimaryQuota?.PlanType);
        AddParameter(command, "$coverage", session.Coverage);
        AddParameter(command, "$provenance", session.Provenance.ToString());
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$parent_session_id", session.ParentSessionId);
        AddParameter(command, "$session_kind", session.SessionKind);
        AddParameter(command, "$thread_source", session.ThreadSource);
        AddParameter(command, "$agent_nickname", session.AgentNickname);
        AddParameter(command, "$agent_role", session.AgentRole);
        AddParameter(command, "$agent_path", session.AgentPath);
        AddParameter(command, "$agent_depth", session.AgentDepth);
        AddParameter(
            command,
            "$source_present_at",
            DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> InsertTokenSampleAsync(TokenSample sample, CancellationToken cancellationToken = default)
    {
        return await InsertTokenSampleWithOutcomeAsync(
                sample,
                cancellationToken)
            == TokenSampleWriteOutcome.Applied;
    }

    public async Task<TokenSampleWriteOutcome> InsertTokenSampleWithOutcomeAsync(
        TokenSample sample,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        ConfigureTokenSampleCommand(command, sample);
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            await WriteAccountingQualityDiagnosticAsync(
                connection,
                cancellationToken,
                transaction);
            await CommitOverviewAsync(transaction, true, cancellationToken);
            MarkCodexCommitted();
            return TokenSampleWriteOutcome.Applied;
        }

        if (string.IsNullOrWhiteSpace(sample.LogicalEventKey)
            || sample.SemanticFingerprint is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return TokenSampleWriteOutcome.Duplicate;
        }

        var outcome = await InspectExistingLogicalTokenAsync(
            connection,
            sample,
            TokenSampleWriteOutcome.Duplicate,
            cancellationToken,
            transaction);
        if (outcome == TokenSampleWriteOutcome.SemanticConflict)
        {
            await WriteAccountingQualityDiagnosticAsync(
                connection,
                cancellationToken,
                transaction,
                force: true);
        }

        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    public async Task<TokenSampleWriteOutcome> InspectTokenSampleAsync(
        TokenSample sample,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sample.LogicalEventKey)
            || sample.SemanticFingerprint is null)
        {
            return TokenSampleWriteOutcome.Applied;
        }

        await using var connection = await OpenAsync(cancellationToken);
        return await InspectExistingLogicalTokenAsync(
            connection,
            sample,
            TokenSampleWriteOutcome.Applied,
            cancellationToken);
    }

    public async Task<TokenSampleWriteOutcome>
        EnsureSemanticConflictRecordedAsync(
            TokenSample sample,
            CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sample.LogicalEventKey)
            || sample.SemanticFingerprint is null)
        {
            return TokenSampleWriteOutcome.Applied;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            connection.BeginTransaction(deferred: false);
        var outcome = await InspectExistingLogicalTokenAsync(
            connection,
            sample,
            TokenSampleWriteOutcome.Applied,
            cancellationToken,
            transaction);
        if (outcome != TokenSampleWriteOutcome.SemanticConflict
            || await HasRecordedSemanticConflictAsync(
                connection,
                transaction,
                sample,
                cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return outcome;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        ConfigureTokenSampleCommand(command, sample);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await WriteAccountingQualityDiagnosticAsync(
            connection,
            cancellationToken,
            transaction,
            force: true);
        await transaction.CommitAsync(cancellationToken);
        return TokenSampleWriteOutcome.SemanticConflict;
    }

    private static async Task<TokenSampleWriteOutcome>
        InspectExistingLogicalTokenAsync(
            SqliteConnection connection,
            TokenSample sample,
            TokenSampleWriteOutcome missingOutcome,
            CancellationToken cancellationToken,
            SqliteTransaction? transaction = null)
    {
        await using var existingCommand = connection.CreateCommand();
        existingCommand.Transaction = transaction;
        existingCommand.CommandText =
            """
            SELECT semantic_fingerprint
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND provider = $provider
              AND logical_event_key = $logical_event_key
            LIMIT 1;
            """;
        AddParameter(
            existingCommand,
            "$quality_epoch",
            CurrentQualityEpoch);
        AddParameter(existingCommand, "$provider", sample.Provider);
        AddParameter(
            existingCommand,
            "$logical_event_key",
            sample.LogicalEventKey);
        await using var reader =
            await existingCommand.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return missingOutcome;
        }

        var existingFingerprint = reader.IsDBNull(0)
            ? null
            : reader.GetString(0);
        return string.Equals(
                existingFingerprint,
                sample.SemanticFingerprint,
                StringComparison.Ordinal)
            ? TokenSampleWriteOutcome.Duplicate
            : TokenSampleWriteOutcome.SemanticConflict;
    }

    private static async Task<bool> HasRecordedSemanticConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TokenSample sample,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT 1
            FROM logical_token_conflicts
            WHERE quality_epoch = $quality_epoch
              AND provider = $provider
              AND logical_event_key = $logical_event_key
              AND incoming_fingerprint = $incoming_fingerprint
            LIMIT 1;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$provider", sample.Provider);
        AddParameter(
            command,
            "$logical_event_key",
            sample.LogicalEventKey);
        AddParameter(
            command,
            "$incoming_fingerprint",
            sample.SemanticFingerprint);
        return await command.ExecuteScalarAsync(cancellationToken)
            is not null;
    }

    internal async Task<HashSet<(string LogicalEventKey, string Fingerprint)>>
        GetQuarantinedSemanticConflictKeysAsync(
            string provider,
            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT logical_event_key, incoming_fingerprint
            FROM logical_token_conflicts
            WHERE quality_epoch = $quality_epoch
              AND provider = $provider;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$provider", provider);
        var keys = new HashSet<(string LogicalEventKey, string Fingerprint)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add((reader.GetString(0), reader.GetString(1)));
        }

        return keys;
    }

    public async Task<TokenUsage?> GetLatestTokenTotalAsync(
        string provider,
        string sessionId,
        DateTimeOffset atOrBefore,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                input_tokens, cached_input_tokens, cache_write_input_tokens,
                output_tokens, reasoning_output_tokens, total_tokens
            FROM token_samples
            WHERE provider = $provider
              AND session_id = $session_id
              AND quality_epoch = $quality_epoch
              AND observed_at <= $at_or_before
            ORDER BY observed_at DESC,
                     CASE WHEN token_ordinal IS NULL THEN 0 ELSE 1 END DESC,
                     token_ordinal DESC,
                     rowid DESC
            LIMIT 1;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$at_or_before",
            atOrBefore.UtcDateTime.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadTokenUsage(reader, 0)
            : null;
    }

    internal async Task<string?> GetNewerCodexPageSourceAsync(
        string sessionId, ParsedTelemetryEvent metadata, DateTimeOffset after, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source_path FROM sessions
            WHERE provider = 'codex' AND session_id = $session_id AND quality_epoch = $quality_epoch
              AND last_event_at > $after AND source_path IS NOT NULL
              AND coverage IN ('full', 'tail_snapshot', 'live_exact') AND session_kind = $kind
              AND parent_session_id IS $parent AND thread_source IS $source
              AND agent_nickname IS $name AND agent_role IS $role
              AND agent_path IS $path AND agent_depth IS $depth
              AND started_at IS NOT NULL AND ($cli IS NULL OR cli_version IS NOT NULL);
            """;
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$after", after.UtcDateTime.ToString("O"));
        AddParameter(command, "$kind", metadata.SessionKind);
        AddParameter(command, "$parent", metadata.ForkedFromSessionId);
        AddParameter(command, "$source", metadata.ThreadSource);
        AddParameter(command, "$name", metadata.AgentNickname);
        AddParameter(command, "$role", metadata.AgentRole);
        AddParameter(command, "$path", metadata.AgentPath);
        AddParameter(command, "$depth", metadata.AgentDepth);
        AddParameter(command, "$cli", metadata.CliVersion);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task<string?> GetSessionSourcePathAsync(
        string provider,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source_path
            FROM sessions
            WHERE provider = $provider
              AND session_id = $session_id
              AND quality_epoch = $quality_epoch
            LIMIT 1;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    internal async Task<IReadOnlyDictionary<string, string>>
        GetCurrentHistorySourceDependenciesAsync(
            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                MIN(children.source_path) AS child_source_path,
                MIN(parents.source_path) AS parent_source_path
            FROM sessions AS children
            INNER JOIN sessions AS parents
                ON parents.quality_epoch = children.quality_epoch
               AND parents.provider = children.provider
               AND LOWER(parents.session_id)
                   = LOWER(children.parent_session_id)
            WHERE children.provider = 'codex'
              AND children.quality_epoch = $quality_epoch
              AND children.source_path IS NOT NULL
              AND parents.source_path IS NOT NULL
              AND children.parent_session_id IS NOT NULL
              AND LOWER(children.source_path) <> LOWER(parents.source_path)
            GROUP BY LOWER(children.source_path)
            HAVING COUNT(DISTINCT LOWER(parents.source_path)) = 1;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        var dependencies = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
        {
            dependencies.Add(reader.GetString(0), reader.GetString(1));
        }

        return dependencies;
    }

    public async Task<string?> GetSessionProjectPathAsync(
        string provider,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT project_path
            FROM sessions
            WHERE provider = $provider
              AND session_id = $session_id
              AND quality_epoch = $quality_epoch
            LIMIT 1;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task<bool> HasCurrentSessionForSourceAsync(
        string provider,
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT 1
            FROM sessions
            WHERE provider = $provider
              AND source_path = $source_path
              AND quality_epoch = $quality_epoch
            LIMIT 1;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal async Task<IReadOnlySet<string>> GetCurrentSessionSourcePathsAsync(
        string provider,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT DISTINCT source_path
            FROM sessions
            WHERE provider = $provider
              AND source_path IS NOT NULL
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    public async Task<int> UpsertTokenSamplesAsync(
        IReadOnlyList<TokenSample> samples,
        CancellationToken cancellationToken = default)
    {
        var result = await UpsertTokenSampleBatchAsync(
            samples.Select(static sample => new TokenSampleBatchItem(sample, true))
                .ToArray(),
            cancellationToken);
        return result.SamplesChanged;
    }

    internal async Task<TokenSampleBatchWriteResult> UpsertTokenSampleBatchAsync(
        IReadOnlyList<TokenSampleBatchItem> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return new TokenSampleBatchWriteResult(0, 0, null);
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await UpsertTokenSampleBatchCoreAsync(
            connection, (SqliteTransaction)transaction, items, cancellationToken);
        await CommitOverviewAsync(transaction, result.SamplesChanged > 0, cancellationToken);
        if (result.SamplesChanged > 0) MarkCodexCommitted();
        return result;
    }

    private async Task<TokenSampleBatchWriteResult> UpsertTokenSampleBatchCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<TokenSampleBatchItem> items,
        CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return new TokenSampleBatchWriteResult(0, 0, null);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        ConfigureTokenSampleCommand(command, items[0].Sample);

        var changed = 0;
        var exactChanged = 0;
        TokenSample? semanticConflict = null;
        foreach (var item in items)
        {
            var sample = item.Sample;
            if (!item.Persist)
            {
                if (string.IsNullOrWhiteSpace(sample.LogicalEventKey)
                    || sample.SemanticFingerprint is null)
                {
                    continue;
                }

                var inspection = await InspectExistingLogicalTokenAsync(
                    connection,
                    sample,
                    TokenSampleWriteOutcome.Duplicate,
                    cancellationToken,
                    transaction);
                if (inspection != TokenSampleWriteOutcome.SemanticConflict)
                {
                    continue;
                }

                // Invoke the conflict trigger without retaining this otherwise
                // non-persisted observation. The existing semantic mismatch
                // guarantees that the trigger quarantines it with RAISE(IGNORE).
                SetTokenSampleParameters(command, sample);
                await command.ExecuteNonQueryAsync(cancellationToken);
                semanticConflict = sample;
                break;
            }

            SetTokenSampleParameters(command, sample);
            var affected = await command.ExecuteNonQueryAsync(cancellationToken);
            if (affected > 0)
            {
                changed += affected;
                if (!sample.IsBaseline)
                {
                    exactChanged += affected;
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(sample.LogicalEventKey)
                || sample.SemanticFingerprint is null)
            {
                continue;
            }

            var outcome = await InspectExistingLogicalTokenAsync(
                connection,
                sample,
                TokenSampleWriteOutcome.Duplicate,
                cancellationToken,
                transaction);
            if (outcome == TokenSampleWriteOutcome.SemanticConflict)
            {
                semanticConflict = sample;
                break;
            }
        }

        await WriteAccountingQualityDiagnosticAsync(
            connection,
            cancellationToken,
            transaction);
        return new TokenSampleBatchWriteResult(
            changed,
            exactChanged,
            semanticConflict);
    }

    public Task InsertQuotaSampleAsync(
        string eventKey,
        string provider,
        string? sessionId,
        DateTimeOffset timestamp,
        QuotaWindow quota,
        CancellationToken cancellationToken = default) =>
        TryInsertQuotaSampleAsync(new(eventKey, provider, sessionId, timestamp, quota), cancellationToken);

    internal async Task<bool> TryInsertQuotaSampleAsync(QuotaSampleWrite sample, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var inserted = await InsertQuotaSampleCoreAsync(connection, transaction, sample, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (inserted) MarkCodexCommitted();
        return inserted;
    }

    private static async Task<bool> InsertQuotaSampleCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        QuotaSampleWrite sample,
        CancellationToken cancellationToken,
        bool recordUnscopedAnomaly = true)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            INSERT INTO quota_samples (
                event_key, provider, session_id, observed_at, window_name, used_percent,
                window_minutes, resets_at, plan_type, provenance, source, fetched_at,
                quality_epoch
            )
            SELECT
                $event_key, $provider, $session_id, $observed_at, $window_name, $used_percent,
                $window_minutes, $resets_at, $plan_type, $provenance, $source, $fetched_at,
                $quality_epoch
            WHERE $deduplicate_rollout = 0 OR NOT EXISTS (
                SELECT 1 FROM quota_samples AS prior
                WHERE {SameRolloutQuotaReadingSql("$")})
            ON CONFLICT(event_key) DO UPDATE SET
                provider = excluded.provider,
                session_id = excluded.session_id,
                observed_at = excluded.observed_at,
                window_name = excluded.window_name,
                used_percent = excluded.used_percent,
                window_minutes = excluded.window_minutes,
                resets_at = excluded.resets_at,
                plan_type = excluded.plan_type,
                provenance = excluded.provenance,
                source = excluded.source,
                fetched_at = excluded.fetched_at,
                quality_epoch = excluded.quality_epoch
            WHERE excluded.quality_epoch > quota_samples.quality_epoch;
            """;
        AddParameter(command, "$event_key", sample.EventKey);
        AddParameter(command, "$provider", sample.Provider);
        AddParameter(command, "$session_id", sample.SessionId);
        AddParameter(command, "$observed_at", sample.Timestamp.UtcDateTime.ToString("O"));
        AddParameter(command, "$window_name", sample.Quota.WindowName);
        AddParameter(command, "$used_percent", sample.Quota.UsedPercent);
        AddParameter(command, "$window_minutes", sample.Quota.WindowMinutes);
        AddParameter(command, "$resets_at", sample.Quota.ResetsAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$plan_type", sample.Quota.PlanType);
        AddParameter(command, "$provenance", sample.Quota.Provenance.ToString());
        AddParameter(command, "$source", sample.Quota.Source);
        AddParameter(
            command,
            "$fetched_at",
            (sample.Quota.FetchedAt ?? sample.Timestamp).UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        // Only the old JSONL projection has path-derived identities. Scoped
        // v12 observations and app-server batches have independent identities.
        AddParameter(command, "$deduplicate_rollout",
            recordUnscopedAnomaly && sample.Provider == "codex"
            && sample.Quota.Source == QuotaSources.CodexLocalJsonl
            && !string.IsNullOrWhiteSpace(sample.SessionId) ? 1 : 0);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) return false;
        if (recordUnscopedAnomaly)
        {
            var requiredTransaction = transaction
                ?? throw new InvalidOperationException(
                    "Quota v12 writes require a transaction.");
            await RecordUnscopedQuotaAnomalyV12Async(
                connection,
                requiredTransaction,
                sample,
                materialFingerprint: null,
                cancellationToken);
            await AdmitLegacyCurrentQuotaSampleV12CoreAsync(
                connection,
                requiredTransaction,
                sample,
                cancellationToken);
        }
        return true;
    }

    public async Task<bool> InsertToolObservationAsync(ToolObservation observation, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var inserted = await InsertToolObservationCoreAsync(
            connection,
            transaction: null,
            observation,
            cancellationToken);
        if (inserted) MarkRunwayFilterCommitted();
        return inserted;
    }

    private static async Task<bool> InsertToolObservationCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        ToolObservation observation,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO tool_events (
                event_key, provider, session_id, observed_at, tool_name,
                tool_namespace, call_id, duration_ms, project_path, quality_epoch
            ) VALUES (
                $event_key, $provider, $session_id, $observed_at, $tool_name,
                $tool_namespace, $call_id, $duration_ms, $project_path, $quality_epoch
            )
            ON CONFLICT(event_key) DO UPDATE SET
                provider = excluded.provider,
                session_id = excluded.session_id,
                observed_at = excluded.observed_at,
                tool_name = excluded.tool_name,
                tool_namespace = excluded.tool_namespace,
                call_id = excluded.call_id,
                duration_ms = excluded.duration_ms,
                project_path = excluded.project_path,
                quality_epoch = excluded.quality_epoch
            WHERE excluded.quality_epoch > tool_events.quality_epoch;
            """;
        AddParameter(command, "$event_key", observation.EventKey);
        AddParameter(command, "$provider", observation.Provider);
        AddParameter(command, "$session_id", observation.SessionId);
        AddParameter(command, "$observed_at", observation.Timestamp.UtcDateTime.ToString("O"));
        AddParameter(command, "$tool_name", observation.ToolName);
        AddParameter(command, "$tool_namespace", observation.ToolNamespace);
        AddParameter(command, "$call_id", observation.CallId);
        AddParameter(command, "$duration_ms", observation.DurationMilliseconds);
        AddParameter(command, "$project_path", observation.ProjectPath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> InsertMessageAsync(MessageObservation observation, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await InsertMessageCoreAsync(
            connection,
            transaction: null,
            observation,
            cancellationToken);
    }

    private static async Task<bool> InsertMessageCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        MessageObservation observation,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO messages (
                event_key, provider, session_id, observed_at, role, content, project_path,
                quality_epoch
            ) VALUES (
                $event_key, $provider, $session_id, $observed_at, $role, $content, $project_path,
                $quality_epoch
            )
            ON CONFLICT(event_key) DO UPDATE SET
                provider = excluded.provider,
                session_id = excluded.session_id,
                observed_at = excluded.observed_at,
                role = excluded.role,
                content = excluded.content,
                project_path = excluded.project_path,
                quality_epoch = excluded.quality_epoch
            WHERE excluded.quality_epoch > messages.quality_epoch;
            """;
        AddParameter(command, "$event_key", observation.EventKey);
        AddParameter(command, "$provider", observation.Provider);
        AddParameter(command, "$session_id", observation.SessionId);
        AddParameter(command, "$observed_at", observation.Timestamp.UtcDateTime.ToString("O"));
        AddParameter(command, "$role", observation.Role);
        AddParameter(command, "$content", observation.Content);
        AddParameter(command, "$project_path", observation.ProjectPath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task UpsertCheckpointAsync(CollectorCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        await StoreWaitingPositionsAsync(connection, transaction, checkpoint.SourcePath, cancellationToken);
        await UpsertCheckpointCoreAsync(connection, transaction, checkpoint, cancellationToken);
        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken), null, checkpoint.SourcePath);
    }

    private static async Task UpsertCheckpointCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CollectorCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO collector_checkpoints (
                source_path, byte_offset, file_length, last_write_at, pending_reason,
                next_token_ordinal, token_ordinal_contract, updated_at,
                quality_epoch
            ) VALUES (
                $source_path, $byte_offset, $file_length, $last_write_at, $pending_reason,
                $next_token_ordinal, $token_ordinal_contract, $updated_at,
                $quality_epoch
            )
            ON CONFLICT(source_path) DO UPDATE SET
                byte_offset = excluded.byte_offset,
                file_length = excluded.file_length,
                last_write_at = excluded.last_write_at,
                pending_reason = excluded.pending_reason,
                next_token_ordinal = excluded.next_token_ordinal,
                token_ordinal_contract =
                    excluded.token_ordinal_contract,
                updated_at = excluded.updated_at,
                quality_epoch = excluded.quality_epoch;
            """;
        AddParameter(command, "$source_path", checkpoint.SourcePath);
        AddParameter(command, "$byte_offset", checkpoint.ByteOffset);
        AddParameter(command, "$file_length", checkpoint.FileLength);
        AddParameter(command, "$last_write_at", checkpoint.LastWriteAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$pending_reason", checkpoint.PendingReason);
        AddParameter(
            command,
            "$next_token_ordinal",
            checkpoint.NextTokenOrdinal);
        AddParameter(
            command,
            "$token_ordinal_contract",
            checkpoint.TokenOrdinalContract);
        AddParameter(command, "$updated_at", checkpoint.UpdatedAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<CollectorCheckpoint?> GetCheckpointAsync(string sourcePath, CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(async () =>
        {
            await using var connection = await OpenAsync(cancellationToken);
            return await ReadStoredCheckpointAsync(connection, null, sourcePath, cancellationToken) is { } stored
                ? WithWaiting(stored) : null;
        });

    internal Task<IReadOnlyDictionary<string, CollectorCheckpoint>>
        GetCollectorCheckpointsAsync(CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(() => QueryCollectorCheckpointsAsync(cancellationToken));

    private async Task<IReadOnlyDictionary<string, CollectorCheckpoint>>
        QueryCollectorCheckpointsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source_path, byte_offset, file_length, last_write_at,
                   pending_reason, updated_at, next_token_ordinal,
                   token_ordinal_contract
            FROM collector_checkpoints
            WHERE quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var checkpoints = new Dictionary<string, CollectorCheckpoint>(
            StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
        {
            var checkpoint = new CollectorCheckpoint(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                DateTimeOffset.Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5)))
            {
                NextTokenOrdinal = reader.IsDBNull(6)
                    ? null
                    : reader.GetInt64(6),
                TokenOrdinalContract = reader.IsDBNull(7)
                    ? CodexSemanticContract.UntrustedTokenOrdinalContractId
                    : reader.GetString(7)
            };
            checkpoints[checkpoint.SourcePath] = WithWaiting(checkpoint);
        }

        return checkpoints;
    }

    public async Task<bool> CompleteSchemaV4MetadataReplayAsync(
        CollectorCheckpoint expected,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE collector_checkpoints
            SET pending_reason = NULL,
                updated_at = $updated_at
            WHERE source_path = $source_path
              AND byte_offset = $byte_offset
              AND file_length = $file_length
              AND last_write_at = $last_write_at
              AND pending_reason = 'schema_v4_metadata_replay'
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$source_path", expected.SourcePath);
        AddParameter(command, "$byte_offset", expected.ByteOffset);
        AddParameter(command, "$file_length", expected.FileLength);
        AddParameter(
            command,
            "$last_write_at",
            expected.LastWriteAt.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$updated_at",
            DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task UpsertSourceContinuityMarkerAsync(
        SourceContinuityMarker marker,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        var published = SnapshotRevisions is not null && marker.Scope is "history" or CodexQuotaHistoryBackfill.ContinuityScope;
        if (published && marker == await ReadSourceContinuityMarkerAsync(
                connection, transaction, marker.Scope, marker.SourcePath, cancellationToken)) return;
        await StoreWaitingPositionsAsync(connection, transaction, marker.SourcePath, cancellationToken);
        await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, marker, cancellationToken);
        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken), null, marker.SourcePath);
        if (published) MarkHistoryCommitted(false);
    }

    private static async Task UpsertSourceContinuityMarkerCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO source_continuity_markers (
                scope, source_path, byte_offset, fingerprint, updated_at, quality_epoch
            ) VALUES (
                $scope, $source_path, $byte_offset, $fingerprint, $updated_at, $quality_epoch
            )
            ON CONFLICT(scope, source_path) DO UPDATE SET
                byte_offset = excluded.byte_offset,
                fingerprint = excluded.fingerprint,
                updated_at = excluded.updated_at,
                quality_epoch = excluded.quality_epoch;
            """;
        AddParameter(command, "$scope", marker.Scope);
        AddParameter(command, "$source_path", marker.SourcePath);
        AddParameter(command, "$byte_offset", marker.ByteOffset);
        AddParameter(command, "$fingerprint", marker.Fingerprint);
        AddParameter(command, "$updated_at", marker.UpdatedAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<SourceContinuityMarker?> GetSourceContinuityMarkerAsync(
        string scope,
        string sourcePath,
        CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(async () =>
        {
            await using var connection = await OpenAsync(cancellationToken);
            return WithWaiting(await ReadStoredContinuityMarkerAsync(
                connection, null, scope, sourcePath, cancellationToken), scope, sourcePath);
        });

    public Task<IReadOnlyList<SourceContinuityMarker>> GetSourceContinuityMarkersAsync(
        string scope,
        CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(() => QuerySourceContinuityMarkersAsync(scope, cancellationToken));

    private async Task<IReadOnlyList<SourceContinuityMarker>> QuerySourceContinuityMarkersAsync(
        string scope,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT scope, source_path, byte_offset, fingerprint, updated_at
            FROM source_continuity_markers
            WHERE scope = $scope
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$scope", scope);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new List<SourceContinuityMarker>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var marker = new SourceContinuityMarker(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4)));
            result.Add(WithWaiting(marker, scope, marker.SourcePath)!);
        }

        return result;
    }

    public async Task<IReadOnlyList<SourceContinuityMarker>> FindSourceContinuityMarkersAsync(
        string scope,
        long byteOffset,
        string fingerprint,
        CancellationToken cancellationToken = default)
    {
        await FlushSourceProgressAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT scope, source_path, byte_offset, fingerprint, updated_at
            FROM source_continuity_markers
            WHERE scope = $scope
              AND byte_offset = $byte_offset
              AND fingerprint = $fingerprint
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$scope", scope);
        AddParameter(command, "$byte_offset", byteOffset);
        AddParameter(command, "$fingerprint", fingerprint);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new List<SourceContinuityMarker>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new SourceContinuityMarker(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4))));
        }

        return result;
    }

    public async Task ReassociateHistorySourceAsync(
        string previousSourcePath,
        string currentSourcePath,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(
                previousSourcePath,
                currentSourcePath,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        await StoreWaitingPositionsAsync(connection, (SqliteTransaction)transaction, previousSourcePath, cancellationToken);
        foreach (var table in new[]
                 {
                     "history_backfill_files",
                     "history_backfill_issues",
                     "history_token_fingerprints"
                 })
        {
            await EnsureHistoryReassociationTargetIsAvailableAsync(
                connection,
                (SqliteTransaction)transaction,
                table,
                previousSourcePath,
                currentSourcePath,
                cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText =
                $"UPDATE {table} SET source_path = $current "
                + "WHERE source_path = $previous "
                + "AND quality_epoch = $quality_epoch "
                + "AND replay_contract_version = $replay_contract_version;";
            AddParameter(command, "$current", currentSourcePath);
            AddParameter(command, "$previous", previousSourcePath);
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                command,
                "$replay_contract_version",
                CurrentHistoryReplayContract);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await ReassociateHistoryFingerprintV10Async(
            connection,
            (SqliteTransaction)transaction,
            previousSourcePath,
            currentSourcePath,
            cancellationToken);

        await using (var markerCommand = connection.CreateCommand())
        {
            await EnsureHistoryReassociationTargetIsAvailableAsync(
                connection,
                (SqliteTransaction)transaction,
                "source_continuity_markers",
                previousSourcePath,
                currentSourcePath,
                cancellationToken);
            markerCommand.Transaction = (SqliteTransaction)transaction;
            markerCommand.CommandText =
                """
                UPDATE source_continuity_markers
                SET source_path = $current
                WHERE scope = 'history'
                  AND source_path = $previous
                  AND quality_epoch = $quality_epoch;
                """;
            AddParameter(markerCommand, "$current", currentSourcePath);
            AddParameter(markerCommand, "$previous", previousSourcePath);
            AddParameter(markerCommand, "$quality_epoch", CurrentQualityEpoch);
            await markerCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken), null, previousSourcePath);
    }

    private static async Task EnsureHistoryReassociationTargetIsAvailableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string previousSourcePath,
        string currentSourcePath,
        CancellationToken cancellationToken)
    {
        var isContinuityMarker = string.Equals(
            table,
            "source_continuity_markers",
            StringComparison.Ordinal);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT
                EXISTS (
                    SELECT 1
                    FROM {table}
                    WHERE source_path = $previous
                      AND quality_epoch = $quality_epoch
                      {(isContinuityMarker
                          ? "AND scope = 'history'"
                          : "AND replay_contract_version = $replay_contract_version")}
                ),
                EXISTS (
                    SELECT 1
                    FROM {table}
                    WHERE source_path = $current
                      AND quality_epoch = $quality_epoch
                      {(isContinuityMarker
                          ? "AND scope = 'history'"
                          : "AND replay_contract_version = $replay_contract_version")}
                );
            """;
        AddParameter(command, "$previous", previousSourcePath);
        AddParameter(command, "$current", currentSourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        if (!isContinuityMarker)
        {
            AddParameter(
                command,
                "$replay_contract_version",
                CurrentHistoryReplayContract);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken)
            && reader.GetInt64(0) != 0
            && reader.GetInt64(1) != 0)
        {
            throw new InvalidOperationException(
                $"History source reassociation would collide in {table}; "
                + "the transaction was left unchanged.");
        }
    }

    public async Task UpsertHistoryBackfillCheckpointAsync(
        HistoryBackfillCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        if (await ReadHistoryCheckpointAsync(connection, transaction, checkpoint.SourcePath, cancellationToken) == checkpoint)
            return;
        await StoreWaitingPositionsAsync(connection, transaction, checkpoint.SourcePath, cancellationToken);
        await UpsertHistoryBackfillCheckpointCoreAsync(connection, transaction, checkpoint, cancellationToken);
        await CommitWithPositionAsync(() => transaction.CommitAsync(cancellationToken), null, checkpoint.SourcePath);
        MarkHistoryCommitted(false);
    }

    private static async Task UpsertHistoryBackfillCheckpointCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HistoryBackfillCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Assigning even an unchanged session_id rewrites two indexes.
        // A new row or a changed owner still takes the full upsert path.
        const string progress = """
            byte_offset = $byte_offset,
            file_length = $file_length,
            last_write_at = $last_write_at,
            state = $state,
            pending_reason = $pending_reason,
            previous_input_tokens = $previous_input_tokens,
            previous_cached_input_tokens = $previous_cached_input_tokens,
            previous_cache_write_input_tokens = $previous_cache_write_input_tokens,
            previous_output_tokens = $previous_output_tokens,
            previous_reasoning_output_tokens = $previous_reasoning_output_tokens,
            previous_total_tokens = $previous_total_tokens,
            sequence_trusted = $sequence_trusted,
            token_events = $token_events,
            exact_samples = $exact_samples,
            parse_errors = $parse_errors,
            skipped_oversized_lines = $skipped_oversized_lines,
            updated_at = $updated_at,
            completed_at = $completed_at,
            next_token_ordinal = $next_token_ordinal,
            token_ordinal_contract = $token_ordinal_contract
            """;
        const string sameOwner = $"""
            UPDATE history_backfill_files SET
            {progress}
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
              AND source_path = $source_path
              AND session_id = $session_id;
            """;
        const string upsert = $"""
            INSERT INTO history_backfill_files (
                source_path, byte_offset, file_length, last_write_at, state, pending_reason,
                session_id, previous_input_tokens, previous_cached_input_tokens,
                previous_cache_write_input_tokens, previous_output_tokens,
                previous_reasoning_output_tokens, previous_total_tokens, sequence_trusted, token_events,
                exact_samples, parse_errors, skipped_oversized_lines, updated_at, completed_at,
                quality_epoch, replay_contract_version, next_token_ordinal,
                token_ordinal_contract
            ) VALUES (
                $source_path, $byte_offset, $file_length, $last_write_at, $state, $pending_reason,
                $session_id, $previous_input_tokens, $previous_cached_input_tokens,
                $previous_cache_write_input_tokens, $previous_output_tokens,
                $previous_reasoning_output_tokens, $previous_total_tokens, $sequence_trusted, $token_events,
                $exact_samples, $parse_errors, $skipped_oversized_lines, $updated_at, $completed_at,
                $quality_epoch, $replay_contract_version, $next_token_ordinal,
                $token_ordinal_contract
            )
            ON CONFLICT(
                quality_epoch,
                replay_contract_version,
                source_path) DO UPDATE SET
                session_id = excluded.session_id,
            {progress};
            """;
        AddParameter(command, "$source_path", checkpoint.SourcePath);
        AddParameter(command, "$byte_offset", checkpoint.ByteOffset);
        AddParameter(command, "$file_length", checkpoint.FileLength);
        AddParameter(command, "$last_write_at", checkpoint.LastWriteAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$state", checkpoint.State);
        AddParameter(command, "$pending_reason", checkpoint.PendingReason);
        AddParameter(command, "$session_id", checkpoint.SessionId);
        AddTokenUsageParameters(command, checkpoint.PreviousTotal, "previous_");
        AddParameter(command, "$sequence_trusted", checkpoint.SequenceTrusted ? 1 : 0);
        AddParameter(command, "$token_events", checkpoint.TokenEvents);
        AddParameter(command, "$exact_samples", checkpoint.ExactSamples);
        AddParameter(command, "$parse_errors", checkpoint.ParseErrors);
        AddParameter(command, "$skipped_oversized_lines", checkpoint.SkippedOversizedLines);
        AddParameter(command, "$updated_at", checkpoint.UpdatedAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$completed_at", checkpoint.CompletedAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$replay_contract_version",
            CurrentHistoryReplayContract);
        AddParameter(command, "$next_token_ordinal", StoredNextTokenOrdinal(checkpoint));
        AddParameter(
            command,
            "$token_ordinal_contract",
            checkpoint.TokenOrdinalContract);
        command.CommandText = sameOwner;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 0)
            return;
        command.CommandText = upsert;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static long? StoredNextTokenOrdinal(HistoryBackfillCheckpoint checkpoint) =>
        string.Equals(
            checkpoint.TokenOrdinalContract,
            CodexTokenEnvelopeClassifier.CurrentOrdinalContract,
            StringComparison.Ordinal)
            ? checkpoint.NextTokenOrdinal ?? checkpoint.TokenEvents
            : null;

    internal async Task<TokenSampleBatchWriteResult> PublishHistoryChunkAsync(
        IReadOnlyList<TokenSampleBatchItem> samples,
        IReadOnlyList<HistoryTokenFingerprint> fingerprints,
        SessionSnapshot? session,
        HistoryBackfillCheckpoint checkpoint,
        SourceContinuityMarker? continuityMarker,
        HistoryByteZeroRootCandidate? expectedCandidate = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await WaitForProgressAnnouncementAsync(cancellationToken);
        await StoreWaitingPositionsAsync(connection, transaction, checkpoint.SourcePath, cancellationToken);
        if (expectedCandidate is not null
            && await GetHistoryByteZeroRootCandidateCoreAsync(
                connection, transaction, expectedCandidate.SourcePath,
                cancellationToken) != expectedCandidate)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new HistoryCandidateChangedException();
        }
        var historyChanged = SnapshotRevisions is not null
            && (await ReadStoredHistoryCheckpointAsync(connection, transaction, checkpoint.SourcePath, cancellationToken) != checkpoint
                || continuityMarker is not null && await ReadStoredContinuityMarkerAsync(connection,
                    transaction, continuityMarker.Scope, checkpoint.SourcePath, cancellationToken) != continuityMarker);
        var result = await UpsertTokenSampleBatchCoreAsync(
            connection, transaction, samples, cancellationToken);
        if (result.SemanticConflict is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return result with { SamplesChanged = 0, ExactSamplesChanged = 0 };
        }

        await UpsertHistoryTokenFingerprintsCoreAsync(
            connection, transaction, fingerprints, cancellationToken);
        if (session is not null)
        {
            await UpsertSessionCoreAsync(
                connection,
                transaction,
                session,
                updateSourceLifecycle: false,
                cancellationToken);
        }

        await UpsertHistoryBackfillCheckpointCoreAsync(
            connection, transaction, checkpoint, cancellationToken);
        if (continuityMarker is not null)
        {
            await UpsertSourceContinuityMarkerCoreAsync(
                connection,
                transaction,
                continuityMarker,
                cancellationToken);
        }
        await CommitWithPositionAsync(
            () => CommitOverviewAsync(transaction, result.SamplesChanged > 0, cancellationToken), null, checkpoint.SourcePath);
        if (historyChanged) MarkHistoryCommitted(result.SamplesChanged > 0);
        else if (result.SamplesChanged > 0) MarkCodexCommitted();
        if (session is not null) MarkRunwayFilterCommitted();
        return result;
    }

    public Task<IReadOnlyDictionary<string, HistoryBackfillCheckpoint>>
        GetHistoryBackfillCheckpointsAsync(CancellationToken cancellationToken = default) =>
        ReadPositionsAsync(() => QueryHistoryBackfillCheckpointsAsync(cancellationToken));

    private async Task<IReadOnlyDictionary<string, HistoryBackfillCheckpoint>>
        QueryHistoryBackfillCheckpointsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                source_path, byte_offset, file_length, last_write_at, state, pending_reason,
                session_id, previous_input_tokens, previous_cached_input_tokens,
                previous_cache_write_input_tokens, previous_output_tokens,
                previous_reasoning_output_tokens, previous_total_tokens, sequence_trusted, token_events,
                exact_samples, parse_errors, skipped_oversized_lines, updated_at, completed_at,
                next_token_ordinal, token_ordinal_contract
            FROM history_backfill_files
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$replay_contract_version",
            CurrentHistoryReplayContract);
        var result = new Dictionary<string, HistoryBackfillCheckpoint>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var checkpoint = ReadHistoryBackfillCheckpoint(reader);
            result[checkpoint.SourcePath] = WithWaiting(checkpoint);
        }

        return result;
    }

    internal async Task<HistoryBackfillCheckpoint?>
        GetHistoryBackfillCheckpointAsync(
            string sourcePath,
            CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        return await ReadPositionsAsync(async () =>
        {
            await using var connection = await OpenAsync(cancellationToken);
            return await ReadStoredHistoryCheckpointAsync(connection, null, sourcePath, cancellationToken) is { } stored
                ? WithWaiting(stored) : null;
        });
    }

    private static async Task<HistoryBackfillCheckpoint?> ReadStoredHistoryCheckpointAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sourcePath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                source_path, byte_offset, file_length, last_write_at, state, pending_reason,
                session_id, previous_input_tokens, previous_cached_input_tokens,
                previous_cache_write_input_tokens, previous_output_tokens,
                previous_reasoning_output_tokens, previous_total_tokens, sequence_trusted, token_events,
                exact_samples, parse_errors, skipped_oversized_lines, updated_at, completed_at,
                next_token_ordinal, token_ordinal_contract
            FROM history_backfill_files
            WHERE source_path = $source_path
              AND quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
            LIMIT 1;
            """;
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$replay_contract_version",
            CurrentHistoryReplayContract);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadHistoryBackfillCheckpoint(reader);
    }

    private static HistoryBackfillCheckpoint ReadHistoryBackfillCheckpoint(
        SqliteDataReader reader)
    {
        TokenUsage? previous = reader.IsDBNull(12)
            ? null
            : ReadTokenUsage(reader, 7);
        return new HistoryBackfillCheckpoint(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            DateTimeOffset.Parse(reader.GetString(3)),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            previous,
            reader.GetInt64(13) != 0,
            reader.GetInt64(14),
            reader.GetInt64(15),
            reader.GetInt64(16),
            reader.GetInt64(17),
            DateTimeOffset.Parse(reader.GetString(18)),
            reader.IsDBNull(19) ? null : DateTimeOffset.Parse(reader.GetString(19)),
            reader.IsDBNull(20) ? null : reader.GetInt64(20),
            reader.GetString(21));
    }

    internal async Task<bool> HasCanonicalRootSessionAsync(
        string sourcePath,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT 1
            FROM sessions
            WHERE provider = 'codex'
              AND source_path = $source_path
              AND session_id = $session_id
              AND parent_session_id IS NULL
              AND session_kind = 'root'
              AND quality_epoch = $quality_epoch
            LIMIT 1;
            """;
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal async Task<HistoryByteZeroRootAssessment?>
        GetNextPriorityHistoryByteZeroRootAsync(
            DateTimeOffset latestLastWriteAt,
            long maximumSourceBytes,
            Func<string, bool> sourceAllowed,
            CancellationToken cancellationToken = default)
    {
        if (maximumSourceBytes <= 0)
        {
            return null;
        }

        // The query below joins stored positions. Only a file quiet since the given time can be selected, so a
        // waiting position matters here only while the collector catches up with a file that has long been quiet.
        var growing = _progress.Rows<CollectorCheckpoint>(SourceProgressBuffer.Collector);
        if (growing.Any(row => row.Current.LastWriteAt <= latestLastWriteAt))
            await FlushSourceProgressAsync(cancellationToken);
        var stillGrowing = growing.Where(row => row.Current.LastWriteAt > latestLastWriteAt)
            .Select(static row => row.Current.SourcePath).ToHashSet(StringComparer.Ordinal);
        await using var connection = await OpenAsync(cancellationToken);
        var sourcePaths = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT s.source_path
                FROM sessions AS s
                JOIN collector_checkpoints AS c
                  ON c.source_path = s.source_path
                 AND c.quality_epoch = $quality_epoch
                JOIN source_lifecycle AS lifecycle
                  ON lifecycle.source_path = s.source_path COLLATE NOCASE
                 AND lifecycle.state = 'present'
                JOIN source_continuity_markers AS marker
                  ON marker.scope = 'collector'
                 AND marker.source_path = s.source_path
                 AND marker.quality_epoch = $quality_epoch
                 AND marker.byte_offset = c.byte_offset
                LEFT JOIN history_backfill_files AS history
                  ON history.source_path = s.source_path
                 AND history.quality_epoch = $quality_epoch
                 AND history.replay_contract_version = $replay_contract_version
                WHERE s.quality_epoch = $quality_epoch
                  AND s.provider = 'codex'
                  AND s.parent_session_id IS NULL
                  AND s.session_kind = 'root'
                  AND COALESCE(s.agent_depth, 0) = 0
                  AND NULLIF(TRIM(s.agent_path), '') IS NULL
                  AND c.byte_offset = c.file_length
                  AND c.file_length > 0
                  AND c.file_length <= $maximum_source_bytes
                  AND c.last_write_at <= $latest_last_write_at
                  AND history.source_path IS NULL
                GROUP BY s.source_path
                HAVING COUNT(*) = 1
                ORDER BY c.last_write_at DESC, s.source_path ASC
                LIMIT 256;
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                command,
                "$replay_contract_version",
                CurrentHistoryReplayContract);
            AddParameter(command, "$maximum_source_bytes", maximumSourceBytes);
            AddParameter(
                command,
                "$latest_last_write_at",
                latestLastWriteAt.UtcDateTime.ToString("O"));
            await using var reader =
                await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sourcePaths.Add(reader.GetString(0));
            }
        }

        foreach (var sourcePath in sourcePaths)
        {
            if (stillGrowing.Contains(sourcePath) || !sourceAllowed(sourcePath))
            {
                continue;
            }

            var assessment = await AssessHistoryByteZeroRootCoreAsync(
                connection,
                transaction: null,
                sourcePath,
                cancellationToken);
            return assessment;
        }

        return null;
    }

    internal async Task<HistoryByteZeroRootCandidate?>
        GetHistoryByteZeroRootCandidateAsync(
            string sourcePath,
            CancellationToken cancellationToken = default)
    {
        var assessment = await AssessHistoryByteZeroRootAsync(
            sourcePath,
            cancellationToken);
        return assessment.Kind == HistoryByteZeroRootAssessmentKind.Eligible
            ? assessment.Candidate
            : null;
    }

    internal async Task<HistoryByteZeroRootAssessment>
        AssessHistoryByteZeroRootAsync(
            string sourcePath,
            CancellationToken cancellationToken = default,
            bool activePrefix = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        sourcePath = Path.GetFullPath(sourcePath);
        async Task<HistoryByteZeroRootAssessment> AssessStoredAsync()
        {
            await using var connection = await OpenAsync(cancellationToken);
            return await AssessHistoryByteZeroRootCoreAsync(
                connection,
                transaction: null,
                sourcePath,
                cancellationToken, activePrefix);
        }

        var (assessment, waiting) = await ReadPositionsAsync(
            async () => (await AssessStoredAsync(), _progress.List(sourcePath).Length > 0));
        // A sub-agent's file is no root whatever its positions say, and it is asked about after every append.
        if (!waiting || assessment.Reason == NotParentlessRootScope) return assessment;
        await FlushSourceProgressAsync(cancellationToken);
        return await AssessStoredAsync();
    }

    private const string NotParentlessRootScope = "not_parentless_root_scope";

    private static async Task<HistoryByteZeroRootCandidate?>
        GetHistoryByteZeroRootCandidateCoreAsync(
            SqliteConnection connection,
            SqliteTransaction? transaction,
            string sourcePath,
            CancellationToken cancellationToken)
    {
        var assessment = await AssessHistoryByteZeroRootCoreAsync(
            connection,
            transaction,
            sourcePath,
            cancellationToken);
        return assessment.Kind == HistoryByteZeroRootAssessmentKind.Eligible
            ? assessment.Candidate
            : null;
    }

    private static async Task<HistoryByteZeroRootAssessment>
        AssessHistoryByteZeroRootCoreAsync(
            SqliteConnection connection,
            SqliteTransaction? transaction,
            string sourcePath,
            CancellationToken cancellationToken,
            bool activePrefix = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            WITH root_sessions AS (
                SELECT session_id
                FROM sessions
                WHERE provider = 'codex'
                  AND source_path = $source_path
                  AND quality_epoch = $quality_epoch
                  AND parent_session_id IS NULL
                  AND session_kind = 'root'
                  AND COALESCE(agent_depth, 0) = 0
                  AND NULLIF(TRIM(agent_path), '') IS NULL
            ), source_sessions AS (
                SELECT session_id
                FROM sessions
                WHERE provider = 'codex'
                  AND source_path = $source_path
                  AND quality_epoch = $quality_epoch
            )
            SELECT
                (SELECT COUNT(*) FROM root_sessions),
                (SELECT MIN(session_id) FROM root_sessions),
                (SELECT COUNT(*) FROM source_sessions),
                (SELECT state FROM source_lifecycle
                  WHERE source_path = $source_path LIMIT 1),
                (SELECT byte_offset FROM collector_checkpoints
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT file_length FROM collector_checkpoints
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT last_write_at FROM collector_checkpoints
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT pending_reason FROM collector_checkpoints
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT next_token_ordinal FROM collector_checkpoints
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT token_ordinal_contract FROM collector_checkpoints
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT byte_offset FROM source_continuity_markers
                  WHERE scope = 'collector'
                    AND source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT fingerprint FROM source_continuity_markers
                  WHERE scope = 'collector'
                    AND source_path = $source_path
                    AND quality_epoch = $quality_epoch LIMIT 1),
                (SELECT state FROM history_backfill_files
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch
                    AND replay_contract_version = $replay_contract_version LIMIT 1),
                (SELECT pending_reason FROM history_backfill_files
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch
                    AND replay_contract_version = $replay_contract_version LIMIT 1),
                (SELECT byte_offset FROM history_backfill_files
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch
                    AND replay_contract_version = $replay_contract_version LIMIT 1),
                (SELECT token_events FROM history_backfill_files
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch
                    AND replay_contract_version = $replay_contract_version LIMIT 1),
                (SELECT exact_samples FROM history_backfill_files
                  WHERE source_path = $source_path
                    AND quality_epoch = $quality_epoch
                    AND replay_contract_version = $replay_contract_version LIMIT 1);
            """;
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidDataException(
                "The byte-zero root assessment query returned no row.");
        }

        var rootCount = reader.GetInt64(0);
        var sessionId = reader.IsDBNull(1) ? null : reader.GetString(1);
        var sourceSessionCount = reader.GetInt64(2);
        var lifecycleState = reader.IsDBNull(3) ? null : reader.GetString(3);
        long? collectorOffset = reader.IsDBNull(4) ? null : reader.GetInt64(4);
        long? collectorLength = reader.IsDBNull(5) ? null : reader.GetInt64(5);
        var collectorLastWrite = reader.IsDBNull(6) ? null : reader.GetString(6);
        var collectorPending = reader.IsDBNull(7) ? null : reader.GetString(7);
        long? collectorNextTokenOrdinal = reader.IsDBNull(8)
            ? null
            : reader.GetInt64(8);
        var collectorOrdinalContract = reader.IsDBNull(9)
            ? null
            : reader.GetString(9);
        long? markerOffset = reader.IsDBNull(10) ? null : reader.GetInt64(10);
        var markerFingerprint = reader.IsDBNull(11) ? null : reader.GetString(11);
        var historyState = reader.IsDBNull(12) ? null : reader.GetString(12);
        var historyReason = reader.IsDBNull(13) ? null : reader.GetString(13);
        long? historyOffset = reader.IsDBNull(14) ? null : reader.GetInt64(14);
        long? historyTokenEvents = reader.IsDBNull(15) ? null : reader.GetInt64(15);
        long? historyExactSamples = reader.IsDBNull(16) ? null : reader.GetInt64(16);
        var isTargetedDeferral = string.Equals(
                historyState,
                "invalidated",
                StringComparison.Ordinal)
            && historyReason?.StartsWith(
                "targeted_root_deferred:",
                StringComparison.Ordinal) == true
            && historyOffset == 0
            && historyTokenEvents == 0
            && historyExactSamples == 0;
        var evidence = string.Join(
            "|",
            sourcePath,
            rootCount,
            sessionId ?? "",
            sourceSessionCount,
            lifecycleState ?? "",
            collectorOffset?.ToString() ?? "",
            collectorLength?.ToString() ?? "",
            collectorLastWrite ?? "",
            collectorPending ?? "",
            collectorNextTokenOrdinal?.ToString() ?? "",
            collectorOrdinalContract ?? "",
            markerOffset?.ToString() ?? "",
            markerFingerprint ?? "");
        var evidenceKey = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(evidence)))
            .ToLowerInvariant();

        HistoryByteZeroRootAssessment Result(
            HistoryByteZeroRootAssessmentKind kind,
            string reason,
            HistoryByteZeroRootCandidate? candidate = null) =>
            new(kind, candidate, sourcePath, sessionId, reason, evidenceKey);

        if (rootCount == 0)
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.NotApplicable,
                NotParentlessRootScope);
        }

        var emptyAnchor = activePrefix && historyState is "pending" or "paused" or "complete"
            && historyOffset == 0 && historyTokenEvents == 0 && historyExactSamples == 0;
        if (historyState is not null && !isTargetedDeferral && !emptyAnchor)
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.NotApplicable,
                "history_checkpoint_exists");
        }

        if (rootCount != 1)
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "ambiguous_root_session");
        }

        if (sourceSessionCount != 1)
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "duplicate_source_session");
        }

        if (sessionId is null
            || !CanonicalSessionIdentity.TryNormalize(sessionId, out var normalized)
            || !string.Equals(normalized, sessionId, StringComparison.OrdinalIgnoreCase))
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "canonical_session_invalid");
        }

        if (!string.Equals(lifecycleState, "present", StringComparison.Ordinal))
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "source_lifecycle_not_present");
        }

        if (collectorOffset is null
            || collectorLength is null
            || collectorLastWrite is null)
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "collector_checkpoint_missing");
        }

        if (collectorOffset <= 0 || collectorOffset > collectorLength
            || !activePrefix && collectorOffset != collectorLength
            || activePrefix && collectorPending is "oversized_line" or SharedJsonlReader.OversizedNonTokenLineReason)
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "collector_not_at_eof");
        }

        var hasTrustedV2Marker =
            SourceContinuityFingerprint.IsVersion2(markerFingerprint);
        var hasDeferredLegacyMarker =
            SourceContinuityFingerprint.IsLegacyVersion1(markerFingerprint)
            && string.Equals(
                collectorPending,
                "startup_cold_replay_deferred",
                StringComparison.Ordinal)
            && collectorNextTokenOrdinal is null
            && string.Equals(
                collectorOrdinalContract,
                CodexSemanticContract.UntrustedTokenOrdinalContractId,
                StringComparison.Ordinal);
        if (markerOffset != collectorOffset
            || markerFingerprint is null
            || !hasTrustedV2Marker && (activePrefix || !hasDeferredLegacyMarker))
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "collector_continuity_untrusted");
        }

        if (activePrefix)
        {
            await reader.DisposeAsync();
            await using var copies = connection.CreateCommand();
            copies.Transaction = transaction;
            copies.CommandText = """
                SELECT source_path FROM history_backfill_files
                WHERE quality_epoch=$epoch AND replay_contract_version=$contract
                    AND session_id=$session COLLATE NOCASE AND source_path<>$path COLLATE NOCASE
                UNION
                SELECT c.source_path FROM collector_checkpoints c
                JOIN source_lifecycle l ON l.source_path=c.source_path AND l.state='present'
                WHERE c.quality_epoch=$epoch AND c.source_path<>$path COLLATE NOCASE
                    AND instr(lower(c.source_path), lower($session))>0;
                """;
            AddParameter(copies, "$epoch", CurrentQualityEpoch);
            AddParameter(copies, "$contract", CurrentHistoryReplayContract);
            AddParameter(copies, "$session", sessionId);
            AddParameter(copies, "$path", sourcePath);
            await using var alternatives = await copies.ExecuteReaderAsync(cancellationToken);
            while (await alternatives.ReadAsync(cancellationToken))
            {
                var other = alternatives.GetString(0);
                if (CanonicalSessionIdentity.ExtractFromPath(other) == normalized
                    && CanonicalSessionIdentity.GetPageId(other) == CanonicalSessionIdentity.GetPageId(sourcePath))
                    return Result(HistoryByteZeroRootAssessmentKind.Rejected, "duplicate_source_session");
            }
        }

        if (!DateTimeOffset.TryParse(
                collectorLastWrite,
                out var parsedLastWrite))
        {
            return Result(
                HistoryByteZeroRootAssessmentKind.Rejected,
                "collector_timestamp_invalid");
        }

        return Result(
            HistoryByteZeroRootAssessmentKind.Eligible,
            "eligible",
            new HistoryByteZeroRootCandidate(
                sourcePath,
                sessionId,
                activePrefix ? collectorOffset.Value : collectorLength.Value,
                parsedLastWrite,
                markerFingerprint));
    }

    public async Task RecordHistoryBackfillIssueAsync(
        HistoryBackfillIssue issue,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO history_backfill_issues (
                source_path, byte_offset, kind, message, observed_at, quality_epoch,
                replay_contract_version
            ) VALUES (
                $source_path, $byte_offset, $kind, $message, $observed_at, $quality_epoch,
                $replay_contract_version
            )
            ON CONFLICT(
                quality_epoch,
                replay_contract_version,
                source_path,
                byte_offset,
                kind) DO UPDATE SET
                message = excluded.message,
                observed_at = excluded.observed_at;
            """;
        AddParameter(command, "$source_path", issue.SourcePath);
        AddParameter(command, "$byte_offset", issue.ByteOffset);
        AddParameter(command, "$kind", issue.Kind);
        AddParameter(command, "$message", issue.Message.Length <= 1000
            ? issue.Message
            : issue.Message[..1000]);
        AddParameter(command, "$observed_at", issue.ObservedAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$replay_contract_version",
            CurrentHistoryReplayContract);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertHistoryTokenFingerprintsAsync(
        IReadOnlyList<HistoryTokenFingerprint> fingerprints,
        CancellationToken cancellationToken = default)
    {
        if (fingerprints.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await UpsertHistoryTokenFingerprintsCoreAsync(
            connection, (SqliteTransaction)transaction, fingerprints, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task UpsertHistoryTokenFingerprintsCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<HistoryTokenFingerprint> fingerprints,
        CancellationToken cancellationToken)
    {
        if (fingerprints.Count == 0)
        {
            return;
        }

        if (await IsHistoryFingerprintV10PrimaryAsync(
                connection,
                transaction,
                cancellationToken))
        {
            await UpsertHistoryFingerprintV10DeltaAsync(
                connection,
                transaction,
                fingerprints,
                cancellationToken);
            foreach (var sourcePath in fingerprints
                         .Select(static item => item.SourcePath)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await MarkHistoryFingerprintV10DirtyAsync(
                    connection,
                    transaction,
                    sourcePath,
                    cancellationToken);
            }

            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO history_token_fingerprints (
                source_path, token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window, quality_epoch,
                replay_contract_version
            ) VALUES (
                $source_path, $token_ordinal, $input_tokens, $cached_input_tokens,
                $cache_write_input_tokens, $output_tokens, $reasoning_output_tokens,
                $total_tokens, $last_input_tokens, $last_cached_input_tokens,
                $last_cache_write_input_tokens, $last_output_tokens,
                $last_reasoning_output_tokens, $last_total_tokens, $context_window, $quality_epoch,
                $replay_contract_version
            )
            ON CONFLICT(
                quality_epoch,
                replay_contract_version,
                source_path,
                token_ordinal) DO UPDATE SET
                input_tokens = excluded.input_tokens,
                cached_input_tokens = excluded.cached_input_tokens,
                cache_write_input_tokens = excluded.cache_write_input_tokens,
                output_tokens = excluded.output_tokens,
                reasoning_output_tokens = excluded.reasoning_output_tokens,
                total_tokens = excluded.total_tokens,
                last_input_tokens = excluded.last_input_tokens,
                last_cached_input_tokens = excluded.last_cached_input_tokens,
                last_cache_write_input_tokens = excluded.last_cache_write_input_tokens,
                last_output_tokens = excluded.last_output_tokens,
                last_reasoning_output_tokens = excluded.last_reasoning_output_tokens,
                last_total_tokens = excluded.last_total_tokens,
                context_window = excluded.context_window;
            """;
        AddParameter(command, "$source_path", fingerprints[0].SourcePath);
        AddParameter(command, "$token_ordinal", fingerprints[0].TokenOrdinal);
        AddTokenUsageParameters(command, fingerprints[0].Total, string.Empty);
        AddTokenUsageParameters(command, fingerprints[0].Last, "last_");
        AddParameter(command, "$context_window", fingerprints[0].ContextWindow);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$replay_contract_version",
            CurrentHistoryReplayContract);
        foreach (var fingerprint in fingerprints)
        {
            command.Parameters["$source_path"].Value = fingerprint.SourcePath;
            command.Parameters["$token_ordinal"].Value = fingerprint.TokenOrdinal;
            SetTokenUsageParameterValues(command, fingerprint.Total, string.Empty);
            SetTokenUsageParameterValues(command, fingerprint.Last, "last_");
            command.Parameters["$context_window"].Value =
                (object?)fingerprint.ContextWindow ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var sourcePath in fingerprints
                     .Select(static item => item.SourcePath)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await MarkHistoryFingerprintV10DirtyAsync(
                connection,
                transaction,
                sourcePath,
                cancellationToken);
        }

    }

    public async Task<IReadOnlyList<HistoryTokenFingerprint>> GetHistoryTokenFingerprintsAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var compact = await TryLoadHistoryFingerprintV10Async(
            connection,
            transaction,
            sourcePath,
            cancellationToken);
        if (compact is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return compact;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window
            FROM history_token_fingerprints
            WHERE source_path = $source_path
              AND quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
            ORDER BY token_ordinal;
            """;
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$replay_contract_version",
            CurrentHistoryReplayContract);
        var result = new List<HistoryTokenFingerprint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var total = ReadTokenUsage(reader, 1);
            TokenUsage? last = reader.IsDBNull(12)
                ? null
                : ReadTokenUsage(reader, 7);
            result.Add(
                new HistoryTokenFingerprint(
                    sourcePath,
                    reader.GetInt64(0),
                    total,
                    last,
                    reader.IsDBNull(13) ? null : reader.GetInt64(13)));
        }

        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task MarkSessionCoverageAsync(
        string provider,
        string sessionId,
        string coverage,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE sessions
            SET coverage = $coverage
            WHERE provider = $provider
              AND session_id = $session_id
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$coverage", coverage);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertSourceDiagnosticAsync(SourceDiagnostic diagnostic, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await UpsertSourceDiagnosticAsync(connection, transaction: null, diagnostic, cancellationToken);
    }

    internal async Task UpsertRuntimeSourceDiagnosticAsync(
        SourceDiagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        // Keep this short timeout off the shared connection pool: diagnostic
        // writes must not apply it to ordinary ledger work.
        var options = new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 1,
            Pooling = false
        };
        await using var connection = new SqliteConnection(options.ToString());
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureAsync(connection, cancellationToken);
        await using (var settings = connection.CreateCommand())
        {
            settings.CommandText = $"PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint={WalAutoCheckpointPages};";
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }
        await UpsertSourceDiagnosticAsync(connection, transaction: null, diagnostic, cancellationToken);
    }

    private static async Task UpsertSourceDiagnosticAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        SourceDiagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO source_diagnostics (
                source_id, provider, state, message, updated_at, parsed_events,
                parse_errors, skipped_oversized_lines, coverage_percent,
                last_attempt_at, last_success_at, last_failure_code
            ) VALUES (
                $source_id, $provider, $state, $message, $updated_at, $parsed_events,
                $parse_errors, $skipped_oversized_lines, $coverage_percent,
                $last_attempt_at, $last_success_at, $last_failure_code
            )
            ON CONFLICT(source_id) DO UPDATE SET
                provider = excluded.provider,
                state = excluded.state,
                message = excluded.message,
                updated_at = excluded.updated_at,
                parsed_events = excluded.parsed_events,
                parse_errors = excluded.parse_errors,
                skipped_oversized_lines = excluded.skipped_oversized_lines,
                coverage_percent = excluded.coverage_percent,
                last_attempt_at = excluded.last_attempt_at,
                last_success_at = excluded.last_success_at,
                last_failure_code = excluded.last_failure_code
            WHERE source_diagnostics.provider IS NOT excluded.provider
               OR source_diagnostics.state IS NOT excluded.state
               OR source_diagnostics.message IS NOT excluded.message
               OR source_diagnostics.parsed_events IS NOT excluded.parsed_events
               OR source_diagnostics.parse_errors IS NOT excluded.parse_errors
               OR source_diagnostics.skipped_oversized_lines
                    IS NOT excluded.skipped_oversized_lines
               OR source_diagnostics.coverage_percent
                    IS NOT excluded.coverage_percent
               OR source_diagnostics.last_attempt_at
                    IS NOT excluded.last_attempt_at
               OR source_diagnostics.last_success_at
                    IS NOT excluded.last_success_at
               OR source_diagnostics.last_failure_code
                    IS NOT excluded.last_failure_code;
            """;
        AddParameter(command, "$source_id", diagnostic.SourceId);
        AddParameter(command, "$provider", diagnostic.Provider);
        AddParameter(command, "$state", diagnostic.State);
        AddParameter(command, "$message", diagnostic.Message);
        AddParameter(command, "$updated_at", diagnostic.UpdatedAt.UtcDateTime.ToString("O"));
        AddParameter(command, "$parsed_events", diagnostic.ParsedEvents);
        AddParameter(command, "$parse_errors", diagnostic.ParseErrors);
        AddParameter(command, "$skipped_oversized_lines", diagnostic.SkippedOversizedLines);
        AddParameter(command, "$coverage_percent", diagnostic.CoveragePercent);
        AddParameter(
            command,
            "$last_attempt_at",
            diagnostic.LastAttemptAt?.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$last_success_at",
            diagnostic.LastSuccessAt?.UtcDateTime.ToString("O"));
        AddParameter(command, "$last_failure_code", diagnostic.LastFailureCode);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DashboardOverview> GetOverviewAsync(
        int sessionLimit = 24,
        int historyHours = 24,
        CancellationToken cancellationToken = default)
    {
        var sessions = await GetSessionsAsync(sessionLimit, cancellationToken);
        var history = await GetHistoryAsync(historyHours, cancellationToken);
        var tools = await GetTopToolsAsync(12, cancellationToken);
        var diagnostics = await GetDiagnosticsAsync(cancellationToken);

        await using var connection = await OpenAsync(cancellationToken);
        var provider = await ReadProviderOverviewAsync(
            connection,
            diagnostics,
            usageSummary: null,
            withTotals: true,
            cancellationToken);
        return new DashboardOverview(
            DateTimeOffset.UtcNow,
            provider,
            sessions,
            history,
            tools,
            diagnostics);
    }

    public async Task<DashboardLiveSnapshot> GetDashboardLiveSnapshotAsync(
        int sessionLimit = 24,
        CancellationToken cancellationToken = default)
    {
        return await GetDashboardLiveSnapshotAsync(
            sessionLimit,
            includeDerivedTitles: false,
            cancellationToken: cancellationToken);
    }

    public async Task<DashboardLiveSnapshot> GetDashboardLiveSnapshotAsync(
        int sessionLimit,
        bool includeDerivedTitles,
        CancellationToken cancellationToken = default)
    {
        return await GetDashboardLiveSnapshotCoreAsync(
            sessionLimit,
            includeDerivedTitles,
            usageSummary: null,
            withTotals: true,
            cancellationToken);
    }

    internal Task<DashboardLiveSnapshot> GetDashboardLiveSnapshotAsync(
        int sessionLimit,
        bool includeDerivedTitles,
        bool withTotals,
        CancellationToken cancellationToken = default) =>
        GetDashboardLiveSnapshotCoreAsync(
            sessionLimit,
            includeDerivedTitles,
            usageSummary: null,
            withTotals,
            cancellationToken);

    internal async Task<DashboardLiveSnapshot> GetDashboardLiveSnapshotAsync(
        int sessionLimit,
        bool includeDerivedTitles,
        UsageSummarySnapshot usageSummary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(usageSummary);
        return await GetDashboardLiveSnapshotCoreAsync(
            sessionLimit,
            includeDerivedTitles,
            usageSummary,
            withTotals: true,
            cancellationToken);
    }

    private async Task<DashboardLiveSnapshot> GetDashboardLiveSnapshotCoreAsync(
        int sessionLimit,
        bool includeDerivedTitles,
        UsageSummarySnapshot? usageSummary,
        bool withTotals,
        CancellationToken cancellationToken)
    {
        var sessionsTask = GetLiveSessionsAsync(
            sessionLimit,
            includeDerivedTitles,
            cancellationToken);
        var diagnosticsTask = GetDiagnosticsAsync(cancellationToken);
        await Task.WhenAll(sessionsTask, diagnosticsTask);
        var sessions = await sessionsTask;
        var diagnostics = await diagnosticsTask;
        await using var connection = await OpenAsync(cancellationToken);
        var provider = await ReadProviderOverviewAsync(
            connection,
            diagnostics,
            usageSummary,
            withTotals,
            cancellationToken);
        return new DashboardLiveSnapshot(
            DateTimeOffset.UtcNow,
            provider,
            sessions,
            diagnostics);
    }

    private async Task<IReadOnlyList<SessionListItem>> GetLiveSessionsAsync(
        int limit,
        bool includeDerivedTitle,
        CancellationToken cancellationToken)
    {
        // The frequent live slice stays on canonical session/lifecycle rows.
        // Full catalog reads retain the complete derived-projection gate and
        // exact-delta ledger; the browser merges those authoritative fields.
        var page = await GetRecentSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = limit,
                CatalogScope = "current",
                IncludeDerivedTitle = includeDerivedTitle,
                IncludeExactDelta = false,
                IncludeActivityAggregate = false
            },
            providerFilter: "codex",
            allowDerivedReadModel: false,
            cancellationToken: cancellationToken);
        return page.Items;
    }

    public async Task<IReadOnlyList<SessionListItem>> GetSessionsAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        return await GetSessionsAsync(
            limit,
            includeDerivedTitle: false,
            cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<SessionListItem>> GetSessionsAsync(
        int limit,
        bool includeDerivedTitle,
        CancellationToken cancellationToken = default)
    {
        var page = await GetRecentSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = limit,
                CatalogScope = "current",
                IncludeDerivedTitle = includeDerivedTitle
            },
            providerFilter: null,
            allowDerivedReadModel: true,
            cancellationToken: cancellationToken);
        return page.Items;
    }

    public async Task<IReadOnlyList<HistoryPoint>> GetHistoryAsync(
        int hours,
        CancellationToken cancellationToken = default)
    {
        hours = Math.Clamp(hours, 1, 24 * 90);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                strftime('%Y-%m-%dT%H:00:00Z', observed_at) AS bucket,
                COALESCE(SUM(delta_input_tokens), 0),
                COALESCE(SUM(delta_cached_input_tokens), 0),
                COALESCE(SUM(delta_output_tokens), 0),
                COALESCE(SUM(delta_reasoning_output_tokens), 0),
                COALESCE(SUM(delta_total_tokens), 0)
            FROM ({BuildCodexUsageRowsSql("$since")})
            GROUP BY bucket
            ORDER BY bucket;
            """;
        AddParameter(command, "$since", DateTimeOffset.UtcNow.AddHours(-hours).UtcDateTime.ToString("O"));
        var result = new List<HistoryPoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new HistoryPoint(
                    DateTimeOffset.Parse(reader.GetString(0)),
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    ProvenanceGrade.LocalExact));
        }

        return result;
    }

    public async Task<IReadOnlyList<SessionActivityDay>> GetSessionActivityDaysAsync(
        int days = 90,
        CancellationToken cancellationToken = default)
    {
        days = Math.Clamp(days, 1, 366);
        var localStart = DateTime.SpecifyKind(DateTime.Today.AddDays(-(days - 1)), DateTimeKind.Unspecified);
        var sinceUtc = TimeZoneInfo.ConvertTimeToUtc(localStart, TimeZoneInfo.Local);
        await using var connection = await OpenAsync(cancellationToken);
        var useDerivedReadModel = await EnsureDerivedReadModelsReadyAsync(
            connection,
            cancellationToken);
        await using var derivedReadSnapshot =
            await TryOpenDerivedReadSnapshotAsync(
                connection,
                useDerivedReadModel,
                cancellationToken);
        useDerivedReadModel = derivedReadSnapshot is not null;
        var titleCte = useDerivedReadModel
            ? string.Empty
            :
            """
            activity_title_keys AS (
                SELECT
                    provider,
                    LOWER(session_id) AS session_key,
                    MAX(NULLIF(TRIM(manual_alias), '')) AS manual_alias,
                    MAX(NULLIF(TRIM(official_title), '')) AS official_title
                FROM session_titles
                GROUP BY provider, LOWER(session_id)
            ),
            """;
        var rootAttributionJoin = useDerivedReadModel
            ?
            """
            INNER JOIN session_attribution_read_model AS root_attribution
              ON root_attribution.provider = roots.provider
             AND root_attribution.session_id = roots.session_id
             AND root_attribution.quality_epoch = $quality_epoch
             AND root_attribution.contract_version = $attribution_contract
            """
            : string.Empty;
        var rootTitleJoin = useDerivedReadModel
            ? string.Empty
            :
            """
            LEFT JOIN activity_title_keys AS titles
              ON titles.provider = roots.provider
             AND titles.session_key = LOWER(roots.session_id)
            """;
        var rootTaskVisibility = useDerivedReadModel
            ? "root_attribution.task_visibility"
            : BuildTaskVisibilitySql("roots", "titles");
        var childAttributionJoin = useDerivedReadModel
            ?
            """
            INNER JOIN session_attribution_read_model AS child_attribution
              ON child_attribution.provider = children.provider
             AND child_attribution.session_id = children.session_id
             AND child_attribution.quality_epoch = $quality_epoch
             AND child_attribution.contract_version = $attribution_contract
            """
            : string.Empty;
        var childLineageKnown = useDerivedReadModel
            ?
            """
            CASE
                WHEN child_attribution.unresolved_parent = 0 THEN 1
                ELSE 0
            END
            """
            :
            """
            CASE
                WHEN NULLIF(
                        TRIM(children.parent_session_id),
                        '') IS NOT NULL
                     AND EXISTS (
                        SELECT 1
                        FROM sessions AS known_parent
                            INDEXED BY ix_sessions_quality_identity_key
                        WHERE known_parent.quality_epoch = $quality_epoch
                          AND known_parent.provider = children.provider
                          AND LOWER(known_parent.session_id)
                              = LOWER(children.parent_session_id)
                     )
                    THEN 1
                ELSE 0
            END
            """;
        await using var command = connection.CreateCommand();
        command.CommandText =
            $$"""
            WITH RECURSIVE
            {{titleCte}}
            activity_roots AS (
                SELECT
                    roots.provider,
                    roots.session_id,
                    LOWER(roots.session_id) AS task_key,
                    roots.started_at,
                    roots.last_event_at,
                    {{rootTaskVisibility}}
                        AS task_visibility
                FROM sessions AS roots
                {{rootAttributionJoin}}
                {{rootTitleJoin}}
                WHERE roots.provider = 'codex'
                  AND roots.quality_epoch = $quality_epoch
                  AND COALESCE(roots.session_kind, 'root') = 'root'
                  AND COALESCE(roots.started_at, roots.last_event_at) >= $since
            ),
            activity_children AS (
                SELECT
                    children.started_at,
                    children.last_event_at,
                    {{childLineageKnown}} AS has_known_parent
                FROM sessions AS children
                {{childAttributionJoin}}
                WHERE children.provider = 'codex'
                  AND children.quality_epoch = $quality_epoch
                  AND COALESCE(children.session_kind, 'root') <> 'root'
                  AND COALESCE(
                        children.started_at,
                        children.last_event_at) >= $since
                  AND NOT {{BuildHistoricalGhostEligibilitySql("children")}}
            ),
            activity_rows AS (
                SELECT
                    date(
                        COALESCE(
                            activity_roots.started_at,
                            activity_roots.last_event_at),
                        'localtime') AS local_day,
                    CASE
                        WHEN activity_roots.task_visibility = 'user' THEN 1
                        ELSE 0
                    END AS user_task_count,
                    CASE
                        WHEN activity_roots.task_visibility <> 'user' THEN 1
                        ELSE 0
                    END AS technical_task_count,
                    0 AS auxiliary_session_count
                FROM activity_roots

                UNION ALL

                SELECT
                    date(
                        COALESCE(
                            unresolved.started_at,
                            unresolved.last_event_at),
                        'localtime') AS local_day,
                    0 AS user_task_count,
                    CASE
                        WHEN unresolved.has_known_parent = 0 THEN 1
                        ELSE 0
                    END AS technical_task_count,
                    unresolved.has_known_parent
                        AS auxiliary_session_count
                FROM activity_children AS unresolved
            )
            SELECT
                local_day,
                SUM(user_task_count),
                SUM(technical_task_count),
                SUM(auxiliary_session_count)
            FROM activity_rows
            WHERE local_day IS NOT NULL
            GROUP BY local_day
            ORDER BY local_day;
            """;
        AddParameter(command, "$since", sinceUtc.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$attribution_contract",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        var result = new List<SessionActivityDay>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new SessionActivityDay(
                    reader.GetString(0),
                    ReadBoundedInt32(reader, 1))
                {
                    TechnicalTaskCount = ReadBoundedInt32(reader, 2),
                    AuxiliarySessionCount = ReadBoundedInt32(reader, 3)
                });
        }

        return result;
    }

    public async Task<IReadOnlyList<ToolSummaryItem>> GetTopToolsAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT tool_name, tool_namespace, COUNT(*) AS calls, MAX(observed_at)
            FROM tool_events
            WHERE quality_epoch = $quality_epoch
            GROUP BY tool_name, tool_namespace
            ORDER BY calls DESC, tool_name
            LIMIT $limit;
            """;
        AddParameter(command, "$limit", limit);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new List<ToolSummaryItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new ToolSummaryItem(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetInt64(2),
                    DateTimeOffset.Parse(reader.GetString(3))));
        }

        return result;
    }

    public async Task<IReadOnlyList<MessageSearchResult>> SearchMessagesAsync(
        string query,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<MessageSearchResult>();
        }

        var terms = NormalizeSearchTerms(query);
        if (terms.Count == 0)
        {
            return Array.Empty<MessageSearchResult>();
        }

        limit = Math.Clamp(limit, 1, 200);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var searchPlan = await ResolveContentSearchPlanAsync(
            connection,
            terms,
            cancellationToken);
        if (searchPlan.UsesLikeFallback)
        {
            var predicates = new List<string>(terms.Count);
            for (var index = 0; index < terms.Count; index++)
            {
                var parameterName = "$term" + index;
                predicates.Add($"messages.content LIKE {parameterName} ESCAPE '\\'");
                AddParameter(command, parameterName, "%" + EscapeLikePattern(terms[index]) + "%");
            }

            command.CommandText =
                $"""
                SELECT
                    messages.session_id,
                    messages.provider,
                    messages.role,
                    substr(messages.content, 1, 240),
                    messages.observed_at,
                    messages.project_path
                FROM (
                    SELECT session_id, provider, role, content, observed_at,
                        project_path, quality_epoch
                    FROM messages
                    WHERE quality_epoch = $quality_epoch
                    ORDER BY observed_at DESC
                    LIMIT $scan_limit
                ) AS messages
                WHERE messages.quality_epoch = $quality_epoch
                  AND {string.Join(" AND ", predicates)}
                ORDER BY messages.observed_at DESC
                LIMIT $limit;
                """;
            AddParameter(command, "$scan_limit", 20_000);
        }
        else
        {
            var searchTable = searchPlan.FtsTable!;
            var snippet = string.Equals(searchPlan.Mode, "fts5", StringComparison.Ordinal)
                ? $"snippet({searchTable}, 0, '‹', '›', ' … ', 24)"
                : "substr(messages.content, 1, 240)";
            var ordering = string.Equals(searchPlan.Mode, "fts5", StringComparison.Ordinal)
                ? "rank"
                : "messages.observed_at DESC";
            command.CommandText =
                $"""
                SELECT
                    messages.session_id,
                    messages.provider,
                    messages.role,
                    {snippet},
                    messages.observed_at,
                    messages.project_path
                FROM {searchTable}
                JOIN messages ON messages.rowid = {searchTable}.rowid
                WHERE {searchTable} MATCH $query
                  AND messages.quality_epoch = $quality_epoch
                ORDER BY {ordering}
                LIMIT $limit;
                """;
            AddParameter(
                command,
                "$query",
                string.Join(" AND ", terms.Select(static term => $"\"{term}\"")));
        }

        AddParameter(command, "$limit", limit);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new List<MessageSearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new MessageSearchResult(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4)),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return result;
    }

    private static IReadOnlyList<string> NormalizeSearchTerms(string query)
    {
        var normalized = new StringBuilder(Math.Min(query.Length, 512));
        foreach (var character in query.Take(512))
        {
            normalized.Append(char.IsLetterOrDigit(character) || character == '_'
                ? character
                : ' ');
        }

        return normalized
            .ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static term => term.Length > 0)
            .Select(static term => term.Length <= 64 ? term : term[..64])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static string EscapeLikePattern(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
    }

    private static void AddLikeTermParameters(
        SqliteCommand command,
        IReadOnlyList<string> terms)
    {
        for (var index = 0; index < terms.Count; index++)
        {
            AddParameter(
                command,
                "$term" + index,
                "%" + EscapeLikePattern(terms[index]) + "%");
        }
    }

    public async Task<ContentStorageSnapshot> GetContentStorageSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadContentStorageSnapshotAsync(connection, cancellationToken);
    }

    public async Task<long> PurgeMessageContentAsync(
        DateTimeOffset? olderThan = null,
        bool compactStorage = false,
        CancellationToken cancellationToken = default)
    {
        var logical = await PurgeMessageContentLogicallyAsync(
            olderThan,
            cancellationToken);
        if (compactStorage && logical.DeletedMessages > 0)
        {
            // Compatibility wrapper only. New callers should invoke the explicit
            // reclaim stage and inspect its preflight/result independently.
            await ReclaimContentStorageAsync(cancellationToken);
        }

        return logical.DeletedMessages;
    }

    public async Task<ContentAnalyticsData> GetContentAnalyticsAsync(
        DateTimeOffset since,
        int dimensionLimit = 12,
        int sessionLimit = 24,
        CancellationToken cancellationToken = default)
    {
        dimensionLimit = Math.Clamp(dimensionLimit, 1, 50);
        sessionLimit = Math.Clamp(sessionLimit, 1, 100);
        await using var connection = await OpenAsync(cancellationToken);
        RegisterProjectIdentityFunctions(connection);
        var sinceValue = since.UtcDateTime.ToString("O");

        ContentAnalyticsTotals totals;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT
                    COUNT(*),
                    COUNT(DISTINCT session_id),
                    COALESCE(SUM(length(content)), 0),
                    MIN(observed_at),
                    MAX(observed_at)
                FROM messages
                WHERE provider = 'codex'
                  AND quality_epoch = $quality_epoch
                  AND observed_at >= $since;
                """;
            AddParameter(command, "$since", sinceValue);
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            totals = new ContentAnalyticsTotals(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4)));
        }

        var projects = await ReadMessageDimensionsAsync(
            connection,
            """
            WITH raw_attributed AS (
                SELECT
                    tokenscope_project_id(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS raw_project_id,
                    tokenscope_repository_id(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS repository_id,
                    tokenscope_worktree_id(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS worktree_id,
                    tokenscope_worktree_display_name(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS worktree_display_name,
                    tokenscope_repository_display_name(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS repository_display_name,
                    tokenscope_project_display_name(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS canonical_display_name,
                    tokenscope_project_observed_path(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS observed_path,
                    tokenscope_project_source(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS project_source,
                    tokenscope_project_confidence(
                        COALESCE(s.project_path, m.project_path),
                        s.project_name,
                        m.session_id) AS project_confidence,
                    m.content,
                    m.observed_at
                FROM messages AS m
                LEFT JOIN sessions AS s
                  ON s.provider = m.provider
                 AND s.session_id = m.session_id
                 AND s.quality_epoch = $quality_epoch
                WHERE m.provider = 'codex'
                  AND m.quality_epoch = $quality_epoch
                  AND m.observed_at >= $since
            ),
            attributed AS (
                SELECT
                    CASE
                        WHEN project_source = 'unknown'
                             AND NOT EXISTS (
                                 SELECT 1
                                 FROM project_aliases AS raw_project_alias
                                 WHERE raw_project_alias.project_id =
                                     raw_attributed.raw_project_id)
                            THEN 'unknown:all'
                        ELSE raw_project_id
                    END AS project_id,
                    repository_id,
                    worktree_id,
                    worktree_display_name,
                    repository_display_name,
                    canonical_display_name,
                    CASE
                        WHEN project_source = 'unknown' THEN NULL
                        ELSE observed_path
                    END AS observed_path,
                    project_source,
                    project_confidence,
                    content,
                    observed_at
                FROM raw_attributed
            ),
            aggregated AS (
                SELECT
                    project_id,
                    MAX(observed_path) AS observed_path,
                    COUNT(*) AS message_count,
                    COALESCE(SUM(length(content)), 0) AS character_count,
                    MAX(observed_at) AS last_observed_at,
                    MAX(canonical_display_name) AS canonical_display_name,
                    MAX(project_source) AS project_source,
                    MAX(project_confidence) AS project_confidence,
                    MAX(repository_id) AS repository_id,
                    MAX(worktree_id) AS worktree_id,
                    MAX(worktree_display_name) AS worktree_display_name,
                    MAX(repository_display_name) AS repository_display_name
                FROM attributed
                GROUP BY project_id
            )
            SELECT
                aggregated.project_id,
                aggregated.observed_path,
                aggregated.message_count,
                aggregated.character_count,
                aggregated.last_observed_at,
                COALESCE(
                    project_alias.display_alias,
                    worktree_alias.display_alias,
                    repository_alias.display_alias,
                    aggregated.canonical_display_name),
                aggregated.project_source,
                aggregated.project_confidence,
                aggregated.repository_id,
                aggregated.repository_display_name,
                COALESCE(
                    project_alias.display_alias,
                    worktree_alias.display_alias,
                    repository_alias.display_alias),
                aggregated.canonical_display_name,
                project_alias.display_alias,
                repository_alias.display_alias,
                aggregated.worktree_id,
                aggregated.worktree_display_name,
                worktree_alias.display_alias
            FROM aggregated
            LEFT JOIN project_aliases AS project_alias
              ON project_alias.project_id = aggregated.project_id
            LEFT JOIN project_aliases AS worktree_alias
              ON worktree_alias.project_id = aggregated.worktree_id
            LEFT JOIN project_aliases AS repository_alias
              ON repository_alias.project_id = aggregated.repository_id
            ORDER BY
                aggregated.message_count DESC,
                aggregated.last_observed_at DESC
            LIMIT $limit;
            """,
            sinceValue,
            dimensionLimit,
            cancellationToken,
            includeProjectIdentity: true);
        // Messages have no turn id. Use the last unambiguous observation
        // already in force in this thread, never a later session label.
        var models = await ReadMessageDimensionsAsync(
            connection,
            $"""
            SELECT
                COALESCE({BuildLegacySampleModelSql("m")}, '未知模型') AS message_model,
                NULL,
                COUNT(*),
                COALESCE(SUM(length(m.content)), 0),
                MAX(m.observed_at)
            FROM messages AS m
            WHERE m.provider = 'codex'
              AND m.quality_epoch = $quality_epoch
              AND m.observed_at >= $since
            GROUP BY message_model
            ORDER BY COUNT(*) DESC, MAX(m.observed_at) DESC
            LIMIT $limit;
            """,
            sinceValue,
            dimensionLimit,
            cancellationToken);
        var roles = await ReadMessageDimensionsAsync(
            connection,
            """
            SELECT
                role,
                NULL,
                COUNT(*),
                COALESCE(SUM(length(content)), 0),
                MAX(observed_at)
            FROM messages
            WHERE provider = 'codex'
              AND quality_epoch = $quality_epoch
              AND observed_at >= $since
            GROUP BY role
            ORDER BY COUNT(*) DESC, role
            LIMIT $limit;
            """,
            sinceValue,
            dimensionLimit,
            cancellationToken);
        var sessions = await ReadSessionContentSummariesAsync(
            connection,
            sinceValue,
            sessionLimit,
            cancellationToken);

        return new ContentAnalyticsData(totals, projects, models, roles, sessions);
    }

    public async Task<IReadOnlyList<SessionContentSummary>> GetSessionContentSummariesAsync(
        DateTimeOffset since,
        int limit = 24,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        await using var connection = await OpenAsync(cancellationToken);
        RegisterProjectIdentityFunctions(connection);
        return await ReadSessionContentSummariesAsync(
            connection,
            since.UtcDateTime.ToString("O"),
            limit,
            cancellationToken);
    }

    public async Task<KeywordSearchData> GetKeywordSearchSummaryAsync(
        string ftsQuery,
        DateTimeOffset since,
        int roleLimit = 12,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ftsQuery))
        {
            return new KeywordSearchData(
                0,
                0,
                0,
                null,
                null,
                Array.Empty<MessageDimensionSummary>());
        }

        roleLimit = Math.Clamp(roleLimit, 1, 50);
        await using var connection = await OpenAsync(cancellationToken);
        RegisterProjectIdentityFunctions(connection);
        var sinceValue = since.UtcDateTime.ToString("O");
        var terms = NormalizeKeywordQueryTerms(ftsQuery);
        if (terms.Count == 0)
        {
            return new KeywordSearchData(
                0,
                0,
                0,
                null,
                null,
                Array.Empty<MessageDimensionSummary>());
        }

        var searchPlan = await ResolveContentSearchPlanAsync(
            connection,
            terms,
            cancellationToken);
        var useLikeFallback = searchPlan.UsesLikeFallback;
        var searchTable = searchPlan.FtsTable;
        var safeFtsQuery = string.Join(
            " OR ",
            terms.Select(static term => $"\"{term.Replace("\"", "\"\"", StringComparison.Ordinal)}\""));
        var likePredicate = string.Join(
            " OR ",
            terms.Select((_, index) => $"m.content LIKE $term{index} ESCAPE '\\'"));
        long messageCount;
        long sessionCount;
        long projectCount;
        DateTimeOffset? firstObservedAt;
        DateTimeOffset? lastObservedAt;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = useLikeFallback
                ? $"""
                SELECT
                    COUNT(*),
                    COUNT(DISTINCT m.session_id),
                    COUNT(
                        DISTINCT CASE
                            WHEN tokenscope_project_source(
                                COALESCE(s.project_path, m.project_path),
                                s.project_name,
                                m.session_id) = 'unknown'
                                THEN 'unknown:all'
                            ELSE tokenscope_project_id(
                                COALESCE(s.project_path, m.project_path),
                                s.project_name,
                                m.session_id)
                        END),
                    MIN(m.observed_at),
                    MAX(m.observed_at)
                FROM messages AS m
                LEFT JOIN sessions AS s
                  ON s.provider = m.provider
                 AND s.session_id = m.session_id
                 AND s.quality_epoch = $quality_epoch
                WHERE ({likePredicate})
                  AND m.provider = 'codex'
                  AND m.quality_epoch = $quality_epoch
                  AND m.observed_at >= $since;
                """
                : $"""
                SELECT
                    COUNT(*),
                    COUNT(DISTINCT m.session_id),
                    COUNT(
                        DISTINCT CASE
                            WHEN tokenscope_project_source(
                                COALESCE(s.project_path, m.project_path),
                                s.project_name,
                                m.session_id) = 'unknown'
                                THEN 'unknown:all'
                            ELSE tokenscope_project_id(
                                COALESCE(s.project_path, m.project_path),
                                s.project_name,
                                m.session_id)
                        END),
                    MIN(m.observed_at),
                    MAX(m.observed_at)
                FROM {searchTable}
                JOIN messages AS m ON m.rowid = {searchTable}.rowid
                LEFT JOIN sessions AS s
                  ON s.provider = m.provider
                 AND s.session_id = m.session_id
                 AND s.quality_epoch = $quality_epoch
                WHERE {searchTable} MATCH $query
                  AND m.provider = 'codex'
                  AND m.quality_epoch = $quality_epoch
                  AND m.observed_at >= $since;
                """;
            if (useLikeFallback)
            {
                AddLikeTermParameters(command, terms);
            }
            else
            {
                AddParameter(command, "$query", safeFtsQuery);
            }

            AddParameter(command, "$since", sinceValue);
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            messageCount = reader.GetInt64(0);
            sessionCount = reader.GetInt64(1);
            projectCount = reader.GetInt64(2);
            firstObservedAt = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3));
            lastObservedAt = reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4));
        }

        var roleCommandText = useLikeFallback
            ? $"""
            SELECT
                m.role,
                NULL,
                COUNT(*),
                COALESCE(SUM(length(m.content)), 0),
                MAX(m.observed_at)
            FROM messages AS m
            WHERE ({likePredicate})
              AND m.provider = 'codex'
              AND m.quality_epoch = $quality_epoch
              AND m.observed_at >= $since
            GROUP BY m.role
            ORDER BY COUNT(*) DESC, m.role
            LIMIT $limit;
            """
            : $"""
            SELECT
                m.role,
                NULL,
                COUNT(*),
                COALESCE(SUM(length(m.content)), 0),
                MAX(m.observed_at)
            FROM {searchTable}
            JOIN messages AS m ON m.rowid = {searchTable}.rowid
            WHERE {searchTable} MATCH $query
              AND m.provider = 'codex'
              AND m.quality_epoch = $quality_epoch
              AND m.observed_at >= $since
            GROUP BY m.role
            ORDER BY COUNT(*) DESC, m.role
            LIMIT $limit;
            """;
        var roles = await ReadMessageDimensionsAsync(
            connection,
            roleCommandText,
            sinceValue,
            roleLimit,
            cancellationToken,
            useLikeFallback ? null : safeFtsQuery,
            useLikeFallback ? terms : null);

        return new KeywordSearchData(
            messageCount,
            sessionCount,
            projectCount,
            firstObservedAt,
            lastObservedAt,
            roles)
        {
            SearchMode = searchPlan.Mode,
            SearchNotice = searchPlan.Notice
        };
    }

    private static IReadOnlyList<string> NormalizeKeywordQueryTerms(string query)
    {
        var segments = query.Split('"');
        var candidates = segments.Length >= 3
            ? segments.Where((_, index) => index % 2 == 1)
            : query.Split(
                [',', ';', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return candidates
            .Select(
                static candidate =>
                {
                    var normalized = new StringBuilder(candidate.Length);
                    foreach (var character in candidate)
                    {
                        normalized.Append(
                            char.IsLetterOrDigit(character)
                                || character == '_'
                                ? character
                                : ' ');
                    }

                    return string.Join(
                        " ",
                        normalized
                            .ToString()
                            .Split(
                                ' ',
                                StringSplitOptions.RemoveEmptyEntries
                                    | StringSplitOptions.TrimEntries));
                })
            .Where(static term => term.Length > 0)
            .Select(static term => term.Length <= 64 ? term : term[..64].Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    public async Task<IReadOnlyList<SourceDiagnostic>> GetDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                source_id, provider, state, message, updated_at, parsed_events,
                parse_errors, skipped_oversized_lines, coverage_percent,
                last_attempt_at, last_success_at, last_failure_code
            FROM source_diagnostics
            ORDER BY source_id;
            """;
        var result = new List<SourceDiagnostic>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new SourceDiagnostic(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4)),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetDouble(8),
                    reader.IsDBNull(9)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(9)),
                    reader.IsDBNull(10)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(10)),
                    reader.IsDBNull(11) ? null : reader.GetString(11)));
        }

        return result;
    }

    private static async Task<IReadOnlyList<MessageDimensionSummary>> ReadMessageDimensionsAsync(
        SqliteConnection connection,
        string commandText,
        string since,
        int limit,
        CancellationToken cancellationToken,
        string? ftsQuery = null,
        IReadOnlyList<string>? likeTerms = null,
        bool includeProjectIdentity = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        AddParameter(command, "$since", since);
        AddParameter(command, "$limit", limit);
        if (ftsQuery is not null)
        {
            AddParameter(command, "$query", ftsQuery);
        }
        if (likeTerms is not null)
        {
            AddLikeTermParameters(command, likeTerms);
        }
        if (commandText.Contains("$quality_epoch", StringComparison.Ordinal))
        {
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        }

        var result = new List<MessageDimensionSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var summary = new MessageDimensionSummary(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                DateTimeOffset.Parse(reader.GetString(4)));
            if (includeProjectIdentity)
            {
                summary = summary with
                {
                    Project = new ProjectIdentity(
                        summary.Key,
                        reader.GetString(5),
                        summary.Detail,
                        reader.GetString(6),
                        reader.GetString(7))
                    {
                        CanonicalDisplayName = reader.GetString(11),
                        RepositoryId =
                            reader.IsDBNull(8) ? null : reader.GetString(8),
                        RepositoryDisplayName =
                            reader.IsDBNull(9) ? null : reader.GetString(9),
                        WorktreeId =
                            reader.IsDBNull(14) ? null : reader.GetString(14),
                        WorktreeDisplayName =
                            reader.IsDBNull(15) ? null : reader.GetString(15),
                        DisplayAlias =
                            reader.IsDBNull(10) ? null : reader.GetString(10),
                        WorktreeDisplayAlias =
                            reader.IsDBNull(16) ? null : reader.GetString(16),
                        RepositoryDisplayAlias =
                            reader.IsDBNull(13) ? null : reader.GetString(13)
                    }
                };
            }

            result.Add(summary);
        }

        return result;
    }

    private static async Task<IReadOnlyList<SessionContentSummary>> ReadSessionContentSummariesAsync(
        SqliteConnection connection,
        string since,
        int limit,
        CancellationToken cancellationToken)
    {
        connection.CreateFunction<string?, string?>(
            "tokenscope_derive_session_title",
            DeriveSessionTitle,
            isDeterministic: true);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH grouped AS (
                SELECT
                    m.provider,
                    m.session_id,
                    s.project_name AS stored_project_name,
                    COALESCE(s.project_path, MAX(m.project_path)) AS project_path,
                    s.model,
                    COUNT(*) AS message_count,
                    SUM(CASE WHEN lower(m.role) = 'user' THEN 1 ELSE 0 END)
                        AS user_message_count,
                    SUM(CASE WHEN lower(m.role) = 'assistant' THEN 1 ELSE 0 END)
                        AS assistant_message_count,
                    SUM(
                        CASE
                            WHEN lower(m.role) NOT IN ('user', 'assistant')
                                THEN 1
                            ELSE 0
                        END) AS other_message_count,
                    COALESCE(SUM(length(m.content)), 0) AS character_count,
                    MIN(m.observed_at) AS first_observed_at,
                    MAX(m.observed_at) AS last_observed_at,
                    MAX(s.parent_session_id) AS parent_session_id,
                    COALESCE(MAX(s.session_kind), 'root') AS session_kind,
                    MAX(s.thread_source) AS thread_source,
                    MAX(s.agent_nickname) AS agent_nickname,
                    MAX(s.agent_role) AS agent_role,
                    MAX(s.agent_path) AS agent_path,
                    MAX(s.agent_depth) AS agent_depth,
                    (
                        SELECT COUNT(*)
                        FROM sessions AS children
                        WHERE children.provider = m.provider
                          AND children.parent_session_id = m.session_id
                          AND children.quality_epoch = $quality_epoch
                          AND NOT {BuildHistoricalGhostEligibilitySql("children")}
                    ) AS child_session_count,
                    (
                        SELECT
                            tokenscope_derive_session_title(
                                title_messages.content)
                        FROM messages AS title_messages
                            INDEXED BY ix_messages_quality_session_role_time
                        WHERE title_messages.provider = m.provider
                          AND title_messages.session_id = m.session_id
                          AND title_messages.quality_epoch = $quality_epoch
                          AND title_messages.role = 'user'
                          AND tokenscope_derive_session_title(
                                title_messages.content) IS NOT NULL
                        ORDER BY
                            title_messages.observed_at,
                            title_messages.rowid
                        LIMIT 1
                    ) AS prompt_preview,
                    COALESCE(
                        NULLIF(TRIM(MAX(st.manual_alias)), ''),
                        NULLIF(TRIM(MAX(st.official_title)), '')
                    ) AS display_title,
                    CASE
                        WHEN NULLIF(TRIM(MAX(st.manual_alias)), '') IS NOT NULL
                            THEN 'manual_alias'
                        WHEN NULLIF(TRIM(MAX(st.official_title)), '') IS NOT NULL
                            THEN COALESCE(
                                MAX(st.official_source),
                                'codex_session_index')
                        ELSE NULL
                    END AS title_provenance,
                    CASE
                        WHEN NULLIF(TRIM(MAX(st.manual_alias)), '') IS NOT NULL
                            THEN MAX(st.manual_alias_updated_at)
                        ELSE MAX(st.official_updated_at)
                    END AS title_updated_at,
                    NULLIF(TRIM(MAX(st.official_title)), '') AS official_title,
                    CASE
                        WHEN NULLIF(TRIM(MAX(st.official_title)), '') IS NOT NULL
                            THEN COALESCE(
                                MAX(st.official_source),
                                'codex_session_index')
                        ELSE NULL
                    END AS official_title_provenance,
                    CASE
                        WHEN NULLIF(TRIM(MAX(st.official_title)), '') IS NOT NULL
                            THEN MAX(st.official_updated_at)
                        ELSE NULL
                    END AS official_title_updated_at
                FROM messages AS m
                LEFT JOIN sessions AS s
                  ON s.provider = m.provider
                 AND s.session_id = m.session_id
                 AND s.quality_epoch = $quality_epoch
                LEFT JOIN session_titles AS st
                  ON st.provider = m.provider
                 AND st.session_id = m.session_id
                WHERE m.provider = 'codex'
                  AND m.quality_epoch = $quality_epoch
                  AND m.observed_at >= $since
                GROUP BY
                    m.provider,
                    m.session_id,
                    s.project_name,
                    s.project_path,
                    s.model
            ),
            identified AS (
                SELECT
                    grouped.*,
                    tokenscope_project_id(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS project_id,
                    tokenscope_repository_id(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS repository_id,
                    tokenscope_worktree_id(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS worktree_id,
                    tokenscope_worktree_display_name(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS worktree_display_name,
                    tokenscope_repository_display_name(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS repository_display_name,
                    tokenscope_project_display_name(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS canonical_project_name,
                    tokenscope_project_source(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS project_source,
                    tokenscope_project_confidence(
                        grouped.project_path,
                        grouped.stored_project_name,
                        grouped.session_id) AS project_confidence
                FROM grouped
            )
            SELECT
                identified.session_id,
                identified.stored_project_name,
                identified.project_path,
                identified.model,
                identified.message_count,
                identified.user_message_count,
                identified.assistant_message_count,
                identified.other_message_count,
                identified.character_count,
                identified.first_observed_at,
                identified.last_observed_at,
                identified.parent_session_id,
                identified.session_kind,
                identified.thread_source,
                identified.agent_nickname,
                identified.agent_role,
                identified.agent_path,
                identified.agent_depth,
                identified.child_session_count,
                identified.prompt_preview,
                identified.display_title,
                identified.title_provenance,
                identified.title_updated_at,
                identified.project_id,
                COALESCE(
                    project_alias.display_alias,
                    worktree_alias.display_alias,
                    repository_alias.display_alias,
                    identified.canonical_project_name),
                identified.repository_id,
                identified.repository_display_name,
                COALESCE(
                    project_alias.display_alias,
                    worktree_alias.display_alias,
                    repository_alias.display_alias),
                identified.canonical_project_name,
                identified.project_source,
                identified.project_confidence,
                project_alias.display_alias,
                repository_alias.display_alias,
                identified.official_title,
                identified.official_title_provenance,
                identified.official_title_updated_at,
                identified.worktree_id,
                identified.worktree_display_name,
                worktree_alias.display_alias
            FROM identified
            LEFT JOIN project_aliases AS project_alias
              ON project_alias.project_id = identified.project_id
            LEFT JOIN project_aliases AS worktree_alias
              ON worktree_alias.project_id = identified.worktree_id
            LEFT JOIN project_aliases AS repository_alias
              ON repository_alias.project_id = identified.repository_id
            ORDER BY identified.last_observed_at DESC
            LIMIT $limit;
            """;
        AddParameter(command, "$since", since);
        AddParameter(command, "$limit", limit);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new List<SessionContentSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sessionId = reader.GetString(0);
            var projectPath = reader.IsDBNull(2) ? null : reader.GetString(2);
            var projectSource = reader.GetString(29);
            var project = new ProjectIdentity(
                reader.GetString(23),
                reader.GetString(24),
                projectPath,
                projectSource,
                reader.GetString(30))
            {
                CanonicalDisplayName = reader.GetString(28),
                RepositoryId =
                    reader.IsDBNull(25) ? null : reader.GetString(25),
                RepositoryDisplayName =
                    reader.IsDBNull(26) ? null : reader.GetString(26),
                WorktreeId =
                    reader.IsDBNull(36) ? null : reader.GetString(36),
                WorktreeDisplayName =
                    reader.IsDBNull(37) ? null : reader.GetString(37),
                DisplayAlias =
                    reader.IsDBNull(27) ? null : reader.GetString(27),
                WorktreeDisplayAlias =
                    reader.IsDBNull(38) ? null : reader.GetString(38),
                RepositoryDisplayAlias =
                    reader.IsDBNull(32) ? null : reader.GetString(32)
            };
            var promptPreview =
                reader.IsDBNull(19) ? null : reader.GetString(19);
            var displayTitle =
                reader.IsDBNull(20) ? null : reader.GetString(20);
            result.Add(
                new SessionContentSummary(
                    sessionId,
                    project.DisplayName,
                    projectPath,
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    DateTimeOffset.Parse(reader.GetString(9)),
                    DateTimeOffset.Parse(reader.GetString(10)))
                {
                    Project = project,
                    ParentSessionId = reader.IsDBNull(11) ? null : reader.GetString(11),
                    SessionKind = reader.GetString(12),
                    ThreadSource = reader.IsDBNull(13) ? null : reader.GetString(13),
                    AgentNickname = reader.IsDBNull(14) ? null : reader.GetString(14),
                    AgentRole = reader.IsDBNull(15) ? null : reader.GetString(15),
                    AgentPath = reader.IsDBNull(16) ? null : reader.GetString(16),
                    AgentDepth = reader.IsDBNull(17) ? null : reader.GetInt32(17),
                    ChildSessionCount = reader.GetInt32(18),
                    DisplayTitle = displayTitle,
                    OfficialTitle = reader.IsDBNull(33) ? null : reader.GetString(33),
                    OfficialTitleProvenance =
                        reader.IsDBNull(34) ? null : reader.GetString(34),
                    OfficialTitleUpdatedAt = reader.IsDBNull(35)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(35)),
                    PromptPreview = promptPreview,
                    DerivedTitle = displayTitle ?? promptPreview,
                    TitleProvenance = reader.IsDBNull(21)
                        ? (promptPreview is null ? null : "derived")
                        : reader.GetString(21),
                    TitleUpdatedAt = reader.IsDBNull(22)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(22))
                });
        }

        return result;
    }

    private static async Task<LatestQuotaSnapshot> ReadLatestQuotaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var windows = await ReadQuotaWindowStatusesAsync(
            connection,
            "codex",
            DateTimeOffset.UtcNow,
            cancellationToken);
        var primary = windows.FirstOrDefault(
            static item => string.Equals(
                item.WindowName,
                "primary",
                StringComparison.OrdinalIgnoreCase));
        if (primary is null)
        {
            return new LatestQuotaSnapshot(
                null,
                null,
                null,
                null,
                ProvenanceGrade.StaleOrUnknown,
                windows);
        }

        return new LatestQuotaSnapshot(
            primary.IsStale ? null : primary.UsedPercent,
            primary.IsStale ? null : primary.WindowMinutes,
            primary.IsStale ? null : primary.ResetsAt,
            primary.PlanType,
            primary.IsStale
                ? ProvenanceGrade.StaleOrUnknown
                : primary.Provenance,
            windows);
    }

    private static async Task<ProviderOverview> ReadProviderOverviewAsync(
        SqliteConnection connection,
        IReadOnlyList<SourceDiagnostic> diagnostics,
        UsageSummarySnapshot? usageSummary,
        bool withTotals,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                SUM(CASE WHEN session_kind = 'root' THEN 1 ELSE 0 END),
                SUM(
                    CASE
                        WHEN session_kind = 'root'
                         AND last_event_at >= $active_since
                        THEN 1
                        ELSE 0
                    END),
                COALESCE(SUM(total_tokens), 0),
                MAX(last_event_at),
                SUM(CASE WHEN session_kind <> 'root' THEN 1 ELSE 0 END),
                SUM(
                    CASE
                        WHEN session_kind <> 'root'
                         AND last_event_at >= $active_since
                        THEN 1
                        ELSE 0
                    END)
            FROM sessions AS provider_sessions
            WHERE provider_sessions.provider = 'codex'
              AND provider_sessions.quality_epoch = $quality_epoch
              AND NOT {BuildHistoricalGhostEligibilitySql("provider_sessions")};
            """;
        AddParameter(command, "$active_since", DateTimeOffset.UtcNow.AddMinutes(-10).UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var sessions = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
        var active = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
        var cumulativeSnapshotTokens = reader.GetInt64(2);
        DateTimeOffset? lastObserved = reader.IsDBNull(3)
            ? null
            : DateTimeOffset.Parse(reader.GetString(3));
        var childSessions = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
        var activeChildSessions = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
        await reader.DisposeAsync();

        long? exactTotal = null;
        long? exactToday = null;
        if (usageSummary is not null)
        {
            exactTotal = usageSummary.Periods
                .First(static period => period.Key == "lifetime")
                .Exact.ReportedTotalTokens;
            exactToday = usageSummary.Periods
                .First(static period => period.Key == "today")
                .Exact.ReportedTotalTokens;
        }
        else if (withTotals)
        {
            await using var deltaCommand = connection.CreateCommand();
            deltaCommand.CommandText =
                $"""
                SELECT
                    COALESCE(SUM(delta_total_tokens), 0),
                    COALESCE(
                        SUM(
                            CASE
                                WHEN observed_at >= $today THEN delta_total_tokens
                                ELSE 0
                            END),
                        0)
                FROM ({BuildCodexUsageRowsSql()});
                """;
            var localToday = DateTime.SpecifyKind(
                DateTime.Today,
                DateTimeKind.Unspecified);
            var todayUtc = TimeZoneInfo.ConvertTimeToUtc(
                localToday,
                TimeZoneInfo.Local);
            AddParameter(deltaCommand, "$today", todayUtc.ToString("O"));
            await using var deltaReader =
                await deltaCommand.ExecuteReaderAsync(cancellationToken);
            await deltaReader.ReadAsync(cancellationToken);
            exactTotal = deltaReader.GetInt64(0);
            exactToday = deltaReader.GetInt64(1);
            await deltaReader.DisposeAsync();
        }

        var quota = await ReadLatestQuotaAsync(connection, cancellationToken);

        var coverage = diagnostics.FirstOrDefault(item => item.SourceId == "codex-local-jsonl")?.CoveragePercent ?? 0;
        var quotaObservedAt = lastObserved ?? DateTimeOffset.UtcNow;
        return new ProviderOverview(
            "codex",
            sessions,
            active,
            exactTotal,
            exactToday,
            quota.UsedPercent,
            quota.WindowMinutes,
            quota.ResetsAt,
            quota.PlanType,
            lastObserved,
            quota.Provenance,
            coverage)
        {
            CumulativeSnapshotTokens = cumulativeSnapshotTokens,
            ChildSessionCount = childSessions,
            ActiveChildSessionCount = activeChildSessions,
            QuotaWindows = quota.Windows,
            QuotaAssessment = QuotaAssessmentPolicy.Assess(
                quota.Windows,
                quota.UsedPercent,
                quota.ResetsAt,
                quota.Provenance,
                quotaObservedAt,
                DateTimeOffset.UtcNow,
                quota.WindowMinutes,
                quota.PlanType)
        };
    }

    private static TokenUsage ReadTokenUsage(SqliteDataReader reader, int startIndex)
    {
        return new TokenUsage(
            reader.IsDBNull(startIndex) ? 0 : reader.GetInt64(startIndex),
            reader.IsDBNull(startIndex + 1) ? 0 : reader.GetInt64(startIndex + 1),
            reader.IsDBNull(startIndex + 2) ? 0 : reader.GetInt64(startIndex + 2),
            reader.IsDBNull(startIndex + 3) ? 0 : reader.GetInt64(startIndex + 3),
            reader.IsDBNull(startIndex + 4) ? 0 : reader.GetInt64(startIndex + 4),
            reader.IsDBNull(startIndex + 5) ? 0 : reader.GetInt64(startIndex + 5));
    }

    private sealed record LatestQuotaSnapshot(
        double? UsedPercent,
        int? WindowMinutes,
        DateTimeOffset? ResetsAt,
        string? PlanType,
        ProvenanceGrade Provenance,
        IReadOnlyList<QuotaWindowStatus> Windows);

    public async Task<long> CountAsync(string table, CancellationToken cancellationToken = default)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "sessions",
            "token_samples",
            "quota_samples",
            "tool_events",
            "messages",
            "collector_checkpoints",
            "source_continuity_markers",
            "history_backfill_files",
            "history_backfill_issues",
            "history_token_fingerprints",
            "source_diagnostics",
            "otel_events"
        };
        if (!allowed.Contains(table))
        {
            throw new ArgumentException("Unsupported table.", nameof(table));
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);

            // Dashboard aggregation uses GROUP BY, ORDER BY and materialized
            // CTEs over a large local ledger. SQLite otherwise spills their
            // transient B-trees to the Windows temp directory, turning a
            // read-only dashboard refresh into sustained disk writes.
            //
            // The ledger flushes every commit: booked usage survives a power
            // cut. A pooled connection keeps its last setting, so every open
            // sets it, and nothing else in this class may lower it.
            await using var command = connection.CreateCommand();
            command.CommandText =
                "PRAGMA temp_store=MEMORY; PRAGMA synchronous=FULL; "
                + $"PRAGMA wal_autocheckpoint={WalAutoCheckpointPages}; PRAGMA mmap_size=2147483648;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task EnsureHistoryReplayContractSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var inspectCommand = connection.CreateCommand();
        inspectCommand.Transaction = transaction;
        inspectCommand.CommandText =
            """PRAGMA table_info("history_backfill_files");""";
        var hasReplayContract = false;
        await using (var reader =
                     await inspectCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(
                        reader.GetString(1),
                        "replay_contract_version",
                        StringComparison.OrdinalIgnoreCase))
                {
                    hasReplayContract = true;
                    break;
                }
            }
        }

        if (hasReplayContract)
        {
            return;
        }

        await using var migration = connection.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText =
            """
            DROP TABLE IF EXISTS history_backfill_files_v8;
            DROP TABLE IF EXISTS history_backfill_issues_v8;
            DROP TABLE IF EXISTS history_token_fingerprints_v8;

            CREATE TABLE history_backfill_files_v8 (
                source_path TEXT NOT NULL,
                byte_offset INTEGER NOT NULL,
                file_length INTEGER NOT NULL,
                last_write_at TEXT NOT NULL,
                state TEXT NOT NULL,
                pending_reason TEXT,
                session_id TEXT NOT NULL,
                previous_input_tokens INTEGER,
                previous_cached_input_tokens INTEGER,
                previous_cache_write_input_tokens INTEGER,
                previous_output_tokens INTEGER,
                previous_reasoning_output_tokens INTEGER,
                previous_total_tokens INTEGER,
                sequence_trusted INTEGER NOT NULL,
                token_events INTEGER NOT NULL,
                exact_samples INTEGER NOT NULL,
                parse_errors INTEGER NOT NULL,
                skipped_oversized_lines INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                completed_at TEXT,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                replay_contract_version INTEGER NOT NULL,
                next_token_ordinal INTEGER,
                token_ordinal_contract TEXT NOT NULL,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path)
            );
            INSERT INTO history_backfill_files_v8 (
                source_path, byte_offset, file_length, last_write_at, state,
                pending_reason, session_id, previous_input_tokens,
                previous_cached_input_tokens,
                previous_cache_write_input_tokens, previous_output_tokens,
                previous_reasoning_output_tokens, previous_total_tokens,
                sequence_trusted, token_events, exact_samples, parse_errors,
                skipped_oversized_lines, updated_at, completed_at,
                quality_epoch, replay_contract_version, next_token_ordinal,
                token_ordinal_contract)
            SELECT
                source_path, byte_offset, file_length, last_write_at, state,
                pending_reason, session_id, previous_input_tokens,
                previous_cached_input_tokens,
                previous_cache_write_input_tokens, previous_output_tokens,
                previous_reasoning_output_tokens, previous_total_tokens,
                sequence_trusted, token_events, exact_samples, parse_errors,
                skipped_oversized_lines, updated_at, completed_at,
                quality_epoch, 1, NULL, '{CodexSemanticContract.LegacyTokenOrdinalContractId}'
            FROM history_backfill_files;

            CREATE TABLE history_backfill_issues_v8 (
                source_path TEXT NOT NULL,
                byte_offset INTEGER NOT NULL,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                replay_contract_version INTEGER NOT NULL,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    byte_offset,
                    kind)
            );
            INSERT INTO history_backfill_issues_v8 (
                source_path, byte_offset, kind, message, observed_at,
                quality_epoch, replay_contract_version)
            SELECT
                source_path, byte_offset, kind, message, observed_at,
                quality_epoch, 1
            FROM history_backfill_issues;

            CREATE TABLE history_token_fingerprints_v8 (
                source_path TEXT NOT NULL,
                token_ordinal INTEGER NOT NULL,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_output_tokens INTEGER NOT NULL,
                total_tokens INTEGER NOT NULL,
                last_input_tokens INTEGER,
                last_cached_input_tokens INTEGER,
                last_cache_write_input_tokens INTEGER,
                last_output_tokens INTEGER,
                last_reasoning_output_tokens INTEGER,
                last_total_tokens INTEGER,
                context_window INTEGER,
                quality_epoch INTEGER NOT NULL DEFAULT 0,
                replay_contract_version INTEGER NOT NULL,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    token_ordinal)
            );
            INSERT INTO history_token_fingerprints_v8 (
                source_path, token_ordinal, input_tokens,
                cached_input_tokens, cache_write_input_tokens,
                output_tokens, reasoning_output_tokens, total_tokens,
                last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens,
                context_window, quality_epoch, replay_contract_version)
            SELECT
                source_path, token_ordinal, input_tokens,
                cached_input_tokens, cache_write_input_tokens,
                output_tokens, reasoning_output_tokens, total_tokens,
                last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens,
                context_window, quality_epoch, 1
            FROM history_token_fingerprints;

            DROP TABLE history_backfill_files;
            DROP TABLE history_backfill_issues;
            DROP TABLE history_token_fingerprints;
            ALTER TABLE history_backfill_files_v8
                RENAME TO history_backfill_files;
            ALTER TABLE history_backfill_issues_v8
                RENAME TO history_backfill_issues;
            ALTER TABLE history_token_fingerprints_v8
                RENAME TO history_token_fingerprints;
            CREATE INDEX ix_history_backfill_state
                ON history_backfill_files(
                    replay_contract_version,
                    state,
                    updated_at);
            """;
        await migration.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        CancellationToken cancellationToken)
    {
        var definition = (table, column) switch
        {
            ("sessions", "quality_epoch")
                or ("token_samples", "quality_epoch")
                or ("quota_samples", "quality_epoch")
                or ("tool_events", "quality_epoch")
                or ("messages", "quality_epoch")
                or ("collector_checkpoints", "quality_epoch")
                or ("source_continuity_markers", "quality_epoch")
                or ("history_backfill_files", "quality_epoch")
                or ("history_backfill_issues", "quality_epoch")
                or ("history_token_fingerprints", "quality_epoch")
                => "INTEGER NOT NULL DEFAULT 0",
            ("history_backfill_files", "sequence_trusted")
                => "INTEGER NOT NULL DEFAULT 0",
            ("token_samples", "raw_event_key")
                or ("token_samples", "logical_event_key")
                or ("token_samples", "semantic_fingerprint")
                => "TEXT",
            ("token_samples", "token_ordinal")
                or ("collector_checkpoints", "next_token_ordinal")
                => "INTEGER",
            ("collector_checkpoints", "token_ordinal_contract")
                => $"TEXT NOT NULL DEFAULT '{CodexSemanticContract.UntrustedTokenOrdinalContractId}'",
            ("sessions", "parent_session_id")
                or ("sessions", "thread_source")
                or ("sessions", "agent_nickname")
                or ("sessions", "agent_role")
                or ("sessions", "agent_path")
                => "TEXT",
            ("sessions", "session_kind")
                => "TEXT NOT NULL DEFAULT 'root'",
            ("sessions", "agent_depth")
                => "INTEGER",
            ("quota_samples", "source")
                => "TEXT NOT NULL DEFAULT 'codex_jsonl'",
            ("quota_samples", "fetched_at")
                => "TEXT",
            ("source_diagnostics", "last_attempt_at")
                or ("source_diagnostics", "last_success_at")
                or ("source_diagnostics", "last_failure_code")
                => "TEXT",
            _ => throw new ArgumentException(
                $"Unsupported schema column migration: {table}.{column}.")
        };

        await using var inspectCommand = connection.CreateCommand();
        inspectCommand.Transaction = transaction;
        inspectCommand.CommandText = $"PRAGMA table_info(\"{table}\");";
        var found = false;
        await using (var reader = await inspectCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(
                        reader.GetString(1),
                        column,
                        StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
        }

        if (found)
        {
            return;
        }

        await using var alterCommand = connection.CreateCommand();
        alterCommand.Transaction = transaction;
        alterCommand.CommandText =
            $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition};";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task WriteAccountingQualityDiagnosticAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        bool force = false)
    {
        if (!force && Volatile.Read(ref _accountingDiagnosticDeferred) != 0)
        {
            return;
        }

        var nowTimestamp = Stopwatch.GetTimestamp();
        var previousTimestamp = Volatile.Read(
            ref _lastAccountingDiagnosticTimestamp);
        var reservedTimestamp = 0L;
        if (!force)
        {
            if (previousTimestamp != 0
                && Stopwatch.GetElapsedTime(
                    previousTimestamp,
                    nowTimestamp)
                < AccountingDiagnosticMinimumInterval)
            {
                return;
            }

            if (Interlocked.CompareExchange(
                    ref _lastAccountingDiagnosticTimestamp,
                    nowTimestamp,
                    previousTimestamp)
                != previousTimestamp)
            {
                return;
            }

            reservedTimestamp = nowTimestamp;
        }

        try
        {
            await using var countsCommand = connection.CreateCommand();
            countsCommand.Transaction = transaction;
            countsCommand.CommandText =
                $"""
            SELECT
                (SELECT COUNT(*) FROM sessions WHERE quality_epoch < $quality_epoch),
                (SELECT COUNT(*) FROM token_samples WHERE quality_epoch < $quality_epoch),
                (SELECT COUNT(*) FROM token_samples
                    WHERE quality_epoch < $quality_epoch AND is_baseline = 0),
                (SELECT COUNT(*) FROM quota_samples WHERE quality_epoch < $quality_epoch),
                (SELECT COUNT(*) FROM token_samples
                    WHERE quality_epoch = $quality_epoch
                      AND is_baseline = 0
                      AND provenance = 'LocalExact'),
                (SELECT COUNT(*) FROM token_samples
                    WHERE quality_epoch = $quality_epoch
                      AND {BuildCanonicalExactTokenEligibilitySql("token_samples")}),
                (SELECT COUNT(*) FROM tool_events WHERE quality_epoch < $quality_epoch),
                (SELECT COUNT(*) FROM messages WHERE quality_epoch < $quality_epoch),
                (SELECT COUNT(*) FROM tool_events WHERE quality_epoch = $quality_epoch),
                (SELECT COUNT(*) FROM messages WHERE quality_epoch = $quality_epoch),
                (SELECT COALESCE(SUM(occurrences), 0)
                    FROM logical_token_conflicts
                    WHERE quality_epoch = $quality_epoch
                      AND provider = 'codex'),
                (SELECT COUNT(*) FROM token_samples
                    WHERE quality_epoch = $quality_epoch
                      AND is_baseline = 0
                      AND provenance = $superseded_exact_audit),
                (SELECT COUNT(*) FROM token_samples
                    WHERE quality_epoch = $quality_epoch
                      AND is_baseline = 0
                      AND provenance = $legacy_unknown_audit);
            """;
            AddParameter(countsCommand, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                countsCommand,
                "$superseded_exact_audit",
                TokenAccountingContract.SupersededExactAuditProvenance);
            AddParameter(
                countsCommand,
                "$legacy_unknown_audit",
                TokenAccountingContract.LegacyUnknownAuditProvenance);
            await using var reader = await countsCommand.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var legacySessions = reader.GetInt64(0);
            var legacyTokenSamples = reader.GetInt64(1);
            var legacyExactSamples = reader.GetInt64(2);
            var legacyQuotaSamples = reader.GetInt64(3);
            var currentCandidateSamples = reader.GetInt64(4);
            var currentExactSamples = reader.GetInt64(5);
            var invalidCurrentExactSamples =
                currentCandidateSamples - currentExactSamples;
            var legacyToolEvents = reader.GetInt64(6);
            var legacyMessages = reader.GetInt64(7);
            var currentToolEvents = reader.GetInt64(8);
            var currentMessages = reader.GetInt64(9);
            var logicalConflicts = reader.GetInt64(10);
            var supersededExactAuditSamples = reader.GetInt64(11);
            var legacyUnknownAuditSamples = reader.GetInt64(12);
            var accountingIssues =
                invalidCurrentExactSamples + logicalConflicts;
            var coveragePercent = currentCandidateSamples == 0
                ? 100d
                : currentExactSamples * 100d / currentCandidateSamples;
            await reader.DisposeAsync();

            await using var diagnosticCommand = connection.CreateCommand();
            diagnosticCommand.Transaction = transaction;
            diagnosticCommand.CommandText =
                """
            INSERT INTO source_diagnostics (
                source_id, provider, state, message, updated_at, parsed_events,
                parse_errors, skipped_oversized_lines, coverage_percent
            ) VALUES (
                'codex-accounting-quality',
                'codex',
                $state,
                $message,
                $updated_at,
                $parsed_events,
                $parse_errors,
                0,
                $coverage_percent
            )
            ON CONFLICT(source_id) DO UPDATE SET
                provider = excluded.provider,
                state = excluded.state,
                message = excluded.message,
                updated_at = excluded.updated_at,
                parsed_events = excluded.parsed_events,
                parse_errors = excluded.parse_errors,
                skipped_oversized_lines = excluded.skipped_oversized_lines,
                coverage_percent = excluded.coverage_percent
            WHERE source_diagnostics.provider IS NOT excluded.provider
               OR source_diagnostics.state IS NOT excluded.state
               OR source_diagnostics.message IS NOT excluded.message
               OR source_diagnostics.parsed_events IS NOT excluded.parsed_events
               OR source_diagnostics.parse_errors IS NOT excluded.parse_errors
               OR source_diagnostics.skipped_oversized_lines
                    IS NOT excluded.skipped_oversized_lines
               OR source_diagnostics.coverage_percent
                    IS NOT excluded.coverage_percent;
            """;
            AddParameter(
                diagnosticCommand,
                "$state",
                accountingIssues > 0 ? "degraded" : "healthy");
            AddParameter(
                diagnosticCommand,
                "$message",
                (logicalConflicts > 0
                    ? $"{logicalConflicts} conflicting canonical token observation(s) "
                      + "were quarantined and excluded from exact usage. "
                    : string.Empty)
                + (invalidCurrentExactSamples > 0
                    ? $"{invalidCurrentExactSamples} current-epoch non-baseline "
                      + "observation(s) lack canonical identity, complete non-negative "
                      + "deltas, or LocalExact provenance. They are active accounting "
                      + "quality errors, retained for audit, and excluded from exact usage. "
                    : string.Empty)
                + $"Retained audit evidence excluded from exact usage: "
                + $"superseded_exact={supersededExactAuditSamples}, "
                + $"legacy_unknown={legacyUnknownAuditSamples}. "
                + $"Accounting contract {TokenAccountingContract.ContractId}; "
                + $"quality_epoch={CurrentQualityEpoch}; "
                + $"history_replay_contract={CurrentHistoryReplayContract}; "
                + $"token_ordinal_contract={CodexTokenEnvelopeClassifier.CurrentOrdinalContract}. "
                + $"Accounting quality epoch {CurrentQualityEpoch} is active. "
                + $"Legacy rows remain stored but are excluded from current-epoch session, token, quota, tool, title, and content views: "
                + $"sessions={legacySessions}, token_samples={legacyTokenSamples}, "
                + $"legacy_nonbaseline={legacyExactSamples}, quota_samples={legacyQuotaSamples}, "
                + $"tool_events={legacyToolEvents}, messages={legacyMessages}. "
                + "Canonical current observations remain independently keyed when retained "
                + "legacy rows lack canonical identity; only the canonical row can enter exact usage. "
                + $"Current tool_events={currentToolEvents}, messages={currentMessages}.");
            AddParameter(
                diagnosticCommand,
                "$updated_at",
                DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
            AddParameter(diagnosticCommand, "$parsed_events", currentExactSamples);
            AddParameter(diagnosticCommand, "$parse_errors", accountingIssues);
            AddParameter(
                diagnosticCommand,
                "$coverage_percent",
                coveragePercent);
            await diagnosticCommand.ExecuteNonQueryAsync(cancellationToken);
            if (force)
            {
                Volatile.Write(
                    ref _lastAccountingDiagnosticTimestamp,
                    Stopwatch.GetTimestamp());
            }
        }
        catch
        {
            if (!force)
            {
                Interlocked.CompareExchange(
                    ref _lastAccountingDiagnosticTimestamp,
                    previousTimestamp,
                    reservedTimestamp);
            }

            throw;
        }
    }

    private static void ConfigureTokenSampleCommand(SqliteCommand command, TokenSample sample, bool returnOwner = false)
    {
        command.CommandText =
            $"""
            INSERT INTO token_samples (
                event_key, raw_event_key, logical_event_key, token_ordinal,
                semantic_fingerprint, provider, session_id, observed_at,
                input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens, total_tokens,
                delta_input_tokens, delta_cached_input_tokens, delta_cache_write_input_tokens,
                delta_output_tokens, delta_reasoning_output_tokens, delta_total_tokens,
                is_baseline, provenance, quality_epoch
            ) VALUES (
                $event_key, $raw_event_key, $logical_event_key, $token_ordinal,
                $semantic_fingerprint, $provider, $session_id, $observed_at,
                $input_tokens, $cached_input_tokens,
                $cache_write_input_tokens, $output_tokens, $reasoning_output_tokens, $total_tokens,
                $delta_input_tokens, $delta_cached_input_tokens, $delta_cache_write_input_tokens,
                $delta_output_tokens, $delta_reasoning_output_tokens, $delta_total_tokens,
                $is_baseline, $provenance, $quality_epoch
            )
            ON CONFLICT(event_key) DO UPDATE SET
                provider = excluded.provider,
                session_id = excluded.session_id,
                observed_at = excluded.observed_at,
                input_tokens = excluded.input_tokens,
                cached_input_tokens = excluded.cached_input_tokens,
                cache_write_input_tokens = excluded.cache_write_input_tokens,
                output_tokens = excluded.output_tokens,
                reasoning_output_tokens = excluded.reasoning_output_tokens,
                total_tokens = excluded.total_tokens,
                delta_input_tokens = excluded.delta_input_tokens,
                delta_cached_input_tokens = excluded.delta_cached_input_tokens,
                delta_cache_write_input_tokens = excluded.delta_cache_write_input_tokens,
                delta_output_tokens = excluded.delta_output_tokens,
                delta_reasoning_output_tokens = excluded.delta_reasoning_output_tokens,
                delta_total_tokens = excluded.delta_total_tokens,
                is_baseline = excluded.is_baseline,
                provenance = excluded.provenance,
                raw_event_key = excluded.raw_event_key,
                logical_event_key = excluded.logical_event_key,
                token_ordinal = excluded.token_ordinal,
                semantic_fingerprint = excluded.semantic_fingerprint,
                quality_epoch = excluded.quality_epoch
            WHERE excluded.quality_epoch > token_samples.quality_epoch
               OR (
                    excluded.quality_epoch = token_samples.quality_epoch
                    AND token_samples.is_baseline = 1
                    AND excluded.is_baseline = 0
                    AND token_samples.semantic_fingerprint
                        IS excluded.semantic_fingerprint
               )
            ON CONFLICT(quality_epoch, provider, logical_event_key)
                WHERE logical_event_key IS NOT NULL
            DO UPDATE SET
                observed_at = excluded.observed_at,
                input_tokens = excluded.input_tokens,
                cached_input_tokens = excluded.cached_input_tokens,
                cache_write_input_tokens =
                    excluded.cache_write_input_tokens,
                output_tokens = excluded.output_tokens,
                reasoning_output_tokens =
                    excluded.reasoning_output_tokens,
                total_tokens = excluded.total_tokens,
                delta_input_tokens = excluded.delta_input_tokens,
                delta_cached_input_tokens =
                    excluded.delta_cached_input_tokens,
                delta_cache_write_input_tokens =
                    excluded.delta_cache_write_input_tokens,
                delta_output_tokens = excluded.delta_output_tokens,
                delta_reasoning_output_tokens =
                    excluded.delta_reasoning_output_tokens,
                delta_total_tokens = excluded.delta_total_tokens,
                is_baseline = excluded.is_baseline,
                provenance = excluded.provenance
            WHERE token_samples.is_baseline = 1
              AND excluded.is_baseline = 0
              AND token_samples.semantic_fingerprint
                  IS excluded.semantic_fingerprint
            {(returnOwner ? "RETURNING session_id" : "")};
            """;
        BindSampleParameters(command, sample);
    }

    private static void BindSampleParameters(SqliteCommand command, TokenSample sample)
    {
        AddParameter(command, "$event_key", GetTokenRowEventKey(sample));
        AddParameter(command, "$raw_event_key", sample.EventKey);
        AddParameter(command, "$logical_event_key", sample.LogicalEventKey);
        AddParameter(command, "$token_ordinal", sample.TokenOrdinal);
        AddParameter(
            command,
            "$semantic_fingerprint",
            sample.SemanticFingerprint);
        AddParameter(command, "$provider", sample.Provider);
        AddParameter(command, "$session_id", sample.SessionId);
        AddParameter(command, "$observed_at", sample.Timestamp.UtcDateTime.ToString("O"));
        AddTokenUsageParameters(command, sample.Total, string.Empty);
        AddTokenUsageParameters(command, sample.Delta, "delta_");
        AddParameter(command, "$is_baseline", sample.IsBaseline ? 1 : 0);
        AddParameter(command, "$provenance", sample.Provenance.ToString());
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
    }

    private static void SetTokenSampleParameters(SqliteCommand command, TokenSample sample)
    {
        command.Parameters["$event_key"].Value = GetTokenRowEventKey(sample);
        command.Parameters["$raw_event_key"].Value = sample.EventKey;
        command.Parameters["$logical_event_key"].Value =
            (object?)sample.LogicalEventKey ?? DBNull.Value;
        command.Parameters["$token_ordinal"].Value =
            (object?)sample.TokenOrdinal ?? DBNull.Value;
        command.Parameters["$semantic_fingerprint"].Value =
            (object?)sample.SemanticFingerprint ?? DBNull.Value;
        command.Parameters["$provider"].Value = sample.Provider;
        command.Parameters["$session_id"].Value = sample.SessionId;
        command.Parameters["$observed_at"].Value = sample.Timestamp.UtcDateTime.ToString("O");
        SetTokenUsageParameterValues(command, sample.Total, string.Empty);
        SetTokenUsageParameterValues(command, sample.Delta, "delta_");
        command.Parameters["$is_baseline"].Value = sample.IsBaseline ? 1 : 0;
        command.Parameters["$provenance"].Value = sample.Provenance.ToString();
    }

    private static void SetTokenUsageParameterValues(SqliteCommand command, TokenUsage? usage, string prefix)
    {
        command.Parameters["$" + prefix + "input_tokens"].Value =
            (object?)usage?.InputTokens ?? DBNull.Value;
        command.Parameters["$" + prefix + "cached_input_tokens"].Value =
            (object?)usage?.CachedInputTokens ?? DBNull.Value;
        command.Parameters["$" + prefix + "cache_write_input_tokens"].Value =
            (object?)usage?.CacheWriteInputTokens ?? DBNull.Value;
        command.Parameters["$" + prefix + "output_tokens"].Value =
            (object?)usage?.OutputTokens ?? DBNull.Value;
        command.Parameters["$" + prefix + "reasoning_output_tokens"].Value =
            (object?)usage?.ReasoningOutputTokens ?? DBNull.Value;
        command.Parameters["$" + prefix + "total_tokens"].Value =
            (object?)usage?.ReportedTotalTokens ?? DBNull.Value;
    }

    private static string GetTokenRowEventKey(TokenSample sample)
    {
        return string.IsNullOrWhiteSpace(sample.LogicalEventKey)
            ? sample.EventKey
            : EventKeyFactory.CreateTokenRowKey(
                CurrentQualityEpoch,
                sample.Provider,
                sample.LogicalEventKey);
    }

    private static void AddTokenUsageParameters(SqliteCommand command, TokenUsage? usage, string prefix)
    {
        AddParameter(command, "$" + prefix + "input_tokens", usage?.InputTokens);
        AddParameter(command, "$" + prefix + "cached_input_tokens", usage?.CachedInputTokens);
        AddParameter(command, "$" + prefix + "cache_write_input_tokens", usage?.CacheWriteInputTokens);
        AddParameter(command, "$" + prefix + "output_tokens", usage?.OutputTokens);
        AddParameter(command, "$" + prefix + "reasoning_output_tokens", usage?.ReasoningOutputTokens);
        AddParameter(command, "$" + prefix + "total_tokens", usage?.ReportedTotalTokens);
    }

    private static void AddParameter(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
}
