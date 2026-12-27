namespace TokenScope.Core.Analytics.Joint;

// A lower observation sees every possibly settled response. An upper one
// sees only guaranteed settlements. Arrival order and displayed magnitude
// are never used to discard a reading.
internal sealed class WindowData
{
    private readonly JointWindow _window;
    private readonly JointGap[] _gaps;
    internal JointUsage[] Usage { get; }
    internal JointReading[] Readings { get; }
    internal string Reference => _window.Reference;
    internal bool HasJump { get; }
    internal int RawCount => Readings.Length;

    private readonly record struct Edge(long Time, Q Level, int Offset, JointReading Reading);
    private readonly record struct Bucket(int Model, int Lower, int Upper);
    private sealed class Amount
    {
        internal Q Min;
        internal Q? Max = 0;
        internal string? Source;
    }

    internal WindowData(JointWindow w)
    {
        if (w.MaxLag != TimeSpan.Zero || !double.IsFinite(w.PointSize) || w.PointSize <= 0)
            throw new ArgumentException("Use evidenced time brackets and a positive step.", nameof(w));
        ArgumentException.ThrowIfNullOrWhiteSpace(w.Reference);
        _window = w;
        bool Active(DateTimeOffset at) => w.ResetAt is not { } start || at >= start;
        Usage = w.Usage.Where(u => Active(u.At)).OrderBy(u => u.At).ToArray();
        _gaps = w.Gaps.Select(t => new JointGap(t, "gap")).Concat(w.GapEvidence ?? [])
            .Where(g => Active(g.At)).ToArray();
        Readings = w.Readings.Where(r => Active(r.Latest ?? r.At))
            .OrderBy(r => r.Latest ?? r.At).ToArray();
        var first = new Dictionary<(string, string, double), double>();
        foreach (var r in Readings)
        {
            var step = r.Step ?? w.PointSize;
            if (step <= 0 || !double.IsFinite(step) || (r.Earliest ?? r.At) > (r.Latest ?? r.At) ||
                r.PreciseLow.HasValue != r.PreciseHigh.HasValue || r.PreciseLow > r.PreciseHigh ||
                r.Rounding is not ("unknown" or "floor" or "ceil" or "round") ||
                r.Censor is not ("auto" or "none" or "lower" or "upper"))
                throw new ArgumentException("Invalid reading bracket, quantizer or censoring.", nameof(w));
            var key = (r.Family ?? r.Source, r.PreciseLow.HasValue ? "absolute" : r.Rounding, step);
            var low = r.PreciseLow ?? r.Percent * step;
            if (!first.TryGetValue(key, out var previous))
                previous = w.Opening is { Low: 0, High: 0 } ? 0 : double.PositiveInfinity;
            HasJump |= low > previous;
            first[key] = Math.Min(previous, r.PreciseHigh ?? low);
        }
    }

    internal Region Build(string[] names, string segment, bool compress = true) =>
        Build(names, segment, out _, compress);

    internal Region Build(string[] names, string segment, out int? openingColumn, bool compress = true)
    {
        openingColumn = null;
        var index = names.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i);
        var offsets = new Dictionary<(string Family, double Step), int>();
        var lower = new List<Edge>();
        var upper = new List<Edge>();
        var size = names.Length;
        foreach (var r in Readings)
        {
            var step = r.Step ?? _window.PointSize;
            var offset = -1;
            Q lo, hi;
            if (r.PreciseLow is double low && r.PreciseHigh is double high)
            {
                lo = Q.From(low);
                hi = Q.From(high);
            }
            else
            {
                var q = Q.From(step);
                var value = r.Percent * q;
                if (r.Censor == "auto" && value > 100) value = 100;
                if (r.Rounding == "unknown")
                {
                    var key = (r.Family ?? r.Source, step);
                    if (!offsets.TryGetValue(key, out offset)) offsets[key] = offset = size++;
                }
                lo = r.Rounding switch { "round" => value - q / 2, "ceil" => value - q, _ => value };
                hi = lo + q;
            }
            var clipped = r.Censor == "auto" && !r.PreciseLow.HasValue && r.Percent * step >= 100;
            if (r.Censor != "upper") lower.Add(new((r.Latest ?? r.At).UtcTicks, lo, offset, r));
            if (r.Censor != "lower" && !clipped) upper.Add(new((r.Earliest ?? r.At).UtcTicks, hi, offset, r));
        }
        lower = Frontier(lower, true, compress);
        upper = Frontier(upper, false, compress);
        var groups = new Dictionary<Bucket, Amount>();
        var original = new List<(Bucket Key, Amount Value)>();
        void Include(int model, long start, long end, double min, double max, string? source)
        {
            if (start > end || !double.IsFinite(min) || min < 0 || !(max >= min))
                throw new ArgumentException("Invalid event time or value bracket.");
            var key = new Bucket(model, First(lower, start), First(upper, end));
            if (compress && key.Lower == lower.Count && key.Upper == upper.Count) return;
            Amount value;
            if (!compress)
            {
                value = new();
                original.Add((key, value));
            }
            else if (!groups.TryGetValue(key, out value!)) groups.Add(key, value = new());
            value.Min += Q.From(min);
            if (double.IsPositiveInfinity(max)) value.Max = null;
            else value.Max += Q.From(max);
            value.Source = source;
        }
        foreach (var u in Usage)
        {
            if (u.Tokens < 0 || string.IsNullOrWhiteSpace(u.Model)) throw new ArgumentException("Invalid usage.");
            Include(index[u.Model], (u.Earliest ?? u.At).UtcTicks, (u.Latest ?? u.At).UtcTicks,
                u.Low, u.High, null);
        }
        foreach (var gap in _gaps)
            Include(-1, (gap.Earliest ?? gap.At).UtcTicks, (gap.Latest ?? gap.At).UtcTicks,
                gap.Low, gap.High, gap.Source);
        var opening = _window.Opening ?? new JointInterval(0, double.PositiveInfinity);
        Include(-1, long.MinValue, long.MinValue, opening.Low, opening.High, "opening");

