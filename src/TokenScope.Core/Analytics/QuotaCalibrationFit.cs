using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>Use whole, already closed regimes. No weighting and no model fitting to mixed blocks.</summary>
internal sealed class QuotaCalibrationFit
{
    internal const int RequiredWindows = 3;
    internal const int ForecastPoints = 10;
    // A 1 pp reduction in 10-point MAPE saves 0.1 point per forecast,
    // or one displayed quota point per ten such spans (a full allowance).
    internal const double PracticalFloor = 1;
    public PredictionBand Next { get; }
    public PredictionBand Tail { get; }
    public PredictionBand Adjacent { get; }
    public string Source { get; }
    public int OwnWindows { get; }
    public Dictionary<string, PromotionEvidence> Evidence { get; } = [];
    public CalibrationSpan[] Training { get; }

    public QuotaCalibrationFit(CalibrationArchive data, string stream, string regime, DateTimeOffset before,
        bool approved, string? excludeWindow = null)
    {
        var index = new QuotaWindowEvidenceIndex(data, stream, before);
        var excluded = excludeWindow is null ? null : index.Resolve(regime, excludeWindow);
        var closed = index.Windows.Where(s => s.Window != excluded).ToArray();
        var local = closed.Where(s => s.Regime == regime).ToArray();
        OwnWindows = local.Length;
        var borrow = local.Length == 0 && closed.Length > 0;
        Source = borrow ? "previous_regime" : local.Length > 0 ? "current_regime" : "quantization";
        Training = borrow ? closed.Where(s => s.Regime == closed[^1].Regime).ToArray() : local;
        // Pair actual neighbors first. Filtering missing windows before
        // pairing would silently treat W11 and W19 as consecutive resets.
        var neighbors = Training.Zip(Training.Skip(1))
            .Where(p => p.First.Points > 0 && p.First.Units > 0 && p.Second.Points > 0 && p.Second.Units > 0)
            .Select(p => (p.Second.Units / p.Second.Points) / (p.First.Units / p.First.Points));
        Adjacent = PredictionBand.Fit(neighbors, "adjacent_windows");
        var ids = Training.ToDictionary(w => w.Window);
        var scores = QuotaCalibration.OriginScores(data, stream, before, index).Where(x =>
            ids.TryGetValue(x.Window, out var window) && window.Regime == x.Regime).ToArray();
        // A top-coded target can test a bound but supplies no exact ratio
        // to train a future interval or to justify a promotion.
        Next = PredictionBand.Fit(scores.Where(x => x.Horizon == "next10" && x.ActualHigh.HasValue)
            .Select(x => x.Ratio), Source);
        Tail = PredictionBand.Fit(scores.Where(x => x.Horizon == "toWindowEnd" && x.ActualHigh.HasValue)
            .Select(x => x.Ratio), Source);
        var pairs = scores.Where(x => x.Horizon == "next10")
            .SelectMany(x => x.Pairs.Select(pair => (x.Window, Pair: pair))).ToLookup(x => x.Pair.Model);
        foreach (var group in pairs)
        {
            var model = group.Key;
            var paired = group.ToArray();
            var latest = paired[^1].Pair;
            var involved = data.SpansAt(before).Count(b => b.Kind == "block" && b.Stream == stream &&
                ids.TryGetValue(b.Window, out var selected) && b.Regime == selected.Regime &&
                b.Start >= selected.Start && b.End <= selected.End && b.Parts.Any(p => p.Model == model));
            var proof = Compare(model, latest.K, new(latest.Low, latest.High), involved, paired);
            var previous = data.Events.Values.Where(e => e.Stream == stream && e.Regime == regime &&
                e.Model == model && e.VisibleAt <= before && e.State is "promoted" or "demoted").MaxBy(e => e.At);
            var active = approved && (previous?.State == "promoted" ? !Demote(proof) : Eligible(proof));
            var candidate = !approved && Eligible(proof);
            Evidence[model] = proof with
            {
                Status = active ? "promoted" : candidate ? "candidate" : "card",
                StatusText = active ? "已晋升" : candidate ? "候选晋升（待复核）" : "按卡价"
            };
        }
    }

