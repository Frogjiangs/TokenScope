using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;

namespace TokenScope.Core.Forecast.Adapters;

// The native forecast records have no session ids or search counters. Keep those
// joins local to this adapter, keyed by the same opaque charge / side-call ids.
internal sealed record ClaudeQuotaEvidence(ClaudeForecastInput Input)
{
    internal IReadOnlyDictionary<string, ClaudeMessageInfo> Messages { get; init; } =
        new Dictionary<string, ClaudeMessageInfo>();
    internal IReadOnlyDictionary<string, string> SideSessions { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<ClaudeCostSession> CostSessions { get; init; } = [];
}

internal readonly record struct ClaudeMessageInfo(string SessionKey, long WebSearches, DateTimeOffset RecordedAt);

internal sealed class ClaudeQuotaAdapter(ClaudeQuotaSignalStore signals) : IQuotaProviderAdapter
{
    public string ProviderId => "claude";

    public async Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(
        DateTimeOffset asOf, bool live, CancellationToken cancellationToken = default) =>
        FromInput(await signals.ReadUnifiedQuotaAsync(asOf, live, cancellationToken), asOf, cancellationToken);

    internal static IReadOnlyList<UnifiedPoolInput> FromInput(
        ClaudeForecastInput input, DateTimeOffset asOf, CancellationToken token) =>
        FromInput(new ClaudeQuotaEvidence(input), asOf, token);

