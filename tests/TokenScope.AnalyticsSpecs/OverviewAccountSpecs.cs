using System.Reflection;
using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

/// <summary>
/// What stays on the overview while an account changes, and that nobody is ever answered with an empty shape
/// where there are numbers.
/// </summary>
internal static class OverviewAccountSpecs
{
    private static readonly OverviewQuery Utc = new("bootstrap", TimeZoneInfo.Utc);
    private static readonly OverviewRebuildPacing Pacing = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3));
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        private long _ticks = Start.UtcTicks;
        public DateTimeOffset At { get => new(Volatile.Read(ref _ticks), TimeSpan.Zero); set => Volatile.Write(ref _ticks, value.UtcTicks); }
        public override DateTimeOffset GetUtcNow() => At;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    // What a full read shows: balances and lines of three providers in five accounts, and what has been used.
    private static OverviewRead FullRead(OverviewQuery query, DateTimeOffset at, bool twoWindows = false)
    {
        OverviewBalance Balance(string provider, string? model, string scope, string? slot = null, double used = 40) => new(provider, scope, slot, "week", model, at,
            at.AddDays(2), used, 100 - used, null, null, model is null ? [] : ["opus"], "active", "native", at.AddHours(1), []);
        OverviewLine Line(string provider, string scope, string? slot, string name, string? group) => new(provider, scope, "week",
            [new(at.AddHours(-1), 30, at.AddDays(2), null), new(at.AddMinutes(-1), 40, at.AddDays(2), null)], [])
            { Pool = new(slot, name, GroupName: group, WindowSeconds: 604800) };
        var week = new QuotaWindowStatus("primary", 40, 10080, at.AddDays(2), "pro", QuotaSources.CodexAppServerV2, at, at,
            false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = "A" };
        var quota = new OverviewQuota([Balance("openai", "gpt-6.3-astra", "current"), Balance("openai", "gpt-6.2-sol", "current"),
                Balance("anthropic", null, "S", "school") with { LimitingFamilies = ["opus", "fable"] }, Balance("anthropic", null, "P", "personal", 25) with { LimitingFamilies = ["opus"] },
                Balance("google", null, "g1", used: 10), Balance("google", null, "g2", used: 20)],
            [Line("openai", "series", null, "week", null), Line("anthropic", "S", "school", "weekly_all", null), Line("anthropic", "P", "personal", "weekly_all", null),
                Line("google", "g1", null, "week", "Gemini Models"), Line("google", "g2", null, "week", "Gemini Models")])
            { CodexWindows = [week] };
        if (twoWindows) quota = quota with { Balances = [.. quota.Balances, .. quota.Balances.Where(b => b.ScopeKey == "S").Select(b => b with { PoolKey = "five hours" })] };
        var views = OverviewUsageProjector.Build(query, at, new([new(at.AddMinutes(-5), "gpt-6.3-astra", 1_200)], [], true),
            new([new(at.AddMinutes(-7), ClaudeModelPricing.CurrentOpus, 3_400)], [], true), OverviewT3.Missing, quota);
        return new(views, new(at, at, null, null)) { QuickLook = QuickLookProjector.Build(quota, null, at, query.Zone), Quota = QuotaFigures.Read(quota, at) };
    }

    // A history can be there even when the account has no quota card. It follows its owner across scopes.
    private static void HistoryAccounts()
    {
        var packetMembers = typeof(QuotaFigureBook).GetMethod("HistoryMembers", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(QuotaReading)])
            ?.CreateDelegate<Func<QuotaFigureBook, QuotaReading, object>>();
        var tracker = new SnapshotRevisionTracker("history");
        HashSet<(string Scope, long ReadIn)> held = [];
        var checkedKeys = new List<(string Scope, long ReadIn)>();
        var book = new QuotaFigureBook(tracker, (_, key, boot, epoch) =>
        {
            checkedKeys.Add((key, epoch));
            return boot == tracker.BootId && held.Contains((key, epoch));
        });
        static QuotaReading Read(params OverviewBalance[] balances) => QuotaFigures.Read(new(balances, []), Start);
        void Take(params OverviewBalance[] balances) => book.Take(tracker.Capture(), Read(balances), Start, Start);
        object Members(QuotaReading? packet = null) => packet is not null && packetMembers is not null ? packetMembers(book, packet) : book.HistoryMembers();
        JsonElement View(QuotaReading? packet = null) => JsonSerializer.SerializeToElement(Members(packet));
        static string Ref(JsonElement view, string provider, string scope, string? slot = null)
        {
            var row = view.GetProperty(provider).EnumerateArray().Single(r => r.GetProperty("scopeKey").GetString() == scope);
            var id = row.GetProperty("historyRef").GetString();
            Check(row.EnumerateObject().Count() == 3 && row.GetProperty("slot").GetString() == slot && !string.IsNullOrEmpty(id),
                "Unexpected history member fields.");
            return id!;
        }

        Take();
        Check(View().EnumerateObject().Count() == 2 && View().GetProperty("anthropic").ValueKind == JsonValueKind.Null
            && View().GetProperty("google").ValueKind == JsonValueKind.Null, "An unread source was declared empty.");
        var home = OverviewBalance.Gap("anthropic", "private-model", "personal") with
            { ScopeKey = "p", Owner = "private-personal", Account = "private-handle" };
        var school = home with { Slot = "school", ScopeKey = "s", Owner = "private-school" };
        var first = OverviewBalance.Gap("google", "private-model") with { ScopeKey = "g1", Owner = "private-instance.json" };
        var second = first with { ScopeKey = "g2", Owner = "private-second" };
        Take(home);
        Check(book.Peek(Start) is null && View().GetProperty("google").ValueKind == JsonValueKind.Null, "A login became a card or confirmed another source.");
        var read = Read(home, home, school, first, second);
        book.Take(tracker.Capture(), read with { Owners = [.. read.Owners, new("openai", null, "private-openai", null)] }, Start, Start);
        var original = Members();
        Check(ReferenceEquals(original, Members(read)), "A matching packet rebuilt the membership snapshot.");
        var all = View();
        var p = Ref(all, "anthropic", "p", "personal");
        var s = Ref(all, "anthropic", "s", "school");
        var a = Ref(all, "google", "g1");
        var b = Ref(all, "google", "g2");
        Check(all.EnumerateObject().Count() == 2 && all.GetProperty("anthropic").GetArrayLength() == 2 && all.GetProperty("google").GetArrayLength() == 2
            && !all.GetRawText().Contains("private") && new[] { p, s, a, b }.Distinct().Count() == 4, "History exposed private data or confused two accounts.");

        Take();
        Take(home);
        book.Peek(Start.AddDays(8));
        tracker.Advance(SnapshotSource.Codex, scopeChanged: true);
        tracker.Advance(SnapshotSource.T3, scopeChanged: true);
        Check(ReferenceEquals(original, Members()) && checkedKeys.Count == 0, "A missed read, time or an unrelated change disturbed history.");

        held = [("p", 0), ("s", 0)];
        tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        var moved = tracker.Capture();
        Take(home with { ScopeKey = "p2" }, first with { ScopeKey = "g3" }, second with { ScopeKey = "g4" });
        var there = View();
        Check(checkedKeys.Count == 2 && held.SetEquals(checkedKeys) && Ref(there, "anthropic", "p2", "personal") == p
            && Ref(there, "anthropic", "s", "school") == s && Ref(there, "google", "g3") == a && Ref(there, "google", "g4") == b
            && there.GetProperty("anthropic").GetArrayLength() == 2 && there.GetProperty("google").GetArrayLength() == 2,
            "Moving changed the owner or kept a former scope key.");
        // A seven-day read refreshed the keys while the one-day packet was still in use.
        var latest = Members();
        var day = View(read);
        Check(day.GetRawText() == all.GetRawText() && ReferenceEquals(latest, Members()),
            "The old day packet lost the scope keys of its own history or changed the current membership.");
        var unrelated = Read(home with { Slot = "school" }, first with { Slot = "other" },
            second with { ScopeKey = second.Owner }, school with { ScopeKey = "unverified", Owner = null });
        Check(ReferenceEquals(latest, Members(unrelated)), "A different slot or a fallback scope claimed a login.");

        checkedKeys.Clear();
        held = [("g4", moved.ScopeEpoch)];
        tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Ag);
        tracker.Advance(SnapshotSource.Codex, scopeChanged: true);
        tracker.Advance(SnapshotSource.Ag, scopeChanged: true);
        var left = View();
        Check(checkedKeys.Count == 2 && checkedKeys.Contains(("g3", moved.ScopeEpoch)) && checkedKeys.Contains(("g4", moved.ScopeEpoch))
            && left.GetProperty("google").GetArrayLength() == 1 && Ref(left, "google", "g4") == b, "Skipping scopes withdrew the wrong Google instance.");
        Take(home with { Owner = "private-other", ScopeKey = "p3" });
        book.Take(moved, read, Start, Start);
        book.Take(tracker.Capture() with { BootId = "earlier" }, read, Start, Start);
        var swapped = View();
        Check(swapped.GetProperty("anthropic").GetArrayLength() == 2 && Ref(swapped, "anthropic", "p3", "personal") != p
            && Ref(swapped, "anthropic", "s", "school") == s && swapped.GetProperty("google").GetArrayLength() == 1
            && Ref(swapped, "google", "g4") == b, "The former account survived a replacement or a late read.");
        var oldPacket = View(read);
        Check(Ref(oldPacket, "anthropic", "p3", "personal") == Ref(swapped, "anthropic", "p3", "personal")
            && oldPacket.GetProperty("google").GetArrayLength() == 1 && Ref(oldPacket, "google", "g2") == b,
            "An old packet reinstated a departed owner or relabelled its replacement.");

        held.Clear();
        tracker.Advance(SnapshotSource.Ag | SnapshotSource.Claude, scopeChanged: true);
        Take();
        Check(View().EnumerateObject().All(group => group.Value.GetArrayLength() == 0), "Confirmed departures did not empty the lists.");
        Check(ReferenceEquals(Members(), Members(read)), "An old packet repopulated an empty list.");
        Take(home, second);
        Check(Ref(View(), "anthropic", "p", "personal") == p && Ref(View(), "google", "g2") == b, "An owner changed its name in the same run.");
        tracker = new SnapshotRevisionTracker("restart");
        book = new QuotaFigureBook(tracker, null);
        Take(home, second);
        Check(Ref(View(), "anthropic", "p", "personal") != p && Ref(View(), "google", "g2") != b, "History names survived a restart.");
    }

    // Somebody signs in with another account. That says nothing about what has been used or about the quota of
    // anybody else, so none of it disappears until it has been read again.
    public static async Task AnotherAccountEmptiesNothingElseAsync()
    {
        HistoryAccounts();
        await ClaudeHistoryMemberSpecs.RunAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (clock, tracker, gate, broken, twoWindows) = (new Clock(), new SnapshotRevisionTracker("accounts"), Task.CompletedTask, false, false);
        clock.At = Start.AddMinutes(4);
        // Who is still signed in, by the name of the scope the numbers were read in.
        HashSet<(string Scope, long ReadIn)> held = [];
        var service = new OverviewSnapshotService(tracker, async (query, at, token) =>
        {
            await gate.WaitAsync(token);
            return broken ? throw new IOException("fixture") : FullRead(query, at, twoWindows);
        }, stop.Token, clock, pacing: Pacing, accountHeld: (_, scope, _, epoch) => held.Contains((scope, epoch)));
        async Task<OverviewSnapshot> SettledAsync()
        {
            service.Get(Utc);
            while (service.Rebuilding(Utc)) await Task.Delay(1, stop.Token);
            return service.Get(Utc, viewer: false);
        }
        static string[] Known(OverviewPanel panel) => [.. panel.Balances.Where(b => b.UsedPercent.HasValue).Select(b => b.ScopeKey!).Distinct()];
        static string[] Lines(OverviewPanel panel) => [.. panel.QuotaHistory.Where(line => line.Points.Length > 0).Select(line => line.ScopeKey!)];
        static string[] Rows(OverviewSnapshot shown) => [.. shown.Data.QuickLook!.Rows.Where(r => r.RemainingPercent.HasValue).Select(r => $"{r.Provider} {r.RemainingPercent}")];
        string[] Figures() => [.. (service.Quota.Peek(clock.At) ?? []).Where(f => f.Left.HasValue).Select(f => $"{f.Provider} {f.Left}").Order()];
        static string Shape(OverviewPanel panel) => string.Join(",", panel.Balances.Where(b => b.Model is not null).Select(b => $"{b.Provider}/{b.Slot}/{b.Model}"));

        var before = await SettledAsync();
        var (all, usage) = (before.Data.Views, before.Data.Views.Overview.Usage.Single(p => p.Period == "today").Parts.Sum(p => p.Exact));
        string[] accounts = ["current", "S", "P", "g1", "g2"], lines = ["series", "S", "P", "g1", "g2"];
        string[] rows = ["openai 60", "anthropic 75", "anthropic 60", "google 90", "google 80"];
        Check(Known(all.Overview).SequenceEqual(accounts) && Lines(all.Overview).SequenceEqual(lines) && usage == 4_600 && Rows(before).SequenceEqual(rows),
            $"The fixture shows less than it should: {string.Join(", ", Known(all.Overview))}; {string.Join(", ", Rows(before))}; {usage}.");
        foreach (var (what, source, whose, signedIn, gone) in new[]
        {
            ("another OpenAI account", SnapshotSource.None, SnapshotSource.Codex, new[] { "S", "P", "g1", "g2" }, new[] { "current" }),
            ("another Claude account at school", SnapshotSource.Claude, SnapshotSource.None, ["P"], ["S"]),
            ("two other Claude accounts", SnapshotSource.Claude, SnapshotSource.None, [], ["S", "P"]),
            ("a Google instance taken away", SnapshotSource.None, SnapshotSource.Ag, ["g1"], ["g2"]),
            ("a Google instance taken away while the other was read", SnapshotSource.Ag, SnapshotSource.Ag, ["g2"], ["g1"]),
            ("both Google instances taken away", SnapshotSource.None, SnapshotSource.Ag, [], ["g1", "g2"]),
            ("another provider instance in T3", SnapshotSource.T3, SnapshotSource.None, [], []),
            ("somebody who does not say who", SnapshotSource.None, SnapshotSource.None, ["P", "g2"], ["current", "S", "g1"])
        })
        {
            var release = Signal();
            gate = release.Task;
            held = [.. signedIn.Select(scope => (scope, tracker.Capture().ScopeEpoch))];
            clock.At = clock.At.AddSeconds(3);
            tracker.Advance(source, scopeChanged: true, whose);
            // The small window is asked first. It must not go blank until somebody opens the page.
            string[] left = [.. rows.Where((_, n) => !gone.Contains(accounts[n switch { 1 => 2, 2 => 1, _ => n }]))];
            var small = service.PeekQuickLook(Utc);
            Check(small is not null && small.Rows.Where(r => r.RemainingPercent.HasValue).Select(r => $"{r.Provider} {r.RemainingPercent}").SequenceEqual(left),
                $"{what}: the small window shows {(small is null ? "nothing" : string.Join(", ", small.Rows.Select(r => $"{r.Provider} {r.RemainingPercent}")))}.");
            Check(Figures().SequenceEqual(left.Order()), $"{what}: the figures are {string.Join(", ", Figures())}.");
            var shown = service.Get(Utc);
            var views = shown.Data.Views;
            Check(shown is { RefreshPending: true, RefreshState: "refreshing" } && shown.Fence.ScopeEpoch == tracker.Capture().ScopeEpoch && shown.AsOf == before.AsOf
                && shown.Fence.InputRevisions == before.Fence.InputRevisions, $"{what}: the last numbers are not marked as such.");
            Check(ReferenceEquals(views.Overview.Usage, all.Overview.Usage) && ReferenceEquals(views.Overview.TokenFlow, all.Overview.TokenFlow)
                && ReferenceEquals(views.Overview.Models48h, all.Overview.Models48h) && ReferenceEquals(views.Deepseek, all.Deepseek),
                $"{what}: what has been used disappeared with the account.");
            Check(Known(views.Overview).SequenceEqual(accounts.Except(gone)), $"{what}: {string.Join(", ", Known(views.Overview))} are left.");
            Check(Shape(views.Overview) == Shape(all.Overview), $"{what}: the balances stand in another order: {Shape(views.Overview)}.");
            var gaps = views.Overview.Balances.Where(b => b.UsedPercent is null).Select(b => (b.Provider, b.Slot, b.Model)).ToArray();
            Check(gaps.Length == gaps.Distinct().Count() && views.Overview.Balances.Select(b => b.Provider).Distinct().Count() == 3, $"{what}: the gaps are {string.Join(", ", gaps)}.");
            Check(Lines(views.Overview).SequenceEqual(lines.Except(gone)) && views.Overview.QuotaHistory.Select(line => line.Provider).Distinct().Count() == 3,
                $"{what}: the lines {string.Join(", ", Lines(views.Overview))} are left.");
            foreach (var (name, panel) in new[] { ("openai", views.Openai), ("anthropic", views.Anthropic), ("google", views.Google) })
                Check(Known(panel).SequenceEqual(Known(all.Select(name)).Except(gone)), $"{what}: the page of {name} shows {string.Join(", ", Known(panel))}.");
            Check(Rows(shown).SequenceEqual(left), $"{what}: the small windows are {string.Join(", ", Rows(shown))}.");
            // It stays like this for as long as the new numbers take, and for whoever asks.
            Check(ReferenceEquals(service.Get(Utc).Data, shown.Data) && service.Get(Utc, viewer: false).RefreshPending, $"{what}: the second look differs.");
            // A second change before that. The names are still those of the first scope.
            tracker.Advance(SnapshotSource.T3, scopeChanged: true);
            tracker.Advance(source, scopeChanged: true, whose);
            Check(Known(service.Get(Utc).Data.Views.Overview).SequenceEqual(accounts.Except(gone)), $"{what}, twice: {string.Join(", ", Known(service.Get(Utc).Data.Views.Overview))} are left.");
            release.SetResult();
            var after = await SettledAsync();
            Check(after is { RefreshPending: false, RefreshState: "ready" } && Known(after.Data.Views.Overview).Length == 5 && after.AsOf > before.AsOf
                && after.Fence == tracker.Capture() && Rows(after).Length == 5 && Figures().Length == 5, $"{what}: the new numbers did not follow.");
            (before, all) = (after, after.Data.Views);
        }
        // Two at once, and the read fails.
        (broken, held) = (true, []);
        tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Codex);
        tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        var failed = await SettledAsync();
        Check(failed.RefreshState == "failed" && Known(failed.Data.Views.Overview) is ["g1", "g2"] && ReferenceEquals(failed.Data.Views.Overview.Usage, all.Overview.Usage),
            "A read that failed emptied the overview.");
        // A quota that has run out meanwhile is not kept for longer than otherwise.
        clock.At = clock.At.AddHours(2);
        tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Codex);
        Check(service.Get(Utc) is { } late && late.Data.Views.Overview.Balances.All(b => b.RemainingPercent is null) && ReferenceEquals(late.Data.Views.Overview.Usage, all.Overview.Usage),
            "A quota outlived its time.");
        // Each model of an account may stand there with several windows. When the account goes, one gap for each model is left.
        while (service.Rebuilding(Utc)) await Task.Delay(1, stop.Token);
        (broken, twoWindows) = (false, true);
        clock.At = clock.At.AddMinutes(2);
        (string?, string?)[] Organization(OverviewSnapshot shown) => [.. shown.Data.Views.Overview.Balances.Where(b => b is { Provider: "anthropic", Slot: "school" }).Select(b => (b.Slot, b.Model))];
        var both = Organization(await SettledAsync());
        tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        var gapsLeft = Organization(service.Get(Utc));
        Check(both.Length > both.Distinct().Count() && gapsLeft.SequenceEqual(both.Distinct()), $"{both.Length} windows left {gapsLeft.Length} gaps: {string.Join(", ", gapsLeft)}.");
        Console.WriteLine("PASS another account empties nothing but its own windows");
    }

    // The small windows follow OpenAI's readings by a way of their own, sooner than the overview.
    public static async Task SmallWindowsGoOnAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (clock, tracker) = (new Clock(), new SnapshotRevisionTracker("windows"));
        clock.At = Start.AddMinutes(4);
        var service = new OverviewSnapshotService(tracker, (query, at, _) => Task.FromResult(FullRead(query, at)), stop.Token, clock, pacing: Pacing,
            accountHeld: (_, _, _, _) => true);
        QuotaAssessment Reading(DateTimeOffset at, double used) => QuotaAssessmentPolicy.Assess([new QuotaWindowStatus("primary", used, 10080, at.AddDays(2), "pro",
            QuotaSources.CodexAppServerV2, at, at, false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = "A" }], null, null, ProvenanceGrade.StaleOrUnknown, at);
        string Shown() => string.Join(" ", (service.PeekQuickLook(Utc)?.Rows ?? []).Where(row => row.Provider == "openai" && row.RemainingPercent.HasValue).Select(row => row.RemainingPercent));
        service.Get(Utc, viewer: false);
        while (service.Rebuilding(Utc)) await Task.Delay(1, stop.Token);
        clock.At = clock.At.AddSeconds(5);
        service.PublishCurrentWindows(tracker.Capture(), clock.At, Reading(clock.At, 45));
        Check(Shown() == "55", $"The newer reading is not shown: {Shown()}.");
        tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Ag);
        Check(Shown() == "55" && service.PeekWindowUpdate() is { } update && update.ScopeEpoch == tracker.Capture().ScopeEpoch, $"Another account elsewhere took OpenAI's newest reading away: {Shown()}.");
        // A reading from before it is still an older one of the same account.
        service.PublishCurrentWindows(tracker.Capture(), clock.At.AddSeconds(-2), Reading(clock.At.AddSeconds(-2), 44));
        Check(Shown() == "55", $"An older reading replaced a newer one: {Shown()}.");
        tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Codex);
        Check(service.PeekWindowUpdate() is null, "OpenAI's reading outlived its account.");
        service.PublishCurrentWindows(tracker.Capture(), clock.At.AddSeconds(-1), Reading(clock.At.AddSeconds(-1), 10));
        Check(service.PeekWindowUpdate() is { } other && other.Rows.Any(row => row.RemainingPercent == 90), "The reading of the next account was compared with the last one's.");
        Console.WriteLine("PASS OpenAI's small windows go on while another provider has another account");
    }

    // The page draws what it is sent for a range. For one that nobody has read yet a late answer is better than an empty one.
    public static async Task RangeIsNotAnsweredWithNothingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (clock, tracker, release) = (new Clock(), new SnapshotRevisionTracker("ranges"), Signal());
        clock.At = Start.AddMinutes(4);
        var gate = Task.CompletedTask;
        var service = new OverviewSnapshotService(tracker, async (query, at, token) =>
        {
            await gate.WaitAsync(token);
            return FullRead(query, at);
        }, stop.Token, clock, pacing: Pacing);
        var (week, month) = (new OverviewQuery("quota-history", TimeZoneInfo.Utc, Days: 7), new OverviewQuery("quota-history", TimeZoneInfo.Utc, Days: 30));
        var known = await service.GetRangeAsync(week, stop.Token);
        gate = release.Task;
        tracker.Advance(SnapshotSource.Codex);
        var (again, first) = (service.GetRangeAsync(week, stop.Token), service.GetRangeAsync(month, stop.Token));
        // Nor is it one because an account has changed meanwhile.
        tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        var second = service.GetRangeAsync(month, stop.Token);
        var earlier = await again;
        await Task.Delay(300);
        Check(ReferenceEquals(earlier.Data, known.Data) && known.Data.Views.Overview.QuotaHistory.Length == 5, "A range that is read again was not answered with what it showed.");
        Check(!first.IsCompleted && !second.IsCompleted, "A range that is read for the first time was answered with nothing.");
        release.SetResult();
        Check(await first is { RefreshPending: false, RefreshState: "ready" } shown && shown.Data.Views.Overview.QuotaHistory.Length == 5, "The range did not follow.");
        Console.WriteLine("PASS a range is never answered with an empty shape");
    }
}
