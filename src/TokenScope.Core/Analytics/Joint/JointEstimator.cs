namespace TokenScope.Core.Analytics.Joint;

public static partial class JointEstimator
{
    public static JointFit Solve(JointWindow window) => Solve([window]);

    public static JointFit Solve(IReadOnlyList<JointWindow> windows,
        IReadOnlyDictionary<string, double>? normalization = null) => Compute(windows, normalization, true);

    internal static JointFit Compute(IReadOnlyList<JointWindow> windows,
        IReadOnlyDictionary<string, double>? normalization, bool compress)
    {
        if (windows.Count == 0) throw new ArgumentException("Expected at least one window.", nameof(windows));
        var data = windows.Select(w => new WindowData(w)).ToArray();
        var current = data[^1];
        if (data.Any(d => d.Reference != current.Reference))
            throw new ArgumentException("A regime needs a consistent reporting reference.", nameof(windows));
        var names = Names(data, normalization);
        var n = names.Length;
        var reference = Array.IndexOf(names, current.Reference);
        var parts = data.Select((w, i) => w.Build(names, $"w{i}", compress)).ToArray();
        var direction = new Dictionary<string, JointInterval>(StringComparer.Ordinal);
        var scales = new List<JointInterval>();
        var region = parts[0];
        if (parts.Length > 1)
        {
            var (system, t) = Common(parts, names, normalization);
            var check = system.Check();
            if (check.Status != LpStatus.Optimal) return Failure(system, check);
            for (var i = 0; i < n; i++)
                if (system.Range(system.Unit(i)) is { } projected) direction[names[i]] = projected.Bounds;
            foreach (var col in t)
                if (system.Range(system.Unit(col)) is { } scale) scales.Add(scale.Bounds);
            // Divide the whole system by the current t. The first n columns
            // are now the current beta, still coupled to every earlier window.
            region = system.Fractional(t[^1]);
        }
        var feasibility = region.Check();
        if (feasibility.Status != LpStatus.Optimal) return Failure(region, feasibility);
        var card = region.Copy();
        for (var j = 0; j < n; j++)
            if (j != reference) card.Equal(new() { [j] = 1, [reference] = -1 }, 0);
        var cardStatus = card.Check().Status switch
        {
            LpStatus.Optimal => "compatible", LpStatus.Infeasible => "incompatible", _ => "unresolved"
        };

        var coefficients = new Projection[n];
        for (var i = 0; i < n; i++)
        {
            if (region.Range(region.Unit(i)) is not { } range) return Failure(region, Certificate.Unresolved);
            coefficients[i] = range;
        }
        var denominator = coefficients[reference];
        var referenceStatus = denominator.Low.Sign > 0 ? "positive" :
            denominator.High is { Sign: 0 } ? "zero" : "possibly_zero";
        var bounds = new Dictionary<string, JointInterval>(StringComparer.Ordinal);
        if (referenceStatus != "zero")
        {
            var ratios = region.Fractional(reference);
            if (ratios.Check().Status == LpStatus.Optimal)
                for (var i = 0; i < n; i++)
                {
                    if (i == reference) bounds[names[i]] = new(1, 1);
                    else if (ratios.Range(ratios.Unit(i)) is { } range) bounds[names[i]] = range.Bounds;
                }
        }
        var models = new Dictionary<string, JointModel>(StringComparer.Ordinal);
        var changes = CompositionChanges(current, names);
        var events = current.Usage.ToLookup(u => u.Model);
        for (var i = 0; i < n; i++)
        {
            var name = names[i];
            var c = coefficients[i];
            models[name] = new(JointTarget.Create(c, [name]), JointTarget.Create(c, [name], true),
                bounds.TryGetValue(name, out var band) ? band : null, TokenProjection(c, name, events[name]),
                changes[i], region.Rows.Count(r => r.Source?.Reading is not null && r.Source.Models.Contains(name)));
        }
        return new(region, names, cardStatus == "compatible" ? card : null)
        {
            Status = "optimal", HasJump = current.HasJump, CardStatus = cardStatus, Models = models,
            ReferenceStatus = referenceStatus, RatioBounds = bounds, DirectionBounds = direction,
            ScaleBounds = scales, Proof = feasibility.Proof, ReadingCount = data.Sum(w => w.RawCount)
        };

        JointFit Failure(Region failed, LpResult result) => new(failed, names)
        {
            Status = result.Proof.Status, Proof = result.Proof, HasJump = current.HasJump,
            ReadingCount = data.Sum(w => w.RawCount),
            Conflict = result.Status == LpStatus.Infeasible ? failed.Conflict(result.Proof) : []
        };
    }

