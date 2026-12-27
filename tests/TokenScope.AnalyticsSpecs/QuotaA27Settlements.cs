using TokenScope.Core.Analytics;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

internal static class QuotaA27Settlements
{
    private const string Model = "gpt-6.2-sol";
    private static readonly DateTimeOffset Epoch = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset T(int i) => Epoch.AddMinutes(i);
    private static ForecastReading Row(int i, int y) =>
        new(T(i), T(i), Epoch.AddDays(7), y, "codex_rollout", "test", Session: "one",
            Earliest: T(i), Latest: T(i), VerifiedOpening: i == 0);
    private static ForecastCall Use(int issue, int debit, long tokens) =>
        new(T(issue), Model, "standard", tokens, 0, 0, 0, tokens, Account: "test",
            ChargeEarliest: T(debit), ChargeLatest: T(debit));
    private static ForecastInput Series(bool earlier)
    {
        var reads = Enumerable.Range(0, 8).Select(i => Row(i, 5 * i)).ToArray();
        var first = Enumerable.Range(1, 5).Select(i => Use(i, i, 500_000));
        return new(reads, [.. first, Use(earlier ? 5 : 6, 6, 400_000), Use(6, 6, 100_000),
            Use(earlier ? 5 : 7, 7, 400_000), Use(7, 7, 100_000)], [], []);
    }

