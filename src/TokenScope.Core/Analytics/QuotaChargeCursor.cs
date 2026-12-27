using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

// A crossing retains a bounded view of the cursor's unassigned occurrences.
// The list grows only once per occurrence. A multi-jump target takes one
// contiguous view, not a copy of every pending row at each crossing.
internal readonly record struct ChargeBoundary(DateTimeOffset? CertainBefore, DateTimeOffset? PossibleThrough,
    IReadOnlyList<PricedCall>? Open, int OpenCount, DateTimeOffset? LatestOpen)
{
    public bool HasOverlap => LatestOpen is { } until && !(until <= CertainBefore);

    public IEnumerable<PricedCall> PendingThrough(ChargeBoundary end)
    {
        for (var i = 0; i < end.OpenCount; i++)
        {
            var debit = end.Open![i];
            if (!(QuotaChargeCursor.Latest(debit.Call) <= CertainBefore)) yield return debit;
        }
    }

    public bool Excludes(ForecastCall call, ChargeBoundary end) =>
        !(QuotaChargeCursor.Earliest(call) > call.ChargeLatest) &&
        (QuotaChargeCursor.Latest(call) <= CertainBefore || QuotaChargeCursor.Earliest(call) > end.PossibleThrough);
}

/// <summary>
/// Walk the first-crossing boundaries once. The occurrence ledger stays in its
/// original order, including the price and availability attached to each call.
/// </summary>
internal sealed class QuotaChargeCursor
{
    private readonly List<PricedCall> _ordered;
    private readonly List<PricedCall> _open = [];
    private int _next;
    private DateTimeOffset? _overlapThrough;
    private DateTimeOffset? _certainThrough;
    public ChargeBoundary Boundary { get; private set; }
    public bool BySettlement { get; }

    public QuotaChargeCursor(QuotaRuler window)
    {
        static bool Timed(PricedCall c) => c.Call.ChargeEarliest.HasValue || c.Call.ChargeLatest.HasValue;
        BySettlement = window.Calls.Exists(Timed) || Array.Exists(window.OpeningDebits, Timed);
        // No settlement evidence anywhere: preserve the whole-window card
        // scenario. Never synthesize settlement clocks from it or count a
        // previous segment's occurrences as new activity.
        _ordered = BySettlement ? window.OpeningDebits.Concat(window.Calls)
            .OrderBy(c => Earliest(c.Call).UtcTicks).ToList() : window.Calls;
    }

    internal static DateTimeOffset Earliest(ForecastCall c) => c.ChargeEarliest ?? c.At;

    internal static DateTimeOffset Latest(ForecastCall c) =>
        (c.ChargeEarliest ?? c.At) > c.ChargeLatest ? DateTimeOffset.MaxValue : c.ChargeLatest ?? DateTimeOffset.MaxValue;

    public IReadOnlyList<PricedCall> Through(ForecastReading row, out bool overlap)
    {
        var start = _next;
        overlap = false;
        if (!BySettlement)
        {
            while (_next < _ordered.Count && _ordered[_next].Call.At <= row.At) _next++;
            return _ordered.GetRange(start, _next - start);
        }

        // A debit belongs to (A,B] only if it could not have been paid at
        // A and was certainly paid by B. Consume it at its FIRST possible
        // crossing. If several crossings are possible, do not assign it to
        // any of them: all touched intervals stay out of the point estimate,
        // while the complete bracket remains in the joint meter exactly once.
        var possible = row.ClockAmbiguous ? row.At : QuotaEvidenceClock.Last(row);
        var certain = row.ClockAmbiguous ? null : QuotaEvidenceClock.First(row);
        var assigned = new List<PricedCall>();
        while (_next < _ordered.Count && Earliest(_ordered[_next].Call) <= possible)
        {
            var priced = _ordered[_next++];
            var call = priced.Call;
            var end = Latest(call);
            if (end <= certain)
            {
                assigned.Add(priced);
                continue;
            }
            _open.Add(priced);
            if (!_overlapThrough.HasValue || end > _overlapThrough) _overlapThrough = end;
        }
        Boundary = new(_certainThrough, possible, _open, _open.Count, _overlapThrough);
        overlap = Boundary.HasOverlap;
        if (certain is { } bound && (_certainThrough is null || bound > _certainThrough)) _certainThrough = bound;
        return assigned;
    }

    public double Unclosed()
    {
        double units = 0;
        for (var i = _next; i < _ordered.Count; i++) units += _ordered[i].Included ?? 0;
        return units;
    }
}
