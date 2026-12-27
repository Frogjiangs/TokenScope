using TokenScope.Core.Analytics;

namespace TokenScope.Core.Domain;

// An observed percentage rate is not a token-cost scenario. Keep the
// actual endpoints, counts and slope together when slicing a quota window.
internal readonly record struct ObservedQuotaSlice(DateTimeOffset? First, DateTimeOffset? Last,
    int Count, int Increases, double? PointsPerHour)
{
    public double CoverageMinutes => (Last - First)?.TotalMinutes ?? 0;

    public static ObservedQuotaSlice Read(QuotaRuler window, DateTimeOffset now, int minutes)
    {
        var from = now.AddMinutes(-minutes);
        ForecastReading? start = null, previous = null;
        int count = 0, increases = 0;
        bool firstConflict = false, lastConflict = false;
        foreach (var row in window.Readings)
        {
            if (row.At < from || row.At > now || row.Fetched > now) continue;
            start ??= row;
            if (previous is not null && row.At == previous.At)
            {
                lastConflict |= row.Used != previous.Used;
                if (row.At == start.At) firstConflict = lastConflict;
            }
            else
            {
                lastConflict = false;
                if (previous is not null && row.Used > previous.Used) increases++;
            }
            previous = row;
            count++;
        }
        // Keep every reading. A slope needs one value at each end, not a sort-order winner.
        double? rate = !firstConflict && !lastConflict && start is not null && previous is not null && previous.At > start.At
            ? (previous.Used - start.Used) / (previous.At - start.At).TotalHours : null;
        return new(start?.At, previous?.At, count, increases, rate);
    }
}

// Small, internal crosswalk for existing API fields. Do not cache the raw ledger.
internal sealed record QuotaWindowEvidence
{
    public ForecastReading? Last { get; init; }
    public CapacityReading? Reading { get; init; }
    public ObservedQuotaSlice Recent { get; init; }
    public ObservedQuotaSlice Intermittent { get; init; }
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? FirstAt { get; init; }
    public DateTimeOffset? HighAt { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Readings { get; init; }
    public int Levels { get; init; }
    public int Increases { get; init; }
    public int Segments { get; init; }
    public int FastSegments { get; init; }
    public double Points { get; init; }
    public Estimate? Level { get; init; }
    public Coverage RangeCoverage { get; init; } = new(0, 0);
    public int Runs { get; init; }
    public TokenUsage Aligned { get; init; } = TokenUsage.Empty;
    public long CycleTokens { get; init; }
    public double? High { get; init; }
    public decimal? Credits { get; init; }
    public decimal? ApiUsd { get; init; }
    public decimal[] Historical { get; init; } = [];
    public Dictionary<string, int> ModelCounts { get; init; } = [];

    public static QuotaWindowEvidence Build(IReadOnlyList<QuotaRuler> windows, QuotaRuler? current,
        QuotaRuler? anchor, DateTimeOffset? cut, DateTimeOffset now)
    {
        if (current is null) return new();
        var target = anchor ?? current;
        cut = target.PairedStart(now, cut);
        // A direct mixed-token observation needs no price. It is not used
        // as a price or a calibration source for any individual model.
        var spans = target.Jumps.Where(j => !(j.From < cut) && (j.Reason is null ||
            anchor?.Sum.Points is null or 0 && j.Reason is "unpriced_model" or "unknown_tier")).ToArray();
        var aligned = spans.SelectMany(j => j.Debits).ToArray();
        var highAt = current.Jumps.LastOrDefault()?.To ?? current.First.At;
        var points = spans.Sum(j => j.Points);
        var priced = points > 0 && spans.All(j => j.Reason is null);
        decimal? Price(Func<PricedCall, double?> select) =>
            priced && aligned.All(x => select(x) is not null)
                ? (decimal)(aligned.Sum(x => select(x)!.Value) * 100 / points) : null;
        var modelCounts = new Dictionary<string, int>();
        var fastSegments = 0;
        foreach (var span in spans)
        {
            var group = span.Debits;
            foreach (var model in group.Select(c => c.Call.Model).Distinct())
                modelCounts[model] = modelCounts.GetValueOrDefault(model) + 1;
            if (group.Any(c => c.Call.Tier == "fast")) fastSegments++;
        }
        return new()
        {
            Last = current.Last, Start = current.Start, High = current.High,
            Recent = ObservedQuotaSlice.Read(current, now, 60),
            Intermittent = ObservedQuotaSlice.Read(current, now, 12 * 60),
            HighAt = highAt, FirstAt = current.First.At, Readings = current.Readings.Length,
            Levels = current.Readings.Select(r => r.Used).Distinct().Count(),
            Increases = current.Jumps.Count,
            CycleTokens = current.Calls.Where(c => c.Call.At <= highAt).Sum(c => c.Call.Tokens),
            From = spans.FirstOrDefault()?.From, To = spans.LastOrDefault()?.To,
            Points = points, Segments = spans.Length, FastSegments = fastSegments, ModelCounts = modelCounts,
            Runs = spans.Length == 0 ? 0 : 1 + spans.Zip(spans.Skip(1),
                (a, b) => a.To != b.From).Count(gap => gap),
            Aligned = new(aligned.Sum(c => c.Call.Input), aligned.Sum(c => c.Call.Cached),
                aligned.Sum(c => c.Call.CacheWrite), aligned.Sum(c => c.Call.Output),
                aligned.Sum(c => c.Call.Reasoning), aligned.Sum(c => c.Call.Tokens)),
            Credits = Price(c => c.Included), ApiUsd = Price(c => c.Api),
            Historical = windows.SkipLast(1).Where(w => w.High > 0 && w.First.Used == 0)
                .Select(w => w.Calls.Where(c => c.Call.At <= (w.Jumps.LastOrDefault()?.To ?? w.First.At))
                    .Sum(c => c.Call.Tokens) * 100m / (decimal)w.High).Where(v => v > 0).ToArray()
        };
    }
}
