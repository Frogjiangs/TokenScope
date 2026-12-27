using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>One physical reset. No settlement deadline is inferred from observed delays.</summary>
internal sealed class CodexJointMeter
{
    private readonly QuotaRuler _window;
    private readonly record struct Debit(JointUsage Cost, DateTimeOffset Seen);
    private readonly Debit[] _usage;
    private readonly (DateTimeOffset At, DateTimeOffset Seen)[] _gaps;
    private readonly (DateTimeOffset At, DateTimeOffset Seen)[] _late;
    private readonly DateTimeOffset _start;
    private readonly ForecastReading[] _saturations;
    private readonly DateTimeOffset? _hardFrom;
    private readonly ForecastReading[] _byArrival;
    private readonly (DateTimeOffset At, TimeSpan Lag)[] _lags;
    public IEnumerable<(DateTimeOffset At, TimeSpan Lag)> Lags => _lags;


    public CodexJointMeter(QuotaRuler window)
    {
        _window = window;
        _start = window.Start;
        if (window.Calls.Count > 0 && window.Calls[0].Call.At < _start)
            _start = window.Calls[0].Call.At; // native pairing is stronger than reset jitter
        _saturations = window.Readings.Where(r => r.Used >= 100).ToArray();
        _usage = window.OpeningDebits.Concat(window.Calls)
            .Select(c => new Debit(Price(c, window.First.Plan), QuotaEvidenceClock.Seen(c.Call))).ToArray();
        if (_usage.Any(u => u.Seen > u.Cost.At))
            _usage = _usage.OrderBy(u => u.Seen.UtcTicks).ToArray();
        _hardFrom = _usage.Where(u => u.Cost.Latest < DateTimeOffset.MaxValue)
            .Select(u => (DateTimeOffset?)u.Seen).FirstOrDefault();
        _byArrival = window.Readings.Any(r => QuotaEvidenceClock.Seen(r) > r.At)
            ? window.Readings.OrderBy(r => QuotaEvidenceClock.Seen(r).UtcTicks).ToArray() : window.Readings;
        _late = _usage.Where(d => d.Seen > d.Cost.At).Select(d => (d.Cost.At, d.Seen))
            .Concat(_byArrival.Where(r => QuotaEvidenceClock.Seen(r) > r.At)
                .Select(r => (r.At, Seen: QuotaEvidenceClock.Seen(r))))
            .OrderBy(x => x.At.UtcTicks).ToArray();
        for (var i = 1; i < _late.Length; i++)
            if (_late[i].Seen < _late[i - 1].Seen) _late[i].Seen = _late[i - 1].Seen;
        _gaps = window.GapEvidence.Concat(window.Jumps.Where(j => j.Reason == "no_local_usage")
            .Select(j => (At: j.To, Seen: j.ObservedAt))).OrderBy(g => g.At).ToArray();
        var byCrossing = window.Jumps.Select(j => (j.To, j.Y)).ToHashSet();
        _lags = window.Readings.Where(r => r.ResponseLag.HasValue && byCrossing.Remove((r.At, r.Used)))
            .Select(r => (QuotaEvidenceClock.Seen(r), r.ResponseLag!.Value)).ToArray();
    }

    internal static JointUsage Price(PricedCall priced, string plan)
    {
        var c = priced.Call;
        var earliest = c.ChargeEarliest ?? c.At;
        var latest = c.ChargeLatest ?? DateTimeOffset.MaxValue;
        JointUsage Cost(double low, double high) => new(c.At, c.Model, low, high, c.Tokens, earliest, latest);
        if (priced.Included is { } value) return Cost(value, value);
        if (c.Tier != "unknown" || priced.Standard is not { } standard) return Cost(0, double.PositiveInfinity);
        var speeds = new[] { "standard", "fast", "ultrafast" }
            .Select(t => CodexRateLedger.Quote(c.Model, c.At, plan, t).IncludedMultiplier)
            .OfType<decimal>().ToArray();
        return speeds.Length == 0 ? Cost(0, double.PositiveInfinity)
            : Cost(standard * (double)speeds.Min(), standard * (double)speeds.Max());
    }

    private static double Step(double used)
    {
        if (used == Math.Truncate(used)) return 1;
        Span<int> bits = stackalloc int[4];
        decimal.GetBits((decimal)used, bits);
        return Math.Pow(10, -((bits[3] >> 16) & 0xff));
    }

