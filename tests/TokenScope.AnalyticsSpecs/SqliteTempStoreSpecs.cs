using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

internal static class SqliteTempStoreSpecs
{
    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    public static Task MemoryAsync()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        SqliteSession.Configure(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA temp_store;";
        Check(Convert.ToInt32(command.ExecuteScalar()) == 2, "Memory connection temp_store is not MEMORY.");
        return Task.CompletedTask;
    }

    public static async Task ReadOnlyFileAsync()
    {
        var directory = Directory.CreateTempSubdirectory("tokenscope-temp-store-");
        var path = Path.Combine(directory.FullName, "fixture.db");
        try
        {
            using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Pooling = false
            }.ToString()))
            {
                await writer.OpenAsync();
                using var create = writer.CreateCommand();
                create.CommandText = "CREATE TABLE sample (value INTEGER);";
                await create.ExecuteNonQueryAsync();
            }
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            await connection.OpenAsync();
            await SqliteSession.ConfigureAsync(connection);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA temp_store;";
            Check(Convert.ToInt32(await command.ExecuteScalarAsync()) == 2,
                "Read-only file connection temp_store is not MEMORY.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    public static async Task MmapSizeAsync()
    {
        var directory = Directory.CreateTempSubdirectory("tokenscope-mmap-");
        var path = Path.Combine(directory.FullName, "fixture.db");
        try
        {
            using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Pooling = false
            }.ToString()))
            {
                await writer.OpenAsync();
                using var create = writer.CreateCommand();
                create.CommandText = "CREATE TABLE sample (value INTEGER); INSERT INTO sample VALUES (1);";
                await create.ExecuteNonQueryAsync();
            }
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Pooling = false
            }.ToString());
            await connection.OpenAsync();
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA mmap_size=2147483648;";
                await pragma.ExecuteNonQueryAsync();
            }
            await using var query = connection.CreateCommand();
            query.CommandText = "PRAGMA mmap_size;";
            Check(Convert.ToInt64(await query.ExecuteScalarAsync()) > 0, "mmap_size pragma did not take effect.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
