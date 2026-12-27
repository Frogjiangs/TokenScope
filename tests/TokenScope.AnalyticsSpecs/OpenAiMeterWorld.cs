using TokenScope.Core.Domain;

// Made-up histories of one weekly meter in which every reading and every call knows where it really belongs: which
// account, which round, which plan, and whether its own evidence holds. The right answer needs nothing but these labels:
// add up the calls of the round on screen, and look up what the meter was made to charge for them. Nothing here uses the
// code under test, its price card included.
//
// Rounds last seven days from the first call, or end early (a reset for everybody, or by hand, often right after 100%).
// Until the first call the reported reset slides along with the clock. After it, it moves by seconds, by minutes, or is
// restated later several times while the percentage goes on. Percentages are whole. Each round has its own allowance and
// its own way of calling, so a call of another round changes the answer.
internal sealed class OpenAiMeterWorld
{
    internal const string Owner = "owner", Stranger = "stranger", Astra = "gpt-6.3-astra", Sol = "gpt-6.2-sol";
    internal const string OtherModel = "gpt-6.1-sol", Unlisted = "gpt-7-unlisted";

    // Proven: its account, window and price hold. Doubt: another row contradicts it. Bare: a call without that evidence.
    internal enum Kind { Proven, Doubt, Bare }

    // Round and Plan number the stretches of the owner's meter. A stranger's rows have round -1.
    internal readonly record struct Tag(int Round, int Plan, Kind Kind);

    internal sealed class Round
    {
        internal DateTimeOffset Start, End, Reset;
        internal double Allowance;                       // plan units in 100 points
        internal double[] Weight = [1, 1, 1, 1];         // points per unit relative to that: Astra, Sol, other, unlisted
        internal int PlanFrom, PlanTo;                   // the plan stretches in it
        internal double PlanFactor = 1;                  // allowance before a change of plan, relative to the one after
    }

    internal readonly List<(ForecastReading Row, Tag Tag)> Readings = [];
    internal readonly List<(ForecastCall Row, Tag Tag)> Calls = [];
    internal readonly List<Round> Rounds = [];
    internal readonly HashSet<string> Weather = [];
    internal readonly List<DateTimeOffset> Moments = [];

    // Included plan units and API dollars per million tokens: fresh, cached, written, out; then the two speed factors.
    private static (decimal Units, decimal Usd) Price(ForecastCall c)
    {
        (decimal In, decimal Cached, decimal Out) plan;
        (decimal In, decimal Cached, decimal Write, decimal Out) api;
        switch (c.Model)
        {
            case Astra: (plan, api) = ((200m, 10m, 1000m), (8m, .4m, 10m, 40m)); break;
            case Sol or OtherModel: (plan, api) = ((50m, 2.5m, 250m), (2m, .1m, 2.5m, 10m)); break;
            default: return default;
        }
        var (included, paid) = (c.Model, c.Tier) switch
        {
            (_, "standard") => (1m, 1m),
            (OtherModel, "fast") => (2.5m, 2m),
            (_, "fast") => (2m, 2m),
            (Sol, "ultrafast") => (6m, 3m),
            _ => (0m, 0m)
        };
        decimal fresh = c.Input - c.Cached;
        return ((fresh * plan.In + c.Cached * plan.Cached + c.Output * plan.Out) * included / 1_000_000m,
            ((fresh - c.CacheWrite) * api.In + c.Cached * api.Cached + c.CacheWrite * api.Write + c.Output * api.Out) * paid / 1_000_000m);
    }

    private static int Bucket(string model) => model switch { Astra => 0, Sol => 1, Unlisted => 3, _ => 2 };

    internal readonly record struct Answer(int Calls, decimal UsdPerMillion, double RoundUsd, double RoundTokens, double Points);