    private static int Past<T>(T[] rows, DateTimeOffset? after, Func<T, DateTimeOffset> time)
    {
        if (after is null) return 0;
        int low = 0, high = rows.Length;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (time(rows[mid]) <= after) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    // The service has already filtered by the query's visibility clock.
    // Re-evaluating an effective prefix with a later correction must not
    // silently issue its result at the earlier effective instant.
    public DateTimeOffset KnownThrough(DateTimeOffset end)
    {
        var n = Past(_late, end, static pair => pair.At);
        return n > 0 && _late[n - 1].Seen > end ? _late[n - 1].Seen : end;
    }

    public FrozenMeter Freeze(string key, DateTimeOffset origin, DateTimeOffset? after = null,
        string clock = "verified", IEnumerable<(DateTimeOffset At, TimeSpan Lag)>? earlierLags = null,
        DateTimeOffset? journalAfter = null, DateTimeOffset? effectiveEnd = null) =>
        Capture(key, origin, after, clock, earlierLags, journalAfter, separate: false, effectiveEnd: effectiveEnd);

    private FrozenMeter Capture(string key, DateTimeOffset origin, DateTimeOffset? after,
        string clock, IEnumerable<(DateTimeOffset At, TimeSpan Lag)>? earlierLags,
        DateTimeOffset? journalAfter, bool separate, DateTimeOffset? effectiveEnd = null)
    {
        var stop = _saturations.FirstOrDefault(r => QuotaEvidenceClock.Seen(r) <= origin)?.At ?? _window.Reset;
        var until = effectiveEnd ?? origin;
        var at = until < stop ? until : stop;
        var start = after ?? _start;
        // With no settlement watermark the scored amount has no finite
        // upper point. Persist only the newly visible evidence between
        // crossings, not a quadratic number of copies of the full prefix.
        // Closed-window evidence and the interactive API always use full rows.
        var delta = clock == "verified" && !(_hardFrom <= origin) ? journalAfter : null;
        var delays = (delta is null ? (earlierLags ?? []).Concat(_lags) : _lags.Where(l => l.At > delta))
            .Where(l => l.At <= origin).Select(l => l.Lag.TotalSeconds).Order().ToArray();
        double? p95 = delays.Length == 0 ? null : delays[(int)Math.Ceiling(delays.Length * .95) - 1];
        var sensitivity = clock == "immediate" || clock == "p95" && p95.HasValue;
        var begin = Past(_byArrival, delta, QuotaEvidenceClock.Seen);
        var finish = Past(_byArrival, origin, QuotaEvidenceClock.Seen);
        var rows = 0;
        var conflicts = 0;
        // For equal bounds on a nonnegative cumulative total the earliest
        // possible prefix enforces the strongest lower bound; the latest
        // guaranteed prefix enforces the strongest upper bound. They need
        // not be the first/last arrival. No lower-valued snapshot is dropped.
        var families = new Dictionary<(string, string, double, string), string>();
        var edges = new Dictionary<(string Family, int Percent, string Censor), (ForecastReading Low, ForecastReading High)>();
        var raw = separate ? new List<JointReading>(finish - begin) : null;
        DateTimeOffset Earliest(ForecastReading r) => sensitivity ? r.At : r.EffectiveAt ?? r.Earliest ?? start;
        DateTimeOffset Latest(ForecastReading r) => sensitivity ? r.At : r.EffectiveAt ?? r.Latest ?? r.At;
        JointReading Reading(ForecastReading r, (string Family, int Percent, string Censor) bucket) =>
            new(r.At, bucket.Percent, r.Source, Family: bucket.Family, Rounding: r.Rounding,
                Step: r.Step ?? Step(r.Used), Earliest: Earliest(r), Latest: Latest(r), Censor: bucket.Censor);
        for (var i = begin; i < finish; i++)
        {
            var row = _byArrival[i];
            if (row.At < start || row.At > at) continue;
            rows++;
            var invalid = Earliest(row) > Latest(row) || row.EffectiveAt > origin || row.Earliest > row.Latest;
            if (row.ClockAmbiguous || invalid) conflicts++;
            if (invalid) continue;
            var step = row.Step ?? Step(row.Used);
            var kind = (row.Family ?? row.Source, row.Window, step, row.Rounding);
            if (!families.TryGetValue(kind, out var family))
                families[kind] = family = $"{kind.Item1}:{row.Window}:{step:R}:{row.Rounding}";
            var censor = row.Used >= 100 && row.Censor == "auto" ? "lower" : row.Censor;
            var bucket = (family, checked((int)Math.Round(row.Used / step)), censor);
            // A change test uses the unsplit prefix. Its row-specific
            // buckets were singletons, each yielding two identical edges.
            if (raw is not null)
            {
                raw.Add(Reading(row, bucket));
                continue;
            }
            if (!edges.TryGetValue(bucket, out var e)) edges.Add(bucket, (row, row));
            else
            {
                var low = Latest(row) < Latest(e.Low);
                var high = Earliest(row) > Earliest(e.High);
                if (low || high) edges[bucket] = (low ? row : e.Low, high ? row : e.High);
            }
        }
        // Only materialize the final edges, not every row of each plateau.
        var observations = raw ?? edges.SelectMany(pair =>
            new[] { Reading(pair.Value.Low, pair.Key), Reading(pair.Value.High, pair.Key) });
        var retained = observations.Distinct().OrderBy(r => r.At.UtcTicks).ToArray();
        var lowerClocks = separate ? [] : retained.Select(r => r.Latest!.Value).Distinct().Order().ToArray();
        var upperClocks = separate ? [] : retained.Select(r => r.Earliest!.Value).Distinct().Order().ToArray();
        static int Bucket(DateTimeOffset[] times, DateTimeOffset t)
        {
            var ix = Array.BinarySearch(times, t);
            return ix >= 0 ? ix : ~ix;
        }

        // Equal incidence columns of the same model have a Minkowski sum
        // [sum(low)*beta, sum(high)*beta]. A single shared z is therefore
        // exact even when the unknown tier spans several successive readings.
        var groups = new Dictionary<(string Model, int Lower, int Upper), FrozenUsage>();
        var individual = separate ? new List<FrozenUsage>() : null;
        var count = 0;
        var boundary = after ?? (_window.Rebased ? _window.First.At : (DateTimeOffset?)null);
        for (var i = Past(_usage, delta, static u => u.Seen); i < _usage.Length; i++)
        {
            var debit = _usage[i];
            if (debit.Seen > origin) break;
            var u = debit.Cost;
            if (u.At > at) continue;
            var early = sensitivity ? u.At : u.Earliest!.Value;
            var late = sensitivity ? u.At.AddSeconds(clock == "immediate" ? 0 : p95!.Value) : u.Latest!.Value;
            // A post-cut projection has an unknown opening. A debit wholly
            // before it is absorbed there. A straddler has one possible
            // residual [0,high]; retain its original clocks and occurrence.
            // A change test below uses the *unsplit* prefix, never two
            // independent copies of this relaxation.
            if (early > late)
            {
                // A contradictory settlement bracket supplies no hard clock.
                // Its response and value remain in the possible-spend column.
                conflicts++;
                early = u.At;
                late = DateTimeOffset.MaxValue;
            }
            if (late <= after) continue;
            var lower = early <= boundary ? 0 : u.Low;
            count++;
            if (individual is not null)
            {
                individual.Add(new(u.At, u.Model, lower + 0d, double.IsFinite(u.High) ? u.High + 0d : null,
                    u.Tokens, early, late));
                continue;
            }
            var k = (u.Model, Bucket(lowerClocks, early), Bucket(upperClocks, late));
            var previous = groups.GetValueOrDefault(k);
            var lo = lower + (previous?.Low ?? 0);
            var hi = u.High + (previous is null ? 0 : previous.High ?? double.PositiveInfinity);
            groups[k] = new(u.At, u.Model, lo, double.IsFinite(hi) ? hi : null,
                u.Tokens + (previous?.Tokens ?? 0), early, late);
        }

        var gaps = _gaps.Where(g => g.At >= start && g.At <= at && g.At != after &&
            g.Seen <= origin && !(g.Seen <= delta)).Select(g => g.At).Distinct();
        if (!separate) gaps = gaps.DistinctBy(t => (Bucket(lowerClocks, t), Bucket(upperClocks, t)));
        var usage = individual?.ToArray() ?? groups.Values.ToArray();
        var name = clock == "p95" && !p95.HasValue ? "no_delay_observation" :
            sensitivity ? clock : usage.Any(u => u.Latest < DateTimeOffset.MaxValue)
                ? "bracket" : "no_watermark";
        var source = new JointSource(key, start, at, rows, count, CodexRateLedger.CardVersion, name);
        return new(source, retained, usage, gaps.ToArray(),
            after is null && _window.First.VerifiedOpening && !_window.Rebased &&
                QuotaEvidenceClock.Seen(_window.First) <= origin,
            conflicts, delays.Length, delays.Length == 0 ? null : delays[^1], p95, delta);
    }

    // The last plateau may include a poll and a rollout at the same
    // instant. Prefer a matching quantizer across the two endpoints rather
    // than letting input order add or remove a full point of uncertainty.
    public (ForecastReading Start, ForecastReading End, double Lower)? JumpBounds(RulerJump jump)
    {
        var known = KnownThrough(jump.To);
        var start = _window.Readings.LastOrDefault(r => r.At < jump.To &&
            Math.Floor(r.Used) == jump.FromY && !r.ClockAmbiguous && QuotaEvidenceClock.Seen(r) <= known);
        if (start is null) return null;
        bool Same(ForecastReading r) => (start.Family ?? start.Source) == (r.Family ?? r.Source)
            && start.Rounding == r.Rounding && (start.Step ?? 1) == (r.Step ?? 1);
        var endpoints = _window.Readings.Where(r => r.At == jump.To && Math.Floor(r.Used) == jump.Y &&
            !r.ClockAmbiguous && QuotaEvidenceClock.Seen(r) <= known).ToArray();
        var end = endpoints.FirstOrDefault(Same) ?? endpoints.FirstOrDefault();
        if (end is null) return null;
        var error = Same(end) ? start.Step ?? 1 : (start.Step ?? 1) + (end.Step ?? 1);
        return (start, end, end.Used - start.Used - error);
    }

    public double? Unexplained(RulerJump jump)
    {
        if (JumpBounds(jump) is not { } pair) return null;
        var (start, end, lower) = pair;
        var through = start.EffectiveAt ?? start.Earliest ?? _start;
        var known = KnownThrough(end.At);
        var pending = _usage.TakeWhile(c => c.Seen <= known).Select(c => c.Cost)
            .Where(c => c.At <= end.At && c.Latest > through && c.Earliest <= QuotaEvidenceClock.Last(end)).ToArray();
        if (pending.Length == 0) return lower;
        if (pending.Any(c => !double.IsFinite(c.High)) ||
            !_usage.Any(c => c.Seen <= known && c.Cost.At <= start.At && c.Cost.Latest <= through)) return null;
        var before = Capture("before", known, null, "verified", null, null, separate: false, effectiveEnd: start.At);
        if (before.Gaps.Any(g => g >= start.At)) return null;
        var fit = JointEstimator.Solve(before.Expand(pending[0].Model));
        if (!fit.IsFeasible || pending.Any(c => !fit.Models.ContainsKey(c.Model))) return null;
        var vector = pending.GroupBy(c => c.Model).ToDictionary(g => g.Key, g => g.Sum(c => c.High));
        var upper = fit.Project(vector).Interval?.High;
        return upper.HasValue && double.IsFinite(upper.Value) ? lower - upper : null;
    }

    public JointChange Compare(DateTimeOffset cut, DateTimeOffset end, DateTimeOffset? prior)
    {
        // Test one physical prefix. Preserve every original bracket, even
        // for calls with identical incidence in the projection LP: the cut
        // itself may distinguish them. Only the solver splits this prefix,
        // by settlement time, after rejecting a common-scale witness.
        var prefix = Capture("change", KnownThrough(end), prior, "verified", null, null,
            separate: true, effectiveEnd: end);
        if (prefix.ClockConflicts != 0) return new("undetermined", null, [], []);
        if (CodexJointProjection.FreeDirection(prefix)) return new("unchanged", null, [], []);
        var reference = prefix.Usage.FirstOrDefault(u => u.Low > 0)?.Model ?? "(unobserved)";
        var clean = prefix.Gaps.Length == 0 &&
            prefix.Usage.All(u => u.High == u.Low && u.Latest < DateTimeOffset.MaxValue);
        var previousCut = prior ?? (_window.Rebased ? _window.First.At : (DateTimeOffset?)null);
        var ambiguousOpening = prefix.Usage.Any(u => u.Earliest <= previousCut && u.Latest > previousCut);
        var corroborated = !ambiguousOpening && prefix.Readings
            .Where(r => r.Earliest == r.Latest && r.Earliest > cut)
            .Select(r => r.Earliest).Distinct().Skip(1).Any();
        return JointEstimator.Diagnose(prefix.Expand(reference), cut, new JointChangeEvidence(corroborated, clean));
    }
}
