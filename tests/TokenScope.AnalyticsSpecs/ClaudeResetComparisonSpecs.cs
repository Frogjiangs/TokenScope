using TokenScope.Core.ClaudeCode;
using static ClaudeQuotaWorld;

/// <summary>
/// Random strings of readings of two accounts: early resets with and without a new schedule, usage of somebody else under
/// this name, old lines that arrive late, and what else has been seen. The string knows whose usage each reading shows.
/// </summary>
internal static class ClaudeResetComparisonSpecs
{
    private const string Five = ClaudeQuotaScopes.FiveHour, Week = ClaudeQuotaScopes.WeeklyAll;
    private static readonly string[] Themes =
    [
        "moved", "kept", "together", "five_hour", "seen_late", "jitter", "known_account", "unknown_account", "login_change",
        "close_resets", "late_lines", "server_lag", "mixed"
    ];

    public static async Task RunAsync()
    {
        var scores = await ResetComparison.PlayAsync("claude", Themes, 1, PlayAsync);
        foreach (var (theme, score) in scores)
        {
            Expect(score.Differs == 0, $"{theme}: a restart or another order of reading gave other verdicts.");
            // Events between the last file of one login and the first of the next belong to nobody.
            Expect(score.OwnAtEnd >= (theme is "login_change" or "mixed" ? .8 : .97) * score.Own, $"{theme}: own readings are refused for good: {score}");
            if (theme is not ("unknown_account" or "close_resets" or "mixed"))
                Expect(score.ForeignAtEnd == 0 && score.ForeignShown == 0, $"{theme}: somebody else's usage counts: {score}");
        }
    }

    private static async Task<ResetScore> PlayAsync(int seed, string theme)
    {
        var story = new Story(seed, theme).Play();
        var score = new ResetScore { Strings = 1 };
        await using var world = await CreateAsync();
        var arrived = new Dictionary<DateTimeOffset, Reading>();
        var watches = new Dictionary<(string, string), ResetComparison.Watch>();
        var newest = new Dictionary<(string, string), Reading>();
        var logins = new Dictionary<string, Login>();
        var waiting = new List<Reading>();
        var now = DateTimeOffset.MinValue;
        foreach (var r in story.Readings.OrderBy(r => r.Arrives).ThenBy(r => r.At))
        {
            now = r.Arrives;
            await r.StoreAsync(world);
            arrived[r.At] = r;
            logins[r.Named.Id] = r.Named;
            await world.ResolveAsync(now);

            var own = r.Truth == ReadingTruth.Own && r.Channel != "home";
            if (own)
            {
                foreach (var before in waiting.Where(w => w.Named == r.Named && w.At < r.At && w.Scopes.Intersect(r.Scopes).Any()).ToArray())
                {
                    waiting.Remove(before);
                    if (world.Counts(before.Key, before.Named)) score.OwnByNext++;
                }
                foreach (var scope in r.Scopes)
                    if (!newest.TryGetValue((r.Named.Id, scope), out var known) || known.At < r.At) newest[(r.Named.Id, scope)] = r;
                if (r.At >= story.Since && r.Arrives == r.At)
                {
                    score.Own++;
                    if (world.Counts(r.Key, r.Named)) score.OwnAtOnce++;
                    waiting.Add(r);
                }
            }
            else if (r.Truth == ReadingTruth.Foreign) score.Foreign++;

            foreach (var ((id, scope), last) in newest)
            {
                var shown = world.Shown(logins[id], scope);
                var source = shown is null ? null : arrived.GetValueOrDefault(shown.ObservedAt);
                if (!watches.TryGetValue((id, scope), out var watch)) watches[(id, scope)] = watch = new();
                // The default directory can be ahead of the account's own. The page itself says that a reading is a
                // quarter of an hour old, or that its window is over.
                watch.See(score, now, last.Arrives, source is { Truth: ReadingTruth.Own } && source.At >= last.At, world.Waiting(logins[id], scope) is not null
                    || shown != null && (now - shown.ObservedAt >= TimeSpan.FromMinutes(15) || shown.ResetsAt <= now));
                if (source is not { Truth: ReadingTruth.Foreign, Shown: false }) continue;
                source.Shown = true;
                score.ForeignShown++;
            }
        }
        foreach (var r in arrived.Values)
        {
            if (!world.Counts(r.Key, r.Named)) continue;
            if (r.Truth == ReadingTruth.Foreign) score.ForeignAtEnd++;
            else if (r.Truth == ReadingTruth.Own && r.Channel != "home" && r.At >= story.Since && r.Arrives == r.At) score.OwnAtEnd++;
        }
        // The last reading of a window has no next one; what it is in the end is what the next one finds.
        score.OwnByNext += waiting.Count(w => world.Counts(w.Key, w.Named));

        if (seed / Themes.Length % 4 != 0) return score;
        score.Again = 1;
        var verdicts = world.Verdicts();
        await world.RestartAsync(now);
        var same = ClaudeEarlyResetSpecs.Same(verdicts, world.Verdicts());
        await world.RestartAsync(now, emptyDatabase: true);
        if (!same || !ClaudeEarlyResetSpecs.Same(verdicts, world.Verdicts())) score.Differs = 1;
        return score;
    }

