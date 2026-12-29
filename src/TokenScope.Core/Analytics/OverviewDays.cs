using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace TokenScope.Core.Analytics;

/// <summary>An amount that comes out the same in whatever order its parts are added.</summary>
internal struct OverviewSum
{
    private decimal _tokens;
    private int _known;
    private int _unsafe;

    public void Add(decimal? value)
    {
        if (value is not { } tokens) return;
        _known++;
        if (tokens is < 0 or > OverviewUsageProjector.MaxSafe) _unsafe++;
        else _tokens += tokens;
    }

    public void Add(in OverviewSum other)
    {
        _tokens += other._tokens;
        _known += other._known;
        _unsafe += other._unsafe;
    }

    // Unknown, confirmed zero and overflow are distinct at every timescale.
    public readonly long? Value(bool zero, HashSet<string> reasons)
    {
        if (_unsafe == 0 && _tokens <= OverviewUsageProjector.MaxSafe) return _known > 0 || zero ? (long)_tokens : null;
        reasons.Add("overflow");
        return null;
    }
}

/// <summary>Everything a period or a chart bucket needs to know about the rows inside it.</summary>
internal struct OverviewTotals
{
    public OverviewSum Native;
    public OverviewSum Estimated;
    public OverviewSum Separate;
    public OverviewSum Pending;
    public int PendingRows;
    public int Overlaps;
    public int Mismatches;

    public void Add(in OverviewTotals other)
    {
        Native.Add(other.Native);
        Estimated.Add(other.Estimated);
        Separate.Add(other.Separate);
        Pending.Add(other.Pending);
        PendingRows += other.PendingRows;
        Overlaps += other.Overlaps;
        Mismatches += other.Mismatches;
    }
}

internal interface IOverviewRow
{
    DateTimeOffset At { get; }
    void AddTo(ref OverviewTotals totals);
}

/// <summary>
/// Rows by session and UTC day, every part with its total. Never changed once published: replacing a
/// session gives a new object that shares all other sessions and every untouched day with this one. An
/// update therefore costs the rows of that session, however old the ledger is.
/// </summary>
internal sealed class OverviewDays<TRow> where TRow : IOverviewRow
{
    // One session's rows of one UTC day, by time. Never empty.
    private sealed class Part
    {
        public readonly string Session;
        public readonly long Day;
        public readonly TRow[] Rows;
        public readonly OverviewTotals Totals;

        public Part(string session, long day, TRow[] rows)
        {
            Session = session;
            Day = day;
            Rows = rows;
            foreach (var row in rows) row.AddTo(ref Totals);
        }

        public DateTimeOffset First => Rows[0].At;
        public DateTimeOffset Last => Rows[^1].At;
    }

    private sealed class Day
    {
        public readonly long Key;
        public readonly Part[] Parts;
        public readonly OverviewTotals Totals;
        public readonly DateTimeOffset First = DateTimeOffset.MaxValue;
        public readonly DateTimeOffset Last = DateTimeOffset.MinValue;

        public Day(long key, Part[] parts)
        {
            Key = key;
            Parts = parts;
            foreach (var part in parts)
            {
                Totals.Add(part.Totals);
                if (part.First < First) First = part.First;
                if (part.Last > Last) Last = part.Last;
            }
        }
    }

    public static readonly OverviewDays<TRow> Empty = new([], ImmutableDictionary.Create<string, Part[]>(StringComparer.Ordinal));

    private readonly Day[] _days;
    private readonly ImmutableDictionary<string, Part[]> _sessions;

    private OverviewDays(Day[] days, ImmutableDictionary<string, Part[]> sessions)
    {
        _days = days;
        _sessions = sessions;
    }

    public DateTimeOffset? First => _days.Length == 0 ? null : _days[0].First;
    public DateTimeOffset? Last => _days.Length == 0 ? null : _days[^1].Last;
    public bool Has(string session) => _sessions.ContainsKey(session);

    /// <summary>The rows of one session by time.</summary>
    public IEnumerable<TRow> Of(string session) =>
        _sessions.TryGetValue(session, out var parts) ? parts.SelectMany(part => part.Rows) : [];

    public TRow[] ToArray() => _days.SelectMany(day => day.Parts).SelectMany(part => part.Rows).ToArray();

