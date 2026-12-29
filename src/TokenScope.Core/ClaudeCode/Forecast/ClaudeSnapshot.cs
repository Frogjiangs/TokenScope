namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed record ClaudeActor(string Instance, string Account, string Org, DateTimeOffset Since,
    DateTimeOffset Visible, string LoginKey, DateTimeOffset LoginRecordedAt,
    string? Plan = null, string? Tier = null, string? Regime = null, string? Profile = null,
    bool PlanAmbiguous = false)
{
    public bool Owns(string? a, string? o) => a == Account && o == Org;
    public bool Same(ClaudeActor? other) => other is not null && Owns(other.Account, other.Org)
        && Regime is not null && Regime == other.Regime && Plan == other.Plan;
}

internal sealed record ClaudePerson(ClaudeActor Actor, string[] Aliases);
internal sealed record ClaudeObservation(ClaudeReadingFact Fact, ClaudeActor Actor, DateTimeOffset Visible);
internal sealed record ClaudeDeclaration(string Id, string Payment, string[]? Limits, DateTimeOffset Earliest,
    DateTimeOffset? Latest);
internal sealed record ClaudeCharge(ClaudeUsageFact Raw, string? Account, string? Org, ClaudeActor? Owner,
    ClaudeDecisionFact? Decision, DateTimeOffset Visible, ClaudeDeclaration[] Claims, string Payment,
    ClaudeRateFact? Price, decimal? Units, string? CostIssue, bool Conflict)
{
    public string Key => Raw.Key;
    public string Model => Raw.Model;
    public string Column => Raw.Tier == "standard" ? Model : Model + "@" + Raw.Tier;
    public DateTimeOffset At => Raw.At;
    public long Tokens => Raw.Parts.Total;
}

// Materialize before partitioning. The current bridge only selects an account, never
// the owner of old observations. An instance may have multiple historical logins.
internal sealed class ClaudeSnapshot
{
    internal readonly ClaudeForecastInput Input;
    internal readonly DateTimeOffset T;
    internal readonly DateTimeOffset K;
    internal readonly ClaudePerson[] People;
    internal readonly ClaudeCharge[] Calls;
    internal readonly ClaudeObservation[] Observations;
    internal readonly ClaudeMeterEvidence[] Evidence;
    internal readonly ClaudeSideFact[] Side;
    internal readonly ClaudePlanFact[] VisibleProfiles;
    internal readonly Dictionary<string, object> Bridges = new(StringComparer.Ordinal);
    internal readonly List<ClaudeReadingFact> Quarantined = [];
    private readonly ClaudeLogins _logins;
    private readonly Dictionary<(string Model, string Tier), Quote[]> _prices;
    private sealed record Quote(DateTimeOffset From, DateTimeOffset? Recorded, ClaudeRateFact? Rate);

