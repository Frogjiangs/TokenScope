using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;

namespace TokenScope.Core.Storage;

public sealed record DerivedReadModelStatus(
    string ContractVersion,
    long SourceRevision,
    long BuiltRevision,
    string Status,
    string Reason,
    string Source,
    string Confidence,
    long RowCount,
    long VisibleCount,
    long ArchivedCount,
    long OtherCount,
    DateTimeOffset? RebuiltAt)
{
    public bool HasPublishedSnapshot =>
        BuiltRevision >= 0
        && RebuiltAt is not null
        && ContractVersion
            == ProjectIdentityResolver.AttributionReadModelContractVersion
        && RowCount == VisibleCount + ArchivedCount + OtherCount;

    public bool IsRefreshing => Status == "building";

    public bool IsStale =>
        !IsReady
        || RebuiltAt is null
        || DateTimeOffset.UtcNow - RebuiltAt.Value
            > TelemetryRepository.DerivedFilesystemIdentityRefreshInterval;

    public bool IsReady =>
        Status == "ready"
        && SourceRevision == BuiltRevision
        && ContractVersion
            == ProjectIdentityResolver.AttributionReadModelContractVersion
        && RowCount == VisibleCount + ArchivedCount + OtherCount;
}

public sealed partial class TelemetryRepository
{
    internal static readonly TimeSpan DerivedFilesystemIdentityRefreshInterval =
        TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DerivedReadModelFailureRetryInterval =
        TimeSpan.FromSeconds(5);
    private const string AttributionReadModelName =
        "task_session_project_attribution";
    private readonly SemaphoreSlim _derivedReadModelGate = new(1, 1);
    private readonly object _derivedReadModelRefreshSync = new();
    private readonly CancellationTokenSource _derivedReadModelRefreshStop = new();
    private Task _derivedReadModelRefreshTask = Task.CompletedTask;
    private DateTimeOffset _derivedReadModelRetryNotBefore = DateTimeOffset.MinValue;
    private bool _derivedReadModelRefreshStopped;

    private static async Task InitializeDerivedReadModelsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            CREATE TABLE IF NOT EXISTS derived_read_model_state (
                model_name TEXT PRIMARY KEY,
                contract_version TEXT NOT NULL,
                source_revision INTEGER NOT NULL DEFAULT 0,
                built_revision INTEGER NOT NULL DEFAULT -1,
                status TEXT NOT NULL
                    CHECK (status IN ('dirty', 'building', 'ready', 'failed')),
                reason TEXT NOT NULL,
                source TEXT NOT NULL,
                confidence TEXT NOT NULL,
                row_count INTEGER NOT NULL DEFAULT 0,
                visible_count INTEGER NOT NULL DEFAULT 0,
                archived_count INTEGER NOT NULL DEFAULT 0,
                other_count INTEGER NOT NULL DEFAULT 0,
                rebuilt_at TEXT
            );

            INSERT OR IGNORE INTO derived_read_model_state (
                model_name,
                contract_version,
                source_revision,
                built_revision,
                status,
                reason,
                source,
                confidence
            ) VALUES (
                '{AttributionReadModelName}',
                '{ProjectIdentityResolver.AttributionReadModelContractVersion}',
                0,
                -1,
                'dirty',
                'initial_build_required',
                'schema_initialization',
                'high'
            );

            CREATE TABLE IF NOT EXISTS session_attribution_read_model (
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL,
                contract_version TEXT NOT NULL,
                task_id TEXT NOT NULL,
                task_key TEXT NOT NULL,
                task_project_path TEXT,
                task_project_name TEXT,
                attribution_reason TEXT NOT NULL,
                attribution_source TEXT NOT NULL,
                attribution_confidence TEXT NOT NULL,
                unresolved_parent INTEGER NOT NULL
                    CHECK (unresolved_parent IN (0, 1)),
                is_auxiliary INTEGER NOT NULL
                    CHECK (is_auxiliary IN (0, 1)),
                session_visibility TEXT NOT NULL,
                session_visibility_reason TEXT NOT NULL,
                session_visibility_source TEXT NOT NULL,
                session_visibility_confidence TEXT NOT NULL,
                task_visibility TEXT NOT NULL,
                task_visibility_reason TEXT NOT NULL,
                task_visibility_source TEXT NOT NULL,
                task_visibility_confidence TEXT NOT NULL,
                source_scope TEXT NOT NULL
                    CHECK (source_scope IN ('active', 'archived', 'missing', 'unknown')),
                source_scope_reason TEXT NOT NULL,
                source_scope_source TEXT NOT NULL,
                source_scope_confidence TEXT NOT NULL,
                activity_bucket TEXT NOT NULL
                    CHECK (activity_bucket IN ('visible', 'archived', 'other')),
                activity_reason TEXT NOT NULL,
                activity_source TEXT NOT NULL,
                activity_confidence TEXT NOT NULL,
                project_id TEXT NOT NULL,
                canonical_project_name TEXT NOT NULL,
                project_observed_path TEXT,
                project_source TEXT NOT NULL,
                project_confidence TEXT NOT NULL,
                repository_id TEXT,
                repository_display_name TEXT,
                worktree_id TEXT,
                worktree_display_name TEXT,
                rebuilt_at TEXT NOT NULL,
                PRIMARY KEY (provider, session_id)
            );