    internal static Window? For(this Answer answer, string scope) => scope == Five ? answer.Five : answer.Week;

    internal sealed record Reading(DateTimeOffset At, DateTimeOffset Arrives, string Channel, Login Named, string? Event, Answer Answer, ReadingTruth Truth)
    {
        public string Key { get; set; } = "";
        public bool Shown { get; set; }
        public async Task StoreAsync(ClaudeQuotaWorld world) => Key = Event is { } window && Answer.For(window) is { Reset: { } reset } one
            ? await world.EventAsync(Channel, At, window == Five ? "five_hour" : "seven_day", one.Percent, reset)
            : await world.FileAsync(Channel, Named, At, Answer);
        public string[] Scopes => Event is { } only ? [only] : new[] { Five, Week }.Where(scope => Answer.For(scope) != null).ToArray();
    }

    /// <summary>One subscriber: usage only grows within a window, a five-hour window begins with the first request.</summary>
    private sealed class Person(Login login, bool five, Random random)
    {
        public Login Login { get; } = login;
        public bool HasFive { get; } = five;
        public DateTimeOffset Week { get; set; }
        public DateTimeOffset? Five { get; set; }
        public double WeekUsed { get; set; } = random.NextDouble() * 85;
        public double FiveUsed { get; set; } = random.NextDouble() * 60;
        private double _scoped = random.NextDouble() * 40;
        private readonly double _pace = 1 + random.NextDouble() * 12;
        private DateTimeOffset _at;

        public void Pass(DateTimeOffset at, bool working = true)
        {
            if (_at == default) _at = at;
            while (at >= Week) (Week, WeekUsed, _scoped) = (Week.AddDays(7), 0, 0);
            if (Five <= at) (Five, FiveUsed) = (null, 0);
            // At most a morning's worth at once, however long nobody looked.
            var hours = Math.Min((at - _at).TotalHours, 4) * random.NextDouble() * 2;
            _at = at;
            if (!working) return;
            WeekUsed = Math.Min(100, WeekUsed + hours * _pace);
            _scoped = Math.Min(100, _scoped + hours * _pace / 3);
            if (!HasFive) return;
            Five ??= Floor(at, TimeSpan.FromMinutes(10)).AddHours(5);
            FiveUsed = Math.Min(100, FiveUsed + hours * _pace * 6);
        }

        public void Reset(DateTimeOffset at, DateTimeOffset? week, bool fiveOnly = false)
        {
            Pass(at);
            (Five, FiveUsed) = (null, 0);
            if (!fiveOnly) (WeekUsed, _scoped, Week) = (0, 0, week ?? Week);
        }

        public Answer Answer(double jitter)
        {
            DateTimeOffset Near(DateTimeOffset time) => time.AddSeconds((random.NextDouble() - .5) * 2 * jitter);
            return new(HasFive ? new Window(Math.Round(FiveUsed, 1), Five is { } end ? Near(end) : null) : null, new Window(Math.Round(WeekUsed, 1), Near(Week)),
                HasFive ? null : new Window(Math.Round(_scoped, 1), Near(Week)));
        }

        public Person Copy() => (Person)MemberwiseClone();

        public static DateTimeOffset Floor(DateTimeOffset at, TimeSpan step) => new(at.Ticks - at.Ticks % step.Ticks, TimeSpan.Zero);
    }

    internal sealed class Story
    {
        public List<Reading> Readings { get; } = [];
        public DateTimeOffset Since { get; }
        private readonly Random _random;
        private readonly List<(DateTimeOffset At, Action<DateTimeOffset> Do)> _ticks = [];
        private readonly HashSet<DateTimeOffset> _taken = [];
        private readonly double _jitter;