    /// <param name="logins">Those of the input, for one who has followed them.</param>
    internal ClaudeSnapshot(ClaudeForecastInput input, CancellationToken token, ClaudeLogins? logins = null)
    {
        Input = input;
        T = input.GeneratedAt.ToUniversalTime();
        K = (input.Live && input.RecordedThrough > T ? T : input.RecordedThrough.ToUniversalTime());
        VisibleProfiles = Latest(input.Profiles.Where(x => x.At <= T && x.RecordedAt <= K), x => x.Key, x => x.RecordedAt).ToArray();
        _logins = logins ?? new(Latest(input.Links.Where(x => x.At <= T && x.RecordedAt <= K), x => x.Key, x => x.RecordedAt),
            VisibleProfiles);
        _prices = input.Prices.Where(x => x.EffectiveAt <= T && x.RecordedAt <= K)
            .GroupBy(x => (x.Model, x.Tier)).ToDictionary(g => g.Key, g => g.GroupBy(x => x.EffectiveAt)
                .OrderByDescending(period => period.Key).Select(VisibleQuote).ToArray());
        People = PeopleAt(T);
        var decisionMap = new Dictionary<string, object>(input.Decisions.Count, StringComparer.Ordinal);
        foreach (var d in input.Decisions)
        {
            if (!(d.DecidedAt <= K && d.RecordedAt <= K)) continue;
            if (!decisionMap.TryGetValue(d.ChargeKey, out var existing))
                decisionMap[d.ChargeKey] = d;
            else if (existing is ClaudeDecisionFact single)
                decisionMap[d.ChargeKey] = new List<ClaudeDecisionFact>(2) { single, d };
            else
                ((List<ClaudeDecisionFact>)existing).Add(d);
        }

        var callGroups = new Dictionary<string, object>(input.Calls.Count, StringComparer.Ordinal);
        var callOrder = new List<string>(input.Calls.Count);
        foreach (var x in input.Calls)
        {
            if (!(x.At <= T && x.RecordedAt <= K)) continue;
            if (!callGroups.TryGetValue(x.Key, out var existing))
            {
                callGroups[x.Key] = x;
                callOrder.Add(x.Key);
            }
            else if (existing is ClaudeUsageFact single)
                callGroups[x.Key] = new List<ClaudeUsageFact>(2) { single, x };
            else
                ((List<ClaudeUsageFact>)existing).Add(x);
        }

        var calls = new List<ClaudeCharge>(callOrder.Count);
        bool callsSorted = true;
        for (int ci = 0; ci < callOrder.Count; ci++)
        {
            if ((ci & 1023) == 0) token.ThrowIfCancellationRequested();
            var key = callOrder[ci];
            var rawCall = callGroups[key];
            decisionMap.TryGetValue(key, out var rawDec);
            ClaudeCharge charge;
            if (rawCall is ClaudeUsageFact singleCall && rawDec is not List<ClaudeDecisionFact>)
            {
                charge = MaterializeSingle(singleCall, rawDec as ClaudeDecisionFact);
            }
            else
            {
                IEnumerable<ClaudeUsageFact> g = rawCall is ClaudeUsageFact s ? [s] : (List<ClaudeUsageFact>)rawCall;
                IEnumerable<ClaudeDecisionFact> decs = rawDec is null ? []
                    : rawDec is ClaudeDecisionFact sd ? [sd] : (List<ClaudeDecisionFact>)rawDec;
                charge = Materialize(g, decs);
            }
            if (callsSorted && calls.Count > 0)
            {
                var prev = calls[^1];
                int cmp = prev.At.CompareTo(charge.At);
                if (cmp > 0 || (cmp == 0 && string.CompareOrdinal(prev.Key, charge.Key) > 0))
                    callsSorted = false;
            }
            calls.Add(charge);
        }
        if (!callsSorted)
            calls.Sort(static (a, b) =>
            {
                int cmp = a.At.CompareTo(b.At);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });
        Calls = [.. calls];
        var observations = new List<ClaudeObservation>();
        foreach (var group in input.Readings.Where(x => x.At <= T && x.RecordedAt <= K && !Future(x.ProofVisibleAt))
            .GroupBy(x => x.Key, StringComparer.Ordinal))
        {
            var rows = CurrentRevision(group, x => x.Revision, x => x.RecordedAt).Distinct().ToArray();
            var r = rows[0];
            var actor = _logins.At(r.Instance, r.At);
            if (rows.Length != 1 || r.Quarantined || actor?.Regime is null ||
                r.AccountKey is not null && r.AccountKey != actor.Account || r.OrgKey is not null && r.OrgKey != actor.Org ||
                r.Plan is not null && r.Plan != actor.Plan ||
                IsDesktop(r.Source) && (r.ProofVisibleAt is null || r.AccountKey is null || r.OrgKey is null))
            {
                if (actor is not null && actor.Owns(r.AccountKey, r.OrgKey) && (r.Quarantined || rows.Length != 1))
                    Quarantined.Add(r);
                continue;
            }
            observations.Add(new(r, actor, Max(actor.Visible, r.RecordedAt, r.ProofVisibleAt)));
        }
        Observations = observations.OrderBy(x => x.Visible).ThenBy(x => x.Fact.RecordedAt)
            .ThenBy(x => x.Fact.Key, StringComparer.Ordinal).ToArray();
        Evidence = input.Evidence.Where(e => e.At <= T && e.RecordedAt <= K).GroupBy(e => e.Key)
            .Select(VisibleEvidence).OfType<ClaudeMeterEvidence>()
            .OrderBy(x => x.At).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray();
        Side = Latest(input.SideCalls.Where(x => x.At <= T && !Future(x.EvidenceThrough) &&
            (x.RecordedAt <= K || !input.Live && x.RecordedAt is null && x.EvidenceThrough <= K)),
            x => x.Key, x => x.RecordedAt ?? x.EvidenceThrough).OrderBy(x => x.At).ToArray();
    }

