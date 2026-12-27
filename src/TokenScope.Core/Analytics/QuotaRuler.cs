using System.Collections;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal sealed record PricedCall(
    ForecastCall Call, double? Standard, double? Included, double? Paid, double? Api)
{
    public static PricedCall Price(ForecastCall call, string plan) =>
        Price(call, CodexRateLedger.Quote(call.Model, call.At, plan, call.Tier));

    public static PricedCall Price(ForecastCall call, CodexQuote q)
    {
        var standard = call.Input + call.Output == call.Tokens && call.Reasoning <= call.Output
            ? q.Standard(call.Input, call.Cached, call.Output) : null;
        var api = q.ApiEquivalent(call.Input, call.Cached, call.CacheWrite, call.Output);
        return new(call, (double?)standard, (double?)(standard * q.IncludedMultiplier),
            (double?)(standard * q.PaidMultiplier), (double?)api);
    }
}

internal sealed record RulerJump(
    DateTimeOffset From, DateTimeOffset To, double FromY, double Y, double Units,
    double Astra63Units, IReadOnlyList<PricedCall> Debits, string? Reason, long Tokens, bool Unexplained)
{
    public int Calls => Debits.Count;
    public double Points => Y - FromY;
    internal bool HasJointUpperBound { get; init; }
    internal DateTimeOffset ObservedAt { get; init; }
    internal ChargeBoundary Boundary { get; init; }
    private DebitPart[]? Sums { get; init; }
    internal IEnumerable<DebitPart> Parts => Sums ?? Debits.Select(DebitPart.Of);

    // The jump of a finished window without the calls behind it.
    internal RulerJump Release() => this with
    {
        Debits = new ReleasedCalls(Debits.Count), Boundary = default,
        Sums = Debits.Select(DebitPart.Of).GroupBy(p => (p.Model, p.Account, p.Limit, p.Reset, p.Valid))
            .Select(group => group.Aggregate((sum, part) => sum.Add(part))).ToArray()
    };

    // Only the number is left. Reading a call is a mistake, not an empty jump.
    private sealed class ReleasedCalls(int count) : IReadOnlyList<PricedCall>
    {
        public int Count => count;
        public PricedCall this[int index] => throw Released();
        public IEnumerator<PricedCall> GetEnumerator() => throw Released();
        IEnumerator IEnumerable.GetEnumerator() => throw Released();
        private static InvalidOperationException Released() => new("A closed window has released its calls.");
    }
}

// Calls of one model, account and reset within a jump. A finished window
// keeps these sums; an open one lists each call as a part of its own.
internal readonly record struct DebitPart(string Model, string? Account, string Limit, DateTimeOffset? Reset,
    bool Valid, DateTimeOffset Last, long Fresh, long Cached, long Output, long? Writes, int Calls, long Tokens)
{
    public static DebitPart Of(PricedCall priced)
    {
        var c = priced.Call;
        var fresh = c.Input - c.Cached;
        return new(c.Model, c.Account, c.Limit, c.PairedReset,
            c.Cached >= 0 && fresh >= 0 && c.Output >= 0 && c.Input + c.Output == c.Tokens && c.Tokens > 0,
            c.At, fresh, c.Cached, c.Output, c.CacheWrite < 0 || c.CacheWrite > fresh ? null : c.CacheWrite, 1, c.Tokens);
    }

    public DebitPart Add(DebitPart other) => this with
    {
        Last = other.Last > Last ? other.Last : Last, Fresh = Fresh + other.Fresh, Cached = Cached + other.Cached,
        Output = Output + other.Output, Writes = Writes + other.Writes, Calls = Calls + other.Calls,
        Tokens = Tokens + other.Tokens
    };
}

internal sealed record RulerBlock(DateTimeOffset From, DateTimeOffset To, double Point,
    double Units, double Points, bool Clean)
{
    public double Level => Units / Points;
    public double Low => Units / (Points + 1);
    public double High => Units / (Points - 1);
}

