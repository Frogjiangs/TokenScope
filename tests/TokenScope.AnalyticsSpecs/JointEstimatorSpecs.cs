using System.Diagnostics;
using TokenScope.Core.Analytics.Joint;

internal static class JointEstimatorSpecs
{
    private static DateTimeOffset T(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);
    private static JointReading R(int t, int p) => new(T(t), p, "S1");
    private static JointReading P(int t, double x, double half = 0) =>
        new(T(t), (int)Math.Round(10*x), "S2", x-half, x+half);
    private static JointUsage U(int t, string m, double v) => new(T(t), m, v, v, 1000);
    private static JointWindow W(JointReading[] r, JointUsage[] u) =>
        new("a", r, u, [], ResetAt: T(0), Opening: new(0, 0));

    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? why = null)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    private static void Equal(double actual, double expected)
    {
        if (!double.IsFinite(actual) || Math.Abs(actual - expected) > 1e-9)
            throw new InvalidOperationException($"Expected {expected:G17}, got {actual:G17}.");
    }

    internal static Task Readings()
    {
        var window = W([R(-1, 90), R(0, 0), R(1, 2), R(2, 2), R(3, 2)],
            [U(-1, "excluded", 100), U(1, "a", 10)]);
        var ticks = JointEstimator.Solve(window);
        Check(ticks.IsFeasible && ticks.HasJump && ticks.CardCompatible && ticks.ReadingCount == 4);
        Equal(ticks.Models["a"].Coefficient.Low, .1);
        Equal(ticks.Models["a"].Coefficient.High, .3);
        var mixed = JointEstimator.Solve(window with
        {
            Readings = [.. window.Readings, P(2, 2.3, .05), P(3, 2.31, .01)]
        });
        Check(mixed.IsFeasible && mixed.ReadingCount == 6);
        Equal(mixed.Models["a"].Coefficient.Low, .23);
        Equal(mixed.Models["a"].Coefficient.High, .232);
        Equal(mixed.Models["a"].TokensPerPoint!.Value.Low, 1000 / 2.32);
        var falling = JointEstimator.Solve(window with { Readings = [.. window.Readings, R(4, 0)] });
        Check(falling.Status == "infeasible" && falling.Conflict.Count >= 2);
        var shifted = JointEstimator.Solve(W([R(1, 80) with { Rounding = "ceil" },
            R(2, 79) with { Rounding = "floor" }], [U(1, "a", 79.1), U(2, "a", .1)]));
        Check(shifted.IsFeasible);
        var family = W([P(1, 79.1), R(1, 80) with { Family = "x" }, P(2, 79.2), R(2, 79) with { Family = "y" }],
            [U(1, "a", 79.1), U(2, "a", .1)]);
        Check(JointEstimator.Solve(family).IsFeasible);
        Check(!JointEstimator.Solve(family with
        {
            Readings = family.Readings.Select(x => x with { Family = "x" }).ToArray()
        }).IsFeasible);
        foreach (var (rounding, bottom) in new[] { ("floor", 2d), ("round", 1.5), ("ceil", 1d) })
        {
            var f = JointEstimator.Solve(W([R(1, 2) with { Rounding = rounding }], [U(1, "a", 1)]));
            Equal(f.Models["a"].Coefficient.Low, bottom);
            Equal(f.Models["a"].Coefficient.High, bottom + 1);
        }
        foreach (var p in new[] { 100, 101 })
            Check(double.IsPositiveInfinity(JointEstimator.Solve(W([R(1, p)], [U(1, "a", 1)])).Models["a"].Coefficient.High));
        var unknown = JointEstimator.Solve(W([P(1, 10)], [U(1, "a", 1)]) with { Opening = null });
        Check(unknown.Models["a"].Status == "zero_lower");
        var delayed = JointEstimator.Solve(W([P(1, 0), P(3, 10)], [U(1, "a", 10) with { Latest = T(2) }]));
        Check(delayed.IsFeasible && delayed.Models["a"].Status == "identified");
        var shared = JointEstimator.Solve(W([R(1, 0), R(2, 10)], [new(T(1), "a", 0, 100)]));
        Check(!shared.IsFeasible && shared.Proof!.Status == "infeasible");
        var late = W([P(2, 5), P(4, 1) with { Earliest = T(1), Latest = T(1) }],
            [U(1, "a", 1), U(2, "a", 4)]);
        Check(JointEstimator.Solve(late).IsFeasible);
        var sparse = W([R(4, 7) with { Earliest = T(0) }], [U(1, "a", 3)]);
        var rate = JointEstimator.Solve(sparse).Models["a"];
        Check(rate.CoefficientTarget is { PointStatus: "bound_only", Value: null, Proof.Status: "unbounded" });
        Equal(rate.Coefficient.Low, 2);
        return Task.CompletedTask;
    }

    internal static Task ZeroFaces()
    {
        var window = W([R(0, 0), R(10, 5), P(10, 5.9, .05), R(20, 14), P(20, 14.3, .05),
                R(30, 22), P(30, 22.8, .05), R(40, 32), P(40, 32.7, .05)],
            [U(6, "a", 3), U(6, "b", 1), U(6, "c", 2),
             new(T(16), "a", .5, 2, 1000), U(16, "b", 4), U(16, "c", 2),
             U(26, "a", 2), U(26, "b", 2), U(26, "c", 5),
             U(36, "a", 4), U(36, "b", 3), U(36, "c", 2)]);
        var fit = JointEstimator.Solve(window);
        Check(fit.IsFeasible);
        // Under shared z, an earlier outer-envelope endpoint need not
        // survive. Explicitly test a feasible zero face with a free column.
        var free = JointEstimator.Solve(W([P(1, 2)], [U(1, "a", 1), U(1, "c", 3)]));
        var m = free.Models["c"];
        Check(m.Coefficient.Low == 0 && m.Ratio!.Value.Low == 0);
        Check(double.IsPositiveInfinity(m.UnitsPerPoint.High) && double.IsPositiveInfinity(m.TokensPerPoint!.Value.High));
        Check(free.Combination(new Dictionary<string, double> { ["c"] = 2 }).Low == 0);
        var tiny = JointEstimator.Solve(W([P(1, 2)], [U(1, "a", 1e15)]));
        Check(tiny.Models["a"].Coefficient.Low > 0);
        var excluded = JointEstimator.Solve(W([P(0, 0), P(1, 0)], [U(1, "a", 1)]));
        Check(excluded.IsFeasible && excluded.ReferenceStatus == "zero" && excluded.RatioBounds.Count == 0);
        Check(double.IsPositiveInfinity(excluded.Models["a"].UnitsPerPoint.Low));
        return Task.CompletedTask;
    }

    internal static Task Windows()
    {
        static JointWindow Sum(double total) => W([P(1, 1), P(2, 1 + total)],
            [U(1, "a", 1), U(2, "b", 1), U(2, "c", 1)]);
        var first = Sum(1);
        var second = Sum(2);
        var a = JointEstimator.Solve(first);
        var b = JointEstimator.Solve(second);
        Check(a.RatioBounds["b"].Low == b.RatioBounds["b"].Low && a.RatioBounds["c"].Low == b.RatioBounds["c"].Low);
        var conflict = JointEstimator.Solve([first, second]);
        Check(conflict.Status == "infeasible" && conflict.Proof!.Multipliers.Length > 0);
        var same = JointEstimator.Solve([first, W([P(1, 2), P(2, 4)], first.Usage.ToArray())]);
        Check(same.IsFeasible && same.DirectionBounds["a"].Low == .5);
        Equal(same.ScaleBounds[0].Low, .5); Equal(same.ScaleBounds[1].High, .25);
        Equal(same.Models["a"].Coefficient.Low, 2);
        var limit = JointEstimator.Solve([W([P(1, 1)], [U(1, "a", 1)]),
            W([P(1, 0), P(2, 1)], [U(1, "a", 1), U(2, "b", 1)])]);
        Check(limit.Status == "unresolved" && !limit.IsFeasible);
        return Task.CompletedTask;
    }

    internal static Task Portfolios()
    {
        var fixedMix = W([R(2, 50) with { Rounding = "floor" }], [U(1, "a", 100), U(1, "b", 100)]);
        var fit = JointEstimator.Solve(fixedMix);
        var plan = new Dictionary<string, double> { ["a"] = .5, ["b"] = .5 };
        var mix = fit.Project(plan);
        Check(fit.CardCompatible && fit.Models["b"].Status == "zero_lower" && mix.Status == "combined_only");
        Check(double.IsPositiveInfinity(fit.RatioBounds["b"].High));
        Equal(mix.Interval!.Value.Low, .25); Equal(mix.Interval!.Value.High, .255);
        Equal(mix.Value!.Value, 2 * .25 * .255 / .505);
        Equal(mix.RelativeError!.Value, .005 / .505);
        Equal(fit.Project(plan, true, 1e6).Value!.Value, 2e6 / .505);
        var changed = fit.Project(new Dictionary<string, double> { ["a"] = .9, ["b"] = .1 });
        Equal(changed.Interval!.Value.Low, .05); Equal(changed.Interval.Value.High, .459);
        var one = JointEstimator.Solve(W([R(1, 1) with { Rounding = "floor" }], [U(1, "a", 100)]));
        Check(one.Models["a"].Status == "bounded");
        var noJump = JointEstimator.Solve(W([R(1, 0)], [new(T(1), "a", 0, double.PositiveInfinity)]));
        Check(!noJump.HasJump && noJump.IsFeasible && noJump.Models["a"].CoefficientTarget.PointStatus == "bound_only");
        return Task.CompletedTask;
    }

    internal static Task Changes()
    {
        static JointWindow Span(double a, double b) =>
            W([P(0, 0), P(1, 2*a+b), P(2, 3*a+4*b)],
                [U(1, "a", 2), U(1, "b", 1), U(2, "a", 1), U(2, "b", 3)]);
        var old = Span(1, 2);
        var noWatermark = W([R(0, 30), R(1, 40), R(2, 55)],
            [U(1, "a", 2) with { Latest = DateTimeOffset.MaxValue },
             U(2, "b", 1) with { Latest = DateTimeOffset.MaxValue }]) with { Opening = null };
        var later = noWatermark with { Readings = [R(0, 65), R(1, 70), R(2, 95)] };
        Check(JointEstimator.Diagnose(noWatermark, later).Kind == "unchanged");
        var contradiction = later with { Readings = [R(0, 65), R(1, 5), R(2, 95)] };
        Check(JointEstimator.Diagnose(noWatermark, contradiction) is
            { Kind: "undetermined", Proof.Status: "infeasible" });
        Check(JointEstimator.Diagnose(old, old).Kind == "unchanged");
        Check(JointEstimator.Diagnose(old, Span(2, 4)).Kind == "undetermined");
        var scale = JointEstimator.Diagnose(old, Span(2, 4), new(true, true));
        Check(scale.Kind == "scale_compatible" && scale.Proof!.Status == "infeasible");
        Equal(scale.Alpha!.Value.Low, 2); Equal(scale.Alpha.Value.High, 2);
        Check(JointEstimator.Diagnose(old, Span(2, 4), new(true, true, true)).Kind == "capacity");
        var change = JointEstimator.Diagnose(old, Span(1, 1), new(true, true));
        Check(change.Kind == "relative" && change.Alpha is null && change.Conflict.Count > 0);
        Check(JointEstimator.Diagnose(old, Span(1, 1), new(true)).Kind == "undetermined");
        var decimalBoundary = JointEstimator.Diagnose(W([P(1, 1)], [U(1, "a", 1)]),
            W([P(1, 1.0000000000000002)], [U(1, "a", 1)]), new(true, true, true));
        Check(decimalBoundary.Kind == "undetermined");
        var sameSourceFall = W([R(1, 70), R(2, 55)], [U(1, "a", 1)]);
        Check(JointEstimator.Diagnose(sameSourceFall, T(1)).Kind == "undetermined");
        var current = old with
        {
            Readings = [.. old.Readings, P(3, 19), P(4, 33)],
            Usage = [.. old.Usage, U(3, "a", 2), U(3, "b", 1), U(4, "a", 1), U(4, "b", 3)]
        };
        var shifted = JointEstimator.Diagnose(current, T(2), new(true, true));
        Check(shifted.Kind == "scale_compatible");
        Equal(shifted.Alpha!.Value.Low, 2);
        return Task.CompletedTask;
    }

    internal static Task SimplexCases()
    {
        var r = LinearRow.Dense;
        LinearRow[] degenerate =
        [
            r([.5, -5.5, -2.5, 9], 0), r([.5, -1.5, -.5, 1], 0), r([1, 0, 0, 0], 1)
        ];
        Equal(Simplex.Maximize(degenerate, [10, -57, -9, -24]).Value, 1);
        var impossible = Simplex.Maximize([r([1], -1)], [1]);
        Check(impossible.Status == LpStatus.Infeasible && impossible.Proof.Multipliers.Single() == "1");
        var ray = Simplex.Maximize([r([-1], -1)], [1]);
        Check(ray.Status == LpStatus.Unbounded && ray.Proof.Ray.Length == 1 && ray.Proof.Origin.Length == 1);
        var near = new[] { r([1, 1], 1), r([-1, -1], -1), r([1, 1.000000000001], 1.0000000000005),
            r([-1, -1.000000000001], -1.0000000000005) };
        Equal(Simplex.Maximize(near, [1, 0]).Value, .5);
        near[3] = r([-1, -1.000000000001], -1.0000000000015);
        Check(Simplex.Maximize(near, [1, 0]).Status == LpStatus.Infeasible);
        return Task.CompletedTask;
    }

    internal static Task Compression()
    {
        var w = W([R(0, 0), R(1, 2), R(1, 2), R(2, 2), R(3, 4), R(4, 6), R(5, 9) with { Earliest = T(4) }],
            [U(1, "a", 1), new(T(1), "b", .5, 2), new(T(1), "b", .25, 1), U(3, "a", 2),
             U(4, "b", 1), new(T(5), "a", 1, 4)]);
        foreach (var test in new[] { w, w with { Gaps = [T(3), T(5)] }, w with { Opening = null },
                     w with { GapEvidence = [new(T(3), "audit", .2, .4)] } })
        {
            var fit = JointEstimator.Solve(test);
            var full = JointEstimator.Compute([test], null, false);
            Check(fit.IsFeasible && full.IsFeasible && fit.CardStatus == full.CardStatus);
            Check(fit.VariableCount < full.VariableCount && fit.ConstraintCount < full.ConstraintCount);
            foreach (var (name, model) in fit.Models)
            {
                var other = full.Models[name];
                Check(model.Coefficient == other.Coefficient && model.Ratio == other.Ratio &&
                    model.TokensPerPoint == other.TokensPerPoint);
            }
            var mix = new Dictionary<string, double> { ["a"] = 3, ["b"] = 2 };
            Check(fit.Combination(mix) == full.Combination(mix));
            Check(fit.CardProject(mix).Interval == full.CardProject(mix).Interval);
            var joint = JointEstimator.Solve([test, test]);
            var raw = JointEstimator.Compute([test, test], null, false);
            Check(joint.IsFeasible && joint.ScaleBounds.SequenceEqual(raw.ScaleBounds));
            Check(joint.Project(mix, true, 100).Interval == raw.Project(mix, true, 100).Interval);
            Check(joint.DirectionBounds.All(p => raw.DirectionBounds[p.Key] == p.Value));
        }
        return Task.CompletedTask;
    }

    internal static Task Scale()
    {
        var names = new[] { "a", "b", "c" };
        var w = W(Enumerable.Range(1, 264000).Select(i => R(i, i / 2700) with { Earliest = T(0) }).ToArray(),
            Enumerable.Range(1, 227000).Select(i => new JointUsage(T(i), names[i % 3], .01, .03)).ToArray())
            with { Gaps = Enumerable.Range(1, 784).Select(i => T(i * 300)).ToArray() };
        var timer = Stopwatch.StartNew();
        var fit = JointEstimator.Solve(w);
        var elapsed = timer.Elapsed.TotalMilliseconds;
        Check(fit.IsFeasible && fit.ReadingCount == 264000 && fit.VariableCount < 10);
        var mix = new Dictionary<string, double> { ["a"] = 3, ["b"] = 2 };
        Check(fit.Project(mix).PointStatus == "bound_only");
        var times = new double[30];
        for (var i = 0; i < times.Length; i++)
        {
            mix["a"] = i + 1;
            timer.Restart();
            Check(fit.Project(mix).PointStatus == "bound_only");
            times[i] = timer.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        Console.WriteLine($"joint fixture: readings={fit.ReadingCount} responses={w.Usage.Count} gaps={w.Gaps.Count} " +
            $"rows={fit.ConstraintCount} variables={fit.VariableCount} solveMs={elapsed:F3} " +
            $"projectionMsP50={times[14]:F4} projectionMsP95={times[28]:F4}");
        // Keep every increasing lower face in a second run. This distinguishes
        // real compression from the first unbounded gap absorbing all rises.
        var noGap = w with { Gaps = [] };
        timer.Restart();
        var lower = JointEstimator.Solve(noGap);
        var lowerTime = timer.Elapsed.TotalMilliseconds;
        Check(lower.IsFeasible && lower.ConstraintCount >= 97 && lower.VariableCount == 4);
        mix["c"] = 1;
        Check(lower.Project(mix).Interval is { Low: > 0, High: double.PositiveInfinity });
        Console.WriteLine($"joint waterline: rows={lower.ConstraintCount} variables={lower.VariableCount} solveMs={lowerTime:F3}");
        return Task.CompletedTask;
    }
}