    private bool Future(DateTimeOffset? clock) => clock > K;
    internal static DateTimeOffset Max(DateTimeOffset t, params DateTimeOffset?[] other)
    {
        foreach (var x in other) if (x > t) t = x.Value;
        return t;
    }

    private static IEnumerable<TItem> CurrentRevision<TItem>(IEnumerable<TItem> rows, Func<TItem, long?> number,
        Func<TItem, DateTimeOffset?> recorded)
    {
        var revision = rows.Max(number);
        if (revision.HasValue) return rows.Where(r => number(r) == revision);
        var latest = rows.Max(recorded);
        return rows.Where(r => recorded(r) == latest);
    }

    private static IEnumerable<TItem> Unique<TItem>(IEnumerable<TItem> rows)
    {
        var unique = rows.Distinct().Take(2).ToArray();
        return unique.Length == 1 ? unique : [];
    }

    // Keep a disputed period in the timeline. Removing it would silently
    // reinstate the last usable price after the new price took effect.
    private static Quote VisibleQuote(IGrouping<DateTimeOffset, ClaudeRateFact> period)
    {
        var recorded = period.Max(x => x.RecordedAt);
        var rate = Unique(period.Where(x => x.RecordedAt == recorded)).SingleOrDefault();
        return new(period.Key, recorded, rate);
    }

    private static ClaudeMeterEvidence? VisibleEvidence(IGrouping<string, ClaudeMeterEvidence> group)
    {
        var current = CurrentRevision(group, e => e.Revision, e => e.RecordedAt);
        var first = current.First();
        var keys = first.UsageKeys.ToHashSet(StringComparer.Ordinal);
        // Record equality compares arrays by reference. Compare the key set
        // separately and leave every other field in the identity check.
        foreach (var peer in current.Skip(1))
            if (!keys.SetEquals(peer.UsageKeys) || first != (peer with { UsageKeys = first.UsageKeys }))
                return null;
        return first with { UsageKeys = keys.Order(StringComparer.Ordinal).ToArray() };
    }

    private static IEnumerable<TItem> Latest<TItem>(IEnumerable<TItem> items, Func<TItem, string> key,
        Func<TItem, DateTimeOffset?> time) =>
        items.GroupBy(key).SelectMany(g => Unique(CurrentRevision(g, _ => null, time)));

    internal ClaudePerson[] PeopleAt(DateTimeOffset at)
    {
        var people = new List<(ClaudeActor Actor, ClaudeIdentityBridge Bridge)>();
        foreach (var g in Input.Bridges.GroupBy(x => x.Scope))
        {
            var candidates = g.Distinct().OrderBy(x => x.Instance, StringComparer.Ordinal).ToArray();
            var bridge = candidates[0];
            var actor = _logins.At(bridge.Instance, at);
            if (actor is null || string.IsNullOrEmpty(bridge.NativeKey) ||
                candidates.Any(x => !x.Verified || x.NativeKey != bridge.NativeKey || !actor.Owns(x.AccountKey, x.OrgKey) ||
                    _logins.At(x.Instance, at) is not { } a || !a.Owns(x.AccountKey, x.OrgKey) ||
                    (a.Plan, a.Tier, a.Regime) != (actor.Plan, actor.Tier, actor.Regime)) ||
                Input.Bridges.Any(x => x.Verified && x.AccountKey == bridge.AccountKey && x.NativeKey != bridge.NativeKey))
            {
                Bridges[g.Key] = new { status = "unlinked", reason = "no_unique_current_identity" };
                continue;
            }
            people.Add((actor, bridge));
        }
        var result = new List<ClaudePerson>();
        foreach (var account in people.GroupBy(x => x.Actor.Account))
        {
            var a = account.First().Actor;
            var ambiguous = account.Any(x => x.Actor.Org != a.Org || x.Actor.Regime != a.Regime || x.Actor.Plan != a.Plan);
            foreach (var (who, b) in account)
                Bridges[b.Scope] = ambiguous ? new { status = "unlinked", reason = "ambiguous_identity" } :
                    new { status = "verified", accountKey = a.Account, orgKey = a.Org, at, recordedThrough = K,
                        login = who.LoginKey, linkRecordedAt = who.LoginRecordedAt };
            if (!ambiguous) result.Add(new(a, account.Select(x => x.Bridge.Scope).Distinct().ToArray()));
        }
        return result.ToArray();
    }

