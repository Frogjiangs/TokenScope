using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

/// <summary>
/// Claude writes its login file anew every few minutes, and a scan can meet it half-written. Then nobody can say who is
/// signed in, which is not the same as nobody being there: the numbers stay as what was read last until the file tells.
/// Once it tells that the account has gone, they go at once. Accounts and numbers are made up.
/// </summary>
internal static class QuotaFigureLoginSpecs
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static string Text(IEnumerable<QuotaFigure>? figures) =>
        string.Join(" ", (figures ?? []).Select(f => $"{f.Id}={f.Left}:{f.State}" + (f.Hold is null ? "" : "/" + f.Hold)));

    /// <param name="Login">Null: only the label of its owner still names the account, as while its login file cannot be read.</param>
    private sealed record Pool(string Key, string Slot, string Scope, double Left, string? Login, double Read = 0, string State = "active");

    /// <summary>The book, with a host that knows its logins as the real one does: by the key and the scope they were read in.</summary>
    private sealed class World(string? file = null)
    {
        private readonly SnapshotRevisionTracker _tracker = new("one");
        private readonly Dictionary<(string Key, long Epoch), bool?> _logins = [];
        private QuotaFigureBook? _book;
        public DateTimeOffset Now = T0;

        public QuotaFigureBook Book => _book ??= new(_tracker, (_, key, _, epoch) => _logins.GetValueOrDefault((key, epoch), false), file);
        public string Page => Text(Book.Peek(Now));

        /// <summary>One look at the sources. An account that is named by its login is signed in from then on.</summary>
        public void Read(params Pool[] pools)
        {
            var fence = _tracker.Capture();
            foreach (var pool in pools)
                if (pool.Login is not null) _logins[(pool.Key, fence.ScopeEpoch)] = true;
            Book.Take(fence, QuotaFigures.Read(new([.. pools.Select(p => new OverviewBalance("anthropic", p.Key, p.Slot, p.Scope, null, T0.AddMinutes(p.Read),
                p.Scope == "five_hour" ? T0.AddHours(3) : T0.AddDays(3), 100 - p.Left, p.State == "active" ? p.Left : null, null, null, [], p.State, "native", null, [])
                { Owner = p.Login, Account = p.Login is null ? null : "handle-" + p.Slot })], [.. pools.Select(p => new OverviewLine("anthropic", p.Key, p.Scope, [], []) { Pool = new(p.Slot, p.Scope) })]),
                Now, "anthropic"), Now, Now);
        }

        public void ReadOpenAi() => Book.Take(_tracker.Capture(), new(["openai"], [], []), Now, Now);

        /// <summary>What the login files say now of an account that was read: true, false, or null if they cannot be read.</summary>
        public void Says(string key, bool? there, bool newScope = true)
        {
            foreach (var login in _logins.Keys.Where(l => l.Key == key).ToArray()) _logins[login] = there;
            if (newScope) _tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        }

        public void Shows(string what, string expected) => Check(Page == expected, $"{what}: [{Page}] instead of [{expected}]");
    }

    internal static Task UnreadableAsync()
    {
        var world = new World();
        Pool five = new("p1", "personal", "five_hour", 40, "somebody"), week = new("p1", "personal", "weekly_all", 30, "somebody"),
            school = new("s1", "school", "five_hour", 70, "teacher"), off = new("s1", "school", "weekly_all", 100, "teacher", State: "inactive");
        world.Read(five, week, school, off);
        const string schoolAlone = "claude.school.5h=70:current claude.school.7d=100:off/inactive";
        world.Shows("at first", "claude.personal.5h=40:current claude.personal.7d=30:current " + schoolAlone);

        // One of the two cannot be read. The other one has nothing to do with it.
        world.Says("p1", null);
        const string waits = "claude.personal.5h=40:last/unconfirmed claude.personal.7d=30:last/unconfirmed ";
        world.Shows("a login file cannot be read", waits + schoolAlone);
        Check(ReferenceEquals(world.Book.Peek(world.Now), world.Book.Peek(world.Now)), "Every look makes a new list although nothing has changed.");
        world.ReadOpenAi();
        world.Shows("OpenAI is read meanwhile", waits + schoolAlone);
        world.Now = T0.AddMinutes(5);
        world.Read(school with { Left = 68, Read = 5 }, off with { Read = 5 });
        world.Shows("a look that finds only the other account", waits + "claude.school.5h=68:current claude.school.7d=100:off/inactive");
        world.Says("p1", true);
        world.Shows("the file can be read again", "claude.personal.5h=40:current claude.personal.7d=30:current claude.school.5h=68:current claude.school.7d=100:off/inactive");

        // This time the account really was signed out. The files say so without beginning another scope.
        world.Says("p1", null);
        world.Read(school with { Left = 67, Read = 5 }, off with { Read = 5 });
        world.Shows("it cannot be read once more", waits + "claude.school.5h=67:current claude.school.7d=100:off/inactive");
        world.Says("p1", false, newScope: false);
        world.Shows("signed out", "claude.school.5h=67:current claude.school.7d=100:off/inactive");

        // And without a doubt before it, a sign-out takes the numbers with it as ever.
        world.Says("s1", false);
        world.Shows("the other one signed out too", "");

        // Two readings that contradict each other do so whoever is signed in.
        var torn = new World();
        torn.Read(five with { State = "conflict" });
        torn.Says("p1", null);
        torn.Shows("a contradiction", "claude.personal.5h=:conflict/conflict");
        return Task.CompletedTask;
    }

    internal static Task TimeGoesOnAsync()
    {
        var world = new World();
        world.Read(new("p1", "personal", "five_hour", 40, "somebody"), new("p1", "personal", "weekly_all", 30, "somebody"));
        world.Says("p1", null);
        world.Now = T0.AddHours(3);
        world.Shows("the round ends while the file cannot be read", "claude.personal.5h=40:reset/unconfirmed claude.personal.7d=30:last/unconfirmed");
        world.Says("p1", true);
        world.Shows("it can be read again", "claude.personal.5h=40:reset claude.personal.7d=30:last");

        // Another login in its place has numbers of its own, and none of the one before it, whatever the old file says.
        var other = new World();
        other.Read(new("p1", "personal", "five_hour", 40, "somebody"), new("p1", "personal", "weekly_all", 30, "somebody"));
        other.Says("p1", null);
        other.Shows("before another login", "claude.personal.5h=40:last/unconfirmed claude.personal.7d=30:last/unconfirmed");
        other.Read(new Pool("p2", "personal", "five_hour", 90, "another"));
        other.Shows("another login", "claude.personal.5h=90:current");
        other.Says("p2", null);
        other.Read();
        other.Shows("the replacement file cannot be read", "claude.personal.5h=90:last/unconfirmed");
        Check(other.Book.Peek(other.Now) is [{ Owner: "another", ScopeKey: "p2" }], "A prior login owns the replacement's reading.");
        // The label can still select the former account's offline history in the very same slot.
        other.Now = T0.AddMinutes(2);
        other.Read(new Pool("old-label", "personal", "five_hour", 37, null, 1, "unverified"),
            new Pool("old-label", "personal", "weekly_all", 27, null, 1, "unverified"));
        other.Shows("the previous account's label is not proof", "claude.personal.5h=90:last/unconfirmed");
        other.Says("p2", false, newScope: false);
        other.Shows("the replacement signs out", "");

        // Nobody to ask who is signed in: then a change of accounts leaves nothing.
        var tracker = new SnapshotRevisionTracker("alone");
        var book = new QuotaFigureBook(tracker, null);
        book.Take(tracker.Capture(), new(["anthropic"], [new("claude.personal.5h", "anthropic", "personal", 300, "claude_native", 40, T0, T0.AddMinutes(15), T0.AddHours(3))
            { Owner = "somebody", ScopeKey = "p1" }], [new("anthropic", "personal", "somebody", "p1")]), T0, T0);
        Check(Text(book.Peek(T0)) == "claude.personal.5h=40:current", "The book without a host has no number.");
        tracker.Advance(SnapshotSource.Claude, scopeChanged: true);
        Check(Text(book.Peek(T0)) == "", "A number stayed although nobody could be asked for its account: " + Text(book.Peek(T0)));
        return Task.CompletedTask;
    }

    // A label can select offline history. The slot alone cannot prove it is the same login.
    internal static Task LabelledAsync()
    {
        var world = new World();
        Pool login = new("p1", "personal", "five_hour", 40, "somebody"), label = new("label", "personal", "five_hour", 35, null, 3, "unverified");
        world.Read(login);
        world.Says("p1", null);
        world.Now = T0.AddMinutes(3);
        world.Read(label);
        world.Shows("a newer reading with only a label", "claude.personal.5h=40:last/unconfirmed");
        world.Says("p1", true);
        world.Shows("the file can be read again, and nothing new has been verified", "claude.personal.5h=40:current");
        world.Read(login with { Left = 34, Read = 3 });
        world.Shows("read by the login", "claude.personal.5h=34:current");

        world.Says("p1", null);
        world.Read(label with { Left = 38, Read = 1 });
        world.Shows("the label has an older number", "claude.personal.5h=34:last/unconfirmed");
        world.Says("p1", true);
        world.Shows("which was not taken", "claude.personal.5h=34:current");

        world.Says("p1", null);
        world.Read(label with { Left = 33, Read = 3 });
        world.Says("p1", false, newScope: false);
        world.Shows("signed out", "");
        return Task.CompletedTask;
    }

    // The program ends while the file cannot be read. The next one has the numbers, until it sees who is there.
    internal static Task RestartAsync()
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-login-");
        try
        {
            var file = Path.Combine(folder.FullName, "last.json");
            var before = new World(file);
            before.Read(new Pool("p1", "personal", "five_hour", 40, "somebody"));
            before.Says("p1", null);
            before.Book.Keep(ending: true);
            var after = new World(file) { Now = T0.AddMinutes(1) };
            after.Shows("after a start", "claude.personal.5h=40:last/unconfirmed");
            after.Read(new Pool("old-label", "personal", "five_hour", 37, null, 1, "unverified"),
                new Pool("old-label", "personal", "weekly_all", 27, null, 1, "unverified"));
            after.Shows("an offline label cannot replace or extend the restored login", "claude.personal.5h=40:last/unconfirmed");
            Check(after.Book.Peek(after.Now) is [{ Owner: "somebody", LastRun: true }], "A label claimed the restored reading.");
            after.Read(new Pool("p7", "personal", "five_hour", 80, "another"));
            after.Shows("somebody else is there", "claude.personal.5h=80:current");
            var again = new World(file) { Now = T0.AddMinutes(1) };
            again.Read(new Pool("p7", "personal", "five_hour", 39, "somebody", 1));
            again.Shows("the same one is there", "claude.personal.5h=39:current");
        }
        finally { folder.Delete(recursive: true); }
        return Task.CompletedTask;
    }
}