    private static QuotaRuler Window(ForecastInput series)
    {
        var list = QuotaRuler.Split(series.Readings, TimeSpan.Zero);
        QuotaForecastV2Service.PriceWindows(list, series.Calls.OrderBy(c => c.At).ToArray(), "round",
            TimeSpan.Zero, []);
        return list.Single();
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    public static Task Cross()
    {
        foreach (var earlier in new[] { false, true })
        {
            var series = Series(earlier);
            var result = QuotaForecastV2Service.Calculate(series, T(7));
            Require(result.Ruler.Change.State == "none" && result.Ruler.UnitsPerPoint is Estimate { Value: 5 } &&
                result.Models.Single().TokensPerPoint is Estimate { Value: 100_000 } &&
                result.Models.Single().RemainingTokens is Estimate { Value: 6_500_000 } &&
                result.Quality.RegimeId.EndsWith(":initial", StringComparison.Ordinal),
                "Moving the issue time but not a single debit created a regime change.");
            var meter = Window(series).Meter;
            var post = meter.Freeze("after", T(7), T(5));
            var fit = JointEstimator.Solve(post.Expand(Model));
            var band = fit.Project(new Dictionary<string, double> { [Model] = 1 }).Interval;
            Require(meter.Compare(T(5), T(7), null).Kind == "unchanged" &&
                post.Source.Responses == 4 && post.Usage.Sum(u => u.Low) == 50 &&
                post.Usage.Sum(u => u.Tokens) == 1_000_000 && band?.Low <= .2 && band?.High >= .2,
                "Post-cut projections lost or double-counted a pre-issued debit.");
        }

        // A clean doubled cost must still pass the two-block channel. A
        // single payment straddling the cut makes that proof unavailable.
        var baseCase = Series(false);
        var doubled = baseCase with { Calls = [.. baseCase.Calls.Take(5),
            Use(6, 6, 1_000_000), Use(7, 7, 1_000_000)] };
        var positive = QuotaForecastV2Service.Calculate(doubled, T(7));
        Require(positive.Ruler.Change is { State: "confirmed", Basis: "fast_path",
                Kind: "scale_compatible", Conflict.Length: > 0, Alpha.High: < 1 } &&
            positive.Ruler.UnitsPerPoint is Estimate { Value: 10 },
            "A genuinely separated fast shift no longer has a certificate.");
        var unknown = doubled with
        {
            Calls = [.. doubled.Calls, Use(5, 6, 20_000) with { ChargeEarliest = T(5) }]
        };
        var cut = Window(unknown).Meter;
        var uncertain = cut.Compare(T(5), T(7), null);
        var tail = cut.Freeze("post", T(7), T(5));
        Require(uncertain is { Kind: "undetermined", Proof.Status: "infeasible" } &&
            QuotaForecastV2Service.Calculate(unknown, T(7)).Ruler.Change.State != "confirmed" &&
            tail.Usage.Sum(u => u.Low) == 100 && tail.Usage.Sum(u => u.High) == 101,
            "An uncertain debit became two independent balances or a forced assignment.");
        return Task.CompletedTask;
    }

    public static Task Visibility()
    {
        var original = Series(true);
        var updated = original with
        {
            Calls = original.Calls.Select(c => c.Tokens == 400_000 ? c with { AvailableAt = T(8) } : c).ToArray()
        };
        var full = QuotaForecastV2Service.Calculate(updated, T(8));
        Require(full.Ruler.Change.State == "none" && full.Ruler.ExcludedSpans.Count == 0 &&
            full.Ruler.UnitsPerPoint is Estimate { Value: 5 },
            "A later assembly was incorporated in the numerator but not in the corresponding proof.");
        var delayed = original with
        {
            Calls = [.. original.Calls.Take(5), Use(6, 6, 1_000_000), Use(7, 7, 1_000_000) with { AvailableAt = T(8) }]
        };
        var track = new QuotaChanges(Window(delayed), null, "round", null);
        Require(track.At(T(7)) is null && track.At(T(8))?.Change is { State: "confirmed", At: { } at } &&
            at == T(8), "A newly assembled positive shift was backdated or permanently suppressed.");

        var late = Use(2, 6, 10_000) with { AvailableAt = T(7) };
        var series = original with
        {
            Calls = [.. original.Calls, late],
            Readings = [.. original.Readings, Row(3, 15) with
                { AvailableAt = T(7), Family = "extra", ResponseLag = TimeSpan.FromSeconds(8) }]
        };
        var meter = Window(series).Meter;
        var before = meter.Freeze("before", T(6));
        var after = meter.Freeze("after", T(7));
        Require(before.Source is { Responses: 8, Readings: 7 } && after.Source is { Responses: 10, Readings: 9 },
            "A late call or snapshot leaked through an earlier origin.");
        var gapped = Window(series with
        {
            Readings = series.Readings.Select(r => r.At == T(4) || r.Family == "extra" ? r with { Break = true } : r)
                .ToArray()
        }).Meter;
        Require(gapped.Freeze("early", T(6)).Gaps.SequenceEqual([T(4)]) &&
            gapped.Freeze("late", T(7)).Gaps.SequenceEqual([T(3), T(4)]),
            "An independent earlier gap disappeared behind an unrelated late observation.");
        var noClock = series with { Calls = series.Calls.Select(c => c with { ChargeLatest = null }).ToArray() };
        var delta = Window(noClock).Meter.Freeze("delta", T(7), journalAfter: T(6));
        Require(delta.Source is { Responses: 2, Readings: 2 } && delta.DeltaAfter == T(6),
            "A journal slice dropped a pre-issued call that first became visible in the slice.");

        // No new call at t5, but an earlier one will settle at t6 in
        // the same physical pool. Its *occurrence* stays in the old ledger.
        var prior = Enumerable.Range(1, 4).Select(i => Use(i, i, 1_000_000));
        var frames = new[] { 0, 10, 20, 30, 40, 20, 21, 22 }.Select((y, i) => Row(i, y));
        var windows = QuotaRuler.Split(frames, TimeSpan.Zero);
        QuotaForecastV2Service.PriceWindows(windows, [.. prior, Use(4, 6, 200_000), Use(7, 7, 200_000)],
            "round", TimeSpan.Zero, []);
        var recent = windows.Last().Meter.Freeze("new", T(7));
        Require(windows.Count == 2 && windows[0].Calls.Count == 5 && windows[1].Calls.Count == 1 &&
            recent.Source.Responses == 2 && recent.Usage.Any(u => u.At == T(4) && u.Earliest == T(6)) &&
            JointEstimator.Solve(recent.Expand(Model)).IsFeasible,
            "A same-reset H2 split lost an in-flight debit or moved the response in the occurrence ledger.");
        return Task.CompletedTask;
    }
}