    private struct SessionCursor
    {
        private Part[]? _parts;
        private int _partIndex;
        private int _rowIndex;
        public bool IsDirty;

        public SessionCursor(Part[] parts)
        {
            _parts = parts;
            _partIndex = 0;
            _rowIndex = 0;
            IsDirty = false;
        }

        public static SessionCursor Dirty() => new() { IsDirty = true };

        public readonly bool AtEnd => _parts is not null && _partIndex >= _parts.Length;

        public bool TryAdvance(TRow row)
        {
            if (_parts is null || _partIndex >= _parts.Length) return false;
            var rows = _parts[_partIndex].Rows;
            var same = typeof(TRow).IsValueType
                ? EqualityComparer<TRow>.Default.Equals(rows[_rowIndex], row)
                : ReferenceEquals(rows[_rowIndex], row);
            if (!same) return false;
            _rowIndex++;
            if (_rowIndex >= rows.Length)
            {
                _partIndex++;
                _rowIndex = 0;
            }
            return true;
        }
    }

    /// <summary>
    /// Updates this day tree from a flat array by matching each session's existing
    /// part rows by reference. Unchanged sessions keep their parts without allocating
    /// or requiring the previous flat array to stay pinned in memory.
    /// </summary>
    internal OverviewDays<TRow> DiffReplace(TRow[] after, Func<TRow, string> sessionOf)
    {
        var cursors = new Dictionary<string, SessionCursor>(
            Math.Min(_sessions.Count + 4, Math.Max(4, after.Length)),
            StringComparer.Ordinal);
        var dirtyCount = 0;
        for (var i = 0; i < after.Length; i++)
        {
            var row = after[i];
            var session = sessionOf(row);
            ref var cursor = ref CollectionsMarshal.GetValueRefOrAddDefault(cursors, session, out var exists);
            if (!exists)
            {
                if (!_sessions.TryGetValue(session, out var parts))
                {
                    cursor = SessionCursor.Dirty();
                    dirtyCount++;
                    continue;
                }
                cursor = new SessionCursor(parts);
            }
            if (cursor.IsDirty) continue;
            if (!cursor.TryAdvance(row))
            {
                cursor = SessionCursor.Dirty();
                dirtyCount++;
            }
        }

        Dictionary<string, List<TRow>>? changes = null;
        foreach (var (session, cursor) in cursors)
        {
            if (cursor.IsDirty || !cursor.AtEnd)
            {
                changes ??= new Dictionary<string, List<TRow>>(dirtyCount + 4, StringComparer.Ordinal);
                changes[session] = [];
            }
        }
        foreach (var session in _sessions.Keys)
        {
            if (!cursors.ContainsKey(session))
            {
                changes ??= new Dictionary<string, List<TRow>>(StringComparer.Ordinal);
                changes[session] = [];
            }
        }
        if (changes is null) return this;

        for (var i = 0; i < after.Length; i++)
        {
            var row = after[i];
            if (changes.TryGetValue(sessionOf(row), out var list)) list.Add(row);
        }
        return Replace(changes);
    }

    /// <summary>Afterwards the given sessions hold exactly the given rows; one without rows is gone.</summary>
    public OverviewDays<TRow> Replace(IEnumerable<KeyValuePair<string, List<TRow>>> sessions)
    {
        ImmutableDictionary<string, Part[]>.Builder? index = null;
        var changes = new SortedDictionary<long, Dictionary<string, Part?>>();
        void Change(string session, long day, Part? part)
        {
            if (!changes.TryGetValue(day, out var parts)) changes.Add(day, parts = new(StringComparer.Ordinal));
            parts[session] = part;
        }
        foreach (var (session, rows) in sessions)
        {
            var before = _sessions.GetValueOrDefault(session) ?? [];
            var after = Split(session, rows, before);
            if (after.SequenceEqual(before)) continue;
            index ??= _sessions.ToBuilder();
            if (after.Length == 0) index.Remove(session);
            else index[session] = after;
            foreach (var part in before) if (!after.Contains(part)) Change(session, part.Day, null);
            foreach (var part in after) if (!before.Contains(part)) Change(session, part.Day, part);
        }
        if (index is null) return this;

        var days = new List<Day>(_days.Length + changes.Count);
        var next = 0;
        foreach (var (key, parts) in changes)
        {
            while (next < _days.Length && _days[next].Key < key) days.Add(_days[next++]);
            IEnumerable<Part> kept = next < _days.Length && _days[next].Key == key
                ? _days[next++].Parts.Where(part => !parts.ContainsKey(part.Session)) : [];
            Part[] all = [.. kept, .. parts.Values.OfType<Part>()];
            if (all.Length > 0) days.Add(new(key, all));
        }
        while (next < _days.Length) days.Add(_days[next++]);
        return new([.. days], index.ToImmutable());
    }