    internal static IReadOnlyList<UnifiedPoolInput> FromInput(
        ClaudeQuotaEvidence evidence, DateTimeOffset asOf, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Clamp both clocks before materializing revisions, owners and profile changes.
        var input = evidence.Input;
        var snapshot = new ClaudeSnapshot(input with
        {
            GeneratedAt = input.GeneratedAt < asOf ? input.GeneratedAt : asOf,
            RecordedThrough = input.RecordedThrough < asOf ? input.RecordedThrough : asOf
        }, token);
        var settlements = ClaudeSideChargeReconciler.Settle(snapshot, evidence, token);
        var pools = new List<UnifiedPoolInput>();
        foreach (var person in snapshot.People)
        {
            var actor = person.Actor;
            var planStart = CurrentPlanStart(snapshot, actor);
            var singleOrg = !input.Links.Any(x => x.At <= snapshot.T && x.RecordedAt <= snapshot.K
                && x.AccountKey == actor.Account && x.OrgKey.Length > 0 && x.OrgKey != actor.Org);
            foreach (var windows in ClaudePools.Clusters(snapshot, actor).GroupBy(x => x.Id.LimitId))
            {
                token.ThrowIfCancellationRequested();
                var cluster = windows.Last();
                var id = cluster.Id;
                var plan = $"{id.Plan}:{actor.Tier}";
                var label = id.Scope is null ? (id.WindowMinutes == 300 ? "5h" : "7d") : $"7d · {id.Scope}";
                var key = new UnifiedPoolKey("claude", actor.Account, plan, id.LimitId, label, id.WindowMinutes);
                var readings = new List<UnifiedReading>();
                foreach (var (fact, owner, visible) in windows.SelectMany(w => w.Frames))
                {
                    if (owner.Tier != actor.Tier) continue;
                    var used = fact.Percent;
                    if (used is null && id.Scope is not null && fact.AllowanceWeekly is > 0)
                        used = fact.UsedWeekly / fact.AllowanceWeekly * 100;
                    if (used is not { } percent) continue;
                    var (_, step, rounding) = ClaudePools.Quantization(fact);
                    readings.Add(new(fact.At, percent, fact.Reset, step, rounding, plan, actor.Account,
                        AvailableAt: visible));
                }

                var calls = new List<UnifiedCall>();
                var spans = new List<(DateTimeOffset From, DateTimeOffset To)>();
                foreach (var c in snapshot.Calls)
                {
                    if (c.At < planStart || c.Payment == "credits" ||
                        c.Payment == "wrap_up" && id.LimitKind == ClaudeQuotaScopes.FiveHour)
                        continue;
                    if (c.Account is not null && c.Account != actor.Account ||
                        c.Org is not null && c.Org != actor.Org)
                        continue;
                    if (!Accepts(c.Model, c.At)) continue;
                    if (c.Owner is { Regime: not null } owner && (!actor.Same(owner) || actor.Tier != owner.Tier))
                    {
                        // Different account/org owner -> belongs elsewhere; same account/org under an
                        // unverified or transitional regime inside this pool's span -> mark gap rather
                        // than silently omitting spend across surrounding readings.
                        if (owner.Account == actor.Account && owner.Org == actor.Org)
                            spans.Add((c.At, c.At));
                        continue;
                    }
                    if (c.Owner is { PlanAmbiguous: true } ambigOwner && ambigOwner.Account == actor.Account && ambigOwner.Org == actor.Org)
                    {
                        spans.Add((c.At, c.At));
                        continue;
                    }
                    if (c.Account is null || c.Org is null && !singleOrg || c.Conflict || c.Payment == "conflict")
                    {
                        spans.Add((c.At, c.At));
                        continue;
                    }
                    var info = evidence.Messages.GetValueOrDefault(c.Key);
                    if (info.RecordedAt > snapshot.K) info = default;
                    var parts = c.Raw.Parts;
                    calls.Add(new(c.At, "claude", c.Model, c.Raw.Tier, parts.FreshInput, parts.CachedInput,
                        parts.CacheWrite5m, parts.CacheWrite1h, parts.Output, info.WebSearches,
                        AvailableAt: ClaudeSnapshot.Max(c.Visible, info.RecordedAt)));
                }
                foreach (var item in settlements)
                {
                    if (item.Account != actor.Account || item.Org is not null && item.Org != actor.Org) continue;
                    var at = item.Charge?.At ?? item.Gap!.Value.From;
                    if (item.Model is { } model && !Accepts(model, at)) continue;
                    if (item.Charge is { } charge)
                    {
                        if (charge.At < planStart) continue;
                        if (item.Org is null && !singleOrg) spans.Add((charge.At, charge.At.AddSeconds(120)));
                        else calls.Add(charge);
                    }
                    else if (item.Gap is { } gap && gap.To > planStart)
                        spans.Add((gap.From < planStart ? planStart : gap.From, gap.To));
                }

                var pool = UnifiedPoolBuilder.Build(key, readings, calls, spans, id.Members, asOf);
                if (pool.Readings.Count > 0) pools.Add(pool);

                // Native config only stores a display name (e.g. "Fable"). An explicit
                // membership list, including an explicit empty list, takes precedence.
                bool Accepts(string model, DateTimeOffset at)
                {
                    if (id.Scope is not { } scope) return true;
                    var window = windows.LastOrDefault(w => w.Id.Start <= at && at < w.Id.Reset) ?? cluster;
                    return window.Accepts(model) || scope.StartsWith("model:", StringComparison.Ordinal)
                        && window.Last.Fact.ApplicableModels is null && !input.Members.ContainsKey(scope)
                        && string.Equals(scope[6..], ClaudeModelPricing.FamilyOf(model), StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        return pools;
    }

    // Desktop charges and side calls may have no owner profile of their own.
    // Keep them out of the active plan if the account previously used a different tier.
    // Reuse ClaudeSnapshot's deduplicated visible profiles (excluding tied conflicting keys)
    // and resolve superseded half-written reads identically to ClaudeLogins.SetPlans, then
    // evaluate each At timestamp as an order-independent group.
    private static DateTimeOffset CurrentPlanStart(ClaudeSnapshot snapshot, ClaudeActor actor)
    {
        var resolved = ClaudeLogins.ResolveReplacements(
            snapshot.VisibleProfiles,
            x => (x.AccountKey, x.OrgKey),
            x => x.At,
            x => (x.Plan, x.Tier),
            x => x.SourceChannel is null ? x.Instance
                : x.SourceChannel.Length == 0 ? null
                : x.Instance + "\0" + x.SourceChannel,
            x => x.IngestedAt ?? x.RecordedAt);

        var start = DateTimeOffset.MinValue;
        foreach (var moment in resolved
            .Where(x => x.Item.Instance == actor.Instance
                && actor.Owns(x.Item.AccountKey, x.Item.OrgKey)
                && !(x.Replaced <= snapshot.K))
            .GroupBy(x => x.Item.At)
            .OrderByDescending(g => g.Key))
        {
            if (moment.Any(x => x.Item.Plan != actor.Plan || x.Item.Tier != actor.Tier))
                return start;
            start = moment.Key;
        }
        return DateTimeOffset.MinValue;
    }
}
