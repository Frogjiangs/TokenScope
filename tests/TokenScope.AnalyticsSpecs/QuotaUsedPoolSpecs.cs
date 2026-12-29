using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

/// <summary>
/// What a source has reported is shown. Claude sends is_active=false with every pool but the one that limits at the
/// moment, also when 89% of it are gone; it can go over 100%; its clock is not ours to the second. None of that makes a
/// number unknown. Whose it is still decides first. Accounts and numbers are made up.
/// </summary>
internal static class QuotaUsedPoolSpecs
{
    private const string Five = ClaudeQuotaScopes.FiveHour, Week = ClaudeQuotaScopes.WeeklyAll, Scoped = ClaudeQuotaScopes.WeeklyScoped;
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly ClaudeAccountIdentityMap Login = new("verified", "account", "org", "max", "tier");

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static ClaudeNativePool Pool(string scope, double? percent, bool? active = false, double age = 1) =>
        new(scope, scope switch { Five => "limit:session", Week => "limit:weekly_all", _ => "limit:weekly_scoped:fable" }, scope == Scoped ? "Fable" : null,
            Now.AddMinutes(-age), scope == Five ? Now.AddHours(3) : Now.AddDays(3), active, percent, ClaudeQuotaSources.ClaudeConfigCache, "normal")
            { PlanConfirmed = true };

    private static ClaudeNativePool Measure(ClaudeNativePool pool) => ClaudeCapacityResponse.Measure(pool, Login, Now);

    private static string Text(IEnumerable<QuotaFigure>? figures) =>
        string.Join(" ", (figures ?? []).Select(f => $"{f.Id}={f.Left}:{f.State}" + (f.Hold is null ? "" : "/" + f.Hold)));

    /// <summary>The way from the readings to what every page shows, without the ledger.</summary>
    private static QuotaFigure[] Figures(ClaudeAccountIdentityMap? login, params ClaudeNativePool[] raw)
    {
        var pools = raw.Select(p => ClaudeSchemeBService.ProjectPool("scope", ClaudeCapacityResponse.Measure(p, login, Now), false)).ToArray();
        return QuotaFigures.Build(LocalDashboardHost.ProjectClaudeOverviewQuota(new("", 0, 0, default, Now, null, "complete", "ready", false, [],
            [new("personal", "account", "scope", "ready", [], pools, [], [], false, [], [], null)], null, null)), Now);
    }

    private static string? Reason(QuotaFigure figure) =>
        JsonSerializer.SerializeToElement(figure).TryGetProperty("Reason", out var reason) ? reason.GetString() : null;

