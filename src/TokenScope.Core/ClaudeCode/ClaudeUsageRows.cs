using System.Runtime.InteropServices;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// The responses a Claude answer is added up from, by time. Either they were read for this answer
/// (<see cref="LoadedClaudeRows"/>), or they are kept in memory (<see cref="KeptClaudeRows"/>). Both give the same
/// numbers to the last digit, and list what they group in the order it first appears. <see cref="ClaudeRowsWithSide"/>
/// puts the side calls on top of either.
/// </summary>
internal abstract class ClaudeUsageRows
{
    /// <summary>These without the side calls.</summary>
    public virtual ClaudeUsageRows Responses => this;

    /// <summary>From one instant on and before another one, or up to and including it.</summary>
    public abstract ClaudeUsageRows Between(DateTimeOffset from, DateTimeOffset? to = null, bool through = false);

    /// <summary>What one account of the API used. Everybody without one is null.</summary>
    public abstract ClaudeUsageRows Of(string? account);
    public abstract IReadOnlyList<(string Key, ClaudeUsageRows Rows)> ByAccount();

    public abstract ClaudeUsageTotals Totals();
    /// <summary>By the name the price card knows. A pinned version counts with its model.</summary>
    public abstract IReadOnlyList<(string Model, ClaudeUsageTotals Totals)> ByModel();
    public abstract IReadOnlyList<(string Evidence, ClaudeUsageTotals Totals)> ByEvidence();

    public abstract ClaudeExactTotals? Exact();
    /// <summary>By the name each response was stored with.</summary>
    public abstract IReadOnlyList<(string Model, ClaudeExactTotals Totals)> ExactByModel();

    /// <summary>Of each model: all tokens, the cost when every response has one, and in how many slices of time it was used.</summary>
    public abstract IReadOnlyList<(string Model, long Tokens, decimal? Cost, int Slots)> Pace(TimeSpan slot);
    public abstract IReadOnlyList<(string Model, long Tokens, decimal Cost, IReadOnlyList<(long Slot, long Tokens, decimal Cost, long Messages)> Slots)>
        Series(TimeSpan slot);

    /// <summary>When each of them was written, the earliest first.</summary>
    public abstract IEnumerable<DateTimeOffset> Times();
    public abstract ClaudeSpend Spend();
}

/// <summary>What some responses used together. First and last are only meaningful when there is one.</summary>
internal sealed record ClaudeSpend(int Messages, DateTimeOffset First, DateTimeOffset Last, long Tokens, decimal Cost,
    IReadOnlyList<(string Model, long Tokens, decimal Cost)> Models);