internal readonly record struct RulerSum(double Units, double Points, int Calls, double Astra63Units, int Runs)
{
    public double Level => Units / Points;
    public double TripleLevel => (Units - Astra63Units * (2d / 3)) / Points;
    public Estimate Quantized(bool triple = false)
    {
        var value = triple ? TripleLevel : Level;
        return new(value, value * Points / (Points + Runs),
            Points > Runs ? value * Points / (Points - Runs) : null);
    }
}

// Keep effective time, observed arrival and assembly time distinct. In
// particular, sorting an old snapshot earlier must not make it visible earlier.
internal static class QuotaEvidenceClock
{
    public static DateTimeOffset Seen(ForecastReading r)
    {
        var at = r.Fetched > r.At ? r.Fetched : r.At;
        return r.AvailableAt > at ? r.AvailableAt.Value : at;
    }

    public static DateTimeOffset Seen(ForecastCall c) =>
        c.AvailableAt > c.At ? c.AvailableAt.Value : c.At;

    public static ForecastReading Normalize(ForecastReading r)
    {
        var time = r.EffectiveAt ?? (r.Earliest == r.Latest ? r.Earliest : null);
        var fetched = r.Fetched > r.At ? r.Fetched : r.At;
        // A later fetch cannot put a snapshot after the source event
        // that already reported it. Keep the observation, not a hard clock.
        if (r.Earliest > r.Latest || time < r.Earliest || time > r.Latest || time > r.At)
            return r with { ClockAmbiguous = true };
        if (time is not { } t || r.At == t && r.EffectiveAt == t) return r;
        return r with { At = t, EffectiveAt = t, Fetched = fetched };
    }

    public static DateTimeOffset? First(ForecastReading r) => r.EffectiveAt ?? r.Earliest;
    public static DateTimeOffset Last(ForecastReading r) => r.EffectiveAt ?? r.Latest ?? r.At;
}