            CREATE INDEX IF NOT EXISTS ix_session_attribution_task
                ON session_attribution_read_model(
                    quality_epoch,
                    provider,
                    task_key,
                    session_id);
            CREATE INDEX IF NOT EXISTS ix_session_attribution_project
                ON session_attribution_read_model(
                    quality_epoch,
                    project_id,
                    repository_id,
                    worktree_id);
            CREATE INDEX IF NOT EXISTS ix_session_attribution_visibility
                ON session_attribution_read_model(
                    quality_epoch,
                    session_visibility,
                    source_scope,
                    activity_bucket);

            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_sessions_ai
            AFTER INSERT ON sessions BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'sessions_changed',
                    source = 'sessions',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            DROP TRIGGER IF EXISTS session_attribution_dirty_sessions_au;
            CREATE TRIGGER session_attribution_dirty_sessions_au
            AFTER UPDATE OF
                provider, session_id, source_path, project_path, project_name,
                parent_session_id, session_kind, thread_source, agent_path,
                agent_depth, quality_epoch
            ON sessions
            WHEN OLD.provider IS NOT NEW.provider
              OR OLD.session_id IS NOT NEW.session_id
              OR OLD.source_path IS NOT NEW.source_path
              OR OLD.project_path IS NOT NEW.project_path
              OR OLD.project_name IS NOT NEW.project_name
              OR OLD.parent_session_id IS NOT NEW.parent_session_id
              OR OLD.session_kind IS NOT NEW.session_kind
              OR OLD.thread_source IS NOT NEW.thread_source
              OR OLD.agent_path IS NOT NEW.agent_path
              OR OLD.agent_depth IS NOT NEW.agent_depth
              OR OLD.quality_epoch IS NOT NEW.quality_epoch
            BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'sessions_changed',
                    source = 'sessions',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_sessions_ad
            AFTER DELETE ON sessions BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'sessions_changed',
                    source = 'sessions',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;

            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_titles_ai
            AFTER INSERT ON session_titles BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'session_titles_changed',
                    source = 'session_titles',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            DROP TRIGGER IF EXISTS session_attribution_dirty_titles_au;
            CREATE TRIGGER session_attribution_dirty_titles_au
            AFTER UPDATE OF
                provider, session_id, official_title, official_source,
                manual_alias
            ON session_titles
            WHEN OLD.provider IS NOT NEW.provider
              OR OLD.session_id IS NOT NEW.session_id
              OR OLD.official_title IS NOT NEW.official_title
              OR OLD.official_source IS NOT NEW.official_source
              OR OLD.manual_alias IS NOT NEW.manual_alias
            BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'session_titles_changed',
                    source = 'session_titles',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_titles_ad
            AFTER DELETE ON session_titles BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'session_titles_changed',
                    source = 'session_titles',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;

            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_lifecycle_ai
            AFTER INSERT ON source_lifecycle BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'source_lifecycle_changed',
                    source = 'source_lifecycle',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            DROP TRIGGER IF EXISTS session_attribution_dirty_lifecycle_au;
            CREATE TRIGGER session_attribution_dirty_lifecycle_au
            AFTER UPDATE OF source_path, state
            ON source_lifecycle
            WHEN OLD.source_path IS NOT NEW.source_path
              OR OLD.state IS NOT NEW.state
            BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'source_lifecycle_changed',
                    source = 'source_lifecycle',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_lifecycle_ad
            AFTER DELETE ON source_lifecycle BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'source_lifecycle_changed',
                    source = 'source_lifecycle',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;

            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_history_ai
            AFTER INSERT ON history_backfill_files BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'history_sources_changed',
                    source = 'history_backfill_files',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            DROP TRIGGER IF EXISTS session_attribution_dirty_history_au;
            CREATE TRIGGER session_attribution_dirty_history_au
            AFTER UPDATE OF
                source_path, session_id, quality_epoch, replay_contract_version
            ON history_backfill_files
            WHEN OLD.source_path IS NOT NEW.source_path
              OR OLD.session_id IS NOT NEW.session_id
              OR OLD.quality_epoch IS NOT NEW.quality_epoch
              OR OLD.replay_contract_version IS NOT NEW.replay_contract_version
            BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'history_sources_changed',
                    source = 'history_backfill_files',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            CREATE TRIGGER IF NOT EXISTS session_attribution_dirty_history_ad
            AFTER DELETE ON history_backfill_files BEGIN
                UPDATE derived_read_model_state
                SET source_revision = source_revision + 1,
                    status = 'dirty',
                    reason = 'history_sources_changed',
                    source = 'history_backfill_files',
                    confidence = 'high'
                WHERE model_name = '{AttributionReadModelName}';
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DerivedReadModelStatus> GetDerivedReadModelStatusAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadDerivedReadModelStatusAsync(
            connection,
            transaction: null,
            cancellationToken)
            ?? throw new InvalidOperationException(
                "The attribution read-model state has not been initialized.");
    }

    public async Task RebuildDerivedReadModelsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await _derivedReadModelGate.WaitAsync(cancellationToken);
        try
        {
            await RebuildDerivedReadModelsCoreAsync(connection, cancellationToken);
            ResetDerivedReadModelRetryBackoff();
        }
        finally
        {
            _derivedReadModelGate.Release();
        }
    }

    private async Task<bool> EnsureDerivedReadModelsReadyAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (await IsDerivedReadModelFreshAsync(connection, cancellationToken))
        {
            return true;
        }

        if (_maintenanceCoordinator is null)
        {
            return false;
        }

        var canServeLastGood = await IsDerivedReadModelUsableAsync(
            connection,
            cancellationToken);
        RequestDerivedReadModelRefresh();
        return canServeLastGood;
    }

    private void RequestDerivedReadModelRefresh()
    {
        // Background work requires an explicit lifecycle owner. Bare repository
        // instances remain side-effect free and use the legacy read path until
        // their caller invokes RebuildDerivedReadModelsAsync explicitly.
        if (_maintenanceCoordinator is null)
        {
            return;
        }

        lock (_derivedReadModelRefreshSync)
        {
            if (_derivedReadModelRefreshStopped
                || !_derivedReadModelRefreshTask.IsCompleted
                || DateTimeOffset.UtcNow < _derivedReadModelRetryNotBefore)
            {
                return;
            }

            _derivedReadModelRefreshTask = Task.Run(
                () => RefreshDerivedReadModelInBackgroundAsync(
                    _derivedReadModelRefreshStop.Token));
        }
    }

    public async Task StopDerivedReadModelRefreshAsync(
        CancellationToken cancellationToken = default)
    {
        Task refreshTask;
        Task progressWriter;
        lock (_derivedReadModelRefreshSync)
        {
            _derivedReadModelRefreshStopped = true;
            SourceProgressDelay = TimeSpan.Zero;
            _derivedReadModelRefreshStop.Cancel();
            refreshTask = _derivedReadModelRefreshTask;
            progressWriter = _progressWriteTask;
        }

        try
        {
            await refreshTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
            when (_derivedReadModelRefreshStop.IsCancellationRequested
                  && !cancellationToken.IsCancellationRequested)
        {
        }

        // The last call of an orderly stop, after every reader of the rollouts.
        await StopSourceProgressAsync(progressWriter, cancellationToken);
    }

    private async Task RefreshDerivedReadModelInBackgroundAsync(
        CancellationToken cancellationToken)
    {
        BackgroundMaintenanceLease? maintenanceLease = null;
        try
        {
            if (_maintenanceCoordinator is not null)
            {
                maintenanceLease = await _maintenanceCoordinator.AcquireAsync(
                    "derived_attribution.refresh",
                    cancellationToken);
            }

            await using var connection = await OpenAsync(cancellationToken);
            await _derivedReadModelGate.WaitAsync(cancellationToken);
            try
            {
                if (await IsDerivedReadModelFreshAsync(
                        connection,
                        cancellationToken))
                {
                    ResetDerivedReadModelRetryBackoff();
                    return;
                }

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        await MarkDerivedReadModelBuildingAsync(
                            connection,
                            cancellationToken);
                        await RebuildDerivedReadModelsCoreAsync(
                            connection,
                            cancellationToken);
                        ResetDerivedReadModelRetryBackoff();
                        return;
                    }
                    catch (DerivedReadModelSourceChangedException)
                    {
                        ResetDerivedReadModelRetryBackoff();
                        if (attempt == 0)
                        {
                            continue;
                        }

                        return;
                    }
                    catch (Exception exception)
                        when (exception is not OperationCanceledException)
                    {
                        await MarkDerivedReadModelFailedAsync(
                            connection,
                            "rebuild_" + exception.GetType().Name,
                            cancellationToken);
                        SetDerivedReadModelRetryBackoff();
                        return;
                    }
                }
            }
            finally
            {
                _derivedReadModelGate.Release();
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            // The request already received either a complete last-good
            // projection or the legacy read path. Persisted status captures
            // rebuild failures when the database remains reachable.
            SetDerivedReadModelRetryBackoff();
        }
        finally
        {
            if (maintenanceLease is not null)
            {
                await maintenanceLease.DisposeAsync();
            }
        }
    }

    private void ResetDerivedReadModelRetryBackoff()
    {
        lock (_derivedReadModelRefreshSync)
        {
            _derivedReadModelRetryNotBefore = DateTimeOffset.MinValue;
        }
    }

    private void SetDerivedReadModelRetryBackoff()
    {
        lock (_derivedReadModelRefreshSync)
        {
            _derivedReadModelRetryNotBefore =
                DateTimeOffset.UtcNow + DerivedReadModelFailureRetryInterval;
        }
    }
    private static async Task<DerivedReadSnapshot?>
        TryOpenDerivedReadSnapshotAsync(
            SqliteConnection connection,
            bool useDerivedReadModel,
            CancellationToken cancellationToken)
    {
        if (!useDerivedReadModel)
        {
            return null;
        }

        await using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN DEFERRED;";
            await begin.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            if (await IsDerivedReadModelUsableAsync(connection, cancellationToken))
            {
                return new DerivedReadSnapshot(connection);
            }
        }
        catch
        {
            await RollbackDerivedReadSnapshotAsync(connection);
            throw;
        }

        await RollbackDerivedReadSnapshotAsync(connection);
        return null;
    }

    private static async Task RollbackDerivedReadSnapshotAsync(
        SqliteConnection connection)
    {
        await using var rollback = connection.CreateCommand();
        rollback.CommandText = "ROLLBACK;";
        await rollback.ExecuteNonQueryAsync();
    }

    private static async Task<bool> IsDerivedReadModelFreshAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var status = await ReadDerivedReadModelStatusAsync(
            connection,
            transaction: null,
            cancellationToken);
        if (status is null
            || !status.IsReady
            || status.RebuiltAt is null
            || DateTimeOffset.UtcNow - status.RebuiltAt.Value
                > DerivedFilesystemIdentityRefreshInterval)
        {
            return false;
        }

        return await HasCompleteDerivedProjectionAsync(
            connection,
            status,
            cancellationToken);
    }

    private static async Task<bool> IsDerivedReadModelUsableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var status = await ReadDerivedReadModelStatusAsync(
            connection,
            transaction: null,
            cancellationToken);
        if (status is null
            || !status.IsReady
            || !status.HasPublishedSnapshot)
        {
            return false;
        }

        return await HasCompleteDerivedProjectionAsync(
            connection,
            status,
            cancellationToken);
    }

    private static async Task<bool> HasCompleteDerivedProjectionAsync(
        SqliteConnection connection,
        DerivedReadModelStatus status,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                (SELECT COUNT(*)
                 FROM sessions
                 WHERE quality_epoch = $quality_epoch),
                (SELECT COUNT(*)
                 FROM session_attribution_read_model
                 WHERE quality_epoch = $quality_epoch
                   AND contract_version = $contract_version);
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$contract_version",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            && reader.GetInt64(0) == reader.GetInt64(1)
            && reader.GetInt64(0) == status.RowCount;
    }

    private static async Task<DerivedReadModelStatus?>
        ReadDerivedReadModelStatusAsync(
            SqliteConnection connection,
            SqliteTransaction? transaction,
            CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                contract_version,
                source_revision,
                built_revision,
                status,
                reason,
                source,
                confidence,
                row_count,
                visible_count,
                archived_count,
                other_count,
                rebuilt_at
            FROM derived_read_model_state
            WHERE model_name = $model_name;
            """;
        AddParameter(command, "$model_name", AttributionReadModelName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DerivedReadModelStatus(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt64(10),
            reader.IsDBNull(11)
                ? null
                : DateTimeOffset.Parse(reader.GetString(11)));
    }

    private static async Task RebuildDerivedReadModelsCoreAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        DerivedReadModelStatus status;
        HashSet<string> archivedHistorySessions;
        List<AttributionSourceRow> sourceRows;
        await using (var readTransaction =
                     connection.BeginTransaction(deferred: true))
        {
            status = await ReadDerivedReadModelStatusAsync(
                    connection,
                    readTransaction,
                    cancellationToken)
                ?? throw new InvalidOperationException(
                    "The attribution read-model state has not been initialized.");
            archivedHistorySessions =
                await ReadArchivedHistorySessionKeysAsync(
                    connection,
                    readTransaction,
                    cancellationToken);
            sourceRows = await ReadAttributionSourceRowsAsync(
                connection,
                readTransaction,
                cancellationToken);
            await readTransaction.CommitAsync(cancellationToken);
        }

        var byKey = sourceRows.ToDictionary(
            static row => BuildSessionLookupKey(row.Provider, row.SessionId),
            StringComparer.Ordinal);
        var projectCache = new Dictionary<string, ProjectIdentity>(
            StringComparer.Ordinal);
        var refreshedProjectPaths = new HashSet<string>(
            OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
        var rebuiltAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        var preparedRows = new List<PreparedAttributionRow>(sourceRows.Count);

        foreach (var row in sourceRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lineage = ResolveTaskLineage(row, byKey);
            var task = lineage.Task;
            var projectCacheKey = string.Join(
                '\u001f',
                task.ProjectPath ?? string.Empty,
                task.ProjectName ?? string.Empty,
                task.SessionId);
            if (!projectCache.TryGetValue(projectCacheKey, out var project))
            {
                if (!string.IsNullOrWhiteSpace(task.ProjectPath)
                    && refreshedProjectPaths.Add(task.ProjectPath))
                {
                    ProjectIdentityResolver.InvalidateCache(task.ProjectPath);
                }
                project = ResolveProject(
                    task.ProjectPath,
                    task.ProjectName,
                    task.SessionId);
                projectCache.Add(projectCacheKey, project);
            }

            var sessionVisibility = ClassifyVisibility(
                row,
                unresolvedParent: false,
                technicalSession: !IsRootSession(row));
            var taskVisibility = ClassifyVisibility(
                task,
                lineage.UnresolvedParent,
                technicalSession: false);
            var archivedHistory = archivedHistorySessions.Contains(
                BuildSessionLookupKey(row.Provider, row.SessionId));
            var sourceScope = ClassifySourceScope(row, archivedHistory);
            var activity = ClassifyActivity(row, sourceScope.Value);
            preparedRows.Add(
                new PreparedAttributionRow(
                    row,
                    task,
                    lineage.UnresolvedParent,
                    lineage.Reason,
                    !ReferenceEquals(row, task),
                    sessionVisibility,
                    taskVisibility,
                    sourceScope,
                    activity,
                    project));
        }

        await using var transaction = connection.BeginTransaction(deferred: false);
        var currentStatus = await ReadDerivedReadModelStatusAsync(
                connection,
                transaction,
                cancellationToken)
            ?? throw new InvalidOperationException(
                "The attribution read-model state has not been initialized.");
        if (currentStatus.SourceRevision != status.SourceRevision)
        {
            throw new DerivedReadModelSourceChangedException();
        }

        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM session_attribution_read_model;";
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO session_attribution_read_model (
                provider,
                session_id,
                quality_epoch,
                contract_version,
                task_id,
                task_key,
                task_project_path,
                task_project_name,
                attribution_reason,
                attribution_source,
                attribution_confidence,
                unresolved_parent,
                is_auxiliary,
                session_visibility,
                session_visibility_reason,
                session_visibility_source,
                session_visibility_confidence,
                task_visibility,
                task_visibility_reason,
                task_visibility_source,
                task_visibility_confidence,
                source_scope,
                source_scope_reason,
                source_scope_source,
                source_scope_confidence,
                activity_bucket,
                activity_reason,
                activity_source,
                activity_confidence,
                project_id,
                canonical_project_name,
                project_observed_path,
                project_source,
                project_confidence,
                repository_id,
                repository_display_name,
                worktree_id,
                worktree_display_name,
                rebuilt_at
            ) VALUES (
                $provider,
                $session_id,
                $quality_epoch,
                $contract_version,
                $task_id,
                $task_key,
                $task_project_path,
                $task_project_name,
                $attribution_reason,
                $attribution_source,
                $attribution_confidence,
                $unresolved_parent,
                $is_auxiliary,
                $session_visibility,
                $session_visibility_reason,
                $session_visibility_source,
                $session_visibility_confidence,
                $task_visibility,
                $task_visibility_reason,
                $task_visibility_source,
                $task_visibility_confidence,
                $source_scope,
                $source_scope_reason,
                $source_scope_source,
                $source_scope_confidence,
                $activity,
                $activity_reason,
                $activity_source,
                $activity_confidence,
                $project_id,
                $canonical_project_name,
                $project_observed_path,
                $project_source,
                $project_confidence,
                $repository_id,
                $repository_display_name,
                $worktree_id,
                $worktree_display_name,
                $rebuilt_at
            );
            """;

        foreach (var prepared in preparedRows)
        {
            insert.Parameters.Clear();
            AddParameter(insert, "$provider", prepared.Row.Provider);
            AddParameter(insert, "$session_id", prepared.Row.SessionId);
            AddParameter(insert, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(
                insert,
                "$contract_version",
                ProjectIdentityResolver.AttributionReadModelContractVersion);
            AddParameter(insert, "$task_id", prepared.Task.SessionId);
            AddParameter(
                insert,
                "$task_key",
                prepared.Task.SessionId.ToLowerInvariant());
            AddParameter(
                insert,
                "$task_project_path",
                prepared.Task.ProjectPath);
            AddParameter(
                insert,
                "$task_project_name",
                prepared.Task.ProjectName);
            AddParameter(insert, "$attribution_reason", prepared.LineageReason);
            AddParameter(
                insert,
                "$attribution_source",
                "canonical_session_lineage");
            AddParameter(
                insert,
                "$attribution_confidence",
                prepared.UnresolvedParent ? "low" : "high");
            AddParameter(
                insert,
                "$unresolved_parent",
                prepared.UnresolvedParent ? 1 : 0);
            AddParameter(insert, "$is_auxiliary", prepared.IsAuxiliary ? 1 : 0);
            AddDecisionParameters(
                insert,
                "session_visibility",
                prepared.SessionVisibility);
            AddDecisionParameters(
                insert,
                "task_visibility",
                prepared.TaskVisibility);
            AddDecisionParameters(insert, "source_scope", prepared.SourceScope);
            AddDecisionParameters(insert, "activity", prepared.Activity);
            AddParameter(insert, "$project_id", prepared.Project.ProjectId);
            AddParameter(
                insert,
                "$canonical_project_name",
                prepared.Project.DisplayName);
            AddParameter(
                insert,
                "$project_observed_path",
                prepared.Project.ObservedPath);
            AddParameter(insert, "$project_source", prepared.Project.Source);
            AddParameter(
                insert,
                "$project_confidence",
                prepared.Project.Confidence);
            AddParameter(
                insert,
                "$repository_id",
                prepared.Project.RepositoryId);
            AddParameter(
                insert,
                "$repository_display_name",
                prepared.Project.RepositoryDisplayName);
            AddParameter(
                insert,
                "$worktree_id",
                prepared.Project.WorktreeId);
            AddParameter(
                insert,
                "$worktree_display_name",
                prepared.Project.WorktreeDisplayName);
            AddParameter(insert, "$rebuilt_at", rebuiltAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var verify = connection.CreateCommand();
        verify.Transaction = transaction;
        verify.CommandText =
            """
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN activity_bucket = 'visible' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN activity_bucket = 'archived' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN activity_bucket = 'other' THEN 1 ELSE 0 END), 0)
            FROM session_attribution_read_model
            WHERE quality_epoch = $quality_epoch
              AND contract_version = $contract_version;
            """;
        AddParameter(verify, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            verify,
            "$contract_version",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        await using var reader = await verify.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "The attribution read model did not produce a verification row.");
        }

        var rowCount = reader.GetInt64(0);
        var visibleCount = reader.GetInt64(1);
        var archivedCount = reader.GetInt64(2);
        var otherCount = reader.GetInt64(3);
        if (rowCount != sourceRows.Count
            || rowCount != visibleCount + archivedCount + otherCount)
        {
            throw new InvalidOperationException(
                "The attribution read model failed its exact conservation gate.");
        }

        await reader.DisposeAsync();
        await using var publish = connection.CreateCommand();
        publish.Transaction = transaction;
        publish.CommandText =
            """
            UPDATE derived_read_model_state
            SET contract_version = $contract_version,
                built_revision = $source_revision,
                status = 'ready',
                reason = 'deterministic_rebuild_verified',
                source = 'canonical_sessions_titles_lifecycle',
                confidence = 'high',
                row_count = $row_count,
                visible_count = $visible_count,
                archived_count = $archived_count,
                other_count = $other_count,
                rebuilt_at = $rebuilt_at
            WHERE model_name = $model_name
              AND source_revision = $source_revision;
            """;
        AddParameter(
            publish,
            "$contract_version",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        AddParameter(publish, "$source_revision", status.SourceRevision);
        AddParameter(publish, "$row_count", rowCount);
        AddParameter(publish, "$visible_count", visibleCount);
        AddParameter(publish, "$archived_count", archivedCount);
        AddParameter(publish, "$other_count", otherCount);
        AddParameter(publish, "$rebuilt_at", rebuiltAt);
        AddParameter(publish, "$model_name", AttributionReadModelName);
        if (await publish.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The attribution read-model state could not be published.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<List<AttributionSourceRow>>
        ReadAttributionSourceRowsAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                sessions.provider,
                sessions.session_id,
                sessions.source_path,
                sessions.project_path,
                sessions.project_name,
                sessions.parent_session_id,
                COALESCE(sessions.session_kind, 'root'),
                sessions.thread_source,
                sessions.agent_path,
                sessions.agent_depth,
                NULLIF(TRIM(titles.manual_alias), ''),
                NULLIF(TRIM(titles.official_title), ''),
                titles.official_source,
                lifecycle.state
            FROM sessions
            LEFT JOIN session_titles AS titles
              ON titles.provider = sessions.provider
             AND titles.session_id = sessions.session_id
            LEFT JOIN source_lifecycle AS lifecycle
              ON lifecycle.source_path = sessions.source_path COLLATE NOCASE
            WHERE sessions.quality_epoch = $quality_epoch
            ORDER BY sessions.provider, LOWER(sessions.session_id), sessions.session_id;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var rows = new List<AttributionSourceRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(
                new AttributionSourceRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13)));
        }

        return rows;
    }

    private static async Task<HashSet<string>> ReadArchivedHistorySessionKeysAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT session_id, source_path
            FROM history_backfill_files
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $history_replay_contract
            ORDER BY LOWER(session_id), source_path;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$history_replay_contract",
            CurrentHistoryReplayContract);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (ContainsArchivedSessionsSegment(reader.GetString(1)))
            {
                result.Add(BuildSessionLookupKey("codex", reader.GetString(0)));
            }
        }

        return result;
    }

    private static TaskLineageDecision ResolveTaskLineage(
        AttributionSourceRow member,
        IReadOnlyDictionary<string, AttributionSourceRow> byKey)
    {
        if (IsRootSession(member))
        {
            return new TaskLineageDecision(
                member,
                UnresolvedParent: false,
                "canonical_root");
        }

        var current = member;
        var visited = new HashSet<string>(StringComparer.Ordinal)
        {
            BuildSessionLookupKey(member.Provider, member.SessionId)
        };
        for (var depth = 0; depth < 32; depth++)
        {
            if (string.IsNullOrWhiteSpace(current.ParentSessionId))
            {
                return new TaskLineageDecision(
                    member,
                    UnresolvedParent: true,
                    "unresolved_parent_fallback");
            }

            var parentKey = BuildSessionLookupKey(
                current.Provider,
                current.ParentSessionId);
            if (!visited.Add(parentKey))
            {
                return new TaskLineageDecision(
                    member,
                    UnresolvedParent: true,
                    "lineage_cycle_fallback");
            }

            if (!byKey.TryGetValue(parentKey, out var parent))
            {
                return new TaskLineageDecision(
                    member,
                    UnresolvedParent: true,
                    "missing_parent_fallback");
            }

            if (IsRootSession(parent))
            {
                return new TaskLineageDecision(
                    parent,
                    UnresolvedParent: false,
                    "ancestor_root");
            }

            current = parent;
        }

        return new TaskLineageDecision(
            member,
            UnresolvedParent: true,
            "lineage_depth_limit_fallback");
    }

    private static AttributionDecision ClassifyVisibility(
        AttributionSourceRow row,
        bool unresolvedParent,
        bool technicalSession)
    {
        if (technicalSession)
        {
            return new AttributionDecision(
                "technical_session",
                "non_root_session",
                "canonical_session_lineage",
                "high");
        }

        if (unresolvedParent)
        {
            return new AttributionDecision(
                "technical_unresolved",
                "unresolved_parent",
                "canonical_session_lineage",
                "high");
        }

        if ((row.AgentDepth ?? 0) > 0
            || !string.IsNullOrWhiteSpace(row.AgentPath))
        {
            return new AttributionDecision(
                "technical_agent",
                "agent_metadata",
                "canonical_session_metadata",
                "high");
        }

        var threadSource = row.ThreadSource?.Trim().ToLowerInvariant();
        if (threadSource is "subagent" or "sub_agent" or "automation" or "test")
        {
            return new AttributionDecision(
                "technical_automation",
                "technical_thread_source",
                "canonical_session_metadata",
                "high");
        }

        var title = row.OfficialTitle?.Trim();
        if (title?.StartsWith("lab-", StringComparison.OrdinalIgnoreCase) == true
            || title?.StartsWith(
                "semantic-canary",
                StringComparison.OrdinalIgnoreCase) == true)
        {
            return new AttributionDecision(
                "technical_validation",
                "legacy_title_marker",
                "legacy_compatibility_heuristic",
                "low");
        }

        if (ContainsLegacyValidationPath(row.ProjectPath))
        {
            return new AttributionDecision(
                "technical_validation",
                "legacy_path_marker",
                "legacy_compatibility_heuristic",
                "low");
        }

        if (threadSource == "user")
        {
            return new AttributionDecision(
                "user",
                "explicit_user_source",
                "canonical_session_metadata",
                "high");
        }

        // A local alias is a display preference, not source evidence that the
        // session is a user-facing Codex task. Treating it as such made an
        // otherwise hidden/technical root alter task counts while the activity
        // surface (correctly) still required an official Codex title.
        if (string.IsNullOrWhiteSpace(row.OfficialTitle))
        {
            return new AttributionDecision(
                "technical_unattributed",
                "no_stable_title_or_user_source",
                "canonical_titles_and_session_metadata",
                "low");
        }

        return new AttributionDecision(
            "user",
            "stable_title",
            "canonical_session_title",
            "medium");
    }

    private static AttributionDecision ClassifySourceScope(
        AttributionSourceRow row,
        bool archivedHistory)
    {
        var pathArchived = ContainsArchivedSessionsSegment(row.SourcePath);
        if (string.Equals(row.LifecycleState, "present", StringComparison.Ordinal)
            && !pathArchived)
        {
            return new AttributionDecision(
                "active",
                "present_non_archive_source",
                "source_lifecycle",
                "high");
        }

        if (pathArchived || archivedHistory)
        {
            return new AttributionDecision(
                "archived",
                pathArchived ? "archive_source_path" : "archive_history_source",
                pathArchived ? "canonical_session_source" : "history_backfill_files",
                "high");
        }

        if (string.Equals(row.LifecycleState, "missing", StringComparison.Ordinal))
        {
            return new AttributionDecision(
                "missing",
                "missing_source",
                "source_lifecycle",
                "high");
        }

        return new AttributionDecision(
            "unknown",
            "unclassified_source",
            "source_lifecycle",
            "unknown");
    }

    private static AttributionDecision ClassifyActivity(
        AttributionSourceRow row,
        string sourceScope)
    {
        var hasOfficialCodexTitle =
            !string.IsNullOrWhiteSpace(row.OfficialTitle)
            && string.Equals(
                row.OfficialSource,
                "codex_session_index",
                StringComparison.Ordinal);
        if (sourceScope == "active" && hasOfficialCodexTitle)
        {
            return new AttributionDecision(
                "visible",
                "active_official_codex_title",
                "source_and_title_contract",
                "high");
        }

        if (sourceScope == "archived" && hasOfficialCodexTitle)
        {
            return new AttributionDecision(
                "archived",
                "archived_official_codex_title",
                "source_and_title_contract",
                "high");
        }

        return new AttributionDecision(
            "other",
            "not_visible_or_archived_official_activity",
            "source_and_title_contract",
            "high");
    }

    private static void AddDecisionParameters(
        SqliteCommand command,
        string prefix,
        AttributionDecision decision)
    {
        AddParameter(command, "$" + prefix, decision.Value);
        AddParameter(command, "$" + prefix + "_reason", decision.Reason);
        AddParameter(command, "$" + prefix + "_source", decision.Source);
        AddParameter(
            command,
            "$" + prefix + "_confidence",
            decision.Confidence);
    }

    private static async Task MarkDerivedReadModelBuildingAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE derived_read_model_state
            SET status = 'building',
                reason = 'background_refresh',
                source = 'derived_read_model_refresh',
                confidence = 'high'
            WHERE model_name = $model_name;
            """;
        AddParameter(command, "$model_name", AttributionReadModelName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MarkDerivedReadModelFailedAsync(
        SqliteConnection connection,
        string reason,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE derived_read_model_state
            SET status = 'failed',
                reason = $reason,
                source = 'deterministic_rebuild',
                confidence = 'unknown'
            WHERE model_name = $model_name;
            """;
        AddParameter(command, "$reason", reason);
        AddParameter(command, "$model_name", AttributionReadModelName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool IsRootSession(AttributionSourceRow row) =>
        string.Equals(row.SessionKind, "root", StringComparison.OrdinalIgnoreCase);

    private static string BuildSessionLookupKey(string provider, string sessionId) =>
        provider + '\u001f' + sessionId.ToLowerInvariant();

    private static bool ContainsArchivedSessionsSegment(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('/', '\\').TrimEnd('\\');
        return normalized.Contains(
            "\\archived_sessions\\",
            StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(
                "\\archived_sessions",
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsLegacyValidationPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('/', '\\');
        return normalized.Contains(
                "\\outputs\\codex_context_rotator_lab\\",
                StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(
                "\\outputs\\ccr-cal\\",
                StringComparison.OrdinalIgnoreCase);
    }

    private sealed record AttributionSourceRow(
        string Provider,
        string SessionId,
        string SourcePath,
        string? ProjectPath,
        string? ProjectName,
        string? ParentSessionId,
        string SessionKind,
        string? ThreadSource,
        string? AgentPath,
        int? AgentDepth,
        string? ManualAlias,
        string? OfficialTitle,
        string? OfficialSource,
        string? LifecycleState);

    private sealed record TaskLineageDecision(
        AttributionSourceRow Task,
        bool UnresolvedParent,
        string Reason);

    private sealed record AttributionDecision(
        string Value,
        string Reason,
        string Source,
        string Confidence);

    private sealed record PreparedAttributionRow(
        AttributionSourceRow Row,
        AttributionSourceRow Task,
        bool UnresolvedParent,
        string LineageReason,
        bool IsAuxiliary,
        AttributionDecision SessionVisibility,
        AttributionDecision TaskVisibility,
        AttributionDecision SourceScope,
        AttributionDecision Activity,
        ProjectIdentity Project);

    private sealed class DerivedReadModelSourceChangedException : Exception
    {
    }

    private sealed class DerivedReadSnapshot(SqliteConnection connection)
        : IAsyncDisposable
    {
        private SqliteConnection? _connection = connection;

        public async ValueTask DisposeAsync()
        {
            var activeConnection = Interlocked.Exchange(ref _connection, null);
            if (activeConnection is not null)
            {
                await RollbackDerivedReadSnapshotAsync(activeConnection);
            }
        }
    }
}
