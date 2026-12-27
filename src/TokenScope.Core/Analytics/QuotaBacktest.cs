using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal readonly record struct RatioBand(double Low, double High)
{
    public static RatioBand? From(IEnumerable<double> values, double tail = .1)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? null : new(Quantile(sorted, tail), Quantile(sorted, 1 - tail));
    }

    public static double Median(IEnumerable<double> values) => Quantile(values.Order().ToArray(), .5);

    private static double Quantile(double[] sorted, double p)
    {
        var index = (sorted.Length - 1) * p;
        var i = (int)index;
        return sorted[i] + (sorted[(int)Math.Ceiling(index)] - sorted[i]) * (index - i);
    }
}

internal sealed record PredictionBand(RatioBand? Ratio, int Count, int Rank, string Source)
{
    // One-based order statistics; no interpolation and no minimum sample gate.
    public static PredictionBand Fit(IEnumerable<double> samples, string source = "current_regime")
    {
        var values = samples.Order().ToArray();
        var n = values.Length;
        if (n == 0) return new(null, 0, 0, "quantization");
        var k = Math.Max(1, (n + 1) / 10);
        return new(new RatioBand(values[k - 1], values[n - k]), n, k, source);
    }

    public Horizon Describe(Coverage coverage) =>
        new(Count, Rank, Count == 0 ? null : 1 - 2d * Rank / (Count + 1),
            coverage.Hits, coverage.Tests, Source);

    public Estimate Apply(Estimate physical)
    {
        if (Ratio is not { } band) return physical;
        return new(physical.Value, Math.Min(physical.Low, physical.Value * band.Low),
            physical.High is null ? null : Math.Max(physical.High.Value, physical.Value * band.High));
    }
}

internal sealed record Origin(DateTimeOffset At, DateTimeOffset End, double Point, double Points,
    double Ratio, double FullRatio, double? TokenRatio, Estimate Shown, bool Hit, bool ToEnd,
    int TrainingCount, DateTimeOffset MaturedAt, string Outcome, bool Censored);

/// <summary>
/// Walk forward by whole windows. Calibration and detection at an origin never
/// consume labels from its own window or from a later reset.
/// </summary>
internal sealed class QuotaBacktest
{
    private sealed record Closed(QuotaRuler Window, int Regime, Origin[] Scores, double[] BlockRatios,
        double? Adjacent, DateTimeOffset ClosedAt);

    public PredictionBand Next { get; private set; } = PredictionBand.Fit([]);
    public PredictionBand Remaining { get; private set; } = PredictionBand.Fit([]);
    public PredictionBand Adjacent { get; private set; } = PredictionBand.Fit([]);
    public RatioBand? ChangeBand { get; private set; }
    public List<Origin> Origins { get; } = [];
    public List<(QuotaRuler Window, QuotaChanges Decisions)> Tracks { get; } = [];
    internal Dictionary<QuotaRuler, QuotaScoreClock> Clocks { get; } = [];
    public QuotaChanges? Active => Tracks.LastOrDefault().Decisions;
    public ForecastValidation Validation { get; }
    public QuotaRuler? Previous { get; private set; }

