using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudeCalibrationStore;

namespace TokenScope.Core.ClaudeCode.Calibration;

internal sealed record ClaudeVote(ClaudeOrigin Origin, ClaudeScore Score, ClaudeTrial Trial, ClaudePair Pair);
internal sealed record ClaudeBallot(PromotionEvidence Evidence, double NominalLow90, double NominalHigh90,
    double WorstMean, double BestMean, bool Promote, bool Demote, ClaudeVote[] Votes);

internal static class ClaudeQuality
{
    // The same native usage can be observable in several pools. Sort only
    // after enforcing both acquisition clocks, the method and the tested rule.
    internal static ClaudeVote[] Votes(IEnumerable<ClaudeScore> scores,
        IReadOnlyDictionary<string, ClaudeOrigin> issued, IReadOnlySet<string> closed, DateTimeOffset asOf,
        IReadOnlySet<string>? registered = null)
    {
        var eligible = new List<ClaudeVote>();
        foreach (var s in scores)
        {
            if (s.Horizon != "next10" || s.Outcome == "censored" || s.Pairs is not [var pair] ||
                s.RuleIdentity != pair.RuleIdentity || !closed.Contains(s.Window) ||
                registered is not null && !registered.Contains(pair.RuleIdentity) ||
                !issued.TryGetValue(s.ForecastId, out var j) || j.Stream != s.Stream || j.Regime != s.Regime ||
                j.Window != s.Window || j.FrozenAt != s.At || j.TrainedThrough > j.FrozenAt ||
                j.FrozenAt > j.IssuedRecordedAt || j.IssuedRecordedAt >= s.End || s.End > s.ScoredAt ||
                s.ScoredAt > s.RecordedAt || s.RecordedAt > asOf || j.Pack.Pool.Reset > asOf ||
                j.Used % 10 != 0 || s.Points != 10 || !j.Trigger.Contains("jump", StringComparison.Ordinal))
                continue;
            var trial = j.Candidates.SingleOrDefault(c => c.Rule.Identity == pair.RuleIdentity);
            if (trial is null || trial.Rule.Reference != j.ReferenceModel || trial.Rule.Model != pair.Model ||
                trial.Rule.Tier != pair.Tier || trial.AppliedK != pair.AppliedK ||
                trial.Rule.Kind == "fixed" && trial.Rule.FixedK != pair.AppliedK ||
                trial.Rule.Kind == "rolling" && trial.Training.Output != pair.AppliedK ||
                trial.Training.RecordedAt > j.FrozenAt || trial.Training.AvailableAt > j.TrainedThrough ||
                trial.Training.ClosedAt > trial.Training.AvailableAt || pair.ScoredUsageKeys.Length == 0 ||
                pair.ScoredUsageKeys.Except(s.UsageKeys).Any()) continue;
            eligible.Add(new(j, s, trial, pair));
        }

        var accepted = new List<ClaudeVote>();
        var usage = new HashSet<(string Account, string Org, string Rule, string Key)>();
        var taken = new Dictionary<(string Stream, string Regime, string Window, string Rule), List<ClaudeVote>>();
        foreach (var vote in eligible.OrderBy(v => v.Origin.FrozenAt).ThenBy(v => v.Score.End)
            .ThenBy(v => v.Score.Id, StringComparer.Ordinal))
        {
            var j = vote.Origin;
            var s = vote.Score;
            var partition = (j.Stream, j.Regime, j.Window, vote.Pair.RuleIdentity);
            if (!taken.TryGetValue(partition, out var prior)) taken.Add(partition, prior = []);
            if (prior.Any(v => v.Score.At < s.End && s.At < v.Score.End ||
                v.Origin.Used < j.Used + 10 && j.Used < v.Origin.Used + 10)) continue;
            var keys = s.UsageKeys.Select(k => (j.Pack.Pool.AccountKey, j.Pack.Pool.OrgKey, vote.Pair.RuleIdentity, k)).ToArray();
            if (keys.Any(usage.Contains)) continue;
            usage.UnionWith(keys);
            prior.Add(vote);
            accepted.Add(vote);
        }
        return accepted.ToArray();
    }

