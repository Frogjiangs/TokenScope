using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Configuration;
using TokenScope.Core.IO;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Accounting;

public sealed record AccountingRebuildCommandResult(
    bool Handled,
    int ExitCode);

internal sealed record AccountingRebuildPlanTestHooks(
    Func<string, CancellationToken, Task>? AfterSourceFingerprintVerifiedAsync = null,
    Func<string, CancellationToken, Task>? BeforeFinalManifestPublishAsync = null);

public static class AccountingRebuildPlanCommand
{
    public const int ValidationExitCode = 2;
    public const int SourceChangedExitCode = 3;
    public const int OperationalFailureExitCode = 5;

    private const string CommandName = "accounting-rebuild";
    private const string PlanPhase = "plan";
    private const string CompleteSourceScopeAttestation =
        "complete_codex_active_and_archive_copy";
    private const string ActiveOnlyScopeProof = "active_only";
    private const string CanonicalRootsScopeProof = "canonical_roots";
    private const string OperatorAttestedScopeProof =
        "operator_attested_frozen_copy";
    private const string UnattestedCopyScopeProof =
        "unattested_frozen_copy";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<AccountingRebuildCommandResult> TryRunAsync(
        string[] arguments,
        TextWriter standardOutput,
        TextWriter standardError,
        CancellationToken cancellationToken = default)
    {
        return await TryRunAsync(
            arguments,
            standardOutput,
            standardError,
            testHooks: null,
            cancellationToken);
    }

