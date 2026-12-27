using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Configuration;
using TokenScope.Core.T3Code;
using TokenScope.Core.Hosting;

internal static class T3CodeSignatureReuseSpecs
{
    public static async Task SignatureFollowsWalChangesAndRejectsTornHeadersAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-t3-signature", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = Path.Combine(root, "statev2.sqlite");
            SqliteFileSignature afterCheckpoint;
            await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                await connection.OpenAsync();
                await ExecuteAsync(connection, "PRAGMA journal_mode=WAL;");
                await ExecuteAsync(connection, """
                    CREATE TABLE rows (id INTEGER PRIMARY KEY, payload TEXT NOT NULL);
                    INSERT INTO rows VALUES (1, '{"v":"aaaaaaaa"}');
                    INSERT INTO rows VALUES (2, '{"v":"bbbbbbbb"}');
                    """);
                var initial = SqliteFileSignature.Capture(database);
                Expect(initial is not null, "A readable WAL database did not produce a signature.");
                Expect(initial!.Equals(SqliteFileSignature.Capture(database)),
                    "An unchanged database produced different signatures.");

                await ExecuteAsync(connection, "INSERT INTO rows VALUES (3, '{\"v\":\"cccccccc\"}');");
                var afterInsert = SqliteFileSignature.Capture(database);
                Expect(afterInsert is not null && initial != afterInsert,
                    "An inserted row did not change the signature.");

                // Same length as the original value; only the bytes differ.
                await ExecuteAsync(connection, "UPDATE rows SET payload = '{\"v\":\"dddddddd\"}' WHERE id = 1;");
                var afterUpdate = SqliteFileSignature.Capture(database);
                Expect(afterUpdate is not null && afterInsert != afterUpdate,
                    "An equal-length update did not change the signature.");

                await ExecuteAsync(connection, "DELETE FROM rows WHERE id = 2;");
                var afterDelete = SqliteFileSignature.Capture(database);
                Expect(afterDelete is not null && afterUpdate != afterDelete,
                    "A deleted row did not change the signature.");

                await ExecuteAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
                afterCheckpoint = SqliteFileSignature.Capture(database)!;
                Expect(afterCheckpoint is not null && afterDelete != afterCheckpoint,
                    "A truncated WAL checkpoint did not change the signature.");