    internal static async Task PrecisionAsync()
    {
        var a = ClaudeQuotaWorld.A;
        var b = ClaudeQuotaWorld.B;
        var reset = Now.AddDays(1);
        var latest = new QuotaPoint(Now, reset, 73, 1, "unknown");
        var earlier = new QuotaPoint(Now.AddMinutes(-1), reset, 72.2, 0.1, "precise");
        Check(QuotaPoint.DisplayUsed(latest with { Rounding = "ceil" }, [earlier]) == 72.2
            && QuotaPoint.DisplayUsed(latest with { Rounding = "floor" }, [earlier with { Used = 73.8 }]) == 73.8
            && QuotaPoint.DisplayUsed(latest, [earlier]) == 73
            && QuotaPoint.DisplayUsed(latest with { Step = null }, [earlier with { Used = 72.9 }]) == 73
            && QuotaPoint.DisplayUsed(latest with { Step = 0.1 }, [earlier with { Used = 72.99 }]) == 73,
            "Resolution and rounding must come from the reading.");
        await using var world = await ClaudeQuotaWorld.CreateAsync();
        Task Fine(int minute, double used) => world.FileAsync("t3:" + a.Instance, a, Now.AddMinutes(minute),
            new(null, new(used, reset.AddMilliseconds(630))));
        Task Coarse(int minute, double used) => world.EventAsync(a.Instance, Now.AddMinutes(minute), "seven_day", used, reset);
        async Task Expect(int minute, double used)
        {
            var at = Now.AddMinutes(minute);
            await world.ResolveAsync(at);
            var shown = world.Shown(a, Week);
            Check(shown?.Percent == used && shown.ObservedAt == at, $"Minute {minute}: expected {used}, saw {shown?.Percent} at {shown?.ObservedAt}.");
        }

        await Fine(-12, 72.6);
        await Coarse(-8, 73);
        await Expect(-8, 72.6);
        await Fine(-5, 72.8);
        await Expect(-5, 72.8);
        await world.RestartAsync(Now.AddMinutes(-2));
        await Coarse(0, 73);
        await Expect(0, 72.8);
        Check(await world.ScalarAsync("SELECT count(*) FROM cc_quota_readings WHERE used_percent=73") == "2", "Changed a stored event.");
        var pool = world.Shown(a, Week)! with { PlanConfirmed = true };
        var projected = ClaudeSchemeBService.ProjectPool("scope", Measure(pool), false);
        Check(projected.RemainingPercent == 27.2 && Figures(Login, pool).Single() is { Left: 27.2, State: "current" }
            && OverviewHeroEstimates.SelectClaudeWindow([projected], Now)?.RemainingPercent == 27.2, "The pages or the quick panel disagree.");

        await world.FileAsync("t3:" + b.Instance, b, Now, new(null, new(45.2, reset.AddDays(1))));
        await world.EventAsync(b.Instance, Now.AddMinutes(1), "seven_day", 73, reset.AddDays(1));
        await Coarse(1, 73);
        await Expect(1, 72.8);
        Check(world.Shown(b, Week)?.Percent == 73, "Another account borrowed a fraction.");
        await Coarse(10, 73);
        await Expect(10, 73); // The last fine reading itself is now 15 minutes old.
        await Fine(11, 73.2);
        await Coarse(12, 73);
        await Expect(12, 73.2);
        await Coarse(13, 71);
        await Expect(13, 71);
        await Coarse(14, 73);
        await Expect(14, 73); // Never reach past a correction.
        await Fine(15, 73.4);
        await Fine(16, 73.1);
        await Expect(16, 73.1);
        await Coarse(17, 74);
        await Expect(17, 74);
        await Fine(18, 99.8);
        await Coarse(19, 100);
        await Expect(19, 100);
        await Fine(20, 80.1);
        await Fine(21, 80.6);
        await Coarse(22, 81);
        await Expect(22, 81); // Spending just crossed the boundary. Do not give any back.
        await Fine(23, 80.7);
        await Coarse(24, 81);
        await Expect(24, 80.7);
        await Fine(25, 81.5);
        await Coarse(26, 81);
        await Expect(26, 81); // Halfway, with no declared direction.

        foreach (var first in new[] { true, false })
        {
            await using var tied = await ClaudeQuotaWorld.CreateAsync();
            Task Snapshot() => tied.FileAsync("t3:" + a.Instance, a, Now, new(new(8.2, Now.AddMinutes(2)), null));
            Task Log() => tied.EventAsync(a.Instance, Now, "five_hour", 8, Now.AddMinutes(2));
            if (first) { await Snapshot(); await Log(); }
            else { await Log(); await Snapshot(); }
            await tied.ResolveAsync(Now);
            Check(tied.Shown(a, Five)?.Percent == 8.2, "A tie lost the precise reading.");
            await tied.EventAsync(a.Instance, Now.AddMinutes(3), "five_hour", 8, Now.AddMinutes(302));
            await tied.ResolveAsync(Now.AddMinutes(3));
            Check(tied.Shown(a, Five)?.Percent == 8, "The previous round supplied the fraction.");
        }

        // Even a late fine snapshot must give the same answer on incremental and full replay.
        foreach (var order in new[] { "012", "021", "102", "120", "201", "210" })
        {
            await using var replay = await ClaudeQuotaWorld.CreateAsync();
            await replay.FileAsync("t3:" + a.Instance, a, Now.AddHours(-1), new(null, new(65, reset)));
            foreach (var item in order)
            {
                if (item == '0') await replay.FileAsync("t3:" + a.Instance, a, Now, new(null, new(72.6, reset)));
                else await replay.EventAsync(a.Instance, Now.AddMinutes(item - '0'), "seven_day", 73, reset);
                await replay.ResolveAsync(Now.AddMinutes(2));
            }
            var result = replay.Shown(a, Week);
            await replay.RestartAsync(Now.AddMinutes(2), emptyDatabase: true);
            Check(result is { Percent: 72.6 } && result.ObservedAt == Now.AddMinutes(2) && result == replay.Shown(a, Week),
                $"Order {order} changed the balance.");
        }
    }

