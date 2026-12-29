using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;

// The projector as it was before periods were put together from kept days (commit b7fe9e5), word for word
// except for the two class names and DeepSeek's total before T3 has been read once (2026-12-22).
// OverviewProjectionSpecs compares every result with it.
// Summarize only whole UTC days within this projection. Never replace the
// original ledger used for overlap checks, flow buckets or 48-hour models.
internal static class ReferenceOverviewDays
{
    internal static long Key(DateTimeOffset at) => at.UtcTicks / TimeSpan.TicksPerDay;

    internal static IEnumerable<OverviewNativeRow> Slice(OverviewNativeRow[] rows,
        DateTimeOffset detail, HashSet<long> cuts)
    {
        var first = Key(detail);
        var totals = new Dictionary<(long Day, bool Estimated), (DateTimeOffset At, decimal Tokens)>();
        foreach (var row in rows)
        {
            var day = Key(row.At);
            if (day >= first || cuts.Contains(day))
            {
                yield return row;
                continue;
            }
            // Old whole days need one timestamp and two sums, not a new
            // grouping holding every historic row on every refresh.
            var key = (day, row.Estimated);
            if (!totals.TryGetValue(key, out var previous)) previous = (row.At, 0m);
            var amount = previous.Tokens;
            totals[key] = (row.At < previous.At ? row.At : previous.At,
                amount < 0 || row.Tokens < 0 || row.Tokens > ReferenceOverviewProjector.MaxSafe - amount
                    ? -1 : amount + row.Tokens);
        }
        foreach (var (key, value) in totals)
            yield return new OverviewNativeRow(value.At, null, value.Tokens, Estimated: key.Estimated);
    }
}

internal static class ReferenceOverviewProjector
{
    public const long MaxSafe = 9_007_199_254_740_991;
    private enum Kind { Native, Estimate, Independent, Pending, Overlap, Mismatch }
    private readonly record struct Fact(DateTimeOffset At, string? Model, decimal? Tokens, Kind Kind,
        DateTimeOffset? StartedAt = null);
    private sealed record Window(string Name, DateTimeOffset? From, DateTimeOffset To);

