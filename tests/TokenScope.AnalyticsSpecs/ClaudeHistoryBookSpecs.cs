using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using static TokenScope.Core.ClaudeCode.ClaudeQuotaScopes;

/// <summary>
/// A Claude history answered from the kept readings must be the history a full read shows at the same
/// moment, whatever was recorded, resolved to another account or restored in between.
/// </summary>
internal static class ClaudeHistoryBookSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 21, 7, 0, 120, TimeSpan.Zero);
    private const string Organization = "aaaaaaaaaa", Personal = "bbbbbbbbbb";
    private static readonly string[] Orgs = ["1111111111", "2222222222"];

    public static async Task RandomLedgerAsync()
    {
        var (followed, built) = (0, 0);
        var histories = await RandomSeeds.RunAsync("Claude quota readings", 6, seed =>
            WithLedgerAsync(async ledger =>
            {
                var random = new Random(unchecked(seed * 104_729));
                await ledger.RecordAsync(random, [.. Enumerable.Range(0, 50).Select(_ => ledger.Now.AddMinutes(-random.Next(0, 3 * 24 * 60)))]);
                ledger.Resolve(random);
                for (var step = 0; step < 110; step++)
                {
                    await ledger.RecordAsync(random, [.. Enumerable.Range(0, random.Next(4)).Select(_ =>
                        ledger.Now.AddMilliseconds(-random.NextInt64(-3 * 60_000L, random.Next(6) == 0 ? 9L * 86_400_000 : 200_000)))]);
                    // The accounts are worked out a little later, and now and then differently than before.
                    if (random.Next(3) != 0) ledger.Resolve(random);
                    ledger.Now += random.Next(20) == 0 ? TimeSpan.FromMinutes(random.Next(30, 900)) : TimeSpan.FromTicks(random.NextInt64(1_000_000, 900_000_000));
                    var days = random.Next(12) switch { 0 => 7, 1 => 2, 2 => 30, _ => 1 };
                    var limit = random.Next(4) switch { 0 => random.Next(1, 12), 1 => 2_001, _ => 50_001 };
                    await SameAsFullAsync(ledger, days, limit, $"seed {seed}, step {step}");
                }
                Interlocked.Add(ref followed, ledger.Store.HistoryBookCounts.Followed);
                Interlocked.Add(ref built, ledger.Store.HistoryBookCounts.Built);
            }));
        Expect(followed > histories * 80 && built < histories * 16, $"The kept readings were hardly used: {followed} followed, {built} built.");
        Console.WriteLine($"PASS kept Claude readings equal a full read ({followed} followed, {built} built)");
    }

    public static async Task OnlyNewRowsAreReadAsync() => await WithLedgerAsync(async ledger =>
    {
        var random = new Random(5);
        await ledger.RecordAsync(random, [.. Enumerable.Range(0, 400).Select(n => ledger.Now.AddMinutes(-3 * n - 1))]);
        ledger.Resolve(random);
        await SameAsFullAsync(ledger, 1, 50_001, "first read");
        var rows = ledger.Store.HistoryBookCounts.Rows;
        Expect(rows > 700, $"The first read took {rows} rows.");
        for (var n = 0; n < 10; n++)
        {
            ledger.Now += TimeSpan.FromSeconds(2);
            await SameAsFullAsync(ledger, 1, 50_001, "nothing new");
        }
        Expect(ledger.Store.HistoryBookCounts.Rows == rows, "Readings were read again without a new one.");
        var written = await ledger.RecordAsync(random, ledger.Now.AddSeconds(-1), ledger.Now.AddHours(-20));
        await SameAsFullAsync(ledger, 1, 50_001, "one new and one late observation, not resolved yet");
        Expect(ledger.Store.HistoryBookCounts.Rows - rows == written, $"{written} new readings read {ledger.Store.HistoryBookCounts.Rows - rows} rows.");
        // Another owner of old readings costs no read at all.
        ledger.Resolve(random);
        await SameAsFullAsync(ledger, 1, 50_001, "resolved");
        ledger.SwapOwners();
        await SameAsFullAsync(ledger, 1, 50_001, "all readings changed their owner");
        Expect(ledger.Store.HistoryBookCounts is { Built: 1 } counts && counts.Rows - rows == written, "A decision read rows again.");
        Console.WriteLine($"PASS kept Claude readings read only new rows ({rows} at first, then {written})");
    });

    // The database compares times the way it stores them, in whole milliseconds. The clock of a query is finer.
    public static async Task RangeEndsWithinAMillisecondAsync() => await WithLedgerAsync(async ledger =>
    {
        var (random, to) = (new Random(7), ledger.Now);
        var from = to.AddDays(-1);
        ledger.Now += TimeSpan.FromTicks(4_321);
        await ledger.RecordAsync(random, [.. Enumerable.Range(0, 80).Select(n => (n % 2 == 0 ? from : to).AddMilliseconds(n / 2 % 3 - 1))]);
        ledger.Resolve(random);
        await SameAsFullAsync(ledger, 1, 50_001, "readings at both ends of the range");
        Expect(ledger.Store.HistoryBookCounts is { Built: 1 }, "The kept readings were not used.");
        Console.WriteLine("PASS kept Claude readings end where the database ends them");
    });

    public static async Task UnprovableLedgerIsReadInFullAsync()
    {
        async Task Case(string name, Func<Ledger, Random, Task> change, bool usable = true, Func<Ledger, Random, Task>? seen = null) =>
            await WithLedgerAsync(async ledger =>
            {
                var random = new Random(29);
                await ledger.RecordAsync(random, [.. Enumerable.Range(0, 60).Select(_ => ledger.Now.AddMinutes(-random.Next(0, 24 * 60)))]);
                ledger.Resolve(random);
                await SameAsFullAsync(ledger, 1, 50_001, name + ", first read");
                if (seen is not null) await seen(ledger, random);
                await ledger.RecordAsync(random, ledger.Now.AddMinutes(-1));
                ledger.Resolve(random);
                await SameAsFullAsync(ledger, 1, 50_001, name + ", followed");
                Expect(ledger.Store.HistoryBookCounts is { Built: 1, Followed: 1 }, $"{name}: a new reading was not followed.");
                await change(ledger, random);
                ledger.Resolve(random);
                await SameAsFullAsync(ledger, 1, 50_001, name);
                Expect(ledger.Store.HistoryBookCounts is { Followed: 1 } counts && counts.Built == (usable ? 2 : 1), $"{name}: {ledger.Store.HistoryBookCounts}.");
                await ledger.RecordAsync(random, ledger.Now.AddMinutes(-2));
                ledger.Resolve(random);
                await SameAsFullAsync(ledger, 1, 50_001, name + ", afterwards");
            });

        await Case("a compacted database", (ledger, _) => ledger.ExecuteAsync("VACUUM;"));
        await Case("an older copy is restored", (ledger, _) => ledger.RestoreAsync(), seen: (ledger, _) => ledger.BackupAsync());
        await Case("a restored copy has recorded other readings since",
            async (ledger, random) => { await ledger.RestoreAsync(); await ledger.RecordAsync(random, [.. Enumerable.Range(3, 9).Select(n => ledger.Now.AddMinutes(-n))]); },
            seen: (ledger, _) => ledger.BackupAsync());
        // Without its triggers the ledger proves nothing, not even after an old row was rewritten.
        await Case("a trigger was removed", (ledger, _) => ledger.ExecuteAsync(
            "DROP TRIGGER cc_quota_readings_append_only_update; UPDATE cc_quota_readings SET used_percent = 33.5;"), usable: false);
        await Case("a trigger no longer refuses", (ledger, _) => ledger.ExecuteAsync("""
            DROP TRIGGER cc_quota_observations_append_only_update;
            CREATE TRIGGER cc_quota_observations_append_only_update BEFORE UPDATE ON cc_quota_observations BEGIN SELECT 1; END;
            UPDATE cc_quota_observations SET plan_type = 'other';
            """), usable: false);
        await Case("a reading without its observation", (ledger, _) => ledger.ExecuteAsync($"""
            INSERT INTO cc_quota_readings(reading_key, observation_key, source, observed_at, window_key, limit_scope, used_percent, value_scale)
            VALUES ('orphan', 'nobody', 't3_provider_log', '{ClaudeQuotaSignalKeys.Format(ledger.Now.AddMinutes(-5))}', 'five_hour', 'five_hour', 12, '0_1');
            """), usable: false);
        // Both are times, but their order as texts is not the order of the others.
        foreach (var form in new[] { "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.fffffff" })
            await Case("a reading with its time as " + form, (ledger, _) => ledger.ExecuteAsync($"""
                INSERT INTO cc_quota_readings(reading_key, observation_key, source, observed_at, window_key, limit_scope, used_percent, value_scale)
                SELECT 'odd', observation_key, source, '{ledger.Now.AddMinutes(-5).ToString(form)}Z', 'odd', 'five_hour', 12, '0_1' FROM cc_quota_observations LIMIT 1;
                """), usable: false);
        Console.WriteLine("PASS Claude readings the ledger cannot prove are read in full");
    }

    // The same moment through the kept readings and through a full read. The latter is shown by the code
    // that showed it before.
    private static async Task SameAsFullAsync(Ledger ledger, int days, int limit, string when)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ledger.Path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        var (from, to) = (ledger.Now.AddDays(-days), ledger.Now);
        var full = await ClaudeQuotaSignalStore.ReadHistoriesAsync(connection, transaction, Organization, Personal, from, to, limit, ledger.Decisions, default);
        var kept = await ledger.Store.ReadHistoryAsync(connection, transaction, Organization, Personal, from, to, limit, ledger.Decisions, default);
        foreach (var account in new[] { Organization, Personal })
            foreach (var identity in new[] { new ClaudeAccountIdentityMap("verified", account, Orgs[0], "max", "tier-1"), new ClaudeAccountIdentityMap("unlinked") })
            {
                var expected = PreviousHistory(full[account], "scope-" + account, identity, limit - 1);
                var actual = ClaudeSchemeBService.History(kept[account], "scope-" + account, identity, limit - 1);
                if (expected.SequenceEqual(actual)) continue;
                var at = expected.Zip(actual).TakeWhile(pair => pair.First == pair.Second).Count();
                throw new InvalidOperationException($"{when}, {days} days, limit {limit}: {expected.Length} and {actual.Length} readings differ at {at}.\n"
                    + $"full {expected.ElementAtOrDefault(at)}\nkept {actual.ElementAtOrDefault(at)}");
            }
    }

    // Word for word as it was, from the complete rows.
    private static ClaudeSchemeBReading[] PreviousHistory(IReadOnlyList<ClaudeQuotaSignalRow> newest, string scope,
        ClaudeAccountIdentityMap identity, int limit)
    {
        static string Opaque(object value) => ClaudeQuotaSignalKeys.Digest(JsonSerializer.Serialize(value))[..24];
        static string PoolKey(string accountScope, string scope, string window) =>
            Opaque(new[] { accountScope, scope, scope is FiveHour or WeeklyAll ? scope : window });
        var rows = ClaudeQuotaSignalReader.Classify(newest).Select(view =>
        {
            var r = view.Reading;
            var same = r.OrgHash == identity.OrgKey && (r.PlanType is null || r.PlanType == identity.Plan)
                && (r.RateLimitTier is null || r.RateLimitTier == identity.Tier);
            var segment = same ? scope : Opaque(new { scope, r.OrgHash, r.PlanType, r.RateLimitTier });
            var value = r.UsedPercent is >= 0 and <= 100 ? r.UsedPercent : null;
            var state = view.Quarantined ? "conflict" : r.IsActive == false ? "inactive"
                : value is null ? "missing_percent" : "observed";
            return new ClaudeSchemeBReading(PoolKey(segment, r.LimitScope, r.WindowKey), r.LimitScope, r.Source,
                r.ObservedAt, r.ResetsAt, view.Quarantined ? null : value, state);
        }).ToArray();
        var conflicts = rows.GroupBy(r => (r.PoolKey, r.ObservedAt, r.Source))
            .Where(g => g.Select(r => (r.ResetAt, r.UsedPercent, r.State)).Distinct().Skip(1).Any())
            .Select(g => g.Key).ToHashSet();
        return rows.Take(limit).Reverse().Select(r => conflicts.Contains((r.PoolKey, r.ObservedAt, r.Source))
            ? r with { State = "conflict", UsedPercent = null } : r).ToArray();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task WithLedgerAsync(Func<Ledger, Task> run)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tokenscope-claude-book", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ledger = new Ledger(System.IO.Path.Combine(root, "claude-code.db"));
            await ledger.Store.InitializeAsync();
            // As the application runs it.
            await ledger.ExecuteAsync("PRAGMA journal_mode=WAL;");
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
        private static readonly string[] Windows = ["five_hour", "limit:session", "weekly_all", "limit:weekly_all", "limit:weekly_scoped:opus", "limit:weekly_scoped:fable"];
        private readonly Dictionary<string, (string? Account, string? Org)> _owners = [];
        private readonly List<(string Key, DateTimeOffset At)> _observations = [];
        private readonly HashSet<string> _unresolved = [];
        private int _next;
        public string Path { get; } = path;
        public ClaudeQuotaSignalStore Store { get; } = new(path);
        public DateTimeOffset Now { get; set; } = Start;
        /// <summary>Replaced as a whole when anything in it changes, as the resolver does.</summary>
        public IReadOnlyDictionary<string, ClaudeSignalResolution> Decisions { get; private set; } = new Dictionary<string, ClaudeSignalResolution>();

        /// <summary>One write with an observation for each time. Returns the number of readings in it.</summary>
        public async Task<int> RecordAsync(Random random, params DateTimeOffset[] times)
        {
            if (times.Length == 0) return 0;
            return (await Store.InsertAsync([.. times.Select(at => Observe(random, at))])).Readings;
        }

        private ClaudeQuotaRecord Observe(Random random, DateTimeOffset at)
        {
            // Two sources, and now and then two observations of one source, can speak of the same moment.
            if (_observations.Count > 0 && random.Next(7) == 0) at = _observations[random.Next(_observations.Count)].At;
            at = new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
            var key = ClaudeQuotaSignalKeys.Digest("observation " + ++_next);
            var source = random.Next(3) switch { 0 => ClaudeQuotaSources.ClaudeConfigCache, 1 => ClaudeQuotaSources.T3SeedCsv, _ => ClaudeQuotaSources.T3ProviderLog };
            var observation = new ClaudeQuotaObservation(key, source, null, null, at, at.ToString("O"), at.AddSeconds(3), "i" + random.Next(3), null, null,
                random.Next(3) == 0 ? null : Orgs[random.Next(2)], "none", null, random.Next(3) switch { 0 => null, 1 => "max", _ => "team" },
                random.Next(3) switch { 0 => null, 1 => "tier-1", _ => "tier-2" }, null, null, null, null, null, null, null, null);
            var readings = Windows.OrderBy(_ => random.Next()).Take(random.Next(1, 5)).Select(window => new ClaudeQuotaReading(
                ClaudeQuotaSignalKeys.ReadingKey(key, window), key, source, at, null, window, Normalize(window), null,
                random.Next(12) switch { 0 => null, 1 => 101, 2 => -1, _ => random.Next(0, 4) * 25 }, null, "0_1", null, null, null, null,
                random.Next(9) switch { 0 => null, 1 => at.AddHours(5), _ => new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour / 5 * 5, 0, 0, TimeSpan.Zero).AddHours(5) }, null, null,
                random.Next(4) switch { 0 => null, 1 => false, _ => true }, null)).ToArray();
            _observations.Add((key, at));
            _unresolved.Add(key);
            return new(observation, readings);
        }

        public void Resolve(Random random)
        {
            foreach (var key in _unresolved) _owners[key] = Owner();
            _unresolved.Clear();
            for (var n = random.Next(4) == 0 ? random.Next(1, 6) : 0; n > 0 && _observations.Count > 0; n--)
                _owners[_observations[random.Next(_observations.Count)].Key] = Owner();
            Publish();

            (string?, string?) Owner() => random.Next(8) switch
            {
                0 => (null, null), 1 => ("cccccccccc", Orgs[0]), 2 => (Organization, null),
                < 6 => (Organization, Orgs[random.Next(9) == 0 ? 1 : 0]), _ => (Personal, Orgs[1])
            };
        }

        public void SwapOwners()
        {
            foreach (var (key, (account, org)) in _owners.ToArray())
                _owners[key] = (account == Organization ? Personal : account == Personal ? Organization : account, org);
            Publish();
        }

        private void Publish() => Decisions = _owners.ToDictionary(pair => pair.Key, pair => pair.Value.Account is null
            ? ClaudeSignalResolution.Isolate("unlinked_instance")
            // Some are kept apart although their account is known.
            : new ClaudeSignalResolution(pair.Value.Account, pair.Value.Org, "instance_at_event_time", pair.Key[0] == '7' ? "phase_conflict" : null, "reference"));

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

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
    }
}
