using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using static ClaudeQuotaWorld;

/// <summary>What the list of figures says while a newer reading waits for its verdict, once it counts, and when it was wrong after all.</summary>
internal static class QuotaFigureResetSpecs
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WeekA = new(2026, 12, 17, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WeekB = new(2026, 12, 16, 17, 0, 0, TimeSpan.Zero);

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static string Text(IEnumerable<QuotaFigure>? figures) => string.Join(" ", (figures ?? []).Select(f => $"{f.Id}={f.Left}:{f.State}"));

    /// <summary>The readings take the real way: store, verdicts, pools, balances, figures and the book that every page reads.</summary>
    private sealed class Page(ClaudeQuotaWorld world, Login login, string slot)
    {
        private readonly SnapshotRevisionTracker _tracker = new("one");
        private QuotaFigureBook? _book;

        public async Task<string> AtAsync(DateTimeOffset now)
        {
            await world.ResolveAsync(now);
            var index = world.Store.CapturePools();
            var identity = new ClaudeAccountIdentityMap("verified", login.Key, "org", "max", "tier");
            var pools = index.Accounts.First(a => a.Matches(ClaudeQuotaSignalKeys.Digest(login.Id))).Pools
                .Select(raw => ClaudeSchemeBService.ProjectPool("scope", ClaudeCapacityResponse.Measure(raw with { PlanConfirmed = true }, identity, now), false)).ToArray();
            var quota = LocalDashboardHost.ProjectClaudeOverviewQuota(new("", 0, 0, default, now, null, "complete", "ready", false, [],
                [new(slot, login.Key, "scope", "ready", [], pools, [], [], false, [], [], null) { Handle = identity.AccountKey }], null, null) { Verdicts = index.Number });
            _book ??= new(_tracker, null);
            _book.Take(_tracker.Capture(), QuotaFigures.Read(quota, now, "anthropic"), now, now);
            return Text(_book.Peek(now));
        }

        public string? Account(string id) => _book!.Peek(T0)!.First(f => f.Id == id).Account;
        public DateTimeOffset? TakenBack(string id) => _book!.Peek(T0)!.First(f => f.Id == id).TakenBack;
    }

    internal static async Task ClaudeWaitsAsync()
    {
        await using var world = await CreateAsync();
        var page = new Page(world, A, "school");
        var window = T0.AddHours(3);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(9), "five_hour", 71, window);
        var before = await page.AtAsync(T0.AddMinutes(9));
        Check(before == "claude.school.5h=29:current claude.school.7d=60:current", "Before the reset: " + before);
        Check(page.Account("claude.school.5h") == A.Key, "The list does not say whose it is by the name of the ledger.");
        // The new reset time waits for the next reading. Until then the old number is what was left last.
        var at = T0.AddMinutes(10);
        var again = at.AddHours(5);
        await world.EventAsync("one", at, "five_hour", 1, again);
        await world.ResolveAsync(at.AddSeconds(-61));
        Check(world.Shown(A, ClaudeQuotaScopes.FiveHour) is { Held: null }, "A reading 61 seconds ahead put the old one in doubt.");
        await world.ResolveAsync(at.AddSeconds(-30));
        Check(world.Shown(A, ClaudeQuotaScopes.FiveHour)?.Held?.ObservedAt == at, "A reading 30 seconds ahead was missing from the waiting list.");
        var waits = await page.AtAsync(at);
        Check(waits == "claude.school.5h=29:last claude.school.7d=60:current", "While the new reading waits: " + waits);
        await world.FileAsync("t3:one", A, T0.AddMinutes(11), new(new(1.4, again), new(40.2, WeekA)));
        var after = await page.AtAsync(T0.AddMinutes(11));
        Check(after == "claude.school.5h=98.6:current claude.school.7d=59.8:current", "Once it counts: " + after);
    }

    internal static Task CodexWaitsAsync()
    {
        var now = T0;
        QuotaWindowStatus Codex(QuotaWaitingReading? waiting) => new("primary", 40, 10080, now.AddDays(2), "pro", QuotaSources.CodexAppServerV2, now.AddMinutes(-3),
            now.AddMinutes(-3), waiting is not null, waiting is not null, false, ProvenanceGrade.OfficialLive) { AccountKey = "a", Waiting = waiting };
        string Shown(QuotaWaitingReading? waiting) => Text(QuotaFigures.Build(new([], []) { CodexWindows = [Codex(waiting)] }, now));
        Check(Shown(null) == "openai.7d=60:current", "An ordinary reading: " + Shown(null));
        var waits = Shown(new(now.AddMinutes(-1), 0, now.AddDays(7)));
        Check(waits == "openai.7d=60:last", "While a newer reading waits: " + waits);
        return Task.CompletedTask;
    }

    // Events look like a reset of the account, until a file shows that they are of somebody with another week.
    internal static async Task ClaudeIsWithdrawnAsync()
    {
        await using var world = await CreateAsync();
        var page = new Page(world, A, "school");
        var window = T0.AddHours(3);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 70, window);
        await world.EventAsync("one", T0.AddMinutes(1.5), "seven_day", 40, WeekA);
        await page.AtAsync(T0.AddMinutes(2));
        var guess = T0.AddMinutes(10).AddHours(5);
        await world.EventAsync("one", T0.AddMinutes(11), "five_hour", 1, guess);
        await world.EventAsync("one", T0.AddMinutes(12), "five_hour", 2, guess);
        await world.FileAsync("t3:one", A, T0.AddMinutes(13), new(null, null));
        var guessed = await page.AtAsync(T0.AddMinutes(13));
        Check(guessed == "claude.school.5h=98:current claude.school.7d=60:current", "The events were not believed, so there is nothing to withdraw: " + guessed);
        await world.FileAsync("t3:one", A, T0.AddMinutes(14), new(new(3, guess), new(33, T0.AddDays(5))));
        var withdrawn = await page.AtAsync(T0.AddMinutes(14));
        Check(world.Shown(A, ClaudeQuotaScopes.FiveHour) is { Percent: 70 }, "The store did not withdraw them.");
        Check(withdrawn == "claude.school.5h=30:last claude.school.7d=60:last", "Somebody else's number stays after it was withdrawn: " + withdrawn);
        // An open page has the later reading and goes by times. It is told, also if it asks only after the next read.
        Check(await page.AtAsync(T0.AddMinutes(15)) == withdrawn && page.TakenBack("claude.school.5h") == T0.AddMinutes(12), "Pages are not told what was taken back.");
        await world.EventAsync("one", T0.AddMinutes(16), "five_hour", 72, window);
        var goesOn = await page.AtAsync(T0.AddMinutes(16));
        Check(goesOn.StartsWith("claude.school.5h=28:current ", StringComparison.Ordinal) && page.TakenBack("claude.school.5h") is null, "The account's own reading afterwards: " + goesOn);
    }

    // A reset is one reset, whether its first reading waited, was believed at once or was somebody else's.
    internal static Task CountsAsync()
    {
        static int Count(params (double Minute, double? Used, DateTimeOffset? Reset)[] rows) =>
            QuotaResets.Mark([.. rows.Select(r => (T0.AddMinutes(r.Minute), r.Used, r.Reset))]).Count(mark => mark);
        var moved = T0.AddMinutes(20).AddDays(7);
        // Refused readings keep their time and have no value.
        Check(Count((0, 61, WeekB), (21, null, moved), (22, null, moved)) == 0, "A reading that waits was counted.");
        Check(Count((0, 61, WeekB), (21, 0, moved), (22, 1, moved), (30, 2, moved)) == 1, "A confirmed reset was not counted once.");
        Check(Count((0, 61, WeekB), (21, null, moved), (24, 61.5, WeekB), (27, 62, WeekB)) == 0, "A withdrawn reset was counted.");
        Check(Count((0, 61, WeekB), (21, 0, moved), (23, 61, WeekB), (24, 1, moved)) == 1, "A late answer from before the reset made two of it.");
        // Codex: polls of a week nobody has used yet, which waited and were then all accepted.
        Check(Count([(0, 98, T0.AddDays(2)), .. Enumerable.Range(1, 5).Select(i => (i * 5.05, (double?)0, (DateTimeOffset?)T0.AddMinutes(i * 5.05).AddDays(7))),
            (60, 1, T0.AddMinutes(58).AddDays(7)), (90, 3, T0.AddMinutes(58).AddDays(7))]) == 1, "Polls of an unused week made more than one reset.");
        // Twice within two hours.
        Check(Count((0, 61, WeekB), (21, 0, moved), (60, 9, moved), (100, 0, moved.AddMinutes(75)), (110, 1, moved.AddMinutes(75))) == 2, "Two resets are not two.");
        return Task.CompletedTask;
    }
}
