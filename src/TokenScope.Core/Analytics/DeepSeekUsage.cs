namespace TokenScope.Core.Analytics;

// No user, session, message or instance identifier crosses the public boundary.
internal sealed record DeepSeekSlice(string Channel, string Model, long? Exact,
    long? Input, long? Cached, long? Output, int Missing, int FallbackTurns);

internal sealed record DeepSeekReading(DateTimeOffset At, string Session, string Model,
    decimal? Input, decimal? Cached, decimal? Output)
{
    internal decimal? Total => Input + Cached + Output;
}

internal sealed record DeepSeekSource(DeepSeekReading[] Rows, HashSet<string> Covered, bool Complete)
{
    internal static readonly DeepSeekSource Empty = new([], [], true);
    internal static readonly DeepSeekSource Unavailable = new([], [], false);
}

internal static class DeepSeekUsage
{
    private static readonly string[] Prefixes = ["deepseek-", "opencode-go/deepseek-", "opencode/deepseek-"];

    internal static bool IsModel(string? model)
    {
        if (model is null) return false;
        var name = model.AsSpan().Trim();
        foreach (var prefix in Prefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Column names are constants at SQL construction sites. Never pass a request parameter.
    internal static string ClaudeOnly(string column) =>
        $"({column} IS NULL OR NOT (" + string.Join(" OR ", Prefixes.Select(prefix =>
            $"trim({column}) LIKE '{prefix}%'")) + "))";

    internal static string Label(string model)
    {
        var id = model.Trim().ToLowerInvariant();
        id = id[(id.LastIndexOf('/') + 1)..];
        return id switch
        {
            "deepseek-v4.1-flash:1214" or "deepseek-v4.1-flash" => "DeepSeek V4.1 Flash 1214",
            "deepseek-v4.1-flash-free" => "DeepSeek V4.1 Flash Free",
            "deepseek-v4.1-flash-fast" => "DeepSeek V4.1 Flash Fast",
            _ => id.Length <= 80 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
                ? id : "DeepSeek"
        };
    }

    internal static string Channel(string? instance) => instance switch
    {
        "claudeAgent" => "O1", "claudeAgent_ollama_1" => "O2",
        "opencode" => "G1", "opencode_go_2" => "G2", "opencode_2" => "G3",
        _ => "unknown"
    };

    internal sealed record Entry(DateTimeOffset At, string Channel, string Model, decimal? Total,
        decimal? Input, decimal? Cached, decimal? Output, bool Fallback = false);

    // Only these turns can bind a native reading to a channel or stand in for an absent session.
    private static bool Binds(OverviewTurn t) => t.Session is not null &&
        (t.Provider == "deepseek" || (t.Provider is "anthropic" or "other" && Channel(t.Instance) != "unknown"));

    internal static bool SameTurns(OverviewTurn[] previous, OverviewTurn[] current)
    {
        static bool Relevant(OverviewTurn t) => t.Provider == "deepseek" || Binds(t);
        return ReferenceEquals(previous, current) || previous.Where(Relevant).SequenceEqual(current.Where(Relevant), ReferenceEqualityComparer.Instance);
    }

    // A native session owns its messages even if a provider turn is incomplete.
    // A T3 aggregate is only a substitute for a wholly absent OpenCode session.
    internal static Entry[] Resolve(OverviewLedger claude, OverviewT3 t3)
    {
        var result = new List<Entry>(claude.DeepSeek.Length + t3.OpenCode.Rows.Length);
        var turns = t3.Turns.Where(t => t.Provider == "deepseek").ToArray();
        var bindings = t3.Turns.Where(Binds)
            .GroupBy(t => (t.OpenCode, t.Session!))
            .ToDictionary(g => g.Key, g => g.Any(t => t.Conflict) ||
                g.Select(t => t.Instance).Distinct().Skip(1).Any() ? "unknown" : Channel(g.First().Instance));
        void Add(DeepSeekReading row, bool go)
        {
            var channel = bindings.GetValueOrDefault((go, row.Session), "unknown");
            result.Add(new(row.At, channel, row.Model, row.Total, row.Input, row.Cached, row.Output));
        }
        foreach (var row in claude.DeepSeek) Add(row, false);
        foreach (var row in t3.OpenCode.Rows) Add(row, true);
        var ollama = claude.DeepSeek.Select(r => r.Session).ToHashSet(StringComparer.Ordinal);
        foreach (var t in turns)
        {
            if (t.At is not { } at || t.Session is { } id &&
                (t.OpenCode ? t3.OpenCode.Covered.Contains(id) : ollama.Contains(id))) continue;
            var verified = t.OpenCode && t.Complete && !t.Conflict && t.Identity.Length > 0
                && t.Instance is not null && t.Model is not null && t.Known is >= 0;
            result.Add(new(at, t.Conflict ? "unknown" : Channel(t.Instance), Label(t.Model ?? "deepseek"),
                verified ? t.Known : null, verified ? t.FreshInput : null, verified ? t.CachedInput : null,
                verified ? t.OutputTokens : null, verified));
        }
        return result.ToArray();
    }

    // Belongs to one immutable Resolve result. A new clock or zone changes which UTC days
    // are whole. Only the two cut days need the individual readings again.
    internal sealed class Details
    {
        private sealed record Day(long Start, Entry[] Rows, Totals Sum);
        private sealed record Group(string Channel, string Model, Day[] Days);
        private readonly Group[] _groups;
        private readonly Entry[]? _unbounded;

        public Details(Entry[] entries)
        {
            // Integer counts in this range add exactly in decimal even for an array of int.MaxValue
            // rows. Keep the original order and arithmetic for any other input.
            static bool Safe(decimal? n) => n is null || n is >= 0 and <= OverviewUsageProjector.MaxSafe && decimal.Truncate(n.Value) == n;
            if (entries.Any(e => !Safe(e.Total) || !Safe(e.Input) || !Safe(e.Cached) || !Safe(e.Output)))
            {
                _unbounded = entries;
                _groups = [];
                return;
            }
            _groups = entries.GroupBy(e => (e.Channel, e.Model))
                .OrderBy(g => g.Key.Channel, StringComparer.Ordinal).ThenBy(g => g.Key.Model, StringComparer.Ordinal)
                .Select(g => new Group(g.Key.Channel, g.Key.Model,
                    g.GroupBy(e => e.At.UtcTicks / TimeSpan.TicksPerDay).Select(day =>
                    {
                        var sum = new Totals();
                        foreach (var row in day) sum.Add(row);
                        return new Day(day.Key * TimeSpan.TicksPerDay, day.ToArray(), sum);
                    }).ToArray())).ToArray();
        }

        public DeepSeekSlice[] Between(DateTimeOffset? from, DateTimeOffset to)
        {
            if (_unbounded is not null) return Breakdown(_unbounded, from, to);
            var start = (from ?? DateTimeOffset.MinValue).UtcTicks;
            var end = to.UtcTicks;
            var result = new List<DeepSeekSlice>(_groups.Length);
            foreach (var group in _groups)
            {
                var sum = new Totals();
                foreach (var day in group.Days)
                {
                    var lower = day.Start;
                    var upper = lower + TimeSpan.TicksPerDay;
                    if (lower >= end || upper <= start) continue;
                    if (lower >= start && upper <= end) sum.Add(day.Sum);
                    else foreach (var row in day.Rows)
                        if (row.At.UtcTicks >= start && row.At.UtcTicks < end) sum.Add(row);
                }
                if (sum.Known + sum.Missing > 0) result.Add(sum.Slice(group.Channel, group.Model));
            }
            return [.. result];
        }

        private struct Totals()
        {
            public int Known, Missing, Fallback;
            private decimal? _total = 0, _input = 0, _cached = 0, _output = 0;

            public void Add(Entry row)
            {
                if (row.Fallback) Fallback++;
                if (row.Total is null) { Missing++; return; }
                Known++;
                _total += row.Total;
                _input += row.Input;
                _cached += row.Cached;
                _output += row.Output;
            }

            public void Add(in Totals part)
            {
                Known += part.Known;
                Missing += part.Missing;
                Fallback += part.Fallback;
                _total += part._total;
                _input += part._input;
                _cached += part._cached;
                _output += part._output;
            }

            private readonly long? Value(decimal? n) =>
                Known > 0 && n is <= OverviewUsageProjector.MaxSafe ? (long)n.Value : null;

            public readonly DeepSeekSlice Slice(string channel, string model) =>
                new(channel, model, Value(_total), Value(_input), Value(_cached), Value(_output), Missing, Fallback);
        }
    }

    internal static DeepSeekSlice[] Breakdown(Entry[] entries, DateTimeOffset? from, DateTimeOffset to)
    {
        return entries.Where(e => (from is null || e.At >= from) && e.At < to)
            .GroupBy(e => (e.Channel, e.Model)).Select(g =>
            {
                var known = g.Where(e => e.Total.HasValue).ToArray();
                long? Sum(Func<Entry, decimal?> value)
                {
                    if (known.Length == 0 || known.Any(e => value(e) is null)) return null;
                    var n = known.Sum(value);
                    return n is >= 0 and <= OverviewUsageProjector.MaxSafe ? (long)n : null;
                }
                return new DeepSeekSlice(g.Key.Channel, g.Key.Model, Sum(e => e.Total), Sum(e => e.Input),
                    Sum(e => e.Cached), Sum(e => e.Output), g.Count() - known.Length, g.Count(e => e.Fallback));
            }).OrderBy(r => r.Channel, StringComparer.Ordinal).ThenBy(r => r.Model, StringComparer.Ordinal).ToArray();
    }
}
