using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

/// <summary>
/// A history answered from the kept readings must be the history a full read shows at the same moment,
/// whatever was recorded, decided or restored in between.
/// </summary>
internal static class QuotaHistoryBookSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 21, 7, 0, TimeSpan.Zero);
    private static readonly string[] Windows = ["primary", "primary", "secondary", "Primary"];

    public static async Task RandomLedgerAsync()
    {
        var (followed, built) = (0, 0);
        var histories = await RandomSeeds.RunAsync("OpenAI quota readings", 6, seed =>
            WithLedgerAsync(async ledger =>
            {
                var random = new Random(unchecked(seed * 104_729));
                ledger.Now = Start;
                for (var n = 0; n < 60; n++) await ledger.RandomAsync(random, spread: 3 * 24 * 60);
                var kept = ledger.Repository;
                for (var step = 0; step < 140; step++)
                {
                    for (var n = random.Next(4); n > 0; n--) await ledger.RandomAsync(random, spread: random.Next(6) == 0 ? 4 * 24 * 60 : 3);
                    // Mostly seconds, sometimes a night, so that blocks leave the range and minutes are cut in all places.
                    ledger.Now += random.Next(20) == 0 ? TimeSpan.FromMinutes(random.Next(30, 700)) : TimeSpan.FromMilliseconds(random.Next(200, 90_000));
                    var days = random.Next(12) == 0 ? 7 : random.Next(4) == 0 ? 1 : 2;
                    await SameAsFullAsync(kept, ledger, days, $"seed {seed}, step {step}, {days} days, after {ledger.Last}");
                }
                Interlocked.Add(ref followed, kept.QuotaBookCounts.Followed);
                Interlocked.Add(ref built, kept.QuotaBookCounts.Built);
            }));
        Expect(followed > histories * 110 && built < histories * 25, $"The kept readings were hardly used: {followed} followed, {built} built.");
        Console.WriteLine($"PASS kept quota readings equal a full read ({followed} followed, {built} built)");
    }

    public static async Task OnlyWhatChangedIsReadAsync() => await WithLedgerAsync(async ledger =>
    {
        var random = new Random(3);
        ledger.Now = Start;
        for (var minute = 2 * 24 * 60; minute > 0; minute -= 3) await ledger.LocalAsync(random, ledger.Now.AddMinutes(-minute));
        var kept = ledger.Repository;
        await SameAsFullAsync(kept, ledger, 2, "first read");
        var rows = kept.QuotaBookCounts.Rows;
        Expect(rows > 800, $"The first read took {rows} rows.");
        for (var n = 0; n < 10; n++)
        {
            ledger.Now += TimeSpan.FromSeconds(2);
            await SameAsFullAsync(kept, ledger, 2, "nothing new");
        }
        Expect(kept.QuotaBookCounts.Rows == rows, "Readings were read again without a new one.");
        await ledger.LocalAsync(random, ledger.Now.AddSeconds(-1));
        await SameAsFullAsync(kept, ledger, 2, "one new reading");
        Expect(kept.QuotaBookCounts.Rows - rows is > 0 and <= 5, $"One new reading read {kept.QuotaBookCounts.Rows - rows} rows.");
        rows = kept.QuotaBookCounts.Rows;
        // A backfilled reading of yesterday costs its own ten minutes, not the time since.
        await ledger.LocalAsync(random, ledger.Now.AddHours(-30));
        await SameAsFullAsync(kept, ledger, 2, "one late reading");
        Expect(kept.QuotaBookCounts.Rows - rows is > 0 and <= 6, $"One late reading read {kept.QuotaBookCounts.Rows - rows} rows.");
        Expect(kept.QuotaBookCounts.Built == 1, "The range was read again.");
        Console.WriteLine("PASS kept quota readings read only what changed");
    });

    public static async Task DecisionsArriveLaterAsync() => await WithLedgerAsync(async ledger =>
    {
        var random = new Random(8);
        ledger.Now = Start;
        for (var n = 30; n > 0; n--) await ledger.LocalAsync(random, ledger.Now.AddMinutes(-n * 7));
        var kept = ledger.Repository;
        var accepted = await ledger.PendingAsync(ledger.Now.AddMinutes(-50), 41);
        var rejected = await ledger.PendingAsync(ledger.Now.AddMinutes(-51), 42);
        await SameAsFullAsync(kept, ledger, 2, "two pending readings");
        var points = (await kept.GetQuotaHistoryAsync(2, ledger.Now, default)).Points.Count;
        // No new row appears in the ledger, only the state of an old one changes.
        await ledger.DecideAsync(accepted, "accepted");
        await SameAsFullAsync(kept, ledger, 2, "a pending reading was accepted");
        Expect((await kept.GetQuotaHistoryAsync(2, ledger.Now, default)).Points.Count == points + 1, "An accepted reading did not appear.");
        await ledger.DecideAsync(rejected, "rejected");
        await SameAsFullAsync(kept, ledger, 2, "a pending reading was rejected");
        Expect(kept.QuotaBookCounts.Built == 1, "A decision read the whole range again.");
        Console.WriteLine("PASS kept quota readings follow later decisions");
    });

    public static async Task UnprovableLedgerIsReadInFullAsync()
    {
        async Task Case(string name, Func<Ledger, Random, Task> change, bool usable = true, Func<Ledger, Random, Task>? seen = null) =>
            await WithLedgerAsync(async ledger =>
            {
                var random = new Random(19);
                ledger.Now = Start;
                for (var n = 0; n < 80; n++) await ledger.RandomAsync(random, spread: 2 * 24 * 60);
                await SameAsFullAsync(ledger.Repository, ledger, 2, name + ", first read");
                await ledger.LocalAsync(random, ledger.Now.AddMinutes(-2));
                if (seen is not null) await seen(ledger, random);
                await SameAsFullAsync(ledger.Repository, ledger, 2, name + ", followed");
                Expect(ledger.Repository.QuotaBookCounts is { Built: 1, Followed: 1 }, $"{name}: a new reading was not followed.");
                await change(ledger, random);
                ledger.Now += TimeSpan.FromSeconds(1);
                await SameAsFullAsync(ledger.Repository, ledger, 2, name);
                var counts = ledger.Repository.QuotaBookCounts;
                Expect(counts.Followed == 1 && counts.Built == (usable ? 2 : 1), $"{name}: {counts}.");
                await ledger.LocalAsync(random, ledger.Now.AddMinutes(-1));
                await SameAsFullAsync(ledger.Repository, ledger, 2, name + ", afterwards");
            });

        await Case("a compacted database", (ledger, _) => ledger.ExecuteAsync("VACUUM;"));
        await Case("an older copy is restored", (ledger, _) => ledger.RestoreAsync(),
            seen: async (ledger, random) => { await ledger.BackupAsync(); for (var n = 0; n < 12; n++) await ledger.LocalAsync(random, ledger.Now.AddMinutes(-n)); });
        await Case("a restored copy has recorded other readings since",
            async (ledger, random) => { await ledger.RestoreAsync(); for (var n = 0; n < 30; n++) await ledger.LocalAsync(random, ledger.Now.AddMinutes(-3 * n - 1)); },
            seen: async (ledger, random) => { await ledger.BackupAsync(); for (var n = 0; n < 12; n++) await ledger.LocalAsync(random, ledger.Now.AddMinutes(-n)); });
        // The book has decided nothing since that copy. Only the reading in the last row tells the two apart.
        await Case("a restored copy has another reading in the last row seen",
            async (ledger, random) => { await ledger.RestoreAsync(); await ledger.LocalAsync(random, ledger.Now.AddMinutes(-1)); },
            seen: async (ledger, random) => { await ledger.BackupAsync(); await ledger.OtherProviderAsync(random, ledger.Now.AddMinutes(-1)); });
        string pending = "";
        await Case("an older copy has not made the last decision", (ledger, _) => ledger.RestoreAsync(), seen: async (ledger, _) =>
        {
            pending = await ledger.PendingAsync(ledger.Now.AddMinutes(-20), 33);
            await ledger.BackupAsync();
            await ledger.DecideAsync(pending, "accepted");
        });
        await WithLedgerAsync(async ledger =>
        {
            ledger.Now = Start;
            var random = new Random(37);
            for (var n = 40; n > 0; n--) await ledger.LocalAsync(random, ledger.Now.AddMinutes(-n));
            var late = await ledger.PendingAsync(ledger.Now.AddMinutes(-20), 33);
            await ledger.LocalAsync(random, ledger.Now.AddSeconds(-30));
            await ledger.BackupAsync();
            await ledger.DecideAsync(late, "accepted");
            await SameAsFullAsync(ledger.Repository, ledger, 2, "a first read after the last decision");
            await ledger.RestoreAsync();
            await SameAsFullAsync(ledger.Repository, ledger, 2, "an older copy that ends with the same reading");
            Expect(ledger.Repository.QuotaBookCounts is { Built: 2, Followed: 0 }, "An older copy went unnoticed after the first read.");
        });
        const string many = """
            WITH RECURSIVE n(i) AS (VALUES (1) UNION ALL SELECT i+1 FROM n WHERE i < 5200)
            INSERT INTO quota_samples SELECT 'bulk-'||i, 'codex', 'bulk', strftime('%Y-%m-%dT%H:%M:%S', '2026-12-17T21:00:00', '+'||(i*20)||' seconds')||'.0000000Z',
                'primary', 40, 300, NULL, 'pro', 'OfficialLive', 'codex_jsonl', NULL, 1 FROM n;
            """;
        await Case("many readings at once", (ledger, _) => ledger.ExecuteAsync(many + """
            UPDATE quota_sample_admissions SET admission_state='accepted', reason_code='legacy_current_v12', decided_at=created_at WHERE event_key LIKE 'bulk-%';
            """));
        await Case("more undecided readings than are looked up each time", (ledger, _) => ledger.ExecuteAsync(many), usable: false);
        // Without its guards or in a form this reader does not know, the ledger proves nothing.
        await Case("a guard was removed", (ledger, _) => ledger.ExecuteAsync("DROP TRIGGER quota_samples_immutable_bu;"), usable: false);
        await Case("a reading is recorded in another time format", (ledger, _) => ledger.InsertRawAsync("odd-time", ledger.Now.AddMinutes(-9).ToString("yyyy-MM-ddTHH:mm:ssZ"), 1), usable: false);
        await Case("a reading is recorded in whole milliseconds", (ledger, _) => ledger.InsertRawAsync("short-time", ledger.Now.AddMinutes(-9).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), 1), usable: false);
        Console.WriteLine("PASS quota readings the ledger cannot prove are read in full");
    }

    // A minute shows its best reading. Where the range cuts a minute, that is the best one of what is left.
    public static async Task EdgesCutAMinuteAsync() => await WithLedgerAsync(async ledger =>
    {
        var kept = ledger.Repository;
        ledger.Now = Start;
        async Task Record(string key, double used, DateTimeOffset at, DateTimeOffset fetched) =>
            await kept.InsertQuotaSampleAsync(key, "codex", "session-0", at, ledger.Window("primary", used, fetched, Start.AddHours(at < Start.AddDays(-1) ? -46 : 2)));
        var first = Start.AddDays(-2);
        // At the start the better one was observed earlier and fetched later, at the end it is still to come.
        await Record("start-best", 31, first.AddSeconds(10), first.AddMinutes(4));
        await Record("start-other", 32, first.AddSeconds(40), first.AddSeconds(40));
        await Record("end-other", 51, Start.AddSeconds(10), Start.AddSeconds(10));
        await Record("end-best", 52, Start.AddSeconds(40), Start.AddSeconds(40));
        var expected = new Dictionary<int, double[]> { [5] = [31], [25] = [32, 51], [45] = [52], [65] = [52] };
        for (var second = 0; second < 90; second += 5)
        {
            ledger.Now = Start.AddSeconds(second);
            await SameAsFullAsync(kept, ledger, 2, $"{second} seconds into the minute");
            if (!expected.TryGetValue(second, out var used)) continue;
            var shown = (await kept.GetQuotaHistoryAsync(2, ledger.Now, default)).Points.Select(point => point.UsedPercent).ToArray();
            Expect(shown.SequenceEqual(used), $"{second} seconds into the minute: {string.Join(", ", shown)}.");
        }
        Expect(kept.QuotaBookCounts.Built == 1, "The range was read again.");
        Console.WriteLine("PASS kept quota readings show the best reading of a cut minute");
    });

    public static async Task OlderEpochIsReadInFullAsync() => await WithLedgerAsync(async ledger =>
    {
        var random = new Random(23);
        ledger.Now = Start;
        for (var n = 0; n < 60; n++) await ledger.RandomAsync(random, spread: 24 * 60);
        var kept = ledger.Repository;
        await SameAsFullAsync(kept, ledger, 2, "first read");
        var at = ledger.Now.AddMinutes(-4);
        await ledger.InsertRawAsync("older-epoch", at.UtcDateTime.ToString("O"), 0);
        await ledger.LocalAsync(random, ledger.Now.AddMinutes(-3));
        await SameAsFullAsync(kept, ledger, 2, "a reading of an older epoch");
        Expect(kept.QuotaBookCounts is { Built: 1, Followed: 0 }, "An older epoch was followed.");
        // Read again under the current epoch, the same row is rewritten in place.
        await kept.InsertQuotaSampleAsync("older-epoch", "codex", "session-0", at, ledger.Window("primary", 77, at, at.AddHours(3)));
        await SameAsFullAsync(kept, ledger, 2, "the reading was raised to this epoch");
        Expect((await kept.GetQuotaHistoryAsync(2, ledger.Now, default)).Points.Any(point => point.UsedPercent == 77), "The raised reading is missing.");
        Console.WriteLine("PASS quota readings of an older epoch are read in full");
    });

    public static async Task GuardsProtectTheLedgerAsync() => await WithLedgerAsync(async ledger =>
    {
        ledger.Now = Start;
        await ledger.LocalAsync(new Random(1), ledger.Now.AddMinutes(-4));
        await ledger.InsertRawAsync("older-epoch", ledger.Now.UtcDateTime.ToString("O"), 0);
        foreach (var sql in new[] { "UPDATE quota_samples SET used_percent = 1;", "DELETE FROM quota_samples;",
            "UPDATE quota_samples SET quality_epoch = 0, observed_at = '' WHERE quality_epoch = 1;" })
        {
            var refused = false;
            try { await ledger.ExecuteAsync("PRAGMA foreign_keys=OFF; " + sql); }
            catch (SqliteException exception) when (exception.Message.Contains("quota_sample_is_immutable", StringComparison.Ordinal)) { refused = true; }
            Expect(refused, "The ledger accepted: " + sql);
        }
        await ledger.ExecuteAsync("UPDATE quota_samples SET quality_epoch = 1 WHERE event_key = 'older-epoch';");
        // A database from an earlier version receives them at the next start.
        await ledger.ExecuteAsync("DROP TRIGGER quota_samples_immutable_bu; DROP TRIGGER quota_samples_immutable_bd;");
        await new TelemetryRepository(ledger.Path).InitializeAsync();
        Expect(await ledger.CountAsync("SELECT COUNT(*) FROM sqlite_schema WHERE type='trigger' AND name LIKE 'quota_samples_immutable_%';") == 2, "The guards were not restored at start.");
        Console.WriteLine("PASS quota readings cannot be rewritten or removed");
    });

    private static async Task SameAsFullAsync(TelemetryRepository kept, Ledger ledger, int days, string when)
    {
        var a = JsonSerializer.Serialize(await kept.GetQuotaHistoryAsync(days, ledger.Now, default));
        var full = new TelemetryRepository(ledger.Path) { FollowQuotaHistory = false };
        var b = JsonSerializer.Serialize(await full.GetQuotaHistoryAsync(days, ledger.Now, default));
        if (a == b) return;
        var at = a.Zip(b).TakeWhile(pair => pair.First == pair.Second).Count();
        throw new InvalidOperationException($"{when}: differs at {at}.\nkept {Around(a)}\nfull {Around(b)}");
        string Around(string text) => text[Math.Max(0, at - 260)..Math.Min(text.Length, at + 160)];
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task WithLedgerAsync(Func<Ledger, Task> run)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tokenscope-quota-book", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ledger = new Ledger(System.IO.Path.Combine(root, "ledger.db"));
            await ledger.Repository.InitializeAsync();
            await run(ledger);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Ledger(string path)
    {
        private readonly QuotaAccountScopeV12[] _scopes = [.. new[] { "a", "b" }
            .Select(name => TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", name + "@example.test")!)];
        private readonly List<string> _pending = [];
        private readonly List<(QuotaSampleWrite Sample, int Scope)> _unscoped = [];
        private int _next;
        private double _used = 20;
        private DateTimeOffset? _byHand;
        public string Path { get; } = path;
        public TelemetryRepository Repository { get; } = new(path);
        public DateTimeOffset Now { get; set; }
        public string Last { get; private set; } = "";

        public QuotaWindow Window(string name, double used, DateTimeOffset at, DateTimeOffset? resets,
            string source = QuotaSources.CodexLocalJsonl, string? plan = "pro", int? minutes = 300, ProvenanceGrade grade = ProvenanceGrade.OfficialLive) =>
            new(name, used, minutes, resets, plan, grade) { Source = source, FetchedAt = at };

        public async Task RandomAsync(Random random, int spread)
        {
            // Now and then a clock was ahead, and the reading only enters the range later.
            var at = Now.AddMilliseconds(-random.NextInt64(random.Next(30) == 0 ? -20 * 60_000L : 0, spread * 60_000L));
            // Somebody resets the window by hand. It begins anew right then, long before its time.
            if (random.Next(50) == 0) (_byHand, _used) = (at, 0);
            switch (random.Next(100))
            {
                case < 50: await LocalAsync(random, at); break;
                case < 62: await PolledAsync(random, at, scoped: true); break;
                case < 70: await PolledAsync(random, at, scoped: false); break;
                case < 76: await ScopeLaterAsync(random); break;
                case < 84: await CopyAsync(random, at); break;
                case < 90: await PendingAsync(at, Next(random)); break;
                case < 97:
                    if (_pending.Count > 0) await DecideAsync(_pending[random.Next(_pending.Count)], random.Next(4) == 0 ? "rejected" : "accepted");
                    break;
                default:
                    await OtherProviderAsync(random, at);
                    break;
            }
        }

        // A slow climb with short dips and resets, as the suppression rules expect to meet them.
        private double Next(Random random)
        {
            _used += random.Next(12) switch { 0 => -random.Next(1, 4), 1 => -random.Next(10, 60), 2 => random.Next(5, 30), _ => random.NextDouble() };
            return Math.Round(_used = _used is < 0 or > 100 ? random.Next(0, 40) : _used, random.Next(3));
        }

        private DateTimeOffset? Reset(Random random, DateTimeOffset at) => random.Next(15) == 0 ? null
            : (_byHand is { } hand && at >= hand ? hand.AddHours(5 * (int)((at - hand).TotalHours / 5))
                : new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour / 5 * 5, 0, 0, TimeSpan.Zero)).AddHours(5).AddSeconds(random.Next(-3, 4));

        public Task LocalAsync(Random random, DateTimeOffset at)
        {
            Last = "local reading";
            var grade = random.Next(10) == 0 ? ProvenanceGrade.StaleOrUnknown : ProvenanceGrade.OfficialLive;
            return Repository.InsertQuotaSampleAsync(Key("local"), "codex", "session-" + random.Next(3), at, Window(Windows[random.Next(Windows.Length)],
                Next(random), at, Reset(random, at), plan: random.Next(9) == 0 ? " plus " : random.Next(12) == 0 ? null : "pro", grade: grade));
        }

        public Task OtherProviderAsync(Random random, DateTimeOffset at)
        {
            Last = "other provider";
            return Repository.InsertQuotaSampleAsync(Key("other"), "claude", null, at, Window("primary", Next(random), at, null));
        }

        private async Task PolledAsync(Random random, DateTimeOffset at, bool scoped)
        {
            Last = scoped ? "polled reading" : "polled reading without account";
            var scope = random.Next(5) == 0 ? 1 : 0;
            var sample = new QuotaSampleWrite(Key("poll"), "codex", null, at,
                Window("primary", Next(random), at, Reset(random, at) ?? at.AddHours(2), QuotaSources.CodexAppServerV2));
            await Repository.StoreQuotaSamplesV12Async([TelemetryRepository.CreateQuotaEnvelopeV12(sample, scoped ? _scopes[scope] : null)]);
            if (!scoped) _unscoped.Add((sample, scope));
        }

        // The account of an earlier reading becomes known: the old row is decided, none is added.
        private async Task ScopeLaterAsync(Random random)
        {
            if (_unscoped.Count == 0) return;
            Last = "account of an earlier reading";
            var (sample, scope) = _unscoped[random.Next(_unscoped.Count)];
            _unscoped.Remove((sample, scope));
            await Repository.StoreQuotaSamplesV12Async([TelemetryRepository.CreateQuotaEnvelopeV12(sample, _scopes[scope])]);
        }

        // The same reading once more under another file name, as earlier versions stored a moved session.
        private async Task CopyAsync(Random random, DateTimeOffset at)
        {
            Last = "copied reading";
            await LocalAsync(random, at);
            var key = Key("copy");
            await ExecuteAsync($"""
                INSERT INTO quota_samples SELECT '{key}', provider, session_id, observed_at, window_name, used_percent, window_minutes, resets_at,
                    plan_type, provenance, source, fetched_at, quality_epoch FROM quota_samples WHERE event_key = (SELECT event_key FROM quota_samples ORDER BY rowid DESC LIMIT 1);
                """);
            if (random.Next(3) == 0) _pending.Add(key);
            else await DecideAsync(key, "accepted");
        }

        public async Task<string> PendingAsync(DateTimeOffset at, double used)
        {
            Last = "pending reading";
            var key = Key("pending");
            await InsertRawAsync(key, at.UtcDateTime.ToString("O"), 1, used);
            _pending.Add(key);
            return key;
        }

        public async Task DecideAsync(string key, string state)
        {
            Last = state;
            _pending.Remove(key);
            await ExecuteAsync($"UPDATE quota_sample_admissions SET admission_state='{state}', reason_code='legacy_current_v12', decided_at=created_at WHERE event_key='{key}';");
        }

        public Task InsertRawAsync(string key, string at, int epoch, double used = 40) => ExecuteAsync(FormattableString.Invariant($"""
            INSERT INTO quota_samples(event_key, provider, session_id, observed_at, window_name, used_percent, window_minutes, resets_at, plan_type, provenance, source, quality_epoch)
            VALUES ('{key}', 'codex', 'session-0', '{at}', 'primary', {used}, 300, NULL, 'pro', 'OfficialLive', 'codex_jsonl', {epoch});
            """));

        public async Task BackupAsync()
        {
            await ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            SqliteConnection.ClearAllPools();
            File.Copy(Path, Path + ".backup");
        }

        public async Task RestoreAsync()
        {
            await ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            SqliteConnection.ClearAllPools();
            File.Copy(Path + ".backup", Path, overwrite: true);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var db = new SqliteConnection($"Data Source={Path};Pooling=False");
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> CountAsync(string sql)
        {
            await using var db = new SqliteConnection($"Data Source={Path};Pooling=False");
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            return (long)(await command.ExecuteScalarAsync())!;
        }

        private string Key(string kind) => $"{kind}-{++_next:D5}";
    }
}
