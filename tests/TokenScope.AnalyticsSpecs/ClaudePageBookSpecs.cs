using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// The Claude page adds up a ledger that is kept in memory. Whatever happens to the stored one in between, every field
/// of every answer must be the one that reading all rows gives at the same moment.
/// </summary>
internal static class ClaudePageBookSpecs
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] Models =
        ["claude-opus-5-6", "claude-opus-5-6", "claude-opus-5-6-20261101", "claude-sonnet-5-6", "claude-haiku-5-5", "claude-fable-5-2",
            "unknown", "some-model", "deepseek-v4.1-flash:1214", "opencode-go/deepseek-v4.1-flash"];
    // In the order of their bytes the last one stands between the others; in that of .NET it does not.
    private static readonly string?[] Folders = [@"C:\work\one", @"C:\work\two", @"C:\work\Two", "C:\\work\\\u00e9", "C:\\work\\\U0001F600", "C:\\work\\\uFF21", null];
    private static readonly string[] Zones = ["America/New_York", "Asia/Shanghai", "UTC", "Europe/Berlin", "Australia/Lord_Howe", ""];
    private static readonly string?[] Ranges = ["24h", "48h", "7d", "30d", null];
    // Shortly before midnight in one zone or another, and around the hours that are set forward or back.
    private static readonly DateTimeOffset[] Starts =
        [new(2026, 12, 20, 23, 41, 0, 250, TimeSpan.Zero), new(2026, 11, 1, 5, 12, 0, 1, TimeSpan.Zero), new(2026, 3, 8, 6, 30, 0, TimeSpan.Zero),
            new(2026, 10, 25, 0, 20, 0, 999, TimeSpan.Zero), new(2027, 1, 1, 4, 50, 0, TimeSpan.Zero), new(2026, 4, 4, 14, 40, 0, TimeSpan.Zero)];

    public static async Task RandomHistoriesAsync()
    {
        var (built, followed, unkept, steps) = (0, 0, 0, 0);
        await RandomSeeds.RunAsync("Claude page ledger", 6, async seed =>
        {
            await using var world = await World.CreateAsync(seed);
            await world.FillAsync(world.Random.Next(80, 320));
            await world.CompareAsync($"seed {seed}, first read");
            for (var step = 1; step <= 150; step++)
            {
                var (before, held) = (world.Book.Counts, world.Held);
                var (what, followable) = await world.ChangeAsync();
                if (world.Random.Next(3) == 0) world.TalkInT3();
                if (world.Random.Next(4) != 0) world.Now += TimeSpan.FromTicks(world.Random.NextInt64(1, TimeSpan.TicksPerSecond * 90));
                await world.CompareAsync($"seed {seed}, step {step}, after {what}");
                if (followable && held && world.Book.Counts.Built != before.Built)
                    throw new InvalidOperationException($"seed {seed}, step {step}: {what} read the whole ledger.");
                Interlocked.Increment(ref steps);
            }
            Interlocked.Add(ref built, world.Book.Counts.Built);
            Interlocked.Add(ref followed, world.Book.Counts.Followed);
            Interlocked.Add(ref unkept, world.Book.Counts.Unkept);
        });
        Expect(followed > steps / 2 && built > steps / 10 && unkept > 0 && unkept < steps / 10,
            $"Of {steps} steps {followed} were followed, {built} read everything and {unkept} could not be kept.");
        Console.WriteLine($"PASS the Claude page from memory equals one from all rows ({followed} followed, {built} read in full, {unkept} not kept)");
    }

    // Conversations as long as real ones: most responses belong to one of more than a thousand.
    public static async Task OneResponseCostsOneResponseAsync()
    {
        await using var world = await World.CreateAsync(11, most: 5_000, apart: 4_096);
        await world.RunAsync("BEGIN;");
        for (var n = 0; n < 12_000; n++)
            await world.StoreAsync(world.Now.AddSeconds(-200 * (12_000 - n)), n < 7_273 ? world.Sessions[0] : world.Sessions[1 + n % 3]);
        await world.RunAsync("COMMIT;");
        world.NameEverything();
        await world.CompareAsync("a long ledger");
        // The last row of each table that is followed, and the response of the last account, are looked at again
        // whenever the database has moved at all.
        const int last = 8;
        async Task Costs(string what, int most, bool again = false)
        {
            var before = world.Book.Counts;
            await world.CompareAsync(what);
            var read = world.Book.Counts.Rows - before.Rows;
            Expect(again == (world.Book.Counts.Built != before.Built) && (again || read <= most),
                $"{what}: {read} rows were read, {world.Book.Counts.Built - before.Built} times all of them.");
        }
        await Costs("nothing new", 0);
        await world.RunAsync("INSERT INTO cc_meta(key,value) VALUES('spec.cursor','1');");
        await Costs("something else in the database", last);
        await world.StoreAsync(world.Now.AddMilliseconds(-1), world.Sessions[0], lines: 2, settled: true);
        await Costs("one response with two lines and its account", last + 5);
        await world.StoreAsync(world.Now.AddDays(-20), world.Sessions[0], lines: 1, settled: false);
        await Costs("a late response", last + 2);
        await world.RunAsync("UPDATE cc_messages SET output_tokens = output_tokens + 9, cost_usd = cost_usd + 0.1 WHERE rowid = 11000;");
        await Costs("a completed response", last + 2);
        await world.SettleAsync((string)(await world.ScalarAsync("SELECT message_key FROM cc_messages WHERE rowid = 9000;"))!);
        await Costs("another account for a response", last + 3);
        world.Now -= TimeSpan.FromHours(23);
        await Costs("a clock that is set back", 0);
        world.Now += TimeSpan.FromHours(23);
        await world.RunAsync("UPDATE cc_messages SET output_tokens = output_tokens + 9 WHERE rowid = 40;");
        await Costs("a response completed long after it was added up", 0, again: true);
        await world.RunAsync("UPDATE cc_messages SET cost_usd = 1.5 WHERE rowid = 12000;");
        await Costs("another price", 0, again: true);
        Console.WriteLine("PASS one new response costs the Claude page one response, however long its conversation");
    }

    public static async Task WriterIsLeftAloneAsync()
    {
        // The same transcripts stored twice, once without the guards: the log must not get one page longer.
        async Task<(long Pages, string Epoch, int Built)> StoredAsync(bool guarded)
        {
            await using var world = await World.CreateAsync(12);
            if (!guarded)
                foreach (var name in await world.ListAsync("SELECT name FROM sqlite_schema WHERE type='trigger' AND name GLOB 'cc_page_*';"))
                    await world.RunAsync($"DROP TRIGGER {name};");
            async Task<string> Epoch() => (string)(await world.ScalarAsync("SELECT value FROM cc_meta WHERE key='page.ledger_epoch';"))!;
            var epoch = await Epoch();
            await world.ScalarAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            await world.CompareAsync("before anything is stored");
            for (var round = 0; round < 12; round++)
            {
                var session = world.Sessions[round % 3];
                var records = new List<ClaudeTranscriptRecord>();
                if (round < 3) records.Add(new(ClaudeTranscriptKind.SessionOwner, session, null) { OwnerAccount = world.Accounts[round % 2], OwnerOrganization = "0011223344556677" });
                for (var n = 0; n < 5; n++)
                {
                    var record = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, session, world.Now.AddSeconds(20 * round + n))
                    {
                        MessageKey = $"streamed-{round}-{n}", RecordUuid = $"line-{round}-{n}-a", Model = Models[n], InputTokens = 10 + n, OutputTokens = 2
                    };
                    records.Add(record);
                    records.Add(record with { RecordUuid = $"line-{round}-{n}-b", OutputTokens = n == 4 ? 2 : 90 });
                    // The last response of a round is completed by the next one.
                    if (n == 0 && round > 2)
                        records.Add(record with { MessageKey = $"streamed-{round - 3}-4", RecordUuid = $"line-{round}-late", Model = Models[4], InputTokens = 14, OutputTokens = 90, Timestamp = world.Now.AddSeconds(20 * (round - 3) + 4) });
                }
                await world.Store.ApplyAsync(Path.Combine(world.Folder, session + ".jsonl"), session, "project", false, records, round + 1, round + 1, world.Now);
                await world.Store.RefreshAttributionAsync(new ClaudeAttributionOptions(true), 1_000, default);
                await world.CompareAsync($"round {round}");
            }
            var pages = await world.LogPagesAsync();
            if (guarded) await world.Store.InitializeAsync();
            Expect(await Epoch() == epoch, "Storing transcripts, or another start, changed the epoch.");
            return (pages, epoch, world.Book.Counts.Built);
        }
        var (guarded, bare) = (await StoredAsync(true), await StoredAsync(false));
        Expect(guarded.Built == 1, $"The ledger was read {guarded.Built} times while transcripts were stored.");
        Expect(guarded.Pages == bare.Pages && guarded.Pages > 20, $"{guarded.Pages} pages were written instead of {bare.Pages}.");
        Console.WriteLine($"PASS the guards of the Claude page add no page to what the collector writes ({guarded.Pages})");
    }

    public static async Task UnprovableLedgerIsReadInFullAsync()
    {
        // What happens, and whether the ledger is kept again afterwards.
        async Task Case(string name, Func<World, Task> change, bool kept, Func<World, Task>? seen = null)
        {
            await using var world = await World.CreateAsync(31, most: 5_000, apart: 4_096);
            await world.FillAsync(60);
            world.NameEverything();
            if (seen is not null) await seen(world);
            await world.CompareAsync(name + ", before");
            var before = world.Book.Counts;
            await change(world);
            await world.CompareAsync(name);
            var after = world.Book.Counts;
            Expect(kept ? after.Built == before.Built + 1 && after.Unkept == before.Unkept : after.Unkept > before.Unkept, $"{name}: {before}, then {after}.");
            await world.RunAsync("UPDATE cc_messages SET output_tokens = output_tokens + 5 WHERE rowid = (SELECT MIN(rowid) FROM cc_messages);");
            await world.CompareAsync(name + ", then a correction");
            Expect(kept ? world.Book.Counts.Built == after.Built : world.Book.Counts.Built <= after.Built + 1 && world.Book.Counts.Unkept > after.Unkept,
                $"{name}, then a correction: {after}, then {world.Book.Counts}.");
        }
        foreach (var name in new[] { "cc_page_cost", "cc_page_account_update", "cc_page_owner_delete", "cc_corrections_message_update" })
            await Case($"without {name}", world => world.RunAsync($"DROP TRIGGER {name}; UPDATE cc_messages SET cost_usd = 7 WHERE rowid = 5;"), kept: false);
        await Case("a guard that does nothing", world => world.RunAsync(
            "DROP TRIGGER cc_page_cost; CREATE TRIGGER cc_page_cost AFTER UPDATE ON cc_messages BEGIN SELECT 1; END; UPDATE cc_messages SET cost_usd = 7 WHERE rowid = 5;"), kept: false);
        await Case("no epoch", world => world.RunAsync("DELETE FROM cc_meta WHERE key = 'page.ledger_epoch'; UPDATE cc_messages SET cost_usd = 7 WHERE rowid = 5;"), kept: false);
        await Case("the guards set up again", async world =>
        {
            await world.RunAsync("DROP TRIGGER cc_page_cost; UPDATE cc_messages SET cost_usd = 7 WHERE rowid = 5;");
            await world.Store.InitializeAsync();
        }, kept: true);
        await Case("a compacted database numbers its rows again", world => world.RunAsync("DELETE FROM cc_messages WHERE rowid < 9; VACUUM;"), kept: true);
        // The copy ends with the same rows. Only what happened since tells the two apart.
        foreach (var since in new[] { "UPDATE cc_messages SET output_tokens = output_tokens + 900 WHERE rowid = 5;",
                     "UPDATE cc_messages SET cost_usd = 41 WHERE rowid = 5;", "UPDATE cc_owner_segments SET owner_account = 'ffffffffffffffff';" })
            await Case("an older copy is put back after " + since, world => world.PutBackAsync(), kept: true, seen: async world =>
            {
                await world.CopyAsync();
                await world.RunAsync(since);
            });
        await Case("another way of writing a time", world => world.RunAsync(
            "UPDATE cc_messages SET observed_at = replace(observed_at, 'Z', '0000Z') WHERE rowid = 5;"), kept: false);
        await Case("row numbers far apart", world => world.RunAsync("UPDATE cc_messages SET rowid = 900000000 WHERE rowid = 5;"), kept: false);
        await Case("row numbers beyond a small number", world => world.RunAsync("UPDATE cc_messages SET rowid = rowid + 3000000000;"), kept: false);
        await Case("more kinds of evidence than a small number holds", async world =>
        {
            for (var n = 0; n < 260; n++) await world.StoreAsync(world.Now.AddMinutes(-n - 1), lines: 0, settled: true);
            await world.RunAsync("UPDATE cc_message_attribution SET evidence = 'kind ' || rowid;");
        }, kept: false);
        await Case("more tokens than a small number holds", world => world.RunAsync("UPDATE cc_messages SET cache_read_tokens = 3000000000 WHERE rowid = 5;"), kept: false);
        await Case("a name behind a tab", world => world.RunAsync("UPDATE cc_messages SET model = char(9) || 'deepseek-v4' WHERE rowid = 5;"), kept: false);
        Console.WriteLine("PASS a Claude ledger that cannot say what changed is read in full for the page");
    }

    internal static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Two answers as JSON. Says which fields are not the same.</summary>
    internal static void ExpectSame(string what, string kept, string whole)
    {
        if (kept == whole) return;
        var found = new List<string>();
        using var one = JsonDocument.Parse(kept);
        using var two = JsonDocument.Parse(whole);
        Differences(one.RootElement, two.RootElement, "", found);
        throw new InvalidOperationException($"{what}: {string.Join("; ", found.Take(5))}");
    }

    private static void Differences(JsonElement kept, JsonElement whole, string path, List<string> found)
    {
        if (kept.ValueKind == JsonValueKind.Object && whole.ValueKind == JsonValueKind.Object)
            foreach (var name in kept.EnumerateObject().Select(field => field.Name).Union(whole.EnumerateObject().Select(field => field.Name)))
                Differences(kept.TryGetProperty(name, out var a) ? a : default, whole.TryGetProperty(name, out var b) ? b : default, path + "." + name, found);
        else if (kept.ValueKind == JsonValueKind.Array && whole.ValueKind == JsonValueKind.Array && kept.GetArrayLength() == whole.GetArrayLength())
            for (var n = 0; n < kept.GetArrayLength(); n++) Differences(kept[n], whole[n], $"{path}[{n}]", found);
        else if (kept.ToString() != whole.ToString())
            found.Add($"{path} is {Short(kept)} instead of {Short(whole)}");

        static string Short(JsonElement value) => value.ToString() is { Length: > 120 } text ? text[..120] + "..." : value.ToString();
    }

    private sealed class World : ClaudeLedgerWorld
    {
        private readonly ClaudeCodeAnalyticsService _kept, _whole;
        private readonly Queue<(string Key, string Line)> _early = new();
        private readonly Queue<string> _decided = new();
        private SqliteConnection? _copy;
        private List<ClaudeT3TurnRef>? _turns = [];
        private bool _pending;
        private int _number, _unkept;

        public ClaudePageBook Book { get; }
        public string[] Sessions { get; }
        /// <summary>The short keys of two Desktop accounts and of one that Desktop does not know.</summary>
        public string[] Accounts { get; private set; } = [];
        private string[] _desktopKeys = [];
        /// <summary>Whether the last answer came from the ledger in memory.</summary>
        public bool Held { get; private set; }

        private World(int seed, int? most, int? apart) : base(seed, Starts[seed % Starts.Length])
        {
            Sessions = [.. Enumerable.Range(0, 6).Select(_ => NextGuid().ToString("D"))];
            Book = new(Store.DatabasePath, most: most ?? Random.Next(4, 60), apart: apart ?? Random.Next(1, 40));
            ClaudeCodeCollectorStatus Status() => new("watching", [], 1, Starts[0], Starts[0], 1, null) { TranscriptScanPending = _pending };
            Task<IReadOnlyList<ClaudeT3TurnRef>?> Turns(CancellationToken token) => Task.FromResult<IReadOnlyList<ClaudeT3TurnRef>?>(_turns);
            _whole = new(Store, Status, Path.Combine(Folder, "desktop"), Turns);
            _kept = new(Store, Status, Path.Combine(Folder, "desktop"), Turns) { Book = Book };
        }

        public static async Task<World> CreateAsync(int seed, int? most = null, int? apart = null)
        {
            var world = new World(seed, most, apart);
            await world.Store.InitializeAsync();
            var desktop = Path.Combine(world.Folder, "desktop");
            var owners = new[] { world.NextGuid(), world.NextGuid() };
            for (var n = 0; n < 3; n++)
            {
                var place = Directory.CreateDirectory(Path.Combine(desktop, "profile", "claude-code-sessions", owners[n % 2].ToString("D"), world.NextGuid().ToString("D")));
                await File.WriteAllTextAsync(Path.Combine(place.FullName, "a.json"), JsonSerializer.Serialize(new { cliSessionId = world.Sessions[n] }));
            }
            await File.WriteAllTextAsync(Path.Combine(desktop, "profile", "config.json"), JsonSerializer.Serialize(new { lastKnownAccountUuid = owners[0] }));
            world._desktopKeys = [.. (await ClaudeDesktopAccounts.ReadAsync(desktop, default)).Accounts.Order(StringComparer.Ordinal)];
            Expect(world._desktopKeys.Length == 2, "The made-up Desktop folder was not read.");
            world.Accounts = [.. world._desktopKeys.Select(key => key[..16]), "00000000000000ab"];
            // Another complete key that begins like one of them.
            world._desktopKeys = [.. world._desktopKeys, world._desktopKeys[1][..16] + new string('9', 48)];
            await world.OpenAsync();
            return world;
        }

        public override async ValueTask DisposeAsync()
        {
            await Book.CloseAsync();
            _copy?.Dispose();
            await base.DisposeAsync();
        }

        /// <summary>How long the write-ahead log is.</summary>
        public async Task<long> LogPagesAsync()
        {
            await using var command = Query("PRAGMA wal_checkpoint(PASSIVE);");
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            return reader.GetInt64(1);
        }

        public async Task CopyAsync()
        {
            _copy = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Folder, "copy.db"), Pooling = false }.ToString());
            await _copy.OpenAsync();
            Peer.BackupDatabase(_copy);
        }

        public Task PutBackAsync()
        {
            _copy!.BackupDatabase(Peer);
            return Task.CompletedTask;
        }

        /// <summary>Random questions, each asked of the ledger in memory and of all rows.</summary>
        public async Task CompareAsync(string when)
        {
            var scope = Random.Next(12) switch
            {
                < 3 => null, 3 => "all", 4 => ClaudeDesktopAccounts.Unassigned, 5 => "current", 6 => "nobody",
                7 => _desktopKeys[Random.Next(_desktopKeys.Length)], 8 => Accounts[Random.Next(3)].ToUpperInvariant(), _ => Accounts[Random.Next(3)]
            };
            var (zone, range) = (Zones[Random.Next(Zones.Length)], Ranges[Random.Next(Ranges.Length)]);
            DateTimeOffset? to = Random.Next(6) == 0 ? Now.AddMinutes(-Random.Next(0, 6 * 24 * 60)) : null;
            await SameAsync($"{when}: overview of {scope ?? "everybody"}, {zone}, {range}, until {to:O} at {Now:O}",
                async service => await service.GetOverviewAsync(Now, default, scope, zone, range, to));
            Held = Book.Counts.Unkept == _unkept;
            _unkept = Book.Counts.Unkept;
            if (Random.Next(2) == 0) return;
            var most = Random.Next(1, 9);
            await SameAsync($"{when}: {most} conversations of {scope ?? "everybody"} at {Now:O}",
                async service => await service.GetSessionsAsync(most, Now, default, scope));
            var (hours, minutes, window) = (Random.Next(4) switch { 0 => 1, 1 => 24, 2 => 24 * 7, _ => 24 * 50 }, Random.Next(3) switch { 0 => 5, 1 => 60, _ => 7 }, Random.Next(3) == 0);
            await SameAsync($"{when}: timeline of {scope ?? "everybody"}, {hours} h by {minutes}, window {window} at {Now:O}",
                async service => await service.GetTimelineAsync(hours, minutes, window, Now, default, scope));
            _unkept = Book.Counts.Unkept;
        }

        private async Task SameAsync(string what, Func<ClaudeCodeAnalyticsService, Task<object>> ask)
        {
            async Task<string> Answer(ClaudeCodeAnalyticsService service)
            {
                try { return JsonSerializer.Serialize(await ask(service), Web); }
                catch (ArgumentException error)
                {
                    return JsonSerializer.Serialize(new { error = error.GetType().Name, error.Message }, Web);
                }
            }
            ExpectSame(what, await Answer(_kept), await Answer(_whole));
        }

        // Two spellings of one conversation now and then: some answers count them once, others twice.
        private string Session() => Sessions[Random.Next(Sessions.Length)] is var session && Random.Next(15) == 0 ? session.ToUpperInvariant() : session;
        // Most responses are young. Some stand right at the edge of a period.
        private DateTimeOffset Moment() => Now - Random.Next(20) switch
        {
            < 9 => TimeSpan.FromSeconds(Random.Next(5 * 3600)),
            < 14 => TimeSpan.FromSeconds(Random.Next(48 * 3600)),
            < 17 => TimeSpan.FromSeconds(Random.Next(35 * 86400)),
            17 => TimeSpan.FromHours(Random.Next(34 * 24, 40 * 24)),
            _ => new[] { 1, 24, 48, 24 * 7, 24 * 30, 24 * 35, 24 * 36 }[Random.Next(7)] * TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(Random.Next(-1, 2))
        };

        public async Task FillAsync(int count)
        {
            await RunAsync("BEGIN;");
            for (var n = 0; n < count; n++) await StoreAsync(Moment());
            await RunAsync("COMMIT;");
            for (var n = 0; n < 12; n++) await AsideAsync(n % 5);
            for (var n = 0; n < 8; n++) TalkInT3();
        }

        /// <summary>One response with its lines, and usually its account, as a transcript is stored. Returns its key.</summary>
        public async Task<string> StoreAsync(DateTimeOffset at, string? session = null, string? key = null, int? lines = null, string verb = "INSERT INTO",
            long? row = null, bool? settled = null)
        {
            key ??= $"msg_{Random.Next(100_000, 999_999)}_{++_number}";
            await RunAsync($"""
                {verb} cc_messages({(row is null ? "" : "rowid,")}message_key,session_id,observed_at,model,input_tokens,output_tokens,cache_write_5m_tokens,
                    cache_write_1h_tokens,cache_read_tokens,is_sidechain,project_dir,cwd,source_path,cost_usd)
                VALUES({(row is null ? "" : row + ",")}$key,$session,$at,$model,$input,$output,$five,$hour,$read,$side,$project,$folder,'transcript',$cost);
                """, ("$key", key), ("$session", session ?? Session()), ("$at", Time(at)), ("$model", Models[Random.Next(Models.Length)]),
                ("$input", Random.Next(40)), ("$output", Random.Next(900)), ("$five", Random.Next(200)), ("$hour", Random.Next(300)),
                ("$read", Random.Next(20_000)), ("$side", Random.Next(4) == 0 ? 1 : 0), ("$cost", Cost()),
                ("$project", Folders[Random.Next(Folders.Length)]), ("$folder", Folders[Random.Next(Folders.Length)]));
            for (var n = lines ?? Random.Next(0, 3); n > 0; n--) await LineAsync(key);
            if (settled ?? Random.Next(4) != 0) await SettleAsync(key);
            return key;
        }

        // Prices of very different sizes: what gets lost in a sum depends on the order.
        private object? Cost() => Random.Next(12) switch { 0 => null, 1 => 0.0, 2 => Random.NextDouble() * 1e9, 3 => Random.NextDouble() / 1e7, _ => Random.NextDouble() };

        public async Task LineAsync(string key, string? name = null) => await RunAsync(
            "INSERT INTO cc_record_uuids(uuid,message_key,source_path,first_seen_at) VALUES($uuid,$key,'transcript','now');",
            ("$uuid", name ?? "line-" + ++_number), ("$key", key));

        private const string Decision = """
            INSERT INTO cc_attribution_decisions(message_key,account,evidence,evidence_set,inputs,rules,decided_at)
            VALUES($key,$account,$evidence,$evidence,$inputs,'3',$at);
            """;
        private const string Account = """
            INSERT INTO cc_message_attribution(message_key,account,evidence,evidence_set,decision_id,rules,updated_at)
            SELECT message_key,account,evidence,evidence_set,decision_id,rules,decided_at FROM cc_attribution_decisions
            WHERE decision_id=(SELECT MAX(decision_id) FROM cc_attribution_decisions WHERE message_key=$key)
            ON CONFLICT(message_key) DO UPDATE SET account=excluded.account, evidence=excluded.evidence, evidence_set=excluded.evidence_set,
                decision_id=excluded.decision_id, rules=excluded.rules, updated_at=excluded.updated_at;
            """;

        /// <summary>The decision about the account of a response and the account itself, as the attribution stores them.</summary>
        public async Task SettleAsync(string key, bool decide = true, bool store = true)
        {
            var account = Random.Next(9) switch { < 3 => Accounts[0], < 5 => Accounts[1], 5 => Accounts[2], 6 => ClaudeDesktopAccounts.Unassigned, _ => null };
            var evidence = account is null ? Random.Next(2) == 0 ? "none" : "conflict"
                : new[] { "session-owner", "session-owner-parent", "desktop", "instance-dir" }[Random.Next(4)];
            await RunAsync($"SAVEPOINT account; {(decide ? Decision : "")} {(store ? Account : "")} RELEASE account;",
                ("$key", key), ("$account", account), ("$evidence", evidence), ("$inputs", "inputs " + ++_number), ("$at", Time(Now)));
        }

        // Things that are read with every answer, or that only grow.
        private async Task<string> AsideAsync(int which)
        {
            switch (which)
            {
                case 0:
                    var at = Now.AddMinutes(-Random.Next(0, 12 * 60));
                    await RunAsync("INSERT INTO cc_limit_events(event_key,session_id,observed_at,kind,resets_at) VALUES($key,$session,$at,$kind,$reset);",
                        ("$key", "limit-" + ++_number), ("$session", Session()), ("$at", Time(at)), ("$kind", Random.Next(4) == 0 ? "weekly" : "five_hour"),
                        ("$reset", Time(at.AddMinutes(Random.Next(1, 300)))));
                    return "a refusal";
                case 1:
                    await RunAsync("INSERT INTO cc_prompts(prompt_key,session_id,observed_at) VALUES($key,$session,$at);",
                        ("$key", "prompt-" + ++_number), ("$session", Session()), ("$at", Time(Moment())));
                    return "a prompt";
                case 2:
                    await Store.SetSettingAsync(ClaudeCodeAnalyticsService.WeeklyBudgetKey, Random.Next(100).ToString());
                    return "a budget";
                case 3:
                    await RunAsync("INSERT INTO cc_owner_segments(path,seq,session_id,owner_account,recorded_at) VALUES($path,$seq,$session,$account,'now');",
                        ("$path", "file-" + Random.Next(4)), ("$seq", ++_number), ("$session", Random.Next(9) == 0 ? null : Session()), ("$account", Accounts[Random.Next(3)]));
                    return "an owner of a conversation";
                default:
                    await RunAsync("""
                        INSERT INTO cc_desktop_account_evidence(message_key,account_key,source,starts_at,ends_at) VALUES($key,$account,'spec','','');
                        INSERT INTO cc_desktop_message_accounts(message_key,account_key) VALUES($key,$account);
                        """,
                        ("$key", "desktop-" + ++_number), ("$account", Random.Next(9) == 0 ? _desktopKeys[2] : _desktopKeys[Random.Next(2)].ToUpperInvariant()));
                    return "a Desktop account";
            }
        }

        /// <summary>Something happens to the ledger. Tells what, and whether it must not cost a read of everything.</summary>
        public async Task<(string What, bool Followable)> ChangeAsync()
        {
            var some = await AnyAsync("message_key", "cc_messages");
            var line = await AnyAsync("uuid", "cc_record_uuids");
            var last = (long)(await ScalarAsync("SELECT COALESCE(MAX(rowid),0) FROM cc_messages;"))!;
            // The row a table ends with, or any of them.
            var place = Any(["rowid DESC", "random()"]);
            _pending = Random.Next(14) == 0;
            switch (Random.Next(57))
            {
                case < 12:
                    for (var n = Random.Next(1, 4); n > 0; n--) await StoreAsync(Now.AddMilliseconds(-Random.Next(0, 4_000)));
                    return ("new responses", true);
                case < 15:
                    await StoreAsync(Moment());
                    return ("a late response", true);
                case 15:
                    await RunAsync("INSERT INTO cc_messages SELECT $new,session_id,request_id,observed_at,model,input_tokens+3,output_tokens,cache_write_5m_tokens,"
                        + "cache_write_1h_tokens,cache_read_tokens,web_search_requests,is_sidechain,agent_id,project_dir,cwd,git_branch,entrypoint,speed,"
                        + "service_tier,source_path,cost_usd FROM cc_messages WHERE message_key=$key;", ("$new", $"msg_{Random.Next(100_000, 999_999)}_{++_number}"), ("$key", some));
                    return ("another response at the same instant", true);
                case < 19:
                    await RunAsync("UPDATE cc_messages SET output_tokens=output_tokens+$n, cost_usd=$cost WHERE message_key=$key;",
                        ("$n", Random.Next(1, 500)), ("$cost", Cost()), ("$key", some));
                    return ("a completed response", false);
                case 19:
                    await RunAsync("UPDATE cc_messages SET model=$model, is_sidechain=$side WHERE message_key=$key;",
                        ("$model", Models[Random.Next(Models.Length)]), ("$side", Random.Next(2)), ("$key", some));
                    return ("a corrected model", false);
                case 20:
                    await RunAsync("UPDATE cc_messages SET cost_usd=$cost WHERE message_key=$key OR $all;", ("$cost", Cost()), ("$key", some), ("$all", Random.Next(3) == 0 ? 1 : 0));
                    return ("new prices", false);
                case < 23:
                    // Its line can come before a response, and so can the name T3 gives it.
                    await LineAsync("msg_later_" + ++_number, "line-early-" + _number);
                    _early.Enqueue(("msg_later_" + _number, "line-early-" + _number));
                    return ("a line without its response", true);
                case < 25:
                    if (_early.TryDequeue(out var early)) await StoreAsync(Now.AddMilliseconds(-Random.Next(0, 4_000)), key: early.Key, lines: Random.Next(2));
                    return ("the response of an earlier line", true);
                case 25:
                    await StoreAsync(Now.AddSeconds(Random.Next(1, 200)));
                    return ("a response from a clock that is ahead", true);
                case 26:
                    await RunAsync("BEGIN; UPDATE cc_messages SET output_tokens=77; DELETE FROM cc_message_attribution; DELETE FROM cc_record_uuids; ROLLBACK;");
                    return ("a rolled back change", true);
                case 27:
                    await LineAsync(some);
                    return ("another line of an old response", true);
                case < 32:
                    return (await AsideAsync(Random.Next(5)), true);
                case < 36:
                    await SettleAsync(some);
                    return ("an account for a response", false);
                case 36:
                    foreach (var key in await ListAsync($"SELECT message_key FROM cc_messages WHERE session_id='{Session()}';")) await SettleAsync(key);
                    return ("accounts for a whole conversation", false);
                case 37:
                    await RunAsync(Random.Next(3) switch
                    {
                        0 => "UPDATE cc_message_attribution SET account=$account WHERE message_key=$key;",
                        1 => "UPDATE cc_message_attribution SET evidence='desktop', decision_id=IFNULL(decision_id,1)-1 WHERE message_key=$key;",
                        // The number of a decision that was made about another response.
                        _ => "UPDATE cc_message_attribution SET account=$account, decision_id=(SELECT MAX(decision_id) FROM cc_attribution_decisions WHERE message_key<>$key) WHERE message_key=$key;"
                    }, ("$account", Accounts[Random.Next(3)]), ("$key", some));
                    return ("an account that nothing was decided about", false);
                case 38:
                    await SettleAsync(some, store: false);
                    _decided.Enqueue(some);
                    return ("a decision that is not carried out yet", false);
                case < 41:
                    if (_decided.TryDequeue(out var decided)) await SettleAsync(decided, decide: false);
                    return ("an earlier decision carried out", false);
                case 41:
                    await RunAsync(Random.Next(4) switch
                    {
                        0 => "DELETE FROM cc_message_attribution WHERE message_key=$key;",
                        1 => "UPDATE OR REPLACE cc_message_attribution SET message_key=(SELECT message_key FROM cc_messages ORDER BY random() LIMIT 1) WHERE message_key=$key;",
                        2 => "INSERT OR REPLACE INTO cc_message_attribution(message_key,account,evidence,rules,updated_at) VALUES($key,$account,'desktop','3','now');",
                        _ => $"INSERT OR REPLACE INTO cc_message_attribution(rowid,message_key,account,evidence,rules,updated_at) SELECT rowid,message_key,$account,'desktop','3','now' FROM cc_message_attribution ORDER BY {place} LIMIT 1;"
                    }, ("$account", Accounts[Random.Next(3)]), ("$key", some));
                    return ("an account taken away, moved or replaced", false);
                case 42:
                    await RunAsync("UPDATE cc_messages SET session_id=$session, observed_at=$at WHERE message_key=$key;",
                        ("$session", Session()), ("$at", Time(Moment())), ("$key", some));
                    return ("a response moved to another conversation", false);
                case 43:
                    await RunAsync(Random.Next(2) == 0 ? "DELETE FROM cc_messages WHERE message_key=$key;" : "DELETE FROM cc_messages WHERE rowid>=$last;",
                        ("$key", some), ("$last", last - 1));
                    return ("a response taken out", false);
                case 44:
                    await RunAsync(Random.Next(5) switch
                    {
                        0 => "DELETE FROM cc_record_uuids WHERE uuid=$line;",
                        1 => "UPDATE cc_record_uuids SET message_key=$key WHERE uuid=$line;",
                        2 => "INSERT OR REPLACE INTO cc_record_uuids(uuid,message_key,source_path,first_seen_at) VALUES($line,$key,'transcript','now');",
                        _ => $"INSERT OR REPLACE INTO cc_record_uuids(rowid,uuid,message_key,source_path,first_seen_at) SELECT rowid,uuid,$key,'transcript','now' FROM cc_record_uuids ORDER BY {place} LIMIT 1;"
                    }, ("$line", line), ("$key", some));
                    return ("a line taken out, moved or replaced", false);
                case 45:
                    // Leaves no trace of the row it takes away.
                    await StoreAsync(Moment(), key: some, lines: 0, verb: "INSERT OR REPLACE INTO");
                    return ("a response replaced under another number", false);
                case 46:
                    await StoreAsync(Moment(), key: Random.Next(2) == 0 ? null : await ScalarAsync("SELECT message_key FROM cc_messages ORDER BY rowid DESC LIMIT 1;") as string,
                        lines: 0, verb: "INSERT OR REPLACE INTO", row: last);
                    return ("the last response replaced in its place", false);
                case 47:
                    await StoreAsync(Moment(), lines: 0, verb: "INSERT OR REPLACE INTO", row: Random.Next(1, (int)last + 1));
                    return ("a response put in between or in the place of an older one", false);
                case 48:
                    await RunAsync(Random.Next(6) switch
                    {
                        0 => "DELETE FROM cc_owner_segments WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                        1 => "UPDATE cc_owner_segments SET owner_account=$account WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                        2 => "UPDATE cc_owner_segments SET session_id=$session WHERE rowid=(SELECT rowid FROM cc_owner_segments ORDER BY random() LIMIT 1);",
                        3 => "INSERT OR REPLACE INTO cc_owner_segments(path,seq,session_id,owner_account,recorded_at) SELECT path,seq,session_id,$account,'now' FROM cc_owner_segments ORDER BY random() LIMIT 1;",
                        _ => $"INSERT OR REPLACE INTO cc_owner_segments(rowid,path,seq,session_id,owner_account,recorded_at) SELECT rowid,path,seq,session_id,$account,'now' FROM cc_owner_segments ORDER BY {place} LIMIT 1;"
                    }, ("$account", Accounts[Random.Next(3)]), ("$session", Session()));
                    return ("an owner of a conversation changed", false);
                case 49:
                    await RunAsync(Random.Next(5) switch
                    {
                        0 => "DELETE FROM cc_desktop_message_accounts WHERE rowid>=(SELECT rowid FROM cc_desktop_message_accounts ORDER BY random() LIMIT 1);",
                        1 => "UPDATE cc_desktop_message_accounts SET account_key=$account WHERE rowid=(SELECT rowid FROM cc_desktop_message_accounts ORDER BY random() LIMIT 1);",
                        2 => "UPDATE cc_desktop_account_evidence SET account_key=$account; INSERT OR REPLACE INTO cc_desktop_message_accounts(message_key,account_key) "
                            + "SELECT message_key,$account FROM cc_desktop_message_accounts ORDER BY random() LIMIT 1;",
                        _ => "UPDATE cc_desktop_account_evidence SET account_key=$account; INSERT OR REPLACE INTO cc_desktop_message_accounts(rowid,message_key,account_key) "
                            + $"SELECT rowid,message_key,$account FROM cc_desktop_message_accounts ORDER BY {place} LIMIT 1;"
                    }, ("$account", _desktopKeys[Random.Next(3)]));
                    return ("a Desktop account changed", false);
                case 50:
                    Now -= TimeSpan.FromMinutes(Random.Next(1, 5 * 24 * 60));
                    return ("going back in time", false);
                case 51:
                    Now += TimeSpan.FromMinutes(Random.Next(1, 3 * 24 * 60));
                    return ("hours or days without anything", true);
                case 52:
                    if (Random.Next(3) == 0) await RunAsync("VACUUM;");
                    return ("a compacted database", false);
                case 53:
                    await RunAsync("INSERT INTO cc_meta(key,value) VALUES('spec.cursor',$n) ON CONFLICT(key) DO UPDATE SET value=excluded.value;", ("$n", ++_number));
                    return ("a quota cursor", true);
                case 55:
                    await RunAsync("UPDATE cc_messages SET cwd=$folder, project_dir=$project WHERE message_key=$key;",
                        ("$folder", Folders[Random.Next(Folders.Length)]), ("$project", Folders[Random.Next(Folders.Length)]), ("$key", some));
                    return ("a corrected folder", false);
                case 54:
                    await RunAsync("INSERT INTO cc_attribution_dirty(message_key) VALUES($key) ON CONFLICT DO NOTHING;", ("$key", some));
                    return ("a response that waits for its account", true);
                default:
                    return ("nothing", true);
            }
        }

        /// <summary>T3 ends, changes or forgets a few turns.</summary>
        public void TalkInT3()
        {
            var turns = _turns is null ? [] : _turns.ToList();
            for (var n = Random.Next(1, 5); n > 0; n--)
            {
                if (turns.Count > 0 && Random.Next(4) == 0)
                {
                    turns.RemoveAt(Random.Next(turns.Count));
                    continue;
                }
                using var command = Query("""
                    SELECT l.uuid, m.session_id, m.observed_at, m.input_tokens+m.output_tokens+m.cache_write_5m_tokens+m.cache_write_1h_tokens+m.cache_read_tokens
                    FROM cc_record_uuids l LEFT JOIN cc_messages m ON m.message_key = l.message_key ORDER BY random() LIMIT 1;
                    """);
                using var reader = command.ExecuteReader();
                if (!reader.Read()) continue;
                // Now and then T3 names a line that comes later, one of another conversation, or none.
                var line = Random.Next(12) switch { 0 => "line-early-" + (_number + Random.Next(1, 60)), 1 => null, _ => reader.GetString(0) };
                var session = Random.Next(12) == 0 ? null : reader.IsDBNull(1) || Random.Next(10) == 0 ? Session() : reader.GetString(1);
                DateTimeOffset? at = Random.Next(15) == 0 ? null : reader.IsDBNull(2) ? Now : ClaudeCodeStore.ParseTime(reader.GetString(2)).AddMilliseconds(Random.Next(-50, 900));
                long? tokens = Random.Next(6) switch { 0 => null, 1 => Random.Next(30_000), _ => reader.IsDBNull(3) ? 5 : reader.GetInt64(3) };
                var turn = new ClaudeT3TurnRef(session, line, at, tokens) { UsageIsPartial = Random.Next(8) == 0 };
                if (turns.Count > 0 && Random.Next(3) == 0) turns[Random.Next(turns.Count)] = turn;
                else turns.Add(turn);
            }
            _turns = Random.Next(20) == 0 ? null : turns;
        }

        public void NameEverything()
        {
            using var command = Query("""
                SELECT l.uuid, m.session_id, m.observed_at, m.input_tokens+m.output_tokens+m.cache_write_5m_tokens+m.cache_write_1h_tokens+m.cache_read_tokens
                FROM cc_record_uuids l JOIN cc_messages m ON m.message_key = l.message_key ORDER BY l.rowid DESC LIMIT 400;
                """);
            using var reader = command.ExecuteReader();
            _turns = [];
            while (reader.Read()) _turns.Add(new(reader.GetString(1), reader.GetString(0), ClaudeCodeStore.ParseTime(reader.GetString(2)), reader.GetInt64(3)));
        }
    }
}
