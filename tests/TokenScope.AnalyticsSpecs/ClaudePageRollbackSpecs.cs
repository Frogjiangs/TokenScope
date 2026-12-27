using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// The program of r39h, from its own release (TS_REVIEW_OLD names the folder), stores into a database that this version has
/// set up; this version goes on reading it, with its ledger still in memory.
/// </summary>
internal static class ClaudePageRollbackSpecs
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 18, 0, 0, TimeSpan.Zero);

    /// <summary>The store of the other program, by its public and internal members.</summary>
    private sealed class Other(string folder, string path)
    {
        private readonly Assembly _core = new AssemblyLoadContext("r39h").LoadFromAssemblyPath(Path.Combine(folder, "TokenScope.Core.dll"));
        private object? _store;

        private Type Of(string name) => _core.GetType("TokenScope.Core.ClaudeCode." + name, throwOnError: true)!;
        private object Store => _store ??= Activator.CreateInstance(Of("ClaudeCodeStore"), path)!;

        private async Task CallAsync(string name, int parameters, params object?[] values)
        {
            var method = Of("ClaudeCodeStore").GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(method => method.Name == name && method.GetParameters().Length == parameters);
            await (Task)method.Invoke(Store, values)!;
        }

        public string Version => _core.GetName().Version + ", " + _core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        public Task InitializeAsync()
        {
            // Another start is another store.
            _store = null;
            return CallAsync("InitializeAsync", 1, CancellationToken.None);
        }

        public Task StoreAsync(string file, string session, params (string Key, DateTimeOffset At, long Output, string Model)[] rows)
        {
            var type = Of("ClaudeTranscriptRecord");
            var records = Array.CreateInstance(type, rows.Length + 1);
            var owner = Activator.CreateInstance(type, Enum.Parse(Of("ClaudeTranscriptKind"), "SessionOwner"), session, null)!;
            type.GetProperty("OwnerAccount")!.SetValue(owner, "00000000000000cd");
            records.SetValue(owner, 0);
            for (var n = 0; n < rows.Length; n++)
            {
                var row = Activator.CreateInstance(type, Enum.Parse(Of("ClaudeTranscriptKind"), "Usage"), session, (DateTimeOffset?)rows[n].At)!;
                foreach (var (name, value) in new (string, object)[] { ("MessageKey", rows[n].Key), ("RecordUuid", "line-" + rows[n].Key), ("Model", rows[n].Model), ("InputTokens", 7L), ("OutputTokens", rows[n].Output), ("CacheReadTokens", 900L) })
                    type.GetProperty(name)!.SetValue(row, value);
                records.SetValue(row, n + 1);
            }
            return CallAsync("ApplyAsync", 9, file, session, "project", false, records, (long)rows.Length, (long)rows.Length, Now, CancellationToken.None);
        }

        public Task SettleAsync() => CallAsync("RefreshAttributionAsync", 3, Activator.CreateInstance(Of("ClaudeAttributionOptions"), new object[] { true }), 1_000, CancellationToken.None);
    }

    public static async Task TheDailyVersionGoesOnAsync()
    {
        if (Environment.GetEnvironmentVariable("TS_REVIEW_OLD") is not { Length: > 0 } folder)
        {
            Console.WriteLine("PASS no release of r39h was given");
            return;
        }
        var root = Directory.CreateTempSubdirectory("ts-claude-back-");
        var path = Path.Combine(root.FullName, "claude.db");
        var store = new ClaudeCodeStore(path);
        await store.InitializeAsync();
        var book = new ClaudePageBook(path, apart: 8);
        ClaudeCodeCollectorStatus Status() => new("watching", [], 1, Now, Now, 1, null);
        Task<IReadOnlyList<ClaudeT3TurnRef>?> Turns(CancellationToken token) => Task.FromResult<IReadOnlyList<ClaudeT3TurnRef>?>(
            [new("s1", "line-m3", Now.AddMinutes(-30), 1_007), new("s2", "line-b1", Now.AddMinutes(-5), 930)]);
        var kept = new ClaudeCodeAnalyticsService(store, Status, Path.Combine(root.FullName, "none"), Turns) { Book = book };
        var old = new R39h.ClaudeCodeAnalyticsService(store, Status, Path.Combine(root.FullName, "none"), Turns);
        await using var peer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await peer.OpenAsync();
        async Task<string> Ask(string sql)
        {
            await using var command = peer.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
        }
        const string guards = "SELECT group_concat(name||sql) FROM (SELECT name, sql FROM sqlite_schema WHERE type='trigger' AND (name GLOB 'cc_page_*' OR name GLOB 'cc_corrections_*') ORDER BY name);";
        async Task Same(string when)
        {
            foreach (var scope in new[] { null, "00000000000000cd", "unassigned" })
                ClaudePageBookSpecs.ExpectSame($"{when}, {scope ?? "everybody"}", JsonSerializer.Serialize(await kept.GetOverviewAsync(Now, default, scope, "UTC", "7d"), Web),
                    JsonSerializer.Serialize(await old.GetOverviewAsync(Now, default, scope, "UTC", "7d"), Web));
            ClaudePageBookSpecs.ExpectSame(when + ", conversations", JsonSerializer.Serialize(await kept.GetSessionsAsync(50, Now), Web), JsonSerializer.Serialize(await old.GetSessionsAsync(50, Now), Web));
        }
        void Expect(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

        var other = new Other(folder, path);
        await other.StoreAsync("a.jsonl", "s1", [.. Enumerable.Range(0, 40).Select(n => ($"m{n}", Now.AddMinutes(-90 + n), 100L + n, n % 9 == 8 ? "deepseek-v4.1-flash" : "claude-opus-5-6"))]);
        await other.SettleAsync();
        await Same("r39h has stored a first transcript");
        var (before, counts) = (await Ask(guards), book.Counts);
        Expect(before.Length > 1_000, "The guards are not there.");

        // The daily version starts on this database, follows a transcript, completes a response and decides accounts.
        await other.InitializeAsync();
        Expect(await Ask(guards) == before, "A start of r39h changed the guards.");
        await other.StoreAsync("b.jsonl", "s2", ("b1", Now.AddMinutes(-5), 30, "claude-sonnet-5-6"), ("b2", Now.AddMinutes(-4), 40, "claude-opus-5-6"));
        await Same("r39h has stored a second one");
        await other.StoreAsync("a.jsonl", "s1", ("m39", Now.AddMinutes(-51), 5_000, "claude-opus-5-6"), ("m2", Now.AddMinutes(-88), 6_000, "claude-opus-5-6"));
        await other.SettleAsync();
        await Same("r39h has completed two responses and decided the accounts");
        // Its own price list differs from ours at most by its name; a start of either prices again.
        await Ask("UPDATE cc_meta SET value='another list' WHERE key='pricing_source'; UPDATE cc_messages SET cost_usd=1 WHERE rowid%2=0;");
        await other.InitializeAsync();
        await Same("r39h has priced everything again");
        await store.InitializeAsync();
        await Same("this version has started again");
        Expect(await Ask(guards) == before && await Ask("PRAGMA integrity_check;") == "ok" && await Ask("PRAGMA foreign_key_check;") == "", "The database is not what it was.");
        Expect(book.Counts.Unkept == 0, $"The ledger was not kept {book.Counts.Unkept} times.");
        Console.WriteLine($"PASS r39h ({other.Version}) goes on with the database of this version, and back ({counts}, then {book.Counts})");
        await book.CloseAsync();
        await peer.CloseAsync();
        SqliteConnection.ClearAllPools();
        root.Delete(recursive: true);
    }
}