    /// <summary>The total of [from, to). Only rows of a session that crosses an edge are looked at one by one.</summary>
    public OverviewTotals Between(DateTimeOffset? from, DateTimeOffset to)
    {
        var start = from ?? DateTimeOffset.MinValue;
        var totals = default(OverviewTotals);
        for (var i = FirstDay(start); i < _days.Length && _days[i].First < to; i++)
        {
            var day = _days[i];
            if (day.First >= start && day.Last < to)
            {
                totals.Add(day.Totals);
                continue;
            }
            foreach (var part in day.Parts)
            {
                if (part.First >= start && part.Last < to) totals.Add(part.Totals);
                else foreach (var row in Range(part, start, to)) row.AddTo(ref totals);
            }
        }
        return totals;
    }

    /// <summary>The rows of [from, to), day by day and not further ordered.</summary>
    public IEnumerable<TRow> Rows(DateTimeOffset from, DateTimeOffset to)
    {
        for (var i = FirstDay(from); i < _days.Length && _days[i].First < to; i++)
            foreach (var part in _days[i].Parts)
            {
                var (first, end) = Bounds(part, from, to);
                for (var row = first; row < end; row++) yield return part.Rows[row];
            }
    }

    /// <summary>The time of the newest row before this instant.</summary>
    public DateTimeOffset? LastBefore(DateTimeOffset to)
    {
        for (var i = _days.Length - 1; i >= 0; i--)
        {
            if (_days[i].First >= to) continue;
            if (_days[i].Last < to) return _days[i].Last;
            DateTimeOffset? last = null;
            foreach (var part in _days[i].Parts)
                if (Lower(part.Rows, to) is > 0 and var end && (last is null || part.Rows[end - 1].At > last))
                    last = part.Rows[end - 1].At;
            return last;
        }
        return null;
    }

    private static long Key(DateTimeOffset at) => at.UtcTicks / TimeSpan.TicksPerDay;