    internal static bool IsDesktop(string source) => source is "S3" or ClaudeQuotaSources.DesktopPlanHistory;
    internal static bool IsConfig(string source) => source is "S2" or ClaudeQuotaSources.ClaudeConfigCache;

    // Zero-LINQ fast path for single-revision, 0-or-1-decision charges (99%+ of real-ledger rows).
    // Strictly matches Materialize(IEnumerable, IEnumerable) on every field and branch.
    private ClaudeCharge MaterializeSingle(ClaudeUsageFact row, ClaudeDecisionFact? dec)
    {
        bool complete = (row.OwnerKey is null || row.OwnerRecordedAt.HasValue)
            && !Future(row.OwnerRecordedAt) && !Future(row.ProofVisibleAt)
            && !Future(row.PaymentRecordedAt) && !Future(row.SettlementRecordedAt)
            && (row.DecisionRevision is null || (dec is not null && dec.Revision == row.DecisionRevision));
        bool pending = !complete;
        ClaudeDecisionFact? decision = dec is not null && (row.DecisionRevision is null || dec.Revision == row.DecisionRevision.Value)
            ? dec : null;
        var account = decision?.AccountKey;
        var link = _logins.At(row.Instance, row.At);
        var org = !pending && row.AccountKey == account && row.OrgKey is not null &&
            link?.Owns(account, row.OrgKey) == true ? row.OrgKey : null;
        var visible = pending
            ? row.RecordedAt!.Value
            : Max(row.RecordedAt!.Value, row.OwnerRecordedAt, row.ProofVisibleAt,
                row.PaymentRecordedAt, row.SettlementRecordedAt);
        visible = Max(visible, decision?.DecidedAt, decision?.RecordedAt, org is null ? null : link?.Visible);

        string cash;
        ClaudeDeclaration[] claims;
        if (pending || (row.Billing is null && row.Route is null && row.IsUsingOverage != true && row.BilledLimits is null))
        {
            var a = pending ? row.At : (row.SettledAt ?? row.Earliest ?? row.At);
            DateTimeOffset? b = pending ? null : (row.SettledAt ?? row.Latest);
            cash = "unknown_route";
            claims = [new("credits", "credits", null, a, b), new("plan", "plan", null, a, b)];
        }
        else
        {
            (cash, claims) = Declarations([row]);
        }

        var quote = QuoteAt(row.Model, row.Tier, row.At, row.Parts);
        var tariff = quote?.Rate;
        var issue = tariff is not null ? null :
            row.Tier is not ("standard" or "fast") ? "unknown_tier" : "unpriced";
        return new(row, account, org,
            org is null ? null : link, decision, Max(visible, quote?.Recorded), claims, cash, tariff,
            tariff is null ? null : Cost(tariff, row.Parts), issue, false);
    }