    public QuotaBacktest(IReadOnlyList<QuotaRuler> windows, string mode = "round",
        QuotaRuler? replacedLimit = null)
    {
        var settled = new List<Closed>();
        var regime = 0;
        var current = windows.LastOrDefault();
        // Each physical window has immutable evidence at this point. Build
        // its indexes once, independently of the chronological scoring fold.
        // No decisions, forecasts or labels are computed in this pass.
        var clocks = new QuotaScoreClock[windows.Count];
        Parallel.For(0, windows.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var w = windows[i];
            clocks[i] = new QuotaScoreClock(w);
            if (clocks[i].HasDelays) _ = w.Meter;
        });
        DateTimeOffset? asOf = null;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            var prior = i == 0 ? replacedLimit : windows[i - 1];
            var closed = settled.Where(c => c.ClosedAt <= w.First.At).ToArray();
            var hard = prior is not null && (w.Rebased || w.Reset < prior.Reset ||
                w.First.Plan != prior.First.Plan || w.First.Minutes != prior.First.Minutes ||
                w.First.Limit != prior.First.Limit);
            if (hard) regime++;
            var local = closed.Where(c => c.Regime == regime).ToArray();
            var borrow = local.Length == 0 && closed.Length > 0;
            var training = borrow ? closed.Where(c => c.Regime == closed[^1].Regime).ToArray() : local;
            var source = borrow ? "previous_regime" : "current_regime";
            var scores = training.SelectMany(c => c.Scores).Where(x => !x.Censored && x.MaturedAt <= w.First.At).ToArray();
            Next = PredictionBand.Fit(scores.Where(x => !x.ToEnd).Select(x => x.Ratio), source);
            Remaining = PredictionBand.Fit(scores.Where(x => x.ToEnd).Select(x => x.Ratio), source);
            ChangeBand = RatioBand.From(training.SelectMany(c => c.BlockRatios), .05);
            var track = new QuotaChanges(w, ChangeBand, mode, prior);
            Tracks.Add((w, track));
            // A next-10 outcome can mature during the active window.
            // A remaining-horizon outcome cannot mature before its end.
            var clock = Clocks[w] = clocks[i];
            var successor = i + 1 < windows.Count ? windows[i + 1] : null;
            var end = w.High == 100 ? w.Jumps.LastOrDefault()?.To ?? w.First.At :
                successor is not null && successor.First.At < w.Reset ? successor.First.At : w.Reset;
            var closedAt = clock.Close(end, successor);
            var scored = Replay(w, track, mode, clock, end, closedAt).Where(x => !x.ToEnd ||
                successor is not null || w.High == 100).ToArray();
            Origins.AddRange(scored);
            var prev = local.LastOrDefault(c => c.Window.Sum.Points > 0)?.Window;
            // A late outgoing plateau is not used for training, but does not
            // invalidate the last closed span available at the reset either.
            if (!hard && prior is not null && prior.Sum.Points > 0 &&
                prior.Jumps[^1].To <= w.First.At) prev = prior;
            if (w == current)
            {
                Previous = prev;
                Adjacent = PredictionBand.Fit(training.Where(c => c.Adjacent.HasValue)
                    .Select(c => c.Adjacent!.Value), "adjacent_windows");
                asOf = training.LastOrDefault()?.ClosedAt;
            }
            var sum = w.Sum;
            var adjacent = sum.Points > 0 && prev is not null ? sum.Level / prev.Sum.Level : (double?)null;
            // A late observation tagged with the old reset never enters an
            // overlapping successor's training set.
            settled.Add(new(w, regime, scored, QuotaChanges.Ratios(w.Blocks).ToArray(), adjacent,
                closedAt < w.Last.At ? w.Last.At : closedAt));
            if (RegimeSwitches(track).Any()) regime++;
        }
        var tests = Origins.Where(o => !o.ToEnd).ToArray();
        var finite = tests.Where(o => !o.Censored).ToArray();
        var tokens = finite.Where(o => o.TokenRatio.HasValue).ToArray();
        var coverage = Hits(tests);
        Validation = new(
            finite.Length == 0 ? null : finite.Average(t => Math.Abs(t.Ratio - 1) * t.Points),
            finite.Length == 0 ? null : finite.Average(t => Math.Abs(t.Ratio - 1)) * 100,
            settled.Count(c => c.Scores.Any(o => !o.ToEnd)), tests.Length, coverage, asOf,
            Next.Describe(coverage), Remaining.Describe(Hits(Origins.Where(o => o.ToEnd))),
            tokens.Length == 0 ? null : tokens.Average(x => 100 * Math.Abs(x.TokenRatio!.Value - 1)));
    }

    private static Coverage Hits(IEnumerable<Origin> scores)
    {
        int hits = 0, tests = 0, partial = 0, censored = 0;
        foreach (var s in scores)
        {
            if (s.Hit) hits++;
            if (s.Outcome == "partial") partial++;
            if (s.Censored) censored++;
            tests++;
        }
        return new(hits, tests) { Partial = partial, Censored = censored };
    }

    internal static IEnumerable<ScaleChange> RegimeSwitches(QuotaChanges track)
    {
        var revoked = track.Reversals().Select(r => (r.Rule, r.ConfirmedAt)).ToHashSet();
        return track.Events.Where(e => e.Change is
            { State: "confirmed", Basis: "H3" or "fast_path" or "regular_path", At: { } at }
            && !revoked.Contains((e.Change.Level, at)));
    }

    private IEnumerable<Origin> Replay(QuotaRuler window, QuotaChanges track, string mode,
        QuotaScoreClock clock, DateTimeOffset end, DateTimeOffset closedAt)
    {
        var jumps = window.Jumps;
        var priorCrossing = -1;
        for (var y = 10; y < 100; y += 10)
        {
            var a = jumps.FindIndex(j => j.Y >= y);
            if (a < 0 || a == jumps.Count - 1) yield break;
            if (a == priorCrossing) continue;
            priorCrossing = a;
            var start = jumps[a];
            if (clock.Crossing(start.To) is not { } from || QuotaScoreClock.Ready(from) > start.To ||
                clock.Prefix(start.To) is not { } prefix || start.To >= end) continue;
            var original = ReferenceEquals(prefix, window);
            var decisions = original ? track : new QuotaChanges(prefix, track.Thresholds, mode, null);
            var cut = prefix.PairedStart(start.To, decisions.CutAt(start.To));
            var anchor = prefix.Through(start.To, cut);
            if (anchor.Points == 0) continue;
            var card = original ? clock.Prices : new QuotaCardCoverage(prefix);
            var exact = card.Cost(prefix.Jumps.Where(j => j.Reason is null && !(j.From < cut) && j.To <= start.To));
            var full = prefix.Through(start.To);
            var next = jumps.FindIndex(j => j.Y >= y + 10);
            if (next > a && Score(next, Next, false) is { } shortTerm)
                yield return shortTerm;
            var last = jumps.FindLastIndex(j => j.To <= end);
            if (last > a && Score(last, Remaining, true) is { } tail)
                yield return tail;

            Origin? Score(int b, PredictionBand distribution, bool toEnd)
            {
                var span = jumps.GetRange(a + 1, b - a);
                if (span.Any(j => j.Reason is not null) || jumps[b].To > end ||
                    clock.Crossing(jumps[b].To) is not { } to) return null;
                var points = jumps[b].Y - start.Y;
                var charged = clock.Index.Charged(span);
                var units = charged.Units;
                if (!charged.Known || units <= 0 || points <= 0) return null;
                var physical = anchor.Quantized();
                var shown = distribution.Apply(physical);
                var residual = toEnd ? QuotaForecastV2Service.RemainingPoints(100 - start.Y, mode) : null;
                var band = QuotaCardCoverage.Freeze(exact, anchor.Points, anchor.Runs, physical, shown, residual);
                if (residual is not null) shown = (Estimate)shown.Times(residual);
                var (low, high) = QuotaCardCoverage.Label(from.Family ?? from.Source, from.Rounding, from.Step ?? 1, to, points);
                var outcome = QuotaCardCoverage.Outcome(clock.Prices.Cost(span), residual?.Value ?? 1, shown, band, low, high);
                var mature = clock.LabelReady(start.To, to, charged);
                if (toEnd && closedAt > mature) mature = closedAt;
                var futureTokens = charged.Tokens;
                var past = prefix.Calls.TakeWhile(c => c.Call.At <= start.To);
                var intensity = past.Sum(c => c.Included) / past.Sum(c => (double)c.Call.Tokens);
                var predicted = intensity > 0 && futureTokens > 0 && past.All(c => c.Included.HasValue)
                    ? anchor.Level * points / intensity / futureTokens : null;
                return new(start.To, jumps[b].To, start.Y, points, units / points / anchor.Level,
                    units / points / full.Level, predicted, shown, outcome == "hit", toEnd, distribution.Count,
                    mature, outcome, high is null);
            }
        }
    }
}
