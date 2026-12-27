using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

/// <summary>
/// DRIFT-D07: a database left with a non-empty WAL (crash, power loss, stop
/// without checkpoint) must be inspected through a private copy of the main
/// file and its WAL. An immutable open of the main file alone silently reads
/// the pre-WAL state.
/// </summary>
internal static class ReadOnlyStatusWalSpecs
{
    public static async Task LeftoverWalIsReadWithoutWritingTheSourceAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tokenscope-status-wal-{Guid.NewGuid():N}");
        var live = Path.Combine(root, "live");
        var leftover = Path.Combine(root, "leftover");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(leftover);
        try
        {
            var liveDatabase = Path.Combine(live, "tokenscope.db");
            var repository = new TelemetryRepository(liveDatabase);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            repository.ClearIdleConnectionPool();
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = liveDatabase,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();
            await using (var writer = new SqliteConnection(connectionString))
            {
                await writer.OpenAsync();
                await using (var command = writer.CreateCommand())
                {
                    // Schema 11 reaches the main file; schema 12 and a new table
                    // exist only in the WAL.
                    command.CommandText =
                        """
                        PRAGMA journal_mode = WAL;
                        PRAGMA wal_autocheckpoint = 0;
                        PRAGMA user_version = 11;
                        PRAGMA wal_checkpoint(TRUNCATE);
                        PRAGMA user_version = 12;
                        CREATE TABLE wal_only_marker (value INTEGER NOT NULL);
                        INSERT INTO wal_only_marker VALUES (1);
                        """;
                    await command.ExecuteNonQueryAsync();
                }

                // Copy while the writer is idle and still open: the state a
                // crash leaves behind (main file + committed WAL, no checkpoint).
                foreach (var suffix in new[] { string.Empty, "-wal" })
                {
                    using var source = new FileStream(
                        liveDatabase + suffix,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var target = File.Create(Path.Combine(leftover, "tokenscope.db" + suffix));
                    await source.CopyToAsync(target);
                }
            }

            var leftoverDatabase = Path.Combine(leftover, "tokenscope.db");
            Expect(new FileInfo(leftoverDatabase + "-wal").Length > 0, "The fixture did not leave a non-empty WAL.");
            var before = Fingerprint(leftover);

            // The defect: an immutable open of the main file reads schema 11.
            await using (var stale = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = new Uri(Path.Combine(root, "stale-probe.db")).AbsoluteUri,
                                 Pooling = false
                             }.ToString()))
            {
                File.Copy(leftoverDatabase, Path.Combine(root, "stale-probe.db"));
                File.Copy(leftoverDatabase + "-wal", Path.Combine(root, "stale-probe.db-wal"));
                stale.ConnectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = new Uri(Path.Combine(root, "stale-probe.db")).AbsoluteUri + "?immutable=1",
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString();
                await stale.OpenAsync();
                await using var version = stale.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Expect(Convert.ToInt32(await version.ExecuteScalarAsync()) == 11,
                    "The probe no longer reproduces the immutable stale read.");
            }

            var service = new ReadOnlyStatusService();
            var status = await service.InspectAsync(leftoverDatabase, ReadOnlyInspectionLevel.Metadata);
            var doctor = await service.InspectAsync(leftoverDatabase, ReadOnlyInspectionLevel.Quick);
            Expect(status.Version.Observed == 12 && status.State == "healthy" && status.Code == "ok",
                $"Status did not read the WAL ({status.State}/{status.Code}/schema {status.Version.Observed}).");
            Expect(doctor.Version.Observed == 12 && doctor.Integrity.Performed && doctor.State == "healthy",
                $"Doctor did not read the WAL ({doctor.State}/{doctor.Code}).");
            var after = Fingerprint(leftover);
            Expect(before.SequenceEqual(after),
                "Inspecting a leftover WAL wrote to the source directory.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string[] Fingerprint(string directory) =>
        Directory.GetFiles(directory)
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => Path.GetFileName(path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .ToArray();

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
