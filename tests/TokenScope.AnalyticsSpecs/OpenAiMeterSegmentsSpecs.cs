using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

// End-to-end segment specs for OverviewHeroEstimates.ComputeOpenAiPerModelCalibration. All fixtures are synthetic:
// one native owner, gpt-6.3-astra standard input only, one reading per 10-minute tick, and the spend that moved the
// meter logged in the minutes before the reading. A clean point costs 2M tokens (400 plan units) before an anomaly
// and 2.5M (500) after it, so the fitted round shows which points were priced. Each anomaly must price exactly like an
// oracle built only from clean readings and explicit gaps. Each oracle must price exactly its own intended points:
// with every residual inside the 0.35-point Huber band, the fit is least squares through the origin, so a round is
// 100 * sum(x^2) / sum(x) units, where x is the units logged for one point.
internal static class OpenAiMeterSegmentsSpecs
{
    private const string Owner = "owner-segments";
    private const long Before = 2_000_000, After = 2_500_000;
    private static readonly DateTimeOffset Base = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Base.AddDays(5);

    private static DateTimeOffset T(int tick, int minute = 0) => Base.AddMinutes(10 * tick + minute);

    private static ForecastReading Read(int tick, double used, DateTimeOffset? reset = null) =>
        new(T(tick), T(tick), reset ?? Reset, used, "codex_rollout", Owner, Session: "fixture",
            Earliest: T(tick), Latest: T(tick), HasNativeAccountId: true);

    // Astra standard input logged `minute` minutes from reading `tick`.
    private static ForecastCall Spend(int tick, long tokens, int minute = -1, DateTimeOffset? reset = null) =>
        new(T(tick, minute), CodexRateLedger.Astra63, "standard", tokens, 0, 0, 0, tokens, Account: Owner,
            PairedReset: reset ?? Reset) { HasNativeAccountId = true };

