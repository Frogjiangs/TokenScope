using System.Security;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Removes message rows and their FTS entries, but intentionally does not
    /// checkpoint, VACUUM, or attempt physical file shrinkage. Physical reclaim
    /// is a separately preflighted operation because it needs temporary space.
    /// </summary>
    public async Task<ContentLogicalPurgeResult> PurgeMessageContentLogicallyAsync(
        DateTimeOffset? olderThan = null,
        CancellationToken cancellationToken = default)
    {
        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            var before = await ReadContentStorageSnapshotAsync(connection, cancellationToken);
            await using (var secureDelete = connection.CreateCommand())
            {
                secureDelete.CommandText = "PRAGMA secure_delete=ON;";
                await secureDelete.ExecuteNonQueryAsync(cancellationToken);
            }

            long deleted;
            await using (var transaction = connection.BeginTransaction(deferred: false))
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = olderThan is null
                    ? "DELETE FROM messages;"
                    : "DELETE FROM messages WHERE observed_at < $cutoff;";
                if (olderThan is not null)
                {
                    AddParameter(command, "$cutoff", olderThan.Value.UtcDateTime.ToString("O"));
                }

                deleted = await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            var after = await ReadContentStorageSnapshotAsync(connection, cancellationToken);
            return new ContentLogicalPurgeResult(
                DateTimeOffset.UtcNow,
                deleted > 0 ? "deleted" : "empty",
                deleted,
                deleted > 0 && (after.EstimatedReclaimableBytes ?? 0) > 0,
                deleted > 0
                    ? "Content rows and search-index entries were logically deleted. "
                      + "Physical storage reclaim was not run."
                    : "No matching content rows existed; physical storage reclaim was not run.",
                before,
                after);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    /// <summary>
    /// Performs the explicitly requested physical reclaim stage after a
    /// successful disk-space preflight. This method never deletes message rows.
    /// </summary>
    public async Task<ContentStorageReclaimResult> ReclaimContentStorageAsync(
        CancellationToken cancellationToken = default)
    {
        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            var before = await ReadContentStorageSnapshotAsync(connection, cancellationToken);
            if ((before.FreePageCount ?? 0) == 0)
            {
                return new ContentStorageReclaimResult(
                    DateTimeOffset.UtcNow,
                    "not_needed",
                    Changed: false,
                    "No SQLite free pages were reported; VACUUM was not run and no disk-space preflight was needed.",
                    null,
                    CreateNotRequiredVacuumPreflight(before),
                    before,
                    before);
            }

            var preflight = await GetMaintenancePreflightAsync(
                DatabaseMaintenanceOperations.Vacuum,
                cancellationToken);
            if (!preflight.IsReady)
            {
                return new ContentStorageReclaimResult(
                    DateTimeOffset.UtcNow,
                    "blocked",
                    Changed: false,
                    preflight.Message,
                    preflight.ErrorCode,
                    preflight,
                    before,
                    null);
            }

            try
            {
                await using (var checkpoint = connection.CreateCommand())
                {
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    await checkpoint.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var vacuum = connection.CreateCommand())
                {
                    vacuum.CommandText = "VACUUM;";
                    await vacuum.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var optimize = connection.CreateCommand())
                {
                    optimize.CommandText = "PRAGMA optimize;";
                    await optimize.ExecuteNonQueryAsync(cancellationToken);
                }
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
                return new ContentStorageReclaimResult(
                    DateTimeOffset.UtcNow,
                    "failed",
                    Changed: false,
                    "Physical reclaim failed; message rows were not deleted by this operation.",
                    ClassifyDatabaseError(exception),
                    preflight,
                    before,
                    null);
            }

            var after = await ReadContentStorageSnapshotAsync(connection, cancellationToken);
            var changed = after.DatabaseBytes < before.DatabaseBytes
                || after.WalBytes < before.WalBytes
                || (after.FreePageCount ?? long.MaxValue) < (before.FreePageCount ?? long.MaxValue);
            return new ContentStorageReclaimResult(
                DateTimeOffset.UtcNow,
                "reclaimed",
                changed,
                "Physical reclaim completed after the separate logical-deletion stage.",
                null,
                preflight,
                before,
                after);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    private async Task<ContentStorageSnapshot> ReadContentStorageSnapshotAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        long count;
        DateTimeOffset? oldest;
        DateTimeOffset? newest;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT COUNT(*), MIN(observed_at), MAX(observed_at)
                FROM messages
                WHERE quality_epoch = $quality_epoch;
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            count = reader.GetInt64(0);
            oldest = reader.IsDBNull(1) ? null : DateTimeOffset.Parse(reader.GetString(1));
            newest = reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2));
        }

        var pageCount = await ReadPragmaLongAsync(
            connection,
            "PRAGMA page_count;",
            cancellationToken);
        var freePageCount = await ReadPragmaLongAsync(
            connection,
            "PRAGMA freelist_count;",
            cancellationToken);
        var pageSize = await ReadPragmaLongAsync(
            connection,
            "PRAGMA page_size;",
            cancellationToken);
        var databaseBytes = File.Exists(_databasePath) ? new FileInfo(_databasePath).Length : 0;
        var walPath = _databasePath + "-wal";
        var walBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        var reclaimable = freePageCount is > 0 && pageSize is > 0
            ? SaturatingMultiply(freePageCount.Value, checked((int)Math.Min(pageSize.Value, int.MaxValue)))
            : 0;
        return new ContentStorageSnapshot(
            DateTimeOffset.UtcNow,
            count,
            oldest,
            newest,
            databaseBytes,
            walBytes)
        {
            PageCount = pageCount,
            FreePageCount = freePageCount,
            EstimatedReclaimableBytes = reclaimable
        };
    }

    private DatabaseMaintenancePreflight CreateNotRequiredVacuumPreflight(
        ContentStorageSnapshot snapshot)
    {
        var directory = Path.GetDirectoryName(_databasePath) ?? AppContext.BaseDirectory;
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(directory)) ?? directory;
        return new DatabaseMaintenancePreflight(
            DateTimeOffset.UtcNow,
            DatabaseMaintenanceOperations.Vacuum,
            "not_required",
            null,
            "No SQLite free pages were reported, so physical reclaim does not require a disk-space preflight.",
            volumeRoot,
            null,
            SaturatingAdd(snapshot.DatabaseBytes, snapshot.WalBytes),
            EstimatedTemporaryBytes: 0,
            RequiredFreeBytes: 0);
    }

    private static async Task<long?> ReadPragmaLongAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null || value is DBNull ? null : Convert.ToInt64(value);
    }
}