    // Reuse only the agreed numerical primitives, never C3's score selection
    // or replacement policy. Every resample keeps whole windows intact.
    internal static ClaudeBallot Decide(ClaudeVote[] votes, int blocks)
    {
        var latest = votes.MaxBy(v => v.Origin.FrozenAt)!;
        var groups = votes.GroupBy(v => v.Score.Window).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        double Gain(ClaudeVote v) => Difference(v.Pair.Card, v.Pair.Candidate);
        RatioBand Cluster(Func<ClaudeVote, double> metric) =>
            QuotaCalibrationFit.ClusterBootstrap(groups.Select(g => (g.Sum(metric), g.Count())).ToArray());
        var nominal = Cluster(Gain);
        var lower = Cluster(v => v.Pair.WorstGain).Low;
        var upper = Cluster(v => v.Pair.BestGain).High;
        var worst = votes.Average(v => v.Pair.WorstGain);
        var best = votes.Average(v => v.Pair.BestGain);
        var minimum = QuotaCalibrationFit.PracticalFloor;
        var eligible = groups.Length >= QuotaCalibrationFit.RequiredWindows;
        var promote = eligible && lower > 0 && worst >= minimum;
        var demote = eligible && upper < 0 && best <= -minimum;
        var wins = votes.Count(v => Gain(v) > 0);
        var losses = votes.Count(v => Gain(v) < 0);
        var windowGains = groups.Select(g => Difference(g.Average(Gain), 0)).ToArray();
        var wWin = windowGains.Count(g => g > 0);
        var wLoss = windowGains.Count(g => g < 0);
        var ratio = latest.Trial.Training.Ratio.Reciprocal();
        var k = latest.Trial.AppliedK;
        var fixedRule = latest.Trial.Rule.Kind == "fixed";
        var evidence = new PromotionEvidence(latest.Pair.Model, k, fixedRule ? k : ratio.Low, fixedRule ? k : ratio.High,
            blocks, groups.Length, votes.Length, votes.Average(v => v.Pair.Card), votes.Average(v => v.Pair.Candidate),
            votes.Average(Gain), votes.Average(v => v.Pair.Resolution), minimum, lower, upper,
            wins, losses, QuotaCalibrationFit.SignP(wins, losses), wWin, wLoss, QuotaCalibrationFit.SignP(wWin, wLoss),
            "candidate", "候选晋升（待复核）");
        return new(evidence, nominal.Low, nominal.High, worst, best, promote, demote, votes);

        // One rounding at unity for each percentage error, expressed in pp.
        static double Difference(double a, double b) =>
            Math.Abs(a - b) <= 200 * (Math.BitIncrement(1d) - 1) ? 0 : a - b;
    }

    internal static ClaudeScore[] FirstVisible(IEnumerable<ClaudeScore> scores, DateTimeOffset asOf) =>
        scores.Where(s => s.RuleIdentity is null && s.End <= s.ScoredAt && s.ScoredAt <= s.RecordedAt &&
                s.RecordedAt <= asOf)
            .OrderBy(s => s.At).ThenBy(s => s.Id, StringComparer.Ordinal)
            .DistinctBy(s => (s.Stream, s.Regime, s.Window, s.Horizon, s.EndKey,
                Usage: Key(s.UsageKeys.Order(StringComparer.Ordinal).ToArray()))).ToArray();

    private static Coverage Count(IEnumerable<ClaudeScore> scores)
    {
        int hits = 0, tests = 0, partial = 0, censored = 0;
        foreach (var s in scores)
        {
            tests++;
            if (s.Hit) hits++;
            if (s.Outcome == "partial") partial++;
            if (s.Outcome == "censored") censored++;
        }
        return new(hits, tests) { Partial = partial, Censored = censored };
    }

    private static object Mean(IEnumerable<ClaudeScore> scores, Func<ClaudeScore, double?> select,
        bool signed = false, double scale = 100)
    {
        var values = scores.Where(s => s.Outcome != "censored").Select(select).OfType<double>().ToArray();
        if (values.Length == 0) return new Unavailable("no_closed_span", "没有本池本制度事前冻结的同目标成绩");
        return scale * (signed ? values.Average() : values.Average(Math.Abs));
    }

