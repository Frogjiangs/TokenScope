using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// A made-up Claude ledger with a clock of its own, and somebody else's connection to it, which has none of the
/// settings this application makes on its own.
/// </summary>
internal abstract class ClaudeLedgerWorld : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ts-claude-page-");

    protected ClaudeLedgerWorld(int seed, DateTimeOffset now)
    {
        (Random, Now) = (new Random(unchecked(seed * 104_729)), now);
        Store = new(Path.Combine(Folder, "claude.db"));
    }

    public Random Random { get; }
    public DateTimeOffset Now { get; set; }
    public ClaudeCodeStore Store { get; }
    public string Folder => _root.FullName;
    protected SqliteConnection Peer { get; private set; } = null!;

    protected async Task OpenAsync()
    {
        Peer = new(new SqliteConnectionStringBuilder { DataSource = Store.DatabasePath, Pooling = false }.ToString());
        await Peer.OpenAsync();
        await RunAsync("PRAGMA synchronous = OFF; PRAGMA recursive_triggers = OFF;");
    }

    public virtual async ValueTask DisposeAsync()
    {
        await Peer.DisposeAsync();
        foreach (var mode in new[] { SqliteOpenMode.ReadWriteCreate, SqliteOpenMode.ReadOnly })
        {
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Store.DatabasePath,
                Mode = mode, Cache = SqliteCacheMode.Default, Pooling = true }.ToString());
            SqliteConnection.ClearPool(pool);
        }
        _root.Delete(recursive: true);
    }

    protected static string Time(DateTimeOffset at) => ClaudeCodeStore.Format(at);

    protected TItem Any<TItem>(IReadOnlyList<TItem> items) => items[Random.Next(items.Count)];

    protected Guid NextGuid()
    {
        var bytes = new byte[16];
        Random.NextBytes(bytes);
        return new(bytes);
    }

    protected SqliteCommand Query(string sql, params (string Name, object? Value)[] values)
    {
        var command = Peer.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public async Task RunAsync(string sql, params (string Name, object? Value)[] values)
    {
        await using var command = Query(sql, values);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var command = Query(sql);
        return await command.ExecuteScalarAsync();
    }

    public async Task<List<string>> ListAsync(string sql)
    {
        var result = new List<string>();
        await using var command = Query(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>A text of some row, or "none".</summary>
    protected async Task<string> AnyAsync(string column, string table) =>
        await ScalarAsync($"SELECT {column} FROM {table} ORDER BY random() LIMIT 1;") as string ?? "none";
}