    // The first day that may hold a row at or after this instant.
    private int FirstDay(DateTimeOffset at)
    {
        var key = Key(at);
        int low = 0, high = _days.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (_days[middle].Key < key) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static ReadOnlySpan<TRow> Range(Part part, DateTimeOffset from, DateTimeOffset to)
    {
        var (first, end) = Bounds(part, from, to);
        return part.Rows.AsSpan(first, end - first);
    }

    private static (int First, int End) Bounds(Part part, DateTimeOffset from, DateTimeOffset to)
    {
        var first = part.First >= from ? 0 : Lower(part.Rows, from);
        return (first, Math.Max(first, part.Last < to ? part.Rows.Length : Lower(part.Rows, to)));
    }

    // The number of rows before this instant.
    private static int Lower(TRow[] rows, DateTimeOffset at)
    {
        int low = 0, high = rows.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (rows[middle].At < at) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    // A day whose rows are what they were keeps its object, so nothing above it is built again.
    private static Part[] Split(string session, List<TRow> rows, Part[] before)
    {
        var parts = new List<Part>();
        var ordered = CollectionsMarshal.AsSpan(rows);
        for (var i = 1; i < ordered.Length; i++)
            if (ordered[i].At < ordered[i - 1].At)
            {
                ordered = rows.OrderBy(row => row.At).ToArray();
                break;
            }
        for (int start = 0, end; start < ordered.Length; start = end)
        {
            var day = Key(ordered[start].At);
            for (end = start + 1; end < ordered.Length && Key(ordered[end].At) == day; end++) { }
            var slice = ordered[start..end];
            var same = Array.Find(before, part => part.Day == day);
            parts.Add(same is not null && slice.SequenceEqual(same.Rows, null) ? same : new(session, day, slice.ToArray()));
        }
        return [.. parts];
    }
}

/// <summary>
/// Compares two arrays whose owner keeps the objects of everything that did not change. Only references
/// are looked at, so an array of a hundred thousand rows with one new one takes a fraction of a millisecond.
/// </summary>
internal static class OverviewChange
{
    private const int Reach = 16;

    /// <summary>
    /// Afterwards <paramref name="before"/> without what is gone and <paramref name="after"/> without what has
    /// come hold the same objects. Null when they have too little in common for this to be of use.
    /// </summary>
    internal static (List<T> Gone, List<T> Come)? Between<T>(T[] before, T[] after) where T : class
    {
        int i = 0, j = 0, a = before.Length, b = after.Length;
        while (a > 0 && b > 0 && ReferenceEquals(before[a - 1], after[b - 1])) (a, b) = (a - 1, b - 1);
        var most = Math.Max(1_000, after.Length / 8);
        var (gone, come) = (new List<T>(), new List<T>());
        while (i < a && j < b)
        {
            if (ReferenceEquals(before[i], after[j]))
            {
                (i, j) = (i + 1, j + 1);
                continue;
            }
            // Something was put in or taken out here, unless both go on differently: then one replaced the other.
            var step = 1;
            while (step <= Reach && !(j + step < b && ReferenceEquals(before[i], after[j + step]))
                && !(i + step < a && ReferenceEquals(before[i + step], after[j]))) step++;
            if (step > Reach) { gone.Add(before[i++]); come.Add(after[j++]); }
            else if (j + step < b && ReferenceEquals(before[i], after[j + step])) while (step-- > 0) come.Add(after[j++]);
            else while (step-- > 0) gone.Add(before[i++]);
            if (gone.Count + come.Count > most) return null;
        }
        if (gone.Count + come.Count + (a - i) + (b - j) > most) return null;
        while (i < a) gone.Add(before[i++]);
        while (j < b) come.Add(after[j++]);
        return (gone, come);
    }
}

/// <summary>
/// One provider's native rows and the turns they answer for. A reader may hand over plain arrays, or
/// replace the sessions that changed in what it read before. Both describe the same ledger.
/// </summary>
internal sealed class OverviewUsage
{
    private readonly DateTimeOffset _named;
    // Tells two ledgers in a row apart without the later one holding on to the earlier.
    private readonly object _identity = new();
    private object? _basis;
    private string[] _replaced = [];
    private OverviewNativeRow[]? _rows;
    private Dictionary<(string Session, string Turn), OverviewAnchor>? _anchors;
    private OverviewDays<OverviewNativeRow>? _days;
    private ImmutableDictionary<string, Dictionary<string, OverviewAnchor>>? _turns;

    internal OverviewUsage(OverviewNativeRow[] rows, Dictionary<(string Session, string Turn), OverviewAnchor> anchors)
    {
        _rows = rows;
        _anchors = anchors;
    }

    private OverviewUsage(OverviewDays<OverviewNativeRow> days,
        ImmutableDictionary<string, Dictionary<string, OverviewAnchor>> turns, DateTimeOffset named)
    {
        _days = days;
        _turns = turns;
        _named = named;
    }

    /// <summary>A ledger without rows, whose rows will name their model only from this instant on.</summary>
    internal static OverviewUsage None(DateTimeOffset named) =>
        new(OverviewDays<OverviewNativeRow>.Empty, ImmutableDictionary.Create<string, Dictionary<string, OverviewAnchor>>(StringComparer.Ordinal), named);

    // Do not cache flat _rows/_anchors once _days/_turns is canonical: keeping
    // both representations pins a full duplicate copy of every native row and
    // anchor dictionary for the lifetime of the overview ledger.
    internal OverviewNativeRow[] Rows =>
        Volatile.Read(ref _rows) ?? Volatile.Read(ref _days)!.ToArray();

    internal Dictionary<(string Session, string Turn), OverviewAnchor> Anchors =>
        Volatile.Read(ref _anchors) ?? BuildAnchors(Volatile.Read(ref _turns)!);

    /// <param name="previous">What the same reader handed over before. Rows it kept are not looked at again.</param>
    internal OverviewDays<OverviewNativeRow> Days(OverviewUsage? previous = null)
    {
        var existing = Volatile.Read(ref _days);
        if (existing is not null) return existing;
        var rows = Volatile.Read(ref _rows);
        if (rows is null) return Volatile.Read(ref _days)!;
        var built = previous is not null && Volatile.Read(ref previous._days) is { } prevDays
            ? prevDays.DiffReplace(rows, static row => row.Session ?? "")
            : BySession(rows);
        var kept = Keep(ref _days, built);
        Volatile.Write(ref _rows, null);
        return kept;
    }

    /// <summary>The turns of every session; a session that was not read again keeps its object.</summary>
    internal ImmutableDictionary<string, Dictionary<string, OverviewAnchor>> Turns
    {
        get
        {
            var existing = Volatile.Read(ref _turns);
            if (existing is not null) return existing;
            var anchors = Volatile.Read(ref _anchors);
            if (anchors is null) return Volatile.Read(ref _turns)!;
            var kept = Keep(ref _turns, BySession(anchors));
            Volatile.Write(ref _anchors, null);
            return kept;
        }
    }

    /// <summary>
    /// Afterwards every given session consists of exactly these rows and turns. Rows older than
    /// <paramref name="named"/> no longer name their model, as in a ledger that is read from the start.
    /// </summary>
    internal OverviewUsage Replace(Dictionary<string, List<OverviewNativeRow>> rows,
        Dictionary<string, Dictionary<string, OverviewAnchor>> turns, DateTimeOffset named)
    {
        var days = Days();
        var aged = days.Rows(_named, named).Where(row => row.Model is not null && !rows.ContainsKey(row.Session ?? ""))
            .Select(row => row.Session ?? "").ToHashSet(StringComparer.Ordinal);
        foreach (var session in aged)
            rows.Add(session, days.Of(session)
                .Select(row => row.At < named && row.Model is not null ? row with { Model = null } : row).ToList());
        var next = Turns.ToBuilder();
        foreach (var session in rows.Keys)
            if (!aged.Contains(session) && !turns.ContainsKey(session)) next.Remove(session);
        foreach (var (session, of) in turns) next[session] = of;
        return new(days.Replace(rows), next.ToImmutable(), named) { _basis = _identity, _replaced = [.. rows.Keys.Union(turns.Keys)] };
    }

    /// <summary>The sessions replaced since this ledger, or null when this one was not made from it directly.</summary>
    internal IReadOnlyCollection<string>? ChangedSince(OverviewUsage previous) =>
        ReferenceEquals(_basis, previous._identity) ? _replaced : null;

    private static T Keep<T>(ref T? field, T value) where T : class => Interlocked.CompareExchange(ref field, value, null) ?? value;

    private static OverviewDays<OverviewNativeRow> BySession(OverviewNativeRow[] rows)
    {
        var sessions = new Dictionary<string, List<OverviewNativeRow>>(StringComparer.Ordinal);
        foreach (var row in rows) Session(sessions, row).Add(row);
        return OverviewDays<OverviewNativeRow>.Empty.Replace(sessions);
    }

    private static ImmutableDictionary<string, Dictionary<string, OverviewAnchor>> BySession(
        Dictionary<(string Session, string Turn), OverviewAnchor> anchors)
    {
        var sessions = new Dictionary<string, Dictionary<string, OverviewAnchor>>(StringComparer.Ordinal);
        foreach (var (key, anchor) in anchors)
        {
            if (!sessions.TryGetValue(key.Session, out var turns)) sessions.Add(key.Session, turns = new(StringComparer.Ordinal));
            turns.Add(key.Turn, anchor);
        }
        return sessions.ToImmutableDictionary(StringComparer.Ordinal);
    }

    private static Dictionary<(string Session, string Turn), OverviewAnchor> BuildAnchors(
        ImmutableDictionary<string, Dictionary<string, OverviewAnchor>> turns) =>
        turns.SelectMany(session => session.Value.Select(turn => ((session.Key, turn.Key), turn.Value)))
            .ToDictionary(pair => pair.Item1, pair => pair.Value);

    private static List<OverviewNativeRow> Session(Dictionary<string, List<OverviewNativeRow>> sessions, OverviewNativeRow row)
    {
        ref var rows = ref CollectionsMarshal.GetValueRefOrAddDefault(sessions, row.Session ?? "", out _);
        return rows ??= [];
    }
}
