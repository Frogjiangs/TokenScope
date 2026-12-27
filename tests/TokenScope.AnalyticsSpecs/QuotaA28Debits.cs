using TokenScope.Core.Analytics;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

internal static class QuotaA28Debits
{
    private const string Model = "gpt-6.2-sol";
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset T(double minute) => Start.AddMinutes(minute);
    private static ForecastReading Read(int i, int used, int reset = 300) =>
        new(T(i), T(i), T(reset), used, "codex_rollout", "synthetic", Minutes: 300, Session: "s",
            Earliest: T(i), Latest: T(i), VerifiedOpening: used == 0);
    private static ForecastCall Call(int at, int cost, int due, int? ready = null) =>
        new(T(at), Model, "standard", cost * 20_000L, 0, 0, 0, cost * 20_000L, Account: "synthetic",
            ChargeEarliest: T(due), ChargeLatest: T(due), AvailableAt: ready.HasValue ? T(ready.Value) : null);
    private static List<QuotaRuler> Windows(ForecastInput input)
    {
        var windows = QuotaRuler.Split(input.Readings, TimeSpan.Zero);
        QuotaForecastV2Service.PriceWindows(windows, input.Calls.OrderBy(c => c.At).ToArray(),
            "round", TimeSpan.Zero, []);
        return windows;
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    public static void Crossing()
    {
        var rows = Enumerable.Range(0, 8).Select(i => Read(i, i * 5)).ToArray();
        var initial = Enumerable.Range(1, 5).Select(i => Call(i, 25, i)).ToArray();
        foreach (var early in new[] { false, true })
        {
            ForecastInput input = new(rows, [.. initial, Call(6, 42, 6), Call(7, 42, 7),
                Call(early ? 5 : 6, 8, 6), Call(early ? 5 : 7, 8, 7)], [], []);
            var answer = QuotaForecastV2Service.Calculate(input, T(7));
            var change = answer.Ruler.Change;
            Check(change is { State: "confirmed", Basis: "fast_path", Kind: "scale_compatible",
                From: Estimate { Value: 5 }, To: Estimate { Value: 10 }, Alpha: { Low: <= .5, High: >= .5 } } &&
                answer.Ruler.UnitsPerPoint is Estimate { Value: 10, Low: <= 10, High: >= 10 },
                "A proven debit crossed the shift in the certificate but not in the ruler.");
            Check(answer.Ruler is { PairedPoints: 10, PairedUnits: 100, PairedTokens: 2_000_000 } &&
                answer.Ruler.PairedTokensByModel.Single() == new PairedTokens(Model, "standard", 2_000_000) &&
                answer.Evidence.Aligned is { InputTokens: 2_000_000, ReportedTotalTokens: 2_000_000 } &&
                answer.Evidence.Credits == 1000 && answer.Evidence.ApiUsd == 40 &&
                answer.Evidence.CycleTokens == 4_500_000 && answer.Pace.Wall60m is
                    { TokensPerHour: 4_500_000, UnitsPerHour: 225 },
                "A paired amount, its ordinary token evidence or the activity ledger disagreed.");
            Check(answer.Models.Single() is { TokensPerPoint: Estimate { Value: 200_000 },
                RemainingTokens: Estimate { Value: 13_000_000 } }, "Wrong post-change model projection.");

            var archive = answer.Calibration!;
            var log = archive.Journal.Values.Single(r => r.At == T(7));
            Check(log.UnitsPerPoint?.Value == 10 && log.PrefixUnits[Model] == 100 &&
                log.TokensPerHour == 4_500_000 && log.UnitsPerHour == 225 &&
                log.NextBand?.Low?.Units == 100 && log.NextBand.High?.Units == 100,
                "The issued forecast did not freeze the same debit numerator.");
            var blocks = archive.Spans.Values.Where(r => r.Kind == "block").OrderBy(r => r.End).ToArray();
            Check(blocks.Length == 7 && blocks.All(s => s.Units == (s.End <= T(5) ? 25 : 50) &&
                s.CardUnits == (decimal)s.Units && s.Parts.Sum(p => p.Tokens) == s.Units * 20_000),
                "The stored five-point blocks use different response membership.");

            var w = Windows(input).Single();
            var index = new WindowIndex(w);
            Check(index.Usage(null, T(5)).Units == (early ? 141 : 125) &&
                index.Usage(T(5), T(7)).Units == (early ? 84 : 100) &&
                index.Usage(null, T(7)).Tokens == 4_500_000 && index.Charged([]).AvailableAt is null,
                "Billing moved an occurrence, or an empty selection fabricated a timestamp.");
            foreach (var (start, end, cost) in new[] { (3, 5, 50), (4, 6, 75), (5, 7, 100) })
            {
                var jumps = w.Jumps.Where(j => j.From >= T(start) && j.To <= T(end)).ToArray();
                var label = index.Charged(jumps);
                Check(label.Known && label.Units == cost && label.Tokens == cost * 20_000 &&
                    label.Models[Model].Units == cost && label.AvailableAt == T(end) &&
                    index.Parts(jumps).Single().Units == cost && index.Exposure(jumps)[Model] == cost &&
                    new QuotaCardCoverage(w).Cost(jumps) == cost,
                    "A scored horizon diverged from the ruler, model vector or exact decimal card.");
            }
        }
        Console.WriteLine("A28 X+ both: 5 -> 10; 100 units, 2M paired, 13M remaining, 4.5M occurred; labels 50/75/100.");
    }

    public static void Opening()
    {
        var rows = new[] { 0, 10, 20, 30, 40, 20, 25, 30, 35 }
            .Select((y, i) => Read(i, y, 10)).ToArray();
        foreach (var ready in new[] { 8, 13 })
        {
            var first = Enumerable.Range(1, 4).Select(i => Call(i, 50, i));
            ForecastInput data = new([.. rows, Read(11, 0, 310), Read(12, 10, 310)],
                [.. first, Call(4, 40, 6, ready), Call(6, 10, 6), Call(7, 50, 7), Call(8, 50, 8), Call(12, 50, 12)], [], []);
            var windows = Windows(data);
            var old = windows[0];
            var low = windows[1];
            var index = new WindowIndex(low);
            var opening = index.Charged([low.Jumps[0]]);
            Check(old.Calls.Count == 5 && old.Sum.Units == 200 && low.Calls.Count == 3 &&
                index.Usage(null, T(10)).Units == 110 && low.OpeningDebits.Single().Call.At == T(4),
                "An in-flight response was lost or entered the activity ledger twice.");
            Check(opening is { Units: 50, Tokens: 1_000_000 } && opening.AvailableAt == T(ready) &&
                low.Jumps[0].ObservedAt == T(6) && low.Through(T(6)).Units == 50 &&
                low.Opening == 50 && low.Sum is { Points: 10, Units: 100 } &&
                low.PairedByModel(null).Single().Tokens == 2_000_000 &&
                index.Charged(low.Jumps).Units == 150 && new QuotaCardCoverage(low).Cost(low.Jumps) == 150,
                "The left-censored entry, the paid segment and the call visibility clock were conflated.");
            var current = low.Meter.Freeze("low", T(14), effectiveEnd: T(10));
            var earlier = low.Meter.Freeze("early", T(12), effectiveEnd: T(10));
            Check(current.Source.Responses == 4 && current.Usage.Sum(x => x.Low) == 150 &&
                earlier.Source.Responses == (ready == 8 ? 4 : 3) &&
                earlier.Usage.Sum(x => x.Low) == (ready == 8 ? 150 : 110) &&
                JointEstimator.Solve(current.Expand(Model)).IsFeasible,
                "The frozen meter invented evidence at t12 or lost the completed opening at t14.");
        }
        Console.WriteLine("A28 opening: reading t6; available t8/t13; t12 meter 150/110; t14 meter 150/150, low activity 110.");
    }

    public static void Brackets()
    {
        var rows = Enumerable.Range(0, 5).Select(i => Read(i, 5 * i)).ToArray();
        var calls = Enumerable.Range(1, 4).Select(i => Call(i, 25, i)).ToArray();
        var unresolved = Call(2, 8, 3) with { ChargeEarliest = T(2) };
        var w = Windows(new(rows, [.. calls, unresolved], [], [])).Single();
        var index = new WindowIndex(w);
        Check(w.Exclusions.Count == 2 && w.External == 0 && w.Sum is { Points: 10, Units: 50 } &&
            !index.Charged(w.Jumps).Known && w.Jumps.SelectMany(j => j.Debits).All(c => c.Call != unresolved) &&
            index.Usage(null, T(4)).Units == 108 && w.Meter.Freeze("one", T(4)).Source.Responses == 5,
            "A bracket crossing t2 was guessed, charged twice or silently removed from the feasible set.");
        var certain = unresolved with { ChargeEarliest = T(2.1), ChargeLatest = T(2.9) };
        var complete = Windows(new(rows, [.. calls, certain], [], [])).Single();
        Check(complete.Jumps[2].Units == 33 && complete.Jumps[1].Units == 25 &&
            complete.Exclusions.Count == 0 && complete.Sum.Units == 108,
            "A non-degenerate bracket wholly inside a jump was not counted once.");

        // The API and paid price change at 08:00 UTC; the charge settles
        // later. The response retains its earlier price and actual activity.
        var cut = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);
        var issue = cut.AddMinutes(-2);
        var start = cut.AddMinutes(-1);
        ForecastReading Snapshot(DateTimeOffset at, int value) => new(at, at, cut.AddHours(1), value,
            "codex_rollout", "synthetic", Minutes: 300, Earliest: at, Latest: at);
        var response = Call(0, 50, 0) with { At = issue, Tier = "ultrafast", ChargeEarliest = cut, ChargeLatest = cut };
        var only = Windows(new([Snapshot(start, 0), Snapshot(cut, 5)], [response], [], [])).Single();
        var debit = only.Jumps.Single().Debits.Single();
        Check(debit is { Api: 6, Paid: 150, Included: 300 } && debit.Call.At == issue &&
            only.Opening == 0 && only.External == 0 && only.Sum.Units == 300 &&
            new QuotaCardCoverage(only).Cost(only.Jumps) == 300 &&
            new WindowIndex(only).Usage(start, cut).Tokens == 0,
            "Settlement repriced a pre-issued response, faked activity, or marked the jump external.");
        Console.WriteLine("A28 brackets: ambiguous [t2,t3] unallocated, (t2,t3] certain counted once; issue price retained.");
    }
}