    internal ClaudeCharge Materialize(IEnumerable<ClaudeUsageFact> group, IEnumerable<ClaudeDecisionFact> decisions)
    {
        var available = decisions.ToArray();
        var complete = group.Where(x => (x.OwnerKey is null || x.OwnerRecordedAt.HasValue) &&
            !Future(x.OwnerRecordedAt) && !Future(x.ProofVisibleAt) &&
            !Future(x.PaymentRecordedAt) && !Future(x.SettlementRecordedAt) &&
            (x.DecisionRevision is null || available.Any(d => d.Revision == x.DecisionRevision))).ToArray();
        var pending = complete.Length == 0;
        var peers = CurrentRevision(pending ? group : complete,
            x => x.ChargeRevision, x => x.RecordedAt).OrderBy(x => x.At).ThenBy(x => x.Instance, StringComparer.Ordinal).ToArray();
        var row = peers[0];
        var conflict = peers.Any(x => (x.At, x.Model, x.Tier, x.Parts, x.Subagent, x.Instance, x.AccountKey, x.OrgKey) !=
                                       (row.At, row.Model, row.Tier, row.Parts, row.Subagent, row.Instance, row.AccountKey, row.OrgKey));
        var tied = peers.Select(x => x.DecisionRevision).Where(x => x.HasValue).Distinct().ToArray();
        var revision = tied.Length > 0 ? tied[0] : available.Select(x => (long?)x.Revision).Max();
        var matches = available.Where(x => x.Revision == revision).OrderByDescending(x => x.RecordedAt).ToArray();
        var decision = tied.Length <= 1 && matches.Select(d => (d.AccountKey, d.Evidence, d.Rule)).Distinct().Count() == 1
            ? matches[0] : null;
        var account = decision?.AccountKey;
        var link = _logins.At(row.Instance, row.At);
        var org = !pending && !conflict && row.AccountKey == account && row.OrgKey is not null &&
            link?.Owns(account, row.OrgKey) == true ? row.OrgKey : null;
        var visible = peers.Max(x => pending ? x.RecordedAt!.Value : Max(x.RecordedAt!.Value, x.OwnerRecordedAt, x.ProofVisibleAt,
            x.PaymentRecordedAt, x.SettlementRecordedAt));
        visible = Max(visible, decision?.DecidedAt, decision?.RecordedAt, org is null ? null : link?.Visible);
        var (cash, claims) = Declarations(pending
            ? [row with { Billing = null, Route = null, BilledLimits = null, SettledAt = null,
                          Earliest = null, Latest = null, IsUsingOverage = null }] : peers);
        var quote = QuoteAt(row.Model, row.Tier, row.At, row.Parts);
        var tariff = quote?.Rate;
        var issue = tariff is not null ? null :
            row.Tier is not ("standard" or "fast") ? "unknown_tier" : "unpriced";
        return new(row with { RecordedAt = peers.Max(x => x.RecordedAt) }, account, org,
            org is null ? null : link, decision, Max(visible, quote?.Recorded), claims, cash, tariff,
            tariff is null ? null : Cost(tariff, row.Parts), issue, conflict);
    }

    private static string? Payment(string? value) => value switch
    {
        "plan" or "subscription" => "plan",
        "usage_credits" or "paid" or "credits" => "credits",
        "wrap_up" => "wrap_up",
        _ => null
    };

    private sealed record Claim(string[]? Limits, string[] Payments, DateTimeOffset Low, DateTimeOffset? High);
    private static Claim RawClaim(ClaudeUsageFact x)
    {
        var choices = new HashSet<string>(StringComparer.Ordinal);
        if (Payment(x.Billing) is { } first) choices.Add(first);
        if (Payment(x.Route) is { } second) choices.Add(second);
        if (x.IsUsingOverage == true) choices.Add("credits");
        if (choices.Count == 0 && x.BilledLimits is not null) choices.Add("plan");
        if (choices.Contains("wrap_up") && x.BilledLimits is null) choices.Add("credits");
        return new(x.BilledLimits?.Distinct().Order(StringComparer.Ordinal).ToArray(), choices.ToArray(),
            x.SettledAt ?? x.Earliest ?? x.At, x.SettledAt ?? x.Latest);
    }