internal sealed class QuotaRuler
{
    public required ForecastReading[] Readings { get; init; }
    public required DateTimeOffset Reset { get; init; }
    public required DateTimeOffset Start { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public bool Rebased => ConfirmedAt.HasValue;
    public List<ReversalEvidence> Retracted { get; } = [];
    public ForecastReading First => Readings[0];
    public ForecastReading Last => Readings[^1];
    private readonly List<PricedCall>? _calls = [];
    public List<PricedCall> Calls => _calls ?? throw new InvalidOperationException("A closed window has released its calls.");
    // A finished window in the form Close leaves.
    public bool Closed => _calls is null;
    public CodexCapacityMeter.ClosedRate? Rate { get; private init; }
    // The later part of a window that another one had interrupted.
    public bool Resumed { get; init; }
    // Same physical pool across an H2 reading split. These are possible
    // debits for the joint constraints, not new occurrences in the ledger.
    public PricedCall[] OpeningDebits { get; set; } = [];
    public List<RulerJump> Jumps { get; } = [];
    public List<RulerBlock> Blocks { get; } = [];
    public List<ExcludedSpan> Exclusions { get; } = [];
    public List<string> ObservationNotes { get; } = [];
    private CodexJointMeter? _meter;
    public CodexJointMeter Meter => _meter ??= new(this);
    public DateTimeOffset[] GapTimes { get; private set; } = [];
    public (DateTimeOffset At, DateTimeOffset Seen)[] GapEvidence { get; private set; } = [];
    private double _opening;
    public double Opening => _opening + (PairedStart(Last.At) is null ? 0 : Jumps[0].Units);
    public double Tail { get; private set; }
    public double External { get; private set; }
    public double High => Jumps.Count == 0 ? First.Used : Jumps[^1].Y;
    public RulerSum Sum => Through(Last.At);
    // The modal reset is the best displayed timestamp but can change by
    // seconds as readings accumulate. Never use that moving mode as an ID.
    public string Key(string scope) =>
        $"{scope}:{First.Plan}:{First.Limit}:{First.Window}:{First.Minutes}:{First.Reset.ToUnixTimeSeconds()}";

    // A nonzero reading at an H2 boundary is inside a quantization
    // cell, not the first upward crossing of that level. As soon as
    // two actual crossings can be paired, the left-censored run belongs
    // to the opening offset. Preserve the first provisional estimate and
    // all observations in the joint solve, including at earlier origins.
    public DateTimeOffset? PairedStart(DateTimeOffset at, DateTimeOffset? cut = null)
    {
        if (!Rebased || First.Used <= 0 || cut > First.At ||
            Jumps.Count < 2 || Jumps[0].Reason is not null) return cut;
        return Jumps.Skip(1).Any(j => j.To <= at && j.Y < 100 && j.Reason is null) ? Jumps[0].To : cut;
    }

    public Estimate? BeforeFall() => Sum is { Points: > 0 } sum ? sum.Quantized() : null;

    public PairedTokens[] PairedByModel(DateTimeOffset? cut)
    {
        cut = PairedStart(Last.At, cut);
        var paired = new Dictionary<(string Model, string Tier), long>();
        foreach (var j in Jumps.Where(j => j.Reason is null && !(j.From < cut)))
            foreach (var debit in j.Debits)
            {
                var c = debit.Call;
                var key = (c.Model, c.Tier);
                paired[key] = paired.GetValueOrDefault(key) + c.Tokens;
            }
        return paired.Select(entry => new PairedTokens(entry.Key.Model, entry.Key.Tier, entry.Value))
            .OrderBy(x => x.Model, StringComparer.Ordinal).ThenBy(x => x.Tier, StringComparer.Ordinal).ToArray();
    }

    public static List<QuotaRuler> Split(IEnumerable<ForecastReading> series, TimeSpan tolerance)
    {
        var byReset = series.GroupBy(r => r.Reset).OrderBy(g => g.Key.UtcTicks).ToArray();
        // Sort the distinct reset instants, not the entire observation log.
        // Preserve the first-reset (non-transitive) tolerance and stable
        // order within each instant, including ties at the modal count.
        var clusters = new List<(int Begin, int End)>();
        for (int i = 0, end; i < byReset.Length; i = end)
        {
            end = i + 1;
            while (end < byReset.Length && byReset[end].Key - byReset[i].Key <= tolerance)
                end++;
            clusters.Add((i, end));
        }
        var pieces = new List<QuotaRuler>[clusters.Count];
        Parallel.For(0, clusters.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
        {
            var (begin, end) = clusters[index];
            var slice = byReset[begin..end];
            var reset = slice.MaxBy(g => g.Count())!.Key;
            // Explicitly timestamped snapshots, including late arrivals, belong at
            // their effective instant. Other observations keep their original event time.
            // This never changes a reset, so do it in the visit that reads the time.
            var effective = new ForecastReading[slice.Sum(g => g.Count())];
            var filled = 0;
            foreach (var rows in slice)
                foreach (var row in rows) effective[filled++] = QuotaEvidenceClock.Normalize(row);
            var group = QuotaRows.ByTime(effective);
            var result = pieces[index] = [];
            var nominal = reset.AddMinutes(-group[0].Minutes);
            var first = 0;
            var high = group[0].Used;
            var highRow = group[0];
            int? pending = null;
            DateTimeOffset? confirmedAt = null;
            static string? Source(ForecastReading r) =>
                r.ClockAmbiguous ? null : r.Source == "codex_app_server" ? "app_server" : r.Session;
            var atHigh = new HashSet<string>(StringComparer.Ordinal);
            if (Source(group[0]) is { } initial) atHigh.Add(initial);
            for (var j = 1; j < group.Length; j++)
            {
                var r = group[j];
                var source = Source(r);
                if (r.Used >= high)
                {
                    if (r.Used > high) atHigh.Clear();
                    if (source is not null) atHigh.Add(source);
                    highRow = r;
                    high = r.Used;
                    pending = null;
                    continue;
                }
                // Appendix A: an asynchronous older value from a new
                // session cannot lower another session's high water mark.
                if (source is null || source != "app_server" && !atHigh.Contains(source)) continue;
                if (high - r.Used < 2)
                {
                    if (pending.HasValue && Source(group[pending.Value]) == source) pending = null;
                    continue;
                }
                // A bracket overlapping the high, or a known old frame,
                // cannot establish a fresh fall by virtue of its delivery.
                var earliest = QuotaEvidenceClock.First(r);
                if (earliest <= QuotaEvidenceClock.Last(highRow) ||
                    earliest is null && r.Latest.HasValue ||
                    r.SnapshotKey is not null && r.SnapshotKey == highRow.SnapshotKey) continue;
                if (pending is null)
                {
                    pending = j;
                    continue;
                }
                var trigger = group[pending.Value];
                if (r.At <= trigger.At || r.SnapshotKey is not null && r.SnapshotKey == trigger.SnapshotKey)
                    continue;
                var same = Source(trigger) == source;
                var lastTrigger = QuotaEvidenceClock.Last(trigger);
                if (earliest <= lastTrigger) continue;
                // A separate poll can corroborate a reading, not a debit.
                // For same-session persistence the *minimum* elapsed time
                // across both effective brackets must be at least a minute.
                if (same && source != "app_server" &&
                    (earliest is null || earliest - lastTrigger < TimeSpan.FromMinutes(1))) continue;
                Append(pending.Value);
                first = pending.Value;
                confirmedAt = new[] { highRow, trigger, r }.Max(QuotaEvidenceClock.Seen);
                highRow = group[first..(j + 1)].MaxBy(x => x.Used)!;
                high = highRow.Used;
                atHigh.Clear();
                foreach (var observed in group[first..(j + 1)])
                    if (observed.Used == high && Source(observed) is { } origin) atHigh.Add(origin);
                pending = null;
            }
            Append(group.Length);

            void Append(int to)
            {
                result.Add(new QuotaRuler
                {
                    Readings = first == 0 && to == group.Length ? group : group[first..to], Reset = reset,
                    Start = first == 0 && nominal < group[0].At ? nominal : group[first].At,
                    ConfirmedAt = confirmedAt
                });
            }
        });
        var ordered = pieces.SelectMany(p => p).OrderBy(w => w.First.At).ToList();
        // A meter can return to a previously advertised target after an
        // intervening, shorter reset has already elapsed. Keep both pieces;
        // never bridge consumption across that intervening boundary.
        if (ordered.Count > 1)
        {
            var last = ordered[^1];
            var resumed = ordered.FindIndex(w => w.First.At < last.First.At &&
                w.Last.At > last.Reset && w.Reset > last.Reset);
            var at = resumed < 0 ? 0 : Array.FindIndex(ordered[resumed].Readings, r => r.At > last.Reset);
            // A round first seen after its own end interrupts nothing that
            // was read only after that end. An empty piece has no First.
            if (at > 0)
            {
                var w = ordered[resumed];
                ordered[resumed] = new QuotaRuler
                {
                    Readings = w.Readings[..at], Reset = w.Reset, Start = w.Start, ConfirmedAt = w.ConfirmedAt
                };
                ordered.Add(new QuotaRuler
                {
                    Readings = w.Readings[at..], Reset = w.Reset, Start = last.Reset, Resumed = true
                });
            }
        }
        return ordered;
    }

    public QuotaRuler() { }

    private QuotaRuler(QuotaRuler window)
    {
        _calls = null;
        (_opening, Tail, External) = (window._opening, window.Tail, window.External);
        Jumps.AddRange(window.Jumps.Select(jump => jump.Release()));
        Blocks.AddRange(window.Blocks);
        Exclusions.AddRange(window.Exclusions);
        ObservationNotes.AddRange(window.ObservationNotes);
    }

    // What later windows, the history and the pace still ask of a finished
    // window: its ends, its jumps, who read each reset and when it was seen
    // full. That is a few dozen readings instead of some ten thousand.
    public QuotaRuler Close(CodexCapacityMeter.ClosedRate? rate)
    {
        var capped = Jumps.Find(jump => jump.Y == 100)?.To;
        var witnesses = new HashSet<(string?, bool, bool, DateTimeOffset?)>();
        var kept = new List<ForecastReading>();
        var seenFull = DateTimeOffset.MaxValue;
        for (var i = 0; i < Readings.Length; i++)
        {
            var r = Readings[i];
            var keep = i == 0 || r.At == Last.At;
            keep |= witnesses.Add((r.Account, r.HasNativeAccountId, r.ClockAmbiguous, r.Reset));
            if (r.Used == 100)
            {
                keep |= r.At == capped | witnesses.Add((r.Account, r.HasNativeAccountId, r.ClockAmbiguous, null));
                // QuotaWallActivity takes every reading that was seen before
                // all earlier ones, up to the first that was seen at once.
                var seen = QuotaEvidenceClock.Seen(r);
                if (seen < seenFull)
                {
                    keep = true;
                    seenFull = seen == r.At ? DateTimeOffset.MinValue : seen;
                }
            }
            if (keep) kept.Add(r);
        }
        return new(this)
        {
            Readings = [.. kept], Reset = Reset, Start = Start, ConfirmedAt = ConfirmedAt, Resumed = Resumed, Rate = rate
        };
    }

    public void Integrate(IReadOnlyList<DateTimeOffset> gaps)
    {
        GapEvidence = gaps.Where(t => t >= Start && t <= Last.At).Select(t => (At: t, Seen: t))
            .Concat(Readings.Where(r => r.Break).Select(r => (r.At, Seen: QuotaEvidenceClock.Seen(r))))
            .GroupBy(g => g.At).Select(g => (At: g.Key, Seen: g.Min(x => x.Seen))).OrderBy(g => g.At).ToArray();
        GapTimes = GapEvidence.Select(g => g.At).ToArray();
        var charges = new QuotaChargeCursor(this);
        var gapIndex = 0;
        var a = First;
        _opening = charges.Through(a, out _).Sum(c => c.Included ?? 0);
        var overlapCount = 0;

        // High-water marks, not minute buckets. Plateaus do not close a
        // span but can independently expose a rise during a silent period.
        var gap = false;
        var blockStart = First;
        var blockClean = true;
        double blockUnits = 0;
        foreach (var b in Readings)
        {
            if (b.At > a.At) gap |= b.Break;
            var from = Math.Floor(a.Used);
            var to = Math.Floor(b.Used);
            if (to <= from || b.At <= a.At) continue;

            var debits = charges.Through(b, out var overlaps);
            if (overlaps) overlapCount++;
            double units = 0, astra = 0;
            long tokens = 0;
            var unknownTier = false;
            var unpriced = false;
            foreach (var c in debits)
            {
                unknownTier |= c.Call.Tier == "unknown";
                unpriced |= c.Included is null;
                units += c.Included ?? 0;
                if (c.Call.Model == CodexRateLedger.Astra63) astra += c.Included ?? 0;
                tokens += c.Call.Tokens;
            }
            // A response issued before the previous reading can fully
            // explain this rise. An unresolved crossing is not external.
            var silent = debits.Count == 0;
            if (silent && charges.BySettlement && !overlaps &&
                HasCallBetween(a.At, b.At))
            {
                gap = true;
                ObservationNotes.Add($"{from:G}→{to:G} 点有本机调用，但结算不在该跨度内。");
            }
            while (gapIndex < gaps.Count && gaps[gapIndex] <= a.At) gapIndex++;
            gap |= gapIndex < gaps.Count && gaps[gapIndex] <= b.At;
            var reason = gap || overlaps ? "source_gap" : silent ? "no_local_usage"
                : unknownTier ? "unknown_tier" : unpriced || units <= 0 ? "unpriced_model" : null;
            if (reason == "no_local_usage") External += to - from;
            if (reason is not null)
                Exclusions.Add(new(a.At, b.At, to - from, reason));
            var aSeen = QuotaEvidenceClock.Seen(a);
            var bSeen = QuotaEvidenceClock.Seen(b);
            Jumps.Add(new(a.At, b.At, from, to, units, astra, debits, reason, tokens, false)
            {
                ObservedAt = aSeen > bSeen ? aSeen : bSeen,
                Boundary = charges.Boundary
            });
            if (Rebased && First.Used > 0 && Jumps.Count == 1)
            {
                blockStart = a = b;
                gap = false;
                continue;
            }
            blockUnits += units;
            blockClean &= reason is null;
            var blockPoints = to - Math.Floor(blockStart.Used);
            if (blockPoints >= 5)
            {
                Blocks.Add(new(blockStart.At, b.At, to, blockUnits, blockPoints,
                    blockClean && blockPoints == 5));
                blockStart = b;
                blockUnits = 0;
                blockClean = true;
            }
            gap = false;
            a = b;
        }
        // A jump accompanied by calls is anomalous only if even the
        // maximum joint spend of ALL possibly pending calls cannot cover
        // its quantized lower bound. An unbounded witness is not a change.
        bool? unbounded = null;
        for (var i = 0; i < Jumps.Count; i++)
        {
            var j = Jumps[i];
            if (j.Points < 2 || j.Reason is not null || Through(j.From).Points == 0) continue;
            // Without a settlement or reading bracket, every response up to a
            // crossing may still be pending and none is proven paid. The joint
            // meter then has no bound for any jump: do not index the window for it.
            unbounded ??= !charges.BySettlement && OpeningDebits.Length == 0 && !Array.Exists(Readings,
                static r => r.EffectiveAt.HasValue || r.Earliest.HasValue || r.Latest.HasValue);
            if (unbounded == true) continue;
            var excess = Meter.Unexplained(j);
            if (excess.HasValue) Jumps[i] = j with { HasJointUpperBound = true };
            if (excess >= 1)
            {
                Jumps[i] = Jumps[i] with { Reason = "source_gap", Unexplained = true };
                Exclusions.Add(new(j.From, j.To, j.Points, "source_gap"));
                for (var b = 0; b < Blocks.Count; b++)
                    if (Blocks[b].From < j.To && Blocks[b].To >= j.To) Blocks[b] = Blocks[b] with { Clean = false };
            }
            else if (excess > 0)
                ObservationNotes.Add($"{j.FromY:G}→{j.Y:G} 点有 {excess:F3} 点未解释，未满一整点，保留原标尺。");
        }
        if (overlapCount > 0)
            ObservationNotes.Add($"{overlapCount} 个跨度的扣费时界未定，保留联合约束，不把在途金额分给任一侧。");
        // The plateau after 100% is for paid-credit reconciliation only.
        if (a.Used < 100) Tail = charges.Unclosed();
    }

    // Only a silent crossing needs this lookup. Keep the normal
    // reading loop free of a captured predicate per observation.
    private bool HasCallBetween(DateTimeOffset after, DateTimeOffset through)
    {
        foreach (var entry in Calls)
            if (entry.Call.At > after && entry.Call.At <= through) return true;
        return false;
    }

    public RulerSum Through(DateTimeOffset at, DateTimeOffset? cut = null)
    {
        cut = PairedStart(at, cut);
        double units = 0, points = 0, astra = 0;
        int calls = 0, runs = 0;
        var contiguous = false;
        foreach (var jump in Jumps)
        {
            if (jump.To > at) break;
            if (jump.From < cut) continue;
            if (jump.Reason is not null)
            {
                contiguous = false;
                continue;
            }
            if (!contiguous) runs++;
            contiguous = true;
            units += jump.Units;
            points += jump.Points;
            calls += jump.Calls;
            astra += jump.Astra63Units;
        }
        return new(units, points, calls, astra, runs);
    }
}
