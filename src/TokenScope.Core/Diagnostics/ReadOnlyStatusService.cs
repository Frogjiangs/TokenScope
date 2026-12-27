using System.Buffers.Binary;
using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Diagnostics;

/// <summary>
/// Reads bounded database metadata through a read-only SQLite connection.
/// This service deliberately does not depend on <see cref="TelemetryRepository"/>
/// so callers cannot initialize, migrate, repair, or create a database.
/// </summary>
public sealed class ReadOnlyStatusService
{
    private const long CurrentExpectedRequiredContracts = 48;

    private static readonly byte[] SqliteHeaderSignature =
        Encoding.ASCII.GetBytes("SQLite format 3\0");

    private readonly Func<string, SqliteConnection> _connectionFactory;
    private readonly TimeProvider _timeProvider;
    private readonly Action? _beforeConnectionOpen;

    public ReadOnlyStatusService(TimeProvider? timeProvider = null)
        : this(CreateReadOnlyConnection, timeProvider, null)
    {
    }

    internal ReadOnlyStatusService(
        Func<string, SqliteConnection> connectionFactory,
        TimeProvider? timeProvider = null,
        Action? beforeConnectionOpen = null)
    {
        _connectionFactory = connectionFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _beforeConnectionOpen = beforeConnectionOpen;
    }

    public async Task<ReadOnlyStatusDocument> InspectAsync(
        string databasePath,
        ReadOnlyInspectionLevel inspection,
        CancellationToken cancellationToken = default)
    {
        var result = await InspectDatabaseAsync(databasePath, inspection, cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
            return result with { DiagnosticWrites = RuntimeDiagnosticPublisher.Read(directory) };
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Preserve the database's existing disposition for an invalid location.
            return result;
        }
    }

    private async Task<ReadOnlyStatusDocument> InspectDatabaseAsync(
        string databasePath,
        ReadOnlyInspectionLevel inspection,
        CancellationToken cancellationToken)
    {
        var checkedAt = _timeProvider.GetUtcNow();
        var command = inspection == ReadOnlyInspectionLevel.Metadata
            ? "status"
            : "doctor";
        FileMetadata metadata;
        try
        {
            metadata = ReadFileMetadata(databasePath);
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_access_denied");
        }
        catch (IOException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_io_failed");
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_location_invalid");
        }

        if (!metadata.Exists)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_missing");
        }

        FileStream sourceGuard;
        try
        {
            sourceGuard = new FileStream(
                databasePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_access_denied",
                metadata);
        }
        catch (IOException)
        {
            // Another process holds the database open. With a non-empty WAL it
            // is a live writer: fail closed with the header-only result instead
            // of reading a main file that lacks the WAL's committed pages.
            try
            {
                var liveWal = await TryCreateLiveWalResultAsync(
                    databasePath,
                    command,
                    inspection,
                    checkedAt,
                    metadata,
                    cancellationToken);
                if (liveWal is not null)
                {
                    return liveWal;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
            }

            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_busy",
                metadata);
        }