    internal static Task UsedAsync()
    {
        foreach (var (scope, percent) in new[] { (Week, 89.2), (Scoped, 0.7), (Scoped, 94.5), (Five, 100d) })
            Check(Measure(Pool(scope, percent)) is { CapacityState: "active", State: "observed", CapacityDetail: null, FullPercent: 100, IsActive: false } pool
                && pool.UsedPercent == percent && Math.Abs(pool.RemainingPercent!.Value - (100 - percent)) < 1e-9, $"{scope} with {percent}% used: {Measure(Pool(scope, percent))}");
        Check(Text(Figures(Login, Pool(Five, 30, true), Pool(Week, 89.2), Pool(Scoped, 94.5)))
            == "claude.personal.5h=70:current claude.personal.7d=10.8:current claude.personal.7d.scoped-fable=5.5:current",
            "The cards: " + Text(Figures(Login, Pool(Five, 30, true), Pool(Week, 89.2), Pool(Scoped, 94.5))));

        // It limits the models it is of.
        var limits = ClaudeSchemeBService.Bottlenecks([.. new[] { Pool(Five, 30, true), Pool(Week, 60), Pool(Scoped, 94.5) }
            .Select(p => ClaudeSchemeBService.ProjectPool("scope", Measure(p), false))]).ToDictionary(b => b.Family, b => b.RemainingPercent);
        Check(limits["fable"] == 5.5 && limits["opus"] == 40, $"What is left for Fable is {limits["fable"]}, and for Opus {limits["opus"]}.");
        // The forecast takes it for a round that runs.
        string? Phase(bool active, double? percent = null)
        {
            var input = ClaudePlanIslandSpecs.Input();
            return ClaudePlanIslandSpecs.Pool(input with { Readings = [.. input.Readings.Select(r => r with { IsActive = active, Percent = percent ?? r.Percent })] })?.Phase;
        }
        Check(Phase(true) == "active" && Phase(false) == "active", $"The forecast calls the round {Phase(true)}, and {Phase(false)} when it does not limit.");

        // Without any use it is as the source says, and so it is where the source does not say how much.
        foreach (var percent in new double?[] { 0, null })
            Check(Measure(Pool(Week, percent)) is { CapacityState: "inactive", State: "inactive", RemainingPercent: null }, $"{percent?.ToString() ?? "no"} use: {Measure(Pool(Week, percent))}");
        Check(Text(Figures(Login, Pool(Five, 30, true), Pool(Week, 0))) == "claude.personal.5h=70:current claude.personal.7d=100:off/inactive"
            && Phase(false, 0) == "no_window", "A pool without use counts: " + Text(Figures(Login, Pool(Five, 30, true), Pool(Week, 0))) + ", " + Phase(false, 0));
        // Being used makes it neither newer, nor of this round, nor of a known account.
        foreach (var (pool, login, state) in new (ClaudeNativePool, ClaudeAccountIdentityMap?, string)[]
        {
            (Pool(Week, 89.2, age: 16), Login, "stale"), (Pool(Week, 89.2) with { ResetsAt = Now }, Login, "reset_pending"),
            (Pool(Week, 89.2), null, "unverified"), (Pool(Week, 89.2) with { PlanConfirmed = false }, Login, "plan_unverified"),
            (Pool(Week, 89.2) with { CapacityState = "conflict" }, Login, "conflict"), (Pool(Week, 89.2) with { Rejected = true }, Login, "conflict")
        })
            Check(ClaudeCapacityResponse.Measure(pool, login, Now) is { RemainingPercent: null } found && found.CapacityState == state,
                $"{state}: {ClaudeCapacityResponse.Measure(pool, login, Now)}");
        return Task.CompletedTask;
    }

    // Balances that still call a used pool inactive, and one that says so without a number.
    internal static Task BookAsync()
    {
        OverviewQuota One(string state, double? used, double minute = 0) => new([new("anthropic", "p", "personal", "week", null, Now.AddMinutes(minute),
            Now.AddDays(1), used, state == "active" ? 100 - used : null, null, null, [], state, "native", null, []) { Owner = "somebody" }],
            [new("anthropic", "p", "week", [], []) { Pool = new("personal", "weekly_all") }]);
        foreach (var (used, expected) in new (double?, string)[] { (40, "60:current"), (0, "100:off/inactive"), (null, ":off/inactive") })
            Check(Text(QuotaFigures.Build(One("inactive", used), Now)) == "claude.personal.7d=" + expected, $"inactive with {used}: " + Text(QuotaFigures.Build(One("inactive", used), Now)));

        var tracker = new SnapshotRevisionTracker("one");
        var book = new QuotaFigureBook(tracker, null);
        void Shows(string what, string state, double? used, double minute, string expected)
        {
            var at = Now.AddMinutes(minute);
            book.Take(tracker.Capture(), QuotaFigures.Read(One(state, used, minute), at, "anthropic"), at, at);
            Check(Text(book.Peek(at)) == "claude.personal.7d=" + expected, $"{what}: " + Text(book.Peek(at)));
        }
        Shows("in use", "active", 70, 0, "30:current");
        Shows("then only that it does not limit", "inactive", null, 1, "30:last/lost");
        Shows("a number again", "inactive", 71, 2, "29:current");
        Shows("no use any more", "inactive", 0, 3, "100:off/inactive");
        Shows("and nothing but that", "inactive", null, 4, "100:off/inactive");
        Shows("in use again", "active", 5, 5, "95:current");
        Shows("its round is over", "inactive", null, 1441, "95:off/inactive");
        return Task.CompletedTask;
    }