    // A stretch is over once a reading of a later one has come. What still names it after that is late and proves nothing.
    internal DateTimeOffset Until(int round, int plan, DateTimeOffset at) => Readings.Where(r => r.Row.Account == Owner && Seen(r.Row, at)
        && r.Tag.Kind == Kind.Proven && (r.Tag.Round > round || r.Tag.Round == round && r.Tag.Plan > plan)).Select(r => r.Row.At)
        .DefaultIfEmpty(DateTimeOffset.MaxValue).Min();

    // What the page should say about a model: the calls of that stretch, added up, and the allowance the meter really had.
    // After the first 100% paid calls and included ones look the same. Points is what this model used of the round so far.
    internal Answer? Right(string model, int round, int plan, DateTimeOffset at, DateTimeOffset since, bool doubted = false)
    {
        decimal units = 0, usd = 0, tokens = 0;
        int calls = 0;
        var own = new Tag(round, plan, Kind.Proven);
        var until = Until(round, plan, at);
        foreach (var (r, tag) in Readings)
            if (tag == own && r.Used >= 100 && r.At < until && r.At >= since && Seen(r, at)) until = r.At;
        foreach (var (c, tag) in Calls)
        {
            if (tag != own && !(doubted && tag == own with { Kind = Kind.Doubt })) continue;
            if (c.Model != model || c.At >= until || c.At < since || !Seen(c, at)) continue;
            var (u, d) = Price(c);
            units += u;
            usd += d;
            tokens += c.Tokens;
            calls++;
        }
        if (calls == 0) return null;
        var perPoint = Rounds[round].Allowance / Rounds[round].Weight[Bucket(model)] / 100;
        return new(calls, usd * 1_000_000m / tokens, perPoint * 100 * (double)(usd / units), perPoint * 100 * (double)(tokens / units),
            (double)units / perPoint);
    }

    // Everything that had arrived by then.
    internal ForecastInput Input(DateTimeOffset at) => new(
        Readings.Where(r => Seen(r.Row, at)).Select(r => r.Row).ToArray(), Calls.Where(c => Seen(c.Row, at)).Select(c => c.Row).ToArray(), [], []);

    // The same, with only one stretch of the meter in it. Where another row of this account stood, only a mark is left
    // that this instant cannot be read. An answer about that stretch must not change by it.
    internal ForecastInput Alone(int round, int plan, DateTimeOffset at, DateTimeOffset since)
    {
        var until = Until(round, plan, at);
        bool Own(Tag tag, DateTimeOffset time) => tag.Round == round && tag.Plan == plan && time < until;
        var readings = Readings.Where(r => Seen(r.Row, at) && r.Row.At >= since && r.Row.Account == Owner).ToArray();
        var calls = Calls.Where(c => Seen(c.Row, at) && c.Row.At >= since && c.Row.Account != Stranger).ToArray();
        return new(readings.Where(r => Own(r.Tag, r.Row.At)).Select(r => r.Row with { AvailableAt = null }).ToArray(),
            calls.Where(c => Own(c.Tag, c.Row.At)).Select(c => c.Row with { AvailableAt = null }).ToArray(),
            [.. readings.Where(r => !Own(r.Tag, r.Row.At)).Select(r => r.Row.At), .. calls.Where(c => !Own(c.Tag, c.Row.At)).Select(c => c.Row.At)], []);
    }

    private static bool Seen(ForecastReading r, DateTimeOffset at) => r.At <= at && r.Fetched <= at && !(r.AvailableAt > at);
    private static bool Seen(ForecastCall c, DateTimeOffset at) => c.At <= at && !(c.AvailableAt > at);

    // The stretches before that one, the latest first, each with its last reading. A late reading can put a stretch on screen
    // that is over. Then it is an earlier one itself, and the first of them.
    internal IEnumerable<(int Round, int Plan, ForecastReading Last)> Before(int round, int plan, DateTimeOffset at, DateTimeOffset since)
    {
        var over = Until(round, plan, at) < DateTimeOffset.MaxValue;
        for (int k = round; k >= 0; k--)
            for (int p = k < round ? Rounds[k].PlanTo : over ? plan : plan - 1; p >= Rounds[k].PlanFrom; p--)
            {
                var until = Until(k, p, at);
                var last = Readings.Where(r => r.Tag.Round == k && r.Tag.Plan == p && r.Row.At < until && r.Row.At >= since && Seen(r.Row, at))
                    .Select(r => r.Row).MaxBy(r => r.At);
                if (last is not null) yield return (k, p, last);
            }
    }

