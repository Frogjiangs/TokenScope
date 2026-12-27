using System.Reflection;
using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using static OpenAiMeterJudge;

// What is said about a model in the weekly round on screen comes from that round's own calls, or it is, whole, what the
// latest earlier round says by itself, and then a note says so. First the known ways to mix the two, with amounts that can
// be checked by hand, then made-up histories against an answer of their own (OpenAiMeterWorld, OpenAiMeterJudge).
//
// Unless a case says otherwise, a point of the meter costs 2M fresh Astra tokens: 400 plan units and $16, so 100 points
// are $1,600 at $8 per 1M. Written to the cache, the same tokens cost the same units but $20: $2,000 at $10 per 1M.
internal static class OpenAiMeterRoundSpecs
{
    private const string Owner = "owner-rounds", Astra = "gpt-6.3-astra", Sol = "gpt-6.2-sol";
    private const long Point = 2_000_000;
    private static readonly DateTimeOffset Base = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Base.AddDays(5);
    private const string FromEarlier = "这一轮的数据还不够，用的是上一轮的";

    private static DateTimeOffset T(int tick, double minute = 0) => Base.AddMinutes(10 * tick + minute);
    private static ForecastReading Read(int tick, double used, DateTimeOffset? reset = null) =>
        new(T(tick), T(tick), reset ?? Reset, used, "codex_rollout", Owner, Session: "a", HasNativeAccountId: true);
    private static ForecastReading[] Climb(int from, int count, double used, DateTimeOffset? reset = null) =>
        [.. Enumerable.Range(0, count).Select(i => Read(from + i, used + i, reset))];
    private static ForecastCall Spend(int tick, long tokens = Point, DateTimeOffset? reset = null, bool written = false, double minute = -1,
        string model = Astra) => new(T(tick, minute), model, "standard", tokens, 0, 0, 0, tokens, CacheWrite: written ? tokens : 0,
            Account: Owner, PairedReset: reset ?? Reset) { HasNativeAccountId = true };
    private static ForecastCall[] Each(int from, int count, DateTimeOffset? reset = null, bool written = false) =>
        [.. Enumerable.Range(from, count).Select(i => Spend(i, reset: reset, written: written))];
    private static ForecastWindow Window(DateTimeOffset at, DateTimeOffset reset, double used = 50) =>
        new("primary", 10080, "codex", at, at, reset, used, 100 - used, new Estimate(100 - used, 0, 100), new("round", ""), "active", new(0, "fresh", []))
        { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = Owner, WindowKey = "week" };