/// <summary>The whole calculation over rows as they are stored. What is kept in memory has to agree with it.</summary>
internal sealed class LoadedClaudeRows(IReadOnlyList<ClaudeMessageRow> rows, IReadOnlyDictionary<string, string> accountKeys)
    : ClaudeUsageRows
{
    private LoadedClaudeRows With(IEnumerable<ClaudeMessageRow> selected) => new(selected.ToArray(), accountKeys);
    private string Key(ClaudeMessageRow row) => ClaudeCodeAnalyticsService.ApiAccountKey(row.AccountHash, accountKeys);
    private static string Model(ClaudeMessageRow row) => ClaudeModelPricing.NormalizeModel(row.Model);

    public override ClaudeUsageRows Between(DateTimeOffset from, DateTimeOffset? to = null, bool through = false) =>
        With(rows.Where(row => row.ObservedAt >= from
            && (to is not { } end || (through ? row.ObservedAt <= end : row.ObservedAt < end))));

    public override ClaudeUsageRows Of(string? account) => account is null ? this : With(rows.Where(row => Key(row) == account));

    public override IReadOnlyList<(string Key, ClaudeUsageRows Rows)> ByAccount() =>
        rows.GroupBy(Key, StringComparer.Ordinal).Select(group => (group.Key, (ClaudeUsageRows)With(group))).ToArray();

    public override ClaudeUsageTotals Totals() => Totals(rows);

    public override IReadOnlyList<(string Model, ClaudeUsageTotals Totals)> ByModel() =>
        rows.GroupBy(Model).Select(group => (group.Key, Totals(group.ToArray()))).ToArray();

    public override IReadOnlyList<(string Evidence, ClaudeUsageTotals Totals)> ByEvidence() =>
        rows.GroupBy(static row => row.AttributionEvidence ?? ClaudeCodeStore.EvidencePending, StringComparer.Ordinal)
            .Select(group => (group.Key, Totals(group.ToArray()))).ToArray();

    private static ClaudeUsageTotals Totals(IReadOnlyList<ClaudeMessageRow> rows)
    {
        long input = 0, output = 0, write = 0, read = 0;
        decimal cost = 0;
        foreach (var row in rows)
        {
            input += row.InputTokens;
            output += row.OutputTokens;
            write += row.CacheWriteTokens;
            read += row.CacheReadTokens;
            cost += row.CostUsd ?? 0;
        }

        return new ClaudeUsageTotals(
            rows.Count,
            rows.Select(static row => row.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).LongCount(),
            input,
            output,
            write,
            read,
            input + output + write + read,
            cost);
    }

    public override ClaudeExactTotals? Exact() => Exact(rows);

    public override IReadOnlyList<(string Model, ClaudeExactTotals Totals)> ExactByModel() =>
        rows.GroupBy(static row => row.Model, StringComparer.Ordinal).Select(group => (group.Key, Exact(group)!)).ToArray();

    private static ClaudeExactTotals? Exact(IEnumerable<ClaudeMessageRow> rows)
    {
        long count = 0, input = 0, output = 0, write5m = 0, write1h = 0, read = 0;
        long subagentCount = 0, subagentTokens = 0;
        foreach (var row in rows)
        {
            count++;
            input += row.InputTokens;
            output += row.OutputTokens;
            write5m += row.CacheWrite5mTokens;
            write1h += row.CacheWrite1hTokens;
            read += row.CacheReadTokens;
            if (row.IsSidechain)
            {
                subagentCount++;
                subagentTokens += row.TotalTokens;
            }
        }

        return count == 0 ? null : new ClaudeExactTotals(
            count, input, output, write5m, write1h, read, subagentCount, subagentTokens);
    }

    public override IReadOnlyList<(string Model, long Tokens, decimal? Cost, int Slots)> Pace(TimeSpan slot) =>
        rows.GroupBy(Model).Select(group => (group.Key, group.Sum(static row => row.TotalTokens),
            group.All(static row => row.CostUsd.HasValue) ? group.Sum(static row => row.CostUsd) : null,
            group.Select(row => row.ObservedAt.UtcTicks / slot.Ticks).Distinct().Count())).ToArray();

    public override IReadOnlyList<(string Model, long Tokens, decimal Cost, IReadOnlyList<(long Slot, long Tokens, decimal Cost, long Messages)> Slots)>
        Series(TimeSpan slot) =>
        rows.GroupBy(Model).Select(group => (group.Key, group.Sum(static row => row.TotalTokens),
            group.Sum(static row => row.CostUsd ?? 0),
            (IReadOnlyList<(long, long, decimal, long)>)group.GroupBy(row => row.ObservedAt.UtcTicks / slot.Ticks)
                .OrderBy(static bucket => bucket.Key)
                .Select(static bucket => (bucket.Key, bucket.Sum(static row => row.TotalTokens),
                    bucket.Sum(static row => row.CostUsd ?? 0), bucket.LongCount())).ToArray())).ToArray();

    public override IEnumerable<DateTimeOffset> Times() => rows.Select(static row => row.ObservedAt).Order();

    public override ClaudeSpend Spend() => new(rows.Count,
        rows.Count == 0 ? default : rows.Min(static row => row.ObservedAt), rows.Count == 0 ? default : rows.Max(static row => row.ObservedAt),
        rows.Sum(static row => row.TotalTokens), rows.Sum(static row => row.CostUsd ?? 0),
        rows.GroupBy(Model).Select(static group => (group.Key, group.Sum(static row => row.TotalTokens),
            group.Sum(static row => row.CostUsd ?? 0))).ToArray());
}