    // The latest reading names the window on screen.
    internal (ForecastReading Row, Tag Tag) Lead(DateTimeOffset at) =>
        Readings.Where(r => r.Row.Account == Owner && Seen(r.Row, at)).DefaultIfEmpty().MaxBy(r => r.Row?.At);

    internal static ForecastWindow Window(ForecastReading lead) =>
        new("primary", 10080, "codex", lead.At, lead.At, lead.Reset, lead.Used, 100 - lead.Used, new Estimate(100 - lead.Used, 0, 100),
            new("round", ""), "active", new(0, "fresh", []))
        { AccountKeySource = "codex_account_id", Plan = lead.Plan, AccountKey = Owner, WindowKey = "week" };

    internal OpenAiMeterWorld(int seed)
    {
        var random = new Random(seed);
        bool Often(double p) => random.NextDouble() < p;
        double Between(double a, double b) => a + (b - a) * random.NextDouble();
        T One<T>(params T[] of) => of[random.Next(of.Length)];
        bool Trouble(double p, string name) => Often(p) && Weather.Add(name);

        var quick = Trouble(.08, "reset within half an hour");
        var wander = !quick && Trouble(.2, "reset moves by minutes") ? One(1.0, 5, 12, 14) : 0;
        var restated = !quick && wander == 0 && Trouble(.15, "reset restated later");
        var lagging = Trouble(.35, "sessions report late values") ? Between(2, 25) : 0;
        var late = Trouble(.25, "rows arrive late");
        var stranger = Trouble(.35, "another account");
        var bare = Trouble(.2, "calls without evidence") ? Between(.002, .03) : 0;
        var clash = Trouble(.2, "one instant, two values") ? Between(.002, .02) : 0;
        // Only where the window itself stands still is it certain that such calls are wrong.
        var strays = !quick && wander == 0 && !restated && Trouble(.2, "pairs that contradict each other");
        var trace = Trouble(.35, "a few calls of another model");
        var unlisted = Trouble(.2, "a few calls of an unlisted model");
        var planChange = !quick && Trouble(.12, "change of plan");
        var floor = Often(.5);
        var pollEvery = Often(.7) ? Between(4, 60) : 0;
        var sessions = Enumerable.Range(0, random.Next(1, 5)).Select(i => "s" + i).ToArray();
        var used = new HashSet<long>();
        // Two rows share an instant only where that is the point.
        DateTimeOffset Free(DateTimeOffset at)
        {
            var ms = at.ToUnixTimeMilliseconds();
            while (!used.Add(ms)) ms++;
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        static DateTimeOffset Second(DateTimeOffset at) => DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds());
        DateTimeOffset? Arrival(DateTimeOffset at) =>
            late && Often(.05) ? at.AddMinutes(Between(1, 360)) : Often(.5) ? null : at.AddSeconds(Between(0, 3));

        var clock = new DateTimeOffset(2026, 12, 11, 6, 0, 0, TimeSpan.Zero).AddMinutes(random.Next(1440));
        var count = random.Next(2, 6);
        var plan = 0;
        var changing = planChange ? random.Next(count) : -1;
        string Plan(int stretch) => changing >= 0 && stretch == 0 ? "plus" : "pro";
        (double Used, DateTimeOffset Reset, string Plan, int Round, int PlanNo)? before = null;

        for (int k = 0; k < count; k++)
        {
            // Nothing used yet: the window would begin now, whenever that is.
            var idle = Often(.5) ? Between(.1, 10) : 0;
            for (var t = clock.AddSeconds(5); idle > 0 && pollEvery > 0 && t < clock.AddHours(idle); t = t.AddMinutes(Between(1, pollEvery)))
                Row(Free(t), 0, Second(t).AddDays(7), Plan(plan), new(k, plan, Kind.Proven), null);
            var start = clock.AddHours(idle).AddSeconds(10);
            var round = new Round { Start = start, Reset = Second(start).AddDays(7), Allowance = Between(30_000, 90_000), PlanFrom = plan };
            Rounds.Add(round);
            round.Weight[1] = Between(.7, 3);
            round.Weight[2] = Between(.5, 2);
            var points = Often(.25) ? Between(100, 135) : Often(.4) ? Between(.3, 9) : Between(9, 99);
            var early = quick && k < count - 1 && Often(.6) ? Between(4, 28) / 1440 : Often(.55) ? Between(.02, 6.5) : 7;
            if (early < .1) points = Math.Min(points, Between(.3, 12));
            var end = start.AddDays(early);
            round.End = end;

            // When and what: a few busy stretches, each with its own share of the models.
            var size = Math.Max(points / 420, Between(.06, .5));
            var habits = Enumerable.Range(0, 4).Select(_ => (Cached: Between(.4, .97), Out: Between(.002, .05), Write: Between(0, 1),
                Tier: Often(.8) ? "standard" : "fast")).ToArray();
            if (Often(.15)) habits[1].Tier = "ultrafast";
            var shares = Often(.35) ? [1.0, 0, 0] : Often(.3) ? [0, 1.0, 0] : new[] { Between(.1, 1), Between(.1, 1), Often(.3) ? Between(.05, .6) : 0 };
            var busy = Enumerable.Range(0, random.Next(1, 7)).Select(_ =>
            {
                var from = Between(0, 1);
                return (From: from, To: Math.Min(1, from + Between(.02, .5)), Shares: shares.Select(s => s * (Often(.35) ? 0 : Between(.3, 1))).ToArray());
            }).ToArray();
            if (busy.All(b => b.Shares.Sum() == 0)) busy[0].Shares = [.. shares];
            busy = busy.Where(b => b.Shares.Sum() > 0).ToArray();
            var plans = new List<(DateTimeOffset At, int Bucket, double Points)> { (start.AddSeconds(3), Pick(busy[0].Shares), size) };
            for (double sum = size; sum < points; sum += plans[^1].Points)
            {
                var b = busy[random.Next(busy.Length)];
                plans.Add((start.AddSeconds(4) + (end - start.AddSeconds(8)) * Between(b.From, b.To), Pick(b.Shares), size * Between(.3, 1.9)));
            }
            if (trace)
            {
                var rare = random.Next(3);
                for (int i = random.Next(1, 9); i > 0; i--) plans.Add((start + (end - start) * Between(.02, .98), rare, Often(.8) ? 1e-5 : 1e-3));
            }
            if (unlisted)
                for (int i = random.Next(1, 4); i > 0; i--) plans.Add((start + (end - start) * Between(.02, .98), 3, Between(.0001, .05)));
            plans.Sort((a, b) => a.At.CompareTo(b.At));
            // Two calls whose windows end more than the tolerance apart, both close to that of every reading: one is wrong.
            var odd = new Dictionary<int, double>();
            for (int i = strays ? random.Next(1, 4) : 0; i > 0 && plans.Count > 6; i--)
            {
                var j = random.Next(1, plans.Count - 2);
                var sign = One(-1, 1);
                (odd[j], odd[j + random.Next(1, 3)]) = (sign * Between(16, 24), -sign * Between(16, 24));
            }

            // The change of plan keeps the window and rescales the percentage, or it is the first of a new window.
            DateTimeOffset? change = null;
            if (k == changing)
            {
                change = start + (end - start) * Between(.05, .9);
                round.PlanFactor = Between(.1, .5);
            }
            // Later restatements of the same window. Only a percentage above zero proves that it is the same one.
            var restate = new List<(DateTimeOffset At, int Seconds)>();
            if (restated)
                for (int i = random.Next(1, 5); i > 0; i--) restate.Add((start + (end - start) * Between(.1, .95), random.Next(240, 1560)));
            restate.Sort((a, b) => a.At.CompareTo(b.At));
            // A window cannot have begun after it was read, nor be over by then. So its end moves only as far as a reading
            // that has come in allows, with 40 minutes to spare. With less, it could as well be a new window.
            var coming = new List<(DateTimeOffset At, DateTimeOffset Arrived)>();
            var read = start;

            var history = new List<(DateTimeOffset At, double Points)> { (start, 0) };
            double meter = 0;
            double Shown(double value) => Math.Min(100, floor ? Math.Floor(value + 1e-9) : Math.Floor(value + .5));
            double At(DateTimeOffset at)
            {
                int i = history.Count - 1;
                while (i > 0 && history[i].At > at) i--;
                return history[i].Points;
            }
            DateTimeOffset Named(DateTimeOffset at)
            {
                foreach (var row in coming) if (row.Arrived <= at && row.At > read) read = row.At;
                coming.RemoveAll(row => row.Arrived <= at);
                var moved = 0;
                foreach (var (when, seconds) in restate)
                    if (when <= at && Shown(At(when)) >= 1 && read >= start.AddSeconds(moved + seconds + 2400)) moved += seconds;
                var named = round.Reset.AddSeconds(moved + (wander > 0 && read >= start.AddMinutes(35)
                    ? Math.Round(Between(-wander, wander) * 60) : random.Next(0, 3)));
                return named > at ? named : Second(at).AddSeconds(5);
            }
            var stale = before is not null && Often(.5) ? random.Next(1, 5) : 0;
            var poll = start.AddMinutes(pollEvery > 0 ? Between(0, pollEvery) : 1e7);
            for (int turn = 0; turn < plans.Count; turn++)
            {
                var (when, bucket, worth) = plans[turn];
                for (; poll < when && poll < end; poll = poll.AddMinutes(Between(1, pollEvery)))
                {
                    if (change <= poll) Switch();
                    var t = Free(poll);
                    coming.Add((t, Row(t, Shown(At(t)), Named(t), Plan(plan), new(k, plan, Kind.Proven), null)));
                }
                if (change <= when) Switch();
                var at = Free(when);
                var session = One(sessions);
                var model = bucket switch { 0 => Astra, 1 => Sol, 2 => OtherModel, _ => Unlisted };
                var habit = habits[bucket];
                var probe = new ForecastCall(at, bucket == 3 ? Sol : model, habit.Tier, 0, 0, 0, 0, 0);
                var units = worth * round.Allowance * (change is null || plan > round.PlanFrom ? 1 : round.PlanFactor) / 100 / round.Weight[bucket];
                double cached = habit.Cached * Between(.85, 1), outward = habit.Out * Between(.5, 1.5);
                var perToken = (double)Price(probe with { Input = 1_000_000, Cached = (long)(cached * 1_000_000), Output = (long)(outward * 1_000_000) }).Units / 1_000_000;
                var input = Math.Max(1, (long)(units / perToken));
                var hit = (long)(input * cached);
                var output = (long)(input * outward);
                var call = probe with
                {
                    Model = model, Input = input, Cached = hit, Output = output, Reasoning = output / 2, Tokens = input + output,
                    CacheWrite = (long)((input - hit) * habit.Write * Between(.6, 1)), Account = Owner, AvailableAt = Arrival(at)
                };
                call = call with { HasNativeAccountId = true };
                meter += worth;
                history.Add((at, meter));
                // A session may still show the window before, for a few minutes after a reset.
                if (stale > 0 && before is { } old && at < start.AddMinutes(4) && old.Reset > at)
                {
                    stale--;
                    var name = new Tag(old.Round, old.PlanNo, Kind.Proven);
                    Row(at, old.Used, old.Reset, old.Plan, name, session);
                    Calls.Add((call with { PairedReset = old.Reset }, name));
                    continue;
                }
                if (Often(bare))
                {
                    Calls.Add((call with { Account = null, PairedReset = null, HasNativeAccountId = false }, new(k, plan, Kind.Bare)));
                    continue;
                }
                var shown = Shown(At(at.AddSeconds(-(lagging > 0 ? Between(0, lagging) : 0))));
                var named = Named(at);
                var second = Often(clash) ? Math.Clamp(shown + One(-2, 2, 3), 0, 100) : shown;
                var agreed = new Tag(k, plan, second == shown ? Kind.Proven : Kind.Doubt);
                var known = Row(at, shown, named, Plan(plan), agreed, session);
                if (second != shown) Readings.Add((Readings[^1].Row with { Used = second, Session = session + "b" }, agreed));
                else coming.Add((at, known));
                var kind = bucket == 3 ? Kind.Bare : Kind.Proven;
                if (odd.TryGetValue(turn, out var minutes))
                {
                    if (kind == Kind.Proven) kind = Kind.Doubt;
                    named = named.AddMinutes(minutes);
                }
                Calls.Add((call with { PairedReset = named }, new(k, plan, kind)));
            }
            round.PlanTo = plan;
            before = (Shown(meter), Named(end), Plan(plan), k, plan);
            clock = end.AddSeconds(Between(1, 20));

            void Switch()
            {
                change = null;
                plan++;
                history.Add((history[^1].At.AddMilliseconds(1), meter *= round.PlanFactor));
            }

            int Pick(double[] of)
            {
                var x = random.NextDouble() * of.Sum();
                for (int i = 0; i < of.Length; i++) if ((x -= of[i]) < 0) return i;
                return Array.FindLastIndex(of, s => s > 0);
            }
        }
        if (stranger)
        {
            // Someone else on the same plan, now and then, with a meter of their own that may end at nearly the same time.
            var first = Rounds[0].Start;
            var span = Rounds[^1].End - first;
            for (int k = 0; k < 3; k++)
            {
                var from = first + span * Between(0, .9);
                var reset = Often(.3) ? Rounds[^1].Reset.AddMinutes(Between(-20, 20)) : Second(from).AddDays(7);
                var level = Between(0, 60);
                for (int i = random.Next(5, 60); i > 0; i--)
                {
                    var at = Free(from = from.AddMinutes(Between(.1, 40)));
                    var call = new ForecastCall(at, One(Astra, Sol), "standard", 900_000, 300_000, 20_000, 0, 920_000, Account: Stranger,
                        PairedReset: reset, AvailableAt: Arrival(at)) { HasNativeAccountId = true };
                    Calls.Add((call, new(-1, 0, Kind.Proven)));
                    Readings.Add((new(at, at, reset, Math.Min(100, Math.Floor(level += Between(0, 2))), "codex_rollout", Stranger, Session: "x",
                        HasNativeAccountId: true), new(-1, 0, Kind.Proven)));
                }
            }
        }
        // The ledger is not read in the order of time.
        if (Often(.5)) Calls.Sort((a, b) => (a.Row.Tier, a.Row.At).CompareTo((b.Row.Tier, b.Row.At)));

        // Moments of every sort: right after a reset, early, late, at the end. The last rounds are the ones with a past.
        foreach (var r in Rounds.TakeLast(3))
            foreach (var x in new[] { Between(.0001, .01), Between(.01, .15), Between(.15, .6), Between(.6, .999) })
                Moments.Add(r.Start + (r.End - r.Start) * x);

        DateTimeOffset Row(DateTimeOffset at, double value, DateTimeOffset reset, string plan, Tag tag, string? session)
        {
            var arrived = Arrival(at);
            Readings.Add((new(at, at, reset, value, session is null ? "codex_app_server" : "codex_rollout", Owner, plan, Session: session,
                HasNativeAccountId: true, AvailableAt: arrived), tag));
            return arrived ?? at;
        }
    }
}