        var loTerms = new Dictionary<int, Q>?[lower.Count];
        var hiTerms = new Dictionary<int, Q>?[upper.Count];
        var zModels = new Dictionary<int, int>();
        var rows = new List<LinearRow>();
        foreach (var (key, offset) in offsets)
            rows.Add(new(new() { [offset] = 1 }, Q.From(key.Step)));
        var lowerLimit = lower.Count;
        // Group iff the model and incidence in BOTH clocks match. Minkowski
        // sums of intervals are intervals; a grouped z can always be split.
        var entries = compress ? groups.Select(p => (p.Key, p.Value)) : original;
        foreach (var (key, value) in entries)
        {
            var j = key.Model;
            if (value.Max is { } max && max.CompareTo(value.Min) == 0)
            {
                Add(loTerms, key.Lower, j, max);
                Add(hiTerms, key.Upper, j, value.Min);
            }
            else if (compress && key.Upper == upper.Count)
            {
                // z occurs only with a favourable sign. If no later upper
                // sees this unbounded gap, every subsequent lower is free.
                if (value.Max is { } largest) Add(loTerms, key.Lower, j, largest);
                else lowerLimit = Math.Min(lowerLimit, key.Lower);
            }
            else if (compress && key.Lower == lower.Count)
                Add(hiTerms, key.Upper, j, value.Min);
            else
            {
                var z = size++;
                if (j >= 0) zModels.Add(z, j);
                else if (value.Source == "opening") openingColumn = z;
                Add(loTerms, key.Lower, z, 1);
                Add(hiTerms, key.Upper, z, 1);
                if (value.Min.Sign > 0) Limit(-1, value.Min);
                if (value.Max is { } ceiling) Limit(1, ceiling);

                void Limit(int sign, Q amount)
                {
                    var a = new Dictionary<int, Q> { [z] = sign };
                    if (j >= 0) LinearRow.Add(a, j, -sign * amount);
                    rows.Add(new(a, j < 0 ? sign * amount : 0, new(segment, value.Source ?? "usage",
                        null, j < 0 ? [] : [names[j]])));
                }
            }
        }
        Sweep(lower, loTerms, lowerLimit, -1);
        Sweep(upper, hiTerms, upper.Count, 1);
        var region = new Region(size);
        region.Rows.AddRange(rows);
        return region;

        static void Add(Dictionary<int, Q>?[] array, int at, int column, Q amount)
        {
            if (at < array.Length && amount.Sign != 0)
                LinearRow.Add(array[at] ??= [], column, amount);
        }

        void Sweep(List<Edge> edges, Dictionary<int, Q>?[] changes, int count, int sign)
        {
            var sum = new Dictionary<int, Q>();
            Q constant = 0;
            for (var i = 0; i < count; i++)
            {
                if (changes[i] is { } additions)
                    foreach (var (col, change) in additions)
                        if (col < 0) constant += change;
                        else LinearRow.Add(sum, col, sign * change);
                var e = edges[i];
                var a = new Dictionary<int, Q>(sum);
                if (e.Offset >= 0) a[e.Offset] = sign;
                var affected = sum.Keys.Select(j => zModels.GetValueOrDefault(j, j))
                    .Where(j => j < names.Length).Distinct().Order().Select(j => names[j]).ToArray();
                rows.Add(new(a, sign * (e.Level - constant),
                    new(segment, sign < 0 ? "lower" : "upper", e.Reading, affected)));
            }
        }
    }

    // For the same offset, an earlier possible-set lower at a greater level
    // dominates a later one, and a later guaranteed-set upper at a smaller
    // level dominates an earlier one. No cross-clock ordering is assumed.
    private static List<Edge> Frontier(List<Edge> rows, bool lower, bool compress)
    {
        if (!compress) return rows.OrderBy(e => e.Time).ToList();
        var result = new List<Edge>();
        var levels = new Dictionary<int, Q>();
        var sorted = lower ? rows.OrderBy(e => e.Time).ThenByDescending(e => e.Level)
            : rows.OrderByDescending(e => e.Time).ThenBy(e => e.Level);
        foreach (var e in sorted)
        {
            if (levels.TryGetValue(e.Offset, out var prior) && (lower ? prior >= e.Level : prior <= e.Level))
                continue;
            levels[e.Offset] = e.Level;
            result.Add(e);
        }
        if (!lower) result.Reverse();
        return result;
    }

    private static int First(List<Edge> edges, long time)
    {
        int low = 0, high = edges.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (edges[middle].Time >= time) high = middle;
            else low = middle + 1;
        }
        return low;
    }
}