/// <summary>The words of the kept rows, and which account of the API each stored account is.</summary>
internal sealed class ClaudePageNames
{
    public readonly ClaudePageWords Sessions = new(), Models = new(), Accounts = new(), Evidence = new(), Folders = new();
    private readonly List<int> _normalized = [];
    private readonly List<string> _families = [];

    /// <summary>The models under the name of the price card.</summary>
    public (List<int> Of, List<string> Names) Families()
    {
        for (var model = _normalized.Count; model < Models.Count; model++)
        {
            var name = ClaudeModelPricing.NormalizeModel(Models[model]);
            var number = _families.IndexOf(name);
            if (number < 0)
            {
                number = _families.Count;
                _families.Add(name);
            }
            _normalized.Add(number);
        }
        return (_normalized, _families);
    }
}

/// <summary>
/// The same numbers from the rows that are kept. Only valid while <see cref="ClaudePageBook"/> is held: a new response
/// moves the rows underneath.
/// </summary>
internal sealed class KeptClaudeRows : ClaudeUsageRows
{
    /// <summary>Accounts of the API, and which of them the stored account with this number is.</summary>
    private sealed record Keys(string[] Of, bool[]? Chosen);

    private readonly ClaudePageRows _rows;
    private readonly ClaudePageNames _names;
    private readonly int _first, _end;
    private readonly Keys _keys;

    public KeptClaudeRows(ClaudePageRows rows, ClaudePageNames names, IReadOnlyDictionary<string, string> accountKeys)
        : this(rows, names, 0, rows.Count, new Keys(new string[names.Accounts.Count], null))
    {
        for (var number = 0; number < _keys.Of.Length; number++)
            _keys.Of[number] = ClaudeCodeAnalyticsService.ApiAccountKey(names.Accounts[number], accountKeys);
    }

    private KeptClaudeRows(ClaudePageRows rows, ClaudePageNames names, int first, int end, Keys keys) =>
        (_rows, _names, _first, _end, _keys) = (rows, names, first, Math.Max(first, end), keys);

    private ReadOnlySpan<ClaudePageRow> Rows => _rows.All[_first.._end];
    private bool Has(in ClaudePageRow row) => _keys.Chosen is not { } chosen || chosen[row.Account];

    public override KeptClaudeRows Between(DateTimeOffset from, DateTimeOffset? to = null, bool through = false) =>
        new(_rows, _names, Math.Clamp(_rows.Place(from.UtcTicks), _first, _end),
            to is { } end ? Math.Clamp(_rows.Place(end.UtcTicks + (through ? 1 : 0)), _first, _end) : _end, _keys);

    public override KeptClaudeRows Of(string? account) => account is null ? this
        : new(_rows, _names, _first, _end, _keys with { Chosen = Array.ConvertAll(_keys.Of, key => key == account) });

    /// <summary>The rows with this very account in the ledger, whatever the API calls it.</summary>
    public KeptClaudeRows Stored(string account)
    {
        var chosen = new bool[_keys.Of.Length];
        if (_names.Accounts.Find(account) is >= 0 and var number) chosen[number] = true;
        return new(_rows, _names, _first, _end, _keys with { Chosen = chosen });
    }

    public override IReadOnlyList<(string Key, ClaudeUsageRows Rows)> ByAccount()
    {
        var seen = new bool[_keys.Of.Length];
        var order = new List<string>();
        foreach (ref readonly var row in Rows)
        {
            if (seen[row.Account] || !Has(row)) continue;
            seen[row.Account] = true;
            if (!order.Contains(_keys.Of[row.Account])) order.Add(_keys.Of[row.Account]);
        }
        return order.Select(key => (key, (ClaudeUsageRows)Of(key))).ToArray();
    }