    internal static Task OverdrawnAsync()
    {
        foreach (var percent in new[] { 100.4, 101, 103 })
        foreach (var active in new bool?[] { true, false })
            Check(Measure(Pool(Five, percent, active)) is { CapacityState: "active", UsedPercent: 100, RemainingPercent: 0, FullPercent: 100 },
                $"{percent}% used: {Measure(Pool(Five, percent, active))}");
        Check(Text(Figures(Login, Pool(Five, 103, true), Pool(Week, 40, true))) == "claude.personal.5h=0:current claude.personal.7d=60:current",
            "The cards: " + Text(Figures(Login, Pool(Five, 103, true), Pool(Week, 40, true))));
        // A request that was turned down fits to it, and an old one keeps what was left.
        Check(Measure(Pool(Five, 101, true) with { Rejected = true, WindowStatus = "rejected" }) is { CapacityState: "active", RemainingPercent: 0 }
            && Measure(Pool(Five, 101, true, age: 20)) is { CapacityState: "stale", LastObservedRemainingPercent: 0 }, "An overdrawn pool that is refused or old.");
        // What is no percentage stays unknown.
        foreach (var percent in new[] { -1, double.NaN, double.PositiveInfinity })
            Check(Measure(Pool(Five, percent, true)) is { CapacityState: "missing_percent", RemainingPercent: null }, $"{percent} was taken for a percentage: {Measure(Pool(Five, percent, true))}");
        // OpenAI's own window: nothing is left of it, and not less than nothing.
        Check(Text(QuotaFigures.Build(new([], []) { CodexWindows = [new("primary", 102, 10080, Now.AddDays(1), "pro", QuotaSources.CodexAppServerV2, Now, Now,
            false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = "a" }] }, Now)) == "openai.7d=0:current", "An overdrawn window of OpenAI has no number.");
        return Task.CompletedTask;
    }

    internal static Task ClocksAsync()
    {
        string State(string scope, double ahead, TimeSpan length)
        {
            var at = Now.AddSeconds(ahead);
            return Measure(Pool(scope, 40, true) with { ObservedAt = at, ResetsAt = at + length }).CapacityState;
        }
        foreach (var (scope, length) in new[] { (Five, TimeSpan.FromHours(5)), (Week, TimeSpan.FromDays(7)) })
        {
            // Our clock is a little behind, or the source rounds the end of the round up.
            Check(State(scope, 1, length / 2) == "active" && State(scope, 60, length / 2) == "active", $"{scope}: a reading some seconds ahead is {State(scope, 1, length / 2)}.");
            Check(State(scope, -30, length + TimeSpan.FromSeconds(1)) == "active" && State(scope, -30, length + TimeSpan.FromSeconds(180)) == "active",
                $"{scope}: a round that is some seconds too long is {State(scope, -30, length + TimeSpan.FromSeconds(1))}.");
            Check(State(scope, 61, length / 2) == "invalid_window" && State(scope, -30, length + TimeSpan.FromSeconds(181)) == "invalid_window"
                && State(scope, -30, TimeSpan.Zero) == "invalid_window", $"{scope}: a reading of another round was believed.");
        }

        QuotaFigure Read(double ahead, double left = 40) => new("claude.personal.5h", "anthropic", "personal", 300, "claude_native", left, Now.AddSeconds(ahead),
            Now.AddSeconds(ahead).AddMinutes(15), Now.AddHours(1)) { SeenAt = Now.AddSeconds(ahead), Owner = "somebody", ScopeKey = "p" };
        Check(Read(60).At(Now) is { State: "current" } figure && figure.Until == Now.AddMinutes(16) && Read(1).At(Now).State == "current",
            "A number read a moment ahead of our clock is " + Read(1).At(Now).State);
        Check(Read(60.001).At(Now).State == "none", "A number from the future was believed.");
        // A round that is over is over, to the second.
        Check((Read(0) with { ResetsAt = Now }).At(Now).State == "reset" && (Read(0) with { ResetsAt = Now.AddSeconds(1) }).At(Now).State == "current", "The end of a round moved.");

        // The newest one stays the newest, also if it is a moment ahead. One from far ahead cannot be, and does not stand in the way.
        foreach (var (ahead, expected) in new[] { (30d, "40:current"), (300d, "45:current") })
        {
            var tracker = new SnapshotRevisionTracker("one");
            var book = new QuotaFigureBook(tracker, null);
            foreach (var found in new[] { Read(ahead), Read(-60, 45) })
                book.Take(tracker.Capture(), new(["anthropic"], [found], [new("anthropic", "personal", "somebody", "p")]), Now, Now);
            Check(Text(book.Peek(Now)) == "claude.personal.5h=" + expected, $"{ahead} seconds ahead: " + Text(book.Peek(Now)));
        }
        return Task.CompletedTask;
    }

