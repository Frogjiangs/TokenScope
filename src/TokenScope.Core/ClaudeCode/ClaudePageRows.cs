using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace TokenScope.Core.ClaudeCode;

/// <summary>A few thousand words stand on hundreds of thousands of rows. A row keeps the number of its word.</summary>
internal sealed class ClaudePageWords
{
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _folded = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Text, int Folded)> _words = [];

    /// <summary>The order of the database, which compares texts byte by byte.</summary>
    public static readonly Comparer<string> Bytes = Comparer<string>.Create(static (a, b) =>
        Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b)));

    public int Count => _words.Count;
    public string this[int number] => _words[number].Text;

    /// <summary>The same number for words that differ only in case.</summary>
    public int Folded(int number) => _words[number].Folded;

    public int Number(string text)
    {
        if (_numbers.TryGetValue(text, out var number)) return number;
        _numbers.Add(text, number = _words.Count);
        _folded.TryAdd(text, number);
        _words.Add((text, _folded[text]));
        return number;
    }

    public int Find(string text) => _numbers.GetValueOrDefault(text, -1);
}

/// <summary>One stored response as the Claude page counts it. Seventy-two bytes for each of the last weeks.</summary>
[StructLayout(LayoutKind.Sequential)]
internal record struct ClaudePageRow
{
    public long At;
    public decimal Cost;
    public int Row, Session;
    /// <summary>Where it was written, or -1.</summary>
    public int Project, Folder;
    public int Input, Output, Write5m, Write1h, Read;
    public short Model, Account;
    public byte Evidence;
    public bool Priced, Sidechain;

    public readonly long Write => (long)Write5m + Write1h;
    public readonly long Tokens => Input + Output + Write + Read;
}

/// <summary>
/// The sum of a column the way SQLite adds it up, one row after the other with the lost part kept beside it.
/// That makes it the nearest number to the exact sum, whatever the order of the rows.
/// </summary>
internal struct ClaudePageCost
{
    private double _sum, _lost;

    public void Add(double value)
    {
        var next = _sum + value;
        _lost += Math.Abs(_sum) > Math.Abs(value) ? _sum - next + value : value - next + _sum;
        _sum = next;
    }

    public readonly decimal Value => (decimal)(double.IsFinite(_lost) ? _sum + _lost : _sum);
}

/// <summary>
/// What has been used since the first response, for each account, each kind of evidence and each conversation. Rows count
/// in the order of their numbers. The newest stay apart as they are, because a response can still be completed or find its
/// account: in the ledger of the first two months that never reached further back than the last seventy-five rows.
/// </summary>
/// <param name="apart">At least so many of the newest rows are kept apart, and at most twice as many.</param>
internal sealed class ClaudePageHistory(int apart, ClaudePageWords folders)
{
    /// <summary>A response with its cost as it is stored, before it is rounded to a decimal.</summary>
    internal readonly record struct Piece(ClaudePageRow Row, double Cost);

    internal class Part
    {
        public long Messages, Subagents, Input, Output, Write, Read;
        public ClaudePageCost Cost;
        public long First = long.MaxValue, Last = long.MinValue;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public virtual void Add(in Piece piece)
        {
            var row = piece.Row;
            Messages++;
            if (row.Sidechain) Subagents++;
            Input += row.Input;
            Output += row.Output;
            Write += row.Write;
            Read += row.Read;
            if (row.Priced) Cost.Add(piece.Cost);
            First = Math.Min(First, row.At);
            Last = Math.Max(Last, row.At);
        }

        public virtual Part Copy() => (Part)MemberwiseClone();
    }

    /// <summary>Also counts the conversations.</summary>
    internal sealed class Whole : Part
    {
        public HashSet<int> Sessions { get; private set; } = [];

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public override void Add(in Piece piece)
        {
            base.Add(piece);
            Sessions.Add(piece.Row.Session);
        }

        public override Whole Copy()
        {
            var copy = (Whole)MemberwiseClone();
            copy.Sessions = [.. Sessions];
            return copy;
        }
    }

