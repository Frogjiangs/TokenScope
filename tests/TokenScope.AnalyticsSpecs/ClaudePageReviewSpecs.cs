using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// The Claude page from memory against the calculation of r39h itself (<see cref="R39h.ClaudeCodeAnalyticsService"/>), over
/// ledgers that come about the way the application makes them: transcripts with owners, sub-agents, copies and replays,
/// accounts decided in batches, Desktop receipts, instance folders and new prices.
/// </summary>
internal static class ClaudePageReviewSpecs
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] Models =
        ["claude-opus-5-6", "claude-opus-5-6", "claude-opus-5-6-20261101", "claude-sonnet-5-6", "claude-haiku-5-5", "unknown", "deepseek-v4.1-flash", "opencode-go/deepseek-v4.1-flash"];
    private static readonly string[] Zones = ["America/New_York", "Asia/Shanghai", "UTC", "Australia/Lord_Howe"];
    private static readonly string?[] Ranges = ["24h", "48h", "7d", "30d", null];
    private static readonly int[] Hours = [1, 24, 24 * 7, 24 * 50];
    private static readonly int[] Minutes = [5, 60, 7];
    private static readonly DateTimeOffset[] Starts =
        [new(2026, 12, 21, 4, 41, 0, 250, TimeSpan.Zero), new(2026, 11, 1, 5, 12, 0, 1, TimeSpan.Zero), new(2026, 3, 8, 6, 30, 0, TimeSpan.Zero), new(2026, 12, 1, 4, 59, 30, TimeSpan.Zero)];

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Transcript(string path, string root, string session, string? parent, string entry)
    {
        public string FilePath => path;
        public string Root => root;
        public string Session => session;
        public string? Parent => parent;
        public string Entry => entry;
        public List<ClaudeTranscriptRecord> Records { get; } = [];
        public int Read { get; set; }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ts-claude-review-");
        private readonly List<Transcript> _files = [];
        private readonly string[] _roots;
        private readonly string[] _accounts;
        private readonly string[] _desktop;
        private readonly SqliteConnection _peer;
        private IReadOnlyList<ClaudeT3TurnRef>? _turns = [];
        private bool _pending;
        private int _number;

        public Random Random { get; }
        public DateTimeOffset Now { get; set; }
        public ClaudeCodeStore Store { get; }
        public ClaudePageBook Book { get; }
        public ClaudeCodeAnalyticsService Kept { get; }
        public ClaudeCodeAnalyticsService Whole { get; }
        public R39h.ClaudeCodeAnalyticsService Old { get; }

        private World(int seed, int most, int apart, string[] desktop, string profile)
        {
            (Random, Now, _desktop) = (new Random(unchecked(seed * 7_368_787)), Starts[seed % Starts.Length], desktop);
            Store = new(Path.Combine(_root.FullName, "claude.db"));
            Book = new(Store.DatabasePath, most: most, apart: apart);
            _roots = [Path.Combine(_root.FullName, "a", "projects"), Path.Combine(_root.FullName, "b", "projects")];
            ClaudeCodeCollectorStatus Status() => new("watching", [], 1, Starts[0], Starts[0], 1, null) { TranscriptScanPending = _pending };
            Task<IReadOnlyList<ClaudeT3TurnRef>?> Turns(CancellationToken token) => Task.FromResult<IReadOnlyList<ClaudeT3TurnRef>?>(_turns);
            Whole = new(Store, Status, profile, Turns);
            Kept = new(Store, Status, profile, Turns) { Book = Book };
            Old = new(Store, Status, profile, Turns);
            _accounts = [desktop[0][..16], desktop[1][..16], "00000000000000ab"];
            _peer = new(new SqliteConnectionStringBuilder { DataSource = Store.DatabasePath, Pooling = false }.ToString());
        }

        public static async Task<World> CreateAsync(int seed, int most = 5_000, int apart = 4_096)
        {
            // Two logins of Claude Desktop, as its folders name them.
            var profile = Directory.CreateTempSubdirectory("ts-claude-review-desktop-").FullName;
            var random = new Random(seed);
            Guid Next() { var bytes = new byte[16]; random.NextBytes(bytes); return new(bytes); }
            var owners = new[] { Next(), Next() };
            foreach (var owner in owners)
            {
                var place = Directory.CreateDirectory(Path.Combine(profile, "profile", "claude-code-sessions", owner.ToString("D"), Next().ToString("D")));
                await File.WriteAllTextAsync(Path.Combine(place.FullName, "a.json"), JsonSerializer.Serialize(new { cliSessionId = Next().ToString("D") }));
            }
            await File.WriteAllTextAsync(Path.Combine(profile, "profile", "config.json"), JsonSerializer.Serialize(new { lastKnownAccountUuid = owners[0] }));
            var keys = (await ClaudeDesktopAccounts.ReadAsync(profile, default)).Accounts.Order(StringComparer.Ordinal).ToArray();
            Expect(keys.Length == 2, "The made-up Desktop folder was not read.");
            var world = new World(seed, most, apart, keys, profile);
            await world.Store.InitializeAsync();
            await world._peer.OpenAsync();
            await world.RunAsync("PRAGMA synchronous = OFF;");
            return world;
        }

        public async ValueTask DisposeAsync()
        {
            await Book.CloseAsync();
            await _peer.DisposeAsync();
            using (var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Store.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Default, Pooling = true }.ToString()))
                SqliteConnection.ClearPool(pool);
            _root.Delete(recursive: true);
        }

        private SqliteCommand Ask(string sql, (string Name, object? Value)[] values)
        {
            var command = _peer.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return command;
        }

        public async Task RunAsync(string sql, params (string Name, object? Value)[] values)
        {
            await using var command = Ask(sql, values);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> NumberAsync(string sql)
        {
            await using var command = Ask(sql, []);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        private T Any<T>(IReadOnlyList<T> items) => items[Random.Next(items.Count)];
        private bool One(int of) => Random.Next(of) == 0;

        private DateTimeOffset Moment() => Now - (Random.Next(10) switch
        {
            < 5 => TimeSpan.FromSeconds(Random.Next(5 * 3600)),
            < 8 => TimeSpan.FromSeconds(Random.Next(48 * 3600)),
            _ => TimeSpan.FromHours(Random.Next(38 * 24))
        }) - TimeSpan.FromMilliseconds(Random.Next(1000));

        public Transcript Begin()
        {
            var root = Any(_roots);
            var parent = _files.Count > 0 && One(4) ? Any(_files) : null;
            var session = parent?.Session ?? new Guid(Random.Next(), (short)Random.Next(9999), 1, 2, 3, 4, 5, 6, 7, 8, 9).ToString("D");
            var name = parent is null ? session + ".jsonl" : Path.Combine(session, "subagents", $"agent-{++_number}.jsonl");
            var file = new Transcript(Path.Combine(root, "project-" + Random.Next(3), name), root, session, parent?.FilePath, One(3) ? "claude-desktop" : "cli");
            // A resumed conversation begins with what another one said.
            if (parent is null && _files.Count > 0 && One(4)) file.Records.AddRange(Any(_files).Records.Take(6));
            if (!One(3)) file.Records.Add(Owner(file));
            _files.Add(file);
            return file;
        }

        private ClaudeTranscriptRecord Owner(Transcript file) => new(ClaudeTranscriptKind.SessionOwner, file.Session, null)
        {
            OwnerAccount = Any(_accounts), OwnerOrganization = "0011223344556677", OwnerVia = "login"
        };

        private void Say(Transcript file, DateTimeOffset at)
        {
            switch (Random.Next(16))
            {
                case 0:
                    file.Records.Add(new(ClaudeTranscriptKind.Prompt, file.Session, at) { MessageKey = "prompt-" + ++_number });
                    return;
                case 1:
                    file.Records.Add(new(ClaudeTranscriptKind.LimitHit, file.Session, at)
                    {
                        MessageKey = One(2) ? "limit-" + ++_number : null, LimitKind = One(4) ? "weekly" : "five_hour", LimitType = "five_hour",
                        LimitResetsAt = One(6) ? null : at.AddMinutes(Random.Next(1, 299)), Text = "limit"
                    });
                    return;
                case 2:
                    file.Records.Add(new(ClaudeTranscriptKind.Title, file.Session, at) { Text = "title " + ++_number });
                    return;
                case 3:
                    if (One(2)) file.Records.Add(Owner(file));
                    return;
                default:
                    // Streamed: the same response is written with each of its blocks, and its counters are complete with the last.
                    var number = ++_number;
                    var row = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, file.Session, at)
                    {
                        MessageKey = "msg_" + number, RecordUuid = $"line-{number}-1", Model = Any(Models), InputTokens = Random.Next(40), OutputTokens = Random.Next(9),
                        CacheWrite5mTokens = Random.Next(200), CacheWrite1hTokens = Random.Next(300), CacheReadTokens = Random.Next(20_000), IsSidechain = One(9),
                        Cwd = One(8) ? null : @"C:\work\" + Random.Next(3), Entrypoint = file.Entry, Speed = One(12) ? "fast" : null
                    };
                    file.Records.Add(row);
                    for (var n = Random.Next(3); n > 0; n--)
                    {
                        row = row with { RecordUuid = $"line-{number}-{4 - n}", OutputTokens = row.OutputTokens + Random.Next(400), Timestamp = One(2) ? at : at.AddSeconds(1) };
                        file.Records.Add(row);
                    }
                    return;
            }
        }

        private async Task StoreAsync(Transcript file, int? through = null, bool again = false)
        {
            var from = again ? 0 : file.Read;
            var to = Math.Max(from, through ?? file.Records.Count);
            await Store.ApplyAsync(file.FilePath, file.Session, "project", file.Parent is not null, file.Records.GetRange(from, to - from), to, to, Now,
                new ClaudeReadContext(file.Root, file.Parent, from == 0), default);
            file.Read = to;
        }

        public async Task FillAsync(int count)
        {
            for (var n = 0; n < 7; n++) Begin();
            foreach (var at in Enumerable.Range(0, count).Select(_ => Moment()).Order().ToArray()) Say(Any(_files), at);
            foreach (var file in _files) await StoreAsync(file);
            await SettleAsync(100_000);
            Talk();
        }

        private Task SettleAsync(int most, bool folders = true) => Store.RefreshAttributionAsync(new ClaudeAttributionOptions(folders), most, default);

        /// <summary>Something the application does. Returns what.</summary>
        public async Task<string> ChangeAsync()
        {
            _pending = One(15);
            switch (Random.Next(34))
            {
                case < 14:
                {
                    var file = One(5) ? Begin() : Any(_files);
                    for (var n = Random.Next(1, 4); n > 0; n--) Say(file, One(9) ? Moment() : Now.AddMilliseconds(-Random.Next(3_000)));
                    // The last block of a response may only be there at the next look.
                    await StoreAsync(file, One(3) ? file.Records.Count - 1 : null);
                    if (!One(3)) await SettleAsync(Random.Next(1, 40));
                    return "new lines of a transcript";
                }
                case < 18:
                    await StoreAsync(Any(_files), again: true);
                    if (One(2)) await SettleAsync(1_000);
                    return "a transcript read again from the start";
                case < 21:
                    await SettleAsync(One(3) ? 1_000 : Random.Next(1, 12));
                    return "accounts decided";
                case 21:
                    await SettleAsync(One(2) ? 1_000 : 9, folders: One(2));
                    return "another rule for accounts";
                case 22:
                {
                    // The same transcript under another root.
                    var file = Any(_files);
                    var root = _roots[file.Root == _roots[0] ? 1 : 0];
                    var copy = new Transcript(file.FilePath.Replace(file.Root, root), root, file.Session, file.Parent, file.Entry);
                    if (_files.Any(known => known.FilePath == copy.FilePath)) return "nothing";
                    copy.Records.AddRange(file.Records);
                    _files.Add(copy);
                    await StoreAsync(copy);
                    await SettleAsync(1_000);
                    return "a copy of a transcript";
                }
                case < 25:
                    // What the helper of the Desktop accounts writes, on a connection without the settings of this application.
                    await RunAsync("""
                        INSERT OR IGNORE INTO cc_desktop_account_evidence SELECT message_key,$account,'spec','2000','3000' FROM cc_messages
                            WHERE entrypoint='claude-desktop' ORDER BY random() LIMIT $n;
                        INSERT OR IGNORE INTO cc_desktop_message_accounts(message_key,account_key) SELECT e.message_key,e.account_key FROM cc_desktop_account_evidence e
                            WHERE NOT EXISTS (SELECT 1 FROM cc_desktop_message_accounts a WHERE a.message_key=e.message_key);
                        """, ("$account", One(9) ? _desktop[1][..16] + new string('9', 48) : _desktop[Random.Next(2)]), ("$n", Random.Next(1, 6)));
                    if (One(2)) await SettleAsync(1_000);
                    return "a Desktop receipt";
                case 25:
                {
                    var root = Any(_roots);
                    var identity = new ClaudeConfigIdentity(Any(_accounts), null, "max", Now.AddDays(-Random.Next(1, 40)), One(4) ? 2 : 1, null);
                    await Store.SyncInstanceRootsAsync(new[] { new ClaudeInstanceRootObservation(root, Path.GetDirectoryName(root)!, new[] { "claude_1" }, identity) }, default);
                    await SettleAsync(1_000);
                    return "an instance folder with an account";
                }
                case 26:
                    // A new price list at a start.
                    await RunAsync("UPDATE cc_meta SET value='older' WHERE key='pricing_source'; UPDATE cc_messages SET cost_usd=IFNULL(cost_usd,1)*2 WHERE abs(random())%5=0;");
                    if (!One(3)) await Store.InitializeAsync();
                    return "new prices";
                case 27:
                    await Kept.SetBudgetsAsync(Random.Next(9), Random.Next(200), default, One(2) ? null : _desktop[Random.Next(2)]);
                    await Kept.RecordFiveHourCalibrationAsync(Random.Next(100), Now.AddMinutes(-Random.Next(300)), default, One(2) ? null : _desktop[Random.Next(2)]);
                    return "a budget and a reading";
                case 28:
                    await RunAsync(One(4) ? "VACUUM;" : "PRAGMA wal_checkpoint(TRUNCATE);");
                    return "a compacted database";
                case 29:
                    Now += TimeSpan.FromMinutes(Random.Next(1, 3 * 24 * 60));
                    return "hours or days without anything";
                case 30:
                    await Store.InitializeAsync();
                    return "another start";
                case 31:
                    await Book.CloseAsync();
                    return "the ledger let go";
                default:
                    Talk();
                    return "T3";
            }
        }

        public void Talk()
        {
            using var command = Ask("""
                SELECT l.uuid, m.session_id, m.observed_at, m.input_tokens+m.output_tokens+m.cache_write_5m_tokens+m.cache_write_1h_tokens+m.cache_read_tokens
                FROM cc_record_uuids l JOIN cc_messages m ON m.message_key=l.message_key ORDER BY random() LIMIT 40;
                """, []);
            using var reader = command.ExecuteReader();
            var turns = new List<ClaudeT3TurnRef>();
            while (reader.Read())
            {
                long? tokens = Random.Next(6) switch { 0 => null, 1 => Random.Next(9_000), _ => reader.GetInt64(3) };
                // Now and then T3 is ahead of the transcript, or names a line of another conversation.
                turns.Add(new(One(15) ? Any(_files).Session : reader.GetString(1), One(12) ? $"line-{_number + 2}-1" : reader.GetString(0),
                    ClaudeCodeStore.ParseTime(reader.GetString(2)).AddMilliseconds(Random.Next(-40, 700)), tokens) { UsageIsPartial = One(9) });
            }
            _turns = One(20) ? null : turns;
        }

        public async Task CompareAsync(string when)
        {
            var scope = Random.Next(9) switch
            {
                < 3 => null, 3 => "all", 4 => ClaudeDesktopAccounts.Unassigned, 5 => "current", 6 => _desktop[Random.Next(2)], 7 => _accounts[Random.Next(3)], _ => "nobody"
            };
            var (zone, range) = (Any(Zones), Any(Ranges));
            DateTimeOffset? to = One(6) ? Now.AddMinutes(-Random.Next(4 * 24 * 60)) : null;
            await SameAsync($"{when}: overview of {scope ?? "everybody"}, {zone}, {range}, until {to:O} at {Now:O}",
                async () => await Kept.GetOverviewAsync(Now, default, scope, zone, range, to), async () => await Whole.GetOverviewAsync(Now, default, scope, zone, range, to),
                async () => await Old.GetOverviewAsync(Now, default, scope, zone, range, to));
            var most = Random.Next(1, 30);
            await SameAsync($"{when}: conversations of {scope ?? "everybody"} at {Now:O}", async () => await Kept.GetSessionsAsync(most, Now, default, scope),
                async () => await Whole.GetSessionsAsync(most, Now, default, scope), async () => await Old.GetSessionsAsync(most, Now, default, scope));
            var (hours, minutes, window) = (Any(Hours), Any(Minutes), One(3));
            await SameAsync($"{when}: timeline of {scope ?? "everybody"}, {hours} h by {minutes}, window {window} at {Now:O}",
                async () => await Kept.GetTimelineAsync(hours, minutes, window, Now, default, scope), async () => await Whole.GetTimelineAsync(hours, minutes, window, Now, default, scope),
                async () => await Old.GetTimelineAsync(hours, minutes, window, Now, default, scope));
        }

        private static async Task SameAsync(string what, params Func<Task<object>>[] asked)
        {
            var said = new List<string>();
            foreach (var ask in asked)
                try { said.Add(JsonSerializer.Serialize(await ask(), Web)); }
                catch (ArgumentException error) { said.Add(JsonSerializer.Serialize(new { error = error.Message }, Web)); }
            ClaudePageBookSpecs.ExpectSame(what + " (memory, r39h)", said[0], said[^1]);
            ClaudePageBookSpecs.ExpectSame(what + " (all rows, r39h)", said[1], said[^1]);
        }
    }

    public static async Task SameAsTheDailyVersionAsync()
    {
        var (built, followed, unkept, steps) = (0, 0, 0, 0);
        await RandomSeeds.RunAsync("Claude page against r39h", 4, async seed =>
        {
            var small = seed % 3 != 0;
            await using var world = await World.CreateAsync(seed, small ? 30 + seed % 40 : 5_000, small ? 5 + seed % 60 : 4_096);
            await world.FillAsync(world.Random.Next(60, 260));
            await world.CompareAsync($"seed {seed}, first read");
            for (var step = 1; step <= 100; step++)
            {
                var what = await world.ChangeAsync();
                if (world.Random.Next(4) == 0) world.Talk();
                world.Now += TimeSpan.FromTicks(world.Random.NextInt64(1, TimeSpan.TicksPerSecond * 90));
                await world.CompareAsync($"seed {seed}, step {step}, after {what}");
                Interlocked.Increment(ref steps);
            }
            Interlocked.Add(ref built, world.Book.Counts.Built);
            Interlocked.Add(ref followed, world.Book.Counts.Followed);
            Interlocked.Add(ref unkept, world.Book.Counts.Unkept);
        });
        Expect(unkept == 0, $"What the application itself stores could not be kept {unkept} times.");
        Console.WriteLine($"PASS the Claude page equals the one of r39h ({steps} steps, {followed} followed, {built} read in full)");
    }

    /// <summary>The page is open before the first response is stored, as after an installation.</summary>
    public static async Task FromNothingAsync()
    {
        var (built, followed) = (0, 0);
        for (var seed = 1; seed <= 6; seed++)
        {
            await using var world = await World.CreateAsync(seed, apart: 3 * seed);
            for (var n = 0; n < 3; n++) await world.CompareAsync($"seed {seed}, nothing there");
            world.Begin();
            for (var step = 1; step <= 40; step++)
            {
                var what = await world.ChangeAsync();
                world.Now += TimeSpan.FromSeconds(world.Random.Next(1, 200));
                await world.CompareAsync($"from nothing, seed {seed}, step {step}, after {what}");
            }
            Expect(world.Book.Counts.Unkept == 0, $"Seed {seed}: not kept {world.Book.Counts.Unkept} times.");
            (built, followed) = (built + world.Book.Counts.Built, followed + world.Book.Counts.Followed);
        }
        Console.WriteLine($"PASS a ledger that begins with nothing equals the one of r39h (240 steps, {followed} followed, {built} read in full)");
    }

    /// <summary>Four pages ask while the collector stores and somebody closes the ledger. Every answer is of one moment.</summary>
    public static async Task WhileItIsWrittenAsync()
    {
        await using var world = await World.CreateAsync(3, apart: 300);
        await world.FillAsync(2_500);
        using var over = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var (answers, whole) = (0, 0);
        async Task WriteAsync()
        {
            while (!over.IsCancellationRequested)
            {
                world.Now += TimeSpan.FromMilliseconds(400);
                await world.ChangeAsync();
            }
        }
        async Task AskAsync(int number)
        {
            long last = 0;
            while (!over.IsCancellationRequested)
            {
                var (now, before) = (world.Now, world.Book.Counts.Unkept);
                if (number == 3)
                {
                    var list = await world.Kept.GetSessionsAsync(500, now);
                    var line = await world.Kept.GetTimelineAsync(24 * 30, 60, false, now);
                    Expect(list.Sessions.All(row => row.Totals.TotalTokens == row.Totals.InputTokens + row.Totals.OutputTokens + row.Totals.CacheWriteTokens + row.Totals.CacheReadTokens)
                        && line.Series.All(series => series.TotalTokens == series.Points.Sum(point => point.TotalTokens)), "A list or a chart does not add up.");
                    Interlocked.Increment(ref answers);
                    continue;
                }
                var page = await world.Kept.GetOverviewAsync(now, tz: "UTC", range: "7d");
                Interlocked.Increment(ref answers);
                if (world.Book.Counts.Unkept != before) continue;
                Interlocked.Increment(ref whole);
                var all = page.Periods.Single(period => period.Key == "lifetime").Totals;
                var shared = page.Attribution!.Totals;
                Expect(all.Messages == shared.Sum(row => row.Messages) && all.TotalTokens == shared.Sum(row => row.TotalTokens),
                    $"The accounts have {shared.Sum(row => row.TotalTokens)} of {all.TotalTokens} tokens.");
                Expect(page.Models.Sum(row => row.Totals.TotalTokens) == page.AccountModels.Sum(row => row.Totals.TotalTokens), "The models and the accounts do not have the same.");
                Expect(all.TotalTokens >= last, $"The whole went back from {last} to {all.TotalTokens} tokens.");
                last = all.TotalTokens;
            }
        }
        await Task.WhenAll(new[] { Task.Run(WriteAsync) }.Concat(Enumerable.Range(0, 4).Select(number => Task.Run(() => AskAsync(number)))));
        Expect(whole > 10, $"Only {whole} of {answers} answers came from memory.");
        for (var n = 0; n < 6; n++) await world.CompareAsync("after the writer has stopped");
        Console.WriteLine($"PASS answers while it is written are of one moment ({answers} answers, {whole} checked, {world.Book.Counts})");
    }

    /// <summary>Where the ledger in memory cannot follow, everything is read, once, and the page shows what r39h shows.</summary>
    public static async Task WhereItCannotFollowAsync()
    {
        await using var world = await World.CreateAsync(4, apart: 40);
        await world.FillAsync(400);
        async Task<(int Built, int Unkept)> Cost(string what, Func<Task> change)
        {
            for (var n = 0; n < 2; n++) await world.CompareAsync(what + ", before");
            var before = world.Book.Counts;
            await change();
            for (var n = 0; n < 3; n++) await world.CompareAsync(what);
            var after = world.Book.Counts;
            Console.WriteLine($"  {what}: read in full {after.Built - before.Built} times, answered from all rows {after.Unkept - before.Unkept} times");
            return (after.Built - before.Built, after.Unkept - before.Unkept);
        }
        Expect(await Cost("a response completed long after it was added up",
            () => world.RunAsync("UPDATE cc_messages SET output_tokens=output_tokens+700, cost_usd=9 WHERE rowid=3;")) == (1, 0), "1");
        Expect(await Cost("only the price of a response",
            () => world.RunAsync("UPDATE cc_messages SET cost_usd=IFNULL(cost_usd,0)+3 WHERE rowid=(SELECT MAX(rowid) FROM cc_messages);")) == (1, 0), "2");
        Expect(await Cost("an account nobody decided",
            () => world.RunAsync("UPDATE cc_message_attribution SET account=IIF(account='00000000000000ab',NULL,'00000000000000ab') WHERE rowid%3=0;")) == (1, 0), "3");
        Expect(await Cost("an account table that is filled anew", () => world.RunAsync("""
            BEGIN; CREATE TEMP TABLE spare AS SELECT * FROM cc_message_attribution; DELETE FROM cc_message_attribution;
            INSERT INTO cc_message_attribution SELECT * FROM temp.spare ORDER BY random(); DROP TABLE temp.spare; COMMIT;
            """)) == (1, 0), "4");
        // A table only the ledger in memory needs for this question cannot be read for a while: its place in the file is wrong.
        var place = await world.NumberAsync("SELECT rootpage FROM sqlite_schema WHERE name='cc_owner_segments';");
        var version = await world.NumberAsync("PRAGMA schema_version;");
        var counts = world.Book.Counts;
        await world.RunAsync($"PRAGMA writable_schema=ON; UPDATE sqlite_schema SET rootpage=99999999 WHERE name='cc_owner_segments'; PRAGMA schema_version={version + 1}; PRAGMA writable_schema=OFF;");
        var (failed, wrong) = (0, 0);
        for (var n = 0; n < 4; n++)
            try
            {
                var kept = JsonSerializer.Serialize(await world.Kept.GetOverviewAsync(world.Now, tz: "UTC", range: "7d"), Web);
                if (kept != JsonSerializer.Serialize(await world.Old.GetOverviewAsync(world.Now, tz: "UTC", range: "7d"), Web)) wrong++;
            }
            catch (SqliteException) { failed++; }
        var during = world.Book.Counts;
        await world.RunAsync($"PRAGMA writable_schema=ON; UPDATE sqlite_schema SET rootpage={place} WHERE name='cc_owner_segments'; PRAGMA schema_version={version + 2}; PRAGMA writable_schema=OFF;");
        for (var n = 0; n < 4; n++) await world.CompareAsync("after a read has failed");
        Console.WriteLine($"  a table that cannot be read: of 4 pages {failed} failed and {wrong} were wrong; {counts}, then {during}, afterwards {world.Book.Counts}");
        Expect(wrong == 0 && world.Book.Counts.Unkept == during.Unkept && world.Book.Counts.Built == during.Built + 1, "5");
        Expect((await Cost("another way of writing a time",
            () => world.RunAsync("UPDATE cc_messages SET observed_at=replace(observed_at,'Z','0000Z') WHERE rowid=5;"))).Unkept > 0, "6");
        Console.WriteLine("PASS where the Claude page cannot follow it shows what r39h shows");
    }

    /// <summary>As many rows as the ledger of two months has, in about the same proportions.</summary>
    private static string Made(int count) => $"""
        BEGIN;
        CREATE TEMP TABLE made AS
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<{count})
        SELECT i, 'session-'||(i/70+abs(random())%8) AS session, 1797876000-(abs(random())%7200000)/1000.0
            -CASE WHEN abs(random())%200=0 THEN abs(random())%6912000 WHEN i<={count}/6 THEN 3110400+({count}/6-i)*3801600/({count}/6)
                ELSE ({count}-i)*3110400/({count}-{count}/6) END AS at
        FROM n;
        INSERT INTO cc_messages(message_key,session_id,observed_at,model,input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,
            cache_read_tokens,is_sidechain,project_dir,cwd,entrypoint,source_path,cost_usd)
        SELECT 'msg_'||i, session, strftime('%Y-%m-%dT%H:%M:%fZ',at,'unixepoch'), CASE WHEN i%50=0 THEN 'deepseek-v4.1-flash'
            WHEN i%7=0 THEN 'claude-sonnet-5-6' WHEN i%11=0 THEN 'claude-haiku-5-5' ELSE 'claude-opus-5-6' END,
            abs(random())%60, abs(random())%3000, abs(random())%900, abs(random())%9000, abs(random())%150000, i%9=0,
            'project-'||(i/900), '/work/'||(i/900), 'cli', 'file-'||session, (abs(random())%1000000)/900000.0
        FROM made ORDER BY i;
        INSERT INTO cc_attribution_decisions(message_key,account,evidence,rules,decided_at)
        SELECT 'msg_'||i, NULL, 'none', 'rules=3', strftime('%Y-%m-%dT%H:%M:%fZ',1797000000+i/200,'unixepoch') FROM made WHERE i%7=3 ORDER BY i;
        INSERT INTO cc_attribution_decisions(message_key,account,evidence,rules,decided_at)
        SELECT 'msg_'||i, CASE WHEN owner<3 THEN printf('%016x',171+owner) END,
            CASE WHEN owner<2 THEN 'session-owner' WHEN owner=2 THEN 'desktop' WHEN owner=3 THEN 'none' ELSE 'conflict' END,
            'rules=3', strftime('%Y-%m-%dT%H:%M:%fZ',1797100000+i/200,'unixepoch')
        FROM (SELECT i, (substr(session,9)*7)%5 AS owner FROM made) ORDER BY i;
        INSERT INTO cc_message_attribution(message_key,account,evidence,decision_id,rules,updated_at)
        SELECT message_key,account,evidence,decision_id,rules,decided_at FROM cc_attribution_decisions
        WHERE decision_id>(SELECT COUNT(*) FROM made WHERE i%7=3) ORDER BY decision_id;
        INSERT INTO cc_record_uuids(uuid,message_key,session_id,source_path,first_seen_at)
        SELECT 'line-'||i||'-'||k, 'msg_'||i, session, 'file', '2026-12-21T18:00:00.000Z'
        FROM made, (SELECT 1 AS k UNION ALL SELECT 2 UNION ALL SELECT 3) WHERE k<=2 OR i%4=0 ORDER BY i,k;
        INSERT INTO cc_owner_segments(path,seq,root_path,session_id,owner_account,starts_at,recorded_at)
        SELECT 'path-'||i, 0, 'root', 'session-'||(i%3000), printf('%016x',171+((i%3000)*7)%5%3), '2026-11-01T00:00:00.000Z', '2026-11-01T00:00:00.000Z'
        FROM made WHERE i<={count}*29/100;
        INSERT INTO cc_desktop_account_evidence SELECT 'msg_'||i, printf('%064x',171+i%2), 'spec', '2000', '3000' FROM made WHERE i%7=1;
        INSERT INTO cc_desktop_message_accounts(message_key,account_key) SELECT message_key, account_key FROM cc_desktop_account_evidence;
        DROP TABLE temp.made;
        COMMIT;
        """;

    /// <summary>
    /// TS_REVIEW_DB names a private copy of a real ledger, or TS_REVIEW_MADE the size of one to make up. Its newest rows are
    /// taken out and come back in parts.
    /// </summary>
    public static async Task RealLedgerAsync()
    {
        var made = int.TryParse(Environment.GetEnvironmentVariable("TS_REVIEW_MADE"), out var count) ? Directory.CreateTempSubdirectory("ts-claude-made-") : null;
        var path = made is null ? Environment.GetEnvironmentVariable("TS_REVIEW_DB") : Path.Combine(made.FullName, "claude.db");
        if (path is not { Length: > 0 })
        {
            Console.WriteLine("PASS no real ledger was given");
            return;
        }
        var store = new ClaudeCodeStore(path);
        await store.InitializeAsync();
        await using var peer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await peer.OpenAsync();
        async Task Run(string sql)
        {
            await using var command = peer.CreateCommand();
            (command.CommandText, command.CommandTimeout) = (sql, 300);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> One(string sql)
        {
            await using var command = peer.CreateCommand();
            (command.CommandText, command.CommandTimeout) = (sql, 300);
            return await command.ExecuteScalarAsync();
        }
        await Run("PRAGMA synchronous=OFF; PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=OFF; PRAGMA recursive_triggers=OFF;");
        if (made is not null) await Run(Made(count));
        var turns = new List<ClaudeT3TurnRef>();
        await using (var command = peer.CreateCommand())
        {
            command.CommandText = """
                SELECT l.uuid, m.session_id, m.observed_at, m.input_tokens+m.output_tokens+m.cache_write_5m_tokens+m.cache_write_1h_tokens+m.cache_read_tokens
                FROM cc_record_uuids l JOIN cc_messages m ON m.message_key=l.message_key WHERE l.rowid%40=0 ORDER BY l.rowid DESC LIMIT 3000;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) turns.Add(new(reader.GetString(1), reader.GetString(0), ClaudeCodeStore.ParseTime(reader.GetString(2)), reader.GetInt64(3)));
        }
        Task<IReadOnlyList<ClaudeT3TurnRef>?> Turns(CancellationToken token) => Task.FromResult<IReadOnlyList<ClaudeT3TurnRef>?>(turns);
        ClaudeCodeCollectorStatus Status() => new("watching", [], 1, Starts[0], Starts[0], 1, null);
        var nowhere = Path.Combine(Path.GetTempPath(), "ts-no-desktop");
        var book = new ClaudePageBook(path);
        var kept = new ClaudeCodeAnalyticsService(store, Status, nowhere, Turns) { Book = book };
        var old = new R39h.ClaudeCodeAnalyticsService(store, Status, nowhere, Turns);
        var end = ClaudeCodeStore.ParseTime((string)(await One("SELECT MAX(observed_at) FROM cc_messages;"))!).AddSeconds(2);
        Console.WriteLine($"  {await One("SELECT COUNT(*) FROM cc_messages;")} responses, {await One($"SELECT COUNT(*) FROM cc_messages WHERE observed_at>='{ClaudeCodeStore.Format(end.AddDays(-36))}';")} of the last 36 days, {turns.Count} turns of T3");
        // The last rows of each table move into a place of their own.
        const int parts = 6;
        var tables = new[] { "cc_messages", "cc_message_attribution", "cc_attribution_decisions", "cc_record_uuids" };
        await Run("DROP TRIGGER IF EXISTS cc_attribution_decisions_append_only_delete;");
        foreach (var table in tables)
        {
            var cut = await One($"SELECT rowid FROM {table} ORDER BY rowid DESC LIMIT 1 OFFSET {(table == "cc_record_uuids" ? 9_000 : 3_000)};");
            await Run($"CREATE TEMP TABLE held_{table} AS SELECT rowid AS place, ntile({parts}) OVER (ORDER BY rowid) AS part, * FROM {table} WHERE rowid>{cut}; DELETE FROM {table} WHERE rowid>{cut};");
        }
        async Task Same(string when, bool timed)
        {
            var account = await One("SELECT account FROM cc_message_attribution WHERE account IS NOT NULL GROUP BY account ORDER BY COUNT(*) DESC LIMIT 1;") as string;
            foreach (var (scope, name) in new[] { (null, "everybody"), (account, "one account"), ("unassigned", "unassigned") })
            {
                var clock = Stopwatch.StartNew();
                var one = await kept.GetOverviewAsync(end, default, scope, "America/New_York", "7d");
                var fast = clock.Elapsed.TotalMilliseconds;
                clock.Restart();
                var two = await old.GetOverviewAsync(end, default, scope, "America/New_York", "7d");
                if (timed) Console.WriteLine($"  {when}, {name}: {fast:N0} ms from memory, {clock.Elapsed.TotalMilliseconds:N0} ms as r39h");
                ClaudePageBookSpecs.ExpectSame(when + ", " + name, JsonSerializer.Serialize(one, Web), JsonSerializer.Serialize(two, Web));
            }
            ClaudePageBookSpecs.ExpectSame(when + ", conversations", JsonSerializer.Serialize(await kept.GetSessionsAsync(100, end), Web), JsonSerializer.Serialize(await old.GetSessionsAsync(100, end), Web));
            ClaudePageBookSpecs.ExpectSame(when + ", chart", JsonSerializer.Serialize(await kept.GetTimelineAsync(168, 60, false, end), Web), JsonSerializer.Serialize(await old.GetTimelineAsync(168, 60, false, end), Web));
        }
        var (memory, start) = (GC.GetTotalMemory(true), Stopwatch.StartNew());
        (await book.OpenAsync(end, null, default))?.Dispose();
        Console.WriteLine($"  first read {start.ElapsedMilliseconds} ms, {(GC.GetTotalMemory(true) - memory) / 1048576} MB kept");
        await Same("without the newest", timed: true);
        for (var part = 1; part <= parts; part++)
        {
            foreach (var table in tables)
            {
                var columns = (string)(await One($"SELECT group_concat('\"'||name||'\"') FROM pragma_table_info('{table}');"))!;
                var number = table == "cc_attribution_decisions" ? "" : "rowid,";
                await Run($"INSERT INTO {table}({number}{columns}) SELECT {(number == "" ? "" : "place,")}{columns} FROM temp.held_{table} WHERE part={part} ORDER BY place;");
            }
            await Same($"part {part} of {parts}", timed: part == parts);
        }
        var time = new List<double>();
        for (var n = 0; n < 15; n++)
        {
            var clock = Stopwatch.StartNew();
            await kept.GetOverviewAsync(end, default, null, "America/New_York", "7d");
            time.Add(clock.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine($"  {book.Counts}; 15 times once more: median {time.Order().ElementAt(7):N0} ms, longest {time.Max():N0} ms");
        await book.CloseAsync();
        await peer.CloseAsync();
        SqliteConnection.ClearAllPools();
        made?.Delete(recursive: true);
        Console.WriteLine($"PASS a {(made is null ? "real" : "made-up")} ledger that grows gives what r39h gives");
    }
}
