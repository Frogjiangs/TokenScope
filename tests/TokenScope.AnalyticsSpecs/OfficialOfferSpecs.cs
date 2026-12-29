using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

// A published offer changes what a percent is worth from one moment to the next. All ledgers here are made up: one step is
// one point of the meter in five minutes, and what it cost is one call of Opus 5.6 in the middle of it.
internal static class OfficialOfferSpecs
{
    private const string Account = "aaaaaaaaaa", Opus = "claude-opus-5-6", Fable = "claude-fable-5-2";
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 19, 0, 0, TimeSpan.Zero), End = new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task WithOffersAsync(OfficialOffer[] table, Func<Task> run)
    {
        var before = OfficialOffers.Table;
        OfficialOffers.Table = table;
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        try { await run(); }
        finally
        {
            OfficialOffers.Table = before;
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
        }
    }

    private sealed class Ledger : IAsyncDisposable
    {
        private int _calls;
        public required SqliteConnection Db { get; init; }
        public string Scope { get; init; } = "weekly_all";
        private TimeSpan Length => Scope == "five_hour" ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7);

        public static async Task<Ledger> OpenAsync(string? plan, string scope = "weekly_all")
        {
            // By its name a second connection finds it too, as the reader in the background needs.
            var db = new SqliteConnection($"Data Source=offer-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
            var ledger = new Ledger { Db = db, Scope = scope };
            await db.OpenAsync();
            await ledger.RunAsync("""
                CREATE TABLE cc_messages(message_key TEXT PRIMARY KEY, observed_at TEXT, model TEXT, input_tokens INTEGER,
                    output_tokens INTEGER, cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER, cache_read_tokens INTEGER, speed TEXT);
                CREATE TABLE cc_message_attribution(message_key TEXT PRIMARY KEY, account TEXT);
                CREATE TABLE cc_quota_readings(account_hash TEXT, limit_scope TEXT, is_active INTEGER, observed_at TEXT, used_percent REAL, resets_at TEXT);
                CREATE TABLE cc_quota_observations(source TEXT, account_hash TEXT, plan_type TEXT, observed_at TEXT);
                INSERT INTO cc_quota_observations VALUES('claude_config_cache','aaaaaaaaaa',$plan,'2026-12-01T00:00:00.000Z');
                """, ("$plan", (object?)plan ?? DBNull.Value));
            return ledger;
        }

        private async Task RunAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var c = Db.CreateCommand();
            c.CommandText = sql;
            foreach (var (name, value) in values) c.Parameters.AddWithValue(name, value);
            await c.ExecuteNonQueryAsync();
        }

        public Task ReadAsync(DateTimeOffset at, double used, DateTimeOffset reset) =>
            RunAsync("INSERT INTO cc_quota_readings VALUES('aaaaaaaaaa',$scope,1,$at,$used,$reset);", ("$scope", Scope),
                ("$at", ClaudeCodeStore.Format(at)), ("$used", used), ("$reset", ClaudeCodeStore.Format(reset)));

        public Task PlanAsync(string plan, DateTimeOffset at) => RunAsync("INSERT INTO cc_quota_observations VALUES('claude_config_cache','aaaaaaaaaa',$plan,$at);",
            ("$plan", plan), ("$at", ClaudeCodeStore.Format(at)));

        public async Task PayAsync(DateTimeOffset at, decimal usd, string model = Opus)
        {
            var key = "c" + _calls++;
            await RunAsync("INSERT INTO cc_messages VALUES($key,$at,$model,0,$output,0,0,0,NULL); INSERT INTO cc_message_attribution VALUES($key,'aaaaaaaaaa001122');",
                ("$key", key), ("$at", ClaudeCodeStore.Format(at)), ("$model", model), ("$output", (long)(usd * 1_000_000m / (model == Fable ? 40m : 20m))));
        }

        /// <summary>One round: from its first reading on, so many points, each for this money.</summary>
        public async Task RoundAsync(DateTimeOffset from, int points, decimal usd, string model = Opus)
        {
            for (var i = 0; i <= points; i++)
            {
                await ReadAsync(from.AddMinutes(5 * i), i, from + Length);
                if (i > 0) await PayAsync(from.AddMinutes(5 * i - 2), usd, model);
            }
        }

        public async Task<OverviewHeroEstimates.ClaudePoolCalibration> CalibrateAsync(DateTimeOffset at) =>
            (await OverviewHeroEstimates.CalibrateClaudePoolUsdAsync(Db, Account, Scope, 60, default)).InForce(at);

        public async Task<decimal?> KeptAsync(DateTimeOffset at) => (await OverviewHeroEstimates.CalibrateClaudePoolUsdKeptAsync(
            Db, Account, "scope", Scope, 60, default, at)).InForce(at).StandardRoundUsd;

        // The service has just begun: nothing is remembered.
        public async Task<decimal?> WorthAsync(DateTimeOffset at)
        {
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            return (await CalibrateAsync(at)).StandardRoundUsd;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    // The table is in UTC. The page of Anthropic says 11am and 4pm Pacific Time.
    public static Task TimesAsync()
    {
        var pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var offer = OfficialOffers.Published.Single();
        Check(TimeZoneInfo.ConvertTime(offer.From, pacific).DateTime == new DateTime(2026, 12, 21, 11, 0, 0)
            && TimeZoneInfo.ConvertTime(offer.Until, pacific).DateTime == new DateTime(2027, 1, 3, 16, 0, 0),
            "The offer does not begin and end when its page says.");
        // An offer over the night in which the clocks go back is as long as its two instants say, whatever clock names them.
        var night = offer with { From = new(2026, 10, 31, 12, 0, 0, TimeSpan.FromHours(-7)), Until = new(2026, 11, 1, 12, 0, 0, TimeSpan.FromHours(-8)) };
        Check(OfficialOffers.Factor([night], new(2026, 11, 1, 19, 59, 59, TimeSpan.Zero)) == 2m
            && OfficialOffers.Factor([night], new(2026, 11, 1, 20, 0, 0, TimeSpan.Zero)) == 1m
            && OfficialOffers.Factor([night], new(2026, 11, 1, 14, 59, 59, TimeSpan.FromHours(-5))) == 2m
            && OfficialOffers.Factor([night], new(2026, 10, 31, 18, 59, 59, TimeSpan.Zero)) == 1m
            && OfficialOffers.Factor([night], new(2026, 10, 31, 19, 0, 0, TimeSpan.Zero)) == 2m,
            "The change of the clocks moved an edge.");
        return Task.CompletedTask;
    }

    public static Task TheSecondBeforeAndAfterAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        await using var max = await Ledger.OpenAsync("claude_max");
        await max.RoundAsync(Start.AddHours(-5), 8, 10m);
        Check(await max.WorthAsync(Start - Second) == 1000m, "The offer counted before it began.");
        Check(await max.WorthAsync(Start) == 2000m, "The first second of the offer still had the old worth.");
        Check(await max.WorthAsync(End - Second) == 2000m && await max.WorthAsync(End) == 1000m, "The offer did not end with its last second.");

        // All of what is known was measured during the offer: at its end it is worth half of it at once.
        await max.RoundAsync(Start.AddDays(3), 8, 20m);
        Check(await max.WorthAsync(End - Second) == 2000m, "What was measured during the offer is worth something else during it.");
        Check(await max.WorthAsync(End) == 1000m, "After the end the page still promised twice as much.");
        var left = await max.CalibrateAsync(End);
        Check(left.StandardLeftUsd == 600m, $"What is left was not of the same measure as the round: {left}.");
        // Fable was last used before the offer.
        await max.RoundAsync(Start.AddDays(-2), 8, 5m, Fable);
        Check((await max.CalibrateAsync(Start.AddDays(4))).FableRoundUsd == 1000m && (await max.CalibrateAsync(End)).FableRoundUsd == 500m,
            "A model that was not used during the offer kept its old worth.");
    });

    // What was used before the edge stays used. After it the meter goes at another pace, also within one step of it, and
    // the hour after the edge measures nothing: here it costs what it never did before.
    public static Task ARoundAcrossTheEdgeAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        foreach (var (edge, first, then) in new[] { (Start, 10m, 20m), (End, 20m, 10m) })
        {
            await using var one = await Ledger.OpenAsync("claude_max");
            await one.ReadAsync(Start.AddDays(-9), 0, Start.AddDays(-8));
            var reset = edge.AddDays(2);
            for (var i = -4; i <= 14; i++) await one.ReadAsync(edge.AddMinutes(10 * i + 5), 20 + i, reset);
            for (var i = -4; i < 14; i++) await one.PayAsync(edge.AddMinutes(10 * i + 9), i < -1 ? first : i < 6 ? 70m : then);
            var now = await one.WorthAsync(edge.AddHours(3));
            Check(now == then * 100, $"The round across {edge:u} is worth {now}, not {then * 100}.");
            Check(await one.WorthAsync(edge.AddHours(3) + (edge == Start ? End - Start : TimeSpan.Zero)) == 1000m, "Without the offer it is another worth than before it.");
        }
    });

    // On 2026-12-21 the meter changed half an hour after the hour that the page gives. The end can be late as well.
    public static Task ALateEdgeAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        foreach (var late in new[] { 0, 6 })
        {
            await using var one = await Ledger.OpenAsync("claude_max");
            await one.RoundAsync(Start.AddHours(-5), 8, 10m);
            await one.RoundAsync(Start.AddDays(3), 8, 20m);
            // One round over the end, five minutes for a point: at first still at the double worth.
            for (var i = -10; i <= 20; i++)
            {
                await one.ReadAsync(End.AddMinutes(5 * i), 10 + i, End.AddDays(2));
                if (i > -10) await one.PayAsync(End.AddMinutes(5 * i - 2), i <= late ? 20m : 10m);
            }
            Check(await one.WorthAsync(End.AddHours(3)) == 1000m, $"The meter ended the offer {5 * late} minutes late, and the round was worth {await one.WorthAsync(End.AddHours(3))}.");
        }
    });

    // Of an Enterprise plan the page says that some are left out. Its own meter tells.
    public static Task OnlyWhereTheMeterShowsItAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        await using var school = await Ledger.OpenAsync("claude_enterprise");
        await school.RoundAsync(Start.AddHours(-5), 8, 10m);
        Check(await school.WorthAsync(Start.AddHours(1)) == 1000m, "The offer was believed without any proof.");
        await school.RoundAsync(Start.AddHours(2), 8, 20m);
        Check(await school.WorthAsync(Start.AddHours(4)) == 2000m && await school.WorthAsync(End) == 1000m, "The meter had shown the offer, and it was not used.");

        // Another one for which nothing changed: what was measured during the offer is as good after it.
        await using var other = await Ledger.OpenAsync("claude_enterprise");
        await other.RoundAsync(Start.AddHours(-5), 8, 10m);
        await other.RoundAsync(Start.AddHours(2), 8, 11m);
        foreach (var at in new[] { Start.AddHours(4), End - Second, End })
            Check(await other.WorthAsync(at) == 1100m, $"An offer that the meter had disproved was used at {at:u}.");
        Check((await other.CalibrateAsync(End - Second)).Offers is { Length: 0 }, "The page would name an offer that does not count.");

        // Half of the stretches before the offer were dear. What lies in the middle of an even number is between two of them.
        await using var uneven = await Ledger.OpenAsync("claude_enterprise");
        await uneven.ReadAsync(Start.AddHours(-5), 0, Start.AddDays(6));
        for (var i = 1; i <= 6; i++)
        {
            await uneven.ReadAsync(Start.AddHours(-5).AddMinutes(5 * i), i, Start.AddDays(6));
            await uneven.PayAsync(Start.AddHours(-5).AddMinutes(5 * i - 2), i % 2 == 0 ? 15m : 5m);
        }
        await uneven.RoundAsync(Start.AddHours(2), 6, 20m);
        Check(await uneven.WorthAsync(End) == 1000m, $"Twice the middle of 5 and 15 was not taken for a proof: {await uneven.WorthAsync(End)}.");

        // Five stretches are not enough, on either side.
        foreach (var (before, during) in new[] { (5, 8), (8, 5) })
        {
            await using var few = await Ledger.OpenAsync("claude_enterprise");
            await few.RoundAsync(Start.AddHours(-5), before, 10m);
            await few.RoundAsync(Start.AddHours(2), during, 20m);
            Check((await few.CalibrateAsync(End - Second)).Offers is { Length: 0 }, $"{before} stretches before and {during} during it were taken for a proof.");
        }

        // The meter began half an hour later than announced. That does not disprove it.
        await using var late = await Ledger.OpenAsync("claude_enterprise");
        await late.RoundAsync(Start.AddHours(-5), 8, 10m);
        await late.RoundAsync(Start.AddMinutes(1), 6, 10m);
        await late.RoundAsync(Start.AddHours(1), 8, 20m);
        Check(await late.WorthAsync(End) == 1000m, "A late beginning hid the offer.");
    });

    // A limit that this computer first saw during the offer: a new computer, or an account that had used only its other limit
    // before. The offer asks when the account was created, and that is nearly always earlier.
    public static Task ALimitFirstSeenDuringItAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        foreach (var plan in new[] { "claude_pro", "claude_max", "claude_ultra", "claude_team" })
            foreach (var scope in new[] { "weekly_all", "five_hour" })
            {
                await using var fresh = await Ledger.OpenAsync(plan, scope);
                await fresh.RoundAsync(End.AddMinutes(-110), 8, 20m);
                foreach (var (at, worth) in new[] { (End - Second, 2000m), (End, 1000m) })
                    Check(await fresh.WorthAsync(at) == worth, $"{plan}, {scope}: {await fresh.WorthAsync(at)} at {at:u}, not {worth}.");
                // The same round goes on after the end.
                for (var i = 0; i <= 8; i++)
                {
                    var at = End.AddMinutes(70 + 5 * i);
                    await fresh.ReadAsync(at, 8 + i, End.AddMinutes(-110).AddHours(scope == "five_hour" ? 5 : 168));
                    if (i > 0) await fresh.PayAsync(at.AddMinutes(-2), 10m);
                    Check(await fresh.WorthAsync(at) == 1000m, $"{plan}, {scope}: {await fresh.WorthAsync(at)} after {i} more points at the usual rate.");
                }
            }
    });

    // It was an Enterprise seat without the offer, and took a listed plan when it was over.
    public static Task APlanTakenAfterwardsAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        await using var seat = await Ledger.OpenAsync("claude_enterprise");
        await seat.RoundAsync(Start.AddDays(-8), 8, 10m);
        await seat.RoundAsync(End.AddDays(-2), 8, 10m);
        Check(await seat.WorthAsync(End.AddHours(1)) == 1000m, "An offer that the meter had disproved was used.");
        await seat.PlanAsync("claude_max", End.AddHours(2));
        Check(await seat.WorthAsync(End.AddHours(3)) == 1000m, $"A plan taken after the end changed what was measured before: {await seat.WorthAsync(End.AddHours(3))}.");
    });

    public static Task OneOfferAfterAnotherAsync()
    {
        var second = End.AddDays(3);
        var first = OfficialOffers.Published[0];
        return WithOffersAsync([first, first with { From = End, Until = second, Factor = 3m, Source = "made up" }], async () =>
        {
            await using var one = await Ledger.OpenAsync("claude_enterprise");
            await one.RoundAsync(Start.AddHours(-5), 8, 10m);
            await one.RoundAsync(Start.AddHours(2), 8, 20m);
            await one.RoundAsync(End.AddHours(2), 8, 30m);
            foreach (var (at, worth) in new[] { (End.AddHours(4), 3000m), (second - Second, 3000m), (second, 1000m) })
                Check(await one.WorthAsync(at) == worth, $"Two offers in a row: {await one.WorthAsync(at)} at {at:u}, not {worth}.");
            await using var max = await Ledger.OpenAsync("claude_max");
            await max.RoundAsync(Start.AddHours(-5), 8, 10m);
            foreach (var (at, worth) in new[] { (Start - Second, 1000m), (Start, 2000m), (End - Second, 2000m), (End, 3000m), (second - Second, 3000m), (second, 1000m) })
                Check(await max.WorthAsync(at) == worth, $"Two offers in a row, no new data: {await max.WorthAsync(at)} at {at:u}, not {worth}.");
        });
    }

    // The kept figure is not read again at an edge, and the next answer is right all the same.
    public static Task KeptFiguresChangeAtTheEdgeAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        foreach (var (edge, before, after) in new[] { (Start, 1000m, 2000m), (End, 2000m, 1000m) })
        {
            await using var max = await Ledger.OpenAsync("claude_max");
            await max.RoundAsync(Start.AddHours(-5), 8, 10m);
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            Check(await max.KeptAsync(edge - Second) == before, "The figure was not worked out.");
            await using (var gone = max.Db.CreateCommand())
            {
                gone.CommandText = "DROP TABLE cc_messages;";
                await gone.ExecuteNonQueryAsync();
            }
            Check(await max.KeptAsync(edge) == after, $"The kept figure went on with the rate from before {edge:u}.");
            // The clock of a computer can also be set back over an edge.
            bool Other(int made, int at) => OfficialOffers.Between("claude", 10080, edge.AddSeconds(made), edge.AddSeconds(at));
            Check(Other(-10, 15) && Other(15, -10) && Other(-1, 0) && Other(0, -1) && !Other(5, 20) && !Other(20, 5) && !Other(-5, -20) && Other(100, 20),
                $"A figure from the other side of {edge:u} was taken for one of now.");
        }
    });

    // Only the meter can show it for this account. What was kept from before the beginning is worked out anew after it.
    public static Task AKeptFigureIsAskedAgainAfterTheBeginningAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        await using var school = await Ledger.OpenAsync("claude_enterprise");
        await school.RoundAsync(Start.AddHours(-5), 8, 10m);
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        Check(await school.KeptAsync(Start - Second) == 1000m, "The figure was not worked out.");
        await school.RoundAsync(Start.AddHours(2), 8, 20m);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (await school.KeptAsync(Start.AddHours(3)) != 2000m)
        {
            Check(clock.Elapsed < TimeSpan.FromSeconds(20), "The figure from before the beginning stayed.");
            await Task.Delay(20);
        }
    });

    // Of a listed plan the page says it. Usage that this computer has not seen does not make it untrue, nor does it switch
    // the offer on and off while the points come in.
    public static Task AListedPlanHoldsWhateverIsMissingAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        await using var max = await Ledger.OpenAsync("claude_max");
        await max.RoundAsync(Start.AddDays(-8), 8, 10m);
        await max.RoundAsync(Start.AddDays(-7), 8, 5m, Fable);
        var from = Start.AddDays(1);
        for (var i = 0; i <= 9; i++)
        {
            await max.ReadAsync(from.AddMinutes(5 * i), i, from.AddDays(7));
            if (i > 0) await max.PayAsync(from.AddMinutes(5 * i - 2), i == 7 ? 20m : 10m);
            var (during, after) = (await max.CalibrateAsync(End - Second), await max.CalibrateAsync(End));
            Check(during.Offers is { Length: 1 } && during.FableRoundUsd == 1000m && after.FableRoundUsd == 500m,
                $"After {i} points the offer holds {during.Offers?.Length} times, and Fable is worth {during.FableRoundUsd} and then {after.FableRoundUsd}.");
        }
    });

    // Days later the account is used with Opus elsewhere, and only half of that is seen here. Fable was not used again.
    public static Task WhatIsMissingLaterAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        foreach (var scope in new[] { "weekly_all", "five_hour" })
        {
            await using var school = await Ledger.OpenAsync("claude_enterprise", scope);
            await school.RoundAsync(Start.AddDays(-8), 8, 10m);
            await school.RoundAsync(Start.AddHours(1), 8, 20m);
            await school.RoundAsync(Start.AddDays(2), 8, 10m, Fable);
            for (var points = 0; points <= 9; points++)
            {
                if (points == 0) await school.ReadAsync(Start.AddDays(9), 0, Start.AddDays(9).AddHours(scope == "five_hour" ? 5 : 168));
                else
                {
                    await school.ReadAsync(Start.AddDays(9).AddMinutes(5 * points), points, Start.AddDays(9).AddHours(scope == "five_hour" ? 5 : 168));
                    await school.PayAsync(Start.AddDays(9).AddMinutes(5 * points - 2), 10m);
                }
                var (during, after) = ((await school.CalibrateAsync(End - Second)).FableRoundUsd, (await school.CalibrateAsync(End)).FableRoundUsd);
                // Until most of what was used in the offer is missing, it is proven. Then the figures are those that were seen.
                Check(during == 1000m && after == (points < 9 ? 500m : 1000m), $"{scope}, {points} points: Fable is worth {during} and then {after}.");
                OverviewHeroEstimates.ForgetKeptClaudeFigures();
                Check((await school.CalibrateAsync(End - Second)).FableRoundUsd == during, "The same ledger had two answers.");
            }
        }
    });

    // The meter went at 20 all the time. Half of what was used before the offer is stored after the first answer.
    public static Task WhatIsStoredLateAsync() => WithOffersAsync(OfficialOffers.Published, async () =>
    {
        await using var school = await Ledger.OpenAsync("claude_enterprise");
        await school.RoundAsync(Start.AddDays(-8), 8, 10m);
        await school.RoundAsync(Start.AddDays(1), 8, 20m);
        await school.WorthAsync(End - Second);
        for (var i = 1; i <= 8; i++) await school.PayAsync(Start.AddDays(-8).AddMinutes(5 * i - 1), 10m);
        var warm = (await school.CalibrateAsync(End - Second)).StandardRoundUsd;
        var cold = await school.WorthAsync(End - Second);
        Check(warm == 2000m && cold == 2000m, $"With all of it stored a round is worth {warm}, and {cold} for a service that has just begun.");
    });

    // The answer of the last run was made at another rate. It must not come first.
    public static async Task ASavedAnswerFromBeforeTheEdgeAsync()
    {
        var source = await ClaudeForecastNativeSpecs.Source.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        try
        {
            await source.Signals.RunOnceAsync();
            var status = new ClaudeCodeCollectorStatus("watching", [], 1, now, now, 0, null);
            var view = await ClaudeSchemeBService.ProjectAsync(source.Store, status, source.Signals, DateTimeOffset.UtcNow, default, overviewDays: 1, includeHistory: false);
            var live = view.Accounts.First(a => OverviewHeroEstimates.SelectClaudeWindow(a.Pools, DateTimeOffset.UtcNow)?.ResetAt is not null);
            var pool = OverviewHeroEstimates.SelectClaudeWindow(live.Pools, DateTimeOffset.UtcNow)!;
            var read = pool.ObservedAt.AddMinutes(-20);
            var offer = OfficialOffers.Published[0] with { From = now.AddDays(-9) };
            async Task<bool> SavedAsync(DateTimeOffset until, DateTimeOffset? made)
            {
                var result = false;
                await WithOffersAsync([offer with { Until = until }], async () =>
                {
                    var folder = Directory.CreateDirectory(Path.Combine(source.Root, Guid.NewGuid().ToString("N"))).FullName;
                    var account = new HeroAnthropicAccount(live.Slot, pool.Scope, "saved", 50, read, pool.ResetAt, 350m, 500m,
                        [new(Opus, "Opus 5.6", "saved", 50, pool.ResetAt, 700, 1000, 500_000m, 350m, 500m)]);
                    var file = new Dictionary<string, object>
                    {
                        ["AnthropicScopes"] = new Dictionary<string, string> { [live.Slot] = live.ScopeKey! },
                        ["AnthropicBySlot"] = new Dictionary<string, HeroAnthropicAccount> { [live.Slot] = account }
                    };
                    if (made is { } when) file["AnthropicMadeAt"] = new Dictionary<string, DateTimeOffset> { [live.Slot] = when };
                    File.WriteAllText(Path.Combine(folder, "hero-calibration-cache.json"), JsonSerializer.Serialize(file));
                    var answer = await OverviewHeroEstimates.BuildAsync(DateTimeOffset.UtcNow, null, null, null, null, folder, source.Store, status,
                        source.Signals, null, new SnapshotRevisionTracker("offer"), OverviewT3.Missing, default);
                    var shown = answer.Anthropic.Accounts.Single(a => a.Slot == live.Slot);
                    result = shown.Saved;
                    // This ledger measures nothing, so every amount could only be the saved one.
                    Check(result || shown.ApiRefRoundUsd is null && shown.Models.All(m => m.ApiRefRoundUsd is null),
                        $"A saved amount of another measure came back for a single model: {shown.ApiRefRoundUsd}.");
                });
                return result;
            }
            Check(await SavedAsync(now.AddDays(3), null), "The answer of the last run no longer comes first.");
            Check(!await SavedAsync(read.AddMinutes(10), null), "An older file was shown with the rate of an offer that has ended.");
            Check(!await SavedAsync(read.AddMinutes(10), read.AddMinutes(1)), "An answer from before the end was shown after it.");
            Check(await SavedAsync(read.AddMinutes(10), read.AddMinutes(11)), "An answer made after the end was thrown away.");
            Check(!await SavedAsync(now.AddMinutes(-5), now.AddMinutes(30)), "An answer from the future was believed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(source.Root, recursive: true); break; }
                catch (IOException) when (attempt < 100) { await Task.Delay(20); }
            }
        }
    }

    // The same table serves the other two: one more row is enough.
    public static Task OtherSuppliersAsync()
    {
        var row = OfficialOffers.Published[0];
        OfficialOffer Made(string provider) => row with { Provider = provider, Source = "made up" };
        var reset = Start.AddDays(-4);
        var readings = new List<ForecastReading>();
        var calls = new List<ForecastCall>();
        // Two weekly rounds, one before the offer and one over its end. A point costs twice as many Tokens in it, and half an
        // hour longer than announced.
        foreach (var (from, points) in new[] { (Start.AddDays(-10), 20), (End.AddMinutes(-200), 40) })
        {
            reset = from.AddDays(7);
            for (var i = 0; i <= points; i++)
            {
                var at = from.AddMinutes(10 * i);
                var tokens = points == 40 && at <= End.AddMinutes(30) ? 4_000_000L : 2_000_000L;
                readings.Add(new(at, at, reset, i, "codex_rollout", "owner", Session: "s", Earliest: at, Latest: at, HasNativeAccountId: true));
                if (i > 0) calls.Add(new(at.AddMinutes(-1), CodexRateLedger.Astra63, "standard", tokens, 0, 0, 0, tokens, Account: "owner", PairedReset: reset) { HasNativeAccountId = true });
            }
        }
        decimal? OpenAi(DateTimeOffset at)
        {
            var window = new ForecastWindow("primary", 10080, "codex", at, at, at.AddDays(1), 50, 50, new Estimate(50, 49, 51), new("round", ""), "active",
                new(60, "fresh", [])) { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = "owner", WindowKey = "week" };
            return OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new(readings, calls, [], []), window, at)?.InForce(at).Astra63RoundUsd;
        }
        AgCalibrationSample[] week = [.. readings.Select(r => new AgCalibrationSample(r.At, r.Used, r.Reset))];
        AgTurnSample[] turns = [.. calls.Select(c => new AgTurnSample(c.At, "gemini-4-neon", c.Tokens))];
        long? Google(DateTimeOffset at) => OverviewHeroEstimates.CalibrateAntigravityWindows([], null, week, 50, turns, at).Weekly.RoundTokens;

        return WithOffersAsync([], async () =>
        {
            var (before, inside) = (OpenAi(End - Second), Google(End - Second));
            Check(before > 0 && inside > 0 && OpenAi(End) == before && Google(End) == inside, "Without a row an edge changed something.");
            // Anthropic's own row is none of theirs.
            OfficialOffers.Table = [row];
            Check(OpenAi(End) == before && Google(End) == inside, "An offer of one supplier changed another.");
            OfficialOffers.Table = [Made("openai"), Made("google")];
            Check(OpenAi(End - Second) == 3200m && OpenAi(End) == 1600m, $"OpenAI: {OpenAi(End - Second)} and then {OpenAi(End)}.");
            Check(Google(End - Second) == 400_000_000 && Google(End) == 200_000_000, $"Google: {Google(End - Second)} and then {Google(End)}.");
            await Task.CompletedTask;
        });
    }
}
