namespace TokenScope.Core.Forecast.Adapters;

/// <summary>
/// Stable identity metadata for one unified quota pool built via <see cref="UnifiedPoolBuilder"/>.
/// <see cref="AccountId"/> is strictly in-process and must never be serialized to external wire contracts.
/// </summary>
internal sealed record UnifiedPoolKey(
    string ProviderId,
    string AccountId,
    string PlanId,
    string PoolKey,
    string PoolLabel,
    int WindowMinutes);

/// <summary>
/// Shared causal pool assembler for all PR-2 provider adapters (OpenAI, Claude, Google).
/// Enforces dual-clock causality, percentage sanitization/clamping, same-instant conflict
/// resolution, cycle-level step inference, gap-span propagation onto retained readings only,
/// and exact remaining-percent overrides.
/// </summary>
internal static class UnifiedPoolBuilder
{
    private static readonly TimeSpan CycleResetTolerance = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Assembles a strictly causal <see cref="UnifiedPoolInput"/> at <paramref name="asOf"/>.
    /// Each entry in <paramref name="spans"/> represents a right-closed interval <c>(From, To]</c>
    /// (or a point <c>{From}</c> when <c>From == To</c>) during which local spend may have been missed.
    /// </summary>
    internal static UnifiedPoolInput Build(
        UnifiedPoolKey key,
        IEnumerable<UnifiedReading> readings,
        IEnumerable<UnifiedCall> calls,
        IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> spans,
        IReadOnlyList<string> highlight,
        DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(key);

        var provider = UnifiedRateCardRegistry.NormalizeProvider(key.ProviderId);
        var retainedReadings = BuildReadings(readings, spans, asOf);
        var causalCalls = BuildCalls(calls, provider, asOf);
        var highlightModels = BuildHighlights(highlight);

        UnifiedReading? latestValidReading = null;
        for (int i = retainedReadings.Count - 1; i >= 0; i--)
        {
            if (!retainedReadings[i].HasConflict)
            {
                latestValidReading = retainedReadings[i];
                break;
            }
        }
        double? overrideRemaining = latestValidReading is { } latest
            ? Math.Clamp(
                (double)(100m - Math.Round((decimal)latest.UsedPercent, 6, MidpointRounding.AwayFromZero)),
                0.0,
                100.0)
            : (double?)null;

        return new UnifiedPoolInput(
            provider,
            key.AccountId ?? string.Empty,
            key.PlanId ?? string.Empty,
            key.PoolKey ?? string.Empty,
            key.PoolLabel ?? string.Empty,
            key.WindowMinutes,
            retainedReadings,
            causalCalls,
            highlightModels,
            overrideRemaining);
    }

    internal static double InferStepFromPercent(double value)
    {
        if (!double.IsFinite(value) || value < 0.0 || value > 1000.0)
            return 1.0;

        decimal rounded = Math.Round((decimal)value, 4, MidpointRounding.AwayFromZero);
        for (int digits = 0; digits <= 4; digits++)
        {
            if (Math.Round(rounded, digits, MidpointRounding.AwayFromZero) == rounded)
            {
                return digits switch
                {
                    0 => 1.0,
                    1 => 0.1,
                    2 => 0.01,
                    3 => 0.001,
                    _ => 0.0001
                };
            }
        }
        return 0.0001;
    }

    internal static double ResolveReadingStep(double rawUsedPercent, double? declaredStep)
    {
        double inferred = InferStepFromPercent(rawUsedPercent);
        if (declaredStep is not { } step || !double.IsFinite(step) || step <= 0.0 || step > 25.0)
            return inferred;

        if (!double.IsFinite(rawUsedPercent) || rawUsedPercent < 0.0 || rawUsedPercent > 1000.0)
            return step;

        decimal used = Math.Round((decimal)rawUsedPercent, 4, MidpointRounding.AwayFromZero);
        decimal decStep = Math.Round((decimal)step, 6, MidpointRounding.AwayFromZero);
        if (decStep > 0m && used % decStep == 0m)
            return step;

        return Math.Min(step, inferred);
    }