        SnapshotDirectoryLease snapshotLease;
        try
        {
            using (sourceGuard)
            {
                // No other process can open the database while the exclusive
                // guard is held, so the main file and a leftover WAL (for
                // example after a crash or power loss) form one consistent
                // state. Both are copied; SQLite replays the WAL on the
                // private copy only. Nothing in the data directory is written.
                _beforeConnectionOpen?.Invoke();
                var walPath = databasePath + "-wal";
                snapshotLease = await CreateSnapshotAsync(
                    sourceGuard,
                    ReadSidecarState(databasePath).WalBytes > 0 ? walPath : null,
                    cancellationToken);
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_access_denied",
                metadata);
        }
        catch (IOException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_io_failed",
                metadata);
        }

        using var snapshot = snapshotLease;
        try
        {
            await using var connection = _connectionFactory(snapshot.DatabasePath);
            await connection.OpenAsync(cancellationToken);
            await SqliteSession.ConfigureAsync(connection, cancellationToken);

            var schemaVersion = checked(
                (int)await ExecuteScalarInt64Async(
                    connection,
                    "PRAGMA user_version;",
                    cancellationToken));
            if (schemaVersion > TelemetryRepository.CurrentSchemaVersion)
            {
                return CreateDocument(
                    command,
                    inspection,
                    "incompatible",
                    "schema_newer_than_supported",
                    checkedAt,
                    schemaVersion,
                    CountsForFile(metadata),
                    metadata,
                    NotRunIntegrity());
            }

            if (schemaVersion <= 0)
            {
                return CreateDocument(
                    command,
                    inspection,
                    "incompatible",
                    "schema_missing_or_unsupported",
                    checkedAt,
                    schemaVersion,
                    CountsForFile(metadata),
                    metadata,
                    NotRunIntegrity());
            }

            var pages = await ExecuteScalarInt64Async(
                connection,
                "PRAGMA page_count;",
                cancellationToken);
            var freePages = await ExecuteScalarInt64Async(
                connection,
                "PRAGMA freelist_count;",
                cancellationToken);
            var objectCounts = await ReadObjectCountsAsync(
                connection,
                schemaVersion,
                cancellationToken);
            var counts = new ReadOnlyDatabaseCounts(
                metadata.Bytes,
                pages,
                freePages,
                objectCounts.Tables,
                objectCounts.Indexes,
                objectCounts.RequiredContracts,
                objectCounts.ExpectedRequiredContracts);

            if (objectCounts.RequiredContracts
                != objectCounts.ExpectedRequiredContracts)
            {
                return CreateDocument(
                    command,
                    inspection,
                    "incompatible",
                    "required_contract_invalid",
                    checkedAt,
                    schemaVersion,
                    counts,
                    metadata,
                    NotRunIntegrity());
            }

            var integrity = inspection == ReadOnlyInspectionLevel.Metadata
                ? NotRunIntegrity()
                : await InspectIntegrityAsync(
                    connection,
                    inspection,
                    cancellationToken);
            if (integrity.Performed
                && !string.Equals(
                    integrity.State,
                    "healthy",
                    StringComparison.Ordinal))
            {
                return CreateDocument(
                    command,
                    inspection,
                    "unavailable",
                    "integrity_check_failed",
                    checkedAt,
                    schemaVersion,
                    counts,
                    metadata,
                    integrity);
            }

            var requiresUpgrade = schemaVersion
                < TelemetryRepository.CurrentSchemaVersion;
            return CreateDocument(
                command,
                inspection,
                requiresUpgrade ? "degraded" : "healthy",
                requiresUpgrade ? "schema_upgrade_required" : "ok",
                checkedAt,
                schemaVersion,
                counts,
                metadata,
                integrity);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_access_denied",
                metadata);
        }
        catch (SqliteException exception)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                ClassifySqliteFailure(exception),
                metadata);
        }
        catch (IOException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_io_failed",
                metadata);
        }
        catch (OverflowException)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "schema_value_invalid",
                metadata);
        }
    }

    /// <summary>
    /// Opens a private snapshot copy read-only. The copy carries the WAL when
    /// the source had one, so the connection must not be immutable: an
    /// immutable open ignores the WAL and silently reads stale pages.
    /// </summary>
    internal static SqliteConnection CreateReadOnlyConnection(string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        return new SqliteConnection(connectionString);
    }

    private static FileMetadata ReadFileMetadata(string databasePath)
    {
        try
        {
            var attributes = File.GetAttributes(databasePath);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new IOException("The database location is not a file.");
            }
        }
        catch (FileNotFoundException)
        {
            return FileMetadata.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return FileMetadata.Missing;
        }

        var info = new FileInfo(databasePath);
        info.Refresh();
        return new FileMetadata(
            true,
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    private static SidecarState ReadSidecarState(string databasePath) =>
        new(
            ReadOptionalFileLength(databasePath + "-wal"),
            ReadOptionalFileLength(databasePath + "-shm"));

    private static async Task<SnapshotDirectoryLease> CreateSnapshotAsync(
        FileStream source,
        string? walPath,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"tokenscope-read-only-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var lease = new SnapshotDirectoryLease(directory);
        try
        {
            source.Position = 0;
            await using var destination = new FileStream(
                lease.DatabasePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await source.CopyToAsync(destination, cancellationToken);
            await destination.FlushAsync(cancellationToken);
            if (walPath is not null)
            {
                await using var wal = new FileStream(
                    walPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var walCopy = new FileStream(
                    lease.DatabasePath + "-wal",
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await wal.CopyToAsync(walCopy, cancellationToken);
                await walCopy.FlushAsync(cancellationToken);
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static async Task<ReadOnlyStatusDocument?> TryCreateLiveWalResultAsync(
        string databasePath,
        string command,
        ReadOnlyInspectionLevel inspection,
        DateTimeOffset checkedAt,
        FileMetadata metadata,
        CancellationToken cancellationToken)
    {
        var sidecars = ReadSidecarState(databasePath);
        if (sidecars.WalBytes <= 0)
        {
            return null;
        }

        var headerVersion = await ReadHeaderSchemaVersionAsync(
            databasePath,
            cancellationToken);
        if (headerVersion is null)
        {
            return Unavailable(
                command,
                inspection,
                checkedAt,
                "database_corrupt",
                metadata);
        }

        return CreateDocument(
            command,
            inspection,
            inspection == ReadOnlyInspectionLevel.Metadata
                ? "degraded"
                : "unavailable",
            inspection == ReadOnlyInspectionLevel.Metadata
                ? "live_wal_zero_write_limited"
                : "live_wal_requires_quiescent_database",
            checkedAt,
            headerVersion,
            CountsForFile(metadata),
            metadata,
            NotRunIntegrity());
    }

    private static long ReadOptionalFileLength(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new IOException("A database sidecar is not a file.");
            }

            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
        catch (DirectoryNotFoundException)
        {
            return 0;
        }
    }

    private static async Task<int?> ReadHeaderSchemaVersionAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        var header = new byte[64];
        await using var stream = new FileStream(
            databasePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: header.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var offset = 0;
        while (offset < header.Length)
        {
            var read = await stream.ReadAsync(
                header.AsMemory(offset),
                cancellationToken);
            if (read == 0)
            {
                return null;
            }

            offset += read;
        }

        if (!header.AsSpan(0, SqliteHeaderSignature.Length)
                .SequenceEqual(SqliteHeaderSignature))
        {
            return null;
        }

        return BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(60, 4));
    }

    private static async Task<long> ExecuteScalarInt64Async(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(
            value,
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<ObjectCounts> ReadObjectCountsAsync(
        SqliteConnection connection,
        int schemaVersion,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                SUM(CASE WHEN type = 'table' AND name NOT LIKE 'sqlite_%' THEN 1 ELSE 0 END),
                SUM(CASE WHEN type = 'index' AND name NOT LIKE 'sqlite_%' THEN 1 ELSE 0 END)
            FROM sqlite_schema;
            """;
        long tables;
        long indexes;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new ObjectCounts(
                    0,
                    0,
                    0,
                    schemaVersion >= 12
                        ? CurrentExpectedRequiredContracts
                        : LegacyExpectedRequiredContracts);
            }

            tables = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
            indexes = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
        }

        var requiredContracts = await ReadRequiredContractsAsync(
            connection,
            schemaVersion,
            cancellationToken);
        return new ObjectCounts(
            tables,
            indexes,
            requiredContracts.Observed,
            requiredContracts.Expected);
    }

    private const long LegacyExpectedRequiredContracts = 9;

    private static async Task<RequiredContractCounts> ReadRequiredContractsAsync(
        SqliteConnection connection,
        int schemaVersion,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = schemaVersion >= 12
            ?
            """
            WITH expected(kind, object_type, object_name, member_name) AS (
                VALUES
                    ('column', 'table', 'sessions', 'provider'),
                    ('column', 'table', 'sessions', 'session_id'),
                    ('column', 'table', 'sessions', 'last_event_at'),
                    ('column', 'table', 'sessions', 'quality_epoch'),
                    ('column', 'table', 'token_samples', 'event_key'),
                    ('column', 'table', 'token_samples', 'logical_event_key'),
                    ('column', 'table', 'token_samples', 'observed_at'),
                    ('column', 'table', 'token_samples', 'delta_total_tokens'),
                    ('column', 'table', 'token_samples', 'quality_epoch'),
                    ('column', 'table', 'quota_samples', 'event_key'),
                    ('column', 'table', 'quota_samples', 'observed_at'),
                    ('column', 'table', 'quota_samples', 'used_percent'),
                    ('column', 'table', 'quota_samples', 'source'),
                    ('column', 'table', 'quota_samples', 'fetched_at'),
                    ('column', 'table', 'quota_samples', 'quality_epoch'),
                    ('column', 'table', 'source_diagnostics', 'source_id'),
                    ('column', 'table', 'source_diagnostics', 'state'),
                    ('column', 'table', 'source_diagnostics', 'last_attempt_at'),
                    ('column', 'table', 'source_diagnostics', 'last_success_at'),
                    ('column', 'table', 'source_observations', 'quality_epoch'),
                    ('column', 'table', 'source_observations', 'observation_id'),
                    ('column', 'table', 'source_observations', 'source_instance_id'),
                    ('column', 'table', 'source_observations', 'source_position'),
                    ('column', 'table', 'source_observations', 'parser_contract_id'),
                    ('column', 'table', 'canonical_token_events', 'quality_epoch'),
                    ('column', 'table', 'canonical_token_events', 'accounting_contract_id'),
                    ('column', 'table', 'canonical_token_events', 'canonical_event_id'),
                    ('column', 'table', 'canonical_token_events', 'owner_thread_id'),
                    ('column', 'table', 'canonical_token_events', 'status'),
                    ('column', 'table', 'event_evidence', 'quality_epoch'),
                    ('column', 'table', 'event_evidence', 'accounting_contract_id'),
                    ('column', 'table', 'event_evidence', 'canonical_event_id'),
                    ('column', 'table', 'event_evidence', 'observation_id'),
                    ('column', 'table', 'event_evidence', 'relation'),
                    ('column', 'table', 'quota_sample_admissions', 'event_key'),
                    ('column', 'table', 'quota_sample_admissions', 'account_scope_hash'),
                    ('column', 'table', 'quota_sample_admissions', 'account_scope_source'),
                    ('column', 'table', 'quota_sample_admissions', 'admission_state'),
                    ('column', 'table', 'quota_sample_admissions', 'reason_code'),
                    ('column', 'table', 'metering_anomalies', 'quality_epoch'),
                    ('column', 'table', 'metering_anomalies', 'anomaly_code'),
                    ('column', 'table', 'metering_anomalies', 'aggregation_key'),
                    ('column', 'table', 'metering_anomalies', 'occurrences'),
                    ('object', 'view', 'admitted_quota_samples_v12', 'quota_sample_admissions'),
                    ('object', 'view', 'canonical_exact_token_events', 'event_evidence'),
                    ('object', 'trigger', 'quota_samples_v12_pending_ai', 'quota_sample_admissions'),
                    ('object', 'trigger', 'source_observations_v12_bounds_bi', 'source_observation_v12_bounds'),
                    ('object', 'trigger', 'canonical_token_events_contract_bi', 'canonical_accounting_contract_mismatch')
            ), validated AS (
                SELECT
                    CASE
                        WHEN expected.kind = 'column' THEN EXISTS (
                            SELECT 1
                            FROM pragma_table_info(expected.object_name) AS columns
                            WHERE columns.name = expected.member_name
                        )
                        ELSE EXISTS (
                            SELECT 1
                            FROM sqlite_schema AS schema
                            WHERE schema.type = expected.object_type
                              AND schema.name = expected.object_name
                              AND instr(
                                  lower(COALESCE(schema.sql, '')),
                                  lower(expected.member_name)) > 0
                        )
                    END AS valid
                FROM expected
            )
            SELECT COUNT(*), COALESCE(SUM(valid), 0)
            FROM validated;
            """
            :
            """
            WITH expected(table_name, column_name) AS (
                VALUES
                    ('sessions', 'provider'),
                    ('sessions', 'session_id'),
                    ('sessions', 'last_event_at'),
                    ('token_samples', 'event_key'),
                    ('token_samples', 'observed_at'),
                    ('quota_samples', 'event_key'),
                    ('quota_samples', 'observed_at'),
                    ('source_diagnostics', 'source_id'),
                    ('source_diagnostics', 'state')
            ), validated AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pragma_table_info(expected.table_name) AS columns
                    WHERE columns.name = expected.column_name
                ) AS valid
                FROM expected
            )
            SELECT COUNT(*), COALESCE(SUM(valid), 0)
            FROM validated;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new RequiredContractCounts(
                0,
                schemaVersion >= 12
                    ? CurrentExpectedRequiredContracts
                    : LegacyExpectedRequiredContracts);
        }

        return new RequiredContractCounts(
            reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
            reader.IsDBNull(0)
                ? schemaVersion >= 12
                    ? CurrentExpectedRequiredContracts
                    : LegacyExpectedRequiredContracts
                : reader.GetInt64(0));
    }

    private static async Task<ReadOnlyIntegrityStatus> InspectIntegrityAsync(
        SqliteConnection connection,
        ReadOnlyInspectionLevel inspection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = inspection == ReadOnlyInspectionLevel.Full
            ? "PRAGMA integrity_check;"
            : "PRAGMA quick_check(1);";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        long resultCount = 0;
        var healthy = true;
        while (await reader.ReadAsync(cancellationToken))
        {
            resultCount++;
            healthy &= !reader.IsDBNull(0)
                && string.Equals(
                    reader.GetString(0),
                    "ok",
                    StringComparison.OrdinalIgnoreCase);
        }

        return new ReadOnlyIntegrityStatus(
            true,
            healthy && resultCount == 1 ? "healthy" : "failed",
            healthy && resultCount == 1 ? "ok" : "integrity_result_invalid",
            resultCount);
    }

    private static ReadOnlyIntegrityStatus NotRunIntegrity() =>
        new(false, "not_run", "not_requested", null);

    private static string ClassifySqliteFailure(SqliteException exception) =>
        exception.SqliteErrorCode switch
        {
            8 or 14 or 23 => "database_access_denied",
            11 or 26 => "database_corrupt",
            5 or 6 => "database_busy",
            10 or 13 => "database_io_failed",
            _ => "database_unavailable"
        };

    private static ReadOnlyStatusDocument Unavailable(
        string command,
        ReadOnlyInspectionLevel inspection,
        DateTimeOffset checkedAt,
        string code,
        FileMetadata? metadata = null) =>
        CreateDocument(
            command,
            inspection,
            "unavailable",
            code,
            checkedAt,
            null,
            metadata is null
                ? EmptyCounts()
                : CountsForFile(metadata.Value),
            metadata ?? FileMetadata.Missing,
            NotRunIntegrity());

    private static ReadOnlyStatusDocument CreateDocument(
        string command,
        ReadOnlyInspectionLevel inspection,
        string state,
        string code,
        DateTimeOffset checkedAt,
        int? schemaVersion,
        ReadOnlyDatabaseCounts counts,
        FileMetadata metadata,
        ReadOnlyIntegrityStatus integrity) =>
        new(
            ReadOnlyStatusDocument.ContractName,
            ReadOnlyStatusDocument.CurrentContractVersion,
            command,
            true,
            inspection.ToString().ToLowerInvariant(),
            state,
            code,
            checkedAt,
            new ReadOnlyDatabaseVersion(
                TelemetryRepository.CurrentSchemaVersion,
                schemaVersion),
            counts,
            new ReadOnlyDatabaseTimes(metadata.LastWriteAt),
            integrity);

    private static ReadOnlyDatabaseCounts EmptyCounts() =>
        new(
            null,
            null,
            null,
            null,
            null,
            null,
            CurrentExpectedRequiredContracts);

    private static ReadOnlyDatabaseCounts CountsForFile(FileMetadata metadata) =>
        new(
            metadata.Bytes,
            null,
            null,
            null,
            null,
            null,
            CurrentExpectedRequiredContracts);

    private readonly record struct FileMetadata(
        bool Exists,
        long? Bytes,
        DateTimeOffset? LastWriteAt)
    {
        public static FileMetadata Missing => new(false, null, null);
    }

    private readonly record struct SidecarState(
        long WalBytes,
        long ShmBytes);

    private sealed class SnapshotDirectoryLease : IDisposable
    {
        private readonly string _directory;
        private bool _disposed;

        public SnapshotDirectoryLease(string directory)
        {
            _directory = directory;
            DatabasePath = Path.Combine(directory, "tokenscope.db");
        }

        public string DatabasePath { get; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }

    private readonly record struct ObjectCounts(
        long Tables,
        long Indexes,
        long RequiredContracts,
        long ExpectedRequiredContracts);

    private readonly record struct RequiredContractCounts(
        long Observed,
        long Expected);
}
