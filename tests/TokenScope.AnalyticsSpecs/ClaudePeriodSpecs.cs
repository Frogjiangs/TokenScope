using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Monitoring;
using TokenScope.Core.T3Code;

/// <summary>What the accounts of the Claude page used, with what belongs to none, is what the overview says of Claude.</summary>
internal static class ClaudePeriodSpecs
{
    private static readonly string[] Keys = ["today", "yesterday", "7d", "30d"];
    // After the clocks went back, after they went forward, just past midnight, and an ordinary afternoon.
    private static readonly (string Zone, DateTimeOffset At)[] Moments =
    [
        ("America/New_York", new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero)),
        ("America/New_York", new(2026, 3, 9, 15, 0, 0, TimeSpan.Zero)),
        ("America/New_York", new(2026, 12, 22, 5, 0, 30, TimeSpan.Zero)),
        ("Asia/Shanghai", new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero))
    ];

    public static async Task AccountsAddUpToTheOverviewAsync()
    {
        var wrong = new List<string>();
        foreach (var (zone, at) in Moments)
            await WithLedgerAsync(at, async (store, root) =>
            {
                var used = await FillAsync(store, root, at, TimeZoneInfo.FindSystemTimeZoneById(zone));
                var overview = (await OverviewAsync(store, () => Read(at), at, zone)).ToDictionary(period => period.Period);
                var service = new ClaudeCodeAnalyticsService(store, () => Read(at), root);
                var all = await service.GetOverviewAsync(at, tz: zone);
                var accounts = new List<ClaudeCodeOverview>();
                foreach (var row in all.AccountModels) accounts.Add(await service.GetOverviewAsync(at, accountScope: row.AccountKey, tz: zone));
                Expect(accounts.Count == 3 && accounts.Any(page => page.AccountScope == "unassigned"), "The ledger has two accounts and responses of none.");

                void Same(string what, long page, string period)
                {
                    if (page != overview[period].Exact) wrong.Add($"{zone} {at:MM-dd HH:mm}: {what} {page}, the overview {overview[period].Exact}");
                }
                // The responses of the conversations and the calls beside them, added up by hand.
                foreach (var key in Keys.Append("48h"))
                    Same(key + " by hand", used.Where(call => call.At >= overview[key].From && call.At < overview[key].To).Sum(call => call.Tokens), key);
                foreach (var key in Keys)
                {
                    long Of(ClaudeCodeOverview page) => page.Periods.Single(period => period.Key == key).Totals.TotalTokens;
                    Same(key + " of the accounts together", accounts.Sum(Of), key);
                    Same(key + " of everybody", Of(all), key);
                    // Whichever account is chosen, its page names the whole and what belongs to nobody.
                    var nobody = Of(accounts.Single(page => page.AccountScope == "unassigned"));
                    foreach (var period in accounts.Append(all).Select(page => page.Periods.Single(period => period.Key == key)))
                    {
                        Same(key + " named beside an account", period.AllTokens, key);
                        if (period.UnassignedTokens != nobody) wrong.Add($"{key}: {period.UnassignedTokens} named as unassigned, {nobody} are");
                    }
                }
                Same("48h of the accounts together", accounts.Sum(page => page.Rolling48HoursExact!.Totals!.TotalTokens), "48h");
                Same("30d by account", all.AccountModels.Sum(row => row.Totals.TotalTokens), "30d");
                Same("30d by model", all.Models.Sum(row => row.Totals.TotalTokens), "30d");
                Same("7d by model", all.ObservedRates7d.Sum(row => row.Tokens), "7d");
                var cards = await ClaudeSchemeBService.ProjectAsync(store, Read(at), null, at, default);
                // A card says today and the last two days of its account from one reading.
                await using var db = new SqliteConnection(ClaudeSchemeBService.CreateReadOnlyConnectionString(store.DatabasePath));
                await db.OpenAsync();
                await using var tx = db.BeginTransaction(deferred: true);
                var side = (await store.Side.ReadAsync(default)).All;
                foreach (var page in accounts.Where(page => page.AccountScope != "unassigned"))
                {
                    var card = await ClaudeCodeStore.ReadSchemeBUsageAsync(db, tx, at, page.AccountScope!, at, [], default,
                        TimeZoneInfo.FindSystemTimeZoneById(zone), side);
                    long day = page.Periods.Single(period => period.Key == "today").Totals.TotalTokens;
                    if (day == 0 || card.Models.Sum(model => model.Today) != day || card.Models.Any(model => model.Today > model.Exact))
                        wrong.Add($"{zone} {at:MM-dd HH:mm}: today on the card {card.Models.Sum(model => model.Today)}, on its page {day}");
                    if ((card.Models.Sum(model => model.Side), card.Models.Sum(model => model.SideUsd)) != (page.Rolling48HoursExact!.Side!.Tokens, page.Rolling48HoursExact.Side.CostUsd))
                        wrong.Add($"{zone} {at:MM-dd HH:mm}: side calls on the card {card.Models.Sum(model => model.Side)}, on its page {page.Rolling48HoursExact.Side.Tokens}");
                }
                Same("48h of the account cards", cards.Accounts.Sum(account => account.Exact48h ?? 0) + cards.Unassigned48h!.Value + cards.OtherAssigned48h!.Value, "48h");
            });
        Expect(wrong.Count == 0, "The Claude page and the overview count differently:\n  " + string.Join("\n  ", wrong));
    }

    public static async Task UnreadLogsMakeTheLastTwoDaysPartialEverywhereAsync()
    {
        var at = Moments[3].At;
        static ClaudeRootStatus Folder(string state, int skipped = 0) =>
            new("folder", "c", "c/projects", [], false, state, 0, 0, 0, 0, 0, skipped, null);
        var states = new (string Name, ClaudeCodeCollectorStatus Status, bool Partial)[]
        {
            ("everything read", Read(at), false),
            // Nothing was ever written there, so nothing is missing.
            ("a folder that does not exist", Read(at) with { Roots = [Folder("missing")] }, false),
            ("a folder that cannot be read", Read(at) with { Roots = [Folder("unreadable")] }, true),
            ("folders too deep to follow", Read(at) with { Roots = [Folder("ok", 2)] }, true),
            ("a listed folder that is refused", Read(at) with { DiscoveryIssues = ["refused"] }, true),
            ("a first pass", Read(at) with { TranscriptScanPending = true }, true),
            ("a failed pass", Read(at) with { LastError = "failed" }, true),
            ("a collector that stopped", Read(at) with { State = "stopped" }, true)
        };
        await WithLedgerAsync(at, async (store, root) =>
        {
            await FillAsync(store, root, at, TimeZoneInfo.Utc);
            var wrong = new List<string>();
            foreach (var (name, status, partial) in states)
            {
                var overview = (await OverviewAsync(store, () => status, at, "UTC")).Single(period => period.Period == "48h");
                var page = (await new ClaudeCodeAnalyticsService(store, () => status, root).GetOverviewAsync(at)).Rolling48HoursExact!;
                if (overview.Coverage != (partial ? "partial" : "complete")) wrong.Add($"{name}: the overview says {overview.Coverage}");
                if (page.Status != (partial ? "partial" : "observed")) wrong.Add($"{name}: the Claude page says {page.Status}");
            }
            Expect(wrong.Count == 0, "The last 48 hours are marked differently:\n  " + string.Join("\n  ", wrong));
        });
    }

    private static ClaudeCodeCollectorStatus Read(DateTimeOffset at) => new("watching", [], 1, at, at, 1, null);

    private static async Task<OverviewPeriod[]> OverviewAsync(ClaudeCodeStore store, Func<ClaudeCodeCollectorStatus> status, DateTimeOffset at, string zone)
    {
        var service = new T3CodeAnalyticsService([]);
        service.AttachClaudeLedger(store, status);
        try
        {
            var ledger = await service.ReadClaudePassAsync(at.AddDays(1), new RuntimeOperationMetrics(), default);
            return new OverviewProjection().Build(new("bootstrap", TimeZoneInfo.FindSystemTimeZoneById(zone)), at, OverviewLedger.Missing, ledger,
                new([], true), new([], [])).Anthropic.Usage;
        }
        finally { service.CloseClaudePass(); }
    }

    // One response just before and one right at every instant where some way of counting could begin or end, and a call
    // Claude Code made on its own at the same moments.
    private static async Task<List<(DateTimeOffset At, long Tokens)>> FillAsync(ClaudeCodeStore store, string root, DateTimeOffset at, TimeZoneInfo zone)
    {
        var date = TimeZoneInfo.ConvertTime(at, zone).Date;
        var edges = new[] { 0, -1, -2, -6, -7, -29, -30 }.Select(day => new DateTimeOffset(date.AddDays(day), zone.GetUtcOffset(date.AddDays(day))))
            .Concat(new[] { 1, 24, 48, 24 * 7, 24 * 30 }.Select(hours => at.AddHours(-hours))).Append(at);
        var times = edges.SelectMany(edge => new[] { edge.AddMinutes(-30), edge.AddMilliseconds(-1), edge }).ToArray();
        string?[] owners = [new('a', 16), new('b', 16), null];
        for (var n = 0; n < owners.Length; n++)
        {
            var session = "s" + n;
            var records = times.Select((time, i) => new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, session, time)
            {
                MessageKey = $"{session}-{i}", RecordUuid = $"line-{session}-{i}", Model = i % 2 == 0 ? "claude-opus-5-6" : "claude-sonnet-5-6",
                InputTokens = 1 + i * 100 + n, OutputTokens = 7, CacheReadTokens = 3, CacheWrite5mTokens = 2
            }).OrderBy(record => record.Timestamp);
            ClaudeTranscriptRecord[] owner = owners[n] is { } key ? [new(ClaudeTranscriptKind.SessionOwner, session, null) { OwnerAccount = key }] : [];
            await store.ApplyAsync(Path.Combine(root, session + ".jsonl"), session, "p", false, [.. owner, .. records], 1, 1, at);
        }
        await store.RefreshAttributionAsync(new ClaudeAttributionOptions(false), 1_000, default);

        await new ClaudeQuotaSignalStore(store.DatabasePath).InitializeAsync();
        var used = new List<(DateTimeOffset, long)>();
        await using var db = new SqliteConnection($"Data Source={store.DatabasePath}");
        await db.OpenAsync();
        await using var tx = db.BeginTransaction();
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO cc_side_calls (call_key, root_kind, session_key, observed_at, plugin, source, model, recorded_at)
            VALUES ($key, 't3:one', $session, $sent, $plugin, $source, $model, $sent);
            INSERT INTO cc_side_call_usage (call_key, completed_at, answered, input_tokens, output_tokens, cache_write_5m_tokens,
                cache_write_1h_tokens, cache_read_tokens, web_search_requests, recorded_at)
            VALUES ($key, $at, 1, $input, 5, 11, 13, 17, $searches, $at);
            INSERT INTO claude_signal_decisions (event_key, account_key, basis, reason, series_check, rule_version, recorded_at)
            VALUES ($key, $account, 'made up', $reason, 'none', 'made up', $at);
            """;
        for (var n = 0; n < owners.Length; n++)
            for (var i = 0; i < times.Length; i++)
            {
                used.Add((times[i], 1 + i * 100 + n + 7 + 3 + 2));
                used.Add((times[i], 1_000_000 + i * 1_000 + n + 5 + 11 + 13 + 17));
                command.Parameters.Clear();
                foreach (var (name, value) in new (string, object?)[]
                         {
                             ("$key", $"call-{n}-{i}"), ("$session", "side" + n), ("$sent", ClaudeCodeStore.Format(times[i].AddSeconds(-2))),
                             ("$at", ClaudeCodeStore.Format(times[i])), ("$plugin", i % 3 == 0 ? "cache-keepwarm" : null),
                             ("$source", (i % 3) switch { 0 => "fork", 1 => "compact", _ => "WebSearch" }), ("$searches", i % 3 == 2 ? 1 : 0),
                             ("$model", i % 2 == 0 ? "claude-opus-5-6" : "claude-haiku-5-5"), ("$input", 1_000_000 + i * 1_000 + n),
                             ("$account", owners[n]?[..10]), ("$reason", owners[n] is null ? "nobody known" : null)
                         })
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            }
        await tx.CommitAsync();
        return used;
    }

    private static async Task WithLedgerAsync(DateTimeOffset at, Func<ClaudeCodeStore, string, Task> test)
    {
        var root = Directory.CreateTempSubdirectory("ts-claude-days-");
        try
        {
            var store = new ClaudeCodeStore(Path.Combine(root.FullName, "claude.db"));
            await store.InitializeAsync();
            await test(store, root.FullName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