    private static (string State, ClaudeDeclaration[] Declarations) Declarations(ClaudeUsageFact[] rows)
    {
        if (rows.Length == 1 && rows[0] is { Billing: null, Route: null, IsUsingOverage: not true, BilledLimits: null } single)
        {
            var a = single.SettledAt ?? single.Earliest ?? single.At;
            var b = single.SettledAt ?? single.Latest;
            return ("unknown_route", [new("credits", "credits", null, a, b), new("plan", "plan", null, a, b)]);
        }
        var answers = new List<ClaudeDeclaration>();
        var peers = rows.Select(RawClaim).GroupBy(x => x.Limits is null ? null : string.Join('\u001f', x.Limits))
            .OrderBy(g => g.Key, StringComparer.Ordinal);
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in peers)
        {
            var paths = group.SelectMany(x => x.Payments).Distinct().ToArray();
            declared.UnionWith(paths);
            if (paths.Length == 0) paths = ["credits", "plan"];
            foreach (var path in paths.Order(StringComparer.Ordinal))
            {
                var clocks = group.Where(c => c.Payments.Length == 0 || c.Payments.Contains(path))
                    .Select(c => (c.Low, c.High)).Distinct().OrderBy(x => x.Low).ThenBy(x => x.High).ToArray();
                foreach (var (lo, hi) in Intersections(clocks))
                    answers.Add(new(path, path, group.First().Limits, lo, hi));
            }
        }
        var coupled = answers.Select(x => x.Payment).Distinct().Count() != answers.Count || peers.Skip(1).Any();
        var ordered = answers.OrderBy(x => x.Payment switch { "credits" => 0, "wrap_up" => 1, _ => 2 })
            .Select((x, i) => coupled ? x with { Id = $"{x.Payment}:{i}" } : x).ToArray();
        var label = declared.Count switch { 0 => "unknown_route", 1 => declared.First(), _ => "conflict" };
        return (label, ordered);
    }

    // A maximal compatible group of closed intervals contains its greatest lower
    // endpoint. Different physical limit lists never enter the same intersection.
    private static IEnumerable<(DateTimeOffset, DateTimeOffset?)> Intersections(
        (DateTimeOffset Low, DateTimeOffset? High)[] clocks)
    {
        if (clocks.Length == 1) return clocks;
        var invalid = clocks.Where(c => c.High < c.Low);
        var valid = clocks.Where(c => !(c.High < c.Low)).ToArray();
        var sets = valid.Select(x => x.Low).Distinct().Select(t =>
            valid.Where(y => y.Low <= t && (y.High is null || y.High >= t)).ToHashSet()).ToArray();
        return invalid.Concat(sets.Where(g => !sets.Any(g.IsProperSubsetOf)).Select(g =>
            (g.Max(x => x.Low), g.Min(x => x.High)))).Distinct();
    }

    internal ClaudeRateFact? Rate(string model, string tier, DateTimeOffset at, ClaudeTokenParts? parts = null) =>
        QuoteAt(model, tier, at, parts)?.Rate;

    private Quote? QuoteAt(string model, string tier, DateTimeOffset at, ClaudeTokenParts? parts)
    {
        if (_prices.TryGetValue((model, tier), out var series))
            return series.FirstOrDefault(q => q.From <= at);
        if (Input.Prices.Count != 0 || tier is not ("standard" or "fast")) return null;
        var reference = ClaudeModelPricing.ReferenceFor(model);
        if (at < reference.EffectiveAt || reference.RecordedAt > K ||
            !ClaudeModelPricing.TryGetPrice(model, out var p)) return null;
        var fast = tier == "fast";
        if (fast && !(p.Family == "opus" || ClaudeModelPricing.NormalizeModel(model) is "claude-fable-5-2" or "claude-mythos-5-2"))
            return null;
        var longContext = parts is not null && p.LongPromptThresholdTokens > 0 &&
            parts.Total - parts.Output > p.LongPromptThresholdTokens;
        var input = longContext ? p.LongPromptInputPerMillion ?? p.InputPerMillion : p.InputPerMillion;
        var output = longContext ? p.LongPromptOutputPerMillion ?? p.OutputPerMillion : p.OutputPerMillion;
        var factor = fast ? 2m : 1m;
        var cacheFactor = factor * input / p.InputPerMillion;
        var rate = new ClaudeRateFact(reference.Source, model, tier, reference.EffectiveAt,
            reference.RecordedAt, input * factor,
            output * factor, p.CacheWrite5mPerMillion * cacheFactor, p.CacheWrite1hPerMillion * cacheFactor,
            p.CacheReadPerMillion * cacheFactor, "https://platform.claude.com/docs/en/about-claude/pricing");
        return new(rate.EffectiveAt, rate.RecordedAt, rate);
    }

    internal static decimal Cost(ClaudeRateFact price, ClaudeTokenParts parts) =>
        (parts.FreshInput * price.Fresh + parts.Output * price.Output + parts.CacheWrite5m * price.Write5m +
         parts.CacheWrite1h * price.Write1h + parts.CachedInput * price.Cached) / 1_000_000m;
}
