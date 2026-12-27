namespace TokenScope.Core.Analytics;

/// <summary>
/// Activity is ordered by occurrence, across resets in one account and limit.
/// A forecast can use only calls and saturation evidence known at issuance.
/// </summary>
internal sealed class QuotaWallActivity
{
    internal readonly record struct Amount(long Tokens, double? Units, bool UnknownTier)
    {
        public Amount Add(PricedCall c) => new(checked(Tokens + c.Call.Tokens),
            Units + c.Included, UnknownTier || c.Call.Tier == "unknown");
    }

    internal readonly record struct Slice(Amount All, Amount Plan);

    private readonly record struct Cap(DateTimeOffset At, DateTimeOffset Seen, DateTimeOffset Reset,
        DateTimeOffset? EarlierEnd, DateTimeOffset? EndSeen);

    private readonly PricedCall[] _calls;
    private readonly DateTimeOffset _now;
    private readonly List<Cap> _caps = [];
    private readonly Slice _hour;

    public QuotaWallActivity(PricedCall[] calls, IReadOnlyList<QuotaRuler> windows, DateTimeOffset now)
    {
        _calls = calls;
        _now = now;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w.High != 100) continue;
            var next = i + 1 < windows.Count && windows[i + 1].Start < w.Reset ? windows[i + 1] : null;
            var endSeen = next is null ? (DateTimeOffset?)null :
                next.ConfirmedAt ?? QuotaEvidenceClock.Seen(next.First);
            // A later plateau sample can have arrived before the first
            // sample. Keep it only if it adds a new historical cutoff.
            var earliest = DateTimeOffset.MaxValue;
            foreach (var row in w.Readings)
            {
                if (row.Used != 100) continue;
                var seen = QuotaEvidenceClock.Seen(row);
                if (seen >= earliest) continue;
                _caps.Add(new(row.At, seen, w.Reset, next?.Start, endSeen));
                earliest = seen;
                if (seen == row.At) break;
            }
        }
        _hour = Measure(now, 1, now);
    }

    public bool HasCaps => _caps.Count != 0;
    public bool InPlan(PricedCall c) => InPlan(c.Call.At, _now);

    private bool InPlan(DateTimeOffset at, DateTimeOffset asOf)
    {
        // The cap-crossing call is included. A call at reset is already
        // in the next plan, even when the first new reading arrives later.
        foreach (var cap in _caps)
            if (at > cap.At && at < cap.Reset && cap.Seen <= asOf &&
                !(cap.EndSeen <= asOf && at >= cap.EarlierEnd)) return false;
        return true;
    }

    public Slice HourAt(DateTimeOffset issued) =>
        issued == _now ? _hour : Measure(issued, 1, issued);

    // The displayed last active hour is reconstructed as of now, unlike
    // an old forecast which must not see later backfill.
    public Slice AsOfNow(DateTimeOffset until, int hours) =>
        until == _now && hours == 1 ? _hour : Measure(until, hours, _now);

    private Slice Measure(DateTimeOffset until, int hours, DateTimeOffset asOf)
    {
        var start = until.AddHours(-hours);
        int lo = 0, hi = _calls.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (_calls[mid].Call.At <= start) lo = mid + 1;
            else hi = mid;
        }
        var all = new Amount(0, 0, false);
        var plan = all;
        for (var i = lo; i < _calls.Length; i++)
        {
            var c = _calls[i];
            if (c.Call.At > until) break;
            if (c.Call.AvailableAt > asOf) continue;
            all = all.Add(c);
            if (InPlan(c.Call.At, asOf)) plan = plan.Add(c);
        }
        return new(all, plan);
    }
}
