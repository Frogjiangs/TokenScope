using System.Collections.Immutable;
using System.Runtime.InteropServices;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// Sets the native ledgers, T3's turns and the quota readings against each other. It keeps what it worked
/// out for each provider: a conversation whose turns and native rows are the ones it already knows is not
/// looked at again, and a period is put together from whole days. The result only depends on what is
/// passed in, never on what was asked before.
/// </summary>
internal sealed class OverviewProjection
{
    private enum Kind { Native, Independent, Pending, Overlap, Mismatch }

    private readonly record struct Fact(DateTimeOffset At, string? Model, decimal? Tokens, Kind Kind,
        DateTimeOffset? StartedAt = null) : IOverviewRow
    {
        public void AddTo(ref OverviewTotals totals)
        {
            switch (Kind)
            {
                case Kind.Native: totals.Native.Add(Tokens); break;
                case Kind.Independent: totals.Separate.Add(Tokens); break;
                case Kind.Pending: totals.Pending.Add(Tokens); totals.PendingRows++; break;
                case Kind.Overlap: totals.Overlaps++; break;
                case Kind.Mismatch: totals.Mismatches++; break;
            }
        }
    }

    private sealed record Window(string Name, DateTimeOffset? From, DateTimeOffset To);

    // T3's turns of one provider by conversation, those without one under "". Never changed once published.
    private sealed class ProviderTurns
    {
        public static readonly ProviderTurns None = new();
        private readonly object _identity = new();
        private object? _basis;
        private string[] _replaced = [];
        private int _undated;

        public ImmutableDictionary<string, List<OverviewTurn>> Sessions { get; private init; } =
            ImmutableDictionary.Create<string, List<OverviewTurn>>(StringComparer.Ordinal);
        public bool Undated => _undated > 0;

        // Afterwards these conversations consist of exactly these turns; one without turns is gone.
        public ProviderTurns Replace(Dictionary<string, List<OverviewTurn>> sessions)
        {
            var next = Sessions.ToBuilder();
            var undated = _undated;
            foreach (var (session, turns) in sessions)
            {
                if (next.TryGetValue(session, out var before)) undated -= before.Count(turn => turn.At is null);
                undated += turns.Count(turn => turn.At is null);
                if (turns.Count == 0) next.Remove(session);
                else next[session] = turns;
            }
            return new() { Sessions = next.ToImmutable(), _undated = undated, _basis = _identity, _replaced = [.. sessions.Keys] };
        }

        public IReadOnlyCollection<string>? ChangedSince(ProviderTurns previous) =>
            ReferenceEquals(this, previous) ? [] : ReferenceEquals(_basis, previous._identity) ? _replaced : null;
    }

    // A conversation as it was when its facts were worked out.
    private readonly record struct Conversation(List<OverviewTurn> Turns, Dictionary<string, OverviewAnchor>? Native, bool HasRows);

    private sealed class Side
    {
        public static readonly Side Empty = new();
        public OverviewUsage? Usage;
        public ProviderTurns Turns = ProviderTurns.None;
        public IReadOnlyList<OverviewAbsence> Proofs = NoProofs;
        // Only used while the next side is worked out, under the same lock.
        public Dictionary<string, Conversation> Conversations = new(StringComparer.Ordinal);
        public OverviewDays<OverviewNativeRow> Native = OverviewDays<OverviewNativeRow>.Empty;
        public OverviewDays<Fact> Beside = OverviewDays<Fact>.Empty;

        public OverviewTotals Between(DateTimeOffset? from, DateTimeOffset to)
        {
            var totals = Native.Between(from, to);
            totals.Add(Beside.Between(from, to));
            return totals;
        }

        public DateTimeOffset? FirstBefore(DateTimeOffset at)
        {
            var first = Native.First is { } native && (Beside.First is not { } other || native <= other) ? native : Beside.First;
            return first < at ? first : null;
        }
    }

    private static readonly OverviewAbsence[] NoProofs = [];

    private readonly object _gate = new();
    private readonly Dictionary<string, Side> _sides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProviderTurns> _turns = new(StringComparer.Ordinal);
    private OverviewTurn[] _turnsFrom = [];
    private DeepSeekReading[]? _deepSeekFrom;
    private DeepSeekSource? _openCodeFrom;
    private OverviewTurn[]? _deepSeekTurns;
    private DeepSeekUsage.Entry[] _deepSeek = [];

