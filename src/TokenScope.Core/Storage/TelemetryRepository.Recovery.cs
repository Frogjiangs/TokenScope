using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const string PendingRepairSuffix = ".repair-pending.json";
    private const long MaintenanceSafetyMarginBytes = 8L * 1024 * 1024;

    public string DatabasePath => _databasePath;

    /// <summary>
    /// Returns a conservative, read-only estimate for a maintenance operation.
    /// A missing or unreadable capacity value deliberately blocks the caller
    /// before it creates a backup, candidate, shadow index, or VACUUM temp file.
    /// </summary>
    public Task<DatabaseMaintenancePreflight> GetMaintenancePreflightAsync(
        string operation,
        CancellationToken cancellationToken = default)
    {
        return BuildMaintenancePreflightAsync(operation, cancellationToken);
    }

    public Task<DatabaseIntegritySnapshot> InspectDatabaseIntegrityAsync(
        bool fullIntegrityCheck = true,
        CancellationToken cancellationToken = default,
        Func<string, long>? fileLengthReader = null)
    {
        return InspectDatabaseIntegrityAtPathAsync(
            _databasePath,
            fullIntegrityCheck,
            cancellationToken,
            fileLengthReader);
    }

    public Task<DatabaseRepairResult> PrepareDatabaseRepairAsync(
        DatabaseRepairRequest request,
        CancellationToken cancellationToken = default)
    {
        return PrepareDatabaseRepairCoreAsync(
            request,
            cancellationToken,
            afterBackupCaptured: null);
    }

    internal async Task<DatabaseRepairResult> PrepareDatabaseRepairCoreAsync(
        DatabaseRepairRequest request,
        CancellationToken cancellationToken,
        Action? afterBackupCaptured)
    {
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is not DatabaseRepairRequest.BackupAction
            and not DatabaseRepairRequest.RebuildAction)
        {
            throw new ArgumentException(
                "Action must be either 'backup' or 'rebuild'.",
                nameof(request));
        }

        var before = await InspectDatabaseIntegrityAsync(
            fullIntegrityCheck: true,
            cancellationToken);
        var maintenancePreflight = await GetMaintenancePreflightAsync(
            action == DatabaseRepairRequest.BackupAction
                ? DatabaseMaintenanceOperations.Backup
                : DatabaseMaintenanceOperations.Rebuild,
            cancellationToken);
        var repairableDamage =
            before.ErrorCode is "database_corrupt" or "integrity_check_failed";
        var transientlyUnavailable =
            action == DatabaseRepairRequest.RebuildAction
            && !string.Equals(before.State, "healthy", StringComparison.Ordinal)
            && !repairableDamage;
        var dataLossExpected =
            action == DatabaseRepairRequest.RebuildAction
            && repairableDamage;

        if (request.DryRun)
        {
            return new DatabaseRepairResult(
                DateTimeOffset.UtcNow,
                transientlyUnavailable
                    || !maintenancePreflight.IsReady
                    || (dataLossExpected && !request.AllowDataLoss)
                    ? "blocked"
                    : "dry_run",
                action,
                DryRun: true,
                Changed: false,
                RestartRequired: action == DatabaseRepairRequest.RebuildAction,
                DataLossExpected: dataLossExpected,
                transientlyUnavailable
                    ? "The database is temporarily unavailable rather than proven "
                      + "corrupt. Resolve the lock, I/O, or access failure before rebuild."
                    : !maintenancePreflight.IsReady
                    ? maintenancePreflight.Message
                    : dataLossExpected && !request.AllowDataLoss
                    ? "The database is not healthy. Rebuild would create an empty "
                      + "schema and requires allowDataLoss plus typed confirmation."
                    : action == DatabaseRepairRequest.BackupAction
                        ? "Dry run only: a verified online backup would be created."
                        : "Dry run only: a backup and verified rebuild candidate would "
                          + "be prepared; the live database would not be replaced until restart.",
                transientlyUnavailable
                    ? before.ErrorCode ?? "database_unavailable"
                    : !maintenancePreflight.IsReady
                    ? maintenancePreflight.ErrorCode
                    : dataLossExpected && !request.AllowDataLoss
                        ? "data_loss_confirmation_required"
                        : null,
                null,
                null,
                null,
                before,
                null)
            {
                MaintenancePreflight = maintenancePreflight
            };
        }

        if (!string.Equals(
                request.Confirmation,
                DatabaseRepairRequest.RequiredConfirmation,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Typed confirmation must exactly match "
                + DatabaseRepairRequest.RequiredConfirmation + ".",
                nameof(request));
        }

        if (!before.DatabaseExists
            && string.Equals(
                before.ErrorCode,
                "database_missing",
                StringComparison.Ordinal))
        {
            return FailedRepair(
                action,
                before,
                "database_missing",
                "No database exists to back up; no repair action was taken.",
                maintenancePreflight: maintenancePreflight);
        }

        if (transientlyUnavailable)
        {
            return FailedRepair(
                action,
                before,
                before.ErrorCode ?? "database_unavailable",
                "The database is unavailable but not proven corrupt. No backup, "
                + "candidate, ACL change, or live-database replacement was attempted.",
                maintenancePreflight: maintenancePreflight);
        }

        if (dataLossExpected && !request.AllowDataLoss)
        {
            return FailedRepair(
                action,
                before,
                "data_loss_confirmation_required",
                "The damaged database was left unchanged. Explicit allowDataLoss is "
                + "required before preparing an empty rebuild candidate.",
                maintenancePreflight: maintenancePreflight);
        }

        if (!maintenancePreflight.IsReady)
        {
            return FailedRepair(
                action,
                before,
                maintenancePreflight.ErrorCode ?? "maintenance_preflight_blocked",
                maintenancePreflight.Message,
                maintenancePreflight: maintenancePreflight);
        }

        string? backupTemporaryPath = null;
        string? candidateTemporaryPath = null;
        string? candidatePublishedPath = null;
        string? pendingManifestPath = null;
        var candidatePublishedWithoutManifest = false;
        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            // Recheck under the maintenance lease so a concurrent process cannot
            // consume the available space between a dry-run-style observation and
            // the first artifact write.
            maintenancePreflight = await GetMaintenancePreflightAsync(
                action == DatabaseRepairRequest.BackupAction
                    ? DatabaseMaintenanceOperations.Backup
                    : DatabaseMaintenanceOperations.Rebuild,
                cancellationToken);
            if (!maintenancePreflight.IsReady)
            {
                return FailedRepair(
                    action,
                    before,
                    maintenancePreflight.ErrorCode ?? "maintenance_preflight_blocked",
                    maintenancePreflight.Message,
                    maintenancePreflight: maintenancePreflight);
            }

            pendingManifestPath = _databasePath + PendingRepairSuffix;
            if (action == DatabaseRepairRequest.RebuildAction
                && File.Exists(pendingManifestPath))
            {
                return FailedRepair(
                    action,
                    before,
                    "pending_repair_exists",
                    "A pending repair already exists. Restart to apply it or inspect "
                    + "the existing manifest before preparing another.",
                    maintenancePreflight: maintenancePreflight);
            }

            var backupDirectory = Path.Combine(
                Path.GetDirectoryName(_databasePath)!,
                "backups");
            Directory.CreateDirectory(backupDirectory);
            var stem =
                $"{Path.GetFileNameWithoutExtension(_databasePath)}-"
                + $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-"
                + $"{Guid.NewGuid():N}";
            var backupPath = Path.Combine(backupDirectory, stem + ".db");
            var candidatePath = Path.Combine(backupDirectory, stem + ".candidate.db");
            backupTemporaryPath = CreateTemporaryArtifactPath(backupPath);
            candidateTemporaryPath = CreateTemporaryArtifactPath(candidatePath);
            var sourceFingerprintBefore = await ComputeGenerationFingerprintAsync(
                _databasePath,
                cancellationToken);

            var backupKind = await CreateBackupAsync(
                backupTemporaryPath,
                allowRawFallback:
                    dataLossExpected
                    || action == DatabaseRepairRequest.BackupAction,
                cancellationToken);
            var backupIntegrity = await InspectDatabaseIntegrityAtPathAsync(
                backupTemporaryPath,
                fullIntegrityCheck: true,
                cancellationToken);
            afterBackupCaptured?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            PublishDatabaseArtifact(backupTemporaryPath, backupPath);
            backupTemporaryPath = null;
            var sourceFingerprintAfter = await ComputeGenerationFingerprintAsync(
                _databasePath,
                cancellationToken);

            if (action == DatabaseRepairRequest.BackupAction)
            {
                return new DatabaseRepairResult(
                    DateTimeOffset.UtcNow,
                    string.Equals(
                        backupIntegrity.State,
                        "healthy",
                        StringComparison.Ordinal)
                        ? "backup_created"
                        : "backup_created_unverified",
                    action,
                    DryRun: false,
                    Changed: true,
                    RestartRequired: false,
                    DataLossExpected: false,
                    backupKind == "online"
                        ? "A verified online backup was created; the live database was unchanged."
                        : "A raw forensic snapshot was created because SQLite could not "
                          + "produce an online backup; the live database was unchanged.",
                    string.Equals(
                        backupIntegrity.State,
                        "healthy",
                        StringComparison.Ordinal)
                        ? null
                        : "backup_not_sqlite_healthy",
                    backupPath,
                    null,
                    null,
                    before,
                    backupIntegrity)
                {
                    MaintenancePreflight = maintenancePreflight
                };
            }

            if (!string.Equals(
                    sourceFingerprintBefore,
                    sourceFingerprintAfter,
                    StringComparison.Ordinal))
            {
                return new DatabaseRepairResult(
                    DateTimeOffset.UtcNow,
                    "retry_required",
                    action,
                    DryRun: false,
                    Changed: true,
                    RestartRequired: false,
                    DataLossExpected: dataLossExpected,
                    "A backup was retained, but the live database changed while it was "
                    + "being captured. No candidate or pending swap was created.",
                    "source_changed_during_backup",
                    backupPath,
                    null,
                    null,
                    before,
                    backupIntegrity)
                {
                    MaintenancePreflight = maintenancePreflight
                };
            }

            if (!dataLossExpected)
            {
                if (!string.Equals(
                        backupIntegrity.State,
                        "healthy",
                        StringComparison.Ordinal))
                {
                    return FailedRepair(
                        action,
                        before,
                        "backup_not_sqlite_healthy",
                        "The mandatory backup did not pass integrity checks; no rebuild "
                        + "candidate or pending swap was created.",
                        backupPath,
                        maintenancePreflight);
                }

                await CopyDatabaseArtifactCancellableAsync(
                    backupPath,
                    candidateTemporaryPath,
                    cancellationToken);
            }
            else
            {
                var candidateRepository = new TelemetryRepository(candidateTemporaryPath);
                await candidateRepository.InitializeAsync(cancellationToken);
                SqliteConnection.ClearAllPools();
            }

            var candidateIntegrity = await InspectDatabaseIntegrityAtPathAsync(
                candidateTemporaryPath,
                fullIntegrityCheck: true,
                cancellationToken);
            if (!string.Equals(
                    candidateIntegrity.State,
                    "healthy",
                    StringComparison.Ordinal))
            {
                return new DatabaseRepairResult(
                    DateTimeOffset.UtcNow,
                    "failed",
                    action,
                    DryRun: false,
                    Changed: true,
                    RestartRequired: false,
                    DataLossExpected: dataLossExpected,
                    "The candidate failed integrity checks. The live database remains "
                        + "unchanged and the backup was retained.",
                    "candidate_integrity_failed",
                    backupPath,
                    null,
                    null,
                    before,
                    candidateIntegrity)
                {
                    MaintenancePreflight = maintenancePreflight
                };
            }

            cancellationToken.ThrowIfCancellationRequested();
            candidatePublishedPath = candidatePath;
            candidatePublishedWithoutManifest = true;
            PublishDatabaseArtifact(candidateTemporaryPath, candidatePath);
            candidateTemporaryPath = null;

            var manifest = new PendingRepairManifest(
                1,
                _databasePath,
                sourceFingerprintAfter,
                backupPath,
                await ComputeFileHashAsync(backupPath, cancellationToken),
                candidatePath,
                await ComputeFileHashAsync(candidatePath, cancellationToken),
                backupKind,
                dataLossExpected,
                DateTimeOffset.UtcNow);
            await WriteManifestAtomicallyAsync(
                pendingManifestPath,
                manifest,
                cancellationToken);
            candidatePublishedWithoutManifest = false;

            return new DatabaseRepairResult(
                DateTimeOffset.UtcNow,
                "prepared",
                action,
                DryRun: false,
                Changed: true,
                RestartRequired: true,
                DataLossExpected: dataLossExpected,
                dataLossExpected
                    ? "A raw backup and empty verified schema were prepared. Restart "
                      + "TokenScope to apply; source JSONL can then be reindexed."
                    : "A verified backup and data-preserving rebuild candidate were "
                      + "prepared. Restart TokenScope to apply the atomic swap.",
                null,
                backupPath,
                candidatePath,
                pendingManifestPath,
                before,
                candidateIntegrity)
            {
                MaintenancePreflight = maintenancePreflight
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SqliteException
                or JsonException
                or CryptographicException)
        {
            return FailedRepair(
                action,
                before,
                ClassifyDatabaseError(exception),
                $"{exception.GetType().Name}; the live database was not replaced.",
                maintenancePreflight: maintenancePreflight);
        }
        finally
        {
            CleanupDatabaseArtifact(backupTemporaryPath);
            CleanupDatabaseArtifact(candidateTemporaryPath);
            if (candidatePublishedWithoutManifest
                && (pendingManifestPath is null || !File.Exists(pendingManifestPath)))
            {
                CleanupDatabaseArtifact(candidatePublishedPath);
            }

            _maintenanceGate.Release();
        }
    }

    public static async Task<PendingDatabaseRepairResult> ApplyPendingDatabaseRepairAsync(
        string databasePath,
        CancellationToken cancellationToken = default,
        FixtureSources? fixture = null)
    {
        return await ApplyPendingDatabaseRepairCoreAsync(
            databasePath,
            cancellationToken,
            afterCandidateMoved: null,
            fixture: fixture);
    }

    internal static async Task<PendingDatabaseRepairResult>
        ApplyPendingDatabaseRepairCoreAsync(
            string databasePath,
            CancellationToken cancellationToken,
            Action? afterCandidateMoved,
            FixtureSources? fixture = null)
    {
        var fullDatabasePath = Path.GetFullPath(databasePath);
        using var databaseProcessLease =
            DatabaseProcessLease.AcquireWriter(fullDatabasePath, fixture);
        var manifestPath = fullDatabasePath + PendingRepairSuffix;
        if (!File.Exists(manifestPath))
        {
            return new PendingDatabaseRepairResult(
                DateTimeOffset.UtcNow,
                "none",
                Applied: false,
                RolledBack: false,
                "No pending database repair was found.",
                null,
                null,
                null);
        }

        PendingRepairManifest? manifest = null;
        var moved = new List<(string Original, string Rollback)>();
        string? rollbackMainPath = null;
        try
        {
            await using (var stream = new FileStream(
                             manifestPath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                manifest = await JsonSerializer.DeserializeAsync<PendingRepairManifest>(
                    stream,
                    cancellationToken: cancellationToken);
            }

            if (manifest is null
                || manifest.Version != 1
                || !string.Equals(
                    Path.GetFullPath(manifest.DatabasePath),
                    fullDatabasePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                ArchivePendingManifest(manifestPath, "invalid");
                return PendingFailure(
                    "invalid_manifest",
                    "The pending repair manifest is invalid and was archived; the "
                    + "live database was unchanged.",
                    manifest?.BackupPath);
            }

            if (!File.Exists(manifest.BackupPath)
                || !File.Exists(manifest.CandidatePath)
                || !string.Equals(
                    await ComputeFileHashAsync(
                        manifest.BackupPath,
                        cancellationToken),
                    manifest.BackupSha256,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    await ComputeFileHashAsync(
                        manifest.CandidatePath,
                        cancellationToken),
                    manifest.CandidateSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                ArchivePendingManifest(manifestPath, "artifact-changed");
                return PendingFailure(
                    "repair_artifact_changed",
                    "A repair artifact is missing or has changed. The manifest was "
                    + "archived and the live database was unchanged.",
                    manifest.BackupPath);
            }

            var currentFingerprint = await ComputeGenerationFingerprintAsync(
                fullDatabasePath,
                cancellationToken);
            if (!string.Equals(
                    currentFingerprint,
                    manifest.SourceGenerationFingerprint,
                    StringComparison.Ordinal))
            {
                ArchivePendingManifest(manifestPath, "stale");
                return PendingFailure(
                    "pending_repair_stale",
                    "The live database changed after the repair was prepared. The "
                    + "candidate was not applied and its manifest was archived.",
                    manifest.BackupPath);
            }

            var candidateIntegrity = await InspectDatabaseIntegrityAtPathAsync(
                manifest.CandidatePath,
                fullIntegrityCheck: true,
                cancellationToken);
            if (!string.Equals(
                    candidateIntegrity.State,
                    "healthy",
                    StringComparison.Ordinal))
            {
                ArchivePendingManifest(manifestPath, "candidate-invalid");
                return PendingFailure(
                    "candidate_integrity_failed",
                    "The candidate no longer passes integrity checks. Its manifest "
                    + "was archived and the live database was unchanged.",
                    manifest.BackupPath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            SqliteConnection.ClearAllPools();
            var rollbackStem =
                fullDatabasePath + ".pre-repair-"
                + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var original = fullDatabasePath + suffix;
                if (!File.Exists(original))
                {
                    continue;
                }

                var rollback = rollbackStem + suffix;
                File.Move(original, rollback, overwrite: false);
                moved.Add((original, rollback));
                if (suffix.Length == 0)
                {
                    rollbackMainPath = rollback;
                }
            }

            File.Move(manifest.CandidatePath, fullDatabasePath, overwrite: false);
            afterCandidateMoved?.Invoke();
            var appliedIntegrity = await InspectDatabaseIntegrityAtPathAsync(
                fullDatabasePath,
                fullIntegrityCheck: true,
                CancellationToken.None);
            if (!string.Equals(
                    appliedIntegrity.State,
                    "healthy",
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "The applied candidate failed its post-swap integrity check.");
            }

            File.Delete(manifestPath);
            return new PendingDatabaseRepairResult(
                DateTimeOffset.UtcNow,
                "applied",
                Applied: true,
                RolledBack: false,
                "The verified candidate was applied. The mandatory backup and "
                + "pre-repair rollback artifact were retained.",
                null,
                manifest.BackupPath,
                rollbackMainPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SqliteException
                or JsonException
                or CryptographicException)
        {
            var rolledBack = false;
            if (moved.Count > 0)
            {
                try
                {
                    SqliteConnection.ClearAllPools();
                    if (File.Exists(fullDatabasePath))
                    {
                        var failedPath =
                            fullDatabasePath + ".failed-repair-"
                            + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
                        File.Move(fullDatabasePath, failedPath, overwrite: false);
                    }

                    foreach (var (original, rollback) in moved)
                    {
                        if (File.Exists(rollback))
                        {
                            File.Move(rollback, original, overwrite: false);
                        }
                    }

                    rolledBack = true;
                    ArchivePendingManifest(manifestPath, "rolled-back");
                }
                catch
                {
                    rolledBack = false;
                }
            }

            return new PendingDatabaseRepairResult(
                DateTimeOffset.UtcNow,
                rolledBack ? "rolled_back" : "failed",
                Applied: false,
                RolledBack: rolledBack,
                rolledBack
                    ? $"{exception.GetType().Name}; the original database generation "
                      + "was restored and the backup was retained."
                    : $"{exception.GetType().Name}; automatic rollback could not be "
                      + "proven. Use the retained backup before retrying.",
                ClassifyDatabaseError(exception),
                manifest?.BackupPath,
                rollbackMainPath);
        }
    }

    private async Task<string> CreateBackupAsync(
        string backupTemporaryPath,
        bool allowRawFallback,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SqliteConnection.ClearAllPools();
            var sourceConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString();
            var destinationConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = backupTemporaryPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                ForeignKeys = true,
                DefaultTimeout = 5
            }.ToString();
            await using var source = new SqliteConnection(sourceConnectionString);
            await using var destination = new SqliteConnection(destinationConnectionString);
            await source.OpenAsync(cancellationToken);
            await SqliteSession.ConfigureAsync(source, cancellationToken);
            await destination.OpenAsync(cancellationToken);
            await SqliteSession.ConfigureAsync(destination, cancellationToken);
            // Microsoft.Data.Sqlite exposes SQLite backup as a synchronous call.
            // It is therefore deliberately isolated in a non-authoritative temp
            // artifact and cancellation is checked immediately afterwards.
            source.BackupDatabase(destination);
            cancellationToken.ThrowIfCancellationRequested();
            return "online";
        }
        catch (Exception exception) when (
            allowRawFallback
            && exception is not OperationCanceledException)
        {
            CleanupDatabaseArtifact(backupTemporaryPath);
            await CopyDatabaseArtifactCancellableAsync(
                _databasePath,
                backupTemporaryPath,
                cancellationToken);
            return "raw_snapshot";
        }
    }

    internal static async Task CopyDatabaseArtifactCancellableAsync(
        string sourcePath,
        string destinationTemporaryPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await CopyFileCancellableAsync(
                sourcePath,
                destinationTemporaryPath,
                cancellationToken);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var sourceSidecar = sourcePath + suffix;
                if (File.Exists(sourceSidecar))
                {
                    await CopyFileCancellableAsync(
                        sourceSidecar,
                        destinationTemporaryPath + suffix,
                        cancellationToken);
                }
            }
        }
        catch
        {
            CleanupDatabaseArtifact(destinationTemporaryPath);
            throw;
        }
    }

    private static async Task CopyFileCancellableAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var destination = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            var buffer = new byte[1024 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(
                    buffer.AsMemory(0, read),
                    cancellationToken);
            }

            await destination.FlushAsync(cancellationToken);
        }
        catch
        {
            TryDeleteFile(destinationPath);
            throw;
        }
    }

    private static string CreateTemporaryArtifactPath(string publishedPath)
    {
        return publishedPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
    }

    private static void PublishDatabaseArtifact(
        string temporaryPath,
        string publishedPath)
    {
        var movedSidecars = new List<string>();
        try
        {
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var temporarySidecar = temporaryPath + suffix;
                if (!File.Exists(temporarySidecar))
                {
                    continue;
                }

                var publishedSidecar = publishedPath + suffix;
                File.Move(temporarySidecar, publishedSidecar, overwrite: false);
                movedSidecars.Add(publishedSidecar);
            }

            // The main database is the authority boundary. It becomes visible
            // only after every captured sidecar is in its final position.
            File.Move(temporaryPath, publishedPath, overwrite: false);
        }
        catch
        {
            foreach (var movedSidecar in movedSidecars)
            {
                TryDeleteFile(movedSidecar);
            }

            throw;
        }
    }

    private static void CleanupDatabaseArtifact(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            TryDeleteFile(path + suffix);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Cleanup of a non-authoritative temporary artifact is best effort;
            // the original failure or cancellation remains the caller's result.
        }
    }

    private static async Task<DatabaseIntegritySnapshot> InspectDatabaseIntegrityAtPathAsync(
        string databasePath,
        bool fullIntegrityCheck,
        CancellationToken cancellationToken,
        Func<string, long>? fileLengthReader = null)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var databaseMetadata = InspectFileMetadata(databasePath, fileLengthReader);
        if (databaseMetadata.Exists is not true)
        {
            return new DatabaseIntegritySnapshot(
                checkedAt,
                "unavailable",
                databaseMetadata.Exists is false
                    ? "database_missing"
                    : databaseMetadata.ErrorCode ?? "database_metadata_unavailable",
                databaseMetadata.Exists is false
                    ? "The database file does not exist."
                    : $"{databaseMetadata.ExceptionType ?? "IOException"}; "
                      + "database metadata could not be read.",
                false,
                databaseMetadata.Length,
                InspectFileMetadata(databasePath + "-wal", fileLengthReader).Length,
                InspectFileMetadata(databasePath + "-shm", fileLengthReader).Length,
                null,
                null,
                null,
                Array.Empty<string>(),
                Array.Empty<string>())
            {
                InspectionLevel = "metadata",
                FullIntegrityCheckPerformed = false
            };
        }

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath(databasePath),
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await SqliteSession.ConfigureAsync(connection, cancellationToken);
            await using (var busy = connection.CreateCommand())
            {
                busy.CommandText = "PRAGMA busy_timeout=500;";
                await busy.ExecuteNonQueryAsync(cancellationToken);
            }

            var schemaVersion = Convert.ToInt32(
                await ExecuteScalarPragmaAsync(
                    connection,
                    "PRAGMA user_version;",
                    cancellationToken));
            var pageCount = Convert.ToInt64(
                await ExecuteScalarPragmaAsync(
                    connection,
                    "PRAGMA page_count;",
                    cancellationToken));
            var freePageCount = Convert.ToInt64(
                await ExecuteScalarPragmaAsync(
                    connection,
                    "PRAGMA freelist_count;",
                    cancellationToken));
            var quick = await ReadCheckAsync(
                connection,
                "PRAGMA quick_check(20);",
                cancellationToken);
            var integrity = fullIntegrityCheck
                ? await ReadCheckAsync(
                    connection,
                    "PRAGMA integrity_check(20);",
                    cancellationToken)
                : Array.Empty<string>();
            var healthy = IsOkay(quick) && (!fullIntegrityCheck || IsOkay(integrity));
            var finalDatabaseMetadata =
                InspectFileMetadata(databasePath, fileLengthReader);
            return new DatabaseIntegritySnapshot(
                checkedAt,
                healthy ? "healthy" : "degraded",
                healthy ? null : "integrity_check_failed",
                healthy
                    ? fullIntegrityCheck
                        ? "SQLite quick_check and integrity_check returned ok."
                        : "SQLite quick_check returned ok; full integrity_check was not requested."
                    : "SQLite reported one or more integrity problems.",
                true,
                finalDatabaseMetadata.Length,
                InspectFileMetadata(databasePath + "-wal", fileLengthReader).Length,
                InspectFileMetadata(databasePath + "-shm", fileLengthReader).Length,
                schemaVersion,
                pageCount,
                freePageCount,
                quick,
                integrity)
            {
                InspectionLevel = fullIntegrityCheck ? "full" : "quick",
                FullIntegrityCheckPerformed = fullIntegrityCheck
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException
                or SqliteException)
        {
            var finalDatabaseMetadata =
                InspectFileMetadata(databasePath, fileLengthReader);
            return new DatabaseIntegritySnapshot(
                checkedAt,
                "unavailable",
                ClassifyDatabaseError(exception),
                $"{exception.GetType().Name}; integrity could not be proven.",
                true,
                finalDatabaseMetadata.Length,
                InspectFileMetadata(databasePath + "-wal", fileLengthReader).Length,
                InspectFileMetadata(databasePath + "-shm", fileLengthReader).Length,
                null,
                null,
                null,
                Array.Empty<string>(),
                Array.Empty<string>())
            {
                InspectionLevel = fullIntegrityCheck ? "full" : "quick",
                FullIntegrityCheckPerformed = false
            };
        }
    }

    private static async Task<object?> ExecuteScalarPragmaAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> ReadCheckAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        var result = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
        }

        return result;
    }

    private static bool IsOkay(IReadOnlyList<string> result)
    {
        return result.Count == 1
            && string.Equals(result[0], "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static FileMetadataSnapshot InspectFileMetadata(
        string path,
        Func<string, long>? fileLengthReader)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                return new FileMetadataSnapshot(
                    Exists: null,
                    Length: null,
                    ErrorCode: "io_error",
                    ExceptionType: nameof(IOException));
            }
        }
        catch (FileNotFoundException)
        {
            return FileMetadataSnapshot.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return FileMetadataSnapshot.Missing;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException)
        {
            return new FileMetadataSnapshot(
                Exists: null,
                Length: null,
                ErrorCode: ClassifyDatabaseError(exception),
                ExceptionType: exception.GetType().Name);
        }

        try
        {
            var length = fileLengthReader is null
                ? new FileInfo(path).Length
                : fileLengthReader(path);
            return new FileMetadataSnapshot(
                Exists: true,
                Length: length,
                ErrorCode: null,
                ExceptionType: null);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException)
        {
            // The attributes lookup already proved that an entry existed. A
            // failure while reading its length is therefore unknown, not zero.
            return new FileMetadataSnapshot(
                Exists: true,
                Length: null,
                ErrorCode: ClassifyDatabaseError(exception),
                ExceptionType: exception.GetType().Name);
        }
    }

    private Task<DatabaseMaintenancePreflight> BuildMaintenancePreflightAsync(
        string operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedOperation = (operation ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedOperation is not DatabaseMaintenanceOperations.Backup
            and not DatabaseMaintenanceOperations.Rebuild
            and not DatabaseMaintenanceOperations.Migration
            and not DatabaseMaintenanceOperations.CjkShadowIndex
            and not DatabaseMaintenanceOperations.Vacuum)
        {
            throw new ArgumentException(
                "Maintenance operation must be backup, rebuild, migration, "
                + "cjk_shadow_index, or vacuum.",
                nameof(operation));
        }

        var directory = Path.GetDirectoryName(_databasePath)!;
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(directory)) ?? directory;
        var databaseMetadata = InspectFileMetadata(_databasePath, fileLengthReader: null);
        var walMetadata = InspectFileMetadata(_databasePath + "-wal", fileLengthReader: null);
        var shmMetadata = InspectFileMetadata(_databasePath + "-shm", fileLengthReader: null);
        if (databaseMetadata.Exists is not true)
        {
            return Task.FromResult(
                BlockedMaintenancePreflight(
                    normalizedOperation,
                    volumeRoot,
                    databaseMetadata.ErrorCode ?? "database_missing",
                    databaseMetadata.Exists is false
                        ? "The database file is missing; maintenance was not attempted."
                        : "The database file metadata could not be read; maintenance was not attempted.",
                    databaseMetadata.Length,
                    null,
                    null));
        }

        if (databaseMetadata.Length is null
            || walMetadata.Length is null
            || shmMetadata.Length is null)
        {
            return Task.FromResult(
                BlockedMaintenancePreflight(
                    normalizedOperation,
                    volumeRoot,
                    "database_size_unknown",
                    "One or more SQLite sidecar sizes could not be read; maintenance "
                    + "was not attempted because its temporary-space requirement cannot be proven.",
                    null,
                    null,
                    null));
        }

        var sourceFootprint = SaturatingAdd(
            databaseMetadata.Length.Value,
            walMetadata.Length.Value,
            shmMetadata.Length.Value);
        var estimatedTemporaryBytes = normalizedOperation switch
        {
            DatabaseMaintenanceOperations.Backup => sourceFootprint,
            // A rebuild retains both the mandatory backup and a candidate until
            // restart applies the atomic swap.
            DatabaseMaintenanceOperations.Rebuild => SaturatingMultiply(sourceFootprint, 2),
            // Schema changes and shadow-index creation can require a substantial
            // WAL/journal while the original generation remains readable.
            DatabaseMaintenanceOperations.Migration => sourceFootprint,
            // Trigram content plus the WAL high-water mark can both approach
            // the source footprint while the old generation remains live.
            DatabaseMaintenanceOperations.CjkShadowIndex =>
                SaturatingMultiply(sourceFootprint, 3),
            // VACUUM builds a replacement image before it can discard free pages.
            DatabaseMaintenanceOperations.Vacuum => SaturatingMultiply(sourceFootprint, 2),
            _ => throw new InvalidOperationException("Validated maintenance operation was lost.")
        };
        var requiredFreeBytes = SaturatingAdd(
            estimatedTemporaryBytes,
            MaintenanceSafetyMarginBytes);

        cancellationToken.ThrowIfCancellationRequested();
        long? availableBytes;
        try
        {
            availableBytes = _availableFreeSpaceReader(directory);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException
                or ArgumentException
                or NotSupportedException)
        {
            availableBytes = null;
        }

        if (availableBytes is null || availableBytes < 0)
        {
            return Task.FromResult(
                BlockedMaintenancePreflight(
                    normalizedOperation,
                    volumeRoot,
                    "disk_space_unknown",
                    "Free space for the target volume could not be read; maintenance "
                    + "was blocked before creating files.",
                    sourceFootprint,
                    estimatedTemporaryBytes,
                    requiredFreeBytes));
        }

        if (availableBytes.Value < requiredFreeBytes)
        {
            return Task.FromResult(
                BlockedMaintenancePreflight(
                    normalizedOperation,
                    volumeRoot,
                    "insufficient_disk_space",
                    "The target volume does not have the conservatively required "
                    + "temporary space; maintenance was blocked before creating files.",
                    sourceFootprint,
                    estimatedTemporaryBytes,
                    requiredFreeBytes,
                    availableBytes));
        }

        return Task.FromResult(
            new DatabaseMaintenancePreflight(
                DateTimeOffset.UtcNow,
                normalizedOperation,
                "ready",
                null,
                "The target volume has enough conservative temporary space for this operation.",
                volumeRoot,
                availableBytes,
                sourceFootprint,
                estimatedTemporaryBytes,
                requiredFreeBytes));
    }

    private static DatabaseMaintenancePreflight BlockedMaintenancePreflight(
        string operation,
        string volumeRoot,
        string errorCode,
        string message,
        long? sourceFootprintBytes,
        long? estimatedTemporaryBytes,
        long? requiredFreeBytes,
        long? availableBytes = null)
    {
        return new DatabaseMaintenancePreflight(
            DateTimeOffset.UtcNow,
            operation,
            "blocked",
            errorCode,
            message,
            volumeRoot,
            availableBytes,
            sourceFootprintBytes ?? 0,
            estimatedTemporaryBytes ?? 0,
            requiredFreeBytes ?? 0);
    }

    private static long? ReadAvailableFreeSpace(string directory)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory));
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        return new DriveInfo(root).AvailableFreeSpace;
    }

    private static long SaturatingAdd(params long[] values)
    {
        long total = 0;
        foreach (var value in values)
        {
            if (value < 0 || total > long.MaxValue - value)
            {
                return long.MaxValue;
            }

            total += value;
        }

        return total;
    }

    private static long SaturatingMultiply(long value, int multiplier)
    {
        if (value < 0 || multiplier < 0 || value > long.MaxValue / multiplier)
        {
            return long.MaxValue;
        }

        return value * multiplier;
    }

    private static async Task<string> ComputeGenerationFingerprintAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // The SHM file contains transient reader marks and is not part of the
        // durable SQLite generation. Hashing it would make a read-only backup
        // invalidate its own pending repair.
        foreach (var suffix in new[] { string.Empty, "-wal" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = databasePath + suffix;
            var marker = Encoding.UTF8.GetBytes(
                suffix + "\0" + (File.Exists(path) ? "1" : "0") + "\0");
            hash.AppendData(marker);
            if (!File.Exists(path))
            {
                continue;
            }

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[1024 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task<string> ComputeFileHashAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task WriteManifestAtomicallyAsync(
        string manifestPath,
        PendingRepairManifest manifest,
        CancellationToken cancellationToken)
    {
        var temporaryPath = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    manifest,
                    cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, manifestPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void ArchivePendingManifest(string manifestPath, string reason)
    {
        try
        {
            if (!File.Exists(manifestPath))
            {
                return;
            }

            var archivePath =
                manifestPath + $".{reason}-"
                + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            File.Move(manifestPath, archivePath, overwrite: false);
        }
        catch
        {
            // Archiving is best-effort evidence preservation. Failure does not
            // justify touching the live database or hiding the primary result.
        }
    }

    private static DatabaseRepairResult FailedRepair(
        string action,
        DatabaseIntegritySnapshot before,
        string errorCode,
        string message,
        string? backupPath = null,
        DatabaseMaintenancePreflight? maintenancePreflight = null)
    {
        return new DatabaseRepairResult(
            DateTimeOffset.UtcNow,
            "failed",
            action,
            DryRun: false,
            Changed: backupPath is not null,
            RestartRequired: false,
            DataLossExpected: false,
            message,
            errorCode,
            backupPath,
            null,
            null,
            before,
            null)
        {
            MaintenancePreflight = maintenancePreflight
        };
    }

    private static PendingDatabaseRepairResult PendingFailure(
        string errorCode,
        string message,
        string? backupPath)
    {
        return new PendingDatabaseRepairResult(
            DateTimeOffset.UtcNow,
            "failed",
            Applied: false,
            RolledBack: false,
            message,
            errorCode,
            backupPath,
            null);
    }

    private static string ClassifyDatabaseError(Exception exception)
    {
        if (exception is UnauthorizedAccessException or SecurityException)
        {
            return "access_denied";
        }

        if (exception is IOException ioException)
        {
            var code = ioException.HResult & 0xFFFF;
            return code switch
            {
                0x27 or 0x70 => "disk_full",
                _ => "io_error"
            };
        }

        if (exception is SqliteException sqliteException)
        {
            return sqliteException.SqliteErrorCode switch
            {
                5 or 6 => "database_locked",
                10 => "database_io_error",
                11 or 26 => "database_corrupt",
                13 => "disk_full",
                14 => "database_open_failed",
                _ => "sqlite_error"
            };
        }

        return "repair_failed";
    }

    private sealed record FileMetadataSnapshot(
        bool? Exists,
        long? Length,
        string? ErrorCode,
        string? ExceptionType)
    {
        public static FileMetadataSnapshot Missing { get; } =
            new(false, 0, null, null);
    }

    private sealed record PendingRepairManifest(
        int Version,
        string DatabasePath,
        string SourceGenerationFingerprint,
        string BackupPath,
        string BackupSha256,
        string CandidatePath,
        string CandidateSha256,
        string BackupKind,
        bool DataLossExpected,
        DateTimeOffset CreatedAt);
}