    private static OpenAiPerModelCalibration? Fit(IReadOnlyList<ForecastReading> readings,
        IReadOnlyList<ForecastCall> calls, IReadOnlyList<DateTimeOffset> gaps, DateTimeOffset at,
        DateTimeOffset? live = null)
    {
        var window = new ForecastWindow("primary", 10080, "codex", at, at, live ?? Reset, 50, 50,
            new Estimate(50, 49, 51), new("round", ""), "active", new(60, "fresh", []))
            { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = Owner, WindowKey = "week-" + Owner };
        return OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new(readings, calls, gaps, []), window, at);
    }

    // The independent answer: whole-round API USD when `Points` points each cost `Tokens` tokens.
    private static decimal RoundUsd(params (int Points, long Tokens)[] points)
    {
        var card = CodexRateLedger.Quote(CodexRateLedger.Astra63, Base, "pro", "standard");
        decimal sum = 0m, squares = 0m, usd = 0m;
        foreach (var (count, tokens) in points)
        {
            var units = card.Included(tokens, 0, 0) ?? 0m;
            sum += count * units;
            squares += count * units * units;
            usd += count * (card.ApiEquivalent(tokens, 0, 0, 0) ?? 0m);
        }
        return sum > 0m ? 100m * squares / sum * usd / sum : 0m;
    }

    private static string Usd(decimal? value) => value is { } v ? "$" + v.ToString("F2") : "null";

    private static string Show(OpenAiPerModelCalibration? fit) => fit is { } f
        ? $"Astra {Usd(f.Astra63RoundUsd)} at {Usd(f.Astra63UsdPerM)}/M (ambiguous {f.AstraAmbiguous}), " +
          $"Sol {Usd(f.Sol62RoundUsd)}, other {Usd(f.OtherRoundUsd)}"
        : "null";

    private static bool Near(decimal? actual, decimal? expected, decimal relative) =>
        actual is { } a ? expected is { } e && Math.Abs(a - e) <= relative * Math.Abs(e) : expected is null;

    private static void Expect(List<string> failures, string name, OpenAiPerModelCalibration? anomaly,
        OpenAiPerModelCalibration? oracle, decimal roundUsd)
    {
        if (oracle is not { } o || !Near(o.Astra63RoundUsd, roundUsd, 0.001m))
            failures.Add($"{name}: the oracle should price only its clean points (Astra {Usd(roundUsd)}), got {Show(oracle)}.");
        else if (anomaly is not { } a || !Near(a.Astra63RoundUsd, o.Astra63RoundUsd, 0.000001m)
                 || !Near(a.Sol62RoundUsd, o.Sol62RoundUsd, 0.000001m) || !Near(a.OtherRoundUsd, o.OtherRoundUsd, 0.000001m)
                 || !Near(a.Astra63UsdPerM, o.Astra63UsdPerM, 0.000001m) || !Near(a.Sol62UsdPerM, o.Sol62UsdPerM, 0.000001m)
                 || a.AstraAmbiguous != o.AstraAmbiguous || a.SolAmbiguous != o.SolAmbiguous)
            failures.Add($"{name}: priced {Show(anomaly)}, the explicit-gap oracle {Show(oracle)}.");
    }

    internal static void Run()
    {
        var failures = new List<string>();
        RecoveryBelowTheHighIsNotANewCharge(failures);
        UnreadableInstantKeepsThePlateau(failures);
        ClippedTopNeverPricesOverage(failures);
        TopExpiryAndFallsInterleave(failures);
        FallStartsAnIndependentTrend(failures);
        OneNotchDipCostsWhatAGapCosts(failures);
        SeparateSessionLagDoesNotEraseAPricedSpan(failures);
        ResetDriftCannotChainPastTolerance(failures);
        if (failures.Count > 0)
            throw new InvalidOperationException("OpenAI meter segments: " + string.Join(" | ", failures));
    }

    private static void RecoveryBelowTheHighIsNotANewCharge(List<string> failures)
    {
        // Four independent increases. A rebound to 50, the old level,
        // cannot supply the fifth observation for either fit.
        foreach (var session in new string?[] { null, "origin", "other" })
        {
            var path = new[] { 46, 47, 48, 49, 50, 48, 49, 50, 51 };
            var ticks = path.Select((value, i) => Read(i, value) with
                { Session = i < 5 ? "origin" : session, Earliest = T(i), Latest = T(i) }).ToArray();
            ForecastCall[] paid = [.. Enumerable.Range(1, 4).Select(i => Spend(i, Before)), Spend(7, Before)];
            var estimate = Fit(ticks, paid, [], T(8, 1));
            if (estimate?.Astra63RoundUsd is not null)
                failures.Add($"A recovery below the high supplied a fifth charge ({session ?? "unknown"}): {Show(estimate)}.");
        }

        var clean = Enumerable.Range(0, 7).Select(i => Read(i, 20 + i)).ToArray();
        var calls = Enumerable.Range(1, 6).Select(i => Spend(i, Before)).ToArray();
        var interrupted = Fit([.. clean, Read(7, 26) with { Plan = "plus" }], calls, [], T(8));
        if (interrupted?.Astra63RoundUsd is null)
            failures.Add("An empty latest composition erased a model supported by measured intervals.");
    }

    // 34..40 at ticks 0-6, 40 again at 7, one unreadable instant at 8, 40 at 9 and 41..47 at 10-16. The 40 -> 41 point
    // is logged on both sides of tick 8: 1.5M before it and 1M after tick 9. Whatever tick 8 holds, the round must
    // price as if tick 8 were an explicit gap. The 40 at 9 re-reads the plateau entered at 6, so the rise to 41 spans
    // the gap, and the six points on each side remain. Restarting at 9 instead prices the 1M remainder as one point.
    private static void UnreadableInstantKeepsThePlateau(List<string> failures)
    {
        ForecastCall[] calls = [.. Enumerable.Range(1, 6).Select(k => Spend(k, Before)), Spend(8, 1_500_000, -3),
            Spend(10, 1_000_000), .. Enumerable.Range(11, 6).Select(k => Spend(k, After))];
        ForecastReading[] Timeline(params ForecastReading[] tick8) =>
        [
            .. Enumerable.Range(0, 7).Select(k => Read(k, 34 + k)), Read(7, 40), .. tick8, Read(9, 40),
            .. Enumerable.Range(10, 7).Select(k => Read(k, 31 + k))
        ];
        var at = T(16, 1);
        var oracle = Fit(Timeline(), calls, [T(8)], at);
        var expected = RoundUsd((6, Before), (6, After));
        var cases = new (string Name, ForecastReading[] Rows)[]
        {
            ("same-instant 40 / 42", new[] { Read(8, 40), Read(8, 42) }),
            ("same-instant 42 / 40", new[] { Read(8, 42), Read(8, 40) }),
            ("an older reset", new[] { Read(8, 12, Reset.AddHours(-3)) }),
            ("an expired reset", new[] { Read(8, 40, T(8, -1)) }),
            ("another plan", new[] { Read(8, 40) with { Plan = "plus" } }),
            ("a meter break", new[] { Read(8, 40) with { Break = true } }),
            ("an ambiguous clock", new[] { Read(8, 40) with { ClockAmbiguous = true } })
        };
        foreach (var (name, rows) in cases)
            Expect(failures, $"tick 8 with {name}", Fit(Timeline(rows), calls, [], at), oracle, expected);
    }

    // 92..98 at ticks 0-6, 100 at 7 and 8 while another 2M and 3M are spent, then 99 at 9 after 1M more. The meter is
    // clipped at 100, so pricing 98 -> 99 would charge three points of overage as one. Only the six clean points count.
    private static void ClippedTopNeverPricesOverage(List<string> failures)
    {
        ForecastCall[] calls = [.. Enumerable.Range(1, 6).Select(k => Spend(k, Before)),
            Spend(7, 2_000_000), Spend(8, 3_000_000), Spend(9, 1_000_000)];
        ForecastReading[] clean = [.. Enumerable.Range(0, 7).Select(k => Read(k, 92 + k))];
        var at = T(9, 1);
        Expect(failures, "98 -> 100 -> 99", Fit([.. clean, Read(7, 100), Read(8, 100), Read(9, 99)], calls, [], at),
            Fit(clean, calls, [], at), RoundUsd((6, Before)));
    }

    // 92..98 at ticks 0-6, 100 at 7, an expired row at 8, 99 at 9, 90 at 10, then a real climb 91..97 at ticks 11-17.
    // The top, the expired row and both falls price nothing, and none of them restarts the round at 99. The climb is a
    // new trend and prices its six points from 91 on. Oracle: the same timeline 20 points lower, without the top, with
    // one gap.
    private static void TopExpiryAndFallsInterleave(List<string> failures)
    {
        ForecastCall[] calls = [.. Enumerable.Range(1, 6).Select(k => Spend(k, Before)),
            Spend(7, 2_000_000), Spend(8, 3_000_000), .. Enumerable.Range(11, 7).Select(k => Spend(k, After))];
        ForecastReading[] anomaly = [.. Enumerable.Range(0, 7).Select(k => Read(k, 92 + k)), Read(7, 100),
            Read(8, 100, T(8, -1)), Read(9, 99), Read(10, 90), .. Enumerable.Range(11, 7).Select(k => Read(k, 80 + k))];
        ForecastReading[] oracle = [.. Enumerable.Range(0, 7).Select(k => Read(k, 72 + k)),
            .. Enumerable.Range(11, 7).Select(k => Read(k, 68 + k))];
        var at = T(17, 1);
        Expect(failures, "top, expired row and falls", Fit(anomaly, calls, [], at), Fit(oracle, calls, [T(8)], at),
            RoundUsd((6, Before), (6, After)));
    }

    // 34..40 at ticks 0-6, a fall to 20 at 7, then a long climb 21..43 at ticks 8-30. Bridging 40 -> 41 would price 21
    // points as one. The climb is a trend of its own and prices from 21 on. The only step left out is 40 -> 41, the one
    // that first regains the old high: after a short dip, that 40 could be the old plateau read again. Oracle: the climb
    // as a clean run 20 points higher, with gaps at the fall and at the regained high.
    private static void FallStartsAnIndependentTrend(List<string> failures)
    {
        ForecastCall[] calls = [.. Enumerable.Range(1, 6).Select(k => Spend(k, Before)),
            .. Enumerable.Range(8, 23).Select(k => Spend(k, After))];
        ForecastReading[] anomaly = [.. Enumerable.Range(0, 7).Select(k => Read(k, 34 + k)), Read(7, 20),
            .. Enumerable.Range(8, 23).Select(k => Read(k, 13 + k))];
        ForecastReading[] oracle = [.. Enumerable.Range(0, 7).Select(k => Read(k, 34 + k)),
            .. Enumerable.Range(8, 23).Select(k => Read(k, 33 + k))];
        var at = T(30, 1);
        Expect(failures, "40 -> 20 then a climb to 43", Fit(anomaly, calls, [], at),
            Fit(oracle, calls, [T(7), T(28)], at), RoundUsd((6, Before), (21, After)));
    }

    // 34..40 at ticks 0-6, 39 at 7, 40 at 8 and 41..47 at 9-15, with the 39 -> 40 point logged before tick 8. The dip may
    // be a late copy of an older reading or a real refund. Either way its readings stay in the round, and it costs only
    // what an explicit gap at tick 7 costs: the step across the dip and the step that regains 40 -> 41. Keeping the
    // high-water mark instead prices 40 -> 41 across the dip with two points of spend.
    private static void OneNotchDipCostsWhatAGapCosts(List<string> failures)
    {
        ForecastCall[] calls = [.. Enumerable.Range(1, 6).Select(k => Spend(k, Before)),
            .. Enumerable.Range(8, 8).Select(k => Spend(k, After))];
        ForecastReading[] Timeline(params ForecastReading[] tick7) =>
        [
            .. Enumerable.Range(0, 7).Select(k => Read(k, 34 + k)), .. tick7, Read(8, 40),
            .. Enumerable.Range(9, 7).Select(k => Read(k, 32 + k))
        ];
        var at = T(15, 1);
        Expect(failures, "one-notch dip", Fit(Timeline(Read(7, 39)), calls, [], at), Fit(Timeline(), calls, [T(7)], at),
            RoundUsd((6, Before), (6, After)));
    }

    private static void SeparateSessionLagDoesNotEraseAPricedSpan(List<string> failures)
    {
        // Meter 40 stays flat. Two calls on either side of a late reading
        // together account for the next step. Only the first session has
        // already seen 40. A confirmed or persistent fall must still split.
        ForecastReading[] steady = [.. Enumerable.Range(0, 7).Select(k => Read(k, 34 + k) with { Session = "a" }),
            Read(7, 40) with { Session = "a" },
            .. Enumerable.Range(8, 7).Select(k => Read(k, 33 + k) with { Session = "a" })];
        ForecastCall[] calls = [.. Enumerable.Range(1, 6).Select(k => Spend(k, Before)),
            Spend(7, 2_500_000, -5), Spend(8, 2_500_000), .. Enumerable.Range(9, 6).Select(k => Spend(k, After))];
        var at = T(14, 1);
        var clean = Fit(steady, calls, [], at);
        var gap = Fit(steady, calls, [T(7, -1)], at);
        var variants = new[] {
            ("other session", "b", "codex_rollout", 5, true),
            ("same session", "a", "codex_rollout", 5, false),
            ("fresh poll", "b", "codex_app_server", 5, false),
            ("sustained drop", "b", "codex_rollout", 120, false)
        };
        if (clean?.Astra63RoundUsd is null || gap?.Astra63RoundUsd is null || clean == gap)
            throw new InvalidOperationException("The lag fixture cannot distinguish a real gap from an intact step.");
        foreach (var (tag, session, source, lag, intact) in variants)
        {
            var t = T(7).AddSeconds(-lag);
            var low = Read(7, 39) with { At = t, Fetched = t, Earliest = t, Latest = t, Source = source, Session = session };
            var got = Fit([.. steady, low], calls, [], at);
            var want = intact ? clean : gap;
            if (got != want) failures.Add($"{tag}: expected {Show(want)}, got {Show(got)}.");
        }
    }

    // The reported reset moves 20 minutes every third tick: R at ticks 0-2, R+20 at 3-5, R+40 at 6-8, and so on. Each move
    // is within the 30-minute tolerance, but two together are not, so no priced step may span R .. R+40. The round splits
    // at ticks 6 and 12. Tick 6 rises after a heavy 6M. Tick 12 repeats 21, and the next point is logged 1.5M before it
    // and 1M after it, so tick 12 is a baseline, not a fresh start. Oracle: a fixed reset with explicit gaps at 6 and 12.
    // The live window is a later round without a reading, so both sides are priced as the round before it.
    private static void ResetDriftCannotChainPastTolerance(List<string> failures)
    {
        static DateTimeOffset Drift(int tick) => Reset.AddMinutes(20 * (tick / 3));
        static double Used(int tick) => tick <= 11 ? 10 + tick : 9 + tick;
        (int Tick, long Tokens, int Minute)[] spend =
        [
            .. Enumerable.Range(1, 5).Select(k => (k, Before, -1)), (6, 6_000_000L, -1),
            .. Enumerable.Range(7, 5).Select(k => (k, After, -1)), (12, 1_500_000L, -5), (13, 1_000_000L, -1),
            .. Enumerable.Range(14, 4).Select(k => (k, Before, -1))
        ];
        var at = T(17, 1);
        var live = Reset.AddDays(1);
        var anomaly = Fit([.. Enumerable.Range(0, 18).Select(k => Read(k, Used(k), Drift(k)))],
            [.. spend.Select(s => Spend(s.Tick, s.Tokens, s.Minute, Drift(s.Tick)))], [], at, live);
        var oracle = Fit([.. Enumerable.Range(0, 18).Select(k => Read(k, Used(k)))],
            [.. spend.Select(s => Spend(s.Tick, s.Tokens, s.Minute))], [T(6), T(12)], at, live);
        Expect(failures, "20-minute reset drift", anomaly, oracle, RoundUsd((9, Before), (5, After)));
    }
}
