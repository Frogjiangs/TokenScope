namespace TokenScope.Core.Analytics.Joint;

public static partial class JointEstimator
{
    /// <summary>Compare two segments whose routing, measurement basis and boundaries were established upstream.</summary>
    public static JointChange Diagnose(JointWindow before, JointWindow after, JointChangeEvidence? evidence = null)
    {
        if (before.Reference != after.Reference) throw new ArgumentException("Expected the same reporting reference.");
        var left = new WindowData(before);
        var right = new WindowData(after);
        var names = Names([left, right], null);
        var n = names.Length;
        var old = left.Build(names, "before", out var oldOpening);
        var current = right.Build(names, "after", out var newOpening);

        // H0: the very same beta can explain both sets of observations.
        var equal = old.Copy(current.Size - n);
        foreach (var row in current.Rows)
            equal.Rows.Add(row with
            {
                Terms = row.Terms.ToDictionary(p => p.Key < n ? p.Key : p.Key + old.Size - n, p => p.Value)
            });
        if (HasCommonRateWitness(equal, n, oldOpening, newOpening + old.Size - n))
            return new("unchanged", null, [], []);
        var first = equal.Check();
        // H0 tests alpha=1; this does not identify [1,1] as the entire
        // admissible range. No free-scale projection is needed under H0.
        if (first.Status == LpStatus.Optimal) return new("unchanged", null, [], []);
        if (!Separated(first)) return Unknown(first);
        var evidenceRows = equal.Conflict(first.Proof);
        // A rejected joint hypothesis is not an explanation. Each part must
        // itself admit a witness, including after an opening-level change.
        foreach (var part in new[] { old, current })
        {
            var own = part.Check();
            if (own.Status != LpStatus.Optimal)
                return own.Status == LpStatus.Infeasible ? Rejection("undetermined", part, own) : Unknown(own);
        }

        // H1: one common direction, two positive scales.
        var (system, t) = Common([old, current], names, null);
        var second = system.Check();
        if (second.Status == LpStatus.Optimal)
        {
            var ratio = system.Fractional(t[1]);
            if (ratio.Check().Status != LpStatus.Optimal || ratio.Range(ratio.Unit(t[0])) is not { } range)
                return Unknown(second);
            var alpha = range.Bounds;
            var kind = evidence?.Corroborated != true || alpha.Low <= 1 && alpha.High >= 1
                ? "undetermined" : evidence.CapacityConfirmed && evidence.AlternativesExcluded
                    ? "capacity" : "scale_compatible";
            return new(kind, alpha, evidenceRows, [], first.Proof);
        }
        if (!Separated(second)) return Unknown(second);
        // H2: separate directions. Require independent corroboration and
        // exclusions, never identify a particular changed model from a row.
        var relative = evidence is { Corroborated: true, AlternativesExcluded: true, CapacityConfirmed: false };
        return Rejection(relative ? "relative" : "undetermined", system, second);
    }

    // Without a settlement watermark many H0 systems have a direct witness:
    // an independent opening for each segment and a common nonnegative rate
    // large enough to meet all lower readings. This is only a feasibility
    // test, never an estimate. Certify *all* rows, including upper bounds,
    // in the original coordinates; otherwise use the full phase-I solve.
    private static bool HasCommonRateWitness(Region system, int models, int? before, int? after)
    {
        var point = new Q[system.Size];
        Q rate = 0;
        foreach (var row in system.Rows)
        {
            if (row.B.Sign >= 0) continue;
            Q slope = 0;
            foreach (var (column, coefficient) in row.Terms)
                if (column < models) slope += coefficient;
            if (slope.Sign < 0)
            {
                var needed = row.B / slope;
                if (needed > rate) rate = needed;
            }
            else
            {
                var opening = row.Source?.Segment == "before" ? before : after;
                if (opening is not { } index || !row.Terms.TryGetValue(index, out var weight) || weight.Sign >= 0)
                    return false;
                var needed = row.B / weight;
                if (needed > point[index]) point[index] = needed;
            }
        }
        Array.Fill(point, rate, 0, models);
        return Certificate.Verify(system.Rows, new Q[system.Size], LpStatus.Optimal, point, [],
            new Q[system.Rows.Count]).Status == LpStatus.Optimal;
    }

    public static JointChange Diagnose(JointWindow window, DateTimeOffset cut, JointChangeEvidence? evidence = null)
    {
        var all = new WindowData(window);
        var whole = all.Build(Names([all], null), "window").Check();
        if (whole.Status == LpStatus.Optimal) return new("unchanged", null, [], []);
        if (!Separated(whole)) return Unknown(whole);
        if (!all.Readings.Any(r => (r.Earliest ?? r.At) == cut && (r.Latest ?? r.At) == cut) ||
            all.Readings.Any(r => (r.Earliest ?? r.At) < cut && (r.Latest ?? r.At) > cut) ||
            all.Usage.Any(u => (u.Earliest ?? u.At) <= cut && (u.Latest ?? u.At) > cut) ||
            (window.GapEvidence ?? []).Any(g => (g.Earliest ?? g.At) <= cut && (g.Latest ?? g.At) > cut))
            return new("undetermined", null, [], [], whole.Proof);

        var before = window with
        {
            Readings = all.Readings.Where(r => (r.Latest ?? r.At) <= cut).ToArray(),
            Usage = all.Usage.Where(u => (u.Latest ?? u.At) <= cut).ToArray(),
            Gaps = window.Gaps.Where(t => t <= cut).ToArray(),
            GapEvidence = window.GapEvidence?.Where(g => (g.Latest ?? g.At) <= cut).ToArray()
        };
        var after = window with
        {
            Opening = null,
            Readings = all.Readings.Where(r => (r.Earliest ?? r.At) >= cut).ToArray(),
            Usage = all.Usage.Where(u => (u.Earliest ?? u.At) > cut).ToArray(),
            Gaps = window.Gaps.Where(t => t > cut).ToArray(),
            GapEvidence = window.GapEvidence?.Where(g => (g.Earliest ?? g.At) > cut).ToArray()
        };
        var decision = Diagnose(before, after, evidence);
        // Independent offsets/openings after splitting can explain a whole-
        // window conflict without any rate change.
        return decision.Kind == "unchanged" ? decision with { Kind = "undetermined", Proof = whole.Proof } : decision;
    }

    // A tiny separating value can certify the decimal LP as written, yet
    // still be indistinguishable at the input/readback precision. It is
    // not evidence of a changed meter.
    private static bool Separated(LpResult result) => result.Status == LpStatus.Infeasible &&
        -result.Exact.ToDouble() > result.Proof.ErrorBound;

    private static JointChange Unknown(LpResult result) => new("undetermined", null, [], [], result.Proof);

    private static JointChange Rejection(string kind, Region region, LpResult result)
    {
        var conflict = region.Conflict(result.Proof);
        var involved = conflict.SelectMany(c => c.Models).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        return new(kind, null, conflict, involved, result.Proof);
    }
}
