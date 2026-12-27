using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>Event time orders the meter. Arrival time determines which prefix can be frozen.</summary>
internal sealed class QuotaScoreClock
{
    private readonly QuotaRuler _window;
    private readonly ForecastReading[] _lateReadings;
    private readonly ForecastCall[] _lateCalls;
    private readonly bool _sameMeterPrefix;
    private readonly DateTimeOffset? _firstTimedOccurrence;
    private readonly DateTimeOffset? _firstTimedArrival;
    private readonly Dictionary<DateTimeOffset, ForecastReading> _crossings = [];
    public QuotaCardCoverage Prices { get; }
    public WindowIndex Index { get; }
    public DateTimeOffset? Confirmed { get; }
    public bool HasDelays => _lateReadings.Length != 0 || _lateCalls.Length != 0;

    public static DateTimeOffset Ready(ForecastReading r) => QuotaEvidenceClock.Seen(r);

    public QuotaScoreClock(QuotaRuler window)
    {
        _window = window;
        Prices = new QuotaCardCoverage(window);
        Index = new WindowIndex(window);
        // Most rows have a unique event time. Only a tie needs an
        // equality check; a delayed copy cannot postpone the original.
        var rows = window.Readings;
        var delayed = new List<ForecastReading>();
        _sameMeterPrefix = true;
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            var ready = Ready(r);
            if (ready <= r.At) continue;
            var tied = (i > 0 && rows[i - 1].At == r.At) ||
                       (i + 1 < rows.Length && rows[i + 1].At == r.At);
            if (tied && At(r.At).Any(x => Ready(x) < ready &&
                x == (r with { Fetched = x.Fetched, AvailableAt = x.AvailableAt })))
            {
                _sameMeterPrefix = false;
                continue;
            }
            delayed.Add(r);
        }
        // Visibility and maturity take maxima, not an arrival traversal.
        // Only the event replay below consumes a sorted arrival stream.
        _lateReadings = delayed.ToArray();
        // An H2 carry-in is evidence for this segment, not another occurrence
        // in its activity ledger. Its arrival affects the meter, not the time
        // at which the high and the two low readings confirmed the boundary.
        var delayedCalls = new List<ForecastCall>();
        foreach (var priced in window.OpeningDebits.Concat(window.Calls))
        {
            var call = priced.Call;
            if (call.AvailableAt > call.At) delayedCalls.Add(call);
            if (!call.ChargeEarliest.HasValue && !call.ChargeLatest.HasValue) continue;
            var seen = QuotaEvidenceClock.Seen(call);
            if (_firstTimedOccurrence is null || call.At < _firstTimedOccurrence) _firstTimedOccurrence = call.At;
            if (_firstTimedArrival is null || seen < _firstTimedArrival) _firstTimedArrival = seen;
        }
        _lateCalls = delayedCalls.ToArray();
        Confirmed = window.ConfirmedAt;
        // A later copy of the same measurement does not change its label,
        // family or earliest known availability.
        foreach (var jump in window.Jumps)
        {
            var at = jump.To;
            var first = At(at).Where(r => Math.Floor(r.Used) == jump.Y && !r.ClockAmbiguous)
                .MinBy(Ready);
            if (first is not null) _crossings[at] = first;
        }
    }

    private IEnumerable<ForecastReading> At(DateTimeOffset time)
    {
        var rows = _window.Readings;
        int lo = 0, hi = rows.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (rows[mid].At < time) lo = mid + 1;
            else hi = mid;
        }
        for (; lo < rows.Length && rows[lo].At == time; lo++) yield return rows[lo];
    }

    public ForecastReading? Crossing(DateTimeOffset at) => _crossings.GetValueOrDefault(at);

    // A newly recovered item before the last delta boundary needs a full
    // prefix. An item not yet seen cannot even change the encoding of a log.
    public bool RebuildDelta(DateTimeOffset? previous, DateTimeOffset at) =>
        previous.HasValue && HasDelays && (_lateReadings.Any(r => r.At <= previous &&
            Ready(r) > previous && Ready(r) <= at) || _lateCalls.Any(c => c.At <= previous &&
            c.AvailableAt > previous && c.AvailableAt <= at));

    public DateTimeOffset Through(DateTimeOffset end)
    {
        if (!HasDelays) return end;
        // The meter already indexes the maximum arrival at every event
        // boundary, including carry-in debits. Only a redundant copy
        // requires restricting that index to the effective evidence set.
        if (_sameMeterPrefix) return _window.Meter.KnownThrough(end);
        var available = end;
        foreach (var row in _lateReadings)
            if (row.At <= end && Ready(row) > available) available = Ready(row);
        foreach (var call in _lateCalls)
            if (call.At <= end && call.AvailableAt > available) available = call.AvailableAt.Value;
        return available;
    }

    public DateTimeOffset ClosureObserved(DateTimeOffset end, QuotaRuler? next)
    {
        var at = CalibrationArchive.Latest(end, Confirmed, Ready(_window.First));
        if (_window.High == 100 && Crossing(end) is { } cap)
            return CalibrationArchive.Latest(at, Ready(cap), null);
        if (_window.High == 100 || next is null || end >= _window.Reset) return at;
        // A successor may be discovered well after its effective reset.
        return CalibrationArchive.Latest(at, Ready(next.First), next.ConfirmedAt);
    }

    public DateTimeOffset Close(DateTimeOffset end, QuotaRuler? next) =>
        CalibrationArchive.Latest(Through(end), ClosureObserved(end, next), null);

    // Event replay may start with an empty archive. Only recover an older
    // closure if a forecast could use it; never replay the whole ledger once
    // per late row. A run of arrivals between two origins is one revision.
    public IEnumerable<DateTimeOffset> EarlierClosures(DateTimeOffset end, QuotaRuler? next,
        DateTimeOffset complete, IEnumerable<QuotaRuler> windows)
    {
        var first = ClosureObserved(end, next);
        if (next is null || first >= complete) yield break;
        var arrivals = _lateReadings.Where(r => r.At <= end).Select(Ready)
            .Concat(_lateCalls.Where(c => c.At <= end).Select(QuotaEvidenceClock.Seen))
            .Where(t => t > first && t < complete).Distinct().Order().ToArray();
        var requested = new SortedSet<DateTimeOffset>();
        void Request(DateTimeOffset origin)
        {
            if (origin < first || origin >= complete) return;
            var i = Array.BinarySearch(arrivals, origin);
            if (i < 0) i = ~i - 1;
            requested.Add(i < 0 ? first : arrivals[i]);
        }
        foreach (var later in windows)
        {
            if (later.First.At < end || later.First.At >= complete) continue;
            Request(later.First.At);
            foreach (var jump in later.Jumps) Request(jump.To);
            var hour = later.First.At.UtcTicks / TimeSpan.TicksPerHour + 1;
            while (hour <= later.Reset.UtcTicks / TimeSpan.TicksPerHour &&
                   hour <= complete.UtcTicks / TimeSpan.TicksPerHour)
                Request(new DateTimeOffset(hour++ * TimeSpan.TicksPerHour, TimeSpan.Zero));
        }
        foreach (var at in requested) yield return at;
    }

    // The common path uses the original immutable indexes. Rebuild only if
    // events inside this prefix were still unavailable at the origin. Filtering
    // the last meter row alone would leave future usage, gaps and cuts in it.
    public QuotaRuler? Prefix(DateTimeOffset at) => Prefix(at, at);

    public QuotaRuler? Prefix(DateTimeOffset end, DateTimeOffset known)
    {
        if (Confirmed > known) return null;
        // The charge cursor chooses its accounting basis once per view. The
        // first bracket can be in the future even when every row is timely.
        // If an earlier timed occurrence is still hidden, Through catches it.
        if (!(_firstTimedOccurrence > end || _firstTimedArrival > known) &&
            (!HasDelays || Through(end) <= known)) return _window;
        var rows = _window.Readings.Where(r => r.At <= end && Ready(r) <= known).ToArray();
        if (rows.Length == 0) return null;
        var prefix = new QuotaRuler
        {
            Readings = rows, Reset = _window.Reset, Start = _window.Start, ConfirmedAt = _window.ConfirmedAt,
            OpeningDebits = _window.OpeningDebits.Where(c => c.Call.At <= end &&
                QuotaEvidenceClock.Seen(c.Call) <= known).ToArray()
        };
        prefix.Calls.AddRange(_window.Calls.Where(c => c.Call.At <= end && QuotaEvidenceClock.Seen(c.Call) <= known));
        prefix.Integrate(_window.GapEvidence.Where(g => g.At <= end && g.Seen <= known).Select(g => g.At).ToArray());
        return prefix;
    }

    public DateTimeOffset LabelReady(DateTimeOffset from, ForecastReading target, WindowIndex.UsageSlice charged)
    {
        var available = CalibrationArchive.Latest(Ready(target), charged.AvailableAt, null);
        foreach (var row in _lateReadings)
            if (row.At > from && row.At < target.At && Ready(row) > available)
                available = Ready(row);
        return available;
    }

    // A reading fetched later cannot issue a forecast at its old event time.
    // It can inform subsequent forecasts once it has actually arrived.
    public IEnumerable<(ForecastReading Reading, string Trigger)> Replay(DateTimeOffset start, DateTimeOffset end)
    {
        var arrivals = _lateReadings.OrderBy(r => Ready(r).UtcTicks).ToArray();
        var high = double.NegativeInfinity;
        ForecastReading? last = null;
        var i = 0;
        var rows = _window.Readings;
        for (int begin = 0, stop; begin < rows.Length; begin = stop)
        {
            var at = rows[begin].At;
            if (at > end) break;
            stop = begin + 1;
            while (stop < rows.Length && rows[stop].At == at) stop++;
            if (at < start) continue;
            while (i < arrivals.Length && Ready(arrivals[i]) <= at)
            {
                var arrived = arrivals[i++];
                if (arrived.At < start || arrived.ClockAmbiguous) continue;
                high = Math.Max(high, arrived.Used);
                if (last is null || arrived.At > last.At) last = arrived;
            }
            ForecastReading? current = null;
            for (var j = begin; j < stop; j++)
            {
                var r = rows[j];
                if (r.ClockAmbiguous || Ready(r) > at) continue;
                if (current is null || r.Used > current.Used ||
                    r.Used == current.Used && Ready(r) < Ready(current)) current = r;
            }
            if (current is null) continue;
            if (current.Used != last?.Used && !(at < Confirmed))
                yield return (current, last is null ? "open" : current.Used > high ? "jump" : "correction");
            high = Math.Max(high, current.Used);
            last = current;
        }
    }
}
