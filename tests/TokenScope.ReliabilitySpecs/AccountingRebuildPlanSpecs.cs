using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class AccountingRebuildPlanSpecs
{
    public static async Task SuccessIsAuditableAndReadOnlyAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var sessionId = Guid.NewGuid();
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-02-03-{sessionId:D}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T01:02:03Z"), sessionId.ToString("D"))}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var sourceDatabaseHash = await ComputeSha256Async(databasePath);
            var sourceJsonlHash = await ComputeSha256Async(sourcePath);
            var sourceJsonlMtime = File.GetLastWriteTimeUtc(sourcePath);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild",
                    "plan",
                    "--source-db",
                    databasePath,
                    "--sessions-root",
                    sessionsRoot,
                    "--work-dir",
                    workDirectory
                },
                stdout,
                stderr);

            Expect(result.Handled, "The accounting-rebuild command was not handled.");
            Expect(result.ExitCode == 0, $"Plan returned exit code {result.ExitCode}: {stdout}");
            Expect(string.IsNullOrEmpty(stderr.ToString()), "Plan wrote non-JSON diagnostics to stderr.");
            Expect(
                await ComputeSha256Async(databasePath) == sourceDatabaseHash,
                "The source database changed while the plan was captured.");
            Expect(
                await ComputeSha256Async(sourcePath) == sourceJsonlHash,
                "A source JSONL file changed while the plan was captured.");
            Expect(
                File.GetLastWriteTimeUtc(sourcePath) == sourceJsonlMtime,
                "A source JSONL mtime changed while the plan was captured.");

            var backupPath = Path.Combine(workDirectory, "source-backup.db");
            var sourceManifestPath = Path.Combine(workDirectory, "source-manifest.jsonl");
            var rebuildManifestPath = Path.Combine(workDirectory, "rebuild-manifest.json");
            Expect(File.Exists(backupPath), "The SQLite online backup is missing.");
            Expect(File.Exists(sourceManifestPath), "The source manifest is missing.");
            Expect(File.Exists(rebuildManifestPath), "The rebuild manifest is missing.");
            ExpectNoNonEmptySqliteSidecars(backupPath);

            await using (var backup = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = backupPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString()))
            {
                await backup.OpenAsync();
                await using var quickCheck = backup.CreateCommand();
                quickCheck.CommandText = "PRAGMA quick_check;";
                var check = Convert.ToString(await quickCheck.ExecuteScalarAsync());
                Expect(
                    string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase),
                    $"Backup quick_check returned '{check}'.");
            }

            var sourceLines = await File.ReadAllLinesAsync(sourceManifestPath);
            Expect(sourceLines.Length == 1, "The source manifest did not contain exactly one JSONL record.");
            using (var sourceRecord = JsonDocument.Parse(sourceLines[0]))
            {
                var rootElement = sourceRecord.RootElement;
                Expect(
                    rootElement.GetProperty("path").GetString() == Path.GetFullPath(sourcePath),
                    "The source manifest path is not canonical.");
                Expect(
                    rootElement.GetProperty("originalSourcePath").GetString() == Path.GetFullPath(sourcePath),
                    "An active source lost its original source path.");
                Expect(
                    rootElement.GetProperty("sourceKind").GetString() == "active",
                    "An active source has the wrong source kind.");
                Expect(
                    rootElement.GetProperty("mtime").GetDateTimeOffset().Offset == TimeSpan.Zero,
                    "The source manifest mtime is missing or not UTC.");
                Expect(
                    rootElement.GetProperty("canonicalSessionId").GetString() == sessionId.ToString("D"),
                    "The canonical session id was not recovered from the filename.");
                Expect(
                    rootElement.GetProperty("metadataSessionId").GetString() == sessionId.ToString("D"),
                    "The sealed session_meta identity was not retained.");
                Expect(
                    rootElement.GetProperty("continuityFingerprint").GetString()?.StartsWith("v2:", StringComparison.Ordinal) == true,
                    "The source manifest did not contain a v2 full continuity fingerprint.");
            }

            using (var rebuildManifest = JsonDocument.Parse(
                       await File.ReadAllTextAsync(rebuildManifestPath)))
            {
                var rootElement = rebuildManifest.RootElement;
                Expect(rootElement.GetProperty("formatVersion").GetInt32() == 6, "Unexpected plan format version.");
                Expect(rootElement.GetProperty("schemaVersion").GetInt32() == 12, "Unexpected source schema version.");
                Expect(
                    rootElement.GetProperty("sourceDatabaseMainFileSha256").GetString() == sourceDatabaseHash,
                    "The source database main-file hash is missing or incorrect.");
                Expect(
                    !string.IsNullOrWhiteSpace(
                        rootElement.GetProperty("sourceDatabaseJournalMode").GetString()),
                    "The source database journal mode is missing.");
                Expect(
                    rootElement.GetProperty("sourceDatabaseInitialDataVersion").GetInt64() >= 1,
                    "The source database data-version proof is missing.");
                Expect(
                    rootElement.GetProperty("backupLogicalSnapshotSha256").GetString() == await ComputeSha256Async(backupPath),
                    "The online backup logical-snapshot hash is missing or incorrect.");
                Expect(
                    rootElement.GetProperty("sourceManifestSha256").GetString() == await ComputeSha256Async(sourceManifestPath),
                    "The source manifest hash is missing or incorrect.");
                Expect(
                    rootElement.GetProperty("implementedPhase").GetString() == "plan",
                    "The manifest implies a phase beyond plan.");
            }

            var outputLines = stdout.ToString()
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Expect(outputLines.Length >= 2, "The command did not emit start and completion JSONL events.");
            foreach (var line in outputLines)
            {
                using var _ = JsonDocument.Parse(line);
            }

            Expect(
                !stdout.ToString().Contains("host_started", StringComparison.Ordinal),
                "The plan command started the dashboard runtime.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task StrictValidationFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            Directory.CreateDirectory(sessionsRoot);
            await File.WriteAllBytesAsync(databasePath, Array.Empty<byte>());

            var cases = new[]
            {
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", "relative.db",
                    "--sessions-root", sessionsRoot, "--work-dir", Path.Combine(root, "relative-rejected")
                },
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", Path.Combine(root, "unknown-rejected"),
                    "--unknown", "value"
                },
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir"
                },
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot,
                    "--work-dir", Path.Combine(sessionsRoot, "overlap-rejected")
                }
            };

            foreach (var arguments in cases)
            {
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var result = await AccountingRebuildPlanCommand.TryRunAsync(
                    arguments,
                    stdout,
                    stderr);

                Expect(result.Handled, "A strict validation case was not handled.");
                Expect(result.ExitCode == 2, $"Strict validation returned {result.ExitCode}.");
                Expect(string.IsNullOrEmpty(stderr.ToString()), "Strict validation wrote to stderr.");
                var lines = stdout.ToString()
                    .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                Expect(lines.Length == 1, "A rejected invocation emitted more than one event.");
                using var document = JsonDocument.Parse(lines[0]);
                Expect(
                    document.RootElement.GetProperty("eventName").GetString() == "accounting_rebuild_plan_error",
                    "A rejected invocation did not emit the error JSONL event.");
            }

            Expect(
                Directory.GetDirectories(root, "*rejected*", SearchOption.AllDirectories).Length == 0,
                "Validation created a work directory before failing closed.");

            var existingWork = Path.Combine(root, "existing-work");
            Directory.CreateDirectory(existingWork);
            using var existingOut = new StringWriter();
            var existingResult = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", existingWork
                },
                existingOut,
                TextWriter.Null);
            Expect(existingResult.ExitCode == 2, "An existing work directory was accepted.");

            using var unsupportedOut = new StringWriter();
            var unsupported = await AccountingRebuildPlanCommand.TryRunAsync(
                new[] { "accounting-rebuild", "stage" },
                unsupportedOut,
                TextWriter.Null);
            Expect(unsupported.Handled && unsupported.ExitCode == 2, "An unimplemented stage phase was accepted.");
            Expect(
                unsupportedOut.ToString().Contains("\"not_implemented\"", StringComparison.Ordinal),
                "The unimplemented phase was not explicit.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task CorruptDatabaseReturnsOperationalFailureAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "corrupt.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);
            await File.WriteAllTextAsync(databasePath, "not-a-sqlite-database");
            var originalHash = await ComputeSha256Async(databasePath);

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);

            Expect(result.Handled && result.ExitCode == 5, "A corrupt source database was not an operational failure.");
            Expect(
                await ComputeSha256Async(databasePath) == originalHash,
                "The corrupt source database was modified.");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "A corrupt source produced a completed rebuild manifest.");
            var lines = stdout.ToString()
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Expect(lines.Length == 2, "Operational failure did not emit start and error JSONL events.");
            foreach (var line in lines)
            {
                using var _ = JsonDocument.Parse(line);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FutureSchemaDatabaseFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "future.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);
            await InitializeDatabaseAsync(databasePath);
            await using (var connection = new SqliteConnection(
                             CreateReadWriteConnectionString(
                                 databasePath)))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version = 999;";
                await command.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();
            var originalHash = await ComputeSha256Async(databasePath);
            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan",
                    "--source-db", databasePath,
                    "--sessions-root", sessionsRoot,
                    "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);
            Expect(
                result.Handled && result.ExitCode == 5,
                $"A future schema returned {result.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains(
                    "newer than supported",
                    StringComparison.Ordinal),
                "The future schema rejection did not disclose the compatibility boundary.");
            Expect(
                await ComputeSha256Async(databasePath) == originalHash,
                "Future-schema rejection changed the source database.");
            Expect(
                !File.Exists(Path.Combine(
                    workDirectory,
                    "rebuild-manifest.json")),
                "A future schema produced an authoritative plan.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task SourceMutationReturnsChangedExitCodeAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            using var stdout = new CallbackTextWriter(
                () => File.Delete(databasePath));
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);

            Expect(result.Handled && result.ExitCode == 3, "A disappearing source did not return exit code 3.");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "A changed source produced a completed rebuild manifest.");
            var lines = stdout.ToString()
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Expect(lines.Length == 2, "Source change did not emit start and error JSONL events.");
            using var error = JsonDocument.Parse(lines[1]);
            Expect(
                error.RootElement.GetProperty("errorCode").GetString() == "source_changed",
                "Source change did not emit the source_changed error code.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ConcurrentWalCommitReturnsChangedExitCodeAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            await using (var setup = new SqliteConnection(
                             CreateReadWriteConnectionString(databasePath)))
            {
                await setup.OpenAsync();
                await using var command = setup.CreateCommand();
                command.CommandText =
                    "CREATE TABLE accounting_rebuild_wal_probe (id INTEGER PRIMARY KEY);";
                await command.ExecuteNonQueryAsync();
            }

            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-{sessionId}.jsonl");
            await using (var stream = new FileStream(
                             sourcePath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.Read,
                             64 * 1024,
                             FileOptions.Asynchronous))
            {
                var sessionMeta = Encoding.UTF8.GetBytes(
                    $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T00:00:00Z"), sessionId)}\n");
                await stream.WriteAsync(sessionMeta);
                stream.SetLength(32L * 1024 * 1024);
                stream.Position = stream.Length - 1;
                await stream.WriteAsync("\n"u8.ToArray());
            }

            Task concurrentWriter = Task.CompletedTask;
            using var stdout = new CallbackTextWriter(
                () =>
                {
                    concurrentWriter = Task.Run(
                        async () =>
                        {
                            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                            while (DateTimeOffset.UtcNow < deadline)
                            {
                                if (Directory.Exists(workDirectory)
                                    && Directory.EnumerateFiles(
                                            workDirectory,
                                            "source-manifest.jsonl.tmp-*",
                                            SearchOption.TopDirectoryOnly)
                                        .Any())
                                {
                                    await using var writer = new SqliteConnection(
                                        CreateReadWriteConnectionString(databasePath));
                                    await writer.OpenAsync();
                                    await using var command = writer.CreateCommand();
                                    command.CommandText =
                                        "INSERT INTO accounting_rebuild_wal_probe DEFAULT VALUES;";
                                    await command.ExecuteNonQueryAsync();
                                    return;
                                }

                                await Task.Delay(2);
                            }

                            throw new InvalidOperationException(
                                "The plan never reached source-manifest capture.");
                        });
                });

            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);
            await concurrentWriter;

            Expect(
                result.Handled && result.ExitCode == 3,
                $"A concurrent WAL commit returned {result.ExitCode}: {stdout}");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "A concurrent WAL commit produced a completed rebuild manifest.");
            var lines = stdout.ToString()
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            using var error = JsonDocument.Parse(lines[^1]);
            Expect(
                error.RootElement.GetProperty("errorCode").GetString() == "source_changed",
                "A concurrent WAL commit did not report source_changed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ReparseAliasesFailBeforeArtifactsAsync()
    {
        var root = CreateRoot();
        var workAlias = Path.Combine(root, "sessions-alias");
        var nestedAlias = Path.Combine(root, "sessions", "linked-source");
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            await CreateDirectoryLinkAsync(workAlias, sessionsRoot);
            var aliasedWorkDirectory = Path.Combine(workAlias, "plan-output");
            using (var stdout = new StringWriter())
            {
                var result = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan", "--source-db", databasePath,
                        "--sessions-root", sessionsRoot, "--work-dir", aliasedWorkDirectory
                    },
                    stdout,
                    TextWriter.Null);

                Expect(
                    result.Handled && result.ExitCode == 2,
                    $"A work-directory reparse alias returned {result.ExitCode}: {stdout}");
                Expect(
                    !Directory.Exists(aliasedWorkDirectory),
                    "A reparse-alias validation failure created the work directory.");
                Expect(
                    stdout.ToString().Contains("\"reparse_path_not_supported\"", StringComparison.Ordinal),
                    "A reparse-alias validation failure was not explicit.");
            }

            await DeleteDirectoryLinkAsync(workAlias);

            var linkedSourceTarget = Path.Combine(root, "linked-source-target");
            Directory.CreateDirectory(linkedSourceTarget);
            await File.WriteAllTextAsync(
                Path.Combine(linkedSourceTarget, $"rollout-{Guid.NewGuid():D}.jsonl"),
                "{\"type\":\"event_msg\"}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await CreateDirectoryLinkAsync(nestedAlias, linkedSourceTarget);

            var nestedWorkDirectory = Path.Combine(root, "nested-link-output");
            using var nestedStdout = new StringWriter();
            var nestedResult = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", nestedWorkDirectory
                },
                nestedStdout,
                TextWriter.Null);

            Expect(
                nestedResult.Handled && nestedResult.ExitCode == 2,
                $"A nested source reparse point returned {nestedResult.ExitCode}: {nestedStdout}");
            Expect(
                !Directory.Exists(nestedWorkDirectory),
                "Nested reparse validation created a work directory.");
            Expect(
                nestedStdout.ToString().Contains("\"reparse_path_not_supported\"", StringComparison.Ordinal),
                "A nested source reparse failure was not explicit.");
        }
        finally
        {
            await DeleteDirectoryLinkAsync(nestedAlias);
            await DeleteDirectoryLinkAsync(workAlias);
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task PostFingerprintAppendPreservesSealedPrefixAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-{sessionId}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T00:00:00Z"), sessionId)}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var injectionCount = 0;
            var hooks = new AccountingRebuildPlanTestHooks(
                AfterSourceFingerprintVerifiedAsync: async (path, _) =>
                {
                    if (Interlocked.Increment(ref injectionCount) == 1)
                    {
                        await File.AppendAllTextAsync(
                            path,
                            "{\"type\":\"event_msg\",\"value\":2}\n",
                            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    }
                });

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null,
                hooks);

            Expect(
                result.Handled && result.ExitCode == 0,
                $"A safe post-fingerprint append returned {result.ExitCode}: {stdout}");
            var manifestPath = Path.Combine(workDirectory, "rebuild-manifest.json");
            var sourceManifestPath = Path.Combine(workDirectory, "source-manifest.jsonl");
            Expect(
                File.Exists(manifestPath),
                "A safe append did not produce an authoritative plan manifest.");
            var sourceLine = (await File.ReadAllLinesAsync(sourceManifestPath)).Single();
            using var sourceRecord = JsonDocument.Parse(sourceLine);
            var sealedLength = sourceRecord.RootElement.GetProperty("length").GetInt64();
            var physicalLength = new FileInfo(sourcePath).Length;
            Expect(
                sealedLength < physicalLength,
                "The plan did not retain the pre-append sealed length.");
            Expect(
                sourceRecord.RootElement.GetProperty("continuityFingerprint").GetString()
                    ?.StartsWith("v2:", StringComparison.Ordinal) == true,
                "The append-only prefix is missing its continuity fingerprint.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ArchivedSourceRetainsOriginalIdentityAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "frozen-sessions");
            var identitySessionsRoot = Path.Combine(
                root,
                "identity-sessions");
            var identityArchiveRoot = Path.Combine(
                root,
                "archived_sessions");
            var archiveRoot = Path.Combine(root, "frozen-archived-sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var shadowDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(identitySessionsRoot);
            Directory.CreateDirectory(identityArchiveRoot);
            Directory.CreateDirectory(archiveRoot);

            var sessionId = Guid.NewGuid().ToString("D");
            var recoveredSessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:00:00Z");
            var usage = new TokenUsage(11, 13, 17, 19, 23, 83);
            var recoveredUsage = new TokenUsage(2, 3, 5, 7, 11, 28);
            var originalSourcePath = Path.Combine(
                identitySessionsRoot,
                "2026",
                "07",
                "28",
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var archivedSourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var recoveredArchivePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-01-00-{recoveredSessionId}.jsonl");
            var tokenLine = CreateTokenLine(timestamp, usage);
            await File.WriteAllTextAsync(
                archivedSourcePath,
                $"{CreateSessionMetaLine(timestamp.AddMinutes(-1), sessionId)}\n"
                + $"{tokenLine}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await File.WriteAllTextAsync(
                recoveredArchivePath,
                $"{CreateSessionMetaLine(timestamp, recoveredSessionId)}\n"
                + $"{CreateTokenLine(timestamp.AddMinutes(1), recoveredUsage)}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await SeedSingleLegacyAccountingAsync(
                databasePath,
                originalSourcePath,
                sessionId,
                timestamp,
                tokenLine,
                usage);
            var databaseHash = await ComputeSha256Async(databasePath);
            var archiveHash = await ComputeSha256Async(archivedSourcePath);
            var recoveredArchiveHash = await ComputeSha256Async(
                recoveredArchivePath);

            using (var stdout = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan",
                        "--source-db", databasePath,
                        "--sessions-root", sessionsRoot,
                        "--archive-root", archiveRoot,
                        "--identity-sessions-root",
                        identitySessionsRoot,
                        "--identity-archive-root",
                        identityArchiveRoot,
                        "--source-scope-attestation",
                        "complete_codex_active_and_archive_copy",
                        "--work-dir", planDirectory
                    },
                    stdout,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The archived-source plan failed: {stdout}");
            }

            var sourceLines = await File.ReadAllLinesAsync(
                Path.Combine(planDirectory, "source-manifest.jsonl"));
            Expect(
                sourceLines.Length == 2,
                "The archive plan did not retain mapped and recovered sources.");
            var mappedLine = sourceLines.Single(
                line => line.Contains(
                    "\"sourceKind\":\"archive_mapped\"",
                    StringComparison.Ordinal));
            using (var sourceRecord = JsonDocument.Parse(mappedLine))
            {
                var record = sourceRecord.RootElement;
                Expect(
                    record.GetProperty("path").GetString()
                    == Path.GetFullPath(archivedSourcePath),
                    "The archived physical source path was not retained.");
                Expect(
                    record.GetProperty("originalSourcePath").GetString()
                    == Path.GetFullPath(originalSourcePath),
                    "The original active source identity was not retained.");
                Expect(
                    record.GetProperty("sourceKind").GetString()
                    == "archive_mapped",
                    "The archived source was not classified as mapped.");
            }
            var unmappedLine = sourceLines.Single(
                line => line.Contains(
                    "\"sourceKind\":\"archive_unmapped\"",
                    StringComparison.Ordinal));
            using (var sourceRecord = JsonDocument.Parse(unmappedLine))
            {
                var record = sourceRecord.RootElement;
                Expect(
                    record.GetProperty("path").GetString()
                    == Path.GetFullPath(recoveredArchivePath),
                    "The recovered archive physical path was not retained.");
                Expect(
                    record.GetProperty("originalSourcePath").ValueKind
                    == JsonValueKind.Null,
                    "An unmapped archive source fabricated an original path.");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                shadowDirectory);
            Expect(
                build.Result.ExitCode == 0,
                $"The archived-source shadow build failed: {build.Output}");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           shadowDirectory,
                           "build-summary.json"))))
            {
                var result = summary.RootElement;
                Expect(
                    result.GetProperty("status").GetString()
                    == "verified_candidate",
                    "The mapped archived source did not retain exact proof.");
                Expect(
                    result.GetProperty("activationEligible").GetBoolean(),
                    "The mapped archived source was not activation eligible.");
                Expect(
                    result.GetProperty("oldActiveExactTokens").GetInt64()
                    == usage.ReportedTotalTokens
                    && result.GetProperty("shadowExactTokens").GetInt64()
                    == usage.ReportedTotalTokens
                       + recoveredUsage.ReportedTotalTokens,
                    "The mapped archived source did not conserve exact tokens.");
                Expect(
                    result.GetProperty("recoveredExactTokens").GetInt64()
                    == recoveredUsage.ReportedTotalTokens,
                    "The unmapped archive source was not explicitly recovered.");
            }
            Expect(
                await ComputeSha256Async(databasePath) == databaseHash,
                "Archived-source planning changed the source database.");
            Expect(
                await ComputeSha256Async(archivedSourcePath) == archiveHash,
                "Archived-source planning or rebuilding changed the archive.");
            Expect(
                await ComputeSha256Async(recoveredArchivePath)
                == recoveredArchiveHash,
                "Recovered archive planning or rebuilding changed the archive.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FrozenActiveSourceRetainsOriginalIdentityAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var frozenSessionsRoot = Path.Combine(
                root,
                "frozen-sessions");
            var identitySessionsRoot = Path.Combine(
                root,
                "identity-sessions");
            var identityArchiveRoot = Path.Combine(
                root,
                "archived_sessions");
            var archiveRoot = Path.Combine(root, "frozen-archive");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(frozenSessionsRoot);
            Directory.CreateDirectory(identitySessionsRoot);
            Directory.CreateDirectory(identityArchiveRoot);
            Directory.CreateDirectory(archiveRoot);

            var sessionId = Guid.NewGuid().ToString("D");
            var relativePath = Path.Combine(
                "2026",
                "07",
                "28",
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var physicalPath = Path.Combine(
                frozenSessionsRoot,
                relativePath);
            var originalPath = Path.Combine(
                identitySessionsRoot,
                relativePath);
            Directory.CreateDirectory(
                Path.GetDirectoryName(physicalPath)!);
            var timestamp = DateTimeOffset.Parse(
                "2026-07-28T01:00:00Z");
            var usage = new TokenUsage(3, 5, 7, 11, 13, 39);
            var tokenLine = CreateTokenLine(timestamp, usage);
            await File.WriteAllTextAsync(
                physicalPath,
                $"{CreateSessionMetaLine(timestamp.AddMinutes(-1), sessionId)}\n"
                + $"{tokenLine}\n",
                new UTF8Encoding(false));
            await SeedSingleLegacyAccountingAsync(
                databasePath,
                originalPath,
                sessionId,
                timestamp,
                tokenLine,
                usage);

            var plan = await RunPlanAsync(
                databasePath,
                frozenSessionsRoot,
                archiveRoot,
                planDirectory,
                identitySessionsRoot,
                identityArchiveRoot,
                attestCompleteSourceScope: true);
            Expect(plan.Result.ExitCode == 0, $"The frozen-active plan failed: {plan.Output}");
            var sourceLine = (await File.ReadAllLinesAsync(
                Path.Combine(
                    planDirectory,
                    "source-manifest.jsonl"))).Single();
            using (var sourceRecord = JsonDocument.Parse(sourceLine))
            {
                var item = sourceRecord.RootElement;
                Expect(
                    item.GetProperty("path").GetString()
                    == Path.GetFullPath(physicalPath)
                    && item.GetProperty("originalSourcePath").GetString()
                    == Path.GetFullPath(originalPath)
                    && item.GetProperty("sourceKind").GetString()
                    == "active_mapped",
                    "The frozen active source identity contract is incorrect.");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 0,
                $"The frozen-active build failed: {build.Output}");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           outputDirectory,
                           "build-summary.json"))))
            {
                var item = summary.RootElement;
                Expect(
                    item.GetProperty("activationEligible").GetBoolean()
                    && item.GetProperty("oldActiveExactTokens").GetInt64()
                    == usage.ReportedTotalTokens
                    && item.GetProperty("shadowExactTokens").GetInt64()
                    == usage.ReportedTotalTokens,
                    "The frozen active source did not preserve exact accounting.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task NonCanonicalDatabasePathRetainsRawIdentityAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);

            var sessionId = Guid.NewGuid().ToString("D");
            var fileName =
                $"rollout-2026-07-28T01-15-00-{sessionId}.jsonl";
            var sourcePath = Path.Combine(sessionsRoot, fileName);
            var rawDatabasePath = Path.Combine(
                sessionsRoot,
                ".",
                fileName);
            Expect(
                rawDatabasePath != Path.GetFullPath(rawDatabasePath),
                "The noncanonical-path fixture was normalized unexpectedly.");
            var timestamp = DateTimeOffset.Parse(
                "2026-07-28T01:15:00Z");
            var usage = new TokenUsage(5, 7, 11, 13, 17, 53);
            var tokenLine = CreateTokenLine(timestamp, usage);
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp.AddMinutes(-1), sessionId)}\n"
                + $"{tokenLine}\n",
                new UTF8Encoding(false));
            await SeedSingleLegacyAccountingAsync(
                databasePath,
                rawDatabasePath,
                sessionId,
                timestamp,
                tokenLine,
                usage);

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(
                plan.Result.ExitCode == 0,
                $"The raw-path plan failed: {plan.Output}");
            var sourceLine = (await File.ReadAllLinesAsync(
                Path.Combine(
                    planDirectory,
                    "source-manifest.jsonl"))).Single();
            using (var sourceRecord = JsonDocument.Parse(sourceLine))
            {
                Expect(
                    sourceRecord.RootElement
                        .GetProperty("originalSourcePath")
                        .GetString()
                    == rawDatabasePath,
                    "The plan normalized away the database's raw event-key path identity.");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 0,
                $"The raw-path build failed: {build.Output}");
            using var summary = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(
                    outputDirectory,
                    "build-summary.json")));
            var item = summary.RootElement;
            Expect(
                item.GetProperty("activationEligible").GetBoolean()
                && item.GetProperty("conservativeUnknownTokens").GetInt64()
                == 0
                && item.GetProperty("oldActiveExactTokens").GetInt64()
                == usage.ReportedTotalTokens
                && item.GetProperty("shadowExactTokens").GetInt64()
                == usage.ReportedTotalTokens,
                "The raw database path identity did not bridge exact accounting.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task CrossRootCanonicalDuplicateFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var sessionId = Guid.NewGuid().ToString("D");
            var activePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var archivePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            const string line = "{\"type\":\"event_msg\"}\n";
            await File.WriteAllTextAsync(
                activePath,
                line,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await File.WriteAllTextAsync(
                archivePath,
                line,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var databaseHash = await ComputeSha256Async(databasePath);
            var activeHash = await ComputeSha256Async(activePath);
            var archiveHash = await ComputeSha256Async(archivePath);

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan",
                    "--source-db", databasePath,
                    "--sessions-root", sessionsRoot,
                    "--archive-root", archiveRoot,
                    "--source-scope-attestation",
                    "complete_codex_active_and_archive_copy",
                    "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);
            Expect(
                result.Handled && result.ExitCode == 3,
                $"A cross-root canonical duplicate returned {result.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains(
                    "\"source_changed\"",
                    StringComparison.Ordinal),
                "The cross-root duplicate was not reported as changed source evidence.");
            Expect(
                !File.Exists(Path.Combine(
                    workDirectory,
                    "rebuild-manifest.json")),
                "A cross-root canonical duplicate produced an authoritative plan.");
            Expect(
                await ComputeSha256Async(databasePath) == databaseHash
                && await ComputeSha256Async(activePath) == activeHash
                && await ComputeSha256Async(archivePath) == archiveHash,
                "Cross-root duplicate detection changed a sealed input.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FilenameMetadataSessionMismatchFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);
            await InitializeDatabaseAsync(databasePath);
            var fileSessionId = Guid.NewGuid().ToString("D");
            var metadataSessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-45-00-{fileSessionId}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T01:45:00Z"), metadataSessionId)}\n"
                + $"{CreateTokenLine(DateTimeOffset.Parse("2026-07-28T01:46:00Z"), new TokenUsage(1, 2, 3, 4, 5, 15))}\n",
                new UTF8Encoding(false));
            var sourceHash = await ComputeSha256Async(sourcePath);

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan",
                    "--source-db", databasePath,
                    "--sessions-root", sessionsRoot,
                    "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);
            Expect(
                result.Handled && result.ExitCode == 5,
                $"A filename/session_meta mismatch returned {result.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains(
                    "filename identity does not match",
                    StringComparison.Ordinal),
                "The filename/session_meta mismatch did not disclose its identity failure.");
            Expect(
                await ComputeSha256Async(sourcePath) == sourceHash,
                "Identity validation changed the mismatched source.");
            Expect(
                !File.Exists(Path.Combine(
                    workDirectory,
                    "rebuild-manifest.json")),
                "A filename/session_meta mismatch produced an authoritative plan.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task SameRootMetadataSessionDuplicateFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);
            await InitializeDatabaseAsync(databasePath);
            var sessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:50:00Z");
            var firstPath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-50-00-{sessionId}.jsonl");
            var secondPath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-50-01-{sessionId}.jsonl");
            var source =
                $"{CreateSessionMetaLine(timestamp, sessionId)}\n"
                + $"{CreateTokenLine(timestamp.AddMinutes(1), new TokenUsage(1, 2, 3, 4, 5, 15))}\n";
            await File.WriteAllTextAsync(
                firstPath,
                source,
                new UTF8Encoding(false));
            await File.WriteAllTextAsync(
                secondPath,
                source,
                new UTF8Encoding(false));
            var firstHash = await ComputeSha256Async(firstPath);
            var secondHash = await ComputeSha256Async(secondPath);

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan",
                    "--source-db", databasePath,
                    "--sessions-root", sessionsRoot,
                    "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);
            Expect(
                result.Handled && result.ExitCode == 3,
                $"A same-root metadata session duplicate returned {result.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains(
                    "\"source_changed\"",
                    StringComparison.Ordinal)
                && stdout.ToString().Contains(
                    "Multiple physical JSONL sources claim session",
                    StringComparison.Ordinal),
                "The same-root duplicate did not disclose its fail-closed identity result.");
            Expect(
                await ComputeSha256Async(firstPath) == firstHash
                && await ComputeSha256Async(secondPath) == secondHash,
                "Same-root duplicate detection changed a source.");
            Expect(
                !File.Exists(Path.Combine(
                    workDirectory,
                    "rebuild-manifest.json")),
                "A same-root metadata session duplicate produced an authoritative plan.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FinalSealSourceSetChangeReturnsChangedExitCodeAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var sessionId = Guid.NewGuid().ToString("D");
            await File.WriteAllTextAsync(
                Path.Combine(sessionsRoot, $"rollout-{sessionId}.jsonl"),
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T00:00:00Z"), sessionId)}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var hooks = new AccountingRebuildPlanTestHooks(
                BeforeFinalManifestPublishAsync: async (_, _) =>
                {
                    await File.WriteAllTextAsync(
                        Path.Combine(sessionsRoot, $"rollout-{Guid.NewGuid():D}.jsonl"),
                        "{\"type\":\"event_msg\",\"late\":true}\n",
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                });

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null,
                hooks);

            Expect(
                result.Handled && result.ExitCode == 3,
                $"A final-seal source-set change returned {result.ExitCode}: {stdout}");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "A final-seal source-set change produced an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FinalSealWalCommitReturnsChangedExitCodeAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            await using (var setup = new SqliteConnection(
                             CreateReadWriteConnectionString(databasePath)))
            {
                await setup.OpenAsync();
                await using var command = setup.CreateCommand();
                command.CommandText =
                    "CREATE TABLE accounting_rebuild_final_seal_probe (id INTEGER PRIMARY KEY);";
                await command.ExecuteNonQueryAsync();
            }

            var hooks = new AccountingRebuildPlanTestHooks(
                BeforeFinalManifestPublishAsync: async (_, cancellationToken) =>
                {
                    await using var writer = new SqliteConnection(
                        CreateReadWriteConnectionString(databasePath));
                    await writer.OpenAsync(cancellationToken);
                    await using var command = writer.CreateCommand();
                    command.CommandText =
                        "INSERT INTO accounting_rebuild_final_seal_probe DEFAULT VALUES;";
                    await command.ExecuteNonQueryAsync(cancellationToken);
                });

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null,
                hooks);

            Expect(
                result.Handled && result.ExitCode == 3,
                $"A final-seal WAL commit returned {result.ExitCode}: {stdout}");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "A final-seal WAL commit produced an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task CorruptedManifestCandidateFailsBeforePublicationAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var hooks = new AccountingRebuildPlanTestHooks(
                BeforeFinalManifestPublishAsync: async (temporaryPath, _) =>
                {
                    await File.AppendAllTextAsync(
                        temporaryPath,
                        "{\"corrupted\":true}\n",
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                });

            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null,
                hooks);

            Expect(
                result.Handled && result.ExitCode == 5,
                $"A corrupted manifest candidate returned {result.ExitCode}: {stdout}");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "A corrupted manifest candidate became authoritative.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FinalSealCancellationLeavesNoManifestAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            using var cancellation = new CancellationTokenSource();
            var hooks = new AccountingRebuildPlanTestHooks(
                BeforeFinalManifestPublishAsync: (_, _) =>
                {
                    cancellation.Cancel();
                    return Task.CompletedTask;
                });
            using var stdout = new StringWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null,
                hooks,
                cancellation.Token);

            Expect(
                result.Handled && result.ExitCode == 5,
                $"Final-seal cancellation returned {result.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains("\"errorCode\":\"canceled\"", StringComparison.Ordinal),
                "Final-seal cancellation did not use the explicit canceled code.");
            Expect(
                stdout.ToString().Contains("\"retryRequiresNewWorkDirectory\":true", StringComparison.Ordinal),
                "Final-seal cancellation did not explain retry behavior.");
            Expect(
                !File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "Final-seal cancellation left an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task CompletionOutputFailurePreservesCommittedSuccessAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            using var stdout = new ThrowOnSecondLineTextWriter();
            var result = await AccountingRebuildPlanCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "plan", "--source-db", databasePath,
                    "--sessions-root", sessionsRoot, "--work-dir", workDirectory
                },
                stdout,
                TextWriter.Null);

            Expect(
                result.Handled && result.ExitCode == 0,
                "A completion-log failure invalidated a committed plan.");
            Expect(
                stdout.AttemptedLineCount == 2,
                "The completion-log failure fixture did not trigger exactly at commit reporting.");
            var manifestPath = Path.Combine(workDirectory, "rebuild-manifest.json");
            Expect(
                File.Exists(manifestPath),
                "The plan was not committed before the completion-log failure.");
            using var manifest = JsonDocument.Parse(
                await File.ReadAllTextAsync(manifestPath));
            Expect(
                manifest.RootElement.GetProperty("kind").GetString()
                    == "tokenscope-accounting-rebuild-plan",
                "The committed manifest is not valid plan evidence.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ShadowRebuildIsDeterministicAndAuditableAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var firstOutput = Path.Combine(root, "shadow-first");
            var secondOutput = Path.Combine(root, "shadow-second");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);

            var sessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:00:00Z");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var firstUsage = new TokenUsage(10, 20, 30, 40, 50, 150);
            var secondUsage = new TokenUsage(13, 25, 37, 51, 65, 191);
            var sessionMeta = CreateSessionMetaLine(
                timestamp.AddMinutes(-1),
                sessionId);
            var firstTokenLine = CreateTokenLine(timestamp, firstUsage);
            var secondTokenLine = CreateTokenLine(
                timestamp.AddMinutes(1),
                secondUsage);
            var thirdTokenLine = CreateTokenLine(
                timestamp.AddMinutes(2),
                secondUsage);
            var fourthTokenLine = CreateTokenLine(
                timestamp.AddMinutes(3),
                secondUsage);
            var fifthTokenLine = CreateTokenLine(
                timestamp.AddMinutes(4),
                secondUsage);
            await File.WriteAllTextAsync(
                sourcePath,
                $"{sessionMeta}\n"
                + $"{CreateQuotaOnlyTokenLine(timestamp.AddSeconds(-1))}\n"
                + $"{firstTokenLine}\n{secondTokenLine}\n"
                + $"{thirdTokenLine}\n{fourthTokenLine}\n{fifthTokenLine}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var tokenlessSessionId = Guid.NewGuid().ToString("D");
            var tokenlessSourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T00-58-00-{tokenlessSessionId}.jsonl");
            var tokenlessForkMetadata = JsonSerializer.Serialize(
                new
                {
                    timestamp = timestamp.AddMinutes(-2).ToString("O"),
                    type = "session_meta",
                    payload = new
                    {
                        id = tokenlessSessionId,
                        forked_from_id = sessionId,
                        parent_thread_id = sessionId,
                        cwd = @"C:\fixture",
                        cli_version = "spec"
                    }
                });
            await File.WriteAllTextAsync(
                tokenlessSourcePath,
                $"{tokenlessForkMetadata}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var untrustedNonemptyCheckpoint =
                new HistoryBackfillCheckpoint(
                    "untrusted-nonempty.jsonl",
                    1,
                    1,
                    timestamp,
                    "complete",
                    null,
                    Guid.NewGuid().ToString("D"),
                    null,
                    SequenceTrusted: false,
                    TokenEvents: 1,
                    ExactSamples: 0,
                    ParseErrors: 0,
                    SkippedOversizedLines: 0,
                    UpdatedAt: timestamp,
                    CompletedAt: timestamp);
            Expect(
                !AccountingShadowRebuildCommand
                    .IsExactSequenceTrustedForReplayHealth(
                        untrustedNonemptyCheckpoint),
                "A nonempty untrusted token sequence was accepted by replay health.");
            await SeedLegacyDuplicateAccountingAsync(
                databasePath,
                sourcePath,
                Path.Combine(root, "unused-legacy-copy.jsonl"),
                sessionId,
                timestamp,
                firstTokenLine,
                secondTokenLine,
                firstUsage,
                secondUsage,
                includePathDuplicate: false);
            var databaseHash = await ComputeSha256Async(databasePath);
            var sealedSourceHash = await ComputeSha256Async(sourcePath);

            using (var planStdout = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan", "--source-db", databasePath,
                        "--sessions-root", sessionsRoot,
                        "--archive-root", archiveRoot,
                        "--source-scope-attestation",
                        "complete_codex_active_and_archive_copy",
                        "--work-dir", planDirectory
                    },
                    planStdout,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The fixture plan failed: {planStdout}");
            }
            var planManifestHash = await ComputeSha256Async(
                Path.Combine(planDirectory, "rebuild-manifest.json"));
            var sourceManifestHash = await ComputeSha256Async(
                Path.Combine(planDirectory, "source-manifest.jsonl"));
            var backupHash = await ComputeSha256Async(
                Path.Combine(planDirectory, "source-backup.db"));
            Expect(
                await ComputeSha256Async(sourcePath) == sealedSourceHash,
                "Planning changed the source JSONL fixture.");
            var firstResult = await RunShadowBuildAsync(
                planDirectory,
                firstOutput);
            Expect(
                firstResult.Result.ExitCode == 0,
                $"The first shadow build failed: {firstResult.Output}");
            var secondResult = await RunShadowBuildAsync(
                planDirectory,
                secondOutput);
            Expect(
                secondResult.Result.ExitCode == 0,
                $"The second shadow build failed: {secondResult.Output}");

            var firstSummaryPath = Path.Combine(firstOutput, "build-summary.json");
            var secondSummaryPath = Path.Combine(secondOutput, "build-summary.json");
            var firstManifestPath = Path.Combine(firstOutput, "shadow-manifest.json");
            var secondManifestPath = Path.Combine(secondOutput, "shadow-manifest.json");
            var firstAuditPath = Path.Combine(firstOutput, "accounting-audit.jsonl");
            Expect(File.Exists(firstSummaryPath), "The first build summary is missing.");
            Expect(File.Exists(firstManifestPath), "The first authoritative shadow manifest is missing.");
            Expect(File.Exists(secondManifestPath), "The second authoritative shadow manifest is missing.");
            Expect(File.Exists(firstAuditPath), "The accounting audit is missing.");

            using var firstSummary = JsonDocument.Parse(
                await File.ReadAllTextAsync(firstSummaryPath));
            using var secondSummary = JsonDocument.Parse(
                await File.ReadAllTextAsync(secondSummaryPath));
            var firstRoot = firstSummary.RootElement;
            var secondRoot = secondSummary.RootElement;
            Expect(firstRoot.GetProperty("status").GetString() == "verified_candidate", "Shadow summary did not remain a non-authoritative verified candidate.");
            Expect(!firstRoot.GetProperty("authoritative").GetBoolean(), "The pre-commit summary claimed authority.");
            Expect(firstRoot.GetProperty("activationEligible").GetBoolean(), "A fully proven candidate was not activation eligible.");
            Expect(
                firstRoot.GetProperty("sourceScope").GetString()
                == "operator_attested_active_and_archive_copy"
                && firstRoot.GetProperty("replayHealthPassed").GetBoolean(),
                "The verified candidate did not prove complete source scope and replay health.");
            Expect(firstRoot.GetProperty("firstPassExactTokens").GetInt64() == 191, "First pass exact total is wrong.");
            Expect(firstRoot.GetProperty("secondPassExactTokenDelta").GetInt64() == 0, "Second pass changed exact tokens.");
            Expect(firstRoot.GetProperty("secondPassExactRowDelta").GetInt64() == 0, "Second pass changed exact rows.");
            Expect(firstRoot.GetProperty("oldActiveExactTokens").GetInt64() == 191, "Old exact total is wrong.");
            Expect(firstRoot.GetProperty("shadowExactTokens").GetInt64() == 191, "Shadow exact total is wrong.");
            Expect(firstRoot.GetProperty("pathDuplicateTokens").GetInt64() == 0, "A unique source was classified as a path duplicate.");
            Expect(firstRoot.GetProperty("recoveredExactTokens").GetInt64() == 0, "A fully retained source was classified as recovered.");
            Expect(firstRoot.GetProperty("unexplainedDecreaseTokens").GetInt64() == 0, "A known decrease remained unexplained.");
            Expect(
                firstRoot.GetProperty("auditNewAllocation").GetProperty("total").GetInt64() == 191,
                "Audit NewDelta allocations do not equal the shadow exact vector.");
            Expect(firstRoot.GetProperty("quickCheck").GetString() == "ok", "Shadow quick_check failed.");
            Expect(firstRoot.GetProperty("foreignKeyViolations").GetInt64() == 0, "Shadow foreign keys failed.");
            Expect(firstRoot.GetProperty("logicalDuplicateGroups").GetInt64() == 0, "Shadow logical uniqueness failed.");
            Expect(firstRoot.GetProperty("logicalConflictGroups").GetInt64() == 0, "Quota-only ordinal drift created logical conflicts.");
            Expect(firstRoot.GetProperty("conservationPassed").GetBoolean(), "Shadow aggregation did not conserve.");
            Expect(
                firstRoot.GetProperty("logicalDataSha256").GetString()
                    == secondRoot.GetProperty("logicalDataSha256").GetString(),
                "Two builds from the same plan produced different logical data.");

            await using (var shadow = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = Path.Combine(firstOutput, "shadow.db"),
                                 Mode = SqliteOpenMode.ReadOnly,
                                 Pooling = false
                             }.ToString()))
            {
                await shadow.OpenAsync();
                await using var quotaCount = shadow.CreateCommand();
                quotaCount.CommandText = "SELECT COUNT(*) FROM quota_samples;";
                Expect(
                    Convert.ToInt64(await quotaCount.ExecuteScalarAsync()) == 1,
                    "The quota-only event was not retained exactly once in the shadow.");
                await using var tokenlessCount = shadow.CreateCommand();
                tokenlessCount.CommandText =
                    """
                    SELECT COUNT(*)
                    FROM history_backfill_files
                    WHERE state = 'complete'
                      AND sequence_trusted = 0
                      AND token_events = 0
                      AND exact_samples = 0
                      AND parse_errors = 0
                      AND skipped_oversized_lines = 0;
                    """;
                Expect(
                    Convert.ToInt64(await tokenlessCount.ExecuteScalarAsync())
                    == 1,
                    "A clean tokenless fork did not exercise and pass the untrusted zero-event replay branch.");
            }

            var auditLines = await File.ReadAllLinesAsync(firstAuditPath);
            Expect(
                auditLines.Any(line => line.Contains("\"mergeReason\":\"retained_exact\"", StringComparison.Ordinal))
                && auditLines.All(line => !line.Contains("\"mergeReason\":\"path_duplicate\"", StringComparison.Ordinal)),
                "The unique-source audit did not distinguish retained exact data from path duplicates.");
            Expect(
                auditLines.All(line => IsValidJson(line)),
                "The audit file contains invalid JSONL.");
            Expect(
                !File.Exists(Path.Combine(firstOutput, "shadow.db-wal"))
                || new FileInfo(Path.Combine(firstOutput, "shadow.db-wal")).Length == 0,
                "A non-empty WAL remained beside the authoritative shadow database.");

            Expect(await ComputeSha256Async(databasePath) == databaseHash, "Shadow build changed the source database.");
            Expect(
                await ComputeSha256Async(sourcePath) == sealedSourceHash,
                "Shadow build changed a source JSONL file.");
            Expect(
                await ComputeSha256Async(Path.Combine(planDirectory, "rebuild-manifest.json")) == planManifestHash,
                "Shadow build changed the plan manifest.");
            Expect(
                await ComputeSha256Async(Path.Combine(planDirectory, "source-manifest.jsonl")) == sourceManifestHash,
                "Shadow build changed the source manifest.");
            Expect(
                await ComputeSha256Async(Path.Combine(planDirectory, "source-backup.db")) == backupHash,
                "Shadow build changed the online backup.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task LegacyFormat5DuplicateAuditRemainsConservativeAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            var sessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T02:30:00Z");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T02-30-00-{sessionId}.jsonl");
            var copiedSourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T02-30-01-{sessionId}.jsonl");
            var firstUsage = new TokenUsage(10, 20, 30, 40, 50, 150);
            var secondUsage = new TokenUsage(13, 25, 37, 51, 65, 191);
            var sessionMeta = CreateSessionMetaLine(
                timestamp.AddMinutes(-1),
                sessionId);
            var firstTokenLine = CreateTokenLine(timestamp, firstUsage);
            var secondTokenLine = CreateTokenLine(
                timestamp.AddMinutes(1),
                secondUsage);
            var sourceText =
                $"{sessionMeta}\n{firstTokenLine}\n{secondTokenLine}\n";
            await File.WriteAllTextAsync(
                sourcePath,
                sourceText,
                new UTF8Encoding(false));
            await SeedLegacyDuplicateAccountingAsync(
                databasePath,
                sourcePath,
                copiedSourcePath,
                sessionId,
                timestamp,
                firstTokenLine,
                secondTokenLine,
                firstUsage,
                secondUsage);

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(
                plan.Result.ExitCode == 0,
                $"The legacy compatibility seed plan failed: {plan.Output}");
            await File.WriteAllTextAsync(
                copiedSourcePath,
                sourceText,
                new UTF8Encoding(false));

            var sourceManifestPath = Path.Combine(
                planDirectory,
                "source-manifest.jsonl");
            var originalRecord = (
                await File.ReadAllTextAsync(sourceManifestPath))
                .TrimEnd('\r', '\n');
            var copiedRecord =
                JsonNode.Parse(originalRecord)?.AsObject()
                ?? throw new InvalidOperationException(
                    "The legacy source fixture did not parse.");
            copiedRecord["path"] = copiedSourcePath;
            copiedRecord["originalSourcePath"] = copiedSourcePath;
            await File.WriteAllTextAsync(
                sourceManifestPath,
                $"{originalRecord}\n{copiedRecord.ToJsonString()}\n",
                new UTF8Encoding(false));

            var planManifestPath = Path.Combine(
                planDirectory,
                "rebuild-manifest.json");
            var planManifest =
                JsonNode.Parse(await File.ReadAllTextAsync(planManifestPath))
                    ?.AsObject()
                ?? throw new InvalidOperationException(
                    "The legacy plan fixture did not parse.");
            planManifest["formatVersion"] = 5;
            planManifest["sourceManifestSha256"] =
                await ComputeSha256Async(sourceManifestPath);
            planManifest["sourceFileCount"] = 2;
            await File.WriteAllTextAsync(
                planManifestPath,
                $"{planManifest.ToJsonString()}\n",
                new UTF8Encoding(false));

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"The legacy duplicate audit returned {build.Result.ExitCode}: {build.Output}");
            var summaryPath = Path.Combine(
                outputDirectory,
                "build-summary.json");
            var auditPath = Path.Combine(
                outputDirectory,
                "accounting-audit.jsonl");
            Expect(
                File.Exists(summaryPath) && File.Exists(auditPath),
                "The non-activatable legacy audit evidence is missing.");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(summaryPath)))
            {
                var item = summary.RootElement;
                var pathDuplicate = item.GetProperty("pathDuplicate");
                var auditNewAllocation =
                    item.GetProperty("auditNewAllocation");
                Expect(
                    !item.GetProperty("activationEligible").GetBoolean()
                    && item.GetProperty("sourceScope").GetString()
                    == "unattested_active_and_archive_copy"
                    && item.GetProperty("sourceScopeProof").GetString()
                    == "legacy_unattested"
                    && item.GetProperty("oldActiveExactTokens").GetInt64()
                    == 232
                    && item.GetProperty("shadowExactTokens").GetInt64()
                    == 191
                    && item.GetProperty("pathDuplicateTokens").GetInt64()
                    == 41
                    && pathDuplicate.GetProperty("input").GetInt64() == 3
                    && pathDuplicate.GetProperty("cachedInput").GetInt64()
                    == 5
                    && pathDuplicate.GetProperty("cacheWriteInput").GetInt64()
                    == 7
                    && pathDuplicate.GetProperty("output").GetInt64() == 11
                    && pathDuplicate.GetProperty("reasoningOutput").GetInt64()
                    == 15
                    && pathDuplicate.GetProperty("total").GetInt64() == 41
                    && auditNewAllocation.GetProperty("input").GetInt64()
                    == 13
                    && auditNewAllocation.GetProperty("cachedInput").GetInt64()
                    == 25
                    && auditNewAllocation
                        .GetProperty("cacheWriteInput")
                        .GetInt64()
                    == 37
                    && auditNewAllocation.GetProperty("output").GetInt64()
                    == 51
                    && auditNewAllocation
                        .GetProperty("reasoningOutput")
                        .GetInt64()
                    == 65
                    && auditNewAllocation.GetProperty("total").GetInt64()
                    == 191
                    && item.GetProperty("conservationPassed").GetBoolean()
                    && item.GetProperty("unexplainedDecreaseTokens")
                        .GetInt64()
                    == 0,
                    "The legacy duplicate audit lost its conservative allocation contract.");
            }

            var duplicateLine = (
                await File.ReadAllLinesAsync(auditPath))
                .Single(line => line.Contains(
                    "\"mergeReason\":\"path_duplicate\"",
                    StringComparison.Ordinal));
            using (var duplicate = JsonDocument.Parse(duplicateLine))
            {
                Expect(
                    duplicate.RootElement
                        .GetProperty("newDelta")
                        .EnumerateObject()
                        .All(static property =>
                            property.Value.GetInt64() == 0),
                    "A legacy path duplicate allocated shadow tokens twice.");
            }

            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A legacy unattested duplicate-source plan became authoritative.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ShadowRebuildRejectsChangedInputsAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var changedSourceOutput = Path.Combine(root, "changed-source-output");
            var changedPlanOutput = Path.Combine(root, "changed-plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var sessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T02:00:00Z");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T02-00-00-{sessionId}.jsonl");
            var originalText =
                $"{CreateSessionMetaLine(timestamp.AddMinutes(-1), sessionId)}\n"
                + $"{CreateTokenLine(timestamp, new TokenUsage(100, 0, 0, 0, 0, 100))}\n";
            await File.WriteAllTextAsync(
                sourcePath,
                originalText,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            using (var stdout = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan", "--source-db", databasePath,
                        "--sessions-root", sessionsRoot, "--work-dir", planDirectory
                    },
                    stdout,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The changed-input fixture plan failed: {stdout}");
            }
            var databaseHash = await ComputeSha256Async(databasePath);
            var planManifestHash = await ComputeSha256Async(
                Path.Combine(planDirectory, "rebuild-manifest.json"));
            var sourceManifestHash = await ComputeSha256Async(
                Path.Combine(planDirectory, "source-manifest.jsonl"));

            var rewrittenText = originalText.Replace(
                "\"total_tokens\":100",
                "\"total_tokens\":101",
                StringComparison.Ordinal);
            Expect(
                rewrittenText.Length == originalText.Length,
                "The same-length rewrite fixture changed length.");
            await File.WriteAllTextAsync(
                sourcePath,
                rewrittenText,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            using (var changedSourceStdout = new StringWriter())
            {
                var changedSource = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "build",
                        "--plan-dir", planDirectory,
                        "--output-dir", changedSourceOutput
                    },
                    changedSourceStdout,
                    TextWriter.Null);
                Expect(
                    changedSource.ExitCode == 3,
                    $"A rewritten source returned {changedSource.ExitCode}: {changedSourceStdout}");
                Expect(
                    !File.Exists(Path.Combine(changedSourceOutput, "shadow-manifest.json")),
                    "A rewritten source produced an authoritative shadow manifest.");
            }

            await File.AppendAllTextAsync(
                Path.Combine(planDirectory, "source-backup.db"),
                "corruption",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            using (var changedPlanStdout = new StringWriter())
            {
                var changedPlan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "build",
                        "--plan-dir", planDirectory,
                        "--output-dir", changedPlanOutput
                    },
                    changedPlanStdout,
                    TextWriter.Null);
                Expect(
                    changedPlan.ExitCode == 2,
                    $"A changed backup returned {changedPlan.ExitCode}: {changedPlanStdout}");
                Expect(
                    !Directory.Exists(changedPlanOutput),
                    "A changed plan artifact created a shadow output directory.");
            }

            Expect(await ComputeSha256Async(databasePath) == databaseHash, "Failed shadow builds changed the source database.");
            Expect(
                await ComputeSha256Async(Path.Combine(planDirectory, "rebuild-manifest.json")) == planManifestHash,
                "Failed shadow builds changed the plan manifest.");
            Expect(
                await ComputeSha256Async(Path.Combine(planDirectory, "source-manifest.jsonl")) == sourceManifestHash,
                "Failed shadow builds changed the source manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task Schema6UnknownCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);

            var sessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T03:00:00Z");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T03-00-00-{sessionId}.jsonl");
            var absentCopyPath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T03-00-01-{sessionId}.jsonl");
            var oldFirst = CreateTokenLine(
                timestamp,
                new TokenUsage(10, 20, 30, 40, 50, 150));
            var oldSecond = CreateTokenLine(
                timestamp.AddMinutes(1),
                new TokenUsage(13, 25, 37, 51, 65, 191));
            await SeedLegacyDuplicateAccountingAsync(
                databasePath,
                sourcePath,
                absentCopyPath,
                sessionId,
                timestamp,
                oldFirst,
                oldSecond,
                new TokenUsage(10, 20, 30, 40, 50, 150),
                new TokenUsage(13, 25, 37, 51, 65, 191));
            await using (var connection = new SqliteConnection(
                             CreateReadWriteConnectionString(databasePath)))
            {
                await connection.OpenAsync();
                await using var forkShape = connection.CreateCommand();
                forkShape.CommandText =
                    """
                    UPDATE sessions
                    SET session_kind = 'fork',
                        parent_session_id = 'shape-only-parent'
                    WHERE provider = 'codex'
                      AND session_id = $session_id;
                    """;
                forkShape.Parameters.AddWithValue("$session_id", sessionId);
                await forkShape.ExecuteNonQueryAsync();
            }

            var newLine = CreateTokenLine(
                timestamp.AddHours(1),
                new TokenUsage(1, 2, 3, 4, 5, 15));
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp, sessionId)}\n{newLine}\n",
                new UTF8Encoding(false));
            var databaseHash = await ComputeSha256Async(databasePath);
            var sourceHash = await ComputeSha256Async(sourcePath);
            using (var stdout = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan",
                        "--source-db", databasePath,
                        "--sessions-root", sessionsRoot,
                        "--work-dir", planDirectory
                    },
                    stdout,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The schema-6 plan failed: {stdout}");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"Unknown schema-6 evidence did not fail closed: {build.Output}");
            var summaryPath = Path.Combine(
                outputDirectory,
                "build-summary.json");
            var auditPath = Path.Combine(
                outputDirectory,
                "accounting-audit.jsonl");
            Expect(File.Exists(summaryPath), "The partial candidate summary is missing.");
            Expect(File.Exists(auditPath), "The partial candidate audit is missing.");
            Expect(
                !File.Exists(Path.Combine(outputDirectory, "shadow-manifest.json")),
                "Unknown schema-6 evidence produced an authoritative manifest.");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(summaryPath)))
            {
                var summaryRoot = summary.RootElement;
                Expect(
                    summaryRoot.GetProperty("status").GetString()
                    == "partial_candidate",
                    "Unknown schema-6 evidence was not labeled partial.");
                Expect(
                    !summaryRoot.GetProperty("authoritative").GetBoolean()
                    && !summaryRoot
                        .GetProperty("activationEligible")
                        .GetBoolean(),
                    "Unknown schema-6 evidence remained activation eligible.");
                Expect(
                    summaryRoot
                        .GetProperty("activationBlockers")
                        .EnumerateArray()
                        .Any(
                            static item =>
                                item.GetString()
                                == "conservative_unknown"),
                    "The partial summary omitted the conservative-unknown blocker.");
            }

            var auditLines = await File.ReadAllLinesAsync(auditPath);
            Expect(
                auditLines.Any(
                    static line => line.Contains(
                        "\"mergeReason\":\"conservative_unknown\"",
                        StringComparison.Ordinal)),
                "Unmatched schema-6 rows were not retained as unknown.");
            Expect(
                auditLines.Any(
                    static line => line.Contains(
                        "\"mergeReason\":\"recovered_exact\"",
                        StringComparison.Ordinal)),
                "The independently replayed exact row was not identified.");
            Expect(
                auditLines.All(
                    static line => !line.Contains(
                        "\"mergeReason\":\"fork_baseline\"",
                        StringComparison.Ordinal)),
                "A fork-shaped session without prefix proof was guessed as fork baseline.");
            Expect(
                await ComputeSha256Async(databasePath) == databaseHash,
                "The partial audit changed the schema-6 source database.");
            Expect(
                await ComputeSha256Async(sourcePath) == sourceHash,
                "The partial audit changed the sealed JSONL source.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ReplayDegradationCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);

            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T01:00:00Z"), sessionId)}\n"
                + "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"\n",
                new UTF8Encoding(false));
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The degraded replay plan failed: {plan.Output}");

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"A degraded replay returned {build.Result.ExitCode}: {build.Output}");
            var summaryPath = Path.Combine(
                outputDirectory,
                "build-summary.json");
            Expect(File.Exists(summaryPath), "The degraded replay summary is missing.");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(summaryPath)))
            {
                var item = summary.RootElement;
                Expect(
                    !item.GetProperty("replayHealthPassed").GetBoolean()
                    && item.GetProperty("replayDegradedFileCount").GetInt32() == 1,
                    "The malformed token record was not reflected in replay health.");
                Expect(
                    item.GetProperty("activationBlockers")
                        .EnumerateArray()
                        .Any(
                            static blocker =>
                                blocker.GetString()
                                == "replay_incomplete_or_degraded"),
                    "The degraded replay blocker is missing.");
            }
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A degraded replay published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ForkAmbiguityProducesPartialAuditAsync()
    {
        await CreateThreadProvenanceScannerFocusedFixtureAsync();
        await MultipleCreateThreadSiblingsReplayAsync();
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);

            var timestamp = DateTimeOffset.Parse("2026-07-28T01:00:00Z");
            var healthySessionId = Guid.NewGuid().ToString("D");
            var healthySourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-00-00-{healthySessionId}.jsonl");
            await File.WriteAllTextAsync(
                healthySourcePath,
                $"{CreateSessionMetaLine(timestamp, healthySessionId)}\n"
                + $"{CreateTokenLine(timestamp.AddMinutes(1), new TokenUsage(1, 2, 3, 4, 5, 15))}\n",
                new UTF8Encoding(false));

            var ambiguousSessionId = Guid.NewGuid().ToString("D");
            var ambiguousSourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-02-00-{ambiguousSessionId}.jsonl");
            var ambiguousMetadata = JsonSerializer.Serialize(
                new
                {
                    timestamp = timestamp.AddMinutes(2).ToString("O"),
                    type = "session_meta",
                    payload = new
                    {
                        id = ambiguousSessionId,
                        forked_from_id = Guid.NewGuid().ToString("D"),
                        parent_thread_id = Guid.NewGuid().ToString("D"),
                        cwd = @"C:\fixture",
                        cli_version = "spec"
                    }
                });
            await File.WriteAllTextAsync(
                ambiguousSourcePath,
                $"{ambiguousMetadata}\n"
                + $"{CreateTokenLine(timestamp.AddMinutes(3), new TokenUsage(10, 20, 30, 40, 50, 150))}\n",
                new UTF8Encoding(false));

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(
                plan.Result.ExitCode == 0,
                $"The fork-ambiguity plan failed: {plan.Output}");

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"A fork-ambiguous replay returned {build.Result.ExitCode}: {build.Output}");

            var summaryPath = Path.Combine(
                outputDirectory,
                "build-summary.json");
            var auditPath = Path.Combine(
                outputDirectory,
                "accounting-audit.jsonl");
            Expect(
                File.Exists(summaryPath),
                "The fork-ambiguous replay did not emit a partial summary.");
            Expect(
                File.Exists(auditPath),
                "The fork-ambiguous replay did not emit a partial audit.");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(summaryPath)))
            {
                var item = summary.RootElement;
                Expect(
                    !item.GetProperty("firstPassReplayCompleted").GetBoolean()
                    && item.GetProperty("firstPassTerminalStatus").GetString()
                    == "no_eligible_files"
                    && !item.GetProperty("secondPassExecuted").GetBoolean(),
                    "The conservative replay boundary was not recorded explicitly.");
                Expect(
                    item.GetProperty("status").GetString() == "partial_candidate"
                    && !item.GetProperty("activationEligible").GetBoolean()
                    && !item.GetProperty("replayHealthPassed").GetBoolean(),
                    "The incomplete replay summary was not explicitly non-activatable.");
                Expect(
                    item.GetProperty("sourceFileCount").GetInt32() == 2
                    && item.GetProperty("replayCheckpointCount").GetInt32() == 1
                    && item.GetProperty("replayDegradedFileCount").GetInt32() == 1,
                    "The missing fork checkpoint was not quantified.");
                Expect(
                    item.GetProperty("activationBlockers")
                        .EnumerateArray()
                        .Any(
                            static blocker =>
                                blocker.GetString()
                                == "replay_incomplete_or_degraded"),
                    "The incomplete fork replay blocker is missing.");
                Expect(
                    item.GetProperty("recoveredExact").GetProperty("total").GetInt64()
                    == 15,
                    "The independently healthy replay was not retained in the partial audit.");
                var proofPath = item.GetProperty(
                        "independentCreateThreadProofPath")
                    .GetString();
                Expect(
                    proofPath
                    == Path.Combine(
                        outputDirectory,
                        "independent-create-thread-proofs.jsonl")
                    && File.Exists(proofPath),
                    "The partial summary did not retain its create-thread proof artifact.");
                Expect(
                    item.GetProperty(
                            "independentCreateThreadProofSha256")
                        .GetString()
                    == await ComputeSha256Async(proofPath!),
                    "The partial summary create-thread proof hash is not reproducible.");
            }

            var auditLines = await File.ReadAllLinesAsync(auditPath);
            Expect(
                auditLines.Any(
                    static line => line.Contains(
                        "\"mergeReason\":\"recovered_exact\"",
                        StringComparison.Ordinal)),
                "The partial audit did not retain the healthy recovered row.");
            Expect(
                auditLines.All(
                    static line => !line.Contains(
                        "\"mergeReason\":\"fork_baseline\"",
                        StringComparison.Ordinal)),
                "The ambiguous fork was incorrectly promoted to a proven fork baseline.");
            await using (var connection = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = Path.Combine(
                                     outputDirectory,
                                     "shadow.db"),
                                 Mode = SqliteOpenMode.ReadOnly,
                                 Pooling = false
                             }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    SELECT status, activation_eligible
                    FROM accounting_rebuild_runs;
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Expect(
                    await reader.ReadAsync()
                    && reader.GetString(0) == "partial_candidate"
                    && reader.GetInt64(1) == 0
                    && !await reader.ReadAsync(),
                    "The shadow database did not persist the partial non-eligible run.");
            }

            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A fork-ambiguous replay published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task IncompleteTailStopsAtMonotonicBoundaryAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);

            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T01:00:00Z"), sessionId)}\n"
                + "{\"timestamp\":\"2026-07-28T01:01:00Z\",\"type\":\"event_msg\"",
                new UTF8Encoding(false));

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(
                plan.Result.ExitCode == 0,
                $"The incomplete-tail plan failed: {plan.Output}");
            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"An incomplete-tail replay returned {build.Result.ExitCode}: {build.Output}");

            var summaryPath = Path.Combine(
                outputDirectory,
                "build-summary.json");
            Expect(
                File.Exists(summaryPath),
                "The incomplete-tail replay did not emit a partial summary.");
            using var summary = JsonDocument.Parse(
                await File.ReadAllTextAsync(summaryPath));
            var item = summary.RootElement;
            Expect(
                !item.GetProperty("firstPassReplayCompleted").GetBoolean()
                && item.GetProperty("firstPassTerminalStatus").GetString()
                == "no_eligible_files"
                && item.GetProperty("firstPassBatchCount").GetInt32() == 1,
                "The strict no-history route did not stop an incomplete-tail root in one fail-closed batch.");
            Expect(
                !item.GetProperty("secondPassExecuted").GetBoolean()
                && !item.GetProperty("activationEligible").GetBoolean()
                && item.GetProperty("activationBlockers")
                    .EnumerateArray()
                    .Any(
                        static blocker =>
                            blocker.GetString()
                            == "replay_incomplete_or_degraded"),
                "The incomplete-tail replay was not kept diagnostic-only.");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "An incomplete-tail replay published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task RawBridgeSessionMismatchCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);

            var oldSessionId = Guid.NewGuid().ToString("D");
            var fileSessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse(
                "2026-07-28T01:00:00Z");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-00-00-{fileSessionId}.jsonl");
            var usage = new TokenUsage(3, 5, 7, 11, 13, 39);
            var tokenLine = CreateTokenLine(timestamp, usage);
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp.AddMinutes(-1), fileSessionId)}\n"
                + $"{tokenLine}\n",
                new UTF8Encoding(false));
            await SeedSingleLegacyAccountingAsync(
                databasePath,
                sourcePath,
                oldSessionId,
                timestamp,
                tokenLine,
                usage);
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The identity-mismatch plan failed: {plan.Output}");

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"A cross-session raw bridge returned {build.Result.ExitCode}: {build.Output}");
            var auditLines = await File.ReadAllLinesAsync(
                Path.Combine(
                    outputDirectory,
                    "accounting-audit.jsonl"));
            var oldAudit = auditLines.Single(
                line => line.Contains(
                    $"\"sessionId\":\"{oldSessionId}\"",
                    StringComparison.OrdinalIgnoreCase));
            using (var audit = JsonDocument.Parse(oldAudit))
            {
                Expect(
                    audit.RootElement.GetProperty("mergeReason").GetString()
                    == "conservative_unknown"
                    && audit.RootElement
                        .GetProperty("newLogicalEventKey")
                        .ValueKind == JsonValueKind.Null,
                    "The old row crossed into a different session identity.");
            }
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A cross-session raw bridge published a manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task PostPlanArchiveAdditionFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The source-set plan failed: {plan.Output}");

            var sessionId = Guid.NewGuid().ToString("D");
            await File.WriteAllTextAsync(
                Path.Combine(
                    archiveRoot,
                    $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl"),
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T01:00:00Z"), sessionId)}\n",
                new UTF8Encoding(false));
            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 3,
                $"A post-plan archive source returned {build.Result.ExitCode}: {build.Output}");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A changed archive source set published a manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task PostPlanArchiveAppendFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                archiveRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:00:00Z");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp, sessionId)}\n"
                + $"{CreateTokenLine(timestamp, new TokenUsage(1, 2, 3, 4, 5, 15))}\n",
                new UTF8Encoding(false));
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The archive suffix plan failed: {plan.Output}");
            await File.AppendAllTextAsync(
                sourcePath,
                $"{CreateTokenLine(timestamp.AddMinutes(1), new TokenUsage(2, 4, 6, 8, 10, 30))}\n",
                new UTF8Encoding(false));

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 3,
                $"An archive suffix returned {build.Result.ExitCode}: {build.Output}");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "An archive suffix published a manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task PostPlanActiveAppendCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-00-00-{sessionId}.jsonl");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:00:00Z");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp, sessionId)}\n"
                + $"{CreateTokenLine(timestamp, new TokenUsage(1, 2, 3, 4, 5, 15))}\n",
                new UTF8Encoding(false));
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The active suffix plan failed: {plan.Output}");

            using var stdout = new StringWriter();
            var build = await AccountingShadowRebuildCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "build",
                    "--plan-dir", planDirectory,
                    "--output-dir", outputDirectory
                },
                stdout,
                TextWriter.Null,
                new AccountingShadowRebuildTestHooks(
                    BeforeFinalManifestPublishAsync:
                    async (_, _) =>
                    {
                        await File.AppendAllTextAsync(
                            sourcePath,
                            $"{CreateTokenLine(timestamp.AddMinutes(1), new TokenUsage(2, 4, 6, 8, 10, 30))}\n",
                            new UTF8Encoding(false));
                    }));
            Expect(
                build.ExitCode == 3,
                $"A late active suffix returned {build.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains(
                    "\"source_changed\"",
                    StringComparison.Ordinal),
                "The late active suffix was not reported as changed source evidence.");
            Expect(
                File.Exists(Path.Combine(
                    outputDirectory,
                    "build-summary.json")),
                "The late active suffix did not reach final sealing.");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A late active suffix published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ReplayCopyMutationCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-30-00-{sessionId}.jsonl");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:30:00Z");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp, sessionId)}\n"
                + $"{CreateTokenLine(timestamp, new TokenUsage(1, 2, 3, 4, 5, 15))}\n",
                new UTF8Encoding(false));
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(
                plan.Result.ExitCode == 0,
                $"The replay mutation plan failed: {plan.Output}");

            using var stdout = new StringWriter();
            var build = await AccountingShadowRebuildCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "build",
                    "--plan-dir", planDirectory,
                    "--output-dir", outputDirectory
                },
                stdout,
                TextWriter.Null,
                new AccountingShadowRebuildTestHooks(
                    BeforeFinalManifestPublishAsync:
                    async (_, _) =>
                    {
                        var replayPath = Directory
                            .EnumerateFiles(
                                Path.Combine(
                                    outputDirectory,
                                    "replay-sources"),
                                "*.jsonl",
                                SearchOption.AllDirectories)
                            .Single();
                        await using var stream = new FileStream(
                            replayPath,
                            FileMode.Open,
                            FileAccess.ReadWrite,
                            FileShare.Read);
                        var original = stream.ReadByte();
                        Expect(
                            original >= 0,
                            "The replay mutation fixture was empty.");
                        stream.Position = 0;
                        stream.WriteByte(
                            original == (byte)'{'
                                ? (byte)'['
                                : (byte)'{');
                        await stream.FlushAsync();
                        stream.Flush(flushToDisk: true);
                    }));
            Expect(
                build.ExitCode == 3,
                $"A late replay mutation returned {build.ExitCode}: {stdout}");
            Expect(
                stdout.ToString().Contains(
                    "\"source_changed\"",
                    StringComparison.Ordinal),
                "The late replay mutation was not reported as changed evidence.");
            Expect(
                File.Exists(Path.Combine(
                    outputDirectory,
                    "build-summary.json")),
                "The replay mutation did not reach final sealing.");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A mutated replay copy published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task FinalCommitLeaseBlocksArtifactMutationAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var sessionId = Guid.NewGuid().ToString("D");
            var timestamp = DateTimeOffset.Parse("2026-07-28T01:40:00Z");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-2026-07-28T01-40-00-{sessionId}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(timestamp, sessionId)}\n"
                + $"{CreateTokenLine(timestamp, new TokenUsage(1, 2, 3, 4, 5, 15))}\n",
                new UTF8Encoding(false));
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(
                plan.Result.ExitCode == 0,
                $"The final commit lease plan failed: {plan.Output}");

            var blockedPaths = new List<string>();
            var candidateRenameBlocked = false;
            string? candidatePath = null;
            using var stdout = new StringWriter();
            var build = await AccountingShadowRebuildCommand.TryRunAsync(
                new[]
                {
                    "accounting-rebuild", "build",
                    "--plan-dir", planDirectory,
                    "--output-dir", outputDirectory
                },
                stdout,
                TextWriter.Null,
                new AccountingShadowRebuildTestHooks(
                    AfterFinalProofAsync:
                    async (candidateManifestPath, cancellationToken) =>
                    {
                        candidatePath = candidateManifestPath;
                        var paths = new[]
                        {
                            Directory
                                .EnumerateFiles(
                                    Path.Combine(
                                        outputDirectory,
                                        "replay-sources"),
                                    "*.jsonl",
                                    SearchOption.AllDirectories)
                                .Single(),
                            Path.Combine(outputDirectory, "shadow.db"),
                            Path.Combine(
                                outputDirectory,
                                "replay-source-map.jsonl"),
                            Path.Combine(
                                outputDirectory,
                                "accounting-audit.jsonl"),
                            Path.Combine(
                                outputDirectory,
                                "build-summary.json"),
                            candidateManifestPath
                        };
                        foreach (var path in paths)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                await using var stream = new FileStream(
                                    path,
                                    FileMode.Open,
                                    FileAccess.ReadWrite,
                                    FileShare.Read);
                                await stream.WriteAsync(
                                    new byte[] { (byte)'!' },
                                    cancellationToken);
                                await stream.FlushAsync(cancellationToken);
                            }
                            catch (Exception exception) when (
                                exception is IOException
                                    or UnauthorizedAccessException)
                            {
                                blockedPaths.Add(path);
                            }
                        }

                        if (OperatingSystem.IsWindows())
                        {
                            try
                            {
                                File.Move(
                                    candidateManifestPath,
                                    $"{candidateManifestPath}.moved",
                                    overwrite: false);
                            }
                            catch (Exception exception) when (
                                exception is IOException
                                    or UnauthorizedAccessException)
                            {
                                candidateRenameBlocked = true;
                            }
                        }
                    }));
            Expect(
                build.ExitCode == 0,
                $"The final commit lease build failed: {stdout}");
            Expect(
                blockedPaths.Count == 6,
                $"The final commit lease blocked {blockedPaths.Count} of 6 authoritative artifacts.");
            Expect(
                !OperatingSystem.IsWindows()
                || candidateRenameBlocked,
                "The leased manifest candidate could still be renamed before commit.");
            Expect(
                File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "The unchanged lease-protected candidate was not committed.");
            Expect(
                candidatePath is not null
                && !File.Exists(candidatePath),
                "The temporary manifest link remained after exact-identity commit.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task SourceDatabaseGenerationDriftFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The generation plan failed: {plan.Output}");

            await using (var connection = new SqliteConnection(
                             CreateReadWriteConnectionString(databasePath)))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE generation_probe (value INTEGER NOT NULL);
                    INSERT INTO generation_probe(value) VALUES (1);
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 3,
                $"A stale database generation returned {build.Result.ExitCode}: {build.Output}");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "A stale database generation published a manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task InjectedPlanBackupSidecarFailsClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The sidecar plan failed: {plan.Output}");
            var backupPath = Path.Combine(
                planDirectory,
                "source-backup.db");
            var backupHash = await ComputeSha256Async(backupPath);
            await File.WriteAllBytesAsync(
                $"{backupPath}-wal",
                [1, 2, 3, 4, 5, 6, 7, 8]);

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"An injected plan sidecar returned {build.Result.ExitCode}: {build.Output}");
            Expect(
                await ComputeSha256Async(backupPath) == backupHash,
                "The injected sidecar test changed the sealed main backup.");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "An injected plan sidecar published a manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ActiveOnlyScopeCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            await InitializeDatabaseAsync(databasePath);
            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot: null,
                planDirectory);
            Expect(plan.Result.ExitCode == 0, $"The active-only plan failed: {plan.Output}");

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"An active-only scope returned {build.Result.ExitCode}: {build.Output}");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           outputDirectory,
                           "build-summary.json"))))
            {
                var item = summary.RootElement;
                Expect(
                    item.GetProperty("sourceScope").GetString()
                    == "active_only",
                    "The incomplete source scope was not disclosed.");
                Expect(
                    item.GetProperty("activationBlockers")
                        .EnumerateArray()
                        .Any(
                            static blocker =>
                                blocker.GetString()
                                == "incomplete_source_scope"),
                    "The incomplete source-scope blocker is missing.");
            }
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "An active-only scope published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task UnattestedArchiveScopeCannotActivateAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var unrelatedArchiveRoot = Path.Combine(
                root,
                "unrelated-empty-archive");
            var identityArchiveRoot = Path.Combine(
                root,
                "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(unrelatedArchiveRoot);
            Directory.CreateDirectory(identityArchiveRoot);
            await InitializeDatabaseAsync(databasePath);

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                unrelatedArchiveRoot,
                planDirectory,
                identitySessionsRoot: null,
                identityArchiveRoot: identityArchiveRoot,
                attestCompleteSourceScope: false);
            Expect(
                plan.Result.ExitCode == 0,
                $"The unattested-scope plan failed: {plan.Output}");
            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"An unattested archive scope returned {build.Result.ExitCode}: {build.Output}");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           outputDirectory,
                           "build-summary.json"))))
            {
                var item = summary.RootElement;
                Expect(
                    item.GetProperty("sourceScope").GetString()
                    == "unattested_active_and_archive_copy"
                    && item.GetProperty("sourceScopeProof").GetString()
                    == "unattested_frozen_copy",
                    "The unrelated archive root was presented as a proven full scope.");
                Expect(
                    item.GetProperty("activationBlockers")
                        .EnumerateArray()
                        .Any(
                            static blocker =>
                                blocker.GetString()
                                == "unattested_source_scope"),
                    "The unattested source-scope blocker is missing.");
            }

            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "An unattested archive root published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task TemporaryCodexNamedRootsCannotSelfAttestAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            await InitializeDatabaseAsync(databasePath);

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory,
                attestCompleteSourceScope: false);
            Expect(
                plan.Result.ExitCode == 0,
                $"The temporary-root plan failed: {plan.Output}");
            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 5,
                $"Temporary Codex-named roots returned {build.Result.ExitCode}: {build.Output}");
            using var summary = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(
                    outputDirectory,
                    "build-summary.json")));
            var item = summary.RootElement;
            Expect(
                item.GetProperty("sourceScopeProof").GetString()
                == "unattested_frozen_copy"
                && item.GetProperty("activationBlockers")
                    .EnumerateArray()
                    .Any(
                        static blocker =>
                            blocker.GetString()
                            == "unattested_source_scope"),
                "Temporary sessions/archived_sessions directories self-attested as canonical.");
            Expect(
                !File.Exists(Path.Combine(
                    outputDirectory,
                    "shadow-manifest.json")),
                "Temporary Codex-named roots published an authoritative manifest.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ConfiguredCodexHomeDefinesCanonicalScopeAsync()
    {
        var root = CreateRoot();
        var previousCodexHome = Environment.GetEnvironmentVariable(
            "CODEX_HOME");
        try
        {
            var codexHome = Path.Combine(root, "configured-codex-home");
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(codexHome, "sessions");
            var archiveRoot = Path.Combine(
                codexHome,
                "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            Environment.SetEnvironmentVariable(
                "CODEX_HOME",
                codexHome);
            await InitializeDatabaseAsync(databasePath);

            var plan = await RunPlanAsync(
                databasePath,
                sessionsRoot,
                archiveRoot,
                planDirectory,
                attestCompleteSourceScope: false);
            Expect(
                plan.Result.ExitCode == 0,
                $"The configured-CODEX_HOME plan failed: {plan.Output}");
            using (var manifest = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           planDirectory,
                           "rebuild-manifest.json"))))
            {
                Expect(
                    manifest.RootElement
                        .GetProperty("sourceScopeProof")
                        .GetString()
                    == "canonical_roots",
                    "The shared Codex path resolver ignored CODEX_HOME.");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 0,
                $"The configured-CODEX_HOME build failed: {build.Output}");
            using var summary = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(
                    outputDirectory,
                    "build-summary.json")));
            Expect(
                summary.RootElement
                    .GetProperty("sourceScope")
                    .GetString()
                == "canonical_active_and_archive",
                "The configured Codex roots were not recognized consistently by plan and build.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "CODEX_HOME",
                previousCodexHome);
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task ShadowOutputAndFinalSealRacesFailClosedAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            using (var planOutput = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan",
                        "--source-db", databasePath,
                        "--sessions-root", sessionsRoot,
                        "--archive-root", archiveRoot,
                        "--source-scope-attestation",
                        "complete_codex_active_and_archive_copy",
                        "--work-dir", planDirectory
                    },
                    planOutput,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The race plan failed: {planOutput}");
            }

            var occupiedOutput = Path.Combine(root, "occupied-output");
            var sentinelPath = Path.Combine(occupiedOutput, "sentinel.txt");
            using (var occupiedStdout = new StringWriter())
            {
                var occupied = await AccountingShadowRebuildCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "build",
                        "--plan-dir", planDirectory,
                        "--output-dir", occupiedOutput
                    },
                    occupiedStdout,
                    TextWriter.Null,
                    new AccountingShadowRebuildTestHooks(
                        BeforeOutputDirectoryCreateAsync:
                        async (path, _) =>
                        {
                            Directory.CreateDirectory(path);
                            await File.WriteAllTextAsync(
                                sentinelPath,
                                "do-not-overwrite");
                        }));
                Expect(
                    occupied.ExitCode == 3,
                    $"An occupied output root returned {occupied.ExitCode}: {occupiedStdout}");
                Expect(
                    await File.ReadAllTextAsync(sentinelPath)
                    == "do-not-overwrite",
                    "The output-root race overwrote its sentinel.");
                Expect(
                    Directory.EnumerateFileSystemEntries(occupiedOutput)
                        .SequenceEqual(new[] { sentinelPath }),
                    "The output-root race wrote build artifacts.");
            }

            var corruptCandidateOutput =
                Path.Combine(root, "corrupt-candidate-output");
            using (var corruptStdout = new StringWriter())
            {
                var corrupt = await AccountingShadowRebuildCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "build",
                        "--plan-dir", planDirectory,
                        "--output-dir", corruptCandidateOutput
                    },
                    corruptStdout,
                    TextWriter.Null,
                    new AccountingShadowRebuildTestHooks(
                        BeforeFinalManifestPublishAsync:
                        async (candidate, _) =>
                        {
                            await File.AppendAllTextAsync(
                                candidate,
                                "corruption");
                        }));
                Expect(
                    corrupt.ExitCode == 3,
                    $"A corrupted final candidate returned {corrupt.ExitCode}: {corruptStdout}");
                Expect(
                    !File.Exists(Path.Combine(
                        corruptCandidateOutput,
                        "shadow-manifest.json")),
                    "A corrupted candidate was published.");
                Expect(
                    !corruptStdout.ToString().Contains(
                        "accounting_rebuild_build_completed",
                        StringComparison.Ordinal),
                    "A corrupted candidate emitted a completed event.");
            }

            var occupiedManifestOutput =
                Path.Combine(root, "occupied-manifest-output");
            var plantedManifest = Path.Combine(
                occupiedManifestOutput,
                "shadow-manifest.json");
            using (var plantedStdout = new StringWriter())
            {
                var planted = await AccountingShadowRebuildCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "build",
                        "--plan-dir", planDirectory,
                        "--output-dir", occupiedManifestOutput
                    },
                    plantedStdout,
                    TextWriter.Null,
                    new AccountingShadowRebuildTestHooks(
                        BeforeFinalManifestPublishAsync:
                        async (_, _) =>
                        {
                            await File.WriteAllTextAsync(
                                plantedManifest,
                                "not-an-authoritative-manifest");
                        }));
                Expect(
                    planted.ExitCode == 5,
                    $"A planted manifest target returned {planted.ExitCode}: {plantedStdout}");
                Expect(
                    await File.ReadAllTextAsync(plantedManifest)
                    == "not-an-authoritative-manifest",
                    "The final commit overwrote a planted target.");
                Expect(
                    !plantedStdout.ToString().Contains(
                        "accounting_rebuild_build_completed",
                        StringComparison.Ordinal),
                    "A failed manifest commit emitted a completed event.");
            }

            var changedPlanOutput = Path.Combine(root, "late-plan-output");
            using (var changedStdout = new StringWriter())
            {
                var changed = await AccountingShadowRebuildCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "build",
                        "--plan-dir", planDirectory,
                        "--output-dir", changedPlanOutput
                    },
                    changedStdout,
                    TextWriter.Null,
                    new AccountingShadowRebuildTestHooks(
                        BeforeOutputDirectoryCreateAsync:
                        async (_, _) =>
                        {
                            var manifestPath = Path.Combine(
                                planDirectory,
                                "rebuild-manifest.json");
                            var text = await File.ReadAllTextAsync(manifestPath);
                            var replacement = text.Replace(
                                "\"implementedPhase\":\"plan\"",
                                "\"implementedPhase\":\"evil\"",
                                StringComparison.Ordinal);
                            Expect(
                                replacement.Length == text.Length
                                && replacement != text,
                                "The same-length plan replacement fixture was invalid.");
                            await File.WriteAllTextAsync(
                                manifestPath,
                                replacement,
                                new UTF8Encoding(false));
                        }));
                Expect(
                    changed.ExitCode == 3,
                    $"A same-length late plan replacement returned {changed.ExitCode}: {changedStdout}");
                Expect(
                    !File.Exists(Path.Combine(
                        changedPlanOutput,
                        "shadow-manifest.json")),
                    "A changed plan generation produced an authoritative manifest.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task EmptyPlanBuildsZeroShadowAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            using (var planOutput = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan",
                        "--source-db", databasePath,
                        "--sessions-root", sessionsRoot,
                        "--archive-root", archiveRoot,
                        "--source-scope-attestation",
                        "complete_codex_active_and_archive_copy",
                        "--work-dir", planDirectory
                    },
                    planOutput,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The empty plan failed: {planOutput}");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(build.Result.ExitCode == 0, $"The empty build failed: {build.Output}");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           outputDirectory,
                           "build-summary.json"))))
            {
                var item = summary.RootElement;
                Expect(
                    item.GetProperty("activationEligible").GetBoolean(),
                    "A truly empty candidate was not activation eligible.");
                foreach (var property in new[]
                         {
                             "firstPassExactTokens",
                             "secondPassExactTokenDelta",
                             "oldActiveExactTokens",
                             "shadowExactTokens",
                             "pathDuplicateTokens",
                             "forkBaselineTokens",
                             "conservativeUnknownTokens",
                             "recoveredExactTokens",
                             "unexplainedDecreaseTokens"
                         })
                {
                    Expect(
                        item.GetProperty(property).GetInt64() == 0,
                        $"The empty summary field '{property}' was not zero.");
                }
            }

            var auditPath = Path.Combine(
                outputDirectory,
                "accounting-audit.jsonl");
            Expect(
                new FileInfo(auditPath).Length == 0,
                "A truly empty candidate produced audit allocations.");
            using (var manifest = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           outputDirectory,
                           "shadow-manifest.json"))))
            {
                Expect(
                    manifest.RootElement.GetProperty("authoritative").GetBoolean()
                    && manifest.RootElement
                        .GetProperty("activationEligible")
                        .GetBoolean(),
                    "The clean empty manifest was not authoritative and eligible.");
            }
            ExpectNoNonEmptySqliteSidecars(
                Path.Combine(outputDirectory, "shadow.db"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task HighCardinalitySessionsConserveAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var archiveRoot = Path.Combine(root, "archived_sessions");
            var planDirectory = Path.Combine(root, "plan-output");
            var outputDirectory = Path.Combine(root, "shadow-output");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(archiveRoot);
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var timestamp = DateTimeOffset.Parse("2026-07-28T04:00:00Z");
            const int sessionCount = 101;
            var usage = new TokenUsage(1, 2, 3, 4, 5, 15);
            for (var index = 0; index < sessionCount; index++)
            {
                var sessionId = Guid.NewGuid().ToString("D");
                var sourcePath = Path.Combine(
                    sessionsRoot,
                    $"rollout-2026-07-28T04-{index:D2}-00-{sessionId}.jsonl");
                await File.WriteAllTextAsync(
                    sourcePath,
                    $"{CreateSessionMetaLine(timestamp, sessionId, $@"C:\fixture\repo-{index:D3}\shared-project")}\n"
                    + $"{CreateTokenLine(timestamp.AddSeconds(index), usage)}\n",
                    new UTF8Encoding(false));
            }

            using (var planOutput = new StringWriter())
            {
                var plan = await AccountingRebuildPlanCommand.TryRunAsync(
                    new[]
                    {
                        "accounting-rebuild", "plan",
                        "--source-db", databasePath,
                        "--sessions-root", sessionsRoot,
                        "--archive-root", archiveRoot,
                        "--source-scope-attestation",
                        "complete_codex_active_and_archive_copy",
                        "--work-dir", planDirectory
                    },
                    planOutput,
                    TextWriter.Null);
                Expect(plan.ExitCode == 0, $"The high-cardinality plan failed: {planOutput}");
            }

            var build = await RunShadowBuildAsync(
                planDirectory,
                outputDirectory);
            Expect(
                build.Result.ExitCode == 0,
                $"The high-cardinality build failed: {build.Output}");
            var shadowDatabase = Path.Combine(outputDirectory, "shadow.db");
            var shadowRepository = new TelemetryRepository(shadowDatabase);
            var report = await shadowRepository.GetUsageReportAsync(
                new UsageReportQuery(
                    timestamp.AddMinutes(-1),
                    timestamp.AddMinutes(10),
                    Period: "total",
                    GroupBy: "session",
                    DimensionLimit: 100,
                    RowLimit: 10_000,
                    TimeZoneOffsetMinutes: 480));
            shadowRepository.ClearIdleConnectionPool();
            Expect(report.Truncated, "The 101-session report did not exercise truncation.");
            Expect(report.Rows.Count == 100, "The truncated report did not return 100 sessions.");
            Expect(
                report.Totals.SessionCount
                    + report.Totals.TechnicalTaskCount == sessionCount
                && report.Totals.SampleCount == sessionCount
                && report.Totals.InputTokens == sessionCount
                && report.Totals.CachedInputTokens == sessionCount * 2L
                && report.Totals.CacheWriteInputTokens == sessionCount * 3L
                && report.Totals.OutputTokens == sessionCount * 4L
                && report.Totals.ReasoningOutputTokens == sessionCount * 5L
                && report.Totals.TotalTokens == sessionCount * 15L,
                "The truncated report totals did not retain all 101 user or technical tasks.");
            Expect(
                report.Rows.Sum(static row => row.TotalTokens)
                < report.Totals.TotalTokens,
                "The high-cardinality fixture did not prove row truncation.");
            var projectReport = await shadowRepository.GetUsageReportAsync(
                new UsageReportQuery(
                    timestamp.AddMinutes(-1),
                    timestamp.AddMinutes(10),
                    Period: "total",
                    GroupBy: "project",
                    DimensionLimit: 100,
                    RowLimit: 10_000,
                    TimeZoneOffsetMinutes: 480));
            Expect(
                projectReport.Truncated
                && projectReport.Rows.Count == 100
                && projectReport.Totals.TotalTokens
                == sessionCount * 15L
                && projectReport.Rows.Sum(
                    static row => row.TotalTokens)
                < projectReport.Totals.TotalTokens,
                "The 101-project projection was not safely conserved through truncation.");
            using (var summary = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(
                           outputDirectory,
                           "build-summary.json"))))
            {
                Expect(
                    summary.RootElement
                        .GetProperty("conservationPassed")
                        .GetBoolean()
                    && summary.RootElement
                        .GetProperty("repositoryProjectionPassed")
                        .GetBoolean(),
                    "High-cardinality internal or repository projection conservation failed.");
            }
            ExpectNoNonEmptySqliteSidecars(shadowDatabase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    public static async Task CliDispatchesBeforeRuntimeStartupAsync()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "source.db");
            var sessionsRoot = Path.Combine(root, "sessions");
            var workDirectory = Path.Combine(root, "cli-plan-output");
            Directory.CreateDirectory(sessionsRoot);

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();

            var sessionId = Guid.NewGuid().ToString("D");
            var sourcePath = Path.Combine(
                sessionsRoot,
                $"rollout-{sessionId}.jsonl");
            await File.WriteAllTextAsync(
                sourcePath,
                $"{CreateSessionMetaLine(DateTimeOffset.Parse("2026-07-28T00:00:00Z"), sessionId)}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var databaseHash = await ComputeSha256Async(databasePath);
            var sourceHash = await ComputeSha256Async(sourcePath);

            var repositoryRoot = FindRepositoryRoot();
            var configuration = new DirectoryInfo(
                    Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
                .Parent?.Name
                ?? throw new InvalidOperationException("Could not determine the test build configuration.");
            var cliPath = Path.Combine(
                repositoryRoot,
                "src",
                "TokenScope.Cli",
                "bin",
                configuration,
                "net8.0",
                "TokenScope.Cli.dll");
            Expect(File.Exists(cliPath), $"The CLI build output is missing: {cliPath}");

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.StartInfo.ArgumentList.Add(cliPath);
            process.StartInfo.ArgumentList.Add("accounting-rebuild");
            process.StartInfo.ArgumentList.Add("plan");
            process.StartInfo.ArgumentList.Add("--source-db");
            process.StartInfo.ArgumentList.Add(databasePath);
            process.StartInfo.ArgumentList.Add("--sessions-root");
            process.StartInfo.ArgumentList.Add(sessionsRoot);
            process.StartInfo.ArgumentList.Add("--work-dir");
            process.StartInfo.ArgumentList.Add(workDirectory);

            Expect(process.Start(), "The CLI process did not start.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidOperationException(
                    "The CLI did not exit; it likely entered the dashboard runtime.");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Expect(process.ExitCode == 0, $"The CLI plan exited {process.ExitCode}: {stdout}");
            Expect(string.IsNullOrEmpty(stderr), $"The CLI wrote to stderr: {stderr}");
            Expect(
                !stdout.Contains("host_started", StringComparison.Ordinal),
                "The CLI plan reached dashboard host startup.");
            Expect(
                !stdout.Contains("host_stopped", StringComparison.Ordinal),
                "The CLI plan reached dashboard host shutdown.");
            Expect(
                !File.Exists(Path.Combine(root, "endpoint.txt")),
                "The CLI plan emitted a dashboard endpoint file.");
            Expect(
                await ComputeSha256Async(databasePath) == databaseHash,
                "The real CLI changed the source database.");
            Expect(
                await ComputeSha256Async(sourcePath) == sourceHash,
                "The real CLI changed a source JSONL file.");
            Expect(
                File.Exists(Path.Combine(workDirectory, "rebuild-manifest.json")),
                "The real CLI did not complete the plan artifacts.");

            var lines = stdout.Split(
                new[] { "\r\n", "\n" },
                StringSplitOptions.RemoveEmptyEntries);
            Expect(lines.Length == 2, "The real CLI did not emit exactly two JSONL events.");
            foreach (var line in lines)
            {
                using var _ = JsonDocument.Parse(line);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-accounting-rebuild-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    private static void ExpectNoNonEmptySqliteSidecars(string databasePath)
    {
        foreach (var sidecar in new[]
                 {
                     $"{databasePath}-wal",
                     $"{databasePath}-shm",
                     $"{databasePath}-journal"
                 })
        {
            var file = new FileInfo(sidecar);
            file.Refresh();
            Expect(
                !file.Exists,
                $"A SQLite sidecar remained: {sidecar}");
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory);
             current is not null;
             current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "TokenScope.sln")))
            {
                return current.FullName;
            }
        }

        throw new InvalidOperationException(
            "Could not locate TokenScope.sln from the reliability test output.");
    }

    private static string CreateReadWriteConnectionString(string databasePath)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
    }

    private static async Task<(AccountingRebuildCommandResult Result, string Output)>
        RunShadowBuildAsync(
            string planDirectory,
            string outputDirectory)
    {
        using var stdout = new StringWriter();
        var result = await AccountingRebuildPlanCommand.TryRunAsync(
            new[]
            {
                "accounting-rebuild", "build",
                "--plan-dir", planDirectory,
                "--output-dir", outputDirectory
            },
            stdout,
            TextWriter.Null);
        return (result, stdout.ToString());
    }

    private static async Task InitializeDatabaseAsync(string databasePath)
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        repository.ClearIdleConnectionPool();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<(AccountingRebuildCommandResult Result, string Output)>
        RunPlanAsync(
            string databasePath,
            string sessionsRoot,
            string? archiveRoot,
            string planDirectory,
            string? identitySessionsRoot = null,
            string? identityArchiveRoot = null,
            bool attestCompleteSourceScope = true)
    {
        var arguments = new List<string>
        {
            "accounting-rebuild",
            "plan",
            "--source-db",
            databasePath,
            "--sessions-root",
            sessionsRoot
        };
        if (archiveRoot is not null)
        {
            arguments.Add("--archive-root");
            arguments.Add(archiveRoot);
        }

        if (identitySessionsRoot is not null)
        {
            arguments.Add("--identity-sessions-root");
            arguments.Add(identitySessionsRoot);
        }

        if (identityArchiveRoot is not null)
        {
            arguments.Add("--identity-archive-root");
            arguments.Add(identityArchiveRoot);
        }

        if (attestCompleteSourceScope && archiveRoot is not null)
        {
            arguments.Add("--source-scope-attestation");
            arguments.Add(
                "complete_codex_active_and_archive_copy");
        }

        arguments.Add("--work-dir");
        arguments.Add(planDirectory);
        using var stdout = new StringWriter();
        var result = await AccountingRebuildPlanCommand.TryRunAsync(
            arguments.ToArray(),
            stdout,
            TextWriter.Null);
        return (result, stdout.ToString());
    }

    private static async Task SeedSingleLegacyAccountingAsync(
        string databasePath,
        string originalSourcePath,
        string sessionId,
        DateTimeOffset timestamp,
        string tokenLine,
        TokenUsage usage)
    {
        await using var connection = new SqliteConnection(
            CreateReadWriteConnectionString(databasePath));
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using (var schema = connection.CreateCommand())
        {
            schema.Transaction = transaction;
            schema.CommandText =
                """
                PRAGMA user_version=6;
                CREATE TABLE sessions (
                    provider TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    last_event_at TEXT NOT NULL,
                    coverage TEXT NOT NULL,
                    provenance TEXT NOT NULL,
                    parent_session_id TEXT,
                    session_kind TEXT NOT NULL DEFAULT 'root',
                    quality_epoch INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (provider, session_id)
                );
                CREATE TABLE token_samples (
                    event_key TEXT PRIMARY KEY,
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
                """;
            await schema.ExecuteNonQueryAsync();
        }

        await using (var session = connection.CreateCommand())
        {
            session.Transaction = transaction;
            session.CommandText =
                """
                INSERT INTO sessions (
                    provider, session_id, source_path, last_event_at,
                    coverage, provenance, quality_epoch
                ) VALUES (
                    'codex', $session_id, $source_path, $last_event_at,
                    'full', 'LocalExact', 1
                );
                """;
            session.Parameters.AddWithValue("$session_id", sessionId);
            session.Parameters.AddWithValue(
                "$source_path",
                originalSourcePath);
            session.Parameters.AddWithValue(
                "$last_event_at",
                timestamp.UtcDateTime.ToString("O"));
            await session.ExecuteNonQueryAsync();
        }

        await using (var sample = connection.CreateCommand())
        {
            sample.Transaction = transaction;
            sample.CommandText =
                """
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens, cache_write_input_tokens,
                    output_tokens, reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    $event_key, 'codex', $session_id, $observed_at,
                    $input_tokens, $cached_input_tokens,
                    $cache_write_input_tokens, $output_tokens,
                    $reasoning_output_tokens, $total_tokens,
                    $input_tokens, $cached_input_tokens,
                    $cache_write_input_tokens, $output_tokens,
                    $reasoning_output_tokens, $total_tokens,
                    0, 'LocalExact', 1
                );
                """;
            sample.Parameters.AddWithValue(
                "$event_key",
                EventKeyFactory.Create(originalSourcePath, tokenLine));
            sample.Parameters.AddWithValue("$session_id", sessionId);
            sample.Parameters.AddWithValue(
                "$observed_at",
                timestamp.UtcDateTime.ToString("O"));
            sample.Parameters.AddWithValue(
                "$input_tokens",
                usage.InputTokens);
            sample.Parameters.AddWithValue(
                "$cached_input_tokens",
                usage.CachedInputTokens);
            sample.Parameters.AddWithValue(
                "$cache_write_input_tokens",
                usage.CacheWriteInputTokens);
            sample.Parameters.AddWithValue(
                "$output_tokens",
                usage.OutputTokens);
            sample.Parameters.AddWithValue(
                "$reasoning_output_tokens",
                usage.ReasoningOutputTokens);
            sample.Parameters.AddWithValue(
                "$total_tokens",
                usage.ReportedTotalTokens);
            await sample.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task SeedLegacyDuplicateAccountingAsync(
        string databasePath,
        string sourcePath,
        string copiedSourcePath,
        string sessionId,
        DateTimeOffset timestamp,
        string firstTokenLine,
        string secondTokenLine,
        TokenUsage firstUsage,
        TokenUsage secondUsage,
        bool includePathDuplicate = true)
    {
        await using var connection = new SqliteConnection(
            CreateReadWriteConnectionString(databasePath));
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using (var schema = connection.CreateCommand())
        {
            schema.Transaction = transaction;
            schema.CommandText =
                """
                PRAGMA user_version=6;
                CREATE TABLE sessions (
                    provider TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    last_event_at TEXT NOT NULL,
                    coverage TEXT NOT NULL,
                    provenance TEXT NOT NULL,
                    parent_session_id TEXT,
                    session_kind TEXT NOT NULL DEFAULT 'root',
                    quality_epoch INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (provider, session_id)
                );
                CREATE TABLE token_samples (
                    event_key TEXT PRIMARY KEY,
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
                """;
            await schema.ExecuteNonQueryAsync();
        }

        await using (var session = connection.CreateCommand())
        {
            session.Transaction = transaction;
            session.CommandText =
                """
                INSERT INTO sessions (
                    provider, session_id, source_path, last_event_at,
                    coverage, provenance, quality_epoch
                ) VALUES (
                    'codex', $session_id, $source_path, $last_event_at,
                    'full', 'LocalExact', 1
                );
                """;
            session.Parameters.AddWithValue("$session_id", sessionId);
            session.Parameters.AddWithValue("$source_path", sourcePath);
            session.Parameters.AddWithValue(
                "$last_event_at",
                timestamp.AddMinutes(1).UtcDateTime.ToString("O"));
            await session.ExecuteNonQueryAsync();
        }

        var rows = new List<(
            string EventKey,
            DateTimeOffset ObservedAt,
            TokenUsage Usage,
            TokenUsage Delta)>
        {
            (
                EventKeyFactory.Create(sourcePath, firstTokenLine),
                timestamp,
                firstUsage,
                firstUsage),
            (
                EventKeyFactory.Create(sourcePath, secondTokenLine),
                timestamp.AddMinutes(1),
                secondUsage,
                secondUsage.DeltaFrom(firstUsage))
        };
        if (includePathDuplicate)
        {
            rows.Add(
                (
                    EventKeyFactory.Create(
                        copiedSourcePath,
                        secondTokenLine),
                    timestamp.AddMinutes(1),
                    secondUsage,
                    secondUsage.DeltaFrom(firstUsage)));
        }
        foreach (var row in rows)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens, cache_write_input_tokens,
                    output_tokens, reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    $event_key, 'codex', $session_id, $observed_at,
                    $input_tokens, $cached_input_tokens,
                    $cache_write_input_tokens, $output_tokens,
                    $reasoning_output_tokens, $total_tokens,
                    $delta_input_tokens, $delta_cached_input_tokens,
                    $delta_cache_write_input_tokens, $delta_output_tokens,
                    $delta_reasoning_output_tokens, $delta_total_tokens,
                    0, 'LocalExact', 1
                );
                """;
            insert.Parameters.AddWithValue("$event_key", row.EventKey);
            insert.Parameters.AddWithValue("$session_id", sessionId);
            insert.Parameters.AddWithValue(
                "$observed_at",
                row.ObservedAt.UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue("$input_tokens", row.Usage.InputTokens);
            insert.Parameters.AddWithValue(
                "$cached_input_tokens",
                row.Usage.CachedInputTokens);
            insert.Parameters.AddWithValue(
                "$cache_write_input_tokens",
                row.Usage.CacheWriteInputTokens);
            insert.Parameters.AddWithValue(
                "$output_tokens",
                row.Usage.OutputTokens);
            insert.Parameters.AddWithValue(
                "$reasoning_output_tokens",
                row.Usage.ReasoningOutputTokens);
            insert.Parameters.AddWithValue("$total_tokens", row.Usage.ReportedTotalTokens);
            insert.Parameters.AddWithValue(
                "$delta_input_tokens",
                row.Delta.InputTokens);
            insert.Parameters.AddWithValue(
                "$delta_cached_input_tokens",
                row.Delta.CachedInputTokens);
            insert.Parameters.AddWithValue(
                "$delta_cache_write_input_tokens",
                row.Delta.CacheWriteInputTokens);
            insert.Parameters.AddWithValue(
                "$delta_output_tokens",
                row.Delta.OutputTokens);
            insert.Parameters.AddWithValue(
                "$delta_reasoning_output_tokens",
                row.Delta.ReasoningOutputTokens);
            insert.Parameters.AddWithValue(
                "$delta_total_tokens",
                row.Delta.ReportedTotalTokens);
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        SqliteConnection.ClearAllPools();
    }

    private static string CreateSessionMetaLine(
        DateTimeOffset timestamp,
        string sessionId,
        string? cwd = null)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    cwd = cwd ?? @"C:\fixture",
                    cli_version = "spec"
                }
            });
    }

    private static async Task
        MultipleCreateThreadSiblingsReplayAsync()
    {
        var root = CreateRoot();
        try
        {
            var parentId = Guid.NewGuid().ToString("D");
            var firstChildId = Guid.NewGuid().ToString("D");
            var secondChildId = Guid.NewGuid().ToString("D");
            var firstCallId = "call-" + Guid.NewGuid().ToString("N");
            var secondCallId = "call-" + Guid.NewGuid().ToString("N");
            var firstHostId = Guid.NewGuid().ToString("D");
            var secondHostId = Guid.NewGuid().ToString("D");
            var childStartedAt =
                DateTimeOffset.Parse("2026-07-28T03:00:00Z");
            var cwd = @"C:\fixture\create-thread-siblings";
            var firstPrompt = "Inspect sibling create-thread fixture A.";
            var secondPrompt = "Inspect sibling create-thread fixture B.";
            var parentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T02-59-00-{parentId}.jsonl");
            var firstChildPath = Path.Combine(
                root,
                $"rollout-2026-07-28T03-00-00-{firstChildId}.jsonl");
            var secondChildPath = Path.Combine(
                root,
                $"rollout-2026-07-28T03-00-01-{secondChildId}.jsonl");

            await File.WriteAllTextAsync(
                parentPath,
                string.Join(
                    "\n",
                    CreateCreateThreadSessionMetaLine(
                        childStartedAt.AddMinutes(-1),
                        parentId,
                        cwd,
                        "user"),
                    CreateTokenLine(
                        childStartedAt.AddSeconds(-10),
                        new TokenUsage(90, 0, 0, 10, 0, 100)),
                    CreateDirectCreateThreadCallLine(
                        childStartedAt.AddSeconds(-4),
                        firstCallId,
                        firstPrompt),
                    CreateDirectCreateThreadOutputLine(
                        childStartedAt.AddSeconds(-3),
                        firstCallId,
                        firstHostId,
                        firstChildId),
                    CreateDirectCreateThreadCallLine(
                        childStartedAt.AddSeconds(-2),
                        secondCallId,
                        secondPrompt),
                    CreateDirectCreateThreadOutputLine(
                        childStartedAt.AddSeconds(-1),
                        secondCallId,
                        secondHostId,
                        secondChildId),
                    string.Empty),
                new UTF8Encoding(false));
            await File.WriteAllTextAsync(
                firstChildPath,
                CreateIndependentChildText(
                    childStartedAt,
                    firstChildId,
                    cwd,
                    firstPrompt),
                new UTF8Encoding(false));
            await File.WriteAllTextAsync(
                secondChildPath,
                CreateIndependentChildText(
                    childStartedAt.AddSeconds(1),
                    secondChildId,
                    cwd,
                    secondPrompt),
                new UTF8Encoding(false));

            var files = new[]
            {
                (Index: 0, Path: parentPath, SessionId: parentId),
                (Index: 1, Path: firstChildPath, SessionId: firstChildId),
                (Index: 2, Path: secondChildPath, SessionId: secondChildId)
            };
            var sources = new List<AccountingCreateThreadProvenanceSource>();
            foreach (var file in files)
            {
                var length = new FileInfo(file.Path).Length;
                sources.Add(
                    new AccountingCreateThreadProvenanceSource(
                        file.Index,
                        file.Path,
                        length,
                        file.SessionId,
                        await TokenScope.Core.IO.SourceContinuityFingerprint
                            .ComputeAsync(file.Path, length)));
            }

            var proven =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    sources);
            Expect(
                proven.Proofs.Count == 2
                && proven.CandidateChildCount == 2
                && proven.RejectedCandidateCount == 0
                && proven.ConflictCount == 0,
                "Two children from one create_thread parent were not proven independently.");

            var databasePath = Path.Combine(root, "shadow.db");
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var backfill = new CodexHistoryBackfill(
                new CodexEventParser(),
                repository);
            var options = new HistoryBackfillOptions
            {
                SessionsRoot = root,
                Enabled = true,
                OnlyWhenIdle = false,
                MaxFilesPerBatch = 32,
                MaxBytesPerBatch = 64 * 1024 * 1024,
                ReadChunkBytes = 8 * 1024 * 1024,
                MaxLineBytes = 4 * 1024 * 1024,
                DelayBetweenChunksMilliseconds = 0,
                MinimumFileAge = TimeSpan.Zero,
                ProvenIndependentCreateThreads =
                    proven.Proofs.ToDictionary(
                        static proof => proof.ChildSessionId,
                        static proof => proof with
                        {
                            SealedSourcesVerified = true
                        },
                        StringComparer.OrdinalIgnoreCase)
            }.Normalize();
            var completed = false;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var batch = await backfill.RunBatchAsync(
                    options,
                    isSystemIdle: true);
                if (batch.Status == HistoryBackfillBatchStatus.Complete)
                {
                    completed = true;
                    break;
                }
            }

            var checkpoints =
                await repository.GetHistoryBackfillCheckpointsAsync();
            Expect(
                completed
                && checkpoints.Count == 3
                && checkpoints.TryGetValue(
                    firstChildPath,
                    out var firstCheckpoint)
                && firstCheckpoint.State == "complete"
                && firstCheckpoint.SequenceTrusted
                && firstCheckpoint.TokenEvents == 2
                && firstCheckpoint.ExactSamples == 2
                && checkpoints.TryGetValue(
                    secondChildPath,
                    out var secondCheckpoint)
                && secondCheckpoint.State == "complete"
                && secondCheckpoint.SequenceTrusted
                && secondCheckpoint.TokenEvents == 2
                && secondCheckpoint.ExactSamples == 2,
                "Sibling create_thread proofs were invalidated by unrelated sibling candidates.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await DeleteRootAsync(root);
        }
    }

    private static string CreateIndependentChildText(
        DateTimeOffset startedAt,
        string childId,
        string cwd,
        string prompt)
    {
        var assignment =
            $"<assignment> {prompt.Replace(
                ">",
                "&gt;",
                StringComparison.Ordinal)} </assignment>";
        return string.Join(
            "\n",
            CreateCreateThreadSessionMetaLine(
                startedAt,
                childId,
                cwd,
                "subagent"),
            JsonSerializer.Serialize(
                new
                {
                    timestamp = startedAt.AddMilliseconds(10).ToString("O"),
                    type = "event_msg",
                    payload = new
                    {
                        type = "user_message",
                        message = assignment
                    }
                }),
            CreateTokenLine(
                startedAt.AddSeconds(1),
                new TokenUsage(9, 0, 0, 1, 0, 10)),
            CreateTokenLine(
                startedAt.AddSeconds(2),
                new TokenUsage(18, 0, 0, 2, 0, 20)),
            string.Empty);
    }

    private static async Task
        CreateThreadProvenanceScannerFocusedFixtureAsync()
    {
        var root = CreateRoot();
        try
        {
            var parentId = Guid.NewGuid().ToString("D");
            var duplicateParentId = Guid.NewGuid().ToString("D");
            var reversedParentId = Guid.NewGuid().ToString("D");
            var lateParentId = Guid.NewGuid().ToString("D");
            var childId = Guid.NewGuid().ToString("D");
            var hostId = Guid.NewGuid().ToString("D");
            var nestedParentId = Guid.NewGuid().ToString("D");
            var fakeNestedParentId = Guid.NewGuid().ToString("D");
            var nestedChildId = Guid.NewGuid().ToString("D");
            var nestedHostId = Guid.NewGuid().ToString("D");
            var callId = "call-" + Guid.NewGuid().ToString("N");
            var duplicateCallId =
                "call-" + Guid.NewGuid().ToString("N");
            var reversedCallId =
                "call-" + Guid.NewGuid().ToString("N");
            var lateCallId =
                "call-" + Guid.NewGuid().ToString("N");
            var nestedCallId =
                "call-" + Guid.NewGuid().ToString("N");
            var fakeNestedCallId =
                "call-" + Guid.NewGuid().ToString("N");
            var childStartedAt =
                DateTimeOffset.Parse("2026-07-28T01:00:00Z");
            var nestedChildStartedAt =
                childStartedAt.AddHours(1);
            var cwd = @"C:\fixture\create-thread-proof";
            var prompt =
                "Inspect the exact create_thread > child boundary.";
            var childTask =
                $"<assignment> {prompt.Replace(
                    ">",
                    "&gt;",
                    StringComparison.Ordinal)} </assignment>";
            var parentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T00-59-00-{parentId}.jsonl");
            var duplicateParentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T00-59-01-{duplicateParentId}.jsonl");
            var reversedParentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T00-59-02-{reversedParentId}.jsonl");
            var lateParentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T00-59-03-{lateParentId}.jsonl");
            var childPath = Path.Combine(
                root,
                $"rollout-2026-07-28T01-00-00-{childId}.jsonl");
            var conflictingChildDirectory = Path.Combine(
                root,
                "conflicting-child");
            Directory.CreateDirectory(conflictingChildDirectory);
            var conflictingChildPath = Path.Combine(
                conflictingChildDirectory,
                $"rollout-2026-07-28T01-00-00-{childId}.jsonl");
            var nestedParentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T01-59-00-{nestedParentId}.jsonl");
            var fakeNestedParentPath = Path.Combine(
                root,
                $"rollout-2026-07-28T01-59-01-{fakeNestedParentId}.jsonl");
            var nestedChildPath = Path.Combine(
                root,
                $"rollout-2026-07-28T02-00-00-{nestedChildId}.jsonl");

            var parentText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    childStartedAt.AddMinutes(-1),
                    parentId,
                    cwd,
                    "user"),
                CreateTokenLine(
                    childStartedAt.AddSeconds(-10),
                    new TokenUsage(90, 0, 0, 10, 0, 100)),
                CreateDirectCreateThreadCallLine(
                    childStartedAt.AddSeconds(-2),
                    callId,
                    prompt),
                CreateDirectCreateThreadOutputLine(
                    childStartedAt.AddMilliseconds(-100),
                    callId,
                    hostId,
                    childId),
                string.Empty);
            var childText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    childStartedAt,
                    childId,
                    cwd,
                    "subagent"),
                CreateQuotaOnlyTokenLine(
                    childStartedAt.AddMilliseconds(5)),
                JsonSerializer.Serialize(
                    new
                    {
                        timestamp =
                            childStartedAt.AddMilliseconds(10)
                                .ToString("O"),
                        type = "event_msg",
                        payload = new
                        {
                            type = "user_message",
                            message = childTask
                        }
                    }),
                CreateTokenLine(
                    childStartedAt.AddSeconds(1),
                    new TokenUsage(9, 0, 0, 1, 0, 10)),
                CreateTokenLine(
                    childStartedAt.AddSeconds(2),
                    new TokenUsage(18, 0, 0, 2, 0, 20)),
                string.Empty);
            await File.WriteAllTextAsync(
                parentPath,
                parentText,
                new UTF8Encoding(false));
            await File.WriteAllTextAsync(
                childPath,
                childText,
                new UTF8Encoding(false));

            var sources = new[]
            {
                new AccountingCreateThreadProvenanceSource(
                    0,
                    parentPath,
                    new FileInfo(parentPath).Length,
                    parentId,
                    "v2:fixture-parent"),
                new AccountingCreateThreadProvenanceSource(
                    1,
                    childPath,
                    new FileInfo(childPath).Length,
                    childId,
                    "v2:fixture-child")
            };
            var proven =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    sources);
            Expect(
                proven.Proofs.Count == 1
                && proven.CandidateChildCount == 1
                && proven.RejectedCandidateCount == 0
                && proven.ConflictCount == 0,
                "A unique direct create_thread provenance was not proven: "
                + $"proofs={proven.Proofs.Count}, "
                + $"candidates={proven.CandidateChildCount}, "
                + $"rejected={proven.RejectedCandidateCount}, "
                + $"conflicts={proven.ConflictCount}.");
            Expect(
                proven.ProofsBySessionId.TryGetValue(
                    childId.ToUpperInvariant(),
                    out var proof)
                && proof.ParentSessionId == parentId
                && proof.ForkPrefixBoundary == 0
                && proof.ThreadIdExactMatch
                && proof.NoExplicitAncestry
                && proof.FirstTotalEqualsLast
                && proof.FirstTotalPositive
                && proof.SequenceMonotonic
                && proof.ParentFingerprintOverlapAbsent
                && proof.PromptEnvelopeVerified
                && proof.PromptSha256 is not null
                && proof.TaskPayloadSha256 is not null,
                "The direct create_thread proof omitted a required assertion.");
            var normalizedOptions = new HistoryBackfillOptions
            {
                SessionsRoot = root,
                ProvenIndependentCreateThreads =
                    new Dictionary<string, HistoryIndependentRootProof>(
                        StringComparer.Ordinal)
                    {
                        [childId.ToUpperInvariant()] = proof! with
                        {
                            SealedSourcesVerified = true
                        }
                    }
            }.Normalize();
            Expect(
                normalizedOptions.ProvenIndependentCreateThreads.TryGetValue(
                    childId.ToUpperInvariant(),
                    out var normalizedProof)
                && normalizedProof.ChildSessionId == childId,
                "The injected proof map is not case-insensitive.");
            var mutableProofView =
                (IDictionary<string, HistoryIndependentRootProof>)
                normalizedOptions.ProvenIndependentCreateThreads;
            var mutationRejected = false;
            try
            {
                mutableProofView.Add(
                    Guid.NewGuid().ToString("D"),
                    normalizedProof!);
            }
            catch (NotSupportedException)
            {
                mutationRejected = true;
            }

            Expect(
                mutableProofView.IsReadOnly
                && mutationRejected,
                "The injected proof map is not read-only.");

            var conflictingMetadataChildText = string.Join(
                "\n",
                CreateConflictingCreateThreadSessionMetaLine(
                    childStartedAt,
                    childId,
                    Guid.NewGuid().ToString("D"),
                    cwd,
                    "subagent"),
                JsonSerializer.Serialize(
                    new
                    {
                        timestamp =
                            childStartedAt.AddMilliseconds(10)
                                .ToString("O"),
                        type = "event_msg",
                        payload = new
                        {
                            type = "user_message",
                            message = childTask
                        }
                    }),
                CreateTokenLine(
                    childStartedAt.AddSeconds(1),
                    new TokenUsage(9, 0, 0, 1, 0, 10)),
                string.Empty);
            await File.WriteAllTextAsync(
                conflictingChildPath,
                conflictingMetadataChildText,
                new UTF8Encoding(false));
            var conflictingMetadata =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    new[]
                    {
                        sources[0],
                        new AccountingCreateThreadProvenanceSource(
                            1,
                            conflictingChildPath,
                            new FileInfo(
                                conflictingChildPath).Length,
                            childId,
                            "v2:fixture-conflicting-child-id")
                    });
            Expect(
                conflictingMetadata.Proofs.Count == 0
                && conflictingMetadata.CandidateChildCount == 1
                && conflictingMetadata.RejectedCandidateCount == 1,
                "Conflicting id and session_id metadata was accepted.");

            var nestedParentText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    nestedChildStartedAt.AddMinutes(-1),
                    nestedParentId,
                    cwd,
                    "user"),
                CreateTokenLine(
                    nestedChildStartedAt.AddSeconds(-10),
                    new TokenUsage(270, 0, 0, 30, 0, 300)),
                CreateNestedCreateThreadCallLine(
                    nestedChildStartedAt.AddSeconds(-7),
                    nestedCallId),
                CreateNestedCreateThreadOutputLine(
                    nestedChildStartedAt.AddMilliseconds(-100),
                    nestedCallId,
                    nestedHostId,
                    nestedChildId),
                string.Empty);
            var nestedChildText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    nestedChildStartedAt,
                    nestedChildId,
                    cwd,
                    "subagent"),
                JsonSerializer.Serialize(
                    new
                    {
                        timestamp =
                            nestedChildStartedAt.AddMilliseconds(10)
                                .ToString("O"),
                        type = "event_msg",
                        payload = new
                        {
                            type = "user_message",
                            message = "Nested exec child fixture."
                        }
                    }),
                CreateTokenLine(
                    nestedChildStartedAt.AddSeconds(1),
                    new TokenUsage(27, 0, 0, 3, 0, 30)),
                CreateTokenLine(
                    nestedChildStartedAt.AddSeconds(2),
                    new TokenUsage(36, 0, 0, 4, 0, 40)),
                string.Empty);
            await File.WriteAllTextAsync(
                nestedParentPath,
                nestedParentText,
                new UTF8Encoding(false));
            await File.WriteAllTextAsync(
                nestedChildPath,
                nestedChildText,
                new UTF8Encoding(false));
            var nestedSources = new[]
            {
                new AccountingCreateThreadProvenanceSource(
                    0,
                    nestedParentPath,
                    new FileInfo(nestedParentPath).Length,
                    nestedParentId,
                    "v2:fixture-nested-parent"),
                new AccountingCreateThreadProvenanceSource(
                    1,
                    nestedChildPath,
                    new FileInfo(nestedChildPath).Length,
                    nestedChildId,
                    "v2:fixture-nested-child")
            };
            var nestedProven =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    nestedSources);
            Expect(
                nestedProven.Proofs.Count == 1
                && nestedProven.CandidateChildCount == 1
                && nestedProven.RejectedCandidateCount == 0
                && nestedProven.ConflictCount == 0,
                "A unique exec-nested create_thread provenance was not proven.");
            Expect(
                nestedProven.ProofsBySessionId.TryGetValue(
                    nestedChildId.ToUpperInvariant(),
                    out var nestedProof)
                && nestedProof.ParentSessionId == nestedParentId
                && nestedProof.CreationKind
                == "exec_nested_codex_app_create_thread"
                && nestedProof.ForkPrefixBoundary == 0
                && nestedProof.ThreadIdExactMatch
                && nestedProof.NoExplicitAncestry
                && nestedProof.FirstTotalEqualsLast
                && nestedProof.FirstTotalPositive
                && nestedProof.SequenceMonotonic
                && nestedProof.ParentFingerprintOverlapAbsent
                && !nestedProof.PromptEnvelopeVerified
                && nestedProof.PromptSha256 is null
                && nestedProof.TaskPayloadSha256 is not null,
                "The exec-nested create_thread proof omitted a required assertion.");

            var fakeNestedParentText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    nestedChildStartedAt.AddMinutes(-1),
                    fakeNestedParentId,
                    cwd,
                    "user"),
                CreateTokenLine(
                    nestedChildStartedAt.AddSeconds(-10),
                    new TokenUsage(270, 0, 0, 30, 0, 300)),
                CreateFakeNestedCreateThreadCallLine(
                    nestedChildStartedAt.AddSeconds(-7),
                    fakeNestedCallId),
                CreateNestedCreateThreadOutputLine(
                    nestedChildStartedAt.AddMilliseconds(-100),
                    fakeNestedCallId,
                    nestedHostId,
                    nestedChildId),
                string.Empty);
            await File.WriteAllTextAsync(
                fakeNestedParentPath,
                fakeNestedParentText,
                new UTF8Encoding(false));
            var fakeNested =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    new[]
                    {
                        new AccountingCreateThreadProvenanceSource(
                            0,
                            fakeNestedParentPath,
                            new FileInfo(fakeNestedParentPath).Length,
                            fakeNestedParentId,
                            "v2:fixture-nested-string-only"),
                        nestedSources[1]
                    });
            Expect(
                fakeNested.Proofs.Count == 0
                && fakeNested.CandidateChildCount == 0,
                "A nested create_thread method name inside a string was accepted as an invocation.");

            var duplicateParentText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    childStartedAt.AddMinutes(-1),
                    duplicateParentId,
                    cwd,
                    "user"),
                CreateTokenLine(
                    childStartedAt.AddSeconds(-9),
                    new TokenUsage(180, 0, 0, 20, 0, 200)),
                CreateDirectCreateThreadCallLine(
                    childStartedAt.AddSeconds(-1),
                    duplicateCallId,
                    prompt),
                CreateDirectCreateThreadOutputLine(
                    childStartedAt.AddMilliseconds(-50),
                    duplicateCallId,
                    hostId,
                    childId),
                string.Empty);
            await File.WriteAllTextAsync(
                duplicateParentPath,
                duplicateParentText,
                new UTF8Encoding(false));
            var conflicted =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    sources.Append(
                            new AccountingCreateThreadProvenanceSource(
                                2,
                                duplicateParentPath,
                                new FileInfo(
                                    duplicateParentPath).Length,
                                duplicateParentId,
                                "v2:fixture-parent-duplicate"))
                        .ToArray());
            Expect(
                conflicted.Proofs.Count == 0
                && conflicted.CandidateChildCount == 1
                && conflicted.RejectedCandidateCount == 1
                && conflicted.ConflictCount >= 1,
                "Conflicting create_thread parents were not rejected.");

            var reversedParentText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    childStartedAt.AddMinutes(-1),
                    reversedParentId,
                    cwd,
                    "user"),
                CreateTokenLine(
                    childStartedAt.AddSeconds(-9),
                    new TokenUsage(180, 0, 0, 20, 0, 200)),
                CreateDirectCreateThreadOutputLine(
                    childStartedAt.AddMilliseconds(-50),
                    reversedCallId,
                    hostId,
                    childId),
                CreateDirectCreateThreadCallLine(
                    childStartedAt.AddSeconds(-1),
                    reversedCallId,
                    prompt),
                string.Empty);
            await File.WriteAllTextAsync(
                reversedParentPath,
                reversedParentText,
                new UTF8Encoding(false));
            var reversed =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    new[]
                    {
                        new AccountingCreateThreadProvenanceSource(
                            0,
                            reversedParentPath,
                            new FileInfo(reversedParentPath).Length,
                            reversedParentId,
                            "v2:fixture-parent-reversed"),
                        sources[1]
                    });
            Expect(
                reversed.Proofs.Count == 0
                && reversed.CandidateChildCount == 1
                && reversed.RejectedCandidateCount == 1,
                "A create_thread output preceding its call in the sealed source was accepted.");

            var lateParentText = string.Join(
                "\n",
                CreateCreateThreadSessionMetaLine(
                    childStartedAt.AddSeconds(-1),
                    lateParentId,
                    cwd,
                    "user"),
                CreateTokenLine(
                    childStartedAt.AddSeconds(-9),
                    new TokenUsage(180, 0, 0, 20, 0, 200)),
                CreateDirectCreateThreadCallLine(
                    childStartedAt.AddSeconds(-2),
                    lateCallId,
                    prompt),
                CreateDirectCreateThreadOutputLine(
                    childStartedAt.AddMilliseconds(-50),
                    lateCallId,
                    hostId,
                    childId),
                string.Empty);
            await File.WriteAllTextAsync(
                lateParentPath,
                lateParentText,
                new UTF8Encoding(false));
            var lateParent =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    new[]
                    {
                        new AccountingCreateThreadProvenanceSource(
                            0,
                            lateParentPath,
                            new FileInfo(lateParentPath).Length,
                            lateParentId,
                            "v2:fixture-parent-started-late"),
                        sources[1]
                    });
            Expect(
                lateParent.Proofs.Count == 0
                && lateParent.CandidateChildCount == 1
                && lateParent.RejectedCandidateCount == 1,
                "A create_thread call preceding the sealed parent session start was accepted.");

            var globallyConflicted =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    sources
                        .Append(
                            new AccountingCreateThreadProvenanceSource(
                                2,
                                duplicateParentPath,
                                new FileInfo(
                                    duplicateParentPath).Length,
                                duplicateParentId,
                                "v2:fixture-parent-duplicate"))
                        .Concat(
                            new[]
                            {
                                new AccountingCreateThreadProvenanceSource(
                                    3,
                                    nestedParentPath,
                                    new FileInfo(
                                        nestedParentPath).Length,
                                    nestedParentId,
                                    "v2:fixture-nested-parent"),
                                new AccountingCreateThreadProvenanceSource(
                                    4,
                                    nestedChildPath,
                                    new FileInfo(
                                        nestedChildPath).Length,
                                    nestedChildId,
                                    "v2:fixture-nested-child")
                            })
                        .ToArray());
            Expect(
                globallyConflicted.Proofs.Count == 0
                && globallyConflicted.CandidateChildCount == 2
                && globallyConflicted.RejectedCandidateCount == 2
                && globallyConflicted.ConflictCount >= 1,
                "A create_thread conflict did not fail closed across the scan.");
        }
        finally
        {
            await DeleteRootAsync(root);
        }
    }

    private static string CreateCreateThreadSessionMetaLine(
        DateTimeOffset timestamp,
        string sessionId,
        string cwd,
        string threadSource)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    session_id = sessionId,
                    cwd,
                    cli_version = "0.145.0-alpha.spec",
                    originator = "Codex Desktop",
                    source = "vscode",
                    thread_source = threadSource,
                    history_mode = "legacy"
                }
            });
    }

    private static string CreateConflictingCreateThreadSessionMetaLine(
        DateTimeOffset timestamp,
        string id,
        string sessionId,
        string cwd,
        string threadSource)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "session_meta",
                payload = new
                {
                    id,
                    session_id = sessionId,
                    cwd,
                    cli_version = "0.145.0-alpha.spec",
                    originator = "Codex Desktop",
                    source = "vscode",
                    thread_source = threadSource,
                    history_mode = "legacy"
                }
            });
    }

    private static string CreateDirectCreateThreadCallLine(
        DateTimeOffset timestamp,
        string callId,
        string prompt)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "response_item",
                payload = new
                {
                    type = "function_call",
                    name = "create_thread",
                    @namespace = "codex_app",
                    call_id = callId,
                    arguments = JsonSerializer.Serialize(
                        new
                        {
                            model = "gpt-spec",
                            prompt,
                            target = "current",
                            thinking = "high"
                        })
                }
            });
    }

    private static string CreateDirectCreateThreadOutputLine(
        DateTimeOffset timestamp,
        string callId,
        string hostId,
        string childId)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "response_item",
                payload = new
                {
                    type = "function_call_output",
                    call_id = callId,
                    output = JsonSerializer.Serialize(
                        new
                        {
                            hostId,
                            threadId = childId
                        })
                }
            });
    }

    private static string CreateNestedCreateThreadCallLine(
        DateTimeOffset timestamp,
        string callId)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "response_item",
                payload = new
                {
                    type = "custom_tool_call",
                    name = "exec",
                    call_id = callId,
                    input = """
                            const prompt = `fixture`;

                            const result = await tools.codex_app__create_thread({
                              prompt,
                              target: {
                                type: "current",
                                projectId: "fixture-project",
                                environment: {type:"local"}
                              }
                            });
                            text(result);
                            """
                }
            });
    }

    private static string CreateFakeNestedCreateThreadCallLine(
        DateTimeOffset timestamp,
        string callId)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "response_item",
                payload = new
                {
                    type = "custom_tool_call",
                    name = "exec",
                    call_id = callId,
                    input = """
                            const note = "tools.codex_app__create_thread";
                            const result = { status: "not-called" };
                            text(result);
                            """
                }
            });
    }

    private static string CreateNestedCreateThreadOutputLine(
        DateTimeOffset timestamp,
        string callId,
        string hostId,
        string childId)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "response_item",
                payload = new
                {
                    type = "custom_tool_call_output",
                    call_id = callId,
                    output =
                        new object[]
                        {
                            new
                            {
                                type = "input_text",
                                text = "thread created"
                            },
                            new
                            {
                                type = "input_text",
                                text = JsonSerializer.Serialize(
                                    new
                                    {
                                        hostId,
                                        threadId = childId
                                    })
                            }
                        }
                }
            });
    }

    private static string CreateTokenLine(
        DateTimeOffset timestamp,
        TokenUsage usage)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        last_token_usage = new
                        {
                            input_tokens = usage.InputTokens,
                            cached_input_tokens = usage.CachedInputTokens,
                            cache_write_input_tokens = usage.CacheWriteInputTokens,
                            output_tokens = usage.OutputTokens,
                            reasoning_output_tokens = usage.ReasoningOutputTokens,
                            total_tokens = usage.ReportedTotalTokens
                        },
                        total_token_usage = new
                        {
                            input_tokens = usage.InputTokens,
                            cached_input_tokens = usage.CachedInputTokens,
                            cache_write_input_tokens = usage.CacheWriteInputTokens,
                            output_tokens = usage.OutputTokens,
                            reasoning_output_tokens = usage.ReasoningOutputTokens,
                            total_tokens = usage.ReportedTotalTokens
                        },
                        model_context_window = 258400
                    }
                }
            });
    }

    private static string CreateQuotaOnlyTokenLine(
        DateTimeOffset timestamp)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = (object?)null,
                    rate_limits = new
                    {
                        primary = new
                        {
                            used_percent = 1.0
                        }
                    }
                }
            });
    }

    private static bool IsValidJson(string value)
    {
        try
        {
            using var _ = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task CreateDirectoryLinkAsync(
        string linkPath,
        string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("/d");
        process.StartInfo.ArgumentList.Add("/c");
        process.StartInfo.ArgumentList.Add("mklink");
        process.StartInfo.ArgumentList.Add("/J");
        process.StartInfo.ArgumentList.Add(linkPath);
        process.StartInfo.ArgumentList.Add(targetPath);
        Expect(process.Start(), "Could not start the junction helper.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Expect(
            process.ExitCode == 0,
            $"Could not create test junction: {await stdout} {await stderr}");
    }

    private static Task DeleteDirectoryLinkAsync(string linkPath)
    {
        if (!Directory.Exists(linkPath))
        {
            return Task.CompletedTask;
        }

        Directory.Delete(linkPath);
        return Task.CompletedTask;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task DeleteRootAsync(string root)
    {
        var expectedParent = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-accounting-rebuild-specs");
        var fullRoot = Path.GetFullPath(root);
        if (!fullRoot.StartsWith(Path.GetFullPath(expectedParent), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to delete a path outside the rebuild spec root.");
        }

        if (!Directory.Exists(fullRoot))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(fullRoot, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(50 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                await Task.Delay(50 * (attempt + 1));
            }
        }
    }

    private sealed class CallbackTextWriter : StringWriter
    {
        private readonly Action _afterFirstLine;
        private bool _called;

        public CallbackTextWriter(Action afterFirstLine)
        {
            _afterFirstLine = afterFirstLine;
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            if (!_called)
            {
                _called = true;
                _afterFirstLine();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ThrowOnSecondLineTextWriter : StringWriter
    {
        public int AttemptedLineCount { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            AttemptedLineCount++;
            if (AttemptedLineCount == 2)
            {
                throw new IOException("Injected completion output failure.");
            }

            return base.WriteLineAsync(value);
        }
    }
}
