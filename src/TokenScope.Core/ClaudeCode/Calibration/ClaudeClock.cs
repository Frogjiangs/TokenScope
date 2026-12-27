using TokenScope.Core.Analytics;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudeCalibrationStore;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudePartition;

namespace TokenScope.Core.ClaudeCode.Calibration;

// Only the forecast assembler knows which complete charge declarations
// apply in this pool. This consumer never rebuilds a route from a payment
// label, the default model family, or the LP's relaxed price envelope.
internal sealed class ClaudeClock(ClaudeTrainingCatalog training)
{
    private readonly Dictionary<string, JointFit> _solutions = new(StringComparer.Ordinal);

    private static bool Witness(ClaudePoolSlice pool, ClaudeEndpoint r) =>
        r.Active && !r.Censored && r.Proven && r.VisibleAt <= pool.K && r.EffectiveAt <= pool.T &&
        pool.Evidence.Any(e => e.Kind is "watermark" or "restart" && r.WatermarkKeys.Contains(e.Key) &&
            e.Target == r.Key && e.Through <= r.EffectiveAt && e.RecordedAt <= pool.K && e.At <= pool.T);

    private static bool Closure(ClaudePoolSlice pool, ClaudeEndpoint r) => r.Closed &&
        pool.Evidence.Any(e => e.Kind == "window_close" && r.ClosureKeys.Contains(e.Key) && e.Target == r.Key &&
            e.At >= pool.Id.Reset && e.At <= pool.T && e.RecordedAt <= pool.K);

