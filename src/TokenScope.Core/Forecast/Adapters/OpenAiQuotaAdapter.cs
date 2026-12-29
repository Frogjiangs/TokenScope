using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Forecast.Adapters
{
    /// <summary>
    /// PR-2 OpenAI / Codex quota provider adapter.
    /// Reuses <see cref="TelemetryRepository.ReadQuotaForecastAsync"/>,
    /// <see cref="OverviewHeroEstimates"/> cycle segmentation (<c>OpenAiCycles</c>),
    /// and <see cref="QuotaEvidenceClock.Seen"/> with zero additional SQL queries.
    /// Partitions pools by <c>(Account, Plan, WindowMinutes)</c> (never by slot name),
    /// keeping <c>AccountId</c> strictly in-process and enforcing dual-clock causality.
    /// </summary>
    internal sealed class OpenAiQuotaAdapter(TelemetryRepository repository) : IQuotaProviderAdapter
    {
        private const string OpenAiProviderId = "openai";
        private const string CodexLimitId = "codex";
        private const int FiveHourMinutes = 300;
        private const int WeeklyMinutes = 10080;

        private static readonly string[] HighlightModels =
        [
            CodexRateLedger.Astra63,
            "gpt-6.2-sol"
        ];

        private readonly TelemetryRepository _repository =
            repository ?? throw new ArgumentNullException(nameof(repository));

        public string ProviderId => OpenAiProviderId;

        public async Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(
            DateTimeOffset asOf,
            bool live,
            CancellationToken cancellationToken = default) =>
            FromInput(await _repository.ReadQuotaForecastAsync(asOf, cancellationToken, live), asOf);

        internal static IReadOnlyList<UnifiedPoolInput> FromInput(ForecastInput input, DateTimeOffset asOf)
        {
            ArgumentNullException.ThrowIfNull(input);

            var baseGaps = new List<DateTimeOffset>();
            if (input.Gaps is not null)
            {
                for (int i = 0; i < input.Gaps.Count; i++)
                {
                    var g = input.Gaps[i];
                    if (g <= asOf)
                        baseGaps.Add(g);
                }
            }

            var poolKeySet = new HashSet<(string Account, string Plan, int Minutes)>();
            var readingsByAccountMinutes = new Dictionary<(string Account, int Minutes), List<ForecastReading>>();
            var primaryReadingsByAccountPlan = new Dictionary<(string Account, string Plan), List<ForecastReading>>();
            var usableReadingsByAccount = new Dictionary<string, List<(DateTimeOffset At, string Plan)>>(StringComparer.Ordinal);
            var distinctPlansByAccount = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var allNativeUsableReadings = new List<(DateTimeOffset At, string Account)>();

            if (input.Readings is not null)
            {
                for (int i = 0; i < input.Readings.Count; i++)
                {
                    var r = input.Readings[i];
                    if (!string.Equals(r.Limit, CodexLimitId, StringComparison.Ordinal))
                        continue;
                    if (!IsSupportedWindowMinutes(r.Minutes))
                        continue;
                    if (!r.HasNativeAccountId || string.IsNullOrWhiteSpace(r.Account))
                        continue;
                    if (r.At > asOf || QuotaEvidenceClock.Seen(r) > asOf)
                        continue;

                    var account = r.Account;
                    var acctMinKey = (account, r.Minutes);
                    if (!readingsByAccountMinutes.TryGetValue(acctMinKey, out var list))
                        readingsByAccountMinutes[acctMinKey] = list = [];
                    list.Add(r);

                    var plan = OverviewHeroEstimates.NormalizeOpenAiPlan(r.Plan);
                    if (plan is null)
                        continue;

                    poolKeySet.Add((account, plan, r.Minutes));

                    if (!distinctPlansByAccount.TryGetValue(account, out var plans))
                        distinctPlansByAccount[account] = plans = new HashSet<string>(StringComparer.Ordinal);
                    plans.Add(plan);

                    if (IsUsableRawReading(r))
                    {
                        allNativeUsableReadings.Add((r.At, account));

                        if (!usableReadingsByAccount.TryGetValue(account, out var timeline))
                            usableReadingsByAccount[account] = timeline = [];
                        timeline.Add((r.At, plan));

                        if (string.Equals(r.Window, "primary", StringComparison.Ordinal))
                        {
                            var apKey = (account, plan);
                            if (!primaryReadingsByAccountPlan.TryGetValue(apKey, out var primaries))
                                primaryReadingsByAccountPlan[apKey] = primaries = [];
                            primaries.Add(r);
                        }
                    }
                }
            }

            if (poolKeySet.Count == 0)
                return [];

            if (!IsSortedAccountReadings(allNativeUsableReadings))
            {
                allNativeUsableReadings.Sort(static (a, b) =>
                {
                    int cmp = a.At.CompareTo(b.At);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Account, b.Account);
                });
            }

            foreach (var primaries in primaryReadingsByAccountPlan.Values)
                if (!IsSortedForecastReadings(primaries))
                    primaries.Sort(CompareForecastReadings);

            foreach (var timeline in usableReadingsByAccount.Values)
            {
                if (!IsSortedPlanTimeline(timeline))
                {
                    timeline.Sort(static (a, b) =>
                    {
                        int cmp = a.At.CompareTo(b.At);
                        return cmp != 0 ? cmp : string.CompareOrdinal(a.Plan, b.Plan);
                    });
                }
            }

            // Partition causal Codex calls by verified native account; unattributed calls become gap points.
            var callsByAccount = new Dictionary<string, List<ForecastCall>>(StringComparer.Ordinal);
            var unattributedCallGaps = new List<DateTimeOffset>();

            if (input.Calls is not null)
            {
                for (int i = 0; i < input.Calls.Count; i++)
                {
                    var c = input.Calls[i];
                    if (!string.Equals(c.Limit, CodexLimitId, StringComparison.Ordinal))
                        continue;
                    if (c.At > asOf || QuotaEvidenceClock.Seen(c) > asOf)
                        continue;
                    if (c.Tokens <= 0)
                        continue;

                    if (!c.HasNativeAccountId || string.IsNullOrWhiteSpace(c.Account))
                    {
                        unattributedCallGaps.Add(c.At);
                        continue;
                    }

                    if (!callsByAccount.TryGetValue(c.Account, out var acctCalls))
                        callsByAccount[c.Account] = acctCalls = [];
                    acctCalls.Add(c);
                }
            }

            if (!IsSortedTimestamps(unattributedCallGaps))
                unattributedCallGaps.Sort();
            foreach (var acctCalls in callsByAccount.Values)
                if (!IsSortedForecastCalls(acctCalls))
                    acctCalls.Sort(static (a, b) => a.At.CompareTo(b.At));

            var orderedPoolKeys = poolKeySet
                .OrderBy(k => k.Account, StringComparer.Ordinal)
                .ThenBy(k => k.Plan, StringComparer.Ordinal)
                .ThenBy(k => k.Minutes)
                .ToArray();

            var pools = new List<UnifiedPoolInput>(orderedPoolKeys.Length);

            foreach (var (account, plan, minutes) in orderedPoolKeys)
            {
                var rawPoolRows = readingsByAccountMinutes[(account, minutes)];
                var prepared = PrepareForOpenAiCycles(rawPoolRows, plan);

                var gaps = new List<DateTimeOffset>(baseGaps);
                var cycles = OverviewHeroEstimates.ExtractOpenAiCycles(prepared.CycleInput, plan, gaps);
                if (cycles.Count == 0)
                    continue;

                // Unify ResetAt within each Round using the last cycle's MaxReset so the engine's
                // 15-minute reset splitter does not re-fragment a single OpenAI round.
                var roundReset = new Dictionary<int, DateTimeOffset>();
                var rounds = new List<RoundRange>();
                for (int ci = 0; ci < cycles.Count; ci++)
                {
                    var cyc = cycles[ci];
                    roundReset[cyc.Round] = cyc.MaxReset;
                    if (rounds.Count == 0 || rounds[^1].Round != cyc.Round)
                        rounds.Add(new RoundRange(cyc.Round, ci, ci));
                    else
                        rounds[^1] = rounds[^1] with { LastCycleIndex = ci };
                }

                var spans = new List<(DateTimeOffset From, DateTimeOffset To)>(gaps.Count + unattributedCallGaps.Count + 8);
                for (int g = 0; g < gaps.Count; g++)
                {
                    if (gaps[g] <= asOf)
                        spans.Add(PointGap(gaps[g]));
                }
                for (int u = 0; u < unattributedCallGaps.Count; u++)
                    spans.Add(PointGap(unattributedCallGaps[u]));

                var readings = new List<UnifiedReading>();
                var emittedPoints = new List<(DateTimeOffset At, int Round)>();

                for (int ci = 0; ci < cycles.Count; ci++)
                {
                    var cyc = cycles[ci];
                    var resetAt = roundReset[cyc.Round];

                    var cycEntries = new List<(DateTimeOffset At, double Used)>(cyc.Steps.Count + 2);
                    for (int k = 0; k < cyc.Steps.Count; k++)
                    {
                        var step = cyc.Steps[k];
                        cycEntries.Add(step);
                        if (k > 0 && step.Used < cyc.Steps[k - 1].Used)
                            spans.Add(PointGap(step.At));
                    }

                    // OpenAiCycles omits >=100% points from Steps (tracking FullAt instead).
                    // Emit FullAt (and LastAt if the cycle ended at >=100%) so 100% exhaustion is
                    // preserved and OverrideRemainingPercent becomes 0%.
                    if (cyc.FullAt is { } fullAt && !ContainsInstant(cycEntries, fullAt))
                        cycEntries.Add((fullAt, 100.0));

                    if (cyc.FullAt.HasValue
                        && cyc.LastAt != cyc.FullAt.Value
                        && (cyc.Steps.Count == 0 || cyc.LastAt > cyc.Steps[^1].At)
                        && prepared.MetaByAt.TryGetValue(cyc.LastAt, out var lastMeta)
                        && lastMeta.ClampedUsed >= 100.0
                        && !ContainsInstant(cycEntries, cyc.LastAt))
                    {
                        cycEntries.Add((cyc.LastAt, 100.0));
                    }

                    if (cycEntries.Count > 1)
                        cycEntries.Sort(static (a, b) => a.At.CompareTo(b.At));

                    // Each subsequent cycle inside the same Round marks its first step as a gap boundary.
                    if (ci > 0 && cycles[ci - 1].Round == cyc.Round)
                        spans.Add(PointGap(cycEntries.Count > 0 ? cycEntries[0].At : cyc.FirstAt));

                    for (int e = 0; e < cycEntries.Count; e++)
                    {
                        var (at, used) = cycEntries[e];
                        double step = UnifiedPoolBuilder.InferStepFromPercent(used);
                        DateTimeOffset availableAt = at;
                        if (prepared.MetaByAt.TryGetValue(at, out var meta))
                        {
                            step = meta.Step ?? step;
                            availableAt = meta.AvailableAt;
                        }

                        readings.Add(new UnifiedReading(
                            at,
                            used,
                            resetAt,
                            step,
                            "round",
                            plan,
                            account,
                            HasConflict: false,
                            IsGapBefore: false,
                            AvailableAt: availableAt));
                        emittedPoints.Add((at, cyc.Round));
                    }
                }

                if (readings.Count == 0)
                    continue;

                if (emittedPoints.Count > 1)
                    emittedPoints.Sort(static (a, b) => a.At.CompareTo(b.At));

                // Account switch A -> B -> A: if another verified native account produced usable readings
                // strictly between two consecutive readings of this pool, mark the return reading as a gap.
                AddForeignAccountSwitchGaps(account, emittedPoints, allNativeUsableReadings, spans);

                // Attribute and validate calls belonging to this account using O(1) monotonic cursors
                // over the already time-sorted timelines (exact parity with per-call binary search).
                var poolCalls = new List<UnifiedCall>(callsByAccount.TryGetValue(account, out var accountCalls) ? accountCalls.Count : 0);
                if (accountCalls is not null)
                {
                    bool hasMultiplePlans = distinctPlansByAccount.TryGetValue(account, out var acctPlans)
                        && acctPlans.Count > 1;
                    var planTimeline = hasMultiplePlans
                        ? usableReadingsByAccount.GetValueOrDefault(account)
                        : null;
                    var primaryReadings = primaryReadingsByAccountPlan.GetValueOrDefault((account, plan));
                    var roundById = new Dictionary<int, RoundRange>(rounds.Count);
                    for (int ri = 0; ri < rounds.Count; ri++)
                        roundById.TryAdd(rounds[ri].Round, rounds[ri]);

                    int planCursor = 0;
                    int primaryCursor = 0;
                    int emittedCursor = 1;

                    for (int idx = 0; idx < accountCalls.Count; idx++)
                    {
                        var c = accountCalls[idx];

                        if (planTimeline is not null)
                        {
                            while (planCursor < planTimeline.Count && planTimeline[planCursor].At <= c.At)
                                planCursor++;
                            var activePlan = planCursor > 0 ? planTimeline[planCursor - 1].Plan : null;
                            if (activePlan is not null && !string.Equals(activePlan, plan, StringComparison.Ordinal))
                                continue;
                        }

                        if (c.PairedReset is { } pairedReset
                            && ShouldCheckPairedResetCursor(primaryReadings, ref primaryCursor, minutes, c.At, pairedReset))
                        {
                            var match = ValidatePairedResetCursor(cycles, rounds, roundById, emittedPoints, ref emittedCursor, c.At, pairedReset, minutes);
                            if (match == PairedResetOutcome.MismatchGap)
                            {
                                spans.Add(PointGap(c.At));
                                continue;
                            }
                            if (match == PairedResetOutcome.OutsideDrop)
                                continue;
                        }

                        poolCalls.Add(ToUnifiedCall(c));
                    }
                }

                var (poolKeyName, poolLabel) = DescribeWindow(minutes);
                var key = new UnifiedPoolKey(
                    OpenAiProviderId,
                    account,
                    plan,
                    poolKeyName,
                    poolLabel,
                    minutes);

                var built = UnifiedPoolBuilder.Build(key, readings, poolCalls, spans, HighlightModels, asOf);
                if (built.Readings.Count > 0)
                    pools.Add(built);
            }

            return pools;
        }

        internal readonly record struct InstantMeta(
            DateTimeOffset AvailableAt,
            double? Step = null,
            double? ClampedUsed = null);

        internal readonly record struct PreparedCycleInput(
            ForecastReading[] CycleInput,
            IReadOnlyDictionary<DateTimeOffset, InstantMeta> MetaByAt);

        private readonly record struct RoundRange(
            int Round,
            int FirstCycleIndex,
            int LastCycleIndex);

        private enum PairedResetOutcome
        {
            Accepted,
            MismatchGap,
            OutsideDrop
        }

        private static bool IsSupportedWindowMinutes(int minutes) =>
            minutes is FiveHourMinutes or WeeklyMinutes;

        private static (string PoolKey, string PoolLabel) DescribeWindow(int minutes) =>
            minutes == FiveHourMinutes
                ? ("codex:5h", "5 小时窗口")
                : ("codex:7d", "7 天窗口");

        private static (DateTimeOffset From, DateTimeOffset To) PointGap(DateTimeOffset at) => (at, at);

        private static bool IsUsableRawReading(ForecastReading r) =>
            !r.Break
            && !r.ClockAmbiguous
            && double.IsFinite(r.Used)
            && r.Used >= 0.0
            && r.Reset > r.At;

        private static bool ContainsInstant(List<(DateTimeOffset At, double Used)> list, DateTimeOffset at)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].At == at)
                    return true;
            }
            return false;
        }

        private static int CompareForecastReadings(ForecastReading a, ForecastReading b)
        {
            int cmp = a.At.CompareTo(b.At);
            if (cmp != 0) return cmp;
            cmp = a.Used.CompareTo(b.Used);
            if (cmp != 0) return cmp;
            cmp = QuotaEvidenceClock.Seen(a).CompareTo(QuotaEvidenceClock.Seen(b));
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Source, b.Source);
            if (cmp != 0) return cmp;
            cmp = a.Reset.CompareTo(b.Reset);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Plan, b.Plan);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Window, b.Window);
        }

        private readonly record struct IndexedReading(
            ForecastReading Row,
            DateTimeOffset Seen,
            bool UsableThisPlan);

        private static bool IsSortedAccountReadings(List<(DateTimeOffset At, string Account)> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                int cmp = list[i - 1].At.CompareTo(list[i].At);
                if (cmp > 0 || (cmp == 0 && string.CompareOrdinal(list[i - 1].Account, list[i].Account) > 0))
                    return false;
            }
            return true;
        }

        private static bool IsSortedPlanTimeline(List<(DateTimeOffset At, string Plan)> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                int cmp = list[i - 1].At.CompareTo(list[i].At);
                if (cmp > 0 || (cmp == 0 && string.CompareOrdinal(list[i - 1].Plan, list[i].Plan) > 0))
                    return false;
            }
            return true;
        }

        private static bool IsSortedForecastReadings(List<ForecastReading> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                if (CompareForecastReadings(list[i - 1], list[i]) > 0)
                    return false;
            }
            return true;
        }

        private static bool IsSortedTimestamps(List<DateTimeOffset> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                if (list[i - 1] > list[i])
                    return false;
            }
            return true;
        }

        private static bool IsSortedForecastCalls(List<ForecastCall> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                if (list[i - 1].At > list[i].At)
                    return false;
            }
            return true;
        }

        private static int CompareIndexedReadings(IndexedReading a, IndexedReading b)
        {
            int cmp = a.Row.At.CompareTo(b.Row.At);
            if (cmp != 0) return cmp;
            cmp = a.Row.Used.CompareTo(b.Row.Used);
            if (cmp != 0) return cmp;
            cmp = a.Seen.CompareTo(b.Seen);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Row.Source, b.Row.Source);
            if (cmp != 0) return cmp;
            cmp = a.Row.Reset.CompareTo(b.Row.Reset);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Row.Plan, b.Row.Plan);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Row.Window, b.Row.Window);
        }

        internal static PreparedCycleInput PrepareForOpenAiCycles(List<ForecastReading> rawRows, string plan)
        {
            int count = rawRows.Count;
            var indexed = new IndexedReading[count];
            bool sorted = true;
            for (int k = 0; k < count; k++)
            {
                var r = rawRows[k];
                bool thisPlan = string.Equals(OverviewHeroEstimates.NormalizeOpenAiPlan(r.Plan), plan, StringComparison.Ordinal);
                var entry = new IndexedReading(r, QuotaEvidenceClock.Seen(r), thisPlan && IsUsableRawReading(r));
                indexed[k] = entry;
                if (sorted && k > 0 && CompareIndexedReadings(indexed[k - 1], entry) > 0)
                    sorted = false;
            }
            if (!sorted)
                Array.Sort(indexed, CompareIndexedReadings);

            // Step 1: Compute per-(Source, ResetCluster) finest step among usable rows of this plan.
            var effectiveSteps = ComputePerSourceClusterSteps(indexed);

            // Step 2: Resolve each instant before calling OpenAiCycles so two usable sources at the
            // same instant with different steps (e.g. rollout 42 vs app_server 42.3) keep the finer
            // reading rather than failing OpenAiCycles' strict Used equality check, while clamping
            // finite >100% readings to 100% without losing their decimal step.
            var output = new List<ForecastReading>(count);
            var metaByAt = new Dictionary<DateTimeOffset, InstantMeta>();

            int i = 0;
            while (i < count)
            {
                var instant = indexed[i].Row.At;
                int j = i + 1;
                while (j < count && indexed[j].Row.At == instant)
                    j++;

                bool allUsableThisPlan = true;
                var minReset = indexed[i].Row.Reset;
                var maxReset = indexed[i].Row.Reset;

                for (int k = i; k < j; k++)
                {
                    if (!indexed[k].UsableThisPlan)
                    {
                        allUsableThisPlan = false;
                        break;
                    }
                    var reset = indexed[k].Row.Reset;
                    if (reset < minReset) minReset = reset;
                    if (reset > maxReset) maxReset = reset;
                }

                if (allUsableThisPlan && OverviewHeroEstimates.IsSameOpenAiReset(minReset, maxReset))
                {
                    double minStep = double.PositiveInfinity;
                    for (int k = i; k < j; k++)
                    {
                        if (effectiveSteps[k] < minStep)
                            minStep = effectiveSteps[k];
                    }

                    double? chosenUsed = null;
                    bool conflictAtMinStep = false;
                    DateTimeOffset earliestSeen = DateTimeOffset.MaxValue;

                    for (int k = i; k < j; k++)
                    {
                        if (Math.Abs(effectiveSteps[k] - minStep) > 1e-9)
                            continue;

                        double clamped = Math.Min(100.0, indexed[k].Row.Used);
                        if (chosenUsed is null)
                        {
                            chosenUsed = clamped;
                        }
                        else if (Math.Abs(clamped - chosenUsed.Value) > 1e-6)
                        {
                            conflictAtMinStep = true;
                            break;
                        }

                        var seen = indexed[k].Seen;
                        if (seen < earliestSeen)
                            earliestSeen = seen;
                    }

                    if (chosenUsed is { } agreedUsed && !conflictAtMinStep)
                    {
                        for (int k = i; k < j; k++)
                        {
                            if (Math.Abs(effectiveSteps[k] - minStep) > 1e-9)
                                continue;

                            var r = indexed[k].Row;
                            output.Add(r.Used != agreedUsed || !string.Equals(r.Plan, plan, StringComparison.Ordinal)
                                ? r with { Used = agreedUsed, Plan = plan }
                                : r);
                        }

                        metaByAt[instant] = new InstantMeta(earliestSeen, minStep, agreedUsed);
                        i = j;
                        continue;
                    }
                }

                // Conflicting, mixed-plan, or partially unusable instant: pass through to OpenAiCycles
                // (clamping finite >100% values on this plan) so OpenAiCycles records the exact gap /
                // other-plan transition.
                for (int k = i; k < j; k++)
                {
                    var r = indexed[k].Row;
                    bool thisPlan = indexed[k].UsableThisPlan
                        || string.Equals(OverviewHeroEstimates.NormalizeOpenAiPlan(r.Plan), plan, StringComparison.Ordinal);
                    bool clamp = thisPlan && double.IsFinite(r.Used) && r.Used > 100.0;
                    output.Add(clamp ? r with { Used = 100.0 } : r);

                    // Keep the first usable receipt for this plan without declaring a consensus value.
                    if (!indexed[k].UsableThisPlan) continue;
                    var seen = indexed[k].Seen;
                    if (!metaByAt.TryGetValue(instant, out var prior) || seen < prior.AvailableAt)
                        metaByAt[instant] = new InstantMeta(seen);
                }

                i = j;
            }

            return new PreparedCycleInput([.. output], metaByAt);
        }

        private static double[] ComputePerSourceClusterSteps(IndexedReading[] ordered)
        {
            var steps = new double[ordered.Length];
            var bySource = new Dictionary<string, List<int>>(StringComparer.Ordinal);

            for (int i = 0; i < ordered.Length; i++)
            {
                if (!ordered[i].UsableThisPlan)
                {
                    steps[i] = 1.0;
                    continue;
                }

                var r = ordered[i].Row;
                steps[i] = UnifiedPoolBuilder.ResolveReadingStep(r.Used, r.Step);
                var source = r.Source ?? string.Empty;
                if (!bySource.TryGetValue(source, out var indices))
                    bySource[source] = indices = [];
                indices.Add(i);
            }

            var tolerance = OverviewHeroEstimates.OpenAiResetTolerance;
            foreach (var indices in bySource.Values)
            {
                bool idxSorted = true;
                for (int k = 1; k < indices.Count; k++)
                {
                    if (ordered[indices[k - 1]].Row.Reset > ordered[indices[k]].Row.Reset)
                    {
                        idxSorted = false;
                        break;
                    }
                }
                if (!idxSorted)
                    indices.Sort((a, b) => ordered[a].Row.Reset.CompareTo(ordered[b].Row.Reset));

                int start = 0;
                while (start < indices.Count)
                {
                    var anchorReset = ordered[indices[start]].Row.Reset;
                    int end = start + 1;
                    double finest = steps[indices[start]];

                    while (end < indices.Count && ordered[indices[end]].Row.Reset - anchorReset <= tolerance)
                    {
                        double s = steps[indices[end]];
                        if (s < finest)
                            finest = s;
                        end++;
                    }

                    for (int k = start; k < end; k++)
                        steps[indices[k]] = finest;

                    start = end;
                }
            }

            return steps;
        }

        private static void AddForeignAccountSwitchGaps(
            string account,
            List<(DateTimeOffset At, int Round)> emittedPoints,
            List<(DateTimeOffset At, string Account)> allNativeUsableReadings,
            List<(DateTimeOffset From, DateTimeOffset To)> spans)
        {
            if (emittedPoints.Count < 2 || allNativeUsableReadings.Count == 0)
                return;

            for (int k = 1; k < emittedPoints.Count; k++)
            {
                var prevAt = emittedPoints[k - 1].At;
                var currAt = emittedPoints[k].At;
                if (currAt <= prevAt)
                    continue;

                int idx = FirstIndexAfter(allNativeUsableReadings, prevAt);
                while (idx < allNativeUsableReadings.Count && allNativeUsableReadings[idx].At < currAt)
                {
                    if (!string.Equals(allNativeUsableReadings[idx].Account, account, StringComparison.Ordinal))
                    {
                        spans.Add(PointGap(allNativeUsableReadings[idx].At));
                        break;
                    }
                    idx++;
                }
            }
        }

        private static int FirstIndexAfter(List<(DateTimeOffset At, string Account)> items, DateTimeOffset ts)
        {
            int lo = 0, hi = items.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (items[mid].At <= ts)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        private static bool ShouldCheckPairedResetCursor(
            List<ForecastReading>? primaryReadings,
            ref int cursor,
            int poolMinutes,
            DateTimeOffset callAt,
            DateTimeOffset pairedReset)
        {
            if (primaryReadings is null || primaryReadings.Count == 0)
                return false;

            while (cursor < primaryReadings.Count && primaryReadings[cursor].At < callAt)
                cursor++;

            ForecastReading? after = cursor < primaryReadings.Count ? primaryReadings[cursor] : null;
            ForecastReading? before = cursor > 0 ? primaryReadings[cursor - 1] : null;
            if (after is not null && after.At == callAt)
                before = after;

            if (before is null && after is null)
                return false;
            if (before is null)
                return after!.Minutes == poolMinutes;
            if (after is null)
                return before.Minutes == poolMinutes;
            if (before.Minutes == after.Minutes)
                return before.Minutes == poolMinutes;

            // Right across a primary/secondary slot swap boundary: if pairedReset matches the
            // other window's primary reset, do not reject it against this pool.
            var otherWindowReading = before.Minutes != poolMinutes ? before : after;
            return !OverviewHeroEstimates.IsSameOpenAiReset(pairedReset, otherWindowReading.Reset);
        }

        private static PairedResetOutcome ValidatePairedResetCursor(
            IReadOnlyList<OpenAiCycleSummary> cycles,
            List<RoundRange> rounds,
            Dictionary<int, RoundRange> roundById,
            List<(DateTimeOffset At, int Round)> emittedPoints,
            ref int cursor,
            DateTimeOffset callAt,
            DateTimeOffset pairedReset,
            int windowMinutes)
        {
            if (emittedPoints.Count == 0 || rounds.Count == 0)
                return PairedResetOutcome.OutsideDrop;

            if (callAt <= emittedPoints[0].At)
            {
                var firstRound = rounds[0];
                return OverviewHeroEstimates.MatchesOpenAiRoundReset(
                    cycles, firstRound.FirstCycleIndex, firstRound.LastCycleIndex, pairedReset, windowMinutes)
                    ? PairedResetOutcome.Accepted
                    : PairedResetOutcome.OutsideDrop;
            }

            if (callAt > emittedPoints[^1].At)
            {
                var lastRound = rounds[^1];
                return OverviewHeroEstimates.MatchesOpenAiRoundReset(
                    cycles, lastRound.FirstCycleIndex, lastRound.LastCycleIndex, pairedReset, windowMinutes)
                    ? PairedResetOutcome.Accepted
                    : PairedResetOutcome.OutsideDrop;
            }

            while (cursor < emittedPoints.Count && emittedPoints[cursor].At < callAt)
                cursor++;

            int prevRoundId = emittedPoints[cursor - 1].Round;
            int currRoundId = emittedPoints[cursor].Round;

            if (prevRoundId == currRoundId)
            {
                var r = roundById.TryGetValue(currRoundId, out var found) ? found : rounds[^1];
                return OverviewHeroEstimates.MatchesOpenAiRoundReset(
                    cycles, r.FirstCycleIndex, r.LastCycleIndex, pairedReset, windowMinutes)
                    ? PairedResetOutcome.Accepted
                    : PairedResetOutcome.MismatchGap;
            }

            var prevR = roundById.TryGetValue(prevRoundId, out var foundPrev) ? foundPrev : rounds[^1];
            var currR = roundById.TryGetValue(currRoundId, out var foundCurr) ? foundCurr : rounds[^1];
            if (OverviewHeroEstimates.MatchesOpenAiRoundReset(cycles, currR.FirstCycleIndex, currR.LastCycleIndex, pairedReset, windowMinutes)
                || OverviewHeroEstimates.MatchesOpenAiRoundReset(cycles, prevR.FirstCycleIndex, prevR.LastCycleIndex, pairedReset, windowMinutes))
            {
                return PairedResetOutcome.Accepted;
            }

            return PairedResetOutcome.MismatchGap;
        }

        private static UnifiedCall ToUnifiedCall(ForecastCall c)
        {
            long totalInput = Math.Max(0L, c.Input);
            long cached = Math.Clamp(c.Cached, 0L, totalInput);
            long cacheWrite = Math.Clamp(c.CacheWrite, 0L, totalInput - cached);
            long fresh = totalInput - cached - cacheWrite;
            long output = Math.Max(0L, c.Output);

            return new UnifiedCall(
                c.At,
                OpenAiProviderId,
                c.Model,
                c.Tier,
                fresh,
                cached,
                cacheWrite,
                0L,
                output,
                WebSearchRequests: 0L,
                AvailableAt: QuotaEvidenceClock.Seen(c),
                SideChargeUsd: null);
        }
    }
}