    private sealed class Sum(int sessions)
    {
        // One bit for each conversation. Two spellings of one conversation share theirs.
        private readonly ulong[] _seen = new ulong[(sessions + 63) / 64];
        private long _messages, _sessions, _input, _output, _write, _read;
        private decimal _cost;

        public void Add(in ClaudePageRow row, int session)
        {
            _messages++;
            _input += row.Input;
            _output += row.Output;
            _write += row.Write;
            _read += row.Read;
            if (row.Priced) _cost += row.Cost;
            ref var bits = ref _seen[session >> 6];
            var bit = 1UL << session;
            if ((bits & bit) == 0) _sessions++;
            bits |= bit;
        }

        public ClaudeUsageTotals Totals => new(_messages, _sessions, _input, _output, _write, _read,
            _input + _output + _write + _read, _cost);
    }

    private sealed class ExactSum
    {
        private long _count, _input, _output, _write5m, _write1h, _read, _side, _sideTokens;

        public void Add(in ClaudePageRow row)
        {
            _count++;
            _input += row.Input;
            _output += row.Output;
            _write5m += row.Write5m;
            _write1h += row.Write1h;
            _read += row.Read;
            if (!row.Sidechain) return;
            _side++;
            _sideTokens += row.Tokens;
        }

        public ClaudeExactTotals? Totals => _count == 0 ? null : new(_count, _input, _output, _write5m, _write1h, _read, _side, _sideTokens);
    }

    public override ClaudeUsageTotals Totals()
    {
        var sum = new Sum(_names.Sessions.Count);
        foreach (ref readonly var row in Rows) if (Has(row)) sum.Add(row, _names.Sessions.Folded(row.Session));
        return sum.Totals;
    }

    public override IReadOnlyList<(string Model, ClaudeUsageTotals Totals)> ByModel()
    {
        var (families, names) = _names.Families();
        var of = CollectionsMarshal.AsSpan(families);
        var sums = new Sum?[names.Count];
        var order = new List<int>();
        foreach (ref readonly var row in Rows)
        {
            if (!Has(row)) continue;
            ref var sum = ref sums[of[row.Model]];
            if (sum is null)
            {
                sum = new(_names.Sessions.Count);
                order.Add(of[row.Model]);
            }
            sum.Add(row, _names.Sessions.Folded(row.Session));
        }
        return order.Select(model => (names[model], sums[model]!.Totals)).ToArray();
    }

    public override IReadOnlyList<(string Evidence, ClaudeUsageTotals Totals)> ByEvidence()
    {
        var sums = new Sum?[_names.Evidence.Count];
        var order = new List<int>();
        foreach (ref readonly var row in Rows)
        {
            if (!Has(row)) continue;
            ref var sum = ref sums[row.Evidence];
            if (sum is null)
            {
                sum = new(_names.Sessions.Count);
                order.Add(row.Evidence);
            }
            sum.Add(row, _names.Sessions.Folded(row.Session));
        }
        return order.Select(evidence => (_names.Evidence[evidence], sums[evidence]!.Totals)).ToArray();
    }

    public override ClaudeExactTotals? Exact()
    {
        var sum = new ExactSum();
        foreach (ref readonly var row in Rows) if (Has(row)) sum.Add(row);
        return sum.Totals;
    }

    public override IReadOnlyList<(string Model, ClaudeExactTotals Totals)> ExactByModel()
    {
        var sums = new ExactSum?[_names.Models.Count];
        var order = new List<int>();
        foreach (ref readonly var row in Rows)
        {
            if (!Has(row)) continue;
            ref var sum = ref sums[row.Model];
            if (sum is null)
            {
                sum = new();
                order.Add(row.Model);
            }
            sum.Add(row);
        }
        return order.Select(model => (_names.Models[model], sums[model]!.Totals!)).ToArray();
    }

    private sealed class Line
    {
        public long Tokens;
        public decimal Cost;
        public bool Unpriced;
        public readonly List<(long Slot, long Tokens, decimal Cost, long Messages)> Slots = [];
    }

