using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Monitoring;
using TokenScope.Core.T3Code;

/// <summary>
/// The Claude responses the overview keeps must be those that a read from the start finds at the same moment,
/// whatever was stored late, completed, corrected, replaced, taken out or named by T3 in between.
/// </summary>
internal static class ClaudeOverviewBookSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 23, 41, 0, 250, TimeSpan.Zero);
    private static readonly string[] Models =
        ["claude-opus-5-6", "claude-opus-5-6", "claude-haiku-5-5", "unknown", " ", "deepseek-v4.1-flash:1214", "opencode-go/deepseek-v4.1-flash"];

    public static async Task RandomHistoriesAsync()
    {
        var (built, followed, steps) = (0, 0, 0);
        // Every fourth runs on a table of lines without a key of its own, where one line can belong to two responses.
        await RandomSeeds.RunAsync("Claude overview book", 8, async seed =>
        {
            await using (var world = await World.CreateAsync(seed, keyed: seed % 4 != 0))
            {
                for (var n = 0; n < 60; n++) await world.StoreAsync(world.Now.AddMinutes(-world.Random.Next(0, 6 * 24 * 60)));
                await world.CompareAsync($"seed {seed}, first read");
                for (var step = 1; step <= 220; step++)
                {
                    var before = world.Book.Counts.Built;
                    var (what, followable) = await world.ChangeAsync();
                    if (world.Random.Next(3) == 0) world.TalkInT3();
                    if (world.Random.Next(4) != 0) world.Now += TimeSpan.FromMilliseconds(world.Random.Next(1, 90_000));
                    await world.CompareAsync($"seed {seed}, step {step}, after {what}");
                    if (followable && world.Book.Counts.Built != before)
                        throw new InvalidOperationException($"seed {seed}, step {step}: {what} read the whole ledger.");
                    Interlocked.Increment(ref steps);
                }
                Interlocked.Add(ref built, world.Book.Counts.Built);
                Interlocked.Add(ref followed, world.Book.Counts.Followed);
            }
        });
        Expect(followed > steps / 5 * 3 && built > steps / 22, $"{followed} of {steps} steps were followed, {built} read everything.");
        Console.WriteLine($"PASS kept Claude responses equal a read from the start ({followed} followed, {built} read in full)");
    }

    public static async Task OneResponseCostsOneResponseAsync()
    {
        await using var world = await World.CreateAsync(11, keyed: true);
        await world.RunAsync("BEGIN;");
        for (var n = 0; n < 4_000; n++) await world.StoreAsync(world.Now.AddMinutes(-3 * n - 1), session: "talk-" + n % 5);
        await world.RunAsync("COMMIT;");
        world.NameEverything();
        await world.CompareAsync("a long ledger");
        async Task Costs(string what, int most)
        {
            var before = world.Book.Counts.Responses;
            await world.CompareAsync(what);
            var read = world.Book.Counts.Responses - before;
            Expect(world.Book.Counts.Built == 1 && read <= most, $"{what}: {read} responses were read, {world.Book.Counts.Built} times all of them.");
        }
        await Costs("nothing new", 0);
        await world.RunAsync("UPDATE cc_messages SET cost_usd = 1.5;");
        // The last response is looked at whenever the database has moved at all.
        await Costs("new prices", 1);
        await world.StoreAsync(world.Now.AddMilliseconds(-1));
        await Costs("one response", 2);
        await world.StoreAsync(world.Now.AddDays(-5));
        await Costs("a late response", 3);
        await world.StoreAsync(world.Now.AddSeconds(10));
        await Costs("a response from a clock that is ahead", 1);
        world.Now += TimeSpan.FromSeconds(20);
        await Costs("its time has come, and nothing else happened", 1);
        await world.RunAsync("UPDATE cc_messages SET output_tokens = output_tokens + 9 WHERE rowid = 700;");
        await Costs("an old response completed", 2);
        world.TalkInT3();
        await Costs("T3 names another response", 0);
        Console.WriteLine("PASS one Claude response costs one response, not the ledger");
    }

    // Without a key of its own the table can hold a line twice, for two responses. The one it came with first counts.
    public static async Task RepeatedLineKeepsItsFirstResponseAsync()
    {
        await using var world = await World.CreateAsync(13, keyed: false);
        async Task<DateTimeOffset> Stored(string key, int minutes)
        {
            var at = world.Now.AddMinutes(-minutes);
            await world.StoreAsync(at, "talk-1", key, lines: 0);
            await world.RunAsync("UPDATE cc_messages SET is_sidechain = 0, model = 'claude-opus-5-6' WHERE message_key = $key;", ("$key", key));
            return at;
        }
        async Task Is(string line, DateTimeOffset at, string when)
        {
            world.NameEverything();
            await world.CompareAsync(when);
            var found = await world.ReachedAsync("talk-1", line);
            Expect(found == at, $"{when}: the turn ends {found:T} instead of {at:T}.");
        }
        var (early, late) = (await Stored("early", 30), await Stored("late", 20));
        await world.LineAsync("late", "twice");
        await Is("twice", late, "a line");
        await world.LineAsync("early", "twice");
        await Is("twice", late, "the same line again");
        await world.LineAsync("absent", "awaited");
        await world.LineAsync("early", "awaited");
        await Is("awaited", early, "a line whose own response is not there yet");
        var absent = await Stored("absent", 10);
        await Is("awaited", absent, "its own response has come");
        await world.RunAsync("DELETE FROM cc_record_uuids WHERE message_key = 'late';");
        await Is("twice", early, "the first one taken out");
        Console.WriteLine("PASS a Claude line that was stored twice belongs to its first response");
    }

    // Each of these is rare enough for the random histories to go by without it.
    public static async Task NamedLineIsFoundAgainAsync()
    {
        await using var world = await World.CreateAsync(14, keyed: true);
        DateTimeOffset Before(int minutes) => world.Now.AddMinutes(-minutes);
        async Task Stored(string key, int minutes)
        {
            await world.StoreAsync(Before(minutes), "talk-1", key, lines: 0);
            await world.RunAsync("UPDATE cc_messages SET is_sidechain = 0, model = 'claude-opus-5-6' WHERE message_key = $key;", ("$key", key));
        }
        async Task Is(string line, DateTimeOffset? at, string when)
        {
            await world.CompareAsync(when);
            var found = await world.ReachedAsync("talk-1", line);
            Expect(found == at, $"{when}: the turn ends {found:T} instead of {at:T}.");
        }
        await Stored("early", 30);
        await Stored("late", 20);
        world.NameLines("spaced", "moved", "taken", "last");
        await Is("moved", null, "names of lines that are not there yet");
        foreach (var line in new[] { " spaced ", "moved", "taken", "last" }) await world.LineAsync("early", line);
        await Is("moved", Before(30), "lines that were named before they came");
        await Is("spaced", Before(30), "a line with blanks around its name");
        await world.RunAsync("UPDATE cc_record_uuids SET message_key = 'late' WHERE uuid = 'moved';");
        await Is("moved", Before(20), "a line that belongs to another response now");
        await world.RunAsync("DELETE FROM cc_record_uuids WHERE uuid = 'taken';");
        await Is("taken", null, "a line taken out");
        // What takes the place of the last row leaves no trace, neither as a new row nor as a deleted one.
        await world.RunAsync("INSERT OR REPLACE INTO cc_record_uuids(rowid,uuid,message_key,source_path,first_seen_at)"
            + " SELECT rowid,'another',message_key,source_path,first_seen_at FROM cc_record_uuids WHERE uuid = 'last';");
        await Is("last", null, "another line in the place of the last one");
        await world.StoreAsync(Before(9), "talk-2", "goes", lines: 0);
        await world.CompareAsync("the last response");
        await world.StoreAsync(Before(8), "talk-2", "comes", lines: 0, verb: "INSERT OR REPLACE INTO", row: (long)(await world.ScalarAsync("SELECT MAX(rowid) FROM cc_messages;"))!);
        await world.CompareAsync("another response in its place");
        await world.StoreAsync(Before(7), "talk-2", "next", lines: 0);
        await world.CompareAsync("and one after it");
        await world.StoreAsync(Before(6), "talk-2", "comes", lines: 0, verb: "INSERT OR REPLACE INTO");
        await world.CompareAsync("the one that took the place moves to the end");
        Console.WriteLine("PASS a Claude line that T3 names is found again whatever happens to it");
    }

    public static async Task WriterIsLeftAloneAsync()
    {
        await using var world = await World.CreateAsync(12, keyed: true);
        async Task<long> Entries() => (long)(await world.ScalarAsync("SELECT COUNT(*) FROM cc_ledger_corrections;"))!;
        var start = await Entries();
        var record = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "talk-1", world.Now)
        {
            MessageKey = "streamed", RecordUuid = "line-a", Model = "claude-opus-5-6", InputTokens = 10, OutputTokens = 2
        };
        async Task Write(params ClaudeTranscriptRecord[] records) =>
            await world.Store.ApplyAsync(Path.Combine(world.Folder, "talk-1.jsonl"), "talk-1", "project", false, records, 2, 2, world.Now);
        // A response arrives line by line, each with the same usage.
        await Write(record, record with { RecordUuid = "line-b" }, record with { MessageKey = "next", RecordUuid = "line-c" });
        await Write(record with { RecordUuid = "line-d" });
        await world.CompareAsync("two responses in four lines");
        Expect(await Entries() == start, "Storing a response entered a correction.");
        await Write(record with { RecordUuid = "line-e", OutputTokens = 40 });
        Expect(await Entries() == start + 1, "Completing a response has to enter one correction.");
        await world.CompareAsync("a completed response");
        await world.RunAsync("UPDATE cc_messages SET cost_usd = 3, cwd = 'elsewhere';");
        Expect(await Entries() == start + 1, "A price is not a correction.");
        foreach (var sql in new[] { "DELETE FROM cc_ledger_corrections;", "UPDATE cc_ledger_corrections SET message = 1;" })
        {
            var refused = false;
            try { await world.RunAsync(sql); }
            catch (SqliteException) { refused = true; }
            Expect(refused, "The list of corrections can be changed: " + sql);
        }
        await world.Store.InitializeAsync();
        Expect(await Entries() == start + 1, "Another start is not a correction.");
        Console.WriteLine("PASS storing Claude responses enters nothing but corrections");
    }

    public static async Task UnprovableLedgerIsReadInFullAsync()
    {
        async Task Case(string name, Func<World, Task> change, bool provable = false, Func<World, Task>? seen = null)
        {
            await using var world = await World.CreateAsync(31, keyed: true);
            for (var n = 0; n < 40; n++) await world.StoreAsync(world.Now.AddMinutes(-n));
            world.NameEverything();
            if (seen is not null) await seen(world);
            await world.CompareAsync(name + ", before");
            var before = world.Book.Counts;
            await change(world);
            await world.CompareAsync(name);
            Expect(world.Book.Counts.Followed == before.Followed, name + " was followed.");
            // Once more: with the proof gone every read is a full one.
            await world.RunAsync("UPDATE cc_messages SET output_tokens = output_tokens + 5 WHERE rowid = (SELECT MIN(rowid) FROM cc_messages);");
            await world.CompareAsync(name + ", then a correction");
            Expect(world.Book.Counts.Followed == before.Followed + (provable ? 1 : 0), $"{name}, then a correction: {world.Book.Counts}.");
        }
        await Case("a trigger taken away", world => world.RunAsync(
            "DROP TRIGGER cc_corrections_message_update; UPDATE cc_messages SET output_tokens = 1000 WHERE rowid = 5;"));
        await Case("a trigger that does nothing", world => world.RunAsync(
            "DROP TRIGGER cc_corrections_message_update; CREATE TRIGGER cc_corrections_message_update AFTER UPDATE ON cc_messages BEGIN SELECT 1; END;"
            + " UPDATE cc_messages SET output_tokens = 1000 WHERE rowid = 5;"));
        await Case("a compacted database numbers its rows again", world => world.RunAsync(
            "DELETE FROM cc_messages WHERE rowid < 9; VACUUM;"), provable: true);
        // The copy ends with the same rows. Only the response completed since tells the two apart.
        await Case("an older copy is put back", world => world.PutBackAsync(), provable: true, seen: async world =>
        {
            await world.CopyAsync();
            await world.RunAsync("UPDATE cc_messages SET output_tokens = output_tokens + 900 WHERE rowid = 5;");
        });
        await Case("the list started again", async world =>
        {
            await world.RunAsync("DROP TRIGGER cc_corrections_message_update; UPDATE cc_messages SET output_tokens = 1000 WHERE rowid = 5;"
                + " DROP TABLE cc_ledger_corrections;");
            await world.Store.InitializeAsync();
        }, provable: true);
        await Case("another way of writing a time", world => world.RunAsync(
            "UPDATE cc_messages SET observed_at = replace(observed_at, 'Z', '0000Z') WHERE rowid = 5;"));
        await Case("row numbers far apart", world => world.RunAsync(
            "UPDATE cc_messages SET rowid = 900000000 WHERE rowid = 5;"));
        Console.WriteLine("PASS a Claude ledger that cannot say what changed is read in full");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ts-claude-overview-");
        private readonly RuntimeOperationMetrics _metrics = new();
        private readonly T3CodeAnalyticsService _reference = new([]);
        private readonly bool _keyed;
        private SqliteConnection _peer = null!;
        private SqliteConnection? _copy;
        private OverviewTurn[] _turns = [];
        private int _number;

        public Random Random { get; }
        public DateTimeOffset Now { get; set; } = Start;
        public ClaudeCodeStore Store { get; }
        public ClaudeOverviewBook Book { get; }
        public string Folder => _root.FullName;

        private World(int seed, bool keyed)
        {
            (Random, _keyed) = (new Random(unchecked(seed * 104_729)), keyed);
            Store = new(Path.Combine(Folder, "claude.db"));
            Book = new(Store.DatabasePath);
        }

        public static async Task<World> CreateAsync(int seed, bool keyed)
        {
            var world = new World(seed, keyed);
            await world.Store.InitializeAsync();
            world._reference.AttachClaudeLedger(world.Store, () => new("ready", [], 1, Start, Start, 2, null));
            // Somebody else's connection, without the guards this application sets on its own.
            world._peer = new(new SqliteConnectionStringBuilder { DataSource = world.Store.DatabasePath, Pooling = false }.ToString());
            await world._peer.OpenAsync();
            await world.RunAsync("PRAGMA synchronous = OFF; PRAGMA recursive_triggers = OFF;");
            if (!keyed)
            {
                await world.RunAsync("""
                    DROP TABLE cc_record_uuids;
                    CREATE TABLE cc_record_uuids(uuid TEXT NOT NULL, message_key TEXT NOT NULL, session_id TEXT,
                        source_path TEXT NOT NULL DEFAULT '', first_seen_at TEXT NOT NULL);
                    CREATE INDEX ix_cc_record_uuids_message ON cc_record_uuids(message_key);
                    """);
                await world.Store.InitializeAsync();
            }
            return world;
        }

        public async ValueTask DisposeAsync()
        {
            Book.Dispose();
            _reference.CloseClaudePass();
            await _peer.DisposeAsync();
            _copy?.Dispose();
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Store.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Default, Pooling = true }.ToString());
            SqliteConnection.ClearPool(pool);
            _root.Delete(recursive: true);
        }

        public async Task RunAsync(string sql, params (string Name, object? Value)[] values)
        {
            await using var command = _peer.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        public async Task CopyAsync()
        {
            _copy = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Folder, "copy.db"), Pooling = false }.ToString());
            await _copy.OpenAsync();
            _peer.BackupDatabase(_copy);
        }

        public Task PutBackAsync()
        {
            _copy!.BackupDatabase(_peer);
            return Task.CompletedTask;
        }

        public async Task<object?> ScalarAsync(string sql)
        {
            await using var command = _peer.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync();
        }

        public async Task CompareAsync(string when)
        {
            var kept = await Book.ReadAsync(Now, _turns, _metrics, default);
            var full = await _reference.ReadOverviewClaudeAsync(Now, default);
            var days = kept.Usage.Days();
            var sessions = full.Rows.GroupBy(row => row.Session!).ToDictionary(rows => rows.Key, rows => rows.ToArray());
            Expect(kept.Rows.Length == full.Rows.Length, $"{when}: {kept.Rows.Length} responses instead of {full.Rows.Length}.");
            foreach (var (session, rows) in sessions)
                Expect(days.Of(session).SequenceEqual(rows), $"{when}: conversation {session} differs.");
            // The total of every day is kept apart from its rows.
            Expect(JsonOf(days.Between(null, Now)) == JsonOf(new OverviewUsage(full.Rows, []).Days().Between(null, Now)), $"{when}: the totals differ.");
            Expect(kept.DeepSeek.SequenceEqual(full.DeepSeek.OrderBy(row => row.At).ThenBy(row => row.Session, StringComparer.Ordinal)),
                $"{when}: {kept.DeepSeek.Length} DeepSeek responses instead of {full.DeepSeek.Length}, or different ones.");
            var named = _turns.Where(turn => turn is { Provider: "anthropic", Session: not null, Turn: not null })
                .Select(turn => (turn.Session!, turn.Turn!)).ToHashSet();
            var expected = full.Anchors.Where(anchor => named.Contains(anchor.Key)).ToDictionary(anchor => anchor.Key, anchor => anchor.Value);
            var found = kept.Anchors;
            Expect(found.Count == expected.Count && expected.All(anchor => found.GetValueOrDefault(anchor.Key) == anchor.Value),
                $"{when}: T3 names {expected.Count} responses, {found.Count} were found; {string.Join(", ", expected.Where(anchor =>
                    found.GetValueOrDefault(anchor.Key) != anchor.Value).Take(3))} against {string.Join(", ", found.Where(anchor =>
                    expected.GetValueOrDefault(anchor.Key) != anchor.Value).Take(3))}.");

            static string JsonOf(OverviewTotals totals) => System.Text.Json.JsonSerializer.Serialize((totals.Native.Value(true, []), totals.Estimated.Value(true, [])),
                new System.Text.Json.JsonSerializerOptions { IncludeFields = true });
        }

        /// <summary>The time of the response that this line of T3 leads to.</summary>
        public async Task<DateTimeOffset?> ReachedAsync(string session, string line) =>
            (await Book.ReadAsync(Now, _turns, _metrics, default)).Anchors.GetValueOrDefault((session, line))?.At;

        private string Session() => "talk-" + Random.Next(1, 7);
        private static string Time(DateTimeOffset at) => ClaudeCodeStore.Format(at);

        /// <summary>One response with its lines, as a transcript is stored. Returns its key.</summary>
        public async Task<string> StoreAsync(DateTimeOffset at, string? session = null, string? key = null, int? lines = null, string verb = "INSERT INTO",
            long? row = null)
        {
            // Keys in no particular order: those of one instant decide which response comes first.
            key ??= $"msg_{Random.Next(100_000, 999_999)}_{++_number}";
            await RunAsync($"""
                {verb} cc_messages({(row is null ? "" : "rowid,")}message_key,session_id,observed_at,model,input_tokens,output_tokens,cache_write_5m_tokens,
                    cache_write_1h_tokens,cache_read_tokens,is_sidechain,source_path)
                VALUES({(row is null ? "" : row + ",")}$key,$session,$at,$model,$input,$output,$five,$hour,$read,$side,'transcript');
                """, ("$key", key), ("$session", session ?? Session()), ("$at", Time(at)), ("$model", Models[Random.Next(Models.Length)]),
                ("$input", Random.Next(40)), ("$output", Random.Next(900)), ("$five", Random.Next(200)), ("$hour", Random.Next(300)),
                ("$read", Random.Next(20_000)), ("$side", Random.Next(4) == 0 ? 1 : 0));
            for (var n = lines ?? Random.Next(1, 4); n > 0; n--) await LineAsync(key);
            return key;
        }

        public async Task LineAsync(string key, string? name = null) => await RunAsync(
            "INSERT INTO cc_record_uuids(uuid,message_key,source_path,first_seen_at) VALUES($uuid,$key,'transcript','now');",
            ("$uuid", name ?? "line-" + ++_number), ("$key", key));

        private async Task<string?> AnyAsync(string column, string table) =>
            await ScalarAsync($"SELECT {column} FROM {table} ORDER BY random() LIMIT 1;") as string;

        /// <summary>Something happens to the ledger. Tells what, and whether it must not cost a read of everything.</summary>
        public async Task<(string What, bool Followable)> ChangeAsync()
        {
            var some = await AnyAsync("message_key", "cc_messages") ?? "none";
            var line = await AnyAsync("uuid", "cc_record_uuids") ?? "none";
            var last = (long)(await ScalarAsync("SELECT MAX(rowid) FROM cc_messages;"))!;
            var lastLine = await ScalarAsync("SELECT uuid FROM cc_record_uuids ORDER BY rowid DESC LIMIT 1;") as string;
            switch (Random.Next(35))
            {
                case < 8:
                    for (var n = Random.Next(1, 4); n > 0; n--) await StoreAsync(Now.AddMilliseconds(-Random.Next(0, 4_000)));
                    return ("new responses", true);
                case 8 or 9:
                    await StoreAsync(Now.AddMinutes(-Random.Next(1, 7 * 24 * 60)));
                    return ("a late response", true);
                case 10 or 11:
                    await RunAsync("INSERT INTO cc_messages SELECT $new,session_id,request_id,observed_at,model,input_tokens+3,output_tokens,cache_write_5m_tokens,"
                        + "cache_write_1h_tokens,cache_read_tokens,web_search_requests,is_sidechain,agent_id,project_dir,cwd,git_branch,entrypoint,speed,"
                        + "service_tier,source_path,cost_usd FROM cc_messages WHERE message_key=$key;", ("$new", $"msg_{Random.Next(100_000, 999_999)}_{++_number}"), ("$key", some));
                    return ("another response at the same instant", true);
                case 12 or 13 or 14:
                    await RunAsync("UPDATE cc_messages SET output_tokens=output_tokens+$n WHERE message_key=$key;", ("$n", Random.Next(1, 500)), ("$key", some));
                    return ("a completed response", true);
                case 15:
                    await RunAsync("UPDATE cc_messages SET model=$model, is_sidechain=$side WHERE message_key=$key;",
                        ("$model", Models[Random.Next(Models.Length)]), ("$side", Random.Next(2)), ("$key", some));
                    return ("a corrected model", true);
                case 16:
                    await RunAsync("UPDATE cc_messages SET cost_usd=$cost;", ("$cost", Random.NextDouble()));
                    return ("new prices", true);
                case 17:
                    // Its line can come before a response, and so can the name T3 gives it.
                    await LineAsync("msg_later_" + ++_number, "line-early-" + _number);
                    _early.Enqueue(("msg_later_" + _number, "line-early-" + _number));
                    return ("a line without its response", true);
                case 18 or 19:
                    if (_early.TryDequeue(out var early)) await StoreAsync(Now.AddMilliseconds(-Random.Next(0, 4_000)), key: early.Key, lines: Random.Next(2));
                    return ("the response of an earlier line", true);
                case 20:
                    await StoreAsync(Now.AddSeconds(Random.Next(1, 200)));
                    return ("a response from a clock that is ahead", true);
                case 21:
                    await RunAsync("BEGIN; UPDATE cc_messages SET output_tokens=77; DELETE FROM cc_record_uuids; ROLLBACK;");
                    return ("a rolled back change", true);
                case 22:
                    await LineAsync(some);
                    return ("another line of an old response", true);
                case 23:
                    await RunAsync("INSERT INTO cc_meta(key,value) VALUES('spec.cursor',$n) ON CONFLICT(key) DO UPDATE SET value=excluded.value;", ("$n", ++_number));
                    return ("a quota cursor", true);
                case 24:
                    await RunAsync("UPDATE cc_messages SET session_id=$session, observed_at=$at WHERE message_key=$key;",
                        ("$session", Session()), ("$at", Time(Now.AddMinutes(-Random.Next(0, 3_000)))), ("$key", some));
                    return ("a response moved to another conversation", false);
                case 25:
                    await RunAsync(Random.Next(2) == 0 ? "DELETE FROM cc_messages WHERE message_key=$key;" : "DELETE FROM cc_messages WHERE rowid>=$last;",
                        ("$key", some), ("$last", last - 1));
                    return ("a response taken out", false);
                case 26:
                    await RunAsync(Random.Next(3) switch
                    {
                        0 => "DELETE FROM cc_record_uuids WHERE uuid=$line;",
                        1 => "UPDATE cc_record_uuids SET message_key=$key WHERE uuid=$line;",
                        _ => "UPDATE cc_record_uuids SET uuid=' '||uuid||' ' WHERE uuid=$line AND uuid=trim(uuid);"
                    }, ("$line", line), ("$key", some));
                    return ("a line taken out, moved or renamed", false);
                case 27:
                    // Leaves no trace of the row it takes away.
                    await StoreAsync(Now.AddMinutes(-Random.Next(0, 600)), key: some, lines: 0, verb: "INSERT OR REPLACE INTO");
                    return ("a response replaced under another number", false);
                case 28:
                    await StoreAsync(Now.AddMinutes(-Random.Next(0, 600)), key: Random.Next(2) == 0 ? null : await AnyAsync("message_key",
                        "(SELECT message_key FROM cc_messages ORDER BY rowid DESC LIMIT 1)"), lines: 0, verb: "INSERT OR REPLACE INTO", row: last);
                    return ("the last response replaced in its place", false);
                case 29:
                    await RunAsync("INSERT OR REPLACE INTO cc_record_uuids(rowid,uuid,message_key,source_path,first_seen_at) VALUES($row,$uuid,$key,'transcript','now');",
                        ("$row", Random.Next(3) == 0 ? -++_number : (long)(await ScalarAsync("SELECT MAX(rowid) FROM cc_record_uuids;"))! - Random.Next(3)),
                        ("$uuid", Random.Next(2) == 0 ? line : "line-" + ++_number), ("$key", some));
                    return ("a line put in or replaced in its place", false);
                case 30:
                    await RunAsync($"INSERT {(_keyed ? "OR REPLACE " : "")}INTO cc_record_uuids(uuid,message_key,source_path,first_seen_at) VALUES($uuid,$key,'transcript','now');",
                        ("$uuid", line), ("$key", some));
                    // Without the last line it knew, the book has nothing to go on from.
                    return ("a line that belongs to another response now", !_keyed || line != lastLine);
                case 31:
                    await RunAsync("UPDATE cc_messages SET message_key=message_key||'x' WHERE message_key=$key;", ("$key", some));
                    return ("another key", false);
                case 32:
                    await StoreAsync(Now.AddMinutes(-Random.Next(0, 600)), lines: 0, verb: "INSERT OR REPLACE INTO", row: Random.Next(-20, (int)last));
                    return ("a response put in between or in the place of an older one", false);
                case 33:
                    Now -= TimeSpan.FromMinutes(Random.Next(1, 3_000));
                    return ("going back in time", false);
                default:
                    if (Random.Next(4) != 0) return ("nothing", true);
                    await RunAsync("VACUUM;");
                    return ("a compacted database", false);
            }
        }

        private readonly Queue<(string Key, string Line)> _early = [];

        /// <summary>T3 ends, changes or forgets a few turns. As in the service, all others keep their object.</summary>
        public void TalkInT3()
        {
            var turns = _turns.ToList();
            for (var n = Random.Next(1, 4); n > 0; n--)
            {
                if (turns.Count > 0 && Random.Next(4) == 0)
                {
                    turns.RemoveAt(Random.Next(turns.Count));
                    continue;
                }
                using var command = _peer.CreateCommand();
                command.CommandText = """
                    SELECT trim(l.uuid), m.session_id FROM cc_record_uuids l LEFT JOIN cc_messages m ON m.message_key = l.message_key
                    ORDER BY random() LIMIT 1;
                    """;
                using var reader = command.ExecuteReader();
                if (!reader.Read()) continue;
                // Now and then T3 names a line that comes later, one of another conversation, or none.
                var line = Random.Next(12) switch { 0 => "line-early-" + (_number + Random.Next(1, 60)), 1 => null, _ => reader.GetString(0) };
                var session = reader.IsDBNull(1) || Random.Next(10) == 0 ? Session() : reader.GetString(1);
                var turn = new OverviewTurn(Random.Next(15) == 0 ? "openai" : "anthropic", "claudeAgent", session, line, "turn-" + ++_number, Now, null, 5, true);
                if (turns.Count > 0 && Random.Next(3) == 0) turns[Random.Next(turns.Count)] = turn;
                else turns.Add(turn);
            }
            // A read from the start hands over the same turns as new objects.
            _turns = Random.Next(9) == 0 ? [.. turns.Select(turn => turn with { })] : [.. turns];
        }

        /// <summary>T3 names exactly these lines, all in one conversation.</summary>
        public void NameLines(params string[] lines) =>
            _turns = [.. lines.Select(line => new OverviewTurn("anthropic", "claudeAgent", "talk-1", line, "turn-" + ++_number, Now, null, 5, true))];

        public void NameEverything()
        {
            using var command = _peer.CreateCommand();
            command.CommandText = "SELECT trim(l.uuid), m.session_id FROM cc_record_uuids l JOIN cc_messages m ON m.message_key = l.message_key ORDER BY l.rowid;";
            using var reader = command.ExecuteReader();
            var turns = new List<OverviewTurn>();
            while (reader.Read())
                if (turns.Count < 400) turns.Add(new("anthropic", "claudeAgent", reader.GetString(1), reader.GetString(0), "turn-" + ++_number, Now, null, 5, true));
            _turns = [.. turns];
        }
    }
}