    internal static PromotionEvidence Compare(string model, double k, RatioBand band, int blocks,
        (string Window, PairedError Pair)[] pairs)
    {
        var card = pairs.Average(x => x.Pair.Card);
        var candidate = pairs.Average(x => x.Pair.Candidate);
        var gains = pairs.Select(x => (x.Window, Gain: GainPp(x.Pair.Card - x.Pair.Candidate))).ToArray();
        var clusters = gains.GroupBy(x => x.Window).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Sum: g.Sum(x => x.Gain), Count: g.Count())).ToArray();
        var ci = ClusterBootstrap(clusters);
        var win = gains.Count(x => x.Gain > 0);
        var loss = gains.Count(x => x.Gain < 0);
        var wWin = clusters.Count(x => GainPp(x.Sum / x.Count) > 0);
        var wLoss = clusters.Count(x => GainPp(x.Sum / x.Count) < 0);
        return new(model, k, band.Low, band.High, blocks, clusters.Length,
            pairs.Length, card, candidate, GainPp(gains.Average(x => x.Gain)), pairs.Average(x => x.Pair.Resolution),
            PracticalFloor, ci.Low, ci.High, win, loss, SignP(win, loss),
            wWin, wLoss, SignP(wWin, wLoss), "card", "按卡价");
    }

    // Both errors are |ratio - 1| * 100. A difference within one ULP
    // at unity per ratio (converted to pp) is a numerical tie.
    private static double GainPp(double value) =>
        Math.Abs(value) <= 2 * (Math.BitIncrement(1d) - 1d) * 100 ? 0 : value;

    // Each resampled window keeps ALL of its pairs together. The statistic
    // remains mean gain per pair; the resampling unit is the whole window.
    internal static RatioBand ClusterBootstrap((double Sum, int Count)[] windows)
    {
        var n = windows.Length;
        var exact = n <= 5;
        var draws = exact ? (int)Math.Pow(n, n) : 10_000;
        var values = new double[draws];
        var rng = new Random(20261212);
        for (var i = 0; i < draws; i++)
        {
            double sum = 0;
            int count = 0, code = i;
            for (var j = 0; j < n; j++)
            {
                var w = windows[exact ? code % n : rng.Next(n)];
                if (exact) code /= n;
                sum += w.Sum;
                count += w.Count;
            }
            values[i] = GainPp(sum / count);
        }
        Array.Sort(values);
        // Strict discrete tails: low > 0 iff 20 * count(gain <= 0) < draws.
        // Mirror the rank for demotion, including ties at exactly 5%.
        var rank = (draws - 1) / 20;
        return new(values[rank], values[draws - 1 - rank]);
    }

    internal static double SignP(int wins, int losses)
    {
        var n = wins + losses;
        var k = Math.Min(wins, losses);
        if (n == 0) return 1;
        var log = -n * Math.Log(2);
        for (var i = 1; i <= k; i++) log += Math.Log((n - i + 1d) / i);
        var mass = Math.Exp(log);
        var tail = mass;
        for (var i = k; i > 0; i--)
        {
            mass *= i / (n - i + 1d);
            tail += mass;
        }
        return Math.Min(1, 2 * tail);
    }

    internal static bool Eligible(PromotionEvidence p) =>
        p.Windows >= RequiredWindows &&
        p.Pairs >= RequiredWindows && p.Gain >= PracticalFloor && GainPp(p.GainLow90) > 0;

    internal static bool Demote(PromotionEvidence p) =>
        p.Windows >= RequiredWindows && p.Gain <= -PracticalFloor && GainPp(p.GainHigh90) < 0;

    public static Coverage Coverage(IEnumerable<ForwardScore> values)
    {
        int hits = 0, tests = 0, partial = 0, censored = 0;
        foreach (var row in values)
        {
            if (row.Withdrawal is not null) continue;
            if (row.Hit) hits++;
            if (row.Outcome == "partial") partial++;
            if (!row.ActualHigh.HasValue) censored++;
            tests++;
        }
        return new(hits, tests) { Partial = partial, Censored = censored };
    }

    internal static CalendarDrift Drift(CalibrationTrend[] trend)
    {
        if (trend.Length < 3 || trend[^1].SignedError is not double recent ||
            trend[^2].SignedError is not double previous)
            return new("none", 0, "none", "尚无两窗连续误差及更早参照。");
        var reference = RatioBand.From(trend.SkipLast(2).Select(x => x.SignedError).OfType<double>(), .05);
        if (reference is not { } band) return new("none", 0, "none", "此前没有可比较的前推误差。");
        int Side(double v) => v > 0 && v > band.High ? 1 : v < 0 && v < band.Low ? -1 : 0;
        var side = Side(recent);
        if (side == 0) return new("none", 2, "none", "近 2 窗前推误差无同向越界。");
        var both = Side(previous) == side;
        return new(both ? "alert" : "candidate", 2, side > 0 ? "higher" : "lower",
            (both ? "可能的官方调整，连续两窗同向偏离。" : "末窗偏离，等待下一窗。") +
            $"近两窗 {previous:+0.0;-0.0;0}%、{recent:+0.0;-0.0;0}%，此前 P5–P95 为 {band.Low:F1}% 至 {band.High:F1}%。");
    }
}