    // The rows come by time, so a slice of time is over when the next one begins.
    private (List<int> Order, Line?[] Lines, List<string> Names) Lines(TimeSpan slot)
    {
        var (families, names) = _names.Families();
        var of = CollectionsMarshal.AsSpan(families);
        var lines = new Line?[names.Count];
        var order = new List<int>();
        foreach (ref readonly var row in Rows)
        {
            if (!Has(row)) continue;
            ref var line = ref lines[of[row.Model]];
            if (line is null)
            {
                line = new();
                order.Add(of[row.Model]);
            }
            var cost = row.Priced ? row.Cost : 0m;
            line.Tokens += row.Tokens;
            line.Cost += cost;
            line.Unpriced |= !row.Priced;
            var at = row.At / slot.Ticks;
            if (line.Slots.Count == 0 || line.Slots[^1].Slot != at) line.Slots.Add((at, row.Tokens, cost, 1));
            else
            {
                ref var last = ref CollectionsMarshal.AsSpan(line.Slots)[^1];
                last = (at, last.Tokens + row.Tokens, last.Cost + cost, last.Messages + 1);
            }
        }
        return (order, lines, names);
    }

    public override IReadOnlyList<(string Model, long Tokens, decimal? Cost, int Slots)> Pace(TimeSpan slot)
    {
        var (order, lines, names) = Lines(slot);
        return order.Select(model => (names[model], lines[model]!.Tokens,
            lines[model]!.Unpriced ? (decimal?)null : lines[model]!.Cost, lines[model]!.Slots.Count)).ToArray();
    }

    public override IReadOnlyList<(string Model, long Tokens, decimal Cost, IReadOnlyList<(long Slot, long Tokens, decimal Cost, long Messages)> Slots)>
        Series(TimeSpan slot)
    {
        var (order, lines, names) = Lines(slot);
        return order.Select(model => (names[model], lines[model]!.Tokens, lines[model]!.Cost,
            (IReadOnlyList<(long, long, decimal, long)>)lines[model]!.Slots)).ToArray();
    }

    public override IEnumerable<DateTimeOffset> Times()
    {
        for (var place = _first; place < _end; place++)
            if (Has(_rows.All[place])) yield return new(_rows.All[place].At, TimeSpan.Zero);
    }

    public override ClaudeSpend Spend()
    {
        var (families, names) = _names.Families();
        var used = new (long Tokens, decimal Cost, bool Seen)[names.Count];
        var order = new List<int>();
        var (count, first, last, tokens, cost) = (0, 0L, 0L, 0L, 0m);
        foreach (ref readonly var row in Rows)
        {
            if (!Has(row)) continue;
            if (count++ == 0) first = row.At;
            last = row.At;
            var spent = row.Priced ? row.Cost : 0m;
            tokens += row.Tokens;
            cost += spent;
            ref var model = ref used[families[row.Model]];
            if (!model.Seen) order.Add(families[row.Model]);
            model = (model.Tokens + row.Tokens, model.Cost + spent, true);
        }
        return new(count, new(first, TimeSpan.Zero), new(last, TimeSpan.Zero), tokens, cost,
            order.Select(model => (names[model], used[model].Tokens, used[model].Cost)).ToArray());
    }
}

/// <summary>
/// The responses together with what side calls used. Those are no responses: they add Tokens and cost, but no messages and
/// no conversations. A call of an unknown moment is in every amount, but in no slice of time.
/// </summary>
internal sealed class ClaudeRowsWithSide : ClaudeUsageRows
{
    /// <summary>What a side call is counted under where responses are told apart by their evidence.</summary>
    internal const string Evidence = "side-call";

    private readonly ClaudeUsageRows _rows;
    private readonly ArraySegment<ClaudeSideRow> _side;
    private readonly IReadOnlyDictionary<string, string> _accountKeys;

