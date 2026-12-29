namespace TokenScope.Core.Forecast;

internal readonly record struct PricedUnifiedCall(
    UnifiedCall Call,
    string NormalizedModel,
    UnifiedPricingQuote Quote);

internal sealed class NormalizedCycle
{
    public string AccountId { get; init; } = string.Empty;
    public string PlanId { get; init; } = string.Empty;
    public DateTimeOffset? ResetAt { get; init; }
    public bool IsMidCycleRollback { get; init; }
    public int DeSpikedReadings { get; set; }
    public List<UnifiedReading> Readings { get; } = [];
}

internal sealed class NormalizedStep
{
    public int RunId { get; init; }
    public DateTimeOffset FromAt { get; init; }
    public DateTimeOffset ToAt { get; init; }
    public double FromUsed { get; init; }
    public double ToUsed { get; init; }
    public double DeltaPoints { get; init; }
    public double RawDeltaPoints { get; init; }
    public double StepPrev { get; init; }
    public double StepCurr { get; init; }
    public bool FromExactZero { get; init; }
    public bool HalfStepAdjusted { get; init; }
    public Dictionary<string, double> ModelUsd { get; init; } = new(StringComparer.Ordinal);
    public double TotalUsd { get; init; }
}

/// <summary>
/// Layer 2: Hard boundary segmentation (account / plan / reset / mid-cycle rollback to 0%),
/// transient zero-glitch guard, suffix-minimum reservation-spike de-spiking, and
/// 0% -> 1% first-crossing half-step quantization bias correction.
/// </summary>
internal static class CycleNormalizer
{
    internal static readonly TimeSpan ResetTolerance = TimeSpan.FromMinutes(15);

    public static List<NormalizedCycle> SegmentCycles(IReadOnlyList<UnifiedReading> readings)
    {
        var cycles = new List<NormalizedCycle>();
        NormalizedCycle? cur = null;
        bool carryGapOnSkip = false;

        for (int i = 0; i < readings.Count; i++)
        {
            var r = readings[i];
            bool hardAccountOrPlan = cur is null
                || !string.Equals(cur.AccountId, r.AccountId, StringComparison.Ordinal)
                || !string.Equals(cur.PlanId, r.PlanId, StringComparison.Ordinal);

            bool newCycle = hardAccountOrPlan;
            bool isRollback = false;

            if (!newCycle && cur!.Readings.Count > 0)
            {
                var prev = cur.Readings[^1];
                bool resetChanged = prev.ResetAt.HasValue && r.ResetAt.HasValue
                    && (r.ResetAt.Value - prev.ResetAt.Value).Duration() > ResetTolerance;

                // Detect real mid-cycle quota rollbacks (full reset to 0%, missed-zero rollback,
                // or partial rollback like 42% -> 30%) when ResetAt stays unchanged, while rejecting
                // transient dip polls that rebound back near prev.UsedPercent within 15 minutes.
                double step = double.IsFinite(r.Step) && r.Step > 0.0 && r.Step <= 25.0 ? r.Step : 1.0;
                double drop = prev.UsedPercent - r.UsedPercent;
                bool rollbackDrop = !resetChanged && (
                    drop > Math.Max(2.0, 0.9 + 2.0 * step)
                    || (r.UsedPercent <= 0.01 && prev.UsedPercent >= 2.0));

                if (rollbackDrop)
                {
                    if (IsTransientReboundDip(readings, i, prev))
                    {
                        carryGapOnSkip |= r.IsGapBefore;
                        continue;
                    }
                    newCycle = true;
                    isRollback = true;
                }
                else if (resetChanged)
                {
                    newCycle = true;
                }
            }

            if (newCycle)
            {
                cur = new NormalizedCycle
                {
                    AccountId = r.AccountId ?? string.Empty,
                    PlanId = r.PlanId ?? string.Empty,
                    ResetAt = r.ResetAt,
                    IsMidCycleRollback = isRollback
                };
                cycles.Add(cur);
            }
            var added = carryGapOnSkip && !r.IsGapBefore ? r with { IsGapBefore = true } : r;
            carryGapOnSkip = false;
            cur!.Readings.Add(added);
        }

        // De-spike transient reservation bounces (e.g. Google +0.9% spikes) within each cycle,
        // never smoothing backward across an explicit IsGapBefore boundary.
        foreach (var cyc in cycles)
        {
            var list = cyc.Readings;
            if (list.Count < 2) continue;
            var cleaned = new double[list.Count];
            for (int i = 0; i < list.Count; i++) cleaned[i] = list[i].UsedPercent;

            int deSpiked = 0;
            for (int i = list.Count - 2; i >= 0; i--)
            {
                if (list[i + 1].IsGapBefore)
                    continue;
                var gap = list[i + 1].At - list[i].At;
                double drop = cleaned[i] - cleaned[i + 1];
                if (drop > 0 && (gap <= TimeSpan.FromMinutes(20) || (gap <= TimeSpan.FromMinutes(30) && drop <= 2.0)))
                {
                    cleaned[i] = cleaned[i + 1];
                    deSpiked++;
                }
            }
            cyc.DeSpikedReadings = deSpiked;
            for (int i = 0; i < list.Count; i++)
                list[i] = list[i] with { UsedPercent = cleaned[i] };
        }

        return cycles;
    }