    internal ClaudeOrigin? Freeze(ClaudePoolSlice p, IReadOnlyList<ClaudeOrigin> existing,
        IReadOnlyList<ClaudeScore> history, IReadOnlyList<ClaudeRule>? rules, DateTimeOffset issuedAt)
    {
        if (!p.Live || p.K != p.T || p.IsClosed || p.T > issuedAt || p.Phase != "active") return null;
        var latest = p.Readings.Where(r => r.Active && r.EffectiveAt <= p.T).OrderByDescending(r => r.EffectiveAt)
            .ThenByDescending(r => r.Key, StringComparer.Ordinal).ToArray();
        if (latest.Length == 0) return null;
        var level = latest[0];
        var tick = p.T.UtcTicks / TimeSpan.TicksPerHour;
        var hour = !existing.Any(j => j.FrozenAt.UtcTicks / TimeSpan.TicksPerHour == tick);
        // A displayed crossing can precede the first independently settled
        // frame at that level (v036 weekly fixture: seconds 9 and 10). Issue
        // on the confirmation clock, never back-date to the earlier frame.
        var plateau = latest.Skip(1).TakeWhile(r => r.Used == level.Used).ToArray();
        var crossing = latest.Length > plateau.Length + 1 && (plateau.Length == 0 ||
            Witness(p, level) && !plateau.Any(r => Witness(p, r)));
        var jump = crossing &&
            !existing.Any(j => j.Origin.Key == level.Key && j.Trigger.Contains("jump", StringComparison.Ordinal));
        if (!hour && !jump) return null;
        var trigger = jump ? hour ? "jump_hour" : "jump" : "hour";
        var key = Record(p.Id, "journal", jump ? level.Key : $"hour:{tick}", jump ? level.EffectiveAt.UtcTicks : tick);
        var segment = p.Current;
        var eligible = level.EffectiveAt == p.T && Witness(p, level) && segment is not null &&
            segment.ReadingKeys.Contains(level.Key);
        var prefix = eligible ? p.Prefix(p.T, segment!.ReadingKeys) : null;
        var prefixKeys = prefix?.UsageKeys.ToHashSet(StringComparer.Ordinal);
        var use = p.Calls.Where(c => prefixKeys?.Contains(c.Key) == true).ToArray();
        var reason = !eligible ? "no_origin_witness" : prefix is null ? "ambiguous_prefix" :
            use.Any(c => !c.Confirmed || c.PriceVersion is null) ? "unpriced_or_optional" : null;
        var fit = reason is null ? segment!.Solve() : null;
        if (fit is { IsFeasible: false }) reason = "uncertified_region";
        var candidates = reason is null && jump ? training.Issue(p, fit!, rules) : [];
        var units = use.Where(x => x.Confirmed).GroupBy(x => x.Column)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Units!.Value), StringComparer.Ordinal);
        var prices = ClaudeCalibrationSpans.Versions(p.Calls);
        var target = Key("actual_usage", p.Id.LimitId, p.Id.Scope, "subscription", p.MethodVersion);
        var composition = Key(target, units, segment?.Normalization, prices);
        var shown = p.Display;
        // The reference ruler is independently available even if this
        // window did not supply the account-level token/hours display.
        if (p.ReportRuler is not null && shown?.UnitsPerPoint is null)
            shown = (shown ?? new(null, null, null, null, null, null, [])) with { UnitsPerPoint = p.ReportRuler };
        return new(key, Stream(p.Id), p.Id.Regime, p.WindowKey, p.T, issuedAt, p.T, trigger,
            p.ReportConditional ? "report_clock_conditional" : "joint_c1", target, composition, prices,
            segment?.Window.Reference ?? "", fit?.CardStatus ?? "unresolved", reason, level, prefix,
            ClaudeCalibrationSpans.Pack(p), shown, p.Pairs.Sum(pair => pair.Points), units, candidates,
            Band(history, "next10", p.T), Band(history, "toWindowEnd", p.T));
    }

    internal static PredictionBand Band(IEnumerable<ClaudeScore> scores, string horizon, DateTimeOffset cutoff) =>
        PredictionBand.Fit(scores.Where(s => s.RuleIdentity is null && s.Horizon == horizon &&
            s.RecordedAt <= cutoff && s.End <= cutoff && s.Outcome != "censored")
            .Select(s => s.Ratio).OfType<double>().Where(r => r > 0 && double.IsFinite(r)));

    internal ClaudeAssessment Earn(ClaudeOrigin j, ClaudePoolSlice p, string horizon,
        DateTimeOffset scoredAt, DateTimeOffset recordedAt, ClaudeTrial? trial = null)
    {
        if (j.Ineligible is not null || j.Prefix is null || j.Pack.Segments.LastOrDefault() is not { } frozen)
            return new(j.Ineligible ?? "no_frozen_origin");
        if (!p.Live || p.T != p.K || p.T > scoredAt || scoredAt > recordedAt) return new("future_evidence");
        if (j.MethodVersion != p.MethodVersion || j.Stream != Stream(p.Id) || j.Regime != p.Id.Regime ||
            j.Window != p.WindowKey) return new("wrong_partition");
        var origin = p.Readings.FirstOrDefault(r => r.Key == j.Origin.Key);
        var a = j.FrozenAt;
        if (origin is null || origin.EffectiveAt != a || j.Origin.VisibleAt > a || !Witness(p, origin) ||
            !j.Origin.Proven || j.DebitWitnesses.Length == 0) return new("no_origin_witness");

        var future = p.Readings.Where(r => r.EffectiveAt > a && r.EffectiveAt <= p.T && r.VisibleAt <= p.K)
            .OrderBy(r => r.EffectiveAt).ThenBy(r => r.Key, StringComparer.Ordinal);
        ClaudeEndpoint? end;
        var censored = false;
        if (horizon == "toWindowEnd")
        {
            if (!p.IsClosed) return new("window_not_closed");
            end = future.LastOrDefault(r => Closure(p, r) && Witness(p, r));
            if (end is null) return new("no_closed_endpoint");
        }
        else if (horizon == "next10")
        {
            end = future.FirstOrDefault(r => (decimal)r.Used - (decimal)j.Used >= 10m);
            if (end is null) return new("not_mature");
            censored = (decimal)end.Used - (decimal)j.Used > 10m || end.Censored;
            if (!Witness(p, end) && !(end.Censored && end.Active && end.WatermarkKeys.Length != 0 &&
                p.Evidence.Any(e => e.Target == end.Key && end.WatermarkKeys.Contains(e.Key) &&
                    e.Kind == "watermark" && e.Through <= end.EffectiveAt && e.RecordedAt <= p.K)))
                return new("no_exact_end");
        }
        else return new("unsupported_horizon");
        var b = end.EffectiveAt;
        if (j.TrainedThrough > a || a > j.IssuedRecordedAt || j.IssuedRecordedAt >= b ||
            b > scoredAt || b > p.Id.Reset) return new("clock_order");
        var actual = p.Settlement(a, b);
        if (actual.Pending.Length != 0 || !actual.Necessary.ToHashSet().SetEquals(actual.Possible))
            return new("unresolved_target", Settlement: actual, Terminal: end);
        if (actual.Contamination.Length != 0) return new("contaminated_truth", Settlement: actual, Terminal: end);
        if (actual.Necessary.Length == 0) return new("unknown_settlement", Settlement: actual, Terminal: end);
        var prefix = p.Prefix(a, j.ReadingKeys);
        if (prefix is null || prefix.Basis != j.PrefixBasis) return new("corrected_prefix", Settlement: actual, Terminal: end);
        if (!prefix.SettledKeys.SequenceEqual(j.SettledAtOrigin)) return new("corrected_settlement", Settlement: actual, Terminal: end);
        if (!actual.Scorable || actual.Calls.Any(x => x.VisibleAt > p.K || x.PriceVersion is null ||
            !j.PriceVersion.Contains(x.PriceVersion))) return new("not_comparable", Settlement: actual, Terminal: end);
        if (actual.Vector.Keys.Any(k => !frozen.Normalization.ContainsKey(k))) return new("new_column", Settlement: actual, Terminal: end);
        var delta = (double)((decimal)end.Used - (decimal)j.Used);
        if (delta <= 0) return new("nonpositive_truth");

        if (!_solutions.TryGetValue(j.Id, out var fit)) _solutions[j.Id] = fit = frozen.Solve();
        if (!fit.IsFeasible) return new("uncertified_region");
        var prediction = fit.Project(actual.Vector);
        var card = fit.CardProject(actual.Vector);
        if (prediction.Value is not { } predicted || prediction.Interval is not { } physical)
            return new("no_finite_target");
        var truth = ClaudeCalibrationSpans.Difference(j.Origin, end);
        var width = horizon == "next10" ? j.NextBand : j.EndBand;
        var shown = width.Apply(new(predicted, physical.Low, physical.High));
        var envelope = new JointInterval(shown.Low, shown.High ?? double.PositiveInfinity);
        var outcome = censored ? "censored" : envelope.Low <= truth.Low && envelope.High >= truth.High ? "hit" :
            envelope.High < truth.Low || envelope.Low > truth.High ? "miss" : "partial";
        var units = actual.Calls.Sum(x => x.Units!.Value);
        var tokens = actual.Calls.Sum(x => x.Parts.Total);
        var hours = (b - a).TotalHours;
        var signed = censored ? (double?)null : predicted / delta - 1;
        var ratio = censored ? (double?)null : delta / predicted;
        var issued = j.Basis != "report_clock_conditional";
        var tokenErr = !censored && issued && tokens > 0 ? j.TokensPerPoint?.Value * delta / tokens - 1 : null;
        var hourErr = !censored && issued && j.UnitsPerHour is > 0 && (horizon == "next10" || end.Exhausted)
            ? j.UnitsPerPoint?.Value * delta / j.UnitsPerHour.Value / hours - 1 : null;
        var truthKey = Key(j.Window, j.Origin.Key, end.Key, actual.Necessary, truth);
        var targetKey = Key(j.TargetKey, horizon, j.Origin.Key, end.Key);
        var actualBasis = Key(actual.Calls.Select(x => new { x.Key, x.PriceVersion, x.Column, x.Model, x.Tier,
            x.Parts, x.Units, x.At }).ToArray(), actual.Vector);
        ClaudePair[] pairs = [];
        if (trial is not null)
        {
            if (censored || horizon != "next10" || j.Used % 10 != 0 ||
                !j.Trigger.Contains("jump", StringComparison.Ordinal)) return new("not_vote_origin");
            if (!j.Candidates.Any(c => c.Rule.Identity == trial.Rule.Identity &&
                    c.AppliedK == trial.AppliedK && c.Training.Revision == trial.Training.Revision) ||
                !training.Verify(j, trial, fit)) return new("reference_unavailable");
            var independent = Independent(p, trial, actual, a, b, truth);
            if (independent is null) return new("not_independent", Settlement: actual, Terminal: end);
            truthKey = independent.Value.Key;
            pairs = [independent.Value.Pair];
        }
        var scoreId = j.ScoreKey(horizon, trial);
        var baseline = issued && j.UnitsPerPoint?.Value > 0 ? (double)units / j.UnitsPerPoint.Value : (double?)null;
        var score = new ClaudeScore(scoreId, j.Stream, j.Regime, j.Window, j.Id, targetKey, truthKey,
            truth, actual.Necessary, horizon, a, b, scoredAt, recordedAt, delta, units, tokens, hours,
            ratio, signed, tokenErr, hourErr, outcome, pairs, trial?.Rule.Identity, end.Key,
            end.WatermarkKeys, end.ClosureKeys, actualBasis, actual.Vector, predicted, baseline,
            envelope, fit.CardStatus, card.Interval);
        return new(censored ? "censored" : "mature", score, actual, end);
    }

    private static (string Key, ClaudePair Pair)? Independent(ClaudePoolSlice p, ClaudeTrial trial,
        ClaudeTargetSet set, DateTimeOffset a, DateTimeOffset b, JointInterval total)
    {
        var rule = trial.Rule;
        var model = set.Calls.Where(x => x.Model == rule.Model && x.Tier == rule.Tier).ToArray();
        if (model.Length == 0 || model.Any(x => x.Column != trial.Training.Column)) return null;
        var keys = model.Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();
        var evidence = p.Evidence.Where(e => e.Kind == "independent_debit" && e.Model == rule.Model &&
            e.Tier == rule.Tier && e.LimitId == p.Id.LimitId && e.Start == a && e.End == b &&
            e.RecordedAt <= p.K && e.At <= p.T && !string.IsNullOrWhiteSpace(e.Source) &&
            e.Points > 0 && e.Resolution >= 0 && keys.SequenceEqual(e.UsageKeys.Order(StringComparer.Ordinal)))
            .OrderBy(e => e.Key, StringComparer.Ordinal).ToArray();
        if (evidence.Length == 0 || evidence.Select(e => (e.Points, e.Resolution)).Distinct().Count() != 1) return null;
        var witness = evidence[0];
        var d = witness.Points!.Value;
        var band = new JointInterval(d - witness.Resolution, d + witness.Resolution);
        if (band.Low <= 0 || band.Low > total.High || model.Length == set.Calls.Length && band != total) return null;
        var baseline = trial.Reference * (double)model.Sum(x => x.Units!.Value);
        var candidate = baseline / trial.AppliedK;
        if (!(baseline > 0 && candidate > 0 && double.IsFinite(candidate))) return null;
        double Error(double predicted, double label) => 100 * Math.Abs(predicted / label - 1);
        double Gain(double label) => Error(baseline, label) - Error(candidate, label);
        var gains = new[] { band.Low, band.High, baseline, candidate }
            .Where(x => x >= band.Low && x <= band.High).Select(Gain).ToArray();
        return (witness.Key, new(rule.Model, rule.Tier, Error(baseline, d), Error(candidate, d),
            100 * witness.Resolution / d, rule.Identity, trial.AppliedK, baseline, candidate, keys,
            d, band, gains.Min(), gains.Max()));
    }
}