                // Copy the live database files and tear one byte in the second
                // wal-index header copy without disturbing the open connection.
                var tornBase = Path.Combine(root, "torn.sqlite");
                CopyShared(database, tornBase);
                CopyShared(database + "-wal", tornBase + "-wal");
                CopyShared(database + "-shm", tornBase + "-shm");
                await using (var shm = new FileStream(tornBase + "-shm", FileMode.Open,
                                 FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                {
                    shm.Position = 48 + 4;
                    var original = shm.ReadByte();
                    shm.Position = 48 + 4;
                    shm.WriteByte((byte)(original ^ 0x5a));
                }
                Expect(SqliteFileSignature.Capture(tornBase) is null,
                    "Torn -shm wal-index header copies were accepted as a stable signature.");
            }

            Expect(!File.Exists(database + "-wal") && !File.Exists(database + "-shm"),
                "Closing the last WAL connection left -wal/-shm behind.");
            var afterClose = SqliteFileSignature.Capture(database);
            Expect(afterClose is not null && afterCheckpoint != afterClose,
                "Removing -wal/-shm when the last connection closed did not change the signature.");

            // A missing database, -wal and -shm are recorded as absent rather
            // than rejected: Capture returns a stable non-null signature that
            // differs from one for an existing database.
            var missingPath = Path.Combine(root, "missing", "statev2.sqlite");
            var missing = SqliteFileSignature.Capture(missingPath);
            Expect(missing is not null && missing.Equals(SqliteFileSignature.Capture(missingPath))
                   && missing != afterClose,
                "A missing database was not recorded as a distinct absent signature.");
            var emptyPath = Path.Combine(root, "empty.sqlite");
            await File.WriteAllBytesAsync(emptyPath, []);
            Expect(SqliteFileSignature.Capture(emptyPath) is { } empty && empty != missing,
                "An existing empty database file was confused with a missing one.");

            using (var locked = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.None))
                Expect(SqliteFileSignature.Capture(database) is null,
                    "An unreadable database file did not yield a null signature.");
            Console.WriteLine("PASS T3 file signature follows WAL changes and rejects torn headers");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task BackgroundProjectionPreservesFallbackAndDetailAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            await EnableWalAsync(fixture.DatabasePath);
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("actual", "actual", "claude-real", at,
                CompleteUsage(10, 2, "claude-real"), instance: "claudeAgent");
            await fixture.AddTurnAsync("fallback", "fallback", null, at.AddMinutes(1),
                null, "opencode", "opencode");
            await fixture.AddTurnAsync("usage", "usage", null, at.AddMinutes(2),
                CompleteUsage(5, 1, "claude-measured"), instance: "claudeAgent");
            await fixture.AddTurnAsync("blank", "blank", null, at.AddMinutes(3),
                CompleteUsage(3, 2, "   "), "opencode", "opencode");
            Expect(T3CodeAnalyticsService.UsageHasModel("""{"models":[null, 1, "claude-measured"]}""")
                   && !T3CodeAnalyticsService.UsageHasModel("""{"models":[null, 1, " "]}""")
                   && !T3CodeAnalyticsService.UsageHasModel("{") && !T3CodeAnalyticsService.UsageHasModel(null),
                "The request lookup predicate disagrees with observed-model evidence.");
            await using (var db = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                await db.OpenAsync();
                await ExecuteAsync(db, """
                    UPDATE orchestration_v2_projection_runs
                    SET payload_json = '{"modelSelection":{"model":"deepseek-flash"}}';
                    """);
            }
            await PrimeWalFilesAsync(fixture.DatabasePath);

            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")]);
            var tracker = new SnapshotRevisionTracker("projection");
            await service.RefreshOverviewTurnsAsync(tracker, default);
            var summary = service.OverviewTurns;
            Expect(summary.Complete && summary.Turns.Count(t => t.Provider == "anthropic") == 2
                   && summary.Turns.Count(t => t.Provider == "deepseek") == 2,
                "Background grouping lost a requested-model fallback or overrode an observed model.");
            var detail = await service.GetOverviewAsync("all");
            Expect(detail.Models.Single(m => m.Model == "claude-real").RequestedModels.Contains("deepseek-flash")
                   && detail.Models.Single(m => m.Model == "claude-measured").RequestedModels.Contains("deepseek-flash"),
                "Detail lost requested models after a background refresh.");
            Expect(service.DatabaseReads == 2, "Detail did not upgrade the background-only projection.");
            await service.RefreshOverviewTurnsAsync(tracker, default);
            Expect(service.DatabaseReads == 2 && service.SkippedReads == 1
                   && service.OverviewTurns.Turns.SequenceEqual(summary.Turns),
                "Reusing full detail changed grouping or triggered another read.");
        });
    }

    public static async Task UnchangedDatabaseSkipsReadAndChangesRefreshAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            var home = Path.Combine(fixture.Root, "t3-home");
            await EnableWalAsync(fixture.DatabasePath);
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("first", "first", "model-first", at,
                CompleteUsage(10, 2, "model-first"));
            // The first read-only open of a WAL database creates empty -wal/-shm
            // files; prime that state so the service starts from a stable file set.
            await PrimeWalFilesAsync(fixture.DatabasePath);

            long now = 1_000_000;
            var service = new T3CodeAnalyticsService([home]) { MonotonicMilliseconds = () => now };
            var first = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 1 && service.SkippedReads == 0,
                "The first T3 overview did not read the database.");
            Expect(first.Totals.Turns == 1 && first.Totals.TotalTokens == 12
                   && first.Sources.Single().Error is null,
                "The first T3 overview did not return the recorded turn.");

            var second = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 1 && service.SkippedReads == 1,
                "An unchanged T3 database was read again instead of reusing the saved read.");
            Expect(second.Totals.Turns == first.Totals.Turns
                   && second.Totals.TotalTokens == first.Totals.TotalTokens
                   && second.State == first.State
                   && second.Models.Single().Model == first.Models.Single().Model,
                "The reused T3 overview differed from the real read.");

            await fixture.AddTurnAsync("second", "second", "model-second", at.AddMinutes(1),
                CompleteUsage(20, 3, "model-second"));
            var inserted = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 2 && service.SkippedReads == 1,
                "A committed turn did not trigger a database read.");
            Expect(inserted.Totals.Turns == 2 && inserted.Totals.TotalTokens == 35,
                "A committed turn was not visible after the database was read again.");

            // The read above recreated empty -wal/-shm files; settle the snapshot
            // on the stable on-disk state before testing the small-file checks.
            var settled = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 3 && service.SkippedReads == 1,
                "The snapshot did not adopt the empty -wal/-shm files a read-only open leaves.");
            var stable = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 3 && service.SkippedReads == 2,
                "A stable database with empty -wal/-shm files did not reuse the snapshot.");

            var settingsPath = Path.Combine(home, "userdata", "settings.json");
            await File.AppendAllTextAsync(settingsPath, "\n");
            var settingsChanged = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 4 && service.SkippedReads == 2,
                "Rewriting settings.json did not trigger a database read.");
            Expect(settingsChanged.Totals.TotalTokens == 35
                   && settingsChanged.Sources.Single().Error is null,
                "A settings rewrite broke the valid T3 overview.");
            _ = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 4 && service.SkippedReads == 3,
                "The refreshed settings state was not reused.");

            var versionPath = Path.Combine(home, "userdata", "desktop-last-started-version");
            await File.WriteAllTextAsync(versionPath, "0.1.13.1");
            var versionChanged = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 5 && service.SkippedReads == 3,
                "Rewriting desktop-last-started-version did not trigger a database read.");
            Expect(versionChanged.Sources.Single().Version == "0.1.13.1",
                "The rewritten version was not read.");

            now += 299_999;
            _ = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 5 && service.SkippedReads == 4,
                "A snapshot younger than five minutes was not reused.");
            now += 1; // exactly five minutes after the last real read
            _ = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 6 && service.SkippedReads == 4,
                "A snapshot five minutes old was still reused.");
            now -= 1; // clock moved backwards: treated as expired
            _ = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 7 && service.SkippedReads == 4,
                "A backwards monotonic clock reading was treated as fresh.");
            _ = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 7 && service.SkippedReads == 5,
                "A snapshot was not reused after the clock moved backwards and was captured again.");

            // A fixture-backed service always reads the database.
            var fixtureRoot = Path.Combine(fixture.Root, "sources-fixture");
            var fixtureUserdata = Path.Combine(fixtureRoot, "t3_home", "userdata");
            Directory.CreateDirectory(fixtureUserdata);
            File.Copy(fixture.DatabasePath, Path.Combine(fixtureUserdata, "statev2.sqlite"));
            File.Copy(settingsPath, Path.Combine(fixtureUserdata, "settings.json"));
            File.Copy(versionPath, Path.Combine(fixtureUserdata, "desktop-last-started-version"));
            var fixtureService = new T3CodeAnalyticsService(fixture: FixtureSources.Open(fixtureRoot))
            {
                MonotonicMilliseconds = () => now
            };
            var fixtureFirst = await fixtureService.GetOverviewAsync("all");
            var fixtureSecond = await fixtureService.GetOverviewAsync("all");
            Expect(fixtureService.DatabaseReads == 2 && fixtureService.SkippedReads == 0,
                "A fixture-backed T3 service reused a snapshot instead of reading the database.");
            Expect(fixtureFirst.Totals.Turns == 2 && fixtureSecond.Totals.Turns == 2
                   && fixtureSecond.Totals.TotalTokens == fixtureFirst.Totals.TotalTokens,
                "The fixture-backed T3 service did not read every time.");
            Console.WriteLine("PASS T3 unchanged database skips reads and refreshes on changes");
        });
    }

    public static async Task FailedDatabaseReadIsNeitherReusedNorCachedAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            var home = Path.Combine(fixture.Root, "t3-home");
            await EnableWalAsync(fixture.DatabasePath);
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("before-failure", "before-failure", "model-before", at,
                CompleteUsage(7, 5, "model-before"));
            await PrimeWalFilesAsync(fixture.DatabasePath);

            long now = 2_000_000;
            var service = new T3CodeAnalyticsService([home]) { MonotonicMilliseconds = () => now };
            var healthy = await service.GetOverviewAsync("all");
            Expect(healthy.Totals.Turns == 1 && healthy.Totals.TotalTokens == 12
                   && service.DatabaseReads == 1 && service.SkippedReads == 0,
                "The healthy T3 database was not read.");
            _ = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 1 && service.SkippedReads == 1,
                "The unchanged healthy database was not reused.");

            // Replace the projection with bytes that are not a SQLite database.
            await File.WriteAllBytesAsync(fixture.DatabasePath,
                Encoding.UTF8.GetBytes("this is not an sqlite database"));
            var failed = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 2 && service.SkippedReads == 1,
                "A changed unreadable database was skipped instead of read.");
            Expect(failed.State == "unavailable" && failed.Sources.Single().State == "unreadable"
                   && failed.Sources.Single().Error is not null
                   && failed.Totals.Turns == 0 && failed.Totals.TotalTokens is null
                   && failed.Totals.TokenStatus == "unavailable",
                "A failed database read did not report the source as unreadable.");

            var again = await service.GetOverviewAsync("all");
            Expect(service.DatabaseReads == 3 && service.SkippedReads == 1,
                "A failed read left a reusable snapshot behind.");
            Expect(again.State == "unavailable" && again.Sources.Single().State == "unreadable"
                   && again.Totals.Turns == 0 && again.Totals.TotalTokens is null,
                "Stale turns were reused after a failed database read.");
            Console.WriteLine("PASS T3 failed database read is not reused or cached");
        });
    }

    private static async Task EnableWalAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;";
        var mode = await command.ExecuteScalarAsync() as string;
        Expect(string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase),
            "The test database did not enter WAL mode.");
    }

    // A read-only open of a WAL database without -wal/-shm creates empty files;
    // doing it in setup leaves the same state a previous read-only open would.
    private static async Task PrimeWalFilesAsync(string databasePath)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master;";
        await command.ExecuteScalarAsync();
    }

    private static object CompleteUsage(long input, long output, string model) => new
    {
        usageScope = "main_agent", usageStatus = "complete", inputTokens = input,
        outputTokens = output, models = new[] { model }
    };

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static void CopyShared(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
