using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Monitoring;

/// <summary>What the pages, the small windows and the tray show of the quota, while sources fail, readings come late and the program starts again.</summary>
internal static class QuotaBookSpecs
{
    private static readonly OverviewQuery Utc = new("bootstrap", TimeZoneInfo.Utc);
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = Start.UtcTicks;
        public DateTimeOffset At { get => new(Volatile.Read(ref _ticks), TimeSpan.Zero); set => Volatile.Write(ref _ticks, value.UtcTicks); }
        public override DateTimeOffset GetUtcNow() => At;
    }

    private static string Text(IEnumerable<QuotaFigure>? figures) => string.Join(" ", (figures ?? []).Select(f => $"{f.Id}={f.Left}:{f.State}"));

    private static QuotaWindowStatus Codex(string? account, double left, DateTimeOffset at, bool conflict = false, string name = "primary", int minutes = 10080) =>
        new(name, 100 - left, minutes, Start.AddDays(2), "pro", QuotaSources.CodexAppServerV2, at, at, false, false, conflict, ProvenanceGrade.OfficialLive) { AccountKey = account };

    private static (OverviewBalance Balance, OverviewLine Line) Pool(string provider, string scope, string? slot, double? left, DateTimeOffset at, DateTimeOffset? reset = null, string? owner = null)
    {
        var pool = provider == "google" ? new OverviewHistoryPool(GroupName: "Gemini Models", WindowSeconds: 604800) : new(slot, "weekly_all");
        return (new(provider, scope, slot, "week", null, left is null ? null : at, left is null ? null : reset ?? Start.AddDays(2), 100 - left, left, null, null, [],
            left is null ? "unavailable" : "active", "native", null, []) { Owner = owner }, new(provider, scope, "week", [], []) { Pool = pool });
    }

    private static OverviewQuota Quota(QuotaWindowStatus[] codex, params (OverviewBalance Balance, OverviewLine Line)[] pools) =>
        new([.. pools.Select(p => p.Balance)], [.. pools.Select(p => p.Line)]) { CodexWindows = codex };

    private static QuotaAssessment Windows(params QuotaWindowStatus[] windows) =>
        QuotaAssessmentPolicy.Assess(windows, null, null, ProvenanceGrade.OfficialLive, windows.Length == 0 ? Start : windows[0].ObservedAt);

    private sealed class World : IDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        public readonly Clock Clock = new();
        public readonly SnapshotRevisionTracker Tracker;
        public readonly OverviewSnapshotService Service;
        public HashSet<string> Held = [];
        public OverviewQuota Found = Quota([]);

        public World(string? file = null, string boot = "one")
        {
            Tracker = new(boot);
            Service = new(Tracker, (query, at, _) => Task.FromResult(OverviewRead.Empty(query, at) with
                { QuickLook = QuickLookProjector.Build(Found, null, at, TimeZoneInfo.Utc), Quota = QuotaFigures.Read(Found, at) }),
                _stop.Token, Clock, accountHeld: (_, scope, _, _) => Held.Contains(scope), quotaFile: file);
        }

        public string Page => Text(Service.Quota.Peek(Clock.At));
        /// <summary>What the small windows and the tray read.</summary>
        public string Small => Text(Service.PeekQuickLook(Utc)?.Quota);

        public async Task ReadAsync(OverviewQuota? found = null)
        {
            Found = found ?? Found;
            Tracker.Advance(SnapshotSource.Codex);
            Service.Get(Utc);
            while (Service.Rebuilding(Utc)) await Task.Delay(1, _stop.Token);
        }

        public void Windows(params QuotaWindowStatus[] windows) => Service.PublishCurrentWindows(Tracker.Capture(), Clock.At, QuotaBookSpecs.Windows(windows));

        public void Shows(string what, string expected)
        {
            Check(Page == expected, $"{what}: the page shows {Page} instead of {expected}");
            Check(Small == expected, $"{what}: the small windows show {Small}, and the page {expected}");
        }

        public void Dispose() => _stop.Dispose();
    }

    // The program was not running for a while. The first packet has what was known, and not as if it were current.
    internal static async Task RestartAsync()
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-quota-");
        try
        {
            var file = Path.Combine(folder.FullName, "last.json");
            using (var before = new World(file))
            {
                await before.ReadAsync(Quota([Codex("private-a", 60, Start)], Pool("anthropic", "S1", "school", 50, Start, Start.AddHours(1), "teacher"),
                    Pool("anthropic", "P1", "personal", 30, Start, owner: "somebody"), Pool("google", "g1", null, 90, Start, owner: "one"), Pool("google", "g2", null, 80, Start, owner: "two")));
                before.Shows("before", "openai.7d=60:current claude.personal.7d=30:current claude.school.7d=50:current google-2.gemini.7d=80:current google.gemini.7d=90:current");
                before.Service.Quota.Keep(ending: true);
            }
            using var again = new World(file, "two");
            again.Clock.At = Start.AddMinutes(2);
            again.Shows("two minutes later", "openai.7d=60:last claude.personal.7d=30:last claude.school.7d=50:last google-2.gemini.7d=80:last google.gemini.7d=90:last");
            again.Clock.At = Start.AddHours(2);
            again.Shows("a round has ended meanwhile", "openai.7d=60:last claude.personal.7d=30:last claude.school.7d=50:reset google-2.gemini.7d=80:last google.gemini.7d=90:last");
            // Logins are found again one by one, and each begins a scope. That is no reason to forget anything.
            again.Tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
            again.Tracker.Advance(SnapshotSource.Ag, scopeChanged: true);
            // Nothing can be read yet. Then the same people are there under other names of the scope, but for one of each.
            await again.ReadAsync(Quota([]));
            again.Shows("nothing can be read", "openai.7d=60:last claude.personal.7d=30:last claude.school.7d=50:reset google-2.gemini.7d=80:last google.gemini.7d=90:last");
            var now = again.Clock.At;
            again.Clock.At = now.AddMinutes(2);
            await again.ReadAsync(Quota([Codex("private-a", 55, now)], Pool("anthropic", "S2", "school", null, now, owner: "teacher"),
                Pool("anthropic", "P2", "personal", null, now, owner: "another"), Pool("google", "g3", null, null, now, owner: "two")));
            again.Shows("who is there", "openai.7d=55:current claude.personal.7d=:none claude.school.7d=50:reset google.gemini.7d=80:last");
        }
        finally { folder.Delete(recursive: true); }
        Console.WriteLine("PASS the first packet after a start has what was known, and drops it with its account");
    }

    // A limit stops counting for an account, as the week of the school account did. Its number goes at once, also over a start,
    // and comes back with the first reading that counts.
    internal static async Task InactiveAsync()
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-quota-");
        try
        {
            var file = Path.Combine(folder.FullName, "last.json");
            var (counts, line) = Pool("anthropic", "P", "personal", 30, Start, owner: "somebody");
            var off = counts with { State = "inactive", RemainingPercent = null, UsedPercent = 0, ObservedAt = Start.AddMinutes(1) };
            using (var world = new World(file))
            {
                await world.ReadAsync(Quota([], (counts, line)));
                world.Shows("it counts", "claude.personal.7d=30:current");
                world.Clock.At = Start.AddMinutes(1);
                await world.ReadAsync(Quota([], (off, line)));
                world.Shows("it does not count", "claude.personal.7d=100:off");
                world.Clock.At = Start.AddDays(3);
                await world.ReadAsync(Quota([]));
                world.Shows("days later, and nothing can be read", "claude.personal.7d=100:off");
                world.Service.Quota.Keep(ending: true);
                Check(!File.Exists(file), "A limit that does not count was kept as a number for the next start.");
                await world.ReadAsync(Quota([], (counts with { ObservedAt = world.Clock.At, ResetAt = world.Clock.At.AddDays(7) }, line)));
                world.Shows("it counts again", "claude.personal.7d=30:current");
            }
        }
        finally { folder.Delete(recursive: true); }
        Console.WriteLine("PASS a limit that does not count for an account has no number");
    }

    // A source goes and comes back, and the way of OpenAI's own readings is sooner than the overview.
    internal static async Task ReadingsAsync()
    {
        using var world = new World();
        await world.ReadAsync(Quota([Codex("a", 60, Start.AddMinutes(-1))], Pool("anthropic", "P", "personal", 30, Start.AddMinutes(-1), Start.AddHours(1))));
        world.Shows("at first", "openai.7d=60:current claude.personal.7d=30:current");
        world.Clock.At = Start.AddMinutes(1);
        world.Windows(Codex("a", 58, Start.AddMinutes(1)));
        world.Shows("a newer reading", "openai.7d=58:current claude.personal.7d=30:current");
        world.Clock.At = Start.AddMinutes(2);
        world.Windows(Codex("a", 59, Start));
        world.Shows("an older reading that comes later", "openai.7d=58:current claude.personal.7d=30:current");
        await world.ReadAsync();
        world.Shows("an overview that still has the older one", "openai.7d=58:current claude.personal.7d=30:current");
        world.Windows(Codex("a", 20, Start.AddMinutes(2), conflict: true));
        world.Shows("two sources differ", "openai.7d=58:conflict claude.personal.7d=30:current");
        world.Windows(Codex("a", 57, Start.AddMinutes(1.5)));
        world.Shows("a reading from before they did", "openai.7d=58:conflict claude.personal.7d=30:current");
        world.Clock.At = Start.AddMinutes(3);
        world.Windows();
        world.Shows("OpenAI cannot be read", "openai.7d=58:last claude.personal.7d=30:current");
        await world.ReadAsync(Quota([]));
        world.Shows("nothing can be read", "openai.7d=58:last claude.personal.7d=30:last");
        world.Clock.At = Start.AddMinutes(4);
        await world.ReadAsync(Quota([Codex("a", 56, Start.AddMinutes(4))], Pool("anthropic", "P", "personal", 30, Start.AddMinutes(-1), Start.AddHours(1))));
        world.Shows("both are back, one without anything new", "openai.7d=56:current claude.personal.7d=30:current");
        // Nobody reads anything any more. The figures change by themselves, for all at the same moment.
        world.Clock.At = Start.AddMinutes(14);
        world.Shows("15 minutes after the reading", "openai.7d=56:current claude.personal.7d=30:last");
        world.Clock.At = Start.AddMinutes(60);
        world.Shows("the round is over", "openai.7d=56:last claude.personal.7d=30:reset");
        // Another account of OpenAI, then the first one again.
        world.Tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Codex);
        world.Shows("another account", "claude.personal.7d=30:reset");
        world.Windows(Codex("b", 90, world.Clock.At));
        world.Shows("its reading", "openai.7d=90:current claude.personal.7d=30:reset");
        world.Tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Codex);
        world.Windows(Codex("a", 56, Start.AddMinutes(4)));
        world.Shows("the first one again", "openai.7d=56:last claude.personal.7d=30:reset");
        // A window that Codex names without a length is none.
        world.Windows(Codex("a", 50, world.Clock.At), Codex("a", 100, world.Clock.At, name: "secondary", minutes: 0));
        world.Shows("a window of no length", "openai.7d=50:current claude.personal.7d=30:reset");
        // Codex may give a window up. What was left of it stays until its round is over.
        var end = world.Clock.At.AddMinutes(10);
        world.Windows(Codex("a", 50, world.Clock.At), Codex("a", 8, world.Clock.At, name: "secondary", minutes: 300) with { ResetsAt = end });
        world.Windows(Codex("a", 50, world.Clock.At));
        world.Shows("a window less", "openai.5h=8:last openai.7d=50:current claude.personal.7d=30:reset");
        world.Clock.At = end;
        world.Windows(Codex("a", 49, end));
        world.Shows("its round is over", "openai.7d=49:current claude.personal.7d=30:reset");
        Check(world.Service.PeekQuickLook(Utc)!.Rows.Count(r => r.Provider == "openai") == 1, "The page's quick look has a window of 0 hours.");
        Check(ReferenceEquals(world.Service.PeekQuickLook(Utc), world.Service.PeekQuickLook(Utc)), "The small windows draw again although nothing has changed.");
        Console.WriteLine("PASS a figure is replaced by a newer reading and by nothing else");
    }

    // Codex leaves out of some readings whose they are, or the program learns it a moment later. A number that goes on from one
    // that said it stays the current one. Any other has to wait.
    internal static async Task UnnamedAsync()
    {
        using var world = new World();
        void At(double minutes) => world.Clock.At = Start.AddMinutes(minutes);
        void Codex(string? account, double left) => world.Windows(QuotaBookSpecs.Codex(account, left, world.Clock.At));
        void Shows(string what, string expected, string? hold = null)
        {
            world.Shows(what, expected);
            Check(world.Service.Quota.Peek(world.Clock.At)![0].Hold == hold, $"{what}: the reason is {world.Service.Quota.Peek(world.Clock.At)![0].Hold ?? "none"}");
        }
        await world.ReadAsync(Quota([QuotaBookSpecs.Codex("a", 60, Start)]));
        At(1);
        Codex(null, 60);
        Shows("the same number without an account", "openai.7d=60:current");
        At(2);
        Codex(null, 59);
        Shows("one point less", "openai.7d=59:current");
        At(3);
        Codex("a", 58);
        await world.ReadAsync(Quota([QuotaBookSpecs.Codex(null, 58, world.Clock.At)]));
        Shows("an overview that began before the account of this reading was known", "openai.7d=58:current");
        At(4);
        Codex(null, 50);
        Shows("a number that does not go on from it", "openai.7d=50:last", "unconfirmed");
        At(5);
        world.Windows(QuotaBookSpecs.Codex(null, 58, world.Clock.At) with { ResetsAt = Start.AddDays(3) });
        Shows("the number of another round", "openai.7d=58:last", "unconfirmed");
        At(18);
        Codex(null, 58);
        Shows("15 minutes after the last one with an account", "openai.7d=58:current");
        At(19);
        Codex(null, 58);
        Shows("and a minute later", "openai.7d=58:last", "unconfirmed");
        At(20);
        Codex("a", 57);
        At(36);
        world.Windows(QuotaBookSpecs.Codex(null, 57, Start.AddMinutes(20)) with { IsStale = true, IsLastGood = true });
        Shows("nothing new for a while", "openai.7d=57:last");
        Codex("a", 57);
        world.Tracker.Advance(SnapshotSource.None, scopeChanged: true, SnapshotSource.Codex);
        Codex(null, 57);
        Shows("another account, which has not been named yet", "openai.7d=57:last", "unconfirmed");
        Console.WriteLine("PASS a reading without an account is current only as long as it goes on from one that has it");
    }

    // The tray reads what the small windows read. Its icon never draws a number that is no longer the current one.
    internal static async Task TrayAsync()
    {
        using var world = new World();
        await world.ReadAsync(Quota([Codex("a", 60, Start), Codex("a", 20, Start, name: "secondary", minutes: 300) with { ResetsAt = Start.AddMinutes(30) }],
            Pool("anthropic", "P", "personal", 1, Start)));
        var provider = new DashboardSnapshotProvider((_, _) => throw new InvalidOperationException("The tray went through the usage ledger."));
        var sampler = new NativeTelemetrySampler(provider, new CodexProcessMonitor(false), () => world.Service.PeekQuickLook(Utc), _ => Task.FromResult(new SessionActivity(2, 40)));
        async Task ShowsAsync(string what, double? icon, string text, QuotaAssessmentSeverity severity)
        {
            var tray = await sampler.GetTraySummaryAsync(CancellationToken.None);
            Check(tray.Left == icon && tray.QuotaText == text && tray.Severity(75, 90) == severity && tray is { ActiveSessionCount: 2, MaxActiveContextPercent: 40 },
                $"{what}: the icon draws {tray.Left}, {tray.Severity(75, 90)}, and the text is {tray.QuotaText}");
            Check(world.Small.StartsWith(Text(tray.Quota) + " claude", StringComparison.Ordinal), $"{what}: the tray has {Text(tray.Quota)}, and the small windows {world.Small}");
        }
        await ShowsAsync("at first", 20, "5h 20% 剩余 · 周 60% 剩余", QuotaAssessmentSeverity.Warning);
        world.Clock.At = Start.AddMinutes(1);
        world.Windows(Codex("a", 59, world.Clock.At), Codex("a", 9, world.Clock.At, name: "secondary", minutes: 300) with { ResetsAt = Start.AddMinutes(30) });
        await ShowsAsync("a newer reading", 9, "5h 9% 剩余 · 周 59% 剩余", QuotaAssessmentSeverity.Critical);
        world.Clock.At = Start.AddMinutes(20);
        await ShowsAsync("nothing was read for a while", null, "5h 上次 9% · 周 上次 59%", QuotaAssessmentSeverity.Stale);
        world.Clock.At = Start.AddMinutes(30);
        await ShowsAsync("the short round is over", null, "5h 已重置 · 周 上次 59%", QuotaAssessmentSeverity.Stale);
        await provider.StopAsync();
        Console.WriteLine("PASS the tray and the small windows have the same numbers");
    }

    // Google may have several accounts. A name stays with its account while that is there.
    internal static async Task GoogleNamesAsync()
    {
        using var world = new World();
        (OverviewBalance, OverviewLine) G(string scope, string owner, double? left) => Pool("google", scope, null, left, Start, owner: owner);
        await world.ReadAsync(Quota([], G("g1", "b", 90), G("g2", "c", 80)));
        world.Shows("two accounts", "google-2.gemini.7d=80:current google.gemini.7d=90:current");
        // A third one that Google lists first, and nothing of it has been read.
        world.Held = ["g1", "g2"];
        world.Tracker.Advance(SnapshotSource.Ag, scopeChanged: true);
        await world.ReadAsync(Quota([], G("h0", "a", null), G("h1", "b", 90), G("h2", "c", null)));
        world.Shows("one more", "google-2.gemini.7d=80:last google-3.gemini.7d=:none google.gemini.7d=90:current");
        world.Held = ["h0", "h2"];
        world.Tracker.Advance(SnapshotSource.Ag, scopeChanged: true);
        world.Shows("the first one has gone", "google-2.gemini.7d=:none google.gemini.7d=80:last");
        await world.ReadAsync(Quota([], G("i0", "a", 70), G("i2", "c", 80)));
        world.Shows("and what is read then", "google-2.gemini.7d=70:current google.gemini.7d=80:current");
        Console.WriteLine("PASS no Google account gets the number of another one");
    }
}