    /// <summary>One conversation, or the part one account has in it.</summary>
    internal sealed class Conversation(ClaudePageWords folders) : Part
    {
        public int Project { get; private set; } = -1;
        public int Folder { get; private set; } = -1;
        /// <summary>Each with the response it first appears in.</summary>
        public List<(int Name, long At, int Row)> Models { get; private set; } = [];
        public List<(int Name, long At, int Row)> Accounts { get; private set; } = [];
        public List<(int Name, long At, int Row)> Evidence { get; private set; } = [];

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public override void Add(in Piece piece)
        {
            base.Add(piece);
            var row = piece.Row;
            (Project, Folder) = (Greater(Project, row.Project), Greater(Folder, row.Folder));
            Note(Models, row.Model, row);
            Note(Accounts, row.Account, row);
            Note(Evidence, row.Evidence, row);
        }

        private int Greater(int one, int other) => other < 0 || other == one ? one
            : one < 0 || ClaudePageWords.Bytes.Compare(folders[other], folders[one]) > 0 ? other : one;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Note(List<(int Name, long At, int Row)> names, int name, in ClaudePageRow row)
        {
            var place = names.Count - 1;
            while (place >= 0 && names[place].Name != name) place--;
            if (place < 0) names.Add((name, row.At, row.Row));
            else if ((row.At, row.Row).CompareTo((names[place].At, names[place].Row)) < 0) names[place] = (name, row.At, row.Row);
        }

        public override Conversation Copy()
        {
            var copy = (Conversation)MemberwiseClone();
            (copy.Models, copy.Accounts, copy.Evidence) = ([.. Models], [.. Accounts], [.. Evidence]);
            return copy;
        }
    }

    // By account and evidence; by account; everything; by conversation, of everybody and of each account.
    private readonly Dictionary<int, Part> _parts = [];
    private readonly Dictionary<int, Whole> _accounts = [];
    private readonly Whole _all = new();
    private readonly Dictionary<(int Session, int? Account), Conversation> _conversations = [];
    private readonly List<Piece> _newest = [];

    /// <summary>Everything up to this row number is added up for good.</summary>
    public long SettledRow { get; private set; } = long.MinValue;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Add(in Piece row)
    {
        _newest.Add(row);
        if (_newest.Count < 2 * apart) return;
        var rows = CollectionsMarshal.AsSpan(_newest)[..apart];
        // Most rows belong where the one before them does.
        var (session, both) = (-1, -1);
        Part[] parts = [];
        foreach (ref readonly var old in rows)
        {
            if (session != old.Row.Session || both != Both(old))
            {
                (session, both) = (old.Row.Session, Both(old));
                parts = [At(_parts, both), At(_accounts, old.Row.Account), _all, At(_conversations, (session, null)), At(_conversations, (session, old.Row.Account))];
            }
            foreach (var part in parts) part.Add(old);
        }
        SettledRow = rows[^1].Row.Row;
        _newest.RemoveRange(0, apart);
    }