    /// <summary>Conversations set against their native rows so far. Grows only by those that changed.</summary>
    internal long ConversationsRead { get; private set; }

    public OverviewViews Build(OverviewQuery query, DateTimeOffset at, OverviewLedger codex,
        OverviewLedger claude, OverviewT3 t3, OverviewQuota quota, IReadOnlyList<OverviewAbsence>? proofs = null,
        OverviewLedger? googleLedger = null)
    {
        var date = TimeZoneInfo.ConvertTime(at, query.Zone).Date;
        DateTimeOffset Day(int offset) => AnalyticsCalendar.Midnight(date.AddDays(offset), query.Zone);
        Window[] windows = [new("today", Day(0), at), new("yesterday", Day(-1), Day(0)),
            new("7d", Day(-6), at), new("30d", Day(-29), at), new("90d", Day(-89), at),
            new("48h", at.AddHours(-48), at), new("all", null, at)];

        Side openaiSide, anthropicSide, googleSide, deepSeekSide;
        DeepSeekUsage.Entry[] entries;
        googleLedger ??= OverviewLedger.Missing;
        lock (_gate)
        {
            GroupTurns(t3.Turns);
            openaiSide = Update("openai", codex.Usage, proofs ?? NoProofs);
            anthropicSide = Update("anthropic", claude.Usage, proofs ?? NoProofs);
            googleSide = Update("google", googleLedger.Usage, proofs ?? NoProofs);
            deepSeekSide = UpdateDeepSeek(claude, t3);
            entries = _deepSeek;
        }

        OverviewPanel Panel(string provider, Side side, bool covered, DeepSeekUsage.Entry[]? deepSeek = null)
        {
            // Google is native only once the Antigravity transcript ledger has supplied steps.
            bool native = provider != "google" || side.Native.First is not null;
            bool estimates = provider == "openai" && (covered || side.Native.First < at);
            bool complete = (!native || covered) && t3.Complete && !side.Turns.Undated;
            var balances = PrimaryBalances(provider, quota.Balances.Where(x => x.Provider == provider).ToArray());
            var lines = quota.Lines.Where(x => x.Provider == provider)
                .Select(line => History(line, at.AddDays(-query.Days), at)).ToArray();
            if (lines.Length == 0 && deepSeek is null) lines = [new(provider, null, null, [], ["no_history"])];

            OverviewPeriod Period(Window window)
            {
                var totals = side.Between(window.From, window.To);
                var combined = totals.Native;
                combined.Add(totals.Separate);
                bool hasPending = totals.PendingRows > 0;
                var reasons = new HashSet<string>();
                if (native && !covered) reasons.Add("native_coverage_unknown");
                if (!t3.Complete) reasons.Add("t3_coverage_unknown");
                if (side.Turns.Undated) reasons.Add("undated_turn");
                if (hasPending) reasons.Add("pending_usage");
                if (native && deepSeek is null && (totals.Overlaps > 0 || hasPending || totals.Mismatches > 0))
                    reasons.Add("t3_overlap_excluded");
                var nativeExact = native ? totals.Native.Value(covered, reasons) : null;
                var independent = totals.Separate.Value(t3.Complete && !hasPending, reasons);
                var exact = combined.Value(complete && !hasPending, reasons);
                // DeepSeek has no independent native account ledger. An empty
                // client with missing route coverage cannot attest to zero usage.
                if (deepSeek is null && exact is null && nativeExact == 0 && !reasons.Contains("overflow")) exact = 0;
                // The OpenCode sessions are known only through T3. Until it has been read once since the start, the
                // other routes alone would look like the whole.
                if (deepSeek is not null && ReferenceEquals(t3, OverviewT3.Missing)) exact = null;
                var known = totals.Pending.Value(!hasPending, reasons);
                var delta = estimates ? totals.Estimated.Value(true, reasons) : null;
                if (provider == "openai" && !estimates) reasons.Add("estimate_unavailable");
                var coverage = exact is null ? "unavailable"
                    : complete && !hasPending && !reasons.Contains("overflow") ? "complete" : "partial";
                var part = new OverviewPart(provider, exact, nativeExact, independent, known,
                    totals.Mismatches, coverage, [.. reasons])
                    { Details = deepSeek is null ? null : DeepSeekUsage.Breakdown(deepSeek, window.From, window.To) };
                return new(window.Name, window.From ?? side.FirstBefore(at), window.To,
                    exact, delta, [part], coverage, [.. reasons]);
            }

            var periods = windows.Select(Period).ToArray();
            var models = Models(provider, side, at);
            var flow = Flow(query, at, provider, side, complete, estimates);
            return new(balances, periods, lines, [flow], models, periods.SelectMany(p => p.Reasons)
                .Concat(balances.SelectMany(b => b.Reasons)).Concat(lines.SelectMany(l => l.Reasons))
                .Concat(flow.Reasons).Distinct().ToArray());
        }

        var openai = Panel("openai", openaiSide, codex.Complete);
        var anthropic = Panel("anthropic", anthropicSide, claude.Complete);
        var google = Panel("google", googleSide, googleLedger.Complete);
        var deepSeek = Panel("deepseek", deepSeekSide, claude.Complete && t3.OpenCode.Complete, entries);
        OverviewPanel[] panels = [openai, anthropic, google, deepSeek];
        var usage = windows.Select((w, i) =>
        {
            var items = panels.Select(p => p.Usage[i]).ToArray();
            var reasons = items.SelectMany(p => p.Reasons).ToHashSet();
            var total = default(OverviewSum);
            foreach (var item in items) total.Add(item.Exact);
            var exact = reasons.Contains("overflow") && items.Any(p => p.Parts[0].Exact is null && p.Reasons.Contains("overflow"))
                ? null : total.Value(false, reasons);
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

    // T3 publishes another array only when a turn changed, and keeps the objects of all others.
    private void GroupTurns(OverviewTurn[] turns)
    {
        if (ReferenceEquals(_turnsFrom, turns)) return;
        var touched = new Dictionary<string, Dictionary<string, List<OverviewTurn>>>(StringComparer.Ordinal);
        static string Session(OverviewTurn turn) => string.IsNullOrWhiteSpace(turn.Session) ? "" : turn.Session;
        var change = OverviewChange.Between(_turnsFrom, turns);
        foreach (var turn in change is var (gone, come) ? gone.Concat(come) : _turnsFrom.Concat(turns))
        {
            if (!touched.TryGetValue(turn.Provider, out var sessions)) touched.Add(turn.Provider, sessions = new(StringComparer.Ordinal));
            sessions.TryAdd(Session(turn), []);
        }
        // In the order of the array, as if it were grouped from the start.
        foreach (var turn in turns)
            if (touched.TryGetValue(turn.Provider, out var sessions) && sessions.TryGetValue(Session(turn), out var of)) of.Add(turn);
        foreach (var (provider, sessions) in touched)
            _turns[provider] = (_turns.GetValueOrDefault(provider) ?? ProviderTurns.None).Replace(sessions);
        _turnsFrom = turns;
    }

    private Side Update(string provider, OverviewUsage usage, IReadOnlyList<OverviewAbsence> proofs)
    {
        var turns = _turns.GetValueOrDefault(provider) ?? ProviderTurns.None;
        var before = _sides.GetValueOrDefault(provider) ?? Side.Empty;
        if (ReferenceEquals(before.Usage, usage) && ReferenceEquals(before.Turns, turns) && ReferenceEquals(before.Proofs, proofs))
            return before;

        var days = usage.Days(before.Usage);
        var native = usage.Turns;
        var again = !ReferenceEquals(before.Proofs, proofs);
        var changed = new List<(string Session, Conversation Now)>();
        var facts = new Dictionary<string, List<Fact>>(StringComparer.Ordinal);
        void Look(string session)
        {
            if (!turns.Sessions.TryGetValue(session, out var of))
            {
                if (before.Conversations.ContainsKey(session)) facts.Add(session, []);
                return;
            }
            var now = new Conversation(of, native.GetValueOrDefault(session), days.Has(session));
            if (!again && before.Conversations.TryGetValue(session, out var known) && known.HasRows == now.HasRows
                && ReferenceEquals(known.Native, now.Native) && (ReferenceEquals(known.Turns, of) || known.Turns.SequenceEqual(of)))
                return;
            changed.Add((session, now));
            facts.Add(session, Classify(provider, now, proofs));
            ConversationsRead++;
        }
        // Usually both sides know what was replaced since the last time, and only that is looked at.
        IEnumerable<string> look = !again && before.Usage is { } basis
            && (ReferenceEquals(basis, usage) ? [] : usage.ChangedSince(basis)) is { } rows && turns.ChangedSince(before.Turns) is { } replaced
            ? rows.Union(replaced) : turns.Sessions.Keys.Union(before.Conversations.Keys);
        foreach (var session in look) Look(session);

        var side = new Side
        {
            Usage = usage, Turns = turns, Proofs = proofs, Native = days, Beside = before.Beside.Replace(facts),
            Conversations = ReferenceEquals(before, Side.Empty) ? new(StringComparer.Ordinal) : before.Conversations
        };
        foreach (var (session, now) in changed) side.Conversations[session] = now;
        foreach (var session in facts.Keys) if (!turns.Sessions.ContainsKey(session)) side.Conversations.Remove(session);
        return _sides[provider] = side;
    }

    private Side UpdateDeepSeek(OverviewLedger claude, OverviewT3 t3)
    {
        if (_sides.TryGetValue("deepseek", out var before) && ReferenceEquals(_deepSeekFrom, claude.DeepSeek)
            && ReferenceEquals(_openCodeFrom, t3.OpenCode) && ReferenceEquals(_deepSeekTurns, t3.Turns)) return before;
        var entries = DeepSeekUsage.Resolve(claude, t3);
        var facts = entries.Select(r => new Fact(r.At, r.Model, r.Total,
            r.Total is null ? Kind.Pending : r.Fallback ? Kind.Independent : Kind.Native)).ToList();
        var side = new Side
        {
            Turns = _turns.GetValueOrDefault("deepseek") ?? ProviderTurns.None,
            Beside = (before ?? Side.Empty).Beside.Replace([new("", facts)])
        };
        (_deepSeek, _deepSeekFrom, _openCodeFrom, _deepSeekTurns) = (entries, claude.DeepSeek, t3.OpenCode, t3.Turns);
        return _sides["deepseek"] = side;
    }

    // Every turn of one conversation against that conversation's native rows. No other one can change the outcome.
    private static List<Fact> Classify(string provider, Conversation conversation, IReadOnlyList<OverviewAbsence> proofs)
    {
        var facts = new List<Fact>(conversation.Turns.Count);
        // Resolve all anchors before slicing periods. Only main responses enter
        // the span comparison; sidechains still belong to the native total.
        decimal reached = 0;
        foreach (var t in conversation.Turns.Where(x => x.At.HasValue).OrderBy(x => x.At))
        {
            var at = t.At!.Value;
            bool named = !string.IsNullOrWhiteSpace(t.Session);
            bool keyed = named && !string.IsNullOrWhiteSpace(t.Turn);
            if (keyed && conversation.Native is { } native && native.TryGetValue(t.Turn!, out var anchor))
            {
                var tokens = anchor.Tokens;
                if (provider == "anthropic")
                {
                    tokens -= reached;
                    reached = Math.Max(reached, anchor.Tokens);
                }
                bool mismatch = !t.Conflict && t.Complete && tokens >= 0 && t.Known != tokens;
                facts.Add(new(anchor.At, null, null, mismatch ? Kind.Mismatch : Kind.Overlap));
                continue;
            }
            // A conversation the Antigravity transcript ledger records step by step is counted from those
            // native steps only. Its T3 turns, complete or still running, become overlap; a conversation
            // absent from the ledger keeps its T3 turns.
            if (provider == "google" && named && conversation.HasRows)
            {
                facts.Add(new(at, null, null, Kind.Overlap));
                continue;
            }
            bool independent = t is { Complete: true, Conflict: false, Known: not null }
                && !string.IsNullOrWhiteSpace(t.Identity) && !string.IsNullOrWhiteSpace(t.Instance)
                && (provider == "google" || (keyed && proofs.Any(p =>
                    p.Provider == provider && p.Instance == t.Instance && p.Session == t.Session
                    && p.UnambiguousOwner && p.CompleteLedgerAndIndex && p.ClosedAt >= at && p.CoveredThrough >= p.ClosedAt)
                    && !conversation.HasRows && conversation.Native is null));
            facts.Add(new(at, t.Model, t.Conflict ? null : t.Known, independent ? Kind.Independent : Kind.Pending,
                t.StartedAt));
        }
        return facts;
    }

    private static OverviewModel[] Models(string provider, Side side, DateTimeOffset at)
    {
        var spelled = new Dictionary<string, OverviewSum>(StringComparer.Ordinal);
        void Add(string? model, decimal? tokens) =>
            CollectionsMarshal.GetValueRefOrAddDefault(spelled, model ?? "", out _).Add(tokens);
        foreach (var row in side.Native.Rows(at.AddHours(-48), at)) if (!row.Estimated) Add(row.Model, row.Tokens);
        foreach (var fact in side.Beside.Rows(at.AddHours(-48), at))
            if (fact.Kind is Kind.Native or Kind.Independent) Add(fact.Model, fact.Tokens);
        return spelled.GroupBy(pair => SafeModel(pair.Key)).Select(g =>
        {
            var reasons = new HashSet<string>();
            if (g.Key is null) reasons.Add("model_unknown");
            var sum = default(OverviewSum);
            foreach (var (_, part) in g) sum.Add(part);
            var exact = sum.Value(false, reasons);
            return new OverviewModel(provider, g.Key, exact, [.. reasons]);
        }).OrderByDescending(x => x.Exact).ThenBy(x => x.Model, StringComparer.Ordinal).ToArray();
    }

    private static OverviewSeries Flow(OverviewQuery query, DateTimeOffset at, string provider, Side side,
        bool complete, bool estimates)
    {
        int seconds = query.BucketSeconds;
        var start = at.AddHours(-query.Hours);
        long width = seconds * TimeSpan.TicksPerSecond;
        var totals = new OverviewTotals[query.Hours * 3600 / seconds];
        foreach (var row in side.Native.Rows(start, at))
            if ((row.At - start).Ticks / width is var index && index < totals.Length) row.AddTo(ref totals[index]);
        foreach (var fact in side.Beside.Rows(start, at))
            foreach (var (index, share) in Place(fact, start, width, provider == "google"))
                if (index < totals.Length) share.AddTo(ref totals[index]);
        var reasons = new HashSet<string>();
        if (!complete) reasons.Add("coverage_unknown");
        if (provider == "openai" && !estimates) reasons.Add("estimate_unavailable");
        var buckets = new OverviewBucket[totals.Length];
        for (var i = 0; i < buckets.Length; i++)
        {
            var from = start.AddTicks(width * i);
            bool pending = totals[i].PendingRows > 0;
            // No native ledger can overlap a pending Google turn: its bucket stays a known
            // lower bound marked partial instead of a hole in the live curve.
            var known = totals[i].Native;
            known.Add(totals[i].Separate);
            var exact = known.Value(complete && (!pending || provider == "google"), reasons);
            var delta = estimates ? totals[i].Estimated.Value(true, reasons) : null;
            buckets[i] = new(from, from.AddSeconds(seconds), exact, delta,
                exact is null ? "no_coverage" : pending ? "partial" : null);
        }
        return new(provider, seconds, buckets, [.. reasons]);
    }

    // T3 records when each Antigravity turn started and completed, so its exact total is spread over
    // the buckets it ran in (facts arrive at or after start). The cumulative share is rounded at every
    // bucket edge: slices are whole tokens summing to the turn. An unsafe total is not split.
    // A native transcript step has no start: each LLM call lands whole in the bucket of its own time.
    private static IEnumerable<(int Index, Fact Fact)> Place(Fact f, DateTimeOffset start, long width, bool spread)
    {
        if (!spread || f is not { Kind: Kind.Native or Kind.Independent, Tokens: { } tokens, StartedAt: { } started }
            || started >= f.At || tokens < 0 || tokens > OverviewUsageProjector.MaxSafe)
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

    private static OverviewLine History(OverviewLine line, DateTimeOffset from, DateTimeOffset to)
    {
        var points = line.Points.Where(p => p.At >= from && p.At < to).OrderBy(p => p.At).ToArray();
        var inferred = line.ResetsFromHistory ? null : QuotaResets.Mark([.. points.Select(p => (p.At, p.UsedPercent, p.ResetAt))]);
        for (var i = 0; i < points.Length; i++)
            if (inferred?[i] ?? points[i].Reset) points[i] = points[i] with { Gap = points[i].Gap ?? "reset", Reset = true };
        return line with { Points = points, Reasons = points.Length == 0 ? ["no_history"] : line.Reasons };
    }

    private static string? SafeModel(string? model) => !string.IsNullOrWhiteSpace(model) &&
        model.Length <= 128 && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ')
        ? model : null;

    private static OverviewBalance[] PrimaryBalances(string provider, OverviewBalance[] pools)
    {
        var primary = OverviewUsageProjector.MissingBalances(provider);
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
}
