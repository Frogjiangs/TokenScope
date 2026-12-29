using Microsoft.Data.Sqlite;

namespace TokenScope.Core.Storage;

// Keep SQLite transient B-trees (GROUP BY, ORDER BY, temp tables) in memory
// so every service connection stops spilling them to the system temp directory.
internal static class SqliteSession
{
    internal const long ReadOnlyMmapSizeBytes = 2_147_483_648L;

    internal static void Configure(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA temp_store=MEMORY;";
        command.ExecuteNonQuery();
    }

    internal static async Task ConfigureAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA temp_store=MEMORY;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task ConfigureReadOnlyAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA temp_store=MEMORY; PRAGMA mmap_size={ReadOnlyMmapSizeBytes};";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