    private bool Find(long number, out int place)
    {
        var rows = CollectionsMarshal.AsSpan(_newest);
        int low = 0, high = rows.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (rows[middle].Row.Row < number) low = middle + 1;
            else high = middle;
        }
        place = low;
        return low < rows.Length && rows[low].Row.Row == number;
    }

    /// <summary>One of the newest rows.</summary>
    public bool TryFind(long number, out Piece piece)
    {
        var there = Find(number, out var place);
        piece = there ? _newest[place] : default;
        return there;
    }

    /// <summary>Puts a row in the place of what it was. Only for one that has not been added up yet.</summary>
    public void Replace(long number, in Piece? row)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(number, SettledRow);
        var there = Find(number, out var place);
        if (there && row is { } next) _newest[place] = next;
        else if (there) _newest.RemoveAt(place);
        else if (row is { } added) _newest.Insert(place, added);
    }

    /// <summary>All rows of one account, or of everybody when it is null.</summary>
    public Whole Of(int? account)
    {
        var part = (account is { } one ? _accounts.GetValueOrDefault(one) : _all)?.Copy() ?? new();
        foreach (ref readonly var row in CollectionsMarshal.AsSpan(_newest))
            if (account is null || row.Row.Account == account) part.Add(row);
        return part;
    }

    /// <summary>Every conversation, or those with this account. None of them may be changed.</summary>
    public IEnumerable<(int Session, Conversation Part)> Conversations(int? account)
    {
        var latest = new Dictionary<int, Conversation>();
        foreach (var row in _newest)
        {
            if (account is not null && row.Row.Account != account) continue;
            if (!latest.TryGetValue(row.Row.Session, out var part))
                latest.Add(row.Row.Session, part = _conversations.GetValueOrDefault((row.Row.Session, account))?.Copy() ?? new(folders));
            part.Add(row);
        }
        return _conversations.Where(part => part.Key.Account == account && !latest.ContainsKey(part.Key.Session))
            .Select(static part => (part.Key.Session, part.Value))
            .Concat(latest.Select(static part => (part.Key, part.Value)));
    }

    public List<(short Account, byte Evidence, long Messages, long Tokens, decimal Cost)> Parts()
    {
        var parts = _parts.ToDictionary(part => part.Key, part => part.Value.Copy());
        foreach (ref readonly var row in CollectionsMarshal.AsSpan(_newest)) At(parts, Both(row)).Add(row);
        return [.. parts.Select(part => ((short)(part.Key >> 8), (byte)part.Key, part.Value.Messages,
            part.Value.Input + part.Value.Output + part.Value.Write + part.Value.Read, part.Value.Cost.Value))];
    }

    private static int Both(in Piece row) => row.Row.Account << 8 | row.Row.Evidence;

    private static TPart At<TPart>(Dictionary<int, TPart> parts, int key) where TPart : Part, new()
    {
        ref var part = ref CollectionsMarshal.GetValueRefOrAddDefault(parts, key, out _);
        return part ??= new();
    }

    private Conversation At(Dictionary<(int Session, int? Account), Conversation> parts, (int Session, int? Account) key)
    {
        ref var part = ref CollectionsMarshal.GetValueRefOrAddDefault(parts, key, out _);
        return part ??= new(folders);
    }
}

/// <summary>The responses of the last weeks by time, and by row number within one instant: the order of the time index.</summary>
/// <remarks>A whole read comes by row number. Its rows are put one after the other until <see cref="Sort"/> is called.</remarks>
internal sealed class ClaudePageRows(long expected)
{
    private ClaudePageRow[] _rows = new ClaudePageRow[Math.Clamp(expected, 1_024, 10_000_000)];
    private int _start, _end;
    private bool _sorted;

    public int Count => _end - _start;
    public ReadOnlySpan<ClaudePageRow> All => _rows.AsSpan(_start.._end);

    /// <summary>How many rows are earlier than this instant.</summary>
    public int Place(long at) => Place(at, int.MinValue) - _start;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Add(in ClaudePageRow row)
    {
        var place = _sorted ? Place(row.At, row.Row) : _end;
        if (_end == _rows.Length)
        {
            // What was dropped at the old end makes room. Otherwise there is some for the next weeks.
            var rows = _start > _rows.Length / 8 ? _rows : new ClaudePageRow[Count + Count / 4];
            All.CopyTo(rows);
            (place, _end, _start, _rows) = (place - _start, Count, 0, rows);
        }
        Array.Copy(_rows, place, _rows, place + 1, _end - place);
        _rows[place] = row;
        _end++;
    }

    public void Sort()
    {
        _rows.AsSpan(_start.._end).Sort(static (a, b) => a.At != b.At ? a.At.CompareTo(b.At) : a.Row.CompareTo(b.Row));
        _sorted = true;
    }

    public void Replace(long at, int number, in ClaudePageRow? row)
    {
        var place = Place(at, number);
        if (place < _end && _rows[place].At == at && _rows[place].Row == number)
        {
            if (row is { } next && next.At == at)
            {
                _rows[place] = next;
                return;
            }
            Array.Copy(_rows, place + 1, _rows, place, _end - place - 1);
            _end--;
        }
        if (row is { } added) Add(added);
    }

    public bool TryFind(long at, int number, out ClaudePageRow row)
    {
        var place = Place(at, number);
        var there = place < _end && _rows[place].At == at && _rows[place].Row == number;
        row = there ? _rows[place] : default;
        return there;
    }

    public void DropBefore(long at) => _start = Place(at, int.MinValue);

    private int Place(long at, int number)
    {
        int low = _start, high = _end;
        while (low < high)
        {
            var middle = (int)(((uint)low + (uint)high) / 2);
            ref readonly var row = ref _rows[middle];
            if (row.At < at || row.At == at && row.Row < number) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}