    internal static async Task<AccountingRebuildCommandResult> TryRunAsync(
        string[] arguments,
        TextWriter standardOutput,
        TextWriter standardError,
        AccountingRebuildPlanTestHooks? testHooks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        _ = standardError;

        if (arguments.Length == 0
            || !string.Equals(
                arguments[0],
                CommandName,
                StringComparison.OrdinalIgnoreCase))
        {
            return new AccountingRebuildCommandResult(
                Handled: false,
                ExitCode: 0);
        }

        if (arguments.Length >= 2
            && string.Equals(
                arguments[1],
                "build",
                StringComparison.OrdinalIgnoreCase))
        {
            return await AccountingShadowRebuildCommand.TryRunAsync(
                arguments,
                standardOutput,
                standardError,
                cancellationToken);
        }

        AccountingRebuildPlanOptions options;
        try
        {
            options = Parse(arguments);
        }
        catch (AccountingRebuildValidationException exception)
        {
            await WriteEventAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_plan_error",
                    implementedPhase = PlanPhase,
                    exitCode = ValidationExitCode,
                    errorCode = exception.ErrorCode,
                    message = exception.Message
                });
            return new AccountingRebuildCommandResult(
                Handled: true,
                ExitCode: ValidationExitCode);
        }

        await WriteEventAsync(
            standardOutput,
            new
                {
                    eventName = "accounting_rebuild_plan_started",
                    implementedPhase = PlanPhase,
                    sourceDatabase = options.SourceDatabase,
                    sessionsRoot = options.SessionsRoot,
                    archiveRoot = options.ArchiveRoot,
                    identitySessionsRoot =
                        options.IdentitySessionsRoot,
                    identityArchiveRoot =
                        options.IdentityArchiveRoot,
                    sourceScopeProof = options.SourceScopeProof,
                    workDirectory = options.WorkDirectory
                });

        try
        {
            var result = await ExecuteAsync(
                options,
                testHooks,
                cancellationToken);
            try
            {
                await WriteEventAsync(
                    standardOutput,
                    new
                    {
                        eventName = "accounting_rebuild_plan_completed",
                        implementedPhase = PlanPhase,
                        status = "planned",
                        result.SourceFileCount,
                        result.SchemaVersion,
                        result.SourceDatabaseSha256,
                        result.BackupSha256,
                        result.SourceManifestSha256,
                        result.RebuildManifestSha256,
                        result.BackupPath,
                        result.SourceManifestPath,
                        result.RebuildManifestPath
                    });
            }
            catch (Exception exception) when (IsOutputFailure(exception))
            {
                // The manifest rename is the commit point. A broken diagnostic
                // sink cannot turn an already committed plan into a failure.
            }

            return new AccountingRebuildCommandResult(
                Handled: true,
                ExitCode: 0);
        }
        catch (AccountingRebuildSourceChangedException exception)
        {
            await WriteEventAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_plan_error",
                    implementedPhase = PlanPhase,
                    exitCode = SourceChangedExitCode,
                    errorCode = "source_changed",
                    message = exception.Message,
                    workDirectory = options.WorkDirectory,
                    workDirectoryRetained = Directory.Exists(options.WorkDirectory),
                    retryRequiresNewWorkDirectory = true
                });
            return new AccountingRebuildCommandResult(
                Handled: true,
                ExitCode: SourceChangedExitCode);
        }
        catch (OperationCanceledException exception)
        {
            await WriteEventAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_plan_error",
                    implementedPhase = PlanPhase,
                    exitCode = OperationalFailureExitCode,
                    errorCode = "canceled",
                    message = "The accounting rebuild plan was canceled before commit.",
                    detail = exception.Message,
                    workDirectory = options.WorkDirectory,
                    workDirectoryRetained = Directory.Exists(options.WorkDirectory),
                    retryRequiresNewWorkDirectory = true
                });
            return new AccountingRebuildCommandResult(
                Handled: true,
                ExitCode: OperationalFailureExitCode);
        }
        catch (Exception exception) when (IsOperationalFailure(exception))
        {
            await WriteEventAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_plan_error",
                    implementedPhase = PlanPhase,
                    exitCode = OperationalFailureExitCode,
                    errorCode = "operational_failure",
                    failureType = exception.GetType().Name,
                    message = "The accounting rebuild plan could not be captured.",
                    detail = exception.Message,
                    workDirectory = options.WorkDirectory,
                    workDirectoryRetained = Directory.Exists(options.WorkDirectory),
                    retryRequiresNewWorkDirectory = true
                });
            return new AccountingRebuildCommandResult(
                Handled: true,
                ExitCode: OperationalFailureExitCode);
        }
    }

    private static AccountingRebuildPlanOptions Parse(
        IReadOnlyList<string> arguments)
    {
        if (arguments.Count < 2)
        {
            throw Validation(
                "missing_phase",
                "accounting-rebuild requires the explicit 'plan' phase.");
        }

        if (!string.Equals(
                arguments[1],
                PlanPhase,
                StringComparison.OrdinalIgnoreCase))
        {
            var knownButUnimplemented = arguments[1] is "build" or "verify" or "stage";
            throw Validation(
                knownButUnimplemented
                    ? "not_implemented"
                    : "unknown_phase",
                knownButUnimplemented
                    ? $"The '{arguments[1]}' phase is not implemented; only 'plan' is available."
                    : $"Unknown accounting-rebuild phase '{arguments[1]}'.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 2; index < arguments.Count; index++)
        {
            var key = arguments[index];
            if (key is not "--source-db"
                and not "--sessions-root"
                and not "--archive-root"
                and not "--identity-sessions-root"
                and not "--identity-archive-root"
                and not "--source-scope-attestation"
                and not "--work-dir")
            {
                throw Validation(
                    key.StartsWith("--", StringComparison.Ordinal)
                        ? "unknown_option"
                        : "unexpected_argument",
                    $"Unexpected accounting-rebuild plan argument '{key}'.");
            }

            if (!values.TryAdd(key, string.Empty))
            {
                throw Validation(
                    "duplicate_option",
                    $"The option '{key}' may be specified only once.");
            }

            if (index + 1 >= arguments.Count
                || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw Validation(
                    "missing_option_value",
                    $"The option '{key}' requires a value.");
            }

            var value = arguments[++index];
            if (string.IsNullOrWhiteSpace(value))
            {
                throw Validation(
                    "empty_option_value",
                    $"The option '{key}' requires a nonempty value.");
            }

            values[key] = value;
        }

        var sourceDatabase = RequireAbsolutePath(values, "--source-db");
        var sessionsRoot = RequireAbsolutePath(values, "--sessions-root");
        var archiveRoot = values.TryGetValue(
            "--archive-root",
            out _)
            ? RequireAbsolutePath(values, "--archive-root")
            : null;
        var identitySessionsRoot = values.TryGetValue(
            "--identity-sessions-root",
            out _)
            ? RequireAbsolutePath(
                values,
                "--identity-sessions-root")
            : sessionsRoot;
        var identityArchiveRoot = archiveRoot is null
            ? null
            : values.TryGetValue("--identity-archive-root", out _)
                ? RequireAbsolutePath(
                    values,
                    "--identity-archive-root")
                : GetDefaultIdentityArchiveRoot(identitySessionsRoot);
        if (archiveRoot is null
            && values.ContainsKey("--identity-archive-root"))
        {
            throw Validation(
                "identity_archive_without_archive",
                "--identity-archive-root requires --archive-root.");
        }

        var sourceScopeAttestation = values.TryGetValue(
            "--source-scope-attestation",
            out var suppliedAttestation)
            ? suppliedAttestation
            : null;
        if (sourceScopeAttestation is not null
            && !string.Equals(
                sourceScopeAttestation,
                CompleteSourceScopeAttestation,
                StringComparison.Ordinal))
        {
            throw Validation(
                "invalid_source_scope_attestation",
                $"--source-scope-attestation must be exactly '{CompleteSourceScopeAttestation}'.");
        }

        if (archiveRoot is null && sourceScopeAttestation is not null)
        {
            throw Validation(
                "source_scope_attestation_without_archive",
                "--source-scope-attestation requires --archive-root.");
        }

        var workDirectory = RequireAbsolutePath(values, "--work-dir");

        if (!File.Exists(sourceDatabase))
        {
            throw Validation(
                "source_database_missing",
                "The source database must be an existing file.");
        }

        if (!Directory.Exists(sessionsRoot))
        {
            throw Validation(
                "sessions_root_missing",
                "The sessions root must be an existing directory.");
        }

        if (archiveRoot is not null && !Directory.Exists(archiveRoot))
        {
            throw Validation(
                "archive_root_missing",
                "The archive root must be an existing directory when specified.");
        }

        if (!Directory.Exists(identitySessionsRoot))
        {
            throw Validation(
                "identity_sessions_root_missing",
                "The identity sessions root must be an existing directory.");
        }

        if (identityArchiveRoot is not null
            && !Directory.Exists(identityArchiveRoot))
        {
            throw Validation(
                "identity_archive_root_missing",
                "The identity archive root must be an existing directory when an archive source is specified.");
        }

        if (identityArchiveRoot is not null
            && !PathsEqual(
                identityArchiveRoot,
                GetDefaultIdentityArchiveRoot(identitySessionsRoot)))
        {
            throw Validation(
                "identity_archive_root_mismatch",
                "The identity archive root must be the Codex archived_sessions sibling of the identity sessions root.");
        }

        if (File.Exists(workDirectory) || Directory.Exists(workDirectory))
        {
            throw Validation(
                "work_directory_exists",
                "The work directory must not already exist.");
        }

        if (PathsOverlap(sourceDatabase, sessionsRoot)
            || PathsOverlap(sourceDatabase, workDirectory)
            || PathsOverlap(sessionsRoot, workDirectory)
            || (!PathsEqual(identitySessionsRoot, sessionsRoot)
                && (PathsOverlap(sourceDatabase, identitySessionsRoot)
                    || PathsOverlap(identitySessionsRoot, workDirectory)))
            || (identityArchiveRoot is not null
                && !PathsEqual(identityArchiveRoot, archiveRoot!)
                && (PathsOverlap(sourceDatabase, identityArchiveRoot)
                    || PathsOverlap(sessionsRoot, identityArchiveRoot)
                    || PathsOverlap(identitySessionsRoot, identityArchiveRoot)
                    || PathsOverlap(identityArchiveRoot, archiveRoot!)
                    || PathsOverlap(identityArchiveRoot, workDirectory)))
            || (archiveRoot is not null
                && (PathsOverlap(sourceDatabase, archiveRoot)
                    || PathsOverlap(sessionsRoot, archiveRoot)
                    || PathsOverlap(archiveRoot, workDirectory)
                    || (!PathsEqual(
                            identitySessionsRoot,
                            sessionsRoot)
                        && PathsOverlap(
                            identitySessionsRoot,
                            archiveRoot)))))
        {
            throw Validation(
                "paths_overlap",
                "The source database, source roots, and work directory must not overlap.");
        }

        ValidateNoReparseComponents(sourceDatabase);
        ValidateNoReparseComponents(sessionsRoot);
        if (archiveRoot is not null)
        {
            ValidateNoReparseComponents(archiveRoot);
        }
        ValidateNoReparseComponents(identitySessionsRoot);
        if (identityArchiveRoot is not null)
        {
            ValidateNoReparseComponents(identityArchiveRoot);
        }
        ValidateNoReparseComponents(workDirectory);
        ValidateSourceTreeContainsNoReparsePoints(sessionsRoot);
        if (archiveRoot is not null)
        {
            ValidateSourceTreeContainsNoReparsePoints(archiveRoot);
        }

        var sourceScopeProof = archiveRoot is null
            ? ActiveOnlyScopeProof
            : PathsEqual(
                  identitySessionsRoot,
                  GetTrustedCodexSessionsRoot())
              && PathsEqual(sessionsRoot, identitySessionsRoot)
              && PathsEqual(archiveRoot, identityArchiveRoot!)
                ? CanonicalRootsScopeProof
                : string.Equals(
                    sourceScopeAttestation,
                    CompleteSourceScopeAttestation,
                    StringComparison.Ordinal)
                    ? OperatorAttestedScopeProof
                    : UnattestedCopyScopeProof;

        return new AccountingRebuildPlanOptions(
            sourceDatabase,
            sessionsRoot,
            archiveRoot,
            identitySessionsRoot,
            identityArchiveRoot,
            sourceScopeProof,
            workDirectory);
    }

    private static async Task<AccountingRebuildPlanResult> ExecuteAsync(
        AccountingRebuildPlanOptions options,
        AccountingRebuildPlanTestHooks? testHooks,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(options.WorkDirectory);
        EnsureExecutionPathsRemainSafeOrChanged(options);
        string sourceDatabaseSha256;
        try
        {
            sourceDatabaseSha256 = await ComputeSha256Async(
                options.SourceDatabase,
                cancellationToken);
        }
        catch (Exception exception) when (IsSourceDisappearance(exception))
        {
            throw SourceChanged(
                "The source database disappeared before the plan could be captured.");
        }

        await using var sourceConnection = new SqliteConnection(
            CreateSourceConnectionString(options.SourceDatabase));
        await sourceConnection.OpenAsync(cancellationToken);
        var initialDataVersion = await ReadDataVersionAsync(
            sourceConnection,
            cancellationToken);
        var journalMode = await ReadJournalModeAsync(
            sourceConnection,
            cancellationToken);

        var backupPath = Path.Combine(
            options.WorkDirectory,
            "source-backup.db");
        var backupMetadata = await CreateOnlineBackupAsync(
            sourceConnection,
            backupPath,
            cancellationToken);
        if (backupMetadata.SchemaVersion
            > TelemetryRepository.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"The source database schema {backupMetadata.SchemaVersion} is newer than supported version {TelemetryRepository.CurrentSchemaVersion}.");
        }

        var originalSourcePaths = await ReadOriginalSourcePathsAsync(
            backupPath,
            cancellationToken);
        var initialSourcePaths = EnumerateSourcePathsOrChanged(options);
        var sourceRecords = new List<AccountingRebuildSourceRecord>(
            initialSourcePaths.Length);
        var sourceManifestPath = Path.Combine(
            options.WorkDirectory,
            "source-manifest.jsonl");
        var sourceManifestTemporaryPath = CreateTemporaryPath(
            sourceManifestPath);

        try
        {
            await using (var stream = new FileStream(
                             sourceManifestTemporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(
                             stream,
                             new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                             64 * 1024,
                             leaveOpen: true))
            {
                var seenMetadataSessionIds = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var sourcePath in initialSourcePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var isActiveSource = IsSameOrDescendant(
                        sourcePath,
                        options.SessionsRoot);
                    var canonicalSessionId =
                        ExtractCanonicalSessionId(sourcePath);
                    string? originalSourcePath = sourcePath;
                    var sourceKind = "active";
                    if (isActiveSource
                        && !PathsEqual(
                            options.SessionsRoot,
                            options.IdentitySessionsRoot))
                    {
                        var mappedIdentityPath = Path.GetFullPath(
                            Path.Combine(
                                options.IdentitySessionsRoot,
                                Path.GetRelativePath(
                                    options.SessionsRoot,
                                    sourcePath)));
                        if (!IsSameOrDescendant(
                                mappedIdentityPath,
                                options.IdentitySessionsRoot))
                        {
                            throw new InvalidDataException(
                                "A frozen active source could not be mapped to its identity root.");
                        }

                        originalSourcePath =
                            canonicalSessionId is not null
                            && originalSourcePaths.TryGetValue(
                                canonicalSessionId,
                                out var mappedActivePath)
                            && PathsEqual(
                                mappedActivePath.CanonicalPath,
                                mappedIdentityPath)
                                ? mappedActivePath.RawPath
                                : mappedIdentityPath;
                        sourceKind = "active_mapped";
                    }
                    else if (isActiveSource
                             && canonicalSessionId is not null
                             && originalSourcePaths.TryGetValue(
                                 canonicalSessionId,
                                 out var activeIdentity))
                    {
                        if (PathsEqual(
                                activeIdentity.CanonicalPath,
                                sourcePath))
                        {
                            originalSourcePath =
                                activeIdentity.RawPath;
                        }
                    }
                    else if (!isActiveSource)
                    {
                        sourceKind = "archive_unmapped";
                        originalSourcePath = null;
                        if (canonicalSessionId is not null
                            && originalSourcePaths.TryGetValue(
                                canonicalSessionId,
                                out var mappedOriginalPath))
                        {
                            if (!IsSameOrDescendant(
                                    mappedOriginalPath.CanonicalPath,
                                    options.IdentitySessionsRoot))
                            {
                                throw new InvalidDataException(
                                    "An archived source database identity is outside the identity sessions root.");
                            }

                            originalSourcePath =
                                mappedOriginalPath.RawPath;
                            sourceKind = "archive_mapped";
                        }
                    }

                    var record = await CaptureSourceRecordAsync(
                        sourcePath,
                        originalSourcePath,
                        sourceKind,
                        canonicalSessionId,
                        cancellationToken);
                    if (!seenMetadataSessionIds.Add(
                            record.MetadataSessionId))
                    {
                        throw SourceChanged(
                            $"Multiple physical JSONL sources claim session {record.MetadataSessionId}.");
                    }

                    sourceRecords.Add(record);
                    await writer.WriteLineAsync(
                        JsonSerializer.Serialize(record, JsonOptions));
                }

                await writer.FlushAsync(cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            await VerifySourcesRemainStableAsync(
                sourceRecords,
                testHooks,
                cancellationToken);
            var finalSourcePaths = EnumerateSourcePathsOrChanged(options);
            if (!initialSourcePaths.SequenceEqual(
                    finalSourcePaths,
                    PathComparer))
            {
                throw SourceChanged(
                    "The JSONL source set changed while the plan was captured.");
            }

            File.Move(
                sourceManifestTemporaryPath,
                sourceManifestPath,
                overwrite: false);
        }
        finally
        {
            TryDeleteFile(sourceManifestTemporaryPath);
        }

        var backupSha256 = await ComputeSha256Async(
            backupPath,
            cancellationToken);
        var sourceManifestSha256 = await ComputeSha256Async(
            sourceManifestPath,
            cancellationToken);
        var rebuildManifestPath = Path.Combine(
            options.WorkDirectory,
            "rebuild-manifest.json");
        var manifest = new AccountingRebuildManifest(
            FormatVersion: 6,
            Kind: "tokenscope-accounting-rebuild-plan",
            ImplementedPhase: PlanPhase,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            SchemaVersion: backupMetadata.SchemaVersion,
            SqliteVersion: backupMetadata.SqliteVersion,
            SourceDatabasePath: options.SourceDatabase,
            SourceDatabaseMainFileSha256: sourceDatabaseSha256,
            SourceDatabaseJournalMode: journalMode,
            SourceDatabaseInitialDataVersion: initialDataVersion,
            BackupPath: backupPath,
            BackupLogicalSnapshotSha256: backupSha256,
            SessionsRoot: options.SessionsRoot,
            ArchiveRoot: options.ArchiveRoot,
            IdentitySessionsRoot: options.IdentitySessionsRoot,
            IdentityArchiveRoot: options.IdentityArchiveRoot,
            SourceScopeProof: options.SourceScopeProof,
            SourceManifestPath: sourceManifestPath,
            SourceManifestSha256: sourceManifestSha256,
            SourceFileCount: sourceRecords.Count);
        var rebuildManifestSha256 = await PublishFinalManifestAsync(
            rebuildManifestPath,
            manifest,
            testHooks,
            async sealCancellationToken =>
            {
                EnsureExecutionPathsRemainSafeOrChanged(options);
                await VerifySourcesRemainStableAsync(
                    sourceRecords,
                    testHooks,
                    sealCancellationToken);
                EnsureSourceSetUnchanged(
                    initialSourcePaths,
                    EnumerateSourcePathsOrChanged(options));
                await EnsureSourceDatabaseStableAsync(
                    sourceConnection,
                    options.SourceDatabase,
                    sourceDatabaseSha256,
                    initialDataVersion,
                    sealCancellationToken);
                await EnsureArtifactHashUnchangedAsync(
                    backupPath,
                    backupSha256,
                    sealCancellationToken);
                EnsureNoSqliteSidecars(backupPath);
                await EnsureArtifactHashUnchangedAsync(
                    sourceManifestPath,
                    sourceManifestSha256,
                    sealCancellationToken);
                await sourceConnection.DisposeAsync();
            },
            cancellationToken);

        return new AccountingRebuildPlanResult(
            sourceRecords.Count,
            backupMetadata.SchemaVersion,
            sourceDatabaseSha256,
            backupSha256,
            sourceManifestSha256,
            rebuildManifestSha256,
            backupPath,
            sourceManifestPath,
            rebuildManifestPath);
    }

    private static async Task<AccountingRebuildBackupMetadata> CreateOnlineBackupAsync(
        SqliteConnection source,
        string backupPath,
        CancellationToken cancellationToken)
    {
        var temporaryPath = CreateTemporaryPath(backupPath);
        try
        {
            await using (var destination = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = temporaryPath,
                                 Mode = SqliteOpenMode.ReadWriteCreate,
                                 Pooling = false,
                                 DefaultTimeout = 10
                             }.ToString()))
            {
                await destination.OpenAsync(cancellationToken);
                source.BackupDatabase(destination);

                await using (var checkpoint = destination.CreateCommand())
                {
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    await using var reader = await checkpoint.ExecuteReaderAsync(
                        cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken)
                        || reader.FieldCount < 3
                        || reader.GetInt64(0) != 0
                        || reader.GetInt64(1) != reader.GetInt64(2))
                    {
                        throw new InvalidDataException(
                            "The SQLite online backup could not be fully checkpointed.");
                    }
                }

                await using (var journalMode = destination.CreateCommand())
                {
                    journalMode.CommandText = "PRAGMA journal_mode=DELETE;";
                    var mode = Convert.ToString(
                        await journalMode.ExecuteScalarAsync(
                            cancellationToken));
                    if (!string.Equals(
                            mode,
                            "delete",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            "The SQLite online backup could not be sealed into one main file.");
                    }
                }
            }

            int schemaVersion;
            string sqliteVersion;
            await using (var verification = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = temporaryPath,
                                 Mode = SqliteOpenMode.ReadOnly,
                                 Pooling = false,
                                 DefaultTimeout = 10
                             }.ToString()))
            {
                await verification.OpenAsync(cancellationToken);
                await using var quickCheck = verification.CreateCommand();
                quickCheck.CommandText = "PRAGMA quick_check;";
                var quickCheckResult = Convert.ToString(
                    await quickCheck.ExecuteScalarAsync(cancellationToken));
                if (!string.Equals(
                        quickCheckResult,
                        "ok",
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        "The SQLite online backup failed quick_check.");
                }

                await using var schema = verification.CreateCommand();
                schema.CommandText = "PRAGMA user_version;";
                schemaVersion = Convert.ToInt32(
                    await schema.ExecuteScalarAsync(cancellationToken));

                await using var version = verification.CreateCommand();
                version.CommandText = "SELECT sqlite_version();";
                sqliteVersion = Convert.ToString(
                        await version.ExecuteScalarAsync(cancellationToken))
                    ?? "unknown";
            }

            File.Move(temporaryPath, backupPath, overwrite: false);
            EnsureNoSqliteSidecars(backupPath);
            return new AccountingRebuildBackupMetadata(
                schemaVersion,
                sqliteVersion);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
            TryDeleteFile($"{temporaryPath}-wal");
            TryDeleteFile($"{temporaryPath}-shm");
            TryDeleteFile($"{temporaryPath}-journal");
        }
    }

    private static void EnsureNoSqliteSidecars(string databasePath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = new FileInfo($"{databasePath}{suffix}");
            sidecar.Refresh();
            if (sidecar.Exists)
            {
                throw new InvalidDataException(
                    "The SQLite online backup retained a sidecar.");
            }
        }
    }

    private static async Task EnsureSourceDatabaseStableAsync(
        SqliteConnection sourceConnection,
        string sourceDatabase,
        string expectedPhysicalSha256,
        long expectedDataVersion,
        CancellationToken cancellationToken)
    {
        var dataVersionBeforeHash = await ReadDataVersionAsync(
            sourceConnection,
            cancellationToken);
        string physicalSha256;
        try
        {
            physicalSha256 = await ComputeSha256Async(
                sourceDatabase,
                cancellationToken);
        }
        catch (Exception exception) when (IsSourceDisappearance(exception))
        {
            throw SourceChanged(
                "The source database disappeared while the plan was captured.");
        }

        var dataVersionAfterHash = await ReadDataVersionAsync(
            sourceConnection,
            cancellationToken);
        if (dataVersionBeforeHash != expectedDataVersion
            || dataVersionAfterHash != expectedDataVersion
            || !string.Equals(
                physicalSha256,
                expectedPhysicalSha256,
                StringComparison.Ordinal))
        {
            throw SourceChanged(
                "The source database generation changed while the plan was captured.");
        }
    }

    private static async Task<long> ReadDataVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<string> ReadJournalModeAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return Convert.ToString(
                await command.ExecuteScalarAsync(cancellationToken))
            ?? "unknown";
    }

    private static string CreateSourceConnectionString(
        string sourceDatabase)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = sourceDatabase,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
    }

    private static async Task<Dictionary<string, OriginalSourcePathIdentity>>
        ReadOriginalSourcePathsAsync(
            string backupPath,
            CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateSourceConnectionString(backupPath));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id, source_path
            FROM sessions
            WHERE provider = 'codex';
            """;
        var result = new Dictionary<string, OriginalSourcePathIdentity>(
            StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sessionId = reader.GetString(0);
            var rawSourcePath = reader.GetString(1);
            if (!Path.IsPathFullyQualified(rawSourcePath)
                || !string.Equals(
                    Path.GetExtension(rawSourcePath),
                    ".jsonl",
                    PathComparison)
                || !result.TryAdd(
                    sessionId,
                    new OriginalSourcePathIdentity(
                        rawSourcePath,
                        Path.GetFullPath(rawSourcePath))))
            {
                throw new InvalidDataException(
                    "The source database contains an ambiguous or invalid Codex source path.");
            }
        }

        return result;
    }

    private static string[] EnumerateSourcePaths(string sessionsRoot)
    {
        var sourcePaths = new List<string>();
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(Path.GetFullPath(sessionsRoot));
        while (pendingDirectories.Count > 0)
        {
            var directory = pendingDirectories.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(
                         directory,
                         "*",
                         SearchOption.TopDirectoryOnly))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw SourceChanged(
                        "The sessions source tree contains a reparse point.");
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pendingDirectories.Push(Path.GetFullPath(entry));
                    continue;
                }

                if (string.Equals(
                        Path.GetExtension(entry),
                        ".jsonl",
                        PathComparison))
                {
                    sourcePaths.Add(Path.GetFullPath(entry));
                }
            }
        }

        return sourcePaths
            .OrderBy(static path => path, PathComparer)
            .ToArray();
    }

    private static string[] EnumerateSourcePathsOrChanged(
        string sessionsRoot)
    {
        try
        {
            return EnumerateSourcePaths(sessionsRoot);
        }
        catch (Exception exception) when (IsSourceDisappearance(exception))
        {
            throw SourceChanged(
                "The sessions source tree disappeared while the plan was captured.");
        }
    }

    private static string[] EnumerateSourcePathsOrChanged(
        AccountingRebuildPlanOptions options)
    {
        var active = EnumerateSourcePathsOrChanged(
            options.SessionsRoot);
        if (options.ArchiveRoot is null)
        {
            return active;
        }

        var archive = EnumerateSourcePathsOrChanged(
            options.ArchiveRoot);
        var activeSessionIds = active
            .Select(ExtractCanonicalSessionId)
            .Where(static id => id is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var crossRootDuplicate = archive
            .Select(ExtractCanonicalSessionId)
            .FirstOrDefault(
                id =>
                    id is not null
                    && activeSessionIds.Contains(id));
        if (crossRootDuplicate is not null)
        {
            throw SourceChanged(
                $"The active and archive roots both contain canonical session {crossRootDuplicate}.");
        }

        return active
            .Concat(archive)
            .OrderBy(static path => path, PathComparer)
            .ToArray();
    }

    private static async Task<AccountingRebuildSourceRecord> CaptureSourceRecordAsync(
        string path,
        string? originalSourcePath,
        string sourceKind,
        string? canonicalSessionId,
        CancellationToken cancellationToken)
    {
        var before = new FileInfo(path);
        before.Refresh();
        if (!before.Exists)
        {
            throw SourceChanged(
                "A JSONL source disappeared while the plan was captured.");
        }

        var length = before.Length;
        var mtimeUtc = before.LastWriteTimeUtc;
        string fingerprint;
        SourceContinuityVerification verification;
        try
        {
            fingerprint = await SourceContinuityFingerprint.ComputeAsync(
                path,
                length,
                cancellationToken);
            verification = await SourceContinuityFingerprint.VerifyAsync(
                path,
                length,
                fingerprint,
                verifyAllBlocks: true,
                cancellationToken);
        }
        catch (Exception exception) when (IsSourceDisappearance(exception))
        {
            throw SourceChanged(
                "A JSONL source disappeared while its fingerprint was captured.");
        }
        catch (EndOfStreamException)
        {
            throw SourceChanged(
                "A JSONL source changed while its fingerprint was captured.");
        }
        if (!verification.IsMatch)
        {
            throw SourceChanged(
                "A JSONL source changed while its fingerprint was verified.");
        }

        var metadataSessionId =
            await ReadSealedSessionMetaIdAsync(
                path,
                length,
                cancellationToken);
        if (canonicalSessionId is null
            || !string.Equals(
                metadataSessionId,
                canonicalSessionId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "A JSONL source filename identity does not match its sealed session_meta identity.");
        }

        var after = new FileInfo(path);
        after.Refresh();
        if (!after.Exists
            || after.Length < length)
        {
            throw SourceChanged(
                "A JSONL source changed while the plan was captured.");
        }

        var finalVerification =
            await SourceContinuityFingerprint.VerifyAsync(
                path,
                length,
                fingerprint,
                verifyAllBlocks: true,
                cancellationToken);
        if (!finalVerification.IsMatch)
        {
            throw SourceChanged(
                "A JSONL source prefix changed while the plan was captured.");
        }

        return new AccountingRebuildSourceRecord(
            Path: path,
            OriginalSourcePath: originalSourcePath,
            SourceKind: sourceKind,
            Length: length,
            Mtime: new DateTimeOffset(mtimeUtc, TimeSpan.Zero),
            CanonicalSessionId: canonicalSessionId,
            MetadataSessionId: metadataSessionId,
            ContinuityFingerprint: fingerprint);
    }

    private static async Task<string> ReadSealedSessionMetaIdAsync(
        string path,
        long sealedLength,
        CancellationToken cancellationToken)
    {
        if (sealedLength <= 0)
        {
            throw new InvalidDataException(
                "A JSONL source has no sealed session_meta line.");
        }

        var read = await SharedJsonlReader.ReadCompleteLinesAsync(
            path,
            offset: 0,
            maxBytesToRead: checked((int)Math.Min(
                sealedLength,
                1024L * 1024)),
            maxLineBytes: 1024 * 1024,
            cancellationToken: cancellationToken);
        if (read.Lines.Count == 0)
        {
            throw new InvalidDataException(
                "A JSONL source has no complete sealed session_meta line.");
        }

        try
        {
            using var document = JsonDocument.Parse(
                read.Lines[0]);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type)
                || !string.Equals(
                    type.GetString(),
                    "session_meta",
                    StringComparison.Ordinal)
                || !root.TryGetProperty(
                    "payload",
                    out var payload)
                || !payload.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException(
                    "The first sealed JSONL record is not a canonical session_meta record.");
            }

            var value = id.GetString();
            if (value is null
                || !Guid.TryParseExact(
                    value,
                    "D",
                    out var parsed))
            {
                throw new InvalidDataException(
                    "The sealed session_meta id is not a canonical GUID.");
            }

            return parsed.ToString("D");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The first sealed JSONL record is invalid JSON.",
                exception);
        }
    }

    private static async Task VerifySourcesRemainStableAsync(
        IReadOnlyList<AccountingRebuildSourceRecord> records,
        AccountingRebuildPlanTestHooks? testHooks,
        CancellationToken cancellationToken)
    {
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(record.Path);
            info.Refresh();
            if (!info.Exists
                || info.Length < record.Length)
            {
                throw SourceChanged(
                    "A JSONL source changed before the plan was committed.");
            }

            SourceContinuityVerification verification;
            try
            {
                verification = await SourceContinuityFingerprint.VerifyAsync(
                    record.Path,
                    record.Length,
                    record.ContinuityFingerprint,
                    verifyAllBlocks: true,
                    cancellationToken);
            }
            catch (Exception exception) when (IsSourceDisappearance(exception))
            {
                throw SourceChanged(
                    "A JSONL source disappeared before the plan was committed.");
            }
            catch (EndOfStreamException)
            {
                throw SourceChanged(
                    "A JSONL source changed before the plan was committed.");
            }
            if (!verification.IsMatch)
            {
                throw SourceChanged(
                    "A JSONL source changed before the plan was committed.");
            }

            if (testHooks?.AfterSourceFingerprintVerifiedAsync is not null)
            {
                await testHooks.AfterSourceFingerprintVerifiedAsync(
                    record.Path,
                    cancellationToken);
            }

            info.Refresh();
            if (!info.Exists
                || info.Length < record.Length)
            {
                throw SourceChanged(
                    "A JSONL source changed after its fingerprint was verified.");
            }

            var postHookVerification =
                await SourceContinuityFingerprint.VerifyAsync(
                    record.Path,
                    record.Length,
                    record.ContinuityFingerprint,
                    verifyAllBlocks: true,
                    cancellationToken);
            if (!postHookVerification.IsMatch)
            {
                throw SourceChanged(
                    "A JSONL source prefix changed after its fingerprint was verified.");
            }
        }
    }

    private static string? ExtractCanonicalSessionId(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (stem.Length < 36
            || !Guid.TryParseExact(
                stem[^36..],
                "D",
                out var sessionId))
        {
            return null;
        }

        return sessionId.ToString("D");
    }

    private static async Task<string> PublishFinalManifestAsync<T>(
        string path,
        T value,
        AccountingRebuildPlanTestHooks? testHooks,
        Func<CancellationToken, Task> verifySealAsync,
        CancellationToken cancellationToken)
    {
        var temporaryPath = CreateTemporaryPath(path);
        var serialized = Encoding.UTF8.GetBytes(
            $"{JsonSerializer.Serialize(value, JsonOptions)}\n");
        var expectedSha256 = Convert.ToHexString(
                SHA256.HashData(serialized))
            .ToLowerInvariant();
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(serialized, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            if (testHooks?.BeforeFinalManifestPublishAsync is not null)
            {
                await testHooks.BeforeFinalManifestPublishAsync(
                    temporaryPath,
                    cancellationToken);
            }

            await EnsureManifestCandidateUnchangedAsync(
                temporaryPath,
                serialized.LongLength,
                expectedSha256,
                cancellationToken);
            await verifySealAsync(cancellationToken);
            await EnsureManifestCandidateUnchangedAsync(
                temporaryPath,
                serialized.LongLength,
                expectedSha256,
                cancellationToken);
            File.Move(temporaryPath, path, overwrite: false);
            return expectedSha256;
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static async Task EnsureManifestCandidateUnchangedAsync(
        string path,
        long expectedLength,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists || info.Length != expectedLength)
        {
            throw new InvalidDataException(
                "The final rebuild manifest candidate changed before publication.");
        }

        var actualSha256 = await ComputeSha256Async(
            path,
            cancellationToken);
        if (!string.Equals(
                actualSha256,
                expectedSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The final rebuild manifest candidate changed before publication.");
        }
    }

    private static async Task EnsureArtifactHashUnchangedAsync(
        string path,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        string actualSha256;
        try
        {
            actualSha256 = await ComputeSha256Async(
                path,
                cancellationToken);
        }
        catch (Exception exception) when (IsSourceDisappearance(exception))
        {
            throw new InvalidDataException(
                "A rebuild evidence artifact disappeared before commit.",
                exception);
        }

        if (!string.Equals(
                actualSha256,
                expectedSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "A rebuild evidence artifact changed before commit.");
        }
    }

    private static void EnsureSourceSetUnchanged(
        IReadOnlyList<string> expected,
        IReadOnlyList<string> actual)
    {
        if (!expected.SequenceEqual(actual, PathComparer))
        {
            throw SourceChanged(
                "The JSONL source set changed while the plan was sealed.");
        }
    }

    private static void ValidateNoReparseComponents(string path)
    {
        try
        {
            if (PathContainsExistingReparsePoint(path))
            {
                throw Validation(
                    "reparse_path_not_supported",
                    "Reparse points are not supported in accounting rebuild paths.");
            }
        }
        catch (AccountingRebuildValidationException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            throw Validation(
                "path_inspection_failed",
                "An accounting rebuild path could not be inspected safely.");
        }
    }

    private static void ValidateSourceTreeContainsNoReparsePoints(
        string sessionsRoot)
    {
        try
        {
            if (SourceTreeContainsReparsePoint(sessionsRoot))
            {
                throw Validation(
                    "reparse_path_not_supported",
                    "The sessions source tree contains an unsupported reparse point.");
            }
        }
        catch (AccountingRebuildValidationException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            throw Validation(
                "source_tree_inspection_failed",
                "The sessions source tree could not be inspected safely.");
        }
    }

    private static void EnsureExecutionPathsRemainSafeOrChanged(
        AccountingRebuildPlanOptions options)
    {
        try
        {
            if (PathContainsExistingReparsePoint(options.SourceDatabase)
                || PathContainsExistingReparsePoint(options.SessionsRoot)
                || (options.ArchiveRoot is not null
                    && PathContainsExistingReparsePoint(
                        options.ArchiveRoot))
                || PathContainsExistingReparsePoint(
                    options.IdentitySessionsRoot)
                || (options.IdentityArchiveRoot is not null
                    && PathContainsExistingReparsePoint(
                        options.IdentityArchiveRoot))
                || PathContainsExistingReparsePoint(options.WorkDirectory)
                || SourceTreeContainsReparsePoint(options.SessionsRoot)
                || (options.ArchiveRoot is not null
                    && SourceTreeContainsReparsePoint(
                        options.ArchiveRoot)))
            {
                throw SourceChanged(
                    "A rebuild path or source-tree reparse point changed after validation.");
            }
        }
        catch (AccountingRebuildSourceChangedException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            throw SourceChanged(
                "A rebuild path could not be revalidated safely.");
        }
    }

    private static bool PathContainsExistingReparsePoint(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            throw new IOException("The path has no filesystem root.");
        }

        var current = root;
        var remainder = fullPath[root.Length..];
        foreach (var segment in remainder.Split(
                     new[]
                     {
                         Path.DirectorySeparatorChar,
                         Path.AltDirectorySeparatorChar
                     },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool SourceTreeContainsReparsePoint(string sessionsRoot)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(Path.GetFullPath(sessionsRoot));
        while (pendingDirectories.Count > 0)
        {
            var directory = pendingDirectories.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(
                         directory,
                         "*",
                         SearchOption.TopDirectoryOnly))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pendingDirectories.Push(entry);
                }
            }
        }

        return false;
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(
                await SHA256.HashDataAsync(stream, cancellationToken))
            .ToLowerInvariant();
    }

    private static string RequireAbsolutePath(
        IReadOnlyDictionary<string, string> values,
        string key)
    {
        if (!values.TryGetValue(key, out var path))
        {
            throw Validation(
                "missing_required_option",
                $"The required option '{key}' is missing.");
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw Validation(
                "relative_path",
                $"The option '{key}' requires an absolute path.");
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(path));
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            throw Validation(
                "invalid_path",
                $"The option '{key}' contains an invalid path.");
        }
    }

    private static bool PathsOverlap(string first, string second)
    {
        return IsSameOrDescendant(first, second)
            || IsSameOrDescendant(second, first);
    }

    private static bool PathsEqual(string first, string second)
    {
        return string.Equals(
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(second)),
            PathComparison);
    }

    private static bool IsSameOrDescendant(
        string candidate,
        string ancestor)
    {
        var relative = Path.GetRelativePath(ancestor, candidate);
        if (relative == ".")
        {
            return true;
        }

        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal)
            || relative.StartsWith(
                $"..{Path.AltDirectorySeparatorChar}",
                StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string GetDefaultIdentityArchiveRoot(
        string identitySessionsRoot)
    {
        var parent = Directory.GetParent(
                         Path.TrimEndingDirectorySeparator(
                             Path.GetFullPath(identitySessionsRoot)))
                     ?? throw Validation(
                         "identity_sessions_root_invalid",
                         "The identity sessions root has no parent directory.");
        return Path.Combine(parent.FullName, "archived_sessions");
    }

    private static string GetTrustedCodexSessionsRoot()
    {
        try
        {
            return CodexPathResolver.GetSessionsRoot();
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or InvalidOperationException
                or NotSupportedException
                or PathTooLongException)
        {
            throw Validation(
                "codex_home_invalid",
                $"The configured Codex home could not be resolved: {exception.Message}");
        }
    }

    private static string CreateTemporaryPath(string finalPath)
    {
        return $"{finalPath}.tmp-{Guid.NewGuid():N}";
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static Task WriteEventAsync<T>(
        TextWriter writer,
        T value)
    {
        return writer.WriteLineAsync(
            JsonSerializer.Serialize(value, JsonOptions));
    }

    private static bool IsOperationalFailure(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or SqliteException
            or CryptographicException
            or JsonException
            or InvalidDataException
            or NotSupportedException
            or OperationCanceledException;
    }

    private static bool IsOutputFailure(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or ObjectDisposedException;
    }

    private static bool IsSourceDisappearance(Exception exception)
    {
        return exception is FileNotFoundException
            or DirectoryNotFoundException;
    }

    private static AccountingRebuildValidationException Validation(
        string errorCode,
        string message)
    {
        return new AccountingRebuildValidationException(
            errorCode,
            message);
    }

    private static AccountingRebuildSourceChangedException SourceChanged(
        string message)
    {
        return new AccountingRebuildSourceChangedException(message);
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private sealed record AccountingRebuildPlanOptions(
        string SourceDatabase,
        string SessionsRoot,
        string? ArchiveRoot,
        string IdentitySessionsRoot,
        string? IdentityArchiveRoot,
        string SourceScopeProof,
        string WorkDirectory);

    private sealed record OriginalSourcePathIdentity(
        string RawPath,
        string CanonicalPath);

    private sealed record AccountingRebuildSourceRecord(
        string Path,
        string? OriginalSourcePath,
        string SourceKind,
        long Length,
        DateTimeOffset Mtime,
        string? CanonicalSessionId,
        string MetadataSessionId,
        string ContinuityFingerprint);

    private sealed record AccountingRebuildManifest(
        int FormatVersion,
        string Kind,
        string ImplementedPhase,
        DateTimeOffset CreatedAtUtc,
        int SchemaVersion,
        string SqliteVersion,
        string SourceDatabasePath,
        string SourceDatabaseMainFileSha256,
        string SourceDatabaseJournalMode,
        long SourceDatabaseInitialDataVersion,
        string BackupPath,
        string BackupLogicalSnapshotSha256,
        string SessionsRoot,
        string? ArchiveRoot,
        string IdentitySessionsRoot,
        string? IdentityArchiveRoot,
        string SourceScopeProof,
        string SourceManifestPath,
        string SourceManifestSha256,
        int SourceFileCount);

    private sealed record AccountingRebuildBackupMetadata(
        int SchemaVersion,
        string SqliteVersion);

    private sealed record AccountingRebuildPlanResult(
        int SourceFileCount,
        int SchemaVersion,
        string SourceDatabaseSha256,
        string BackupSha256,
        string SourceManifestSha256,
        string RebuildManifestSha256,
        string BackupPath,
        string SourceManifestPath,
        string RebuildManifestPath);

    private sealed class AccountingRebuildValidationException : Exception
    {
        public AccountingRebuildValidationException(
            string errorCode,
            string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }

        public string ErrorCode { get; }
    }

    private sealed class AccountingRebuildSourceChangedException : Exception
    {
        public AccountingRebuildSourceChangedException(string message)
            : base(message)
        {
        }
    }
}