        public Story(int seed, string theme)
        {
            _random = new Random(seed * 7919 + 13);
            string[] resets = ["moved", "kept", "together", "five_hour"], troubles = ["known_account", "unknown_account", "login_change", "late_lines", "server_lag"];
            string[] parts = theme == "mixed" ? [Pick(resets), Pick(troubles)] : [theme];
            bool Is(string part) => parts.Contains(part);
            _jitter = Is("jitter") ? 1 + _random.NextDouble() * 85 : .5;

            var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero).AddSeconds(_random.Next(5 * 86400));
            var a = new Person(A, five: true, _random);
            var b = new Person(B, five: false, _random);
            foreach (var person in new[] { a, b })
            {
                person.Week = Hour(start).AddHours(2 + _random.Next(166));
                if (person.HasFive && _random.Next(3) > 0) person.Five = Hour(start).AddHours(1 + _random.Next(4));
            }
            if (Is("close_resets")) b.Week = a.Week.AddSeconds(Between(-360, 360));
            var (x, y) = Is("five_hour") || _random.Next(2) == 0 ? (a, b) : (b, a);

            var turn = start.AddMinutes(Between(12, 25));
            var reset = Is("moved") || Is("kept") || Is("together") || Is("five_hour") || Is("seen_late") || Is("late_lines") || Is("server_lag");
            Since = reset ? turn : start;
            var away = Is("seen_late") ? TimeSpan.FromHours(Between(1.5, 60)) : TimeSpan.Zero;
            var seen = turn + away;
            var end = seen.AddMinutes(Between(35, 55));

            // Both directories name their login once at the beginning, as after a start.
            At(start, t => File(t, a, a.Login));
            At(start.AddSeconds(2), t => File(t, b, b.Login));
            Channel(x, start, turn, 1);
            var home = _random.Next(5) < 2;
            foreach (var (from, to) in away > TimeSpan.Zero ? new[] { (start, turn), (seen, end) } : [(start, end)])
            {
                Channel(y, from, to, 2.5);
                for (var t = from.AddMinutes(1); home && t < to; t = t.AddSeconds(Between(200, 1500))) At(t, now => File(now, x, x.Login, "home"));
            }

            if (reset)
            {
                Person? before = null;
                At(turn, t =>
                {
                    x.Pass(t);
                    before = x.Copy();
                    // Seven days from now, rounded in one way or another, or the usual time of another group.
                    var week = _random.Next(4) == 0 ? Hour(t).AddHours(20 + _random.Next(148))
                        : Person.Floor(t, TimeSpan.FromMinutes(Pick([1 / 60d, 10, 60]))).AddDays(7);
                    var keeps = Is("kept") || !Is("moved") && !Is("together") && _random.Next(4) == 0;
                    x.Reset(t, keeps ? null : week, fiveOnly: Is("five_hour"));
                    if (Is("together")) y.Reset(t, x.Week.AddSeconds(Between(-60, 60)));
                });
                if (Is("server_lag"))
                    for (var i = _random.Next(1, 4); i > 0; i--)
                        At(turn.AddSeconds(Between(1, 90)), t => Any(t, before!, x.Login, ReadingTruth.Before));
                if (Is("late_lines"))
                    for (var i = _random.Next(2, 7); i > 0; i--)
                    {
                        var late = turn.AddMinutes(Between(3, 30));
                        At(turn.AddSeconds(-Between(1, 600)), t => Event(t, x, x.Login, ReadingTruth.Own, late));
                    }
            }

            // Somebody looks once more a little later. What still waits then is refused for good.
            var later = end.AddMinutes(Between(2, 12));
            At(later, t => File(t, y, y.Login));

            if (Is("login_change"))
            {
                // Somebody else logs in there. Its file names the new login some minutes later than its events begin.
                var other = new Person(_random.Next(3) == 0 ? y.Login with { Instance = x.Login.Instance } : Unknown(x), x.HasFive, _random)
                    { Week = Hour(start).AddHours(3 + _random.Next(160)) };
                if (other.Login.Id == y.Login.Id) other = y;
                var login = other.Login with { Instance = x.Login.Instance };
                var change = reset ? turn.AddMinutes(Between(10, 25)) : turn;
                var named = change.AddMinutes(Between(.5, 10));
                Channel(x, turn, change, 1);
                for (var t = change.AddSeconds(Between(5, 60)); t < named; t = t.AddSeconds(Between(20, 200)))
                    At(t, now => Event(now, other, x.Login, ReadingTruth.Foreign));
                At(named, t => File(t, other, login));
                Channel(other, named, end, 1, login);
                At(later.AddSeconds(5), t => File(t, other, login));
                return;
            }
            At(later.AddSeconds(5), t => File(t, x, x.Login));