    private ClaudeRowsWithSide(ClaudeUsageRows rows, ArraySegment<ClaudeSideRow> side, IReadOnlyDictionary<string, string> accountKeys) =>
        (_rows, _side, _accountKeys) = (rows, side, accountKeys);

    public override ClaudeUsageRows Responses => _rows;

    /// <param name="side">By time.</param>
    public static ClaudeUsageRows Of(ClaudeUsageRows rows, ArraySegment<ClaudeSideRow> side, IReadOnlyDictionary<string, string> accountKeys) =>
        side.Count == 0 ? rows : new ClaudeRowsWithSide(rows, side, accountKeys);

    private string Key(ClaudeSideRow row) => ClaudeCodeAnalyticsService.ApiAccountKey(row.Account, _accountKeys);

    public override ClaudeUsageRows Between(DateTimeOffset from, DateTimeOffset? to = null, bool through = false) =>
        Of(_rows.Between(from, to, through), ClaudeSideRows.Between(_side, from,
            to is not { } end ? DateTimeOffset.MaxValue : through ? end.AddTicks(1) : end), _accountKeys);

    public override ClaudeUsageRows Of(string? account) => account is null ? this
        : Of(_rows.Of(account), _side.Where(row => Key(row) == account).ToArray(), _accountKeys);

    public override IReadOnlyList<(string Key, ClaudeUsageRows Rows)> ByAccount() =>
        _rows.ByAccount().Select(static group => group.Key).Concat(_side.Select(Key)).Distinct(StringComparer.Ordinal)
            .Select(key => (key, Of(key))).ToArray();

    // Both lists by name, in the order of the first one.
    private static T[] Together<T, TOther>(IReadOnlyList<T> rows, Func<T, string> name, IEnumerable<IGrouping<string, TOther>> side,
        Func<string, T> none, Func<T, IGrouping<string, TOther>, T> add)
    {
        var left = side.ToDictionary(static group => group.Key, StringComparer.Ordinal);
        var known = rows.Select(row => left.Remove(name(row), out var more) ? add(row, more) : row).ToList();
        known.AddRange(left.Values.Select(more => add(none(more.Key), more)));
        return [.. known];
    }

    private static readonly ClaudeUsageTotals NoTotals = new(0, 0, 0, 0, 0, 0, 0, 0m);
    private static readonly ClaudeExactTotals NoExact = new(0, 0, 0, 0, 0, 0, 0, 0);

    internal static ClaudeUsageTotals Add(ClaudeUsageTotals totals, IEnumerable<ClaudeSideRow> side)
    {
        var used = side.Aggregate(default(ClaudeSideTokens), static (sum, row) => sum + row.Tokens);
        return totals with
        {
            InputTokens = totals.InputTokens + used.Input, OutputTokens = totals.OutputTokens + used.Output,
            CacheWriteTokens = totals.CacheWriteTokens + used.Write5m + used.Write1h, CacheReadTokens = totals.CacheReadTokens + used.CacheRead,
            TotalTokens = totals.TotalTokens + used.Total, CostUsd = totals.CostUsd + used.Usd
        };
    }

    private static ClaudeExactTotals Add(ClaudeExactTotals totals, IEnumerable<ClaudeSideRow> side)
    {
        var used = side.Aggregate(default(ClaudeSideTokens), static (sum, row) => sum + row.Tokens);
        return totals with
        {
            InputTokens = totals.InputTokens + used.Input, OutputTokens = totals.OutputTokens + used.Output,
            CacheWrite5mTokens = totals.CacheWrite5mTokens + used.Write5m, CacheWrite1hTokens = totals.CacheWrite1hTokens + used.Write1h,
            CacheReadTokens = totals.CacheReadTokens + used.CacheRead
        };
    }

    public override ClaudeUsageTotals Totals() => Add(_rows.Totals(), _side);

    public override IReadOnlyList<(string Model, ClaudeUsageTotals Totals)> ByModel() =>
        Together(_rows.ByModel(), static row => row.Model, _side.GroupBy(static row => row.Model),
            static model => (Model: model, Totals: NoTotals), static (row, side) => row with { Totals = Add(row.Totals, side) });