    private readonly record struct PreparedReading(
        DateTimeOffset At,
        DateTimeOffset AvailableAt,
        double ClampedUsed,
        DateTimeOffset? ResetAt,
        double Step,
        string Rounding,
        string PlanId,
        string AccountId,
        bool IsValid,
        bool IsGapBefore);

    private static List<UnifiedReading> BuildReadings(
        IEnumerable<UnifiedReading>? readings,
        IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)>? spans,
        DateTimeOffset asOf)
    {
        var causal = new List<PreparedReading>();
        if (readings is not null)
        {
            foreach (var r in readings)
            {
                var availableAt = r.AvailableAt ?? r.At;
                if (r.At > asOf || availableAt > asOf)
                    continue;

                bool valid = !r.HasConflict && double.IsFinite(r.UsedPercent) && r.UsedPercent >= 0.0;
                double clampedUsed = valid ? Math.Min(100.0, r.UsedPercent) : double.NaN;
                double step = valid ? ResolveReadingStep(r.UsedPercent, r.Step) : 1.0;
                string rounding = string.IsNullOrWhiteSpace(r.Rounding)
                    ? "round"
                    : r.Rounding.Trim().ToLowerInvariant();

                causal.Add(new PreparedReading(
                    r.At,
                    availableAt,
                    clampedUsed,
                    r.ResetAt,
                    step,
                    rounding,
                    r.PlanId ?? string.Empty,
                    r.AccountId ?? string.Empty,
                    valid,
                    r.IsGapBefore));
            }
        }

        if (causal.Count == 0)
            return [];

        causal.Sort(ComparePreparedReadings);

        // Rule 2: Resolve each instant deterministically.
        // Same value -> keep one (finer step, earliest AvailableAt);
        // different step -> keep finer step;
        // same step & different value (or account/plan mismatch) -> discard entire instant;
        // valid ResetAt spread beyond CycleResetTolerance -> emit one deterministic HasConflict marker
        // and carry its gap forward without letting the conflicted row drive OverrideRemainingPercent.
        // Never emit a conflicted reading as valid; propagate only explicit IsGapBefore flags forward.
        var retained = new List<UnifiedReading>(causal.Count);
        var conflictRows = new List<UnifiedReading>();
        bool carryGap = false;
        int i = 0;
        while (i < causal.Count)
        {
            var instant = causal[i].At;
            int j = i + 1;
            while (j < causal.Count && causal[j].At == instant)
                j++;

            bool instantGap = carryGap;
            string? firstAccount = null;
            string? firstPlan = null;
            bool scopeConflict = false;
            double minStep = double.PositiveInfinity;
            int validCount = 0;

            for (int k = i; k < j; k++)
            {
                var item = causal[k];
                instantGap |= item.IsGapBefore;
                if (!item.IsValid)
                    continue;

                validCount++;
                if (firstAccount is null)
                {
                    firstAccount = item.AccountId;
                    firstPlan = item.PlanId;
                }
                else if (!string.Equals(firstAccount, item.AccountId, StringComparison.Ordinal)
                    || !string.Equals(firstPlan, item.PlanId, StringComparison.Ordinal))
                {
                    scopeConflict = true;
                }

                if (item.Step < minStep)
                    minStep = item.Step;
            }

            if (validCount == 0 || scopeConflict)
            {
                carryGap = instantGap;
                i = j;
                continue;
            }

            PreparedReading? winner = null;
            DateTimeOffset earliestAvailable = DateTimeOffset.MaxValue;
            DateTimeOffset? minValidReset = null;
            DateTimeOffset? maxValidReset = null;
            bool valueConflict = false;

            for (int k = i; k < j; k++)
            {
                var item = causal[k];
                if (!item.IsValid)
                    continue;

                if (TryGetValidResetUtc(item.ResetAt, out var utcReset))
                {
                    if (!minValidReset.HasValue || utcReset < minValidReset.Value)
                        minValidReset = utcReset;
                    if (!maxValidReset.HasValue || utcReset > maxValidReset.Value)
                        maxValidReset = utcReset;
                }

                if (Math.Abs(item.Step - minStep) > 1e-9)
                    continue;

                if (winner is null)
                {
                    winner = item;
                    earliestAvailable = item.AvailableAt;
                }
                else
                {
                    if (Math.Abs(item.ClampedUsed - winner.Value.ClampedUsed) > 1e-6)
                    {
                        valueConflict = true;
                        break;
                    }

                    if (item.AvailableAt < earliestAvailable)
                        earliestAvailable = item.AvailableAt;

                    // Prefer a reading with a valid ResetAt, and among valid resets keep the earliest
                    // canonical UTC instant so input order cannot change the retained row.
                    bool winnerValidReset = TryGetValidResetUtc(winner.Value.ResetAt, out var winnerReset);
                    bool itemValidReset = TryGetValidResetUtc(item.ResetAt, out var itemReset);
                    if ((!winnerValidReset && itemValidReset)
                        || (winnerValidReset && itemValidReset && itemReset < winnerReset))
                    {
                        winner = item;
                    }
                }
            }

            bool resetConflict = minValidReset.HasValue && maxValidReset.HasValue
                && (maxValidReset.Value - minValidReset.Value) > CycleResetTolerance;

            if (!valueConflict && resetConflict && winner is { } conflicted)
            {
                conflictRows.Add(new UnifiedReading(
                    conflicted.At,
                    conflicted.ClampedUsed,
                    minValidReset,
                    conflicted.Step,
                    conflicted.Rounding,
                    conflicted.PlanId,
                    conflicted.AccountId,
                    HasConflict: true,
                    IsGapBefore: instantGap,
                    AvailableAt: earliestAvailable));
                carryGap = instantGap;
            }
            else if (winner is { } chosen && !valueConflict)
            {
                retained.Add(new UnifiedReading(
                    chosen.At,
                    chosen.ClampedUsed,
                    minValidReset,
                    chosen.Step,
                    chosen.Rounding,
                    chosen.PlanId,
                    chosen.AccountId,
                    HasConflict: false,
                    IsGapBefore: instantGap,
                    AvailableAt: earliestAvailable));
                carryGap = false;
            }
            else
            {
                carryGap = instantGap;
            }

            i = j;
        }

        if (retained.Count == 0 && conflictRows.Count == 0)
            return retained;

        // Rule 3: Within each cycle and quantization source family (Rounding), adopt the finest step
        // seen among causal retained readings so an integer value from a 0.1-precision source keeps step 0.1.
        // Conflict markers are excluded from cycle inference and override calculation.
        if (retained.Count > 0)
        {
            ApplyCycleFinestStep(retained);

            // Rule 4: Mark IsGapBefore on retained[k] whenever any gap span intersects (retained[k-1].At, retained[k].At].
            if (spans is { Count: > 0 } && retained.Count > 1)
                ApplyGapSpans(retained, spans, asOf);
        }

        if (conflictRows.Count > 0)
        {
            retained.AddRange(conflictRows);
            retained.Sort(static (a, b) => a.At.CompareTo(b.At));
        }

        return retained;
    }

    private static int ComparePreparedReadings(PreparedReading a, PreparedReading b)
    {
        int cmp = a.At.CompareTo(b.At);
        if (cmp != 0) return cmp;
        cmp = b.IsValid.CompareTo(a.IsValid);
        if (cmp != 0) return cmp;
        cmp = a.Step.CompareTo(b.Step);
        if (cmp != 0) return cmp;
        cmp = a.ClampedUsed.CompareTo(b.ClampedUsed);
        if (cmp != 0) return cmp;
        cmp = a.AvailableAt.CompareTo(b.AvailableAt);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.AccountId, b.AccountId);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.PlanId, b.PlanId);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.Rounding, b.Rounding);
        if (cmp != 0) return cmp;
        return Nullable.Compare(a.ResetAt, b.ResetAt);
    }

    private static void ApplyCycleFinestStep(List<UnifiedReading> retained)
    {
        var minStepByRounding = new Dictionary<string, double>(StringComparer.Ordinal);
        int cycleStart = 0;

        while (cycleStart < retained.Count)
        {
            int cycleEnd = cycleStart + 1;
            while (cycleEnd < retained.Count && SameCycle(retained[cycleEnd - 1], retained[cycleEnd]))
                cycleEnd++;

            minStepByRounding.Clear();
            for (int k = cycleStart; k < cycleEnd; k++)
            {
                var r = retained[k];
                if (!minStepByRounding.TryGetValue(r.Rounding, out var best) || r.Step < best)
                    minStepByRounding[r.Rounding] = r.Step;
            }

            for (int k = cycleStart; k < cycleEnd; k++)
            {
                var r = retained[k];
                double finest = minStepByRounding[r.Rounding];
                if (finest < r.Step)
                    retained[k] = r with { Step = finest };
            }

            cycleStart = cycleEnd;
        }
    }

    private static bool SameCycle(UnifiedReading prev, UnifiedReading curr)
    {
        if (!string.Equals(prev.AccountId, curr.AccountId, StringComparison.Ordinal)
            || !string.Equals(prev.PlanId, curr.PlanId, StringComparison.Ordinal))
        {
            return false;
        }

        if (prev.ResetAt.HasValue && curr.ResetAt.HasValue
            && (curr.ResetAt.Value - prev.ResetAt.Value).Duration() > CycleResetTolerance)
        {
            return false;
        }

        return true;
    }

    private static void ApplyGapSpans(
        List<UnifiedReading> retained,
        IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> spans,
        DateTimeOffset asOf)
    {
        var points = new List<DateTimeOffset>();
        var intervals = new List<(DateTimeOffset From, DateTimeOffset To)>();

        for (int s = 0; s < spans.Count; s++)
        {
            var (from, to) = spans[s];
            if (from > to)
                continue;

            if (from == to)
            {
                if (from <= asOf)
                    points.Add(from);
            }
            else if (from < asOf)
            {
                intervals.Add((from, to));
            }
        }

        if (points.Count == 0 && intervals.Count == 0)
            return;

        points.Sort();

        List<(DateTimeOffset From, DateTimeOffset To)> merged;
        if (intervals.Count > 1)
        {
            intervals.Sort(static (a, b) =>
            {
                int c = a.From.CompareTo(b.From);
                return c != 0 ? c : a.To.CompareTo(b.To);
            });
            merged = new List<(DateTimeOffset From, DateTimeOffset To)>(intervals.Count);
            var current = intervals[0];
            for (int idx = 1; idx < intervals.Count; idx++)
            {
                var next = intervals[idx];
                if (next.From <= current.To)
                {
                    if (next.To > current.To)
                        current = (current.From, next.To);
                }
                else
                {
                    merged.Add(current);
                    current = next;
                }
            }
            merged.Add(current);
        }
        else
        {
            merged = intervals;
        }

        int pIdx = 0;
        int iIdx = 0;
        for (int k = 1; k < retained.Count; k++)
        {
            var prevAt = retained[k - 1].At;
            var currAt = retained[k].At;

            while (pIdx < points.Count && points[pIdx] <= prevAt)
                pIdx++;
            bool hitPoint = pIdx < points.Count && points[pIdx] <= currAt;

            while (iIdx < merged.Count && merged[iIdx].To <= prevAt)
                iIdx++;
            bool hitInterval = iIdx < merged.Count && merged[iIdx].From < currAt;

            if ((hitPoint || hitInterval) && !retained[k].IsGapBefore)
                retained[k] = retained[k] with { IsGapBefore = true };
        }
    }

    private static List<UnifiedCall> BuildCalls(
        IEnumerable<UnifiedCall>? calls,
        string fallbackProvider,
        DateTimeOffset asOf)
    {
        var result = calls is ICollection<UnifiedCall> col ? new List<UnifiedCall>(col.Count) : new List<UnifiedCall>();
        if (calls is null)
            return result;

        bool sorted = true;
        foreach (var c in calls)
        {
            var availableAt = c.AvailableAt ?? c.At;
            if (c.At > asOf || availableAt > asOf)
                continue;

            var normalized = new UnifiedCall(
                c.At,
                string.IsNullOrWhiteSpace(c.Provider)
                    ? fallbackProvider
                    : UnifiedRateCardRegistry.NormalizeProvider(c.Provider),
                c.ModelId ?? string.Empty,
                string.IsNullOrWhiteSpace(c.Tier) ? "standard" : c.Tier,
                Math.Max(0L, c.FreshInput),
                Math.Max(0L, c.CachedInput),
                Math.Max(0L, c.CacheWrite5m),
                Math.Max(0L, c.CacheWrite1h),
                Math.Max(0L, c.OutputTokens),
                Math.Max(0L, c.WebSearchRequests),
                availableAt,
                c.SideChargeUsd);

            if (normalized.TotalTokens > 0
                || normalized.SideChargeUsd > 0m
                || (normalized.SideChargeUsd is null
                    && normalized.WebSearchRequests > 0
                    && IsClaudeProvider(normalized.Provider)))
            {
                if (sorted && result.Count > 0 && CompareCalls(result[^1], normalized) > 0)
                    sorted = false;
                result.Add(normalized);
            }
        }

        if (!sorted)
            result.Sort(CompareCalls);
        return result;
    }

    private static bool IsClaudeProvider(string? provider) =>
        string.Equals(UnifiedRateCardRegistry.NormalizeProvider(provider), "claude", StringComparison.Ordinal);

    private static bool TryGetValidResetUtc(DateTimeOffset? resetAt, out DateTimeOffset utcReset)
    {
        if (resetAt is { } value
            && value > DateTimeOffset.MinValue
            && value < DateTimeOffset.MaxValue)
        {
            utcReset = value.ToUniversalTime();
            return true;
        }

        utcReset = default;
        return false;
    }

    private static int CompareCalls(UnifiedCall a, UnifiedCall b)
    {
        int cmp = a.At.CompareTo(b.At);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.ModelId, b.ModelId);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.Tier, b.Tier);
        if (cmp != 0) return cmp;
        cmp = a.FreshInput.CompareTo(b.FreshInput);
        if (cmp != 0) return cmp;
        cmp = a.CachedInput.CompareTo(b.CachedInput);
        if (cmp != 0) return cmp;
        cmp = a.CacheWrite5m.CompareTo(b.CacheWrite5m);
        if (cmp != 0) return cmp;
        cmp = a.CacheWrite1h.CompareTo(b.CacheWrite1h);
        if (cmp != 0) return cmp;
        cmp = a.OutputTokens.CompareTo(b.OutputTokens);
        if (cmp != 0) return cmp;
        cmp = a.WebSearchRequests.CompareTo(b.WebSearchRequests);
        if (cmp != 0) return cmp;
        cmp = (a.SideChargeUsd ?? -1m).CompareTo(b.SideChargeUsd ?? -1m);
        if (cmp != 0) return cmp;
        return Nullable.Compare(a.AvailableAt, b.AvailableAt);
    }

    private static List<string> BuildHighlights(IReadOnlyList<string>? highlight)
    {
        var list = new List<string>();
        if (highlight is null || highlight.Count == 0)
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < highlight.Count; i++)
        {
            var m = highlight[i]?.Trim();
            if (!string.IsNullOrEmpty(m) && seen.Add(m))
                list.Add(m);
        }
        return list;
    }
}
