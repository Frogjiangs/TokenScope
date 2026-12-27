using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class ReadOnlyStatusCliSpecs
{
    public static async Task StatusAndDoctorAreStrictlyReadOnlyAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"tokenscope-read-only-cli-{Guid.NewGuid():N}");
        var snapshotDirectoriesBefore = CaptureSnapshotDirectories();
        Directory.CreateDirectory(root);
        try
        {
            var cliPath = FindCliPath();
            var healthyDirectory = Path.Combine(root, "healthy");
            Directory.CreateDirectory(healthyDirectory);
            var healthyDatabase = Path.Combine(healthyDirectory, "tokenscope.db");
            await CreateDatabaseAsync(healthyDatabase, schemaVersion: 12);
            using var writerLease = DatabaseProcessLease.AcquireWriter(healthyDatabase);
            await using var liveWriter = await OpenLiveWalWriterAsync(healthyDatabase);
            using (var readOnlyConnection =
                   ReadOnlyStatusService.CreateReadOnlyConnection(healthyDatabase))
            {
                var connection = new SqliteConnectionStringBuilder(
                    readOnlyConnection.ConnectionString);
                Expect(
                    connection.Mode == SqliteOpenMode.ReadOnly
                    && connection.Cache == SqliteCacheMode.Private
                    && !connection.Pooling,
                    "Read-only CLI connection contract drifted from ReadOnly/Private/Pooling=false.");
            }
            var before = await CaptureDirectoryAsync(healthyDirectory);
            Expect(
                before.ContainsKey("tokenscope.db")
                && before.ContainsKey("tokenscope.db-wal")
                && before.ContainsKey("tokenscope.db-shm")
                && before.ContainsKey("tokenscope.db.writer.lock"),
                "Live-writer fixture did not retain DB/WAL/SHM/writer-lock artifacts.");

            var firstStatus = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                healthyDirectory);
            var secondStatus = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                healthyDirectory);
            var quickDoctor = await RunCliAsync(
                cliPath,
                "doctor",
                "--data-dir",
                healthyDirectory);
            var fullDoctor = await RunCliAsync(
                cliPath,
                "doctor",
                "--full",
                "--data-dir",
                healthyDirectory);

            AssertLiveWalStatus(firstStatus, doctor: false);
            AssertLiveWalStatus(secondStatus, doctor: false);
            AssertLiveWalStatus(quickDoctor, doctor: true);
            AssertLiveWalStatus(fullDoctor, doctor: true);
            var after = await CaptureDirectoryAsync(healthyDirectory);
            ExpectSnapshotsEqual(
                before,
                after,
                "Repeated status and doctor commands changed the database artifacts.");

            var quiescentDirectory = Path.Combine(root, "quiescent");
            Directory.CreateDirectory(quiescentDirectory);
            var quiescentDatabase = Path.Combine(
                quiescentDirectory,
                "tokenscope.db");
            await CreateDatabaseAsync(quiescentDatabase, schemaVersion: 12);
            await QuiesceDatabaseAsync(quiescentDatabase);
            var quiescentBefore = await CaptureDirectoryAsync(quiescentDirectory);
            var quiescentStatus = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                quiescentDirectory);
            var quiescentQuick = await RunCliAsync(
                cliPath,
                "doctor",
                "--data-dir",
                quiescentDirectory);
            var quiescentFull = await RunCliAsync(
                cliPath,
                "doctor",
                "--full",
                "--data-dir",
                quiescentDirectory);
            AssertHealthyStatus(
                quiescentStatus,
                "metadata",
                integrityPerformed: false);
            AssertHealthyStatus(
                quiescentQuick,
                "quick",
                integrityPerformed: true);
            AssertHealthyStatus(
                quiescentFull,
                "full",
                integrityPerformed: true);
            var writerAttempted = false;
            var writerOpened = false;
            var writerCommitted = false;
            var inspectionOpened = false;
            var writerConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = quiescentDatabase,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString();
            var raceService = new ReadOnlyStatusService(
                path =>
                {
                    inspectionOpened = true;
                    return ReadOnlyStatusService.CreateReadOnlyConnection(path);
                },
                beforeConnectionOpen: () =>
                {
                    writerAttempted = true;
                    using var competingWriter = new SqliteConnection(
                        writerConnectionString);
                    try
                    {
                        competingWriter.Open();
                        writerOpened = true;
                        using var transaction = competingWriter.BeginTransaction();
                        using var write = competingWriter.CreateCommand();
                        write.Transaction = transaction;
                        write.CommandText =
                            """
                            INSERT OR REPLACE INTO settings (key, value, updated_at)
                            VALUES (
                                'read_only_race',
                                'must_not_commit',
                                '2026-08-11T00:00:00.0000000Z'
                            );
                            """;
                        write.ExecuteNonQuery();
                        transaction.Commit();
                        writerCommitted = true;
                    }
                    catch (SqliteException)
                    {
                        // The source read guard must reject this TOCTOU writer.
                    }
                });
            var racedStatus = await raceService.InspectAsync(
                quiescentDatabase,
                ReadOnlyInspectionLevel.Metadata);
            Expect(
                writerAttempted
                && !writerOpened
                && !writerCommitted
                && inspectionOpened
                && racedStatus.State == "healthy",
                "A writer entered between sidecar validation and SQLite inspection.");
            ExpectSnapshotsEqual(
                quiescentBefore,
                await CaptureDirectoryAsync(quiescentDirectory),
                "Quiescent status and doctor changed database artifacts.");
            Expect(
                !File.Exists(quiescentDatabase + "-wal")
                && !File.Exists(quiescentDatabase + "-shm"),
                "Quiescent read-only inspection created SQLite sidecars.");

            var hollowDirectory = Path.Combine(root, "hollow");
            Directory.CreateDirectory(hollowDirectory);
            var hollowDatabase = Path.Combine(hollowDirectory, "tokenscope.db");
            await CreateHollowDatabaseAsync(hollowDatabase);
            var hollowBefore = await CaptureDirectoryAsync(hollowDirectory);
            var hollow = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                hollowDirectory);
            AssertFailureDocument(
                hollow,
                expectedExitCode: 2,
                expectedState: "incompatible",
                expectedCode: "required_contract_invalid");
            ExpectSnapshotsEqual(
                hollowBefore,
                await CaptureDirectoryAsync(hollowDirectory),
                "Empty same-name schema shell changed during read-only rejection.");

            var missingDirectory = Path.Combine(root, "missing");
            var missing = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                missingDirectory);
            AssertFailureDocument(
                missing,
                expectedExitCode: 2,
                expectedState: "unavailable",
                expectedCode: "database_missing");
            Expect(
                !Directory.Exists(missingDirectory),
                "Missing status lookup created its data directory.");

            var corruptDirectory = Path.Combine(root, "corrupt");
            Directory.CreateDirectory(corruptDirectory);
            var corruptDatabase = Path.Combine(corruptDirectory, "tokenscope.db");
            await File.WriteAllTextAsync(
                corruptDatabase,
                "not-a-sqlite-database",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var corruptBefore = await CaptureDirectoryAsync(corruptDirectory);
            var corrupt = await RunCliAsync(
                cliPath,
                "doctor",
                "--data-dir",
                corruptDirectory);
            AssertFailureDocument(
                corrupt,
                expectedExitCode: 2,
                expectedState: "unavailable",
                expectedCode: "database_corrupt");
            ExpectSnapshotsEqual(
                corruptBefore,
                await CaptureDirectoryAsync(corruptDirectory),
                "Corrupt database diagnosis changed the source artifact.");

            var newerDirectory = Path.Combine(root, "newer");
            Directory.CreateDirectory(newerDirectory);
            var newerDatabase = Path.Combine(newerDirectory, "tokenscope.db");
            await CreateDatabaseAsync(newerDatabase, schemaVersion: 13);
            var newerBefore = await CaptureDirectoryAsync(newerDirectory);
            var newer = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                newerDirectory);
            AssertFailureDocument(
                newer,
                expectedExitCode: 2,
                expectedState: "incompatible",
                expectedCode: "schema_newer_than_supported");
            ExpectSnapshotsEqual(
                newerBefore,
                await CaptureDirectoryAsync(newerDirectory),
                "Newer-schema diagnosis changed the database artifact.");

            var olderDirectory = Path.Combine(root, "older");
            Directory.CreateDirectory(olderDirectory);
            var olderDatabase = Path.Combine(olderDirectory, "tokenscope.db");
            await CreateDatabaseAsync(olderDatabase, schemaVersion: 11);
            var olderBefore = await CaptureDirectoryAsync(olderDirectory);
            var older = await RunCliAsync(
                cliPath,
                "status",
                "--data-dir",
                olderDirectory);
            AssertFailureDocument(
                older,
                expectedExitCode: 1,
                expectedState: "degraded",
                expectedCode: "schema_upgrade_required");
            ExpectSnapshotsEqual(
                olderBefore,
                await CaptureDirectoryAsync(olderDirectory),
                "Older-schema status changed the database instead of reporting degradation.");

            var deniedDatabase = Path.Combine(root, "denied.db");
            await File.WriteAllBytesAsync(deniedDatabase, [0]);
            var deniedService = new ReadOnlyStatusService(
                _ => throw new UnauthorizedAccessException());
            var denied = await deniedService.InspectAsync(
                deniedDatabase,
                ReadOnlyInspectionLevel.Metadata);
            Expect(
                denied.ReadOnly
                && denied.State == "unavailable"
                && denied.Code == "database_access_denied",
                "Access denied was not represented by the stable fail-closed contract.");

            var unknown = await RunCliAsync(
                cliPath,
                "doctor",
                "--unknown");
            Expect(unknown.ExitCode == 64, "Unknown doctor argument did not return EX_USAGE 64.");
            AssertUsageError(unknown);

            var invalidStatusFull = await RunCliAsync(
                cliPath,
                "status",
                "--full");
            Expect(
                invalidStatusFull.ExitCode == 64,
                "status accepted the doctor-only --full argument.");
            AssertUsageError(invalidStatusFull);
            Expect(
                snapshotDirectoriesBefore.SetEquals(CaptureSnapshotDirectories()),
                "Read-only status left a controlled temporary snapshot behind.");
        }
        finally
        {
            await DeleteRootAsync(root);
        }
    }

    private static async Task CreateDatabaseAsync(
        string databasePath,
        int schemaVersion)
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        repository.ClearIdleConnectionPool();
        if (schemaVersion == 12)
        {
            return;
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {schemaVersion};";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<SqliteConnection> OpenLiveWalWriterAsync(
        string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            PRAGMA wal_autocheckpoint = 0;
            PRAGMA user_version = 11;
            PRAGMA wal_checkpoint(TRUNCATE);
            PRAGMA user_version = 12;
            INSERT OR REPLACE INTO settings (key, value, updated_at)
            VALUES ('read_only_spec', 'committed', '2026-08-11T00:00:00.0000000Z');
            """;
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task QuiesceDatabaseAsync(string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA wal_checkpoint(TRUNCATE);
            PRAGMA journal_mode = DELETE;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreateHollowDatabaseAsync(string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE sessions (provider TEXT NOT NULL, session_id TEXT NOT NULL);
            CREATE TABLE token_samples (event_key TEXT NOT NULL);
            CREATE TABLE quota_samples (event_key TEXT NOT NULL);
            CREATE TABLE source_diagnostics (source_id TEXT NOT NULL);
            CREATE INDEX ix_sessions_provider ON sessions(provider);
            PRAGMA user_version = 12;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static void AssertHealthyStatus(
        CliResult result,
        string expectedInspection,
        bool integrityPerformed)
    {
        Expect(result.ExitCode == 0, $"Read-only command exited {result.ExitCode}: {result.StandardError}");
        Expect(string.IsNullOrEmpty(result.StandardError), "Healthy read-only command wrote stderr.");
        using var document = JsonDocument.Parse(result.StandardOutput);
        var root = document.RootElement;
        Expect(root.GetProperty("contract").GetString() == "tokenscope.read_only_status", "Status contract drifted.");
        Expect(root.GetProperty("contractVersion").GetInt32() == 1, "Status contract version drifted.");
        Expect(root.GetProperty("readOnly").GetBoolean(), "Status did not attest readOnly=true.");
        Expect(root.GetProperty("state").GetString() == "healthy", "Healthy database was not healthy.");
        Expect(root.GetProperty("code").GetString() == "ok", "Healthy database did not emit ok.");
        Expect(root.GetProperty("inspection").GetString() == expectedInspection, "Inspection level drifted.");
        Expect(
            root.GetProperty("version").GetProperty("observed").GetInt32() == 12,
            "Read-only CLI did not observe the committed schema through the live WAL.");
        Expect(
            root.GetProperty("integrity").GetProperty("performed").GetBoolean()
            == integrityPerformed,
            "Integrity execution did not match the explicit command mode.");
        Expect(
            root.GetProperty("counts").GetProperty("requiredContracts").GetInt64() == 48
            && root.GetProperty("counts").GetProperty("expectedRequiredContracts").GetInt64() == 48,
            "Required read-only database contracts were not counted.");
        AssertSafeJson(root);
    }

    private static void AssertLiveWalStatus(CliResult result, bool doctor)
    {
        Expect(
            result.ExitCode == (doctor ? 2 : 1),
            $"Live-WAL command exited {result.ExitCode}: {result.StandardError}");
        Expect(
            string.IsNullOrEmpty(result.StandardError),
            "Live-WAL operational result wrote stderr.");
        using var document = JsonDocument.Parse(result.StandardOutput);
        var root = document.RootElement;
        Expect(root.GetProperty("readOnly").GetBoolean(), "Live-WAL output omitted readOnly=true.");
        Expect(
            root.GetProperty("state").GetString()
            == (doctor ? "unavailable" : "degraded"),
            "Live-WAL state drifted.");
        Expect(
            root.GetProperty("code").GetString()
            == (doctor
                ? "live_wal_requires_quiescent_database"
                : "live_wal_zero_write_limited"),
            "Live-WAL fail-closed code drifted.");
        Expect(
            root.GetProperty("version").GetProperty("observed").GetInt32() == 11,
            "Live-WAL status did not read the bounded main-file schema header.");
        Expect(
            !root.GetProperty("integrity").GetProperty("performed").GetBoolean(),
            "Live-WAL doctor opened SQLite instead of failing closed.");
        AssertSafeJson(root);
    }

    private static void AssertFailureDocument(
        CliResult result,
        int expectedExitCode,
        string expectedState,
        string expectedCode)
    {
        Expect(
            result.ExitCode == expectedExitCode,
            $"Failure command exited {result.ExitCode}, expected {expectedExitCode}.");
        Expect(string.IsNullOrEmpty(result.StandardError), "Operational failure wrote unbounded stderr.");
        using var document = JsonDocument.Parse(result.StandardOutput);
        var root = document.RootElement;
        Expect(root.GetProperty("readOnly").GetBoolean(), "Failure output omitted readOnly=true.");
        Expect(root.GetProperty("state").GetString() == expectedState, "Failure state drifted.");
        Expect(root.GetProperty("code").GetString() == expectedCode, "Failure code drifted.");
        AssertSafeJson(root);
    }

    private static void AssertUsageError(CliResult result)
    {
        Expect(string.IsNullOrEmpty(result.StandardOutput), "Usage failure wrote stdout.");
        using var document = JsonDocument.Parse(result.StandardError);
        var root = document.RootElement;
        Expect(root.GetProperty("readOnly").GetBoolean(), "Usage output omitted readOnly=true.");
        Expect(root.GetProperty("state").GetString() == "usage_error", "Usage state drifted.");
        Expect(root.GetProperty("code").GetString() == "invalid_arguments", "Usage code drifted.");
        AssertSafeJson(root);
    }

    private static void AssertSafeJson(JsonElement element)
    {
        var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "message",
            "path",
            "prompt",
            "response",
            "token",
            "cookie",
            "email"
        };
        Inspect(element);
        return;

        void Inspect(JsonElement current)
        {
            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in current.EnumerateObject())
                {
                    Expect(
                        !forbidden.Contains(property.Name),
                        $"Read-only JSON exposed forbidden field '{property.Name}'.");
                    Inspect(property.Value);
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in current.EnumerateArray())
                {
                    Inspect(item);
                }
            }
        }
    }

    private static async Task<CliResult> RunCliAsync(
        string cliPath,
        params string[] arguments)
    {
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
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Expect(process.Start(), "Could not start the TokenScope CLI.");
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
                "The read-only CLI did not exit before the bounded timeout.");
        }

        return new CliResult(
            process.ExitCode,
            await stdoutTask,
            await stderrTask);
    }

    private static async Task<IReadOnlyDictionary<string, FileSnapshot>> CaptureDirectoryAsync(
        string directory)
    {
        var result = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(
                     directory,
                     "*",
                     SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            info.Refresh();
            result[Path.GetRelativePath(directory, path)] = new FileSnapshot(
                info.Length,
                info.LastWriteTimeUtc.Ticks,
                hash);
        }

        return result;
    }

    private static HashSet<string> CaptureSnapshotDirectories() =>
        Directory.EnumerateDirectories(
                Path.GetTempPath(),
                "tokenscope-read-only-status-*",
                SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void ExpectSnapshotsEqual(
        IReadOnlyDictionary<string, FileSnapshot> expected,
        IReadOnlyDictionary<string, FileSnapshot> actual,
        string message)
    {
        Expect(
            expected.Count == actual.Count,
            $"{message} File count {expected.Count} became {actual.Count}.");
        foreach (var pair in expected)
        {
            if (!actual.TryGetValue(pair.Key, out var observed)
                || observed is null)
            {
                throw new InvalidOperationException($"{message} Missing {pair.Key}.");
            }
            Expect(
                observed == pair.Value,
                $"{message} Changed {pair.Key}: "
                + $"size {pair.Value.Size}->{observed.Size}, "
                + $"mtime {pair.Value.LastWriteTicks}->{observed.LastWriteTicks}, "
                + $"hashEqual={pair.Value.Sha256 == observed.Sha256}.");
        }
    }

    private static string FindCliPath()
    {
        var repositoryRoot = FindRepositoryRoot();
        var configuration = new DirectoryInfo(
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
            .Parent?.Name
            ?? throw new InvalidOperationException(
                "Could not determine the reliability build configuration.");
        var path = Path.Combine(
            repositoryRoot,
            "src",
            "TokenScope.Cli",
            "bin",
            configuration,
            "net8.0",
            "TokenScope.Cli.dll");
        Expect(File.Exists(path), "The CLI build output is missing.");
        return path;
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

        throw new InvalidOperationException("Could not locate TokenScope.sln.");
    }

    private static async Task DeleteRootAsync(string root)
    {
        var resolved = Path.GetFullPath(root);
        var expectedParent = Path.GetFullPath(Path.GetTempPath());
        Expect(
            resolved.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(resolved).StartsWith(
                "tokenscope-read-only-cli-",
                StringComparison.Ordinal),
            "Refusing to delete outside the owned read-only CLI fixture root.");
        if (Directory.Exists(resolved))
        {
            await Task.Run(() => Directory.Delete(resolved, recursive: true));
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record CliResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);

    private sealed record FileSnapshot(
        long Size,
        long LastWriteTicks,
        string Sha256);
}