    public override IReadOnlyList<(string Evidence, ClaudeUsageTotals Totals)> ByEvidence() =>
        [.. _rows.ByEvidence(), (Evidence, Add(NoTotals, _side))];

    public override ClaudeExactTotals? Exact() => Add(_rows.Exact() ?? NoExact, _side);

    public override IReadOnlyList<(string Model, ClaudeExactTotals Totals)> ExactByModel() =>
        Together(_rows.ExactByModel(), static row => row.Model, _side.GroupBy(static row => row.Model),
            static model => (Model: model, Totals: NoExact), static (row, side) => row with { Totals = Add(row.Totals, side) });

    public override IReadOnlyList<(string Model, long Tokens, decimal? Cost, int Slots)> Pace(TimeSpan slot)
    {
        var slots = Series(slot).ToDictionary(static row => row.Model, static row => row.Slots.Count, StringComparer.Ordinal);
        return Together(_rows.Pace(slot), static row => row.Model, _side.GroupBy(static row => row.Model),
            static model => (Model: model, Tokens: 0L, Cost: (decimal?)0m, Slots: 1), (row, side) => row with
            {
                Tokens = row.Tokens + side.Sum(static x => x.Tokens.Total), Cost = row.Cost + side.Sum(static x => x.Tokens.Usd),
                Slots = Math.Max(1, slots.GetValueOrDefault(row.Model))
            });
    }

    public override IReadOnlyList<(string Model, long Tokens, decimal Cost, IReadOnlyList<(long Slot, long Tokens, decimal Cost, long Messages)> Slots)>
        Series(TimeSpan slot) =>
        Together(_rows.Series(slot), static row => row.Model, _side.Where(static row => row.Timed).GroupBy(static row => row.Model),
            static model => (Model: model, Tokens: 0L, Cost: 0m, Slots: (IReadOnlyList<(long Slot, long Tokens, decimal Cost, long Messages)>)[]),
            (row, side) => row with
            {
                Tokens = row.Tokens + side.Sum(static x => x.Tokens.Total), Cost = row.Cost + side.Sum(static x => x.Tokens.Usd),
                Slots = row.Slots.Concat(side.Select(x => (Slot: x.At.UtcTicks / slot.Ticks, Tokens: x.Tokens.Total, Cost: x.Tokens.Usd, Messages: 0L)))
                    .GroupBy(static part => part.Slot).OrderBy(static part => part.Key)
                    .Select(static part => (Slot: part.Key, Tokens: part.Sum(static x => x.Tokens), Cost: part.Sum(static x => x.Cost),
                        Messages: part.Sum(static x => x.Messages))).ToArray()
            });

    // A side call opens a window of the quota as a response does.
    public override IEnumerable<DateTimeOffset> Times()
    {
        var next = 0;
        foreach (var at in _rows.Times())
        {
            for (; next < _side.Count && _side[next].At <= at; next++) if (_side[next].Timed) yield return _side[next].At;
            yield return at;
        }
        for (; next < _side.Count; next++) if (_side[next].Timed) yield return _side[next].At;
    }

    public override ClaudeSpend Spend()
    {
        var spent = _rows.Spend();
        var (first, last) = (_side[0].At, _side[^1].At);
        return new(spent.Messages, spent.Messages > 0 && spent.First < first ? spent.First : first,
            spent.Messages > 0 && spent.Last > last ? spent.Last : last,
            spent.Tokens + _side.Sum(static row => row.Tokens.Total), spent.Cost + _side.Sum(static row => row.Tokens.Usd),
            Together(spent.Models, static row => row.Model, _side.GroupBy(static row => row.Model),
                static model => (Model: model, Tokens: 0L, Cost: 0m), static (row, side) => row with
                {
                    Tokens = row.Tokens + side.Sum(static x => x.Tokens.Total), Cost = row.Cost + side.Sum(static x => x.Tokens.Usd)
                }));
    }
}
