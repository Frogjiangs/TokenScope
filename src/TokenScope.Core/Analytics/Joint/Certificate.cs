namespace TokenScope.Core.Analytics.Joint;

/// <summary>Exact quotients in original LP coordinates. BoundMultipliers multiply -I.</summary>
public sealed record JointProof(string Status, string[] Origin, string[] Ray, string[] Multipliers,
    string[] BoundMultipliers, string? ExactValue, double PrimalResidual, double DualResidual,
    double Gap, double ErrorBound)
{
    public IReadOnlyList<JointProofRow> Separation { get; internal init; } = [];
}

public sealed record JointProofRow(int Index, IReadOnlyDictionary<int, string> Coefficients, string Bound);

internal static class Certificate
{
    // Unit roundoff u=2^-53. Q.ToDouble retains 62 bits before the two
    // conversions and division. Budget four roundings for each operand and
    // gamma_(2n+1) for the dot product and subtraction. Only the floating
    // readback uses this budget; certificate acceptance is exact.
    private const double U = 1.1102230246251565e-16;
    private static double Budget(int n, double magnitude)
    {
        var k = (2d * n + 1) * U;
        var e = 4 * U / (1 - 4 * U);
        return Math.BitIncrement((k / (1 - k) + 2 * e + e * e) * magnitude + (2 * n + 1) * double.Epsilon);
    }

    internal static LpResult Verify(IReadOnlyList<LinearRow> rows, Q[] c, LpStatus status,
        Q[] x, Q[] ray, Q[] dual)
    {
        var feasible = status != LpStatus.Infeasible;
        var bounded = status != LpStatus.Unbounded;
        var slack = bounded ? new Q[c.Length] : [];
        var dualMagnitude = new double[c.Length];
        var dualRead = new double[c.Length];
        var xr = Array.ConvertAll(x, v => v.ToDouble());
        var dr = Array.ConvertAll(dual, v => v.ToDouble());
        var rr = Array.ConvertAll(ray, v => v.ToDouble());
        var ok = x.All(t => t.Sign >= 0) && dual.All(t => t.Sign >= 0) && ray.All(t => t.Sign >= 0);
        Q primalValue = 0, dualValue = 0, gain = 0;
        double error = 0, objectiveMagnitude = 0, primalResidual = 0, dualResidual = 0, gap = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            Q used = 0, change = 0;
            var magnitude = Math.Abs(row.B.ToDouble());
            double activity = 0, slope = 0, rayMagnitude = 0;
            foreach (var (j, v) in row.Terms)
            {
                var coefficient = v.ToDouble();
                if (feasible)
                {
                    var term = v * x[j];
                    used += term;
                    activity += coefficient * xr[j];
                    magnitude += Math.Abs(term.ToDouble());
                }
                if (!bounded)
                {
                    change += v * ray[j];
                    slope += coefficient * rr[j];
                    rayMagnitude += Math.Abs(coefficient * rr[j]);
                }
                else if (dual[i].Sign != 0)
                {
                    var term = v * dual[i];
                    slack[j] += term;
                    dualRead[j] += coefficient * dr[i];
                    dualMagnitude[j] += Math.Abs(term.ToDouble());
                }
            }
            if (bounded)
            {
                var term = row.B * dual[i];
                dualValue += term;
                if (feasible) gap += row.B.ToDouble() * dr[i];
                objectiveMagnitude += Math.Abs(term.ToDouble());
            }
            if (feasible && used > row.B || change.Sign > 0) ok = false;
            if (feasible)
            {
                primalResidual = Math.Max(primalResidual, Math.Max(activity - row.B.ToDouble(), slope));
                error = Math.Max(error, Budget(row.Terms.Count, Math.Max(magnitude, rayMagnitude)));
            }
        }
        for (var j = 0; j < c.Length; j++)
        {
            if (feasible)
            {
                var term = c[j] * x[j];
                primalValue += term;
                if (bounded) gap -= c[j].ToDouble() * xr[j];
                objectiveMagnitude += Math.Abs(term.ToDouble());
            }
            if (!bounded) gain += c[j] * ray[j];
            else
            {
                // lambda^T A - mu^T = c^T, mu >= 0. For Farkas c=0,
                // including every variable bound gives an exact zero row.
                slack[j] -= c[j];
                ok &= slack[j].Sign >= 0;
                var mu = slack[j].ToDouble();
                dualResidual = Math.Max(dualResidual, Math.Abs(dualRead[j] - c[j].ToDouble() - mu));
                error = Math.Max(error, Budget(rows.Count + 1, dualMagnitude[j] + Math.Abs(c[j].ToDouble()) + mu));
            }
        }
        error = Math.Max(error, Budget(c.Length + rows.Count, objectiveMagnitude));
        ok &= status switch
        {
            LpStatus.Optimal => primalValue.CompareTo(dualValue) == 0,
            LpStatus.Infeasible => dualValue.Sign < 0,
            LpStatus.Unbounded => gain.Sign > 0,
            _ => false
        };
        if (!ok || !double.IsFinite(error) || !(Math.Max(Math.Max(primalResidual, dualResidual), Math.Abs(gap)) <= error))
            return Unresolved;
        var value = !feasible ? dualValue : !bounded ? gain : primalValue;
        var proof = new JointProof(status.ToString().ToLowerInvariant(), Text(x), Text(ray), Text(dual), Text(slack),
            value.ToString(), primalResidual, dualResidual, Math.Abs(gap), error)
        {
            Separation = feasible ? [] : Enumerable.Range(0, rows.Count).Where(i => dual[i].Sign > 0)
                .Select(i => new JointProofRow(i, rows[i].Terms.ToDictionary(t => t.Key, t => t.Value.ToString()),
                    rows[i].B.ToString())).ToArray()
        };
        return new(status, value, proof);

        static string[] Text(Q[] a) => Array.ConvertAll(a, v => v.ToString());
    }

    internal static LpResult Unresolved => new(LpStatus.Unresolved, 0,
        new("unresolved", [], [], [], [], null, double.NaN, double.NaN, double.NaN, double.NaN));
}