    public static OverviewViews Build(OverviewQuery query, DateTimeOffset at, OverviewLedger codex,
        OverviewLedger claude, OverviewT3 t3, OverviewQuota quota, IReadOnlyList<OverviewAbsence>? proofs = null,
        OverviewLedger? googleLedger = null)
    {
        var date = TimeZoneInfo.ConvertTime(at, query.Zone).Date;
        DateTimeOffset Day(int offset) => AnalyticsCalendar.Midnight(date.AddDays(offset), query.Zone);
        Window[] windows = [new("today", Day(0), at), new("yesterday", Day(-1), Day(0)),
            new("7d", Day(-6), at), new("30d", Day(-29), at), new("90d", Day(-89), at),
            new("48h", at.AddHours(-48), at), new("all", null, at)];

        var detail = at.AddHours(-Math.Max(48, query.Hours));
        var cuts = windows.SelectMany(w => new[] { w.From, w.To }).OfType<DateTimeOffset>()
            .Select(ReferenceOverviewDays.Key).ToHashSet();
        OverviewPanel Panel(string provider, OverviewLedger ledger, DeepSeekUsage.Entry[]? deepSeek = null)
        {
            var turns = t3.Turns.Where(x => x.Provider == provider).ToArray();
            var facts = deepSeek is null
                ? Classify(provider, ledger, turns, proofs ?? [], ReferenceOverviewDays.Slice(ledger.Rows, detail, cuts))
                    .Where(x => x.At < at).ToArray()
                : deepSeek.Where(r => r.At < at).Select(r => new Fact(r.At, r.Model, r.Total,
                    r.Total is null ? Kind.Pending : r.Fallback ? Kind.Independent : Kind.Native)).ToArray();
            // Google is native only once the Antigravity transcript ledger has supplied steps.
            bool native = provider != "google" || ledger.Rows.Length > 0;
            bool estimates = provider == "openai" && (ledger.Complete || ledger.Rows.Any(r => r.At < at));
            bool complete = (!native || ledger.Complete) && t3.Complete && turns.All(t => t.At.HasValue);
            var balances = PrimaryBalances(provider, quota.Balances.Where(x => x.Provider == provider).ToArray());
            var lines = quota.Lines.Where(x => x.Provider == provider)
                .Select(line => History(line, at.AddDays(-query.Days), at)).ToArray();
            if (lines.Length == 0 && deepSeek is null) lines = [new(provider, null, null, [], ["no_history"])];

            OverviewPeriod Period(Window window)
            {
                TokenSum nativeTokens = default, separate = default, combined = default, pending = default, estimated = default;
                bool hasPending = false, overlap = false;
                int mismatches = 0;
                DateTimeOffset? first = null;
                foreach (ref readonly var fact in facts.AsSpan())
                {
                    if (fact.At < window.From || fact.At >= window.To) continue;
                    if (first is null || fact.At < first) first = fact.At;
                    switch (fact.Kind)
                    {
                        case Kind.Native: nativeTokens.Add(fact.Tokens); combined.Add(fact.Tokens); break;
                        case Kind.Independent: separate.Add(fact.Tokens); combined.Add(fact.Tokens); break;
                        case Kind.Estimate: estimated.Add(fact.Tokens); break;
                        case Kind.Pending: pending.Add(fact.Tokens); hasPending = true; break;
                        case Kind.Overlap: overlap = true; break;
                        case Kind.Mismatch: mismatches++; break;
                    }
                }
                var reasons = new HashSet<string>();
                if (native && !ledger.Complete) reasons.Add("native_coverage_unknown");
                if (!t3.Complete) reasons.Add("t3_coverage_unknown");
                if (turns.Any(t => t.At is null)) reasons.Add("undated_turn");
                if (hasPending) reasons.Add("pending_usage");
                if (native && deepSeek is null && (overlap || hasPending || mismatches > 0))
                    reasons.Add("t3_overlap_excluded");
                var nativeExact = native ? nativeTokens.Value(ledger.Complete, reasons) : null;
                var independent = separate.Value(t3.Complete && !hasPending, reasons);
                var exact = combined.Value(complete && !hasPending, reasons);
                // DeepSeek has no independent native account ledger. An empty
                // client with missing route coverage cannot attest to zero usage.
                if (deepSeek is null && exact is null && nativeExact == 0 && !reasons.Contains("overflow")) exact = 0;
                // The OpenCode sessions are known only through T3. Until it has been read once since the start, what the
                // other routes have counted is a part, and that they have counted nothing says nothing.
                if (deepSeek is not null && !(exact > 0) && ReferenceEquals(t3, OverviewT3.Missing)) exact = null;
                var known = pending.Value(!hasPending, reasons);
                var delta = estimates ? estimated.Value(true, reasons) : null;
                if (provider == "openai" && !estimates) reasons.Add("estimate_unavailable");
                var coverage = exact is null ? "unavailable"
                    : complete && !hasPending && !reasons.Contains("overflow") ? "complete" : "partial";
                var part = new OverviewPart(provider, exact, nativeExact, independent, known,
                    mismatches, coverage, [.. reasons])
                    { Details = deepSeek is null ? null : DeepSeekUsage.Breakdown(deepSeek, window.From, window.To) };
                return new(window.Name, window.From ?? first, window.To,
                    exact, delta, [part], coverage, [.. reasons]);
            }

            var periods = windows.Select(Period).ToArray();
            var models = facts.Where(x => x.At >= at.AddHours(-48) && x.Kind is Kind.Native or Kind.Independent)
                .GroupBy(x => SafeModel(x.Model)).Select(g =>
                {
                    var reasons = new HashSet<string>();
                    if (g.Key is null) reasons.Add("model_unknown");
                    var exact = Sum(g, Kind.Native, false, reasons, Kind.Independent);
                    return new OverviewModel(provider, g.Key, exact, [.. reasons]);
                }).OrderByDescending(x => x.Exact).ThenBy(x => x.Model, StringComparer.Ordinal).ToArray();
            var flow = Flow(query, at, provider, facts, complete, estimates);
            return new(balances, periods, lines, [flow], models, periods.SelectMany(p => p.Reasons)
                .Concat(balances.SelectMany(b => b.Reasons)).Concat(lines.SelectMany(l => l.Reasons))
                .Concat(flow.Reasons).Distinct().ToArray());
        }

        var openai = Panel("openai", codex);
        var anthropic = Panel("anthropic", claude);
        var google = Panel("google", googleLedger ?? OverviewLedger.Missing);
        var deepSeek = Panel("deepseek", new([], [], claude.Complete && t3.OpenCode.Complete),
            DeepSeekUsage.Resolve(claude, t3));
        OverviewPanel[] panels = [openai, anthropic, google, deepSeek];
        var usage = windows.Select((w, i) =>
        {
            var items = panels.Select(p => p.Usage[i]).ToArray();
            var reasons = items.SelectMany(p => p.Reasons).ToHashSet();
            var exact = reasons.Contains("overflow") && items.Any(p => p.Parts[0].Exact is null && p.Reasons.Contains("overflow"))
                ? null : Safe(items.Select(p => (decimal?)p.Exact), false, reasons);
            return new OverviewPeriod(w.Name, items.Min(p => p.From), w.To, exact, items[0].OpenaiEstimatedDelta,
                items.SelectMany(p => p.Parts).ToArray(), exact is null ? "unavailable"
                    : items.All(p => p.Coverage == "complete") ? "complete" : "partial", [.. reasons]);
        }).ToArray();
        return new(new(panels.SelectMany(p => p.Balances).ToArray(), usage,
            panels.SelectMany(p => p.QuotaHistory).ToArray(), panels.SelectMany(p => p.TokenFlow).ToArray(),
            panels.SelectMany(p => p.Models48h).ToArray(),
            panels.SelectMany(p => p.Reasons).Concat(usage.SelectMany(p => p.Reasons)).Distinct().ToArray()),
            openai, anthropic, google, deepSeek);
    }