    private static object Horizon(ClaudeScore[] scores, string horizon, DateTimeOffset now, Coverage count)
    {
        var band = ClaudeClock.Band(scores, horizon, now);
        var description = band.Describe(count);
        return new { count.Hits, count.Tests, count.Partial, count.Censored, description.N, description.K,
            description.ExpectedCoverage, description.Source };
    }

    internal static ClaudeQualityUpdate Build(ClaudePoolSlice pool, ClaudeTrainingCatalog training,
        IReadOnlyList<ClaudePoolSlice> peers, IReadOnlyList<ClaudeScore> scores, ClaudeBallot[] ballots,
        IReadOnlyList<ClaudeCalibrationEvent> events)
    {
        var now = pool.T;
        var regime = pool.Id.Regime;
        var closed = training.Windows(regime, now).Select(x => (x.Value.Window, x.Value.Reset))
            .Concat(peers.Where(p => p.Id.Regime == regime && p.IsClosed).Select(p => (Window: p.WindowKey, p.Id.Reset)))
            .DistinctBy(x => x.Window).OrderBy(x => x.Reset).ToArray();
        var own = FirstVisible(scores.Where(s => s.Regime == regime), now);
        var next = own.Where(s => s.Horizon == "next10").ToArray();
        var measured = Count(next);
        var tail = Count(own.Where(s => s.Horizon == "toWindowEnd"));
        var trend = closed.Select(w =>
        {
            var rows = next.Where(s => s.Window == w.Window).ToArray();
            return new ClaudeTrend(w.Reset, Mean(rows, x => x.SignedError), Mean(rows, x => x.TokenError),
                Mean(rows, x => x.HourError), Mean(rows, x => x.SignedError, signed: true), Count(rows),
                Count(own.Where(s => s.Horizon == "toWindowEnd" && s.Window == w.Window)), w.Window);
        }).ToArray();
        var drift = QuotaCalibrationFit.Drift(trend.Select(t => new CalibrationTrend(t.ResetsAt, t.PointsMape,
            t.TokenMape, t.HoursMape, t.SignedError, t.Next10, t.ToWindowEnd)).ToArray());
        object? borrowed = null;
        if (closed.Length == 0 && training.Windows(null, now).LastOrDefault(e =>
                e.Value.Regime != regime && e.Value.Reset <= pool.Id.Start) is { } prior)
        {
            var older = FirstVisible(scores.Where(s => s.Regime == prior.Value.Regime), now);
            double[] Ratios(string name) => older.Where(s => s.Horizon == name).Select(s => s.Ratio).OfType<double>().ToArray();
            borrowed = new { regimeId = prior.Value.Regime, sourceText = "沿用上一制度的无量纲参考",
                kBands = training.BorrowedBands(prior), next10Ratios = Ratios("next10"), toWindowEndRatios = Ratios("toWindowEnd") };
        }
        var active = events.Where(e => e.Regime == regime && e.At <= now && e.EffectiveAt <= now)
            .GroupBy(e => e.RuleIdentity).Select(g => g.OrderBy(e => e.At).Last())
            .Where(e => e.State == "promoted" && e.Evidence is not null).ToArray();
        var proposed = ballots.Where(b => b.Promote && b.Votes[0].Score.Regime == regime &&
            !active.Any(e => e.RuleIdentity == b.Votes[0].Pair.RuleIdentity)).Select(b => b.Evidence).ToArray();
        var source = borrowed is not null ? "previous_regime" : own.Any(s => s.Ratio.HasValue)
            ? "current_regime" : "quantization";
        var quality = new ClaudeForecastQuality(regime, Method, trend.Length, source, trend, measured, tail,
            active.Select(e => e.Evidence!).ToArray(), proposed, drift, borrowed);
        return new(quality, new
        {
            rollingMae = Mean(next, s => s.SignedError * s.Points, scale: 1),
            rollingMape = Mean(next, s => s.SignedError), tokenMape = Mean(next, s => s.TokenError),
            nWindows = trend.Length, nTests = measured.Tests, intervalHitRate = measured, calibrationAsOf = now,
            next10 = Horizon(own, "next10", now, measured), toWindowEnd = Horizon(own, "toWindowEnd", now, tail)
        });
    }
}
