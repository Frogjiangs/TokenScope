namespace TokenScope.Core.Harnesses;

/// <summary>
/// Result of running <see cref="CrossHarnessDeduplicator.Deduplicate"/> over a batch of harness events,
/// including conservation-checked totals across both orthogonal axes (By Harness and By Billing Provider).
/// </summary>
public sealed record HarnessDedupBatchResult(
    IReadOnlyList<HarnessUsageEvent> Events,
    HarnessTokenBreakdown GlobalActiveExactTokens,
    HarnessTokenBreakdown GlobalActivePartialTokens,
    HarnessTokenBreakdown GlobalActiveEstimatedTokens,
    IReadOnlyDictionary<string, HarnessTokenBreakdown> ExactTokensByHarness,
    IReadOnlyDictionary<string, HarnessTokenBreakdown> ExactTokensByBillingProvider,
    bool IsExactConserved);

/// <summary>
/// Deterministic 4-tier authority deduplication and dual-layer attribution conservation engine.
/// <para>
/// Implements:
/// <list type="bullet">
///   <item><description>Authority lattice: T1 (10) &gt; T2 (20) &gt; T3 (30) &gt; T4 (40); T4 never enters exact totals.</description></item>
///   <item><description>OTel trace leaf-LLM-first suppression (parent <c>invoke_agent</c> rollup spans yield to child leaf LLM spans).</description></item>
///   <item><description>Active Tier-1 platform gating for Tier-2 OTLP (<c>corroboration_only</c> prevents CLI + OTLP double-counting).</description></item>
///   <item><description>Level 1 (<c>fp_resp</c>), Level 2 (<c>fp_turn</c> + session-level wrapper overlap), and Level 3 (<c>fp_tuple</c> ±5s exact 4-tuple) reconciliation.</description></item>
///   <item><description>Dual-layer decoupling: highest-authority event owns exact numeric counts while outer wrapper anchors (e.g. <c>t3_code</c>) override <c>HarnessId</c>, preserve <c>InnerHarnessId</c>, and propagate across fork/subagent lineage.</description></item>
/// </list>
/// </para>
/// </summary>
public static class CrossHarnessDeduplicator
{
    private static readonly HashSet<string> LeafLlmOperationNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat",
        "text_completion",
        "generate_content",
        "embeddings"
    };

    private static readonly HashSet<string> ParentRollupOperationNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "invoke_agent",
        "create_agent",
        "execute_tool",
        "chain"
    };

    /// <summary>
    /// Normalizes orthogonal fields, token invariants, exactness rules, and primary/content fingerprints
    /// for a single event without changing its authority tier or lineage.
    /// </summary>
    public static HarnessUsageEvent NormalizeEvent(HarnessUsageEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var harnessId = HarnessIds.Normalize(input.HarnessId);
        var innerHarnessId = string.IsNullOrWhiteSpace(input.InnerHarnessId)
            ? null
            : HarnessIds.Normalize(input.InnerHarnessId);
        if (string.Equals(innerHarnessId, harnessId, StringComparison.Ordinal)
            || string.Equals(innerHarnessId, HarnessIds.Unknown, StringComparison.Ordinal))
        {
            innerHarnessId = null;
        }

        var billingProviderId = BillingProviderIds.Resolve(
            input.BillingProviderId,
            input.ModelNormalized ?? input.ModelRaw);
        var modelNormalized = HarnessFingerprints.NormalizeModel(
            input.ModelNormalized ?? input.ModelRaw);
        var platformEnv = HarnessPlatformEnvs.Normalize(input.PlatformEnv);

        var fresh = Math.Max(0L, input.FreshInputTokens);
        var cached = Math.Max(0L, input.CachedInputTokens);
        var write5m = Math.Max(0L, input.CacheWrite5mTokens);
        var write1h = Math.Max(0L, input.CacheWrite1hTokens);
        var output = Math.Max(0L, input.OutputTokens);
        var reasoning = Math.Clamp(Math.Max(0L, input.ReasoningOutputTokens), 0L, output);

        // Tier 4 fallback estimates can never pollute the exact layer.
        var exactness = input.HarnessSourceTier == HarnessSourceTier.FallbackEstimate
            ? HarnessExactness.Estimated
            : input.Exactness;

        var isLeaf = ResolveLeafLlmFlag(input.OperationName, input.IsLeafLlmOperation);
        var accountHintHash = !string.IsNullOrWhiteSpace(input.AccountHintHash)
            ? input.AccountHintHash.Trim()
            : input.QuotaPoolRef?.AccountHash;

        var quotaPoolRef = input.QuotaPoolRef is { IsValid: true } validPool
            && input.BillingMode == BillingMode.SubscriptionPool
            ? validPool with { BillingProviderId = BillingProviderIds.Normalize(validPool.BillingProviderId) }
            : null;

        var locatorHash = string.IsNullOrWhiteSpace(input.SourceLocatorHash)
            ? HarnessFingerprints.HashLocator($"{harnessId}|{input.SessionId}")
            : input.SourceLocatorHash.Trim();

        var normalized = input with
        {
            HarnessId = harnessId,
            InnerHarnessId = innerHarnessId,
            BillingProviderId = billingProviderId,
            QuotaPoolRef = quotaPoolRef,
            AccountHintHash = accountHintHash,
            ModelNormalized = modelNormalized,
            FreshInputTokens = fresh,
            CachedInputTokens = cached,
            CacheWrite5mTokens = write5m,
            CacheWrite1hTokens = write1h,
            OutputTokens = output,
            ReasoningOutputTokens = reasoning,
            Exactness = exactness,
            IsLeafLlmOperation = isLeaf,
            PlatformEnv = platformEnv,
            SourceLocatorHash = locatorHash
        };

        var (dedupLevel, dedupFingerprint) = string.IsNullOrWhiteSpace(normalized.DedupFingerprint)
            ? HarnessFingerprints.ComputePrimaryFingerprint(normalized)
            : (normalized.DedupLevel == HarnessDedupLevel.None
                ? HarnessFingerprints.ComputePrimaryFingerprint(normalized).Level
                : normalized.DedupLevel,
               normalized.DedupFingerprint.Trim().ToLowerInvariant());

        var contentFingerprint = string.IsNullOrWhiteSpace(normalized.ContentFingerprint)
            ? HarnessFingerprints.ComputeContentFingerprint(normalized)
            : normalized.ContentFingerprint.Trim().ToLowerInvariant();

        return normalized with
        {
            DedupLevel = dedupLevel,
            DedupFingerprint = dedupFingerprint,
            ContentFingerprint = contentFingerprint
        };
    }

    /// <summary>
    /// Deduplicates an event batch across all 4 authority tiers, applies OTLP active-T1 gating,
    /// suppresses parent OTel rollup spans when leaf LLM spans exist, and applies dual-layer
    /// outer-wrapper attribution with subagent/fork lineage inheritance.
    /// </summary>
    public static HarnessDedupBatchResult Deduplicate(
        IReadOnlyList<HarnessUsageEvent> events,
        HarnessDedupContext? context = null)
        => Deduplicate(events, context, forPersistence: false);

    internal static HarnessDedupBatchResult Deduplicate(
        IReadOnlyList<HarnessUsageEvent> events,
        HarnessDedupContext? context,
        bool forPersistence)
    {
        ArgumentNullException.ThrowIfNull(events);
        var effectiveContext = context ?? HarnessDedupContext.Empty;

        if (events.Count == 0)
        {
            return new HarnessDedupBatchResult(
                Array.Empty<HarnessUsageEvent>(),
                HarnessTokenBreakdown.Empty,
                HarnessTokenBreakdown.Empty,
                HarnessTokenBreakdown.Empty,
                new Dictionary<string, HarnessTokenBreakdown>(StringComparer.Ordinal),
                new Dictionary<string, HarnessTokenBreakdown>(StringComparer.Ordinal),
                IsExactConserved: true);
        }

        // The public batch result has one entry per input. The store has one row per key,
        // so only its deterministic representative can participate in arbitration or writes.
        var states = new WorkingState[events.Count];
        var seenEventKeys = new Dictionary<string, int>(StringComparer.Ordinal);
        var count = 0;
        for (var i = 0; i < events.Count; i++)
        {
            var normalized = NormalizeEvent(events[i]);
            var state = new WorkingState(normalized);
            if (seenEventKeys.TryGetValue(normalized.EventKey, out var winnerIndex))
            {
                var previous = states[winnerIndex];
                var replace = CompareSameKey(normalized, previous.Event) < 0;
                if (forPersistence)
                {
                    if (replace)
                    {
                        states[winnerIndex] = state;
                    }

                    continue;
                }

                var duplicate = replace ? previous : state;
                duplicate.SupersedeState = HarnessSupersedeState.Duplicate;
                duplicate.SupersededByKey = null;
                if (replace) seenEventKeys[normalized.EventKey] = count;
            }
            else
            {
                seenEventKeys[normalized.EventKey] = count;
            }

            states[count++] = state;
        }

        if (forPersistence)
        {
            Array.Resize(ref states, count);
            Array.Sort(states, static (left, right) =>
            {
                var tier = left.Event.HarnessSourceTier.CompareTo(right.Event.HarnessSourceTier);
                if (tier != 0) return tier;
                var time = left.Event.ObservedAt.CompareTo(right.Event.ObservedAt);
                return time != 0 ? time : string.CompareOrdinal(left.Event.EventKey, right.Event.EventKey);
            });
        }

        // Step A: OTel trace leaf-LLM-first rule (prevent invoke_agent / execute_tool + leaf chat double-count).
        ApplyTraceLeafLlmPrecedence(states);

        // Step B: Active Tier-1 gating for Tier-2 OTLP events (prevent CLI + OTLP simultaneous double-count).
        ApplyActiveTier1Gate(states, effectiveContext);

        // Collect dynamic wrapper attribution claims discovered from superseded wrapper events + explicit anchors.
        var wrapperClaimsByResponse = new Dictionary<(string InnerHarness, string ResponseId), string>();
        var wrapperClaimsByTurn = new Dictionary<string, string>(StringComparer.Ordinal);
        var wrapperClaimsBySession = new Dictionary<(string InnerHarness, string Session), string>();

        SeedExplicitWrapperAnchors(
            effectiveContext,
            wrapperClaimsByResponse,
            wrapperClaimsByTurn,
            wrapperClaimsBySession);

        // Step C: Level 1 fp_resp arbitration across all tiers (plus linking corroboration_only OTLP if T1 matches).
        ApplyLevel1ResponseArbitration(states, wrapperClaimsByResponse);

        // Step D: Level 2 fp_turn & session-level wrapper arbitration (generalized T3 <-> Native protocol).
        ApplyLevel2TurnAndSessionWrapperArbitration(states, wrapperClaimsByTurn, wrapperClaimsBySession);

        // Step E: Level 3 fp_tuple (±5s exact 4-token-tuple) cross-tier OTLP/wrapper <-> T1 reconciliation.
        if (!forPersistence)
        {
            ApplyLevel3TupleReconciliation(states);
        }

        // Step F: Dual-layer attribution overlay + subagent/fork lineage inheritance (preserves exact numeric owner).
        ApplyAttributionAndLineageInheritance(
            states,
            wrapperClaimsByResponse,
            wrapperClaimsByTurn,
            wrapperClaimsBySession);

        // Finalize events and verify conservation invariant across both orthogonal axes.
        var finalized = new HarnessUsageEvent[states.Length];
        var globalExact = HarnessTokenBreakdown.Empty;
        var globalPartial = HarnessTokenBreakdown.Empty;
        var globalEstimated = HarnessTokenBreakdown.Empty;
        var exactByHarness = new Dictionary<string, HarnessTokenBreakdown>(StringComparer.Ordinal);
        var exactByProvider = new Dictionary<string, HarnessTokenBreakdown>(StringComparer.Ordinal);

        for (var i = 0; i < states.Length; i++)
        {
            var finalEvent = states[i].ToFinalEvent();
            finalized[i] = finalEvent;

            if (finalEvent.SupersedeState != HarnessSupersedeState.Active)
            {
                continue;
            }

            var tokens = finalEvent.Tokens;
            switch (finalEvent.Exactness)
            {
                case HarnessExactness.Exact:
                    globalExact = globalExact.Add(tokens);
                    exactByHarness[finalEvent.HarnessId] = exactByHarness.TryGetValue(finalEvent.HarnessId, out var hSum)
                        ? hSum.Add(tokens)
                        : tokens;
                    exactByProvider[finalEvent.BillingProviderId] = exactByProvider.TryGetValue(finalEvent.BillingProviderId, out var pSum)
                        ? pSum.Add(tokens)
                        : tokens;
                    break;
                case HarnessExactness.Partial:
                    globalPartial = globalPartial.Add(tokens);
                    break;
                default:
                    globalEstimated = globalEstimated.Add(tokens);
                    break;
            }
        }

        var sumByHarness = HarnessTokenBreakdown.Empty;
        foreach (var pair in exactByHarness)
        {
            sumByHarness = sumByHarness.Add(pair.Value);
        }

        var sumByProvider = HarnessTokenBreakdown.Empty;
        foreach (var pair in exactByProvider)
        {
            sumByProvider = sumByProvider.Add(pair.Value);
        }

        var isConserved = sumByHarness == globalExact && sumByProvider == globalExact;
        if (!isConserved)
        {
            throw new InvalidOperationException(
                $"Cross-harness conservation invariant violated: globalExact={globalExact.TotalTokens}, "
                + $"sumByHarness={sumByHarness.TotalTokens}, sumByProvider={sumByProvider.TotalTokens}.");
        }

        return new HarnessDedupBatchResult(
            finalized,
            globalExact,
            globalPartial,
            globalEstimated,
            exactByHarness,
            exactByProvider,
            IsExactConserved: true);
    }

    private static int CompareSameKey(HarnessUsageEvent left, HarnessUsageEvent right)
    {
        var authority = CompareAuthority(left, right);
        if (authority != 0 || left == right) return authority;

        // Keep explicit wrapper attribution when one copy has it. Source order is not evidence.
        var wrapped = (right.InnerHarnessId is not null).CompareTo(left.InnerHarnessId is not null);
        if (wrapped != 0) return wrapped;
        var locator = string.CompareOrdinal(left.SourceLocatorHash, right.SourceLocatorHash);
        if (locator != 0) return locator;
        var position = string.CompareOrdinal(left.SourcePosition, right.SourcePosition);
        if (position != 0) return position;

        // Equal token fingerprints can still carry different timestamps, costs or lineage.
        return string.CompareOrdinal(
            System.Text.Json.JsonSerializer.Serialize(left),
            System.Text.Json.JsonSerializer.Serialize(right));
    }

    /// <summary>
    /// Deterministic tie-break comparison between two candidate events sharing an identity key.
    /// Negative means <paramref name="left"/> outranks <paramref name="right"/>.
    /// </summary>
    public static int CompareAuthority(HarnessUsageEvent left, HarnessUsageEvent right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        var tierComparison = ((int)left.HarnessSourceTier).CompareTo((int)right.HarnessSourceTier);
        if (tierComparison != 0)
        {
            return tierComparison;
        }

        var exactnessComparison = ((int)left.Exactness).CompareTo((int)right.Exactness);
        if (exactnessComparison != 0)
        {
            return exactnessComparison;
        }

        var leftContent = left.ContentFingerprint ?? HarnessFingerprints.ComputeContentFingerprint(left);
        var rightContent = right.ContentFingerprint ?? HarnessFingerprints.ComputeContentFingerprint(right);
        var contentComparison = string.CompareOrdinal(leftContent, rightContent);
        if (contentComparison != 0)
        {
            return contentComparison;
        }

        return string.CompareOrdinal(left.EventKey, right.EventKey);
    }

    /// <summary>
    /// Checks whether two events match under the Level 3 deterministic 4-token-tuple + ±5s rule.
    /// </summary>
    public static bool MatchesLevel3Tuple(HarnessUsageEvent higherTier, HarnessUsageEvent lowerTier)
    {
        ArgumentNullException.ThrowIfNull(higherTier);
        ArgumentNullException.ThrowIfNull(lowerTier);

        if (string.IsNullOrWhiteSpace(higherTier.SessionId) || string.IsNullOrWhiteSpace(lowerTier.SessionId))
        {
            return false;
        }

        if (!string.Equals(higherTier.ExecutionHarnessId, lowerTier.ExecutionHarnessId, StringComparison.Ordinal))
        {
            return false;
        }

        // A missing ID permits the tuple fallback. A directional metric can veto it, too.
        if (DifferentIds(higherTier.ResponseId ?? higherTier.MetricResponseId,
                lowerTier.ResponseId ?? lowerTier.MetricResponseId)
            || DifferentIds(higherTier.TurnId, lowerTier.TurnId))
        {
            return false;
        }

        var higherProvider = BillingProviderIds.Normalize(higherTier.BillingProviderId);
        var lowerProvider = BillingProviderIds.Normalize(lowerTier.BillingProviderId);
        if (higherProvider != BillingProviderIds.Unknown && lowerProvider != BillingProviderIds.Unknown
            && higherProvider != lowerProvider)
        {
            return false;
        }

        if (!string.Equals(
                higherTier.SessionId.Trim(),
                lowerTier.SessionId.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var higherModel = HarnessFingerprints.NormalizeModel(higherTier.ModelNormalized ?? higherTier.ModelRaw);
        var lowerModel = HarnessFingerprints.NormalizeModel(lowerTier.ModelNormalized ?? lowerTier.ModelRaw);
        if (!string.Equals(higherModel, lowerModel, StringComparison.Ordinal))
        {
            return false;
        }

        var deltaSeconds = Math.Abs((higherTier.ObservedAt - lowerTier.ObservedAt).TotalSeconds);
        if (deltaSeconds > HarnessFingerprints.TupleBucketSeconds)
        {
            return false;
        }

        var higherTokens = higherTier.Tokens;
        var lowerTokens = lowerTier.Tokens;
        return Math.Max(0L, higherTokens.FreshInputTokens) == Math.Max(0L, lowerTokens.FreshInputTokens)
            && Math.Max(0L, higherTokens.CachedInputTokens) == Math.Max(0L, lowerTokens.CachedInputTokens)
            && higherTokens.CacheWriteTotalTokens == lowerTokens.CacheWriteTotalTokens
            && Math.Max(0L, higherTokens.OutputTokens) == Math.Max(0L, lowerTokens.OutputTokens);
    }

    internal static bool DifferentIds(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second)
        && !string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true if <paramref name="wrapperCandidate"/> is an outer shell (such as <c>t3_code</c>)
    /// wrapping <paramref name="innerEvent"/>'s execution harness.
    /// </summary>
    public static bool IsOuterWrapperFor(HarnessUsageEvent wrapperCandidate, HarnessUsageEvent innerEvent)
    {
        ArgumentNullException.ThrowIfNull(wrapperCandidate);
        ArgumentNullException.ThrowIfNull(innerEvent);

        var outerHarness = HarnessIds.Normalize(wrapperCandidate.HarnessId);
        var innerExec = innerEvent.ExecutionHarnessId;
        if (string.Equals(outerHarness, innerExec, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(wrapperCandidate.InnerHarnessId)
            && string.Equals(HarnessIds.Normalize(wrapperCandidate.InnerHarnessId), innerExec, StringComparison.Ordinal))
        {
            return true;
        }

        return HarnessRegistryDefaults.IsWrapperShell(outerHarness);
    }

    internal static bool ResolveLeafLlmFlag(string? operationName, bool explicitFlag)
    {
        if (string.IsNullOrWhiteSpace(operationName))
        {
            return explicitFlag;
        }

        var trimmed = operationName.Trim();
        if (ParentRollupOperationNames.Contains(trimmed))
        {
            return false;
        }

        if (LeafLlmOperationNames.Contains(trimmed))
        {
            return true;
        }

        return explicitFlag;
    }

    private static void ApplyTraceLeafLlmPrecedence(WorkingState[] states)
    {
        var byTrace = new Dictionary<string, List<WorkingState>>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in states)
        {
            if (state.SupersedeState != HarnessSupersedeState.Active)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(state.Event.TraceId) || string.IsNullOrWhiteSpace(state.Event.SpanId))
            {
                continue;
            }

            var traceKey = state.Event.TraceId.Trim().ToLowerInvariant();
            if (!byTrace.TryGetValue(traceKey, out var list))
            {
                list = [];
                byTrace[traceKey] = list;
            }

            list.Add(state);
        }

        foreach (var pair in byTrace)
        {
            var traceSpans = pair.Value;
            if (traceSpans.Count < 2)
            {
                continue;
            }

            var bySpanId = new Dictionary<string, WorkingState>(StringComparer.OrdinalIgnoreCase);
            var hasLogs = false;
            foreach (var span in traceSpans)
            {
                if (span.Event.IsOtlpLog)
                {
                    hasLogs = true;
                    continue;
                }

                var spanId = span.Event.SpanId!.Trim().ToLowerInvariant();
                if (!bySpanId.ContainsKey(spanId))
                {
                    bySpanId[spanId] = span;
                }
            }

            // Any span in the trace graph that is an ancestor of another usage-bearing span
            // (via ParentSpanId) must be downgraded to non-leaf even if its OperationName is non-standard.
            var ancestorSpanIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var span in traceSpans)
            {
                if (span.Event.Exactness != HarnessExactness.Exact || span.Event.TotalTokens <= 0)
                {
                    continue;
                }

                var selfSpanId = span.Event.SpanId!.Trim().ToLowerInvariant();
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selfSpanId };
                var currentParent = span.Event.ParentSpanId?.Trim().ToLowerInvariant();
                while (!string.IsNullOrEmpty(currentParent) && visited.Add(currentParent))
                {
                    ancestorSpanIds.Add(currentParent);
                    if (bySpanId.TryGetValue(currentParent, out var parentState))
                    {
                        currentParent = parentState.Event.ParentSpanId?.Trim().ToLowerInvariant();
                    }
                    else
                    {
                        break;
                    }
                }
            }

            if (ancestorSpanIds.Count > 0)
            {
                foreach (var span in traceSpans)
                {
                    // An attached log stays a candidate until a descendant span proves coverage.
                    var spanId = span.Event.SpanId!.Trim().ToLowerInvariant();
                    if (!span.Event.IsOtlpLog && ancestorSpanIds.Contains(spanId))
                    {
                        span.EffectiveIsLeafLlmOperation = false;
                    }
                }
            }

            var forSpans = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var forLogs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var leafSpans = traceSpans
                .Where(static s => s.EffectiveIsLeafLlmOperation && s.Event.Exactness == HarnessExactness.Exact
                    && s.Event.TotalTokens > 0)
                .OrderBy(static s => s.Event.EventKey, StringComparer.Ordinal)
                .ToList();

            foreach (var leaf in leafSpans)
            {
                var leafSpanId = leaf.Event.SpanId!.Trim().ToLowerInvariant();
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { leafSpanId };
                var currentParent = leaf.Event.ParentSpanId?.Trim().ToLowerInvariant();
                while (!string.IsNullOrEmpty(currentParent) && visited.Add(currentParent))
                {
                    forSpans.TryAdd(currentParent, leaf.Event.EventKey);
                    if (hasLogs && !leaf.Event.IsOtlpLog) forLogs.TryAdd(currentParent, leaf.Event.EventKey);

                    if (bySpanId.TryGetValue(currentParent, out var parentState))
                    {
                        currentParent = parentState.Event.ParentSpanId?.Trim().ToLowerInvariant();
                    }
                    else
                    {
                        break;
                    }
                }
            }

            if (forSpans.Count == 0)
            {
                continue;
            }

            foreach (var span in traceSpans)
            {
                var winners = span.Event.IsOtlpLog ? forLogs : forSpans;
                var spanId = span.Event.SpanId!.Trim().ToLowerInvariant();
                if (winners.TryGetValue(spanId, out var leafKey))
                {
                    span.EffectiveIsLeafLlmOperation = false;
                    span.SupersedeState = HarnessSupersedeState.SupersededByHigherTier;
                    span.SupersededByKey = leafKey;
                }
            }
        }
    }

    private static void ApplyActiveTier1Gate(WorkingState[] states, HarnessDedupContext context)
    {
        foreach (var state in states)
        {
            if (state.SupersedeState != HarnessSupersedeState.Active)
            {
                continue;
            }

            if (state.Event.HarnessSourceTier != HarnessSourceTier.VerifiedOtlpGenAi)
            {
                continue;
            }

            if (context.IsTier1ActiveFor(state.Event))
            {
                state.SupersedeState = HarnessSupersedeState.CorroborationOnly;
            }
        }
    }

    private static void SeedExplicitWrapperAnchors(
        HarnessDedupContext context,
        Dictionary<(string InnerHarness, string ResponseId), string> wrapperClaimsByResponse,
        Dictionary<string, string> wrapperClaimsByTurn,
        Dictionary<(string InnerHarness, string Session), string> wrapperClaimsBySession)
    {
        if (context.WrapperAnchors is not { Count: > 0 })
        {
            return;
        }

        foreach (var anchor in context.WrapperAnchors)
        {
            var outer = HarnessIds.Normalize(anchor.OuterHarnessId);
            var inner = HarnessIds.Normalize(anchor.InnerHarnessId);
            if (string.Equals(outer, HarnessIds.Unknown, StringComparison.Ordinal)
                || string.Equals(inner, HarnessIds.Unknown, StringComparison.Ordinal)
                || string.Equals(outer, inner, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(anchor.ResponseId))
            {
                var respKey = anchor.ResponseId.Trim().ToLowerInvariant();
                wrapperClaimsByResponse.TryAdd((inner, respKey), outer);
            }

            if (!string.IsNullOrWhiteSpace(anchor.CanonicalSessionId))
            {
                var canonicalSession = anchor.CanonicalSessionId.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(anchor.NativeTurnId))
                {
                    var fpTurn = HarnessFingerprints.ComputeLevel2TurnFingerprint(
                        inner,
                        canonicalSession,
                        anchor.NativeTurnId);
                    wrapperClaimsByTurn.TryAdd(fpTurn, outer);
                }
                else
                {
                    wrapperClaimsBySession.TryAdd((inner, canonicalSession), outer);
                }
            }

            if (!string.IsNullOrWhiteSpace(anchor.RootSessionId))
            {
                var rootSession = anchor.RootSessionId.Trim().ToLowerInvariant();
                wrapperClaimsBySession.TryAdd((inner, rootSession), outer);
            }
        }
    }

    private static void ApplyLevel1ResponseArbitration(
        WorkingState[] states,
        Dictionary<(string InnerHarness, string ResponseId), string> wrapperClaimsByResponse)
    {
        var groups = new Dictionary<string, List<WorkingState>>(StringComparer.Ordinal);
        foreach (var state in states)
        {
            if (state.SupersedeState is not (HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(state.Event.ResponseId))
            {
                continue;
            }

            var fpResp = HarnessFingerprints.ComputeLevel1ResponseFingerprint(
                state.Event.BillingProviderId,
                state.Event.ResponseId);
            if (!groups.TryGetValue(fpResp, out var list))
            {
                list = [];
                groups[fpResp] = list;
            }

            list.Add(state);
        }

        foreach (var pair in groups)
        {
            var candidates = pair.Value;
            if (candidates.Count < 2)
            {
                continue;
            }

            // Pick winner among Active candidates first; if all are CorroborationOnly, none promotes to Active.
            var activeCandidates = candidates
                .Where(static c => c.SupersedeState == HarnessSupersedeState.Active)
                .ToList();
            if (activeCandidates.Count == 0)
            {
                continue;
            }

            activeCandidates.Sort(static (a, b) => CompareAuthority(a.Event, b.Event));
            var winner = activeCandidates[0];

            foreach (var candidate in candidates)
            {
                if (ReferenceEquals(candidate, winner))
                {
                    continue;
                }

                if (candidate.Event.HarnessSourceTier > winner.Event.HarnessSourceTier)
                {
                    candidate.SupersedeState = HarnessSupersedeState.SupersededByHigherTier;
                    candidate.SupersededByKey = winner.Event.EventKey;

                    if (IsOuterWrapperFor(candidate.Event, winner.Event))
                    {
                        wrapperClaimsByResponse.TryAdd(
                            (winner.Event.ExecutionHarnessId, winner.Event.ResponseId!.Trim().ToLowerInvariant()),
                            candidate.Event.HarnessId);
                        winner.ApplyOuterWrapperAttribution(candidate.Event.HarnessId);
                    }
                }
                else if (candidate.Event.HarnessSourceTier == winner.Event.HarnessSourceTier)
                {
                    if (string.Equals(
                            candidate.Event.ContentFingerprint,
                            winner.Event.ContentFingerprint,
                            StringComparison.Ordinal))
                    {
                        candidate.SupersedeState = HarnessSupersedeState.Duplicate;
                        candidate.SupersededByKey = winner.Event.EventKey;
                    }
                    else
                    {
                        candidate.SupersedeState = HarnessSupersedeState.Conflict;
                        candidate.SupersededByKey = winner.Event.EventKey;
                    }
                }
            }
        }
    }

    private static void ApplyLevel2TurnAndSessionWrapperArbitration(
        WorkingState[] states,
        Dictionary<string, string> wrapperClaimsByTurn,
        Dictionary<(string InnerHarness, string Session), string> wrapperClaimsBySession)
    {
        // Index all Active/CorroborationOnly events that have (ExecutionHarnessId, SessionId, TurnId) by fp_turn.
        var byTurn = new Dictionary<string, List<WorkingState>>(StringComparer.Ordinal);
        var higherBySession = new Dictionary<(string InnerHarness, string Session), List<WorkingState>>();

        foreach (var state in states)
        {
            if (state.SupersedeState is not (HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(state.Event.SessionId))
            {
                continue;
            }

            var execHarness = state.Event.ExecutionHarnessId;
            var sessionKey = state.Event.SessionId.Trim().ToLowerInvariant();

            if (state.SupersedeState == HarnessSupersedeState.Active
                && state.Event.HarnessSourceTier <= HarnessSourceTier.VerifiedOtlpGenAi)
            {
                var key = (execHarness, sessionKey);
                if (!higherBySession.TryGetValue(key, out var sessList))
                {
                    sessList = [];
                    higherBySession[key] = sessList;
                }

                sessList.Add(state);
            }

            if (!string.IsNullOrWhiteSpace(state.Event.TurnId))
            {
                var fpTurn = HarnessFingerprints.ComputeLevel2TurnFingerprint(
                    execHarness,
                    sessionKey,
                    state.Event.TurnId);
                if (!byTurn.TryGetValue(fpTurn, out var list))
                {
                    list = [];
                    byTurn[fpTurn] = list;
                }

                list.Add(state);
            }
        }

        // 1) Turn-level L2 arbitration.
        foreach (var pair in byTurn)
        {
            var fpTurn = pair.Key;
            var group = pair.Value;
            if (group.Count < 2)
            {
                continue;
            }

            var activeGroup = group
                .Where(static s => s.SupersedeState == HarnessSupersedeState.Active)
                .ToList();
            if (activeGroup.Count == 0)
            {
                continue;
            }

            var minTier = activeGroup.Min(static s => s.Event.HarnessSourceTier);
            var minTierMembers = activeGroup
                .Where(s => s.Event.HarnessSourceTier == minTier)
                .OrderBy(static s => s.Event, Comparer<HarnessUsageEvent>.Create(CompareAuthority))
                .ToList();
            var primaryWinner = minTierMembers[0];

            // Any lower-authority event in the same fp_turn yields to the highest-authority tier.
            foreach (var member in group)
            {
                if (member.Event.HarnessSourceTier > minTier)
                {
                    member.SupersedeState = HarnessSupersedeState.SupersededByHigherTier;
                    member.SupersededByKey = primaryWinner.Event.EventKey;

                    if (IsOuterWrapperFor(member.Event, primaryWinner.Event))
                    {
                        wrapperClaimsByTurn.TryAdd(fpTurn, member.Event.HarnessId);
                        foreach (var winner in minTierMembers)
                        {
                            winner.ApplyOuterWrapperAttribution(member.Event.HarnessId);
                        }
                    }
                }
            }

            // Within the same minTier: if multiple events have NO ResponseId (e.g., two T3 wrapper turn records
            // for the same turn), deduplicate deterministically; if they have distinct ResponseIds (e.g., multi-call
            // T1 responses inside one turn), ALL distinct ResponseIds remain Active!
            var noRespSameTier = minTierMembers
                .Where(static s => string.IsNullOrWhiteSpace(s.Event.ResponseId))
                .ToList();
            if (noRespSameTier.Count > 1)
            {
                var turnWinner = noRespSameTier[0];
                for (var i = 1; i < noRespSameTier.Count; i++)
                {
                    var other = noRespSameTier[i];
                    if (string.Equals(
                            other.Event.ContentFingerprint,
                            turnWinner.Event.ContentFingerprint,
                            StringComparison.Ordinal))
                    {
                        other.SupersedeState = HarnessSupersedeState.Duplicate;
                        other.SupersededByKey = turnWinner.Event.EventKey;
                    }
                    else
                    {
                        other.SupersedeState = HarnessSupersedeState.Conflict;
                        other.SupersededByKey = turnWinner.Event.EventKey;
                    }
                }
            }
        }

        // 2) Session-level wrapper overlap (e.g., T3 Code -> Antigravity / OpenCode where wrapper has no TurnId).
        foreach (var state in states)
        {
            if (state.SupersedeState != HarnessSupersedeState.Active)
            {
                continue;
            }

            if (state.Event.HarnessSourceTier < HarnessSourceTier.WrapperHarnessTurn)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(state.Event.InnerHarnessId)
                || string.IsNullOrWhiteSpace(state.Event.SessionId))
            {
                continue;
            }

            // Turn-level events with TurnId are handled by L2 above (unless no higher-tier had TurnId).
            var sessionKey = (state.Event.ExecutionHarnessId, state.Event.SessionId.Trim().ToLowerInvariant());
            if (!higherBySession.TryGetValue(sessionKey, out var higherList) || higherList.Count == 0)
            {
                continue;
            }

            var activeHigherList = higherList
                .Where(static h => h.SupersedeState == HarnessSupersedeState.Active)
                .ToList();
            if (activeHigherList.Count == 0)
            {
                continue;
            }

            var hasMatchingHigher = string.IsNullOrWhiteSpace(state.Event.TurnId)
                || activeHigherList.All(static h => string.IsNullOrWhiteSpace(h.Event.TurnId));
            if (!hasMatchingHigher)
            {
                continue;
            }

            activeHigherList.Sort(static (a, b) => CompareAuthority(a.Event, b.Event));
            var winner = activeHigherList[0];
            state.SupersedeState = HarnessSupersedeState.SupersededByHigherTier;
            state.SupersededByKey = winner.Event.EventKey;

            if (IsOuterWrapperFor(state.Event, winner.Event))
            {
                wrapperClaimsBySession.TryAdd(sessionKey, state.Event.HarnessId);
                foreach (var higher in activeHigherList)
                {
                    higher.ApplyOuterWrapperAttribution(state.Event.HarnessId);
                }
            }
        }
    }

    private static void ApplyLevel3TupleReconciliation(WorkingState[] states)
    {
        // Build index of Active higher-tier events (T1 / T2) by (ExecutionHarness, Session, Model, 4-token-tuple)
        // so that lower-tier events (e.g., T2 OTLP without ResponseId vs T1 native JSONL) reconcile within ±5s 1-to-1.
        var higherCandidates = states
            .Where(static s => s.SupersedeState == HarnessSupersedeState.Active
                               && s.Event.HarnessSourceTier <= HarnessSourceTier.VerifiedOtlpGenAi
                               && !string.IsNullOrWhiteSpace(s.Event.SessionId))
            .OrderBy(static s => s.Event, Comparer<HarnessUsageEvent>.Create(CompareAuthority))
            .ToList();

        if (higherCandidates.Count == 0)
        {
            return;
        }

        // Group higher candidates by deterministic fp_tuple across buckets {-1, 0, +1} for O(1) lookup.
        var bucketMap = new Dictionary<string, List<WorkingState>>(StringComparer.Ordinal);
        foreach (var higher in higherCandidates)
        {
            var execHarness = higher.Event.ExecutionHarnessId;
            var model = higher.Event.ModelNormalized ?? higher.Event.ModelRaw;
            var tokens = higher.Event.Tokens;
            for (var offset = -1L; offset <= 1L; offset++)
            {
                var fp = HarnessFingerprints.ComputeLevel3TupleFingerprint(
                    execHarness,
                    higher.Event.SessionId,
                    model,
                    higher.Event.ObservedAt,
                    tokens,
                    offset);
                if (!bucketMap.TryGetValue(fp, out var list))
                {
                    list = [];
                    bucketMap[fp] = list;
                }

                list.Add(higher);
            }
        }

        var matchedHigherKeys = new HashSet<string>(StringComparer.Ordinal);

        var lowerCandidates = states
            .Where(static s => s.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
                               && s.Event.HarnessSourceTier >= HarnessSourceTier.VerifiedOtlpGenAi
                               && !string.IsNullOrWhiteSpace(s.Event.SessionId))
            .OrderBy(static s => s.Event.ObservedAt)
            .ThenBy(static s => s.Event.EventKey, StringComparer.Ordinal)
            .ToList();

        foreach (var lower in lowerCandidates)
        {
            var fp = HarnessFingerprints.ComputeLevel3TupleFingerprint(
                lower.Event.ExecutionHarnessId,
                lower.Event.SessionId,
                lower.Event.ModelNormalized ?? lower.Event.ModelRaw,
                lower.Event.ObservedAt,
                lower.Event.Tokens);

            if (!bucketMap.TryGetValue(fp, out var possibleMatches))
            {
                continue;
            }

            WorkingState? bestHigher = null;
            double bestDeltaSeconds = double.MaxValue;
            foreach (var higher in possibleMatches)
            {
                if (higher.SupersedeState != HarnessSupersedeState.Active
                    || higher.Event.HarnessSourceTier >= lower.Event.HarnessSourceTier)
                {
                    continue;
                }

                if (matchedHigherKeys.Contains(higher.Event.EventKey))
                {
                    continue;
                }

                if (!MatchesLevel3Tuple(higher.Event, lower.Event))
                {
                    continue;
                }

                var delta = Math.Abs((higher.Event.ObservedAt - lower.Event.ObservedAt).TotalSeconds);
                if (bestHigher is null
                    || delta < bestDeltaSeconds
                    || (delta == bestDeltaSeconds && CompareAuthority(higher.Event, bestHigher.Event) < 0))
                {
                    bestHigher = higher;
                    bestDeltaSeconds = delta;
                }
            }

            if (bestHigher is not null)
            {
                matchedHigherKeys.Add(bestHigher.Event.EventKey);
                lower.SupersedeState = HarnessSupersedeState.SupersededByHigherTier;
                lower.SupersededByKey = bestHigher.Event.EventKey;

                if (IsOuterWrapperFor(lower.Event, bestHigher.Event))
                {
                    bestHigher.ApplyOuterWrapperAttribution(lower.Event.HarnessId);
                }
            }
        }
    }

    private static void ApplyAttributionAndLineageInheritance(
        WorkingState[] states,
        Dictionary<(string InnerHarness, string ResponseId), string> wrapperClaimsByResponse,
        Dictionary<string, string> wrapperClaimsByTurn,
        Dictionary<(string InnerHarness, string Session), string> wrapperClaimsBySession)
    {
        // Pass 1: Direct response / turn / session anchor overlay onto Active events.
        foreach (var state in states)
        {
            if (state.SupersedeState != HarnessSupersedeState.Active)
            {
                continue;
            }

            var execHarness = state.Event.ExecutionHarnessId;
            if (!string.IsNullOrWhiteSpace(state.Event.ResponseId)
                && wrapperClaimsByResponse.TryGetValue(
                    (execHarness, state.Event.ResponseId.Trim().ToLowerInvariant()),
                    out var respOuter))
            {
                state.ApplyOuterWrapperAttribution(respOuter);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(state.Event.SessionId))
            {
                var sessionKey = state.Event.SessionId.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(state.Event.TurnId))
                {
                    var fpTurn = HarnessFingerprints.ComputeLevel2TurnFingerprint(
                        execHarness,
                        sessionKey,
                        state.Event.TurnId);
                    if (wrapperClaimsByTurn.TryGetValue(fpTurn, out var turnOuter))
                    {
                        state.ApplyOuterWrapperAttribution(turnOuter);
                        continue;
                    }
                }

                if (wrapperClaimsBySession.TryGetValue((execHarness, sessionKey), out var sessionOuter))
                {
                    state.ApplyOuterWrapperAttribution(sessionOuter);
                    continue;
                }
            }
        }

        // Pass 2: Propagate outer wrapper attribution across subagent & fork lineage (ParentSessionId / RootSessionId)
        // using a bounded fixed-point loop so multi-hop subagent trees inherit outer attribution cleanly.
        var attributedSessions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var claim in wrapperClaimsBySession)
        {
            attributedSessions.TryAdd(claim.Key.Session, claim.Value);
        }

        foreach (var state in states)
        {
            if (state.SupersedeState != HarnessSupersedeState.Active)
            {
                continue;
            }

            if (state.IsOuterAttributed && !string.IsNullOrWhiteSpace(state.Event.SessionId))
            {
                attributedSessions.TryAdd(state.Event.SessionId.Trim().ToLowerInvariant(), state.EffectiveHarnessId);
            }
        }

        if (attributedSessions.Count == 0)
        {
            return;
        }

        const int maxLineageHops = 8;
        for (var hop = 0; hop < maxLineageHops; hop++)
        {
            var changed = false;
            foreach (var state in states)
            {
                if (state.SupersedeState != HarnessSupersedeState.Active || state.IsOuterAttributed)
                {
                    continue;
                }

                string? inheritedOuter = null;
                if (!string.IsNullOrWhiteSpace(state.Event.ParentSessionId)
                    && attributedSessions.TryGetValue(state.Event.ParentSessionId.Trim().ToLowerInvariant(), out var parentOuter))
                {
                    inheritedOuter = parentOuter;
                }
                else if (!string.IsNullOrWhiteSpace(state.Event.RootSessionId)
                         && attributedSessions.TryGetValue(state.Event.RootSessionId.Trim().ToLowerInvariant(), out var rootOuter))
                {
                    inheritedOuter = rootOuter;
                }

                if (!string.IsNullOrWhiteSpace(inheritedOuter))
                {
                    state.ApplyOuterWrapperAttribution(inheritedOuter);
                    if (!string.IsNullOrWhiteSpace(state.Event.SessionId))
                    {
                        attributedSessions.TryAdd(state.Event.SessionId.Trim().ToLowerInvariant(), inheritedOuter);
                    }

                    changed = true;
                }
            }

            if (!changed)
            {
                break;
            }
        }
    }

    private sealed class WorkingState
    {
        public WorkingState(HarnessUsageEvent normalizedEvent)
        {
            Event = normalizedEvent;
            EffectiveHarnessId = normalizedEvent.HarnessId;
            EffectiveInnerHarnessId = normalizedEvent.InnerHarnessId;
            EffectiveIsLeafLlmOperation = normalizedEvent.IsLeafLlmOperation;
            SupersedeState = normalizedEvent.SupersedeState;
            SupersededByKey = normalizedEvent.SupersededByKey;
        }

        public HarnessUsageEvent Event { get; }
        public string EffectiveHarnessId { get; private set; }
        public string? EffectiveInnerHarnessId { get; private set; }
        public bool EffectiveIsLeafLlmOperation { get; set; }
        public HarnessSupersedeState SupersedeState { get; set; }
        public string? SupersededByKey { get; set; }

        public bool IsOuterAttributed =>
            !string.IsNullOrWhiteSpace(EffectiveInnerHarnessId)
            || HarnessRegistryDefaults.IsWrapperShell(EffectiveHarnessId);

        public void ApplyOuterWrapperAttribution(string outerHarnessId)
        {
            var normalizedOuter = HarnessIds.Normalize(outerHarnessId);
            if (string.Equals(normalizedOuter, HarnessIds.Unknown, StringComparison.Ordinal))
            {
                return;
            }

            var execHarness = Event.ExecutionHarnessId;
            if (string.Equals(normalizedOuter, execHarness, StringComparison.Ordinal))
            {
                return;
            }

            EffectiveHarnessId = normalizedOuter;
            EffectiveInnerHarnessId = execHarness;
        }

        public HarnessUsageEvent ToFinalEvent()
        {
            return Event with
            {
                HarnessId = EffectiveHarnessId,
                InnerHarnessId = EffectiveInnerHarnessId,
                IsLeafLlmOperation = EffectiveIsLeafLlmOperation,
                SupersedeState = SupersedeState,
                SupersededByKey = SupersededByKey
            };
        }
    }
}