    private static IEnumerable<Fact> Classify(string provider, OverviewLedger ledger, OverviewTurn[] turns,
        IReadOnlyList<OverviewAbsence> proofs, IEnumerable<OverviewNativeRow> nativeRows)
    {
        foreach (var row in nativeRows)
            yield return new(row.At, row.Model, row.Tokens, row.Estimated ? Kind.Estimate : Kind.Native);

        // A conversation the Antigravity transcript ledger records step by step is counted from those
        // native steps only. Its T3 turns, complete or still running, become overlap; a conversation
        // absent from the ledger keeps its T3 turns.
        HashSet<string>? coveredSessions = provider == "google" && ledger.Rows.Length > 0
            ? ledger.Rows.Select(r => r.Session).OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.Ordinal)
            : null;

        // Resolve all anchors before slicing periods. Only main responses enter
        // the span comparison; sidechains still belong to the native total above.
        var previous = new Dictionary<string, decimal>();
        foreach (var t in turns.Where(x => x.At.HasValue).OrderBy(x => x.At))
        {
            var at = t.At!.Value;
            bool keyed = !string.IsNullOrWhiteSpace(t.Session) && !string.IsNullOrWhiteSpace(t.Turn);
            if (keyed && ledger.Anchors.TryGetValue((t.Session!, t.Turn!), out var anchor))
            {
                var tokens = anchor.Tokens;
                if (provider == "anthropic")
                {
                    var prior = previous.GetValueOrDefault(t.Session!);
                    previous[t.Session!] = Math.Max(prior, anchor.Tokens);
                    tokens -= prior;
                }
                bool mismatch = !t.Conflict && t.Complete && tokens >= 0 && t.Known != tokens;
                yield return new(anchor.At, null, null, mismatch ? Kind.Mismatch : Kind.Overlap);
                continue;
            }
            if (coveredSessions is not null && !string.IsNullOrWhiteSpace(t.Session)
                && coveredSessions.Contains(t.Session!))
            {
                yield return new(at, null, null, Kind.Overlap);
                continue;
            }
            bool independent = t is { Complete: true, Conflict: false, Known: not null }
                && !string.IsNullOrWhiteSpace(t.Identity) && !string.IsNullOrWhiteSpace(t.Instance)
                && (provider == "google" || (keyed && proofs.Any(p =>
                    p.Provider == provider && p.Instance == t.Instance && p.Session == t.Session
                    && p.UnambiguousOwner && p.CompleteLedgerAndIndex && p.ClosedAt >= at && p.CoveredThrough >= p.ClosedAt)
                    && !ledger.Rows.Any(r => r.Session == t.Session)
                    && !ledger.Anchors.Keys.Any(k => k.Session == t.Session)));
            yield return new(at, t.Model, t.Conflict ? null : t.Known, independent ? Kind.Independent : Kind.Pending,
                t.StartedAt);
        }
    }

    private static OverviewSeries Flow(OverviewQuery query, DateTimeOffset at, string provider, Fact[] facts,
        bool complete, bool estimates)
    {
        int seconds = query.BucketSeconds;
        long width = seconds * TimeSpan.TicksPerSecond;
        var start = new DateTimeOffset(at.AddHours(-query.Hours).UtcTicks / width * width, TimeSpan.Zero);
        // Codex was observed wherever two uses lie no more than fifteen minutes apart, and at each of them.
        var uses = provider != "openai" ? [] : facts.Where(f => f.Kind == Kind.Native && f.At >= start.AddMinutes(-15))
            .Select(f => f.At.ToUnixTimeSeconds()).Order().ToArray();
        long slice = Math.Max(Math.Min(seconds, 300), seconds / 12);
        // A point still running is no gap for its silence so far. These facts have no broken source chain.
        bool Observed(long from, long to)
        {
            var (seen, lost) = (false, false);
            if (at.ToUnixTimeMilliseconds() < to * 1000) return true;
            for (var time = from; time < to; time += slice)
            {
                var next = Array.BinarySearch(uses, time);
                if (next < 0) next = ~next;
                if (next < uses.Length && uses[next] < time + slice) seen = true;
                else if (next > 0 && next < uses.Length && uses[next] - uses[next - 1] <= 900) seen = true;
                else lost = true;
            }
            return seen || !lost;
        }
        var groups = facts.Where(f => f.At >= start).SelectMany(f => Place(f, start, width, provider == "google"))
            .ToLookup(x => x.Index, x => x.Fact);
        var reasons = new HashSet<string>();
        if (!complete) reasons.Add("coverage_unknown");
        if (provider == "openai" && !estimates) reasons.Add("estimate_unavailable");
        var buckets = Enumerable.Range(0, (int)((at.UtcTicks - 1 - start.UtcTicks) / width) + 1).Select(i =>
        {
            var from = start.AddTicks(width * i);
            var rows = groups[i];
            bool pending = rows.Any(r => r.Kind == Kind.Pending);
            var observed = provider != "openai" || Observed(from.ToUnixTimeSeconds(), from.ToUnixTimeSeconds() + seconds);
            // No native ledger can overlap a pending Google turn: its bucket stays a known
            // lower bound marked partial instead of a hole in the live curve.
            var exact = Sum(rows, Kind.Native, complete && observed && (!pending || provider == "google"), reasons, Kind.Independent);
            var delta = estimates ? Sum(rows, Kind.Estimate, true, reasons) : null;
            return new OverviewBucket(from, from.AddSeconds(seconds) < at ? from.AddSeconds(seconds) : at, exact, delta,
                exact is null ? "no_coverage" : pending || !observed ? "partial" : null);
        }).ToArray();
        return new(provider, seconds, buckets, [.. reasons]);
    }

    // T3 records when each Antigravity turn started and completed, so its exact total is spread over
    // the buckets it ran in (facts arrive at or after start). The cumulative share is rounded at every
    // bucket edge: slices are whole tokens summing to the turn. A total Safe would reject is not split.
    // A native transcript step has no start: each LLM call lands whole in the bucket of its own time.
    private static IEnumerable<(int Index, Fact Fact)> Place(Fact f, DateTimeOffset start, long width, bool spread)
    {
        if (!spread || f is not { Kind: Kind.Native or Kind.Independent, Tokens: { } tokens, StartedAt: { } started }
            || started >= f.At || tokens < 0 || tokens > MaxSafe)
        {
            yield return ((int)((f.At - start).Ticks / width), f);
            yield break;
        }
        // A stale start (a resumed or restored turn) must not smear its total across days.
        var earliest = f.At.AddHours(-2);
        var from = started < earliest ? earliest : started;
        long span = (f.At - from).Ticks;
        var cursor = from < start ? start : from;
        var prior = Math.Round(tokens * (cursor - from).Ticks / span, MidpointRounding.AwayFromZero);
        for (long i = (cursor - start).Ticks / width; cursor < f.At; i++)
        {
            var edge = start.AddTicks((i + 1) * width);
            cursor = edge < f.At ? edge : f.At;
            var share = Math.Round(tokens * (cursor - from).Ticks / span, MidpointRounding.AwayFromZero);
            yield return ((int)i, f with { Tokens = share - prior });
            prior = share;
        }
    }

    private static long? Sum(IEnumerable<Fact> rows, Kind kind, bool zero, HashSet<string> reasons, Kind? other = null) =>
        Safe(rows.Where(r => r.Kind == kind || r.Kind == other).Select(r => r.Tokens), zero, reasons);

    // Unknown, confirmed zero and overflow are distinct at every timescale.
    private struct TokenSum
    {
        private decimal _total;
        private bool _known;

        public void Add(decimal? value)
        {
            if (value is not { } n || _total < 0) return;
            _known = true;
            _total = n < 0 || n > MaxSafe - _total ? -1 : _total + n;
        }

        public readonly long? Value(bool zero, HashSet<string> reasons)
        {
            if (_total >= 0) return _known || zero ? (long)_total : null;
            reasons.Add("overflow");
            return null;
        }
    }

    private static long? Safe(IEnumerable<decimal?> values, bool zero, HashSet<string> reasons)
    {
        var sum = new TokenSum();
        foreach (var value in values) sum.Add(value);
        return sum.Value(zero, reasons);
    }

    private static OverviewLine History(OverviewLine line, DateTimeOffset from, DateTimeOffset to)
    {
        var points = line.Points.Where(p => p.At >= from && p.At < to).OrderBy(p => p.At).ToArray();
        var resets = QuotaResets.Mark([.. points.Select(p => (p.At, p.UsedPercent, p.ResetAt))]);
        for (var i = 0; i < points.Length; i++)
            if (resets[i]) points[i] = points[i] with { Gap = points[i].Gap ?? "reset", Reset = true };
        return line with { Points = points, Reasons = points.Length == 0 ? ["no_history"] : line.Reasons };
    }

    private static string? SafeModel(string? model) => !string.IsNullOrWhiteSpace(model) &&
        model.Length <= 128 && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ')
        ? model : null;

    private static OverviewBalance[] PrimaryBalances(string provider, OverviewBalance[] pools)
    {
        var primary = MissingBalances(provider);
        if (pools.Length == 0) return primary;
        if (provider == "openai") return pools;
        var rows = new List<OverviewBalance>();
        foreach (var model in primary)
        {
            var family = provider == "anthropic" ? ClaudeModelPricing.FamilyOf(model.Model) : null;
            var matches = pools.Where(p => p.Slot == model.Slot && (p.Model == model.Model ||
                family is not null && p.LimitingFamilies.Contains(family))).ToArray();
            if (matches.Length == 0)
            {
                // The Antigravity cache does not establish any model-to-pool
                // mapping. Keep the named scenario separate from its raw pools.
                rows.Add(model with { Reasons = [provider == "google" ? "mapping_unavailable" : "pool_unavailable"] });
            }
            else
            {
                rows.AddRange(matches.Select(p => p with { Model = model.Model }));
            }
        }
        rows.AddRange(pools.Where(p => !rows.Any(r => r.ScopeKey == p.ScopeKey && r.PoolKey == p.PoolKey &&
            r.Slot == p.Slot && (p.PoolKey is not null || r.Model == p.Model))));
        return [.. rows];
    }

    internal static OverviewBalance[] MissingBalances(string provider) => provider switch
    {
        "deepseek" => [],
        "openai" => [OverviewBalance.Gap(provider, "gpt-6.3-astra"), OverviewBalance.Gap(provider, "gpt-6.2-sol")],
        "anthropic" => (from slot in new[] { "school", "personal" }
                        from model in new[] { ClaudeModelPricing.CurrentOpus, "claude-fable-5-2" }
                        select OverviewBalance.Gap(provider, model, slot)).ToArray(),
        _ => [OverviewBalance.Gap(provider, "gemini-4-neon")]
    };
}
