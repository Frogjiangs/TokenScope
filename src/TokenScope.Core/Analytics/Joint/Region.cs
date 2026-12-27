namespace TokenScope.Core.Analytics.Joint;

internal sealed record Projection(Q Low, Q? High, JointProof? Ray = null)
{
    internal JointInterval Bounds => new(Low.Outward(false), High?.Outward(true) ?? double.PositiveInfinity);
    internal bool PositiveFinite => Low.Sign > 0 && High.HasValue;
    internal Projection Inverse() => new(High is { Sign: > 0 } h ? 1 / h : 0,
        Low.Sign == 0 ? null : 1 / Low, Ray);
}

// Regions are constructed once before queries. A final feasible basis is a
// warm start for the next cost vector; only one query changes it at a time.
internal sealed class Region(int size)
{
    internal int Size { get; } = size;
    internal List<LinearRow> Rows { get; } = [];
    internal List<int> Positive { get; } = [];
    private Simplex? _solver;
    private readonly object _sync = new();

    internal void Add(int i, Q coefficient, Q bound, JointConstraint? source = null) =>
        Rows.Add(new(new() { [i] = coefficient }, bound, source));

    internal void Equal(Dictionary<int, Q> terms, Q value, JointConstraint? source = null)
    {
        Rows.Add(new(terms, value, source));
        Rows.Add(new(terms.ToDictionary(p => p.Key, p => -p.Value), -value, source));
    }

    internal Region Copy(int extra = 0)
    {
        var result = new Region(Size + extra);
        result.Rows.AddRange(Rows);
        result.Positive.AddRange(Positive);
        return result;
    }

    private LpResult Optimize(Q[] objective)
    {
        lock (_sync)
        {
            _solver ??= new Simplex(Rows, Size);
            return _solver.Maximize(objective);
        }
    }

    internal LpResult Check()
    {
        var closure = Optimize(new Q[Size]);
        if (closure.Status != LpStatus.Optimal || Positive.Count == 0) return closure;
        // max s, s <= t_w for all w. Only the auxiliary objective is capped;
        // the true scales are not capped. An exact zero maximum is a boundary
        // case, not a Farkas certificate for the closed observation system.
        var test = Copy(1);
        foreach (var col in Positive)
            test.Rows.Add(new(new() { [Size] = 1, [col] = -1 }, 0));
        test.Add(Size, 1, 1);
        var result = test.Optimize(test.Unit(Size));
        return result.Status == LpStatus.Optimal && result.Exact.Sign > 0 ? result : Certificate.Unresolved;
    }

    internal Q[] Unit(int i)
    {
        var a = new Q[Size];
        a[i] = 1;
        return a;
    }

    internal Projection? Range(Q[] objective)
    {
        var low = Optimize(Array.ConvertAll(objective, x => -x));
        if (low.Status != LpStatus.Optimal) return null;
        var high = Optimize(objective);
        return high.Status switch
        {
            LpStatus.Optimal => new(-low.Exact, high.Exact),
            LpStatus.Unbounded => new(-low.Exact, null, high.Proof),
            _ => null
        };
    }

    // Charnes-Cooper: y=x/x_k, s=1/x_k. Slot k stores s, y_k is
    // identically 1. A certified positive witness is required before use.
    internal Region Fractional(int k)
    {
        var result = new Region(Size);
        foreach (var row in Rows)
        {
            var terms = new Dictionary<int, Q>(row.Terms);
            terms.Remove(k, out var constant);
            if (row.B.Sign != 0) terms[k] = -row.B;
            result.Rows.Add(new(terms, -constant, row.Source));
        }
        result.Positive.AddRange(Positive.Where(i => i != k));
        result.Positive.Add(k);
        return result;
    }

    internal JointConstraint[] Conflict(JointProof proof) => Rows.Select((row, i) =>
        proof.Multipliers[i] == "0" ? null : row.Source ?? new JointConstraint("structure", "bound", null, []))
        .OfType<JointConstraint>().ToArray();
}