    private static bool IsTransientReboundDip(IReadOnlyList<UnifiedReading> readings, int index, UnifiedReading prev)
    {
        var curr = readings[index];
        for (int j = index + 1; j < readings.Count; j++)
        {
            var next = readings[j];
            if (next.At - curr.At > TimeSpan.FromMinutes(15))
                break;
            if (!string.Equals(next.AccountId, curr.AccountId, StringComparison.Ordinal)
                || !string.Equals(next.PlanId, curr.PlanId, StringComparison.Ordinal))
                continue;
            bool sameReset = !curr.ResetAt.HasValue || !next.ResetAt.HasValue
                || (next.ResetAt.Value - curr.ResetAt.Value).Duration() <= ResetTolerance;
            if (sameReset && next.UsedPercent >= prev.UsedPercent - 1.0)
                return true;
        }
        return false;
    }

    public static string? FindPlanAt(IReadOnlyList<NormalizedCycle> cycles, DateTimeOffset at)
    {
        for (int i = cycles.Count - 1; i >= 0; i--)
        {
            if (cycles[i].Readings.Count > 0 && cycles[i].Readings[0].At <= at)
                return cycles[i].PlanId;
        }
        return null;
    }

    public static List<NormalizedStep> ExtractSteps(
        NormalizedCycle cycle,
        IReadOnlyList<PricedUnifiedCall> pricedCalls) => ExtractSteps(cycle, pricedCalls, out _);