    // Looked up by name. So this file also compiles against the source before the change, and the cases are seen to fail there.
    private static readonly PropertyInfo?[] Marks = [.. new[] { "AstraBack", "SolBack" }.Select(name =>
        typeof(OpenAiPerModelCalibration).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))];

    internal static (Quote Astra, Quote Sol) Measure(ForecastInput input, ForecastWindow window, DateTimeOffset at) =>
        OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(input, window, at) is { } fit
            ? (new(fit.Astra63RoundUsd, fit.Astra63UsdPerM, Marks[0]?.GetValue(fit) is > 0),
                new(fit.Sol62RoundUsd, fit.Sol62UsdPerM, Marks[1]?.GetValue(fit) is > 0)) : default;

    internal static async Task RunAsync()
    {
        var failures = new List<string>();
        KnownMixtures(failures);
        await TheNoteReachesThePagesAsync(failures);
        await TheReasonReachesThePagesAsync(failures);
        AServiceThatRunsOn(failures);
        await TheRatioIsOfOneRoundAsync(failures);
        await SavedFiguresStayInTheirRoundAsync(failures);
        var tally = OpenAiMeterJudge.Run(1, 250, Measure);
        // Out of 40,000 histories these are the ones that a rule which looked right got wrong.
        foreach (var seed in new[] { 142, 2494, 6610, 8817, 13635, 14785, 23826, 27270, 35233, 37393 }) Judge(seed, Measure, tally);
        for (int i = 0; i < Faults.Length; i++)
            if (tally.Wrong[i] > 0) failures.Add($"made-up histories: {Faults[i]}, {tally.Wrong[i]} of {tally.Cases}: {tally.First[i]?.Text}");
        if (tally.Own < 500 || tally.Earlier < 300 || tally.None < 300)
            failures.Add($"made-up histories test too little: {tally.Own} own, {tally.Earlier} earlier, {tally.None} without a figure");
        if (failures.Count > 0) throw new InvalidOperationException("OpenAI meter rounds: " + string.Join(" | ", failures));
    }

    // Any number of made-up histories: --openai-meter-rounds <first seed> <count>
    internal static int Run(string first, string count)
    {
        var tally = OpenAiMeterJudge.Run(int.Parse(first), int.Parse(count), Measure);
        Console.WriteLine($"{tally.Worlds} histories, {tally.Cases} cases: {tally.Own} own, {tally.Earlier} earlier, {tally.None} none");
        for (int i = 0; i < Faults.Length; i++) Console.WriteLine($"{Faults[i]}: {tally.Wrong[i]} {tally.First[i]?.Text}");
        foreach (var (name, errors) in new[] { ("this", tally.OwnTokens), ("an earlier", tally.EarlierTokens) })
            Console.WriteLine($"Tokens of {name} round off by {Tally.At(errors, .5):P1} (median), {Tally.At(errors, .95):P1} (95 of 100); mean {errors.DefaultIfEmpty().Average():P1}");
        return tally.Wrong.Sum() == 0 ? 0 : 1;
    }

    private static void KnownMixtures(List<string> failures)
    {
        void Case(string name, IEnumerable<ForecastReading> readings, IEnumerable<ForecastCall> calls, int at,
            (decimal Round, decimal Price, bool Earlier)? astra, (decimal Round, decimal Price, bool Earlier)? sol = null, DateTimeOffset? reset = null)
        {
            var got = Measure(new([.. readings], [.. calls], [], []), Window(T(at, 1), reset ?? Reset), T(at, 1));
            void Hold(string model, Quote quote, (decimal Round, decimal Price, bool Earlier)? want)
            {
                static bool Near(decimal? a, decimal b) => a is { } x && Math.Abs(x - b) <= .00001m * b;
                if (want is { } w ? Near(quote.RoundUsd, w.Round) && Near(quote.UsdPerMillion, w.Price) && quote.Earlier == w.Earlier : !quote.Given) return;
                failures.Add($"{name}: {model} {(quote.Given ? $"${quote.RoundUsd:F2} at ${quote.UsdPerMillion:F4}" : "none")}{(quote.Earlier ? " earlier" : "")}"
                    + $", not {(want is { } v ? $"${v.Round} at ${v.Price}{(v.Earlier ? " earlier" : "")}" : "none")}");
            }
            Hold("Astra", got.Astra, astra);
            Hold("Sol", got.Sol, sol);
        }
        DateTimeOffset early = Reset.AddMinutes(-20), late = Reset.AddMinutes(20), later = Reset.AddMinutes(40);
        (decimal, decimal, bool) fresh = (1600, 8, false), written = (2000, 10, false);

        // Every reading says R. Two calls say R-20 and R+20: they cannot both be of this round, and nothing tells which one is.
        Case("two calls 40 minutes apart in one interval", Climb(0, 8, 10),
            [.. Each(1, 6), Spend(7, Point / 2, early, written: true, minute: -3), Spend(7, Point / 2, late, written: true)], 7, fresh);
        Case("two calls 40 minutes apart in two intervals", Climb(0, 8, 10),
            [.. Each(1, 5), Spend(6, reset: early, written: true), Spend(7, reset: late, written: true)], 7, fresh);

        // Reset by hand twenty minutes after the first call. The two windows end within the tolerance of each other.
        DateTimeOffset one = T(0).AddDays(7), two = T(2).AddDays(7);
        Case("two rounds that end 20 minutes apart", [Read(0, 0, one), Read(1, 3, one), .. Climb(2, 8, 0, two)],
            [Spend(1, 3 * Point, one, written: true), .. Each(3, 7, two)], 9, fresh, reset: two);
        // The same after 51 minutes, when the end of the first window had been restated by 29. It has moved less since then.
        DateTimeOffset moved = one.AddMinutes(29), next = T(5, 1).AddDays(7);
        Case("two rounds, the first one with an end that was restated", [Read(0, 0, one), Read(1, 2, one), Read(2, 4, one), Read(4, 6, one), Read(5, 8, moved), .. Climb(6, 8, 0, next)],
            [.. new[] { 1, 2, 4 }.Select(i => Spend(i, 2 * Point, one, written: true)), Spend(5, 2 * Point, moved, written: true), .. Each(7, 7, next)], 13, fresh, reset: next);
        // The other way round, on another meter: too few points in the new one, so the figures are those of the old one.
        Case("the round before, 25 minutes long", [.. Enumerable.Range(0, 6).Select(i => Read(0, i + 1, one) with { At = T(0, 4 * i), Fetched = T(0, 4 * i) }),
            Read(3, 0, T(2, 5).AddDays(7)), Read(4, 1, T(2, 5).AddDays(7))],
            [.. Enumerable.Range(1, 5).Select(i => Spend(0, reset: one, written: true, minute: 4 * i - 1)), Spend(4, reset: T(2, 5).AddDays(7))], 4,
            (2000, 10, true), reset: T(2, 5).AddDays(7));

        // A call of the next window, twenty minutes after the first one began, that is known before the reading beside it.
        Case("a call of the next round without its reading", [.. Enumerable.Range(0, 8).Select(i => Read(0, i + 1, one) with { At = T(0, 2 * i), Fetched = T(0, 2 * i) })],
            [.. Enumerable.Range(1, 7).Select(i => Spend(0, reset: one, minute: 2 * i - 1)), Spend(2, reset: two, written: true, minute: 0)], 2, fresh, reset: one);

        // The end of the window is restated twice while the percentage goes on from where it was. It is one round, so the
        // calls before that count as well: 6 written and 8 fresh points, $248 for 28M tokens and 5,600 units.
        Case("a round whose end is restated", [.. Climb(0, 7, 10), .. Climb(7, 4, 17, late), .. Climb(11, 4, 21, later)],
            [.. Each(1, 6, written: true), .. Each(7, 4, late), .. Each(11, 4, later)], 14, (40_000m * 248 / 5600, 248m / 28, false), reset: later);
        Case("a round whose end is restated by 39 minutes at once", [.. Climb(0, 7, 10), .. Climb(7, 8, 17, Reset.AddMinutes(39))],
            [.. Each(1, 6, written: true), .. Each(7, 8, Reset.AddMinutes(39))], 14, (40_000m * 248 / 5600, 248m / 28, false), reset: Reset.AddMinutes(39));

        // Nothing is used for an hour, and every poll names an end a week away. With the first call it stands still, and
        // later it wanders by minutes, towards those the polls named. All 8 calls count, two of them written: $136 for 16M.
        DateTimeOffset begun = T(6).AddDays(7);
        double[] wander = [0, 0, 0, 0, 2, -6, 3, -7, 0];
        Case("an unused window that moves along, then one that wanders", [.. Enumerable.Range(0, 6).Select(i => Read(i, 0, T(i).AddDays(7)) with { Source = "codex_app_server", Session = null }),
            .. wander.Select((minutes, i) => Read(6 + i, i, begun.AddMinutes(minutes)))],
            [.. wander.Select((minutes, i) => Spend(6 + i, reset: begun.AddMinutes(minutes), written: minutes < 0)).Skip(1)], 14, (1700, 8.5m, false), reset: begun);

        // One reading that is not of this round: another plan, a full meter, a later end. Neither the price before it nor the
        // price after it may be lost, and the calls beside it keep their own.
        foreach (var (name, odd) in new[] { ("another plan", Read(4, 13, later) with { Plan = "plus" }), ("a full meter elsewhere", Read(4, 100, later)),
            ("a later end", Read(4, 13, later)) })
            Case("a single reading of " + name, [.. Climb(0, 4, 10), odd, .. Climb(5, 7, 13)], [.. Each(1, 3), .. Each(6, 6)], 11, fresh);
        // The same with an end that moves by twenty minutes before it.
        Case("a single later end, then the one before", [.. Climb(0, 3, 10), .. Climb(3, 3, 13, late), Read(6, 15, later), Read(7, 15, Reset.AddMinutes(25))],
            [.. Each(1, 2), .. Each(3, 3, late)], 7, fresh, reset: Reset.AddMinutes(25));

        // The meter rounds. It says 1% as soon as half of it is used, and that is no price for a whole one.
        Case("the first percent of a round", Climb(0, 8, 0), [Spend(1, Point / 2), .. Each(2, 6)], 7, fresh);

        // One interval of 10M Astra tokens and five in which Astra had one token each. That is a single observation.
        Case("one large interval and five with a trace", [Read(0, 10), .. Climb(1, 6, 14)],
            [Spend(1, 5 * Point), .. Enumerable.Range(2, 5).SelectMany(i => new[] { Spend(i, 5 * Point, model: Sol), Spend(i, 1, minute: -2) })], 6,
            null, (2000, 2, false));

        // Two of eleven intervals took a little more, and just there another model was called once. By the numbers that call
        // gave something back. The nine others say what Astra costs.
        Case("a few calls of another model", Climb(0, 12, 10), [.. Enumerable.Range(1, 11).Select(i => Spend(i, i is 3 or 7 ? Point + Point / 10 : Point)),
            Spend(3, 1000, model: "gpt-6.1-sol", minute: -2), Spend(7, 1000, model: "gpt-6.1-sol", minute: -2)], 11, fresh);

        // Two points are too few. The round before had seven, all of them written to the cache.
        var last = Reset.AddDays(-7);
        ForecastReading[] past = Climb(-400, 8, 30, last), now = Climb(0, 3, 0);
        Case("two points so far, seven in the round before", [.. past, .. now], [.. Each(-399, 7, last, written: true), .. Each(1, 2)], 2, (2000, 10, true));
        Case("two points so far and no round before", now, Each(1, 2), 2, null);
        Case("six points so far, seven in the round before", [.. past, .. Climb(0, 7, 0)],
            [.. Each(-399, 7, last, written: true), .. Each(1, 6)], 6, fresh);
        // Each model by itself: Sol has six points in this round, Astra only in the one before.
        Case("one model in each of two rounds", [.. past, .. Climb(0, 7, 0)],
            [.. Each(-399, 7, last, written: true), .. Enumerable.Range(1, 6).Select(i => Spend(i, 4 * Point, model: Sol))], 6, (2000, 10, true), (1600, 2, false));

        // The larger plan begins inside the window. What the smaller one paid has nothing to say about it.
        Case("another plan before", [.. Climb(0, 7, 10).Select(r => r with { Plan = "plus" }), .. Climb(7, 8, 4)],
            [.. Each(1, 6, written: true), .. Each(8, 7)], 14, fresh);
        // Calls after the first 100% are paid for. They look the same and prove nothing about the round.
        Case("calls on a full meter", [.. Climb(0, 8, 93), Read(8, 100), Read(9, 100)], [.. Each(1, 7), .. Each(8, 2, written: true)], 9, fresh);
        // Everything of this round is paid the same way, so nothing above can pass by losing a price.
        Case("only written tokens", Climb(0, 8, 10), Each(1, 7, written: true), 7, written);
    }

    private static async Task<HeroOpenAiColumn> Overview(DirectoryInfo root, DateTimeOffset at, DateTimeOffset reset, double used,
        OpenAiPerModelCalibration? fit, ForecastWindow? forecast = null)
    {
        var lead = new QuotaWindowStatus("primary", used, 10080, reset, "pro", "codex_jsonl", at, at, false, false, false,
            ProvenanceGrade.OfficialLive) { AccountKey = Owner };
        return (await OverviewHeroEstimates.BuildAsync(at, null, fit is null ? null : forecast ?? Window(at, reset, used), null, lead, root.FullName,
            null, null, null, null, new SnapshotRevisionTracker("rounds"), OverviewT3.Missing, default, openAiFit: fit)).Openai;
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, value.GetType(),
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    // Astra has six fresh points in this round, $1,600. Sol has figures only in the round before, $1,600, where Astra's were
    // all written, $2,000. So Sol drains 1.25 times as fast. Across the two rounds it would seem to be 1.
    private static async Task TheRatioIsOfOneRoundAsync(List<string> failures)
    {
        var last = Reset.AddDays(-7);
        var at = T(6, 1);
        var fit = OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new([.. Climb(-400, 14, 30, last), .. Climb(0, 7, 0)],
            [.. Each(-399, 7, last, written: true), .. Enumerable.Range(-392, 6).Select(i => Spend(i, 4 * Point, last, model: Sol)), .. Each(1, 6)], [], []),
            Window(at, Reset, 6), at);
        DirectoryInfo root = Directory.CreateTempSubdirectory("meter-rounds-"), restarted = Directory.CreateTempSubdirectory("meter-rounds-");
        try
        {
            var shown = await Overview(root, at, Reset, 6, fit);
            File.Copy(Path.Combine(root.FullName, "hero-calibration-cache.json"), Path.Combine(restarted.FullName, "hero-calibration-cache.json"));
            foreach (var (where, column) in new[] { ("overview", shown), ("overview after a restart", await Overview(restarted, at.AddSeconds(5), Reset, 6, null)) })
                if (column.Models is not [{ ApiRefRoundUsd: 1600m }, { ApiRefRoundUsd: 1600m, WeightRatio: 1.25m }])
                    failures.Add($"the ratio of two models, {where}: {Json(column)}");
            var detail = OverviewHeroEstimates.WithModelEstimates(new([new(Astra, null, null, "fixture"), new(Sol, null, null, "fixture")], "fixture."),
                Window(at, Reset, 6), fit!.Value, at);
            if (!Json(detail.Models[1]).Contains("\"weightRatio\":1.25")) failures.Add($"the ratio of two models, quota answer: {Json(detail)}");
        }
        finally
        {
            root.Delete(recursive: true);
            restarted.Delete(recursive: true);
        }
    }

    // The words are there wherever the figures are: on the overview, after a restart, and in the text of the detail page.
    // With enough points of its own the round has figures without them.
    private static async Task TheNoteReachesThePagesAsync(List<string> failures)
    {
        void Check(bool ok, string what) { if (!ok) failures.Add(what); }
        var last = Reset.AddDays(-7);
        OpenAiPerModelCalibration? Fit(int points) => OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(
            new([.. Climb(-400, 8, 30, last), .. Climb(0, points + 1, 0)], [.. Each(-399, 7, last, written: true), .. Each(1, points)], [], []),
            Window(T(points, 1), Reset, points), T(points, 1));
        DirectoryInfo root = Directory.CreateTempSubdirectory("meter-rounds-"), restarted = Directory.CreateTempSubdirectory("meter-rounds-");
        try
        {
            var text = new CodexCapacity([new(Astra, null, null, "fixture"), new(Sol, null, null, "fixture")], "fixture.");
            var starts = 0;
            foreach (var (points, noted) in new[] { (2, true), (6, false), (2, true) })
            {
                var at = T(points, 1);
                var fit = Fit(points);
                var shown = await Overview(root, at, Reset, points, fit);
                var next = restarted.CreateSubdirectory("run-" + ++starts);
                File.Copy(Path.Combine(root.FullName, "hero-calibration-cache.json"), Path.Combine(next.FullName, "hero-calibration-cache.json"));
                foreach (var (where, column) in new[] { ("overview", shown), ("overview without a new fit", await Overview(root, at.AddSeconds(5), Reset, points, null)),
                    ("overview after a restart", await Overview(next, at.AddSeconds(5), Reset, points, null)) })
                {
                    Check(column.Models is [{ ModelId: Astra, RoundTokens: 200_000_000 }], $"{where}, {points} points: {Json(column)}");
                    Check(column.Models.All(m => Json(m).Contains(FromEarlier) == noted), $"{where}, {points} points, note {(noted ? "missing" : "left over")}: {Json(column)}");
                }
                var detail = OverviewHeroEstimates.WithModelEstimates(text, Window(at, Reset, points), fit!.Value, at);
                Check(detail.Models[0].Metered is { FullTokens: 200_000_000 } && detail.Models[1].Metered is null, $"detail page, {points} points: {Json(detail)}");
                Check(Json(detail.Models).Contains(FromEarlier) == noted, $"quota answer, {points} points, note {(noted ? "missing" : "left over")}: {Json(detail)}");
                Check(detail.BasisText.StartsWith("fixture.") && detail.BasisText.Contains(FromEarlier) == noted && !detail.BasisText.Contains("Sol"),
                    $"detail page, {points} points: {detail.BasisText}");
            }
        }
        finally
        {
            root.Delete(recursive: true);
            restarted.Delete(recursive: true);
        }
    }

    // A service that runs on has the rows of two weeks and what it found before. It says what one says that reads everything.
    private static void AServiceThatRunsOn(List<string> failures)
    {
        int compared = 0, old = 0;
        for (var seed = 1; seed <= 24; seed++)
        {
            var world = new OpenAiMeterWorld(seed);
            var known = new System.Collections.Concurrent.ConcurrentDictionary<OpenAiRounds, OpenAiPerModelCalibration>();
            string? wrong = null;
            for (var at = world.Moments.Min(); at <= world.Moments.Max() && wrong is null; at = at.AddHours(5))
            {
                var (lead, tag) = world.Lead(at);
                if (lead is null || lead.Reset <= at || tag.Kind != OpenAiMeterWorld.Kind.Proven) continue;
                var (input, window) = (world.Input(at), OpenAiMeterWorld.Window(lead));
                var whole = OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(input, window, at);
                var from = OverviewHeroEstimates.RoundsOf(window, at) is { } rounds && known.ContainsKey(rounds) ? at.AddDays(-14) : (DateTimeOffset?)null;
                var kept = OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(input, window, at, from, known);
                compared++;
                if (whole is { AstraBack: > 0, AstraEnd: { } a } && a.AddDays(7) < at || whole is { SolBack: > 0, SolEnd: { } b } && b.AddDays(7) < at) old++;
                if (whole != kept) wrong = $"a service that runs on, seed {seed} {at:MM-dd HH:mm}: {kept}, not {whole} [{string.Join(", ", world.Weather)}]";
            }
            if (wrong is not null) failures.Add(wrong);
        }
        if (compared < 1000 || old < 50) failures.Add($"a service that runs on: only {compared} compared, {old} with an old round");
        Console.WriteLine($"  a service that runs on: {compared} compared, {old} with a round of more than two weeks");
    }

    // No round can measure the model: the overview says so for that model alone, and only after everything was looked through.
    private static async Task TheReasonReachesThePagesAsync(List<string> failures)
    {
        const string reason = "最近用得太少，暂不换算";
        foreach (var (points, astra) in new[] { (2, false), (6, true) })
        {
            var root = Directory.CreateTempSubdirectory("meter-rounds-");
            try
            {
                var at = T(points, 1);
                var fit = OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new([.. Climb(0, points + 1, 0)], [.. Each(1, points)], [], []),
                    Window(at, Reset, points), at);
                var waiting = Json(await Overview(root, at, Reset, points, null));
                if (waiting.Contains(reason)) failures.Add($"{points} points, a reason before the first calculation: {waiting}");
                var shown = Json(await Overview(root, at, Reset, points, fit));
                if (!shown.Contains($"\"{Sol}\":\"{reason}\"")) failures.Add($"{points} points, no reason for Sol: {shown}");
                if (shown.Contains($"\"{Astra}\":\"{reason}\"") == astra) failures.Add($"{points} points, reason for Astra {(astra ? "left over" : "missing")}: {shown}");
            }
            finally { root.Delete(recursive: true); }
        }
    }

    // A window that began after the figures were saved is another round, even if the two end within the tolerance.
    private static async Task SavedFiguresStayInTheirRoundAsync(List<string> failures)
    {
        var fit = new OpenAiPerModelCalibration(1600m, null, null, 8m, null);
        async Task Case(string name, double used, DateTimeOffset saved, DateTimeOffset at, DateTimeOffset reset, bool kept)
        {
            var root = Directory.CreateTempSubdirectory("meter-rounds-");
            try
            {
                var first = await Overview(root, saved, T(0).AddDays(7), used, fit);
                if (first.Models.Length != 1) failures.Add($"{name}: nothing was saved");
                var cold = await Overview(root, at, reset, used, null);
                if (cold.Models.Length == 1 != kept) failures.Add($"{name}: the saved figures were {(kept ? "lost" : "shown")} on a cold start");
                var behind = await Overview(root, at, reset, used, fit, Window(saved, T(0).AddDays(7), used));
                if (behind.Models.Length == 1 != kept) failures.Add($"{name}: a forecast that is behind was {(kept ? "refused" : "used")}");
            }
            finally { root.Delete(recursive: true); }
        }
        await Case("the same end two seconds later", 5, T(1), T(3), T(0, .03).AddDays(7), kept: true);
        await Case("an end restated by 10 minutes", 5, T(2), T(3), T(1).AddDays(7), kept: true);
        await Case("a reset by hand", 5, T(1), T(3), T(2).AddDays(7), kept: false);
        // Until the first call the window begins now, whenever that is.
        await Case("an unused window that moves along", 0, T(1), T(2), T(2).AddDays(7), kept: true);
    }
}