    // Two things can be open: whose the number is, or which plan of a known account it was read under.
    internal static Task WordsAsync()
    {
        var plan = Measure(Pool(Five, 40, true) with { PlanConfirmed = false }).CapacityDetail!;
        var account = ClaudeCapacityResponse.Measure(Pool(Five, 40, true), null, Now).CapacityDetail!;
        Check(plan.Contains("账户已确认", StringComparison.Ordinal) && plan.Contains("套餐", StringComparison.Ordinal) && plan.Contains("待核对", StringComparison.Ordinal),
            "The account is known, and the words do not say so: " + plan);
        Check(account.StartsWith("账户", StringComparison.Ordinal) && !account.Contains("套餐", StringComparison.Ordinal) && !account.Contains("已确认", StringComparison.Ordinal),
            "The account is not known, and the words do not say so: " + account);
        // Both numbers stay as the last ones, and the pages can tell which of the two it is.
        var byPlan = Figures(Login, Pool(Five, 40, true) with { PlanConfirmed = false }).Single();
        var byAccount = Figures(null, Pool(Five, 40, true)).Single();
        Check(Text([byPlan, byAccount]) == "claude.personal.5h=60:last/unconfirmed claude.personal.5h=60:last/unconfirmed", "The numbers: " + Text([byPlan, byAccount]));
        Check(Reason(byPlan) == "plan_unverified" && Reason(byAccount) is null, $"The reasons are {Reason(byPlan) ?? "none"} and {Reason(byAccount) ?? "none"}.");
        Check(Reason(Figures(Login, Pool(Five, 40, true)).Single()) is null, "A number with nothing against it has a reason.");
        return Task.CompletedTask;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal static Task NativeClocksAsync() => WithSourceAsync(async f =>
    {
        await f.Signals.RunOnceAsync();
        var store = f.Signals.Store;
        var profiles = store.ForecastBindings?.Profiles ?? throw new InvalidOperationException("No active Claude profile.");
        var ids = new ClaudeQuotaIdentities();
        ids.Account(f.Actor);
        ids.Organization(f.Organization);
        var row = new ClaudeAccountModelUsage(f.Account, "fixture", true, new(0, 0, 0, 0, 0, 0, 0, 0), []);
        // The cache stores milliseconds. Republish the same ledger at each exact offset from its newest reading.
        var observed = DateTimeOffset.FromUnixTimeMilliseconds(f.At.ToUnixTimeMilliseconds());
        foreach (var ahead in new[] { 61, 60, 30 })
        {
            var now = observed.AddSeconds(-ahead);
            await store.ResolveAsync(ids, [], [], [], now, default, profiles);
            var published = store.CapturePools().Accounts.Single().Pools;
            var overview = ClaudeQuotaSignalStore.AttachNativePools([row], now, store, f.Signals.GetStatus()).Accounts.Single();
            var card = (ClaudeCapacityCard)await ClaudeQuotaSignalStore.ReadCapacityAsync(f.Signals, f.Account, default, new Clock(now));

            // Beyond 60 seconds only the backup from two hours earlier may be published.
            var expected = ahead == 61 ? observed.AddHours(-2) : observed;
            Check(published.Length == 3 && published.All(p => p.ObservedAt == expected),
                $"At +{ahead}s the collector published the wrong snapshot.");
            Check(overview.Quota is { } quota && quota.Pools.SequenceEqual(card.Pools)
                && card.Pools.Count == published.Length && card.Pools.All(p => p.ObservedAt == expected),
                $"At +{ahead}s the overview and capacity did not show the same published pools.");
            var session = card.Pools.Single(p => p.LimitScope == Five);
            Check(ahead == 61 ? session is { Percent: 0, RemainingPercent: null }
                : session is { CapacityState: "active", Percent: 5.1, RemainingPercent: 94.9 },
                $"At +{ahead}s the session was {session}.");
        }
    });

    // The same through the files, the ledger and the page of the account.
    internal static Task NativeAsync() => WithSourceAsync(CheckNativeAsync);

    private static async Task WithSourceAsync(Func<ClaudeForecastNativeSpecs.Source, Task> check)
    {
        var f = await ClaudeForecastNativeSpecs.Source.CreateAsync();
        try { await check(f); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(f.Root, recursive: true);
        }
    }

    private static async Task CheckNativeAsync(ClaudeForecastNativeSpecs.Source f)
    {
        void Write(DateTimeOffset at, double session, double week, double fable, string file) => File.WriteAllText(Path.Combine(f.Folder, file), JsonSerializer.Serialize(new
        {
            oauthAccount = new { accountUuid = f.Actor, organizationUuid = f.Organization, organizationType = "claude_enterprise",
                organizationRateLimitTier = "fixture_tier", profileFetchedAt = f.At.AddMinutes(-100).ToUnixTimeMilliseconds() },
            cachedUsageUtilization = new { accountUuid = f.Actor, fetchedAtMs = at.ToUnixTimeMilliseconds(), utilization = new { limits = new object[]
            {
                new { kind = "session", is_active = true, percent_precise = session, resets_at = f.At.AddHours(2).ToString("O") },
                new { kind = "weekly_all", is_active = false, percent_precise = week, resets_at = f.At.AddDays(4).ToString("O") },
                new { kind = "weekly_scoped", is_active = false, percent_precise = fable, resets_at = f.At.AddDays(4).ToString("O"),
                    scope = new { model = new { display_name = "Fable" } } }
            } } }
        }));
        // The fixture's login starts at -120 min. Its plan must be known before both readings.
        Write(f.At.AddMinutes(-90), 60, 12, 40, "backups/.claude.json.backup.1");
        Write(f.At, 101.5, 15.5, 94.5, ".claude.json");
        await f.ApplyAsync(11);
        await f.Signals.RunOnceAsync();
        var card = (ClaudeCapacityCard)await ClaudeQuotaSignalStore.ReadCapacityAsync(f.Signals, f.Account, default);
        ClaudeNativePool Of(string scope) => card.Pools.Single(p => p.LimitScope == scope);
        Check(Of(Week) is { CapacityState: "active", IsActive: false, UsedPercent: 15.5, RemainingPercent: 84.5 }
            && Of(Scoped) is { CapacityState: "active", IsActive: false, UsedPercent: 94.5, RemainingPercent: 5.5 }, $"The pools that were used: {Of(Week)}, {Of(Scoped)}");
        Check(Of(Five) is { CapacityState: "active", UsedPercent: 100, RemainingPercent: 0 }, $"The pool that is overdrawn: {Of(Five)}");
        // By how much is not lost: it is beside the pools, by the name of the window.
        var over = JsonSerializer.SerializeToElement(card, new JsonSerializerOptions(JsonSerializerDefaults.Web)).TryGetProperty("reportedOver", out var reported) ? reported : default;
        Check(over.ValueKind == JsonValueKind.Object && over.EnumerateObject().Single() is var one && one.Name == Of(Five).WindowKey && one.Value.GetDouble() == 101.5,
            "What was reported over 100% is " + (over.ValueKind == JsonValueKind.Undefined ? "gone" : over.ToString()));
        var usage = (await f.Analytics.GetOverviewAsync(DateTimeOffset.UtcNow, accountScope: f.Account)).AccountModels.Single().Recorded24h;
        Check(usage?.PoolDeltas.SingleOrDefault(d => d.LimitScope == Week) is { Points: 3.5 }, "The week that was used has no change of the last day: "
            + string.Join(", ", usage?.PoolDeltas.Select(d => $"{d.LimitScope} {d.Points}") ?? []));
    }
}