namespace TokenScope.Core.Analytics
{
    internal sealed record OpenAiCycleSummary(
        int Round,
        DateTimeOffset FirstAt,
        DateTimeOffset LastAt,
        DateTimeOffset? FullAt,
        DateTimeOffset? After,
        DateTimeOffset? Until,
        DateTimeOffset MinReset,
        DateTimeOffset MaxReset,
        DateTimeOffset LastReset,
        IReadOnlyList<(DateTimeOffset At, double Used)> Steps);

    internal static partial class OverviewHeroEstimates
    {
        internal static TimeSpan OpenAiResetTolerance => OpenAiSameResetTolerance;

        internal static string? NormalizeOpenAiPlan(string? plan) => KnownOpenAiPlan(plan);

        internal static bool IsSameOpenAiReset(DateTimeOffset? a, DateTimeOffset? b) =>
            SameOpenAiReset(a, b);

        internal static IReadOnlyList<OpenAiCycleSummary> ExtractOpenAiCycles(
            ForecastReading[] readings,
            string plan,
            List<DateTimeOffset> gaps)
        {
            var raw = OpenAiCycles(readings, plan, gaps);
            var result = new List<OpenAiCycleSummary>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                var c = raw[i];
                result.Add(new OpenAiCycleSummary(
                    c.Round,
                    c.FirstAt,
                    c.LastAt,
                    c.FullAt,
                    c.After,
                    c.Until,
                    c.MinReset,
                    c.MaxReset,
                    c.LastReset,
                    c.Steps));
            }
            return result;
        }

        internal static bool MatchesOpenAiRoundReset(
            IReadOnlyList<OpenAiCycleSummary> cycles,
            int first,
            int last,
            DateTimeOffset reset,
            int windowMinutes)
        {
            var end = cycles[last];
            if (reset - end.MaxReset > end.MaxReset - end.MinReset
                && BeganAfter(end.LastAt, end.MaxReset, reset, windowMinutes))
            {
                return false;
            }

            var off = TimeSpan.MaxValue;
            for (int i = first; i <= last; i++)
            {
                var c = cycles[i];
                var d = ResetOff(c, reset);
                if (2 * d <= OpenAiSameResetTolerance - (c.MaxReset - c.MinReset) && d < off)
                    off = d;
            }

            return off < TimeSpan.MaxValue
                && !(first > 0 && ResetOff(cycles[first - 1], reset) < off)
                && !(last + 1 < cycles.Count && ResetOff(cycles[last + 1], reset) < off);

            static TimeSpan ResetOff(OpenAiCycleSummary c, DateTimeOffset r) =>
                r < c.MinReset ? c.MinReset - r : r > c.MaxReset ? r - c.MaxReset : TimeSpan.Zero;
        }
    }
}