    public static List<NormalizedStep> ExtractSteps(
        NormalizedCycle cycle,
        IReadOnlyList<PricedUnifiedCall> pricedCalls,
        out NormalizedStep? unfinished)
    {
        unfinished = null;
        var steps = new List<NormalizedStep>();
        var list = cycle.Readings;
        if (list.Count < 2) return steps;

        DateTimeOffset cycleStart = list[0].At;
        int callIdx = FirstCallAfter(pricedCalls, cycleStart);

        int runId = 0;
        var anchor = list[0];
        bool anchorExactZero = anchor.UsedPercent <= 0.0;
        bool phaseKnown = anchorExactZero;

        for (int i = 1; i < list.Count; i++)
        {
            var curr = list[i];
            if (curr.IsGapBefore)
            {
                while (callIdx < pricedCalls.Count && pricedCalls[callIdx].Call.At <= curr.At)
                    callIdx++;
                anchor = curr;
                anchorExactZero = false;
                phaseKnown = false;
                runId++;
                continue;
            }

            // Top-coded clipped at 100%; do not use overage boundary.
            if (curr.UsedPercent >= 100.0) break;

            double rawDp = curr.UsedPercent - anchor.UsedPercent;
            double currStep = double.IsFinite(curr.Step) && curr.Step > 0.0 && curr.Step <= 25.0 ? curr.Step : 1.0;
            double prevStep = double.IsFinite(anchor.Step) && anchor.Step > 0.0 && anchor.Step <= 25.0 ? anchor.Step : currStep;
            double minJump = Math.Max(0.25, Math.Min(currStep, 1.0) * 0.8);
            if (rawDp < minJump && i < list.Count - 1) continue;

            var modelUsd = new Dictionary<string, double>(StringComparer.Ordinal);
            double totalUsd = 0.0;
            int nCalls = 0;
            double lastCallUsd = 0.0;

            while (callIdx < pricedCalls.Count && pricedCalls[callIdx].Call.At <= curr.At)
            {
                var item = pricedCalls[callIdx++];
                if (item.Call.At <= anchor.At) continue;
                double u = (double)item.Quote.ApiUsd;
                if (u > 0.0)
                {
                    modelUsd[item.NormalizedModel] = modelUsd.GetValueOrDefault(item.NormalizedModel) + u;
                    totalUsd += u;
                    lastCallUsd = u;
                    nCalls++;
                }
            }

            if (totalUsd <= 0.0)
            {
                // Pure external usage step with zero local calls breaks the contiguous run.
                anchor = curr;
                anchorExactZero = false;
                phaseKnown = true;
                runId++;
                continue;
            }

            // Correct half-step bias on the first crossing from 0% OR from an unknown mid-cell phase
            // (non-zero rollback start, post-gap anchor, or returning account). The !phaseKnown branch
            // intentionally leaves halfStepAdjusted = false because the solver already accounts for
            // non-zero starting uncertainty via StepPrev^2 / 12.
            double effDp = rawDp;
            bool halfStepAdjusted = false;
            var rounding = (curr.Rounding ?? "round").Trim().ToLowerInvariant();
            double overshootFraction = Math.Min(0.5, 0.5 * (lastCallUsd / totalUsd));
            if (anchorExactZero && rawDp <= 1.5 * currStep && currStep >= 0.5 && nCalls >= 2)
            {
                if (rounding == "round")
                {
                    effDp = Math.Max(0.25 * currStep, rawDp - 0.5 * currStep * (1.0 - overshootFraction));
                    halfStepAdjusted = true;
                }
                else if (rounding == "floor")
                {
                    effDp = rawDp + 0.5 * currStep * overshootFraction;
                    halfStepAdjusted = true;
                }
            }
            else if (!phaseKnown)
            {
                effDp = Math.Max(0.25 * currStep, rawDp - 0.5 * currStep * (1.0 - overshootFraction));
            }

            var step = new NormalizedStep
            {
                RunId = runId,
                FromAt = anchor.At,
                ToAt = curr.At,
                FromUsed = anchor.UsedPercent,
                ToUsed = curr.UsedPercent,
                DeltaPoints = effDp,
                RawDeltaPoints = rawDp,
                StepPrev = prevStep,
                StepCurr = currStep,
                FromExactZero = anchorExactZero,
                HalfStepAdjusted = halfStepAdjusted,
                ModelUsd = modelUsd,
                TotalUsd = totalUsd
            };
            // A flat final poll with local spend can pay back a previous reservation.
            // It is never a stand-alone positive-rate observation.
            if (rawDp < minJump)
            {
                unfinished = step;
                break;
            }
            steps.Add(step);

            anchor = curr;
            anchorExactZero = false;
            phaseKnown = true;
        }

        return steps;
    }

    private static int FirstCallAfter(IReadOnlyList<PricedUnifiedCall> pricedCalls, DateTimeOffset ts)
    {
        int lo = 0, hi = pricedCalls.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (pricedCalls[mid].Call.At <= ts) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
