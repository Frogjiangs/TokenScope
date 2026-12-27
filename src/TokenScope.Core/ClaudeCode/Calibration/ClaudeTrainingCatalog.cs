using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.ClaudeCode.Forecast;

namespace TokenScope.Core.ClaudeCode.Calibration;

// Scoped to one stream and one evaluation. Keep all revisions so a later
// correction cannot advance the training clock of a previously issued rule.
internal sealed class ClaudeTrainingCatalog(IReadOnlyList<ClaudeEntry<ClaudeSpan>> spans)
{
    private readonly Dictionary<long, JointFit> _solved = [];

    internal ClaudeEntry<ClaudeSpan>[] Windows(string? regime, DateTimeOffset through) =>
        spans.Where(e => e.Value.Kind == "window" && (regime is null || e.Value.Regime == regime) &&
            e.Value.Reset <= through && e.Value.AvailableAt <= through && e.RecordedAt <= through)
        .GroupBy(e => (e.Value.Regime, e.Value.Window)).Select(g => g.MaxBy(e => e.RowId)!)
        .OrderBy(e => e.Value.Reset).ThenBy(e => e.Value.Window, StringComparer.Ordinal).ToArray();

    private static bool HasPoint(JointModel m) => m.Status is "bounded" or "identified" &&
        m.Coefficient.Low > 0 && m.CoefficientTarget.Value is > 0 and < double.PositiveInfinity;

    internal static double? Reference(JointFit fit, ClaudeSegment segment, string column) =>
        fit.IsFeasible && segment.Window.Reference == column && fit.Models.TryGetValue(column, out var reference)
        && HasPoint(reference) ? reference.CoefficientTarget.Value : null;

    private ClaudeTraining? Train(ClaudeEntry<ClaudeSpan> entry, ClaudeRule rule)
    {
        var w = entry.Value;
        var columns = w.Pack.Responses.Where(x => x.Possible && x.Model == rule.Model && x.Tier == rule.Tier)
            .Select(x => x.Column).Distinct(StringComparer.Ordinal).ToArray();
        if (columns is not [var column] || column == rule.Reference ||
            w.Pack.Segments is not [var segment] || w.Pack.Gaps.Length != 0 ||
            segment.Window.Reference != rule.Reference ||
            w.Pack.Readings.MaxBy(r => r.EffectiveAt) is not { Proven: true, Active: true, Censored: false } ||
            w.Pack.Responses.Any(x => x.Possible && (!x.Confirmed || x.PriceVersion is null)))
            return null;
        if (!_solved.TryGetValue(entry.RowId, out var fit))
            _solved[entry.RowId] = fit = segment.Solve();
        if (Reference(fit, segment, rule.Reference) is null ||
            !fit.Models.TryGetValue(column, out var model) || !HasPoint(model) ||
            model.Ratio is not { Low: > 0, High: < double.PositiveInfinity } ratio) return null;
        var output = 2 / (ratio.Low + ratio.High);
        if (output <= 0 || !double.IsFinite(output)) return null;
        return new(w.Id, entry.RowId, w.Window, rule.Reference, w.Reset, w.AvailableAt, entry.RecordedAt,
            w.SourceKeys, ratio, output, column, w.PriceVersion);
    }

    internal ClaudeTrial[] Issue(ClaudePoolSlice pool, JointFit fit, IReadOnlyList<ClaudeRule>? registered)
    {
        if (pool.Current is not { } current) return [];
        var previous = Windows(pool.Id.Regime, pool.T).LastOrDefault(w => w.Value.Window != pool.WindowKey);
        if (previous is null) return [];
        var rules = registered ?? previous.Value.Parts
            .Where(p => p.Units is > 0 && p.Tier != "unknown")
            .Select(p => new ClaudeRule("rolling", "previous_closed", "1", p.Model, p.Tier, current.Window.Reference))
            .ToArray();
        var prices = ClaudeCalibrationSpans.Versions(pool.Calls);
        var result = new List<ClaudeTrial>();
        foreach (var rule in rules.DistinctBy(r => r.Identity))
        {
            if (rule.Kind is not ("rolling" or "fixed") || rule.Tier == "unknown" ||
                Reference(fit, current, rule.Reference) is not { } reference ||
                Train(previous, rule) is not { } training || !training.PriceVersions.SequenceEqual(prices) ||
                !fit.Models.TryGetValue(training.Column, out var target) || !HasPoint(target)) continue;
            var k = rule.Kind == "fixed" ? rule.FixedK : training.Output;
            if (k is > 0 and < double.PositiveInfinity) result.Add(new(rule, k.Value, reference, training));
        }
        return result.ToArray();
    }

    internal bool Verify(ClaudeOrigin origin, ClaudeTrial trial, JointFit frozen)
    {
        var rule = trial.Rule;
        var trained = trial.Training;
        if (origin.ReferenceModel != rule.Reference || trained.ReferenceModel != rule.Reference ||
            origin.Pack.Segments.LastOrDefault() is not { } segment ||
            Reference(frozen, segment, rule.Reference) != trial.Reference ||
            trained.ClosedAt > trained.AvailableAt || trained.AvailableAt > origin.TrainedThrough ||
            trained.RecordedAt > origin.FrozenAt || origin.TrainedThrough > origin.FrozenAt) return false;
        var previous = Windows(origin.Regime, origin.TrainedThrough).LastOrDefault(w => w.Value.Window != origin.Window);
        if (previous is null || previous.Value.Stream != origin.Stream || previous.RowId != trained.Revision ||
            Train(previous, rule) is not { } replay || replay.SpanId != trained.SpanId ||
            replay.Output != trained.Output || replay.Ratio != trained.Ratio || replay.Column != trained.Column ||
            !replay.PriceVersions.SequenceEqual(origin.PriceVersion) || !replay.PriceVersions.SequenceEqual(trained.PriceVersions) ||
            !replay.SourceKeys.SequenceEqual(trained.SourceKeys)) return false;
        var tested = rule.Kind switch { "fixed" => rule.FixedK, "rolling" => replay.Output, _ => null };
        return tested is > 0 && tested == trial.AppliedK;
    }

    internal Dictionary<string, double[]> BorrowedBands(ClaudeEntry<ClaudeSpan> entry)
    {
        var bands = new Dictionary<string, double[]>(StringComparer.Ordinal);
        if (entry.Value.Pack.Segments is [var prior])
            foreach (var p in entry.Value.Parts)
            {
                var rule = new ClaudeRule("rolling", "previous_closed", "1", p.Model, p.Tier, prior.Window.Reference);
                if (Train(entry, rule) is { } proof)
                    bands[proof.Column] = [proof.Output, 1 / proof.Ratio.High, 1 / proof.Ratio.Low];
            }
        return bands;
    }
}