    private static string[] Names(IEnumerable<WindowData> data, IReadOnlyDictionary<string, double>? normalization) =>
        data.SelectMany(w => w.Usage.Select(u => u.Model).Append(w.Reference)).Concat(normalization?.Keys ?? [])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // M_w r + N_w u_w <= b_w t_w, h'r = 1. Each window has independent
    // nuisance coordinates. No products of marginal intervals appear here.
    private static (Region System, int[] T) Common(Region[] parts, string[] names,
        IReadOnlyDictionary<string, double>? normalization)
    {
        var n = names.Length;
        var joint = new Region(n + parts.Sum(p => p.Size - n + 1));
        var h = new Dictionary<int, Q>();
        for (var i = 0; i < n; i++)
        {
            var value = normalization is null ? 1 : normalization.GetValueOrDefault(names[i]);
            if (!(value > 0) || !double.IsFinite(value))
                throw new ArgumentException("Normalization requires a finite positive value for every column.");
            h.Add(i, Q.From(value));
        }
        joint.Equal(h, 1);
        var offset = n;
        foreach (var part in parts)
        {
            var t = offset + part.Size - n;
            joint.Positive.Add(t);
            foreach (var row in part.Rows)
            {
                var a = row.Terms.ToDictionary(p => p.Key < n ? p.Key : p.Key + offset - n, p => p.Value);
                if (row.B.Sign != 0) a[t] = -row.B;
                joint.Rows.Add(new(a, 0, row.Source));
            }
            offset = t + 1;
        }
        return (joint, joint.Positive.ToArray());
    }

    // For uncertain token prices, propagate an outer price envelope. For
    // fixed profiles use Project(perMillion, true, 1e6) for the joint bound.
    private static JointTarget? TokenProjection(Projection beta, string name, IEnumerable<JointUsage> events)
    {
        Q tokens = 0, low = 0;
        Q? high = 0;
        foreach (var u in events)
        {
            if (u.Tokens == 0) return null;
            tokens += Q.From(u.Tokens);
            low += Q.From(u.Low);
            if (double.IsPositiveInfinity(u.High)) high = null;
            else high += Q.From(u.High);
        }
        if (tokens.Sign == 0) return null;
        return JointTarget.Create(new(beta.Low * low / tokens, beta.High * high / tokens), [name], true);
    }

    // A conservative measure of mix movement: the distance between the most
    // separated share intervals. Varying the price of one ambiguous event
    // inside its own band cannot manufacture an observed composition change.
    private static double[] CompositionChanges(WindowData data, string[] names)
    {
        var ids = names.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => p.i);
        var minUpper = Enumerable.Repeat(1d, names.Length).ToArray();
        var maxLower = new double[names.Length];
        var lo = new double[names.Length];
        var hi = new double[names.Length];
        var pos = 0;
        foreach (var r in data.Readings)
        {
            if (pos >= data.Usage.Length || data.Usage[pos].At > r.At) continue;
            Array.Clear(lo);
            Array.Clear(hi);
            while (pos < data.Usage.Length && data.Usage[pos].At <= r.At)
            {
                var u = data.Usage[pos++];
                var i = ids[u.Model];
                lo[i] += u.Low;
                hi[i] += u.High;
            }
            if (hi.All(v => v == 0)) continue;
            for (var i = 0; i < names.Length; i++)
            {
                double otherMin = 0, otherMax = 0;
                for (var j = 0; j < names.Length; j++)
                    if (i != j) { otherMin += lo[j]; otherMax += hi[j]; }
                var lower = otherMax == 0 ? 1 : lo[i] / (lo[i] + otherMax);
                var upper = hi[i] == 0 ? 0 : otherMin == 0 ? 1 : 1 / (1 + otherMin / hi[i]);
                maxLower[i] = Math.Max(maxLower[i], lower);
                minUpper[i] = Math.Min(minUpper[i], upper);
            }
        }
        return maxLower.Zip(minUpper, (loShare, hiShare) => Math.Max(0, loShare - hiShare)).ToArray();
    }
}