            var known = Is("known_account") || Is("close_resets") && _random.Next(2) == 0;
            if (known || Is("unknown_account"))
            {
                var other = known ? y : new Person(Unknown(x), x.HasFive, _random) { Week = Hour(start).AddHours(3 + _random.Next(160)) };
                if (!known && _random.Next(2) == 0) (other.WeekUsed, other.FiveUsed) = (_random.NextDouble() * 3, _random.NextDouble() * 3);
                // Sometimes the account itself is quiet meanwhile, and goes on afterwards.
                var from = reset ? turn.AddMinutes(Between(2, 15)) : turn;
                var until = from.AddMinutes(Between(4, 22));
                if (_random.Next(10) < 3)
                {
                    Channel(x, turn, from, 1);
                    Channel(x, until, end, 1);
                }
                else Channel(x, turn, end, 1);
                var count = _random.Next(1, 9);
                for (var i = 0; i < count; i++)
                    At(from.AddSeconds(Between(0, (until - from).TotalSeconds)), t => Any(t, other, x.Login, ReadingTruth.Foreign, home: true));
                return;
            }
            Channel(x, seen, end, 1);
        }

        private static Login Unknown(Person instead) =>
            new("33333333-3333-4333-8333-333333333333", "cccccccc-3333-4333-8333-333333333333", instead.Login.Instance);

        private T Pick<T>(T[] from) => from[_random.Next(from.Length)];
        private double Between(double low, double high) => low + _random.NextDouble() * (high - low);
        private static DateTimeOffset Hour(DateTimeOffset at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerHour, TimeSpan.Zero);
        private void At(DateTimeOffset at, Action<DateTimeOffset> act) => _ticks.Add((at, act));

        /// <summary>The files and events of somebody's own instance while it is in use, spaced as they really are.</summary>
        private void Channel(Person person, DateTimeOffset from, DateTimeOffset to, double slower, Login? named = null)
        {
            for (var t = from.AddSeconds(Between(3, 200)); t < to; t = t.AddSeconds(slower * (_random.Next(20) == 0 ? Between(600, 1500) : Between(100, 400))))
                At(t, now => File(now, person, named ?? person.Login));
            for (var t = from.AddSeconds(Between(3, 300)); t < to; t = t.AddSeconds(slower * Between(60, 500)))
                At(t, now => Event(now, person, named ?? person.Login));
        }

        private void Any(DateTimeOffset at, Person source, Login named, ReadingTruth truth, bool home = false)
        {
            var kind = _random.Next(4);
            if (kind < 2) Event(at, source, named, truth);
            else File(at, source, named, home && kind == 3 ? "home" : null, truth);
        }

        private void File(DateTimeOffset at, Person source, Login named, string? channel = null, ReadingTruth truth = ReadingTruth.Own)
        {
            if (truth != ReadingTruth.Before) source.Pass(at);
            Readings.Add(new(at, at, channel ?? "t3:" + named.Instance, named, null, source.Answer(_jitter), truth));
        }

        private void Event(DateTimeOffset at, Person source, Login named, ReadingTruth truth = ReadingTruth.Own, DateTimeOffset? arrives = null)
        {
            if (truth != ReadingTruth.Before) source.Pass(at);
            var answer = source.Answer(_jitter);
            // An account that has no five-hour window never had one to compare with. No rule asks that yet.
            var window = answer.Five is { Reset: not null } && named.Id != B.Id && _random.Next(10) < 7 ? Five : Week;
            Readings.Add(new(at, arrives ?? at, named.Instance, named, window, answer, truth));
        }

        /// <summary>Plays the ticks in the order of time, because usage grows with it.</summary>
        public Story Play()
        {
            foreach (var (at, act) in _ticks.OrderBy(t => t.At))
            {
                // The time of a reading is its name here.
                var ms = new DateTimeOffset(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
                while (!_taken.Add(ms)) ms = ms.AddMilliseconds(1);
                act(ms);
            }
            return this;
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
