namespace TokenScope.Core.Forecast;

internal sealed record RegimePriorState(
    string PlanId,
    double LogThetaMean,
    double LogThetaVar,
    Dictionary<string, (double Mean, double Var)> LogBetaByModel,
    bool ThetaUninformative = false,
    double EmpiricalBoundaryVar = 0.0);

internal sealed record RegimeDetectionResult(
    int ActiveStartIndex,
    bool ChangePointDetected,
    bool PriorRejected,
    HashSet<int> ExternalGlitchIndices,
    IReadOnlyList<RegimeAlternative>? Alternatives = null,
    double EmpiricalBoundaryVar = 0.0);

// StartIndex = -1 rejects the cross-reset prior, 0 keeps it, positive values start a new run.
internal readonly record struct RegimeAlternative(int StartIndex, HashSet<int> ExternalGlitchIndices, double Weight);

/// <summary>
/// Layer 3: Online Adams-MacKay Bayesian Change-Point Detection (BOCPD) with:
/// - One-way external-usage glitch guard (protects against permanent single-step external spikes);
/// - Causal transient-rebound detection + MA(1) boundary-error prediction (prevents transient
///   reservation spikes such as Google +0.9% bounces from being dropped as one-way glitches or
///   spawning false changepoints on the subsequent payback step);
/// - Competing s=-1 cross-reset silent quota-change hypothesis.
/// </summary>
internal sealed class BocpdRegimeTracker(int prefixLength)
{
    private const double Hazard = 0.025;            // prior changepoint prob per step
    private const double ResetShiftProb = 0.12;     // prob that quota silently changed right at reset
    private const double ExternalSpikeProb = 0.035; // 1-step permanent external-usage spike guard
    private const double ExternalSpikeSigma = 8.0;  // % points scale for unrecorded external spend
    private const double ChangePointThreshold = 0.65;
    private const int MaxHyps = 36;

    private static readonly double LogHazard = Math.Log(Hazard);
    private static readonly double LogContinuation = Math.Log(1.0 - Hazard);
    private static readonly double LogExternal = Math.Log(ExternalSpikeProb);
    private static readonly double LogInlier = Math.Log(1.0 - ExternalSpikeProb);
    private static readonly double LogTwo = Math.Log(2.0);
    private static readonly double LogReset = Math.Log(ResetShiftProb);
    private static readonly double LogKeepPrior = Math.Log(1.0 - ResetShiftProb);

    // Local to one SolveCycle. Only the unweighted passes share this prefix.
    private readonly int _prefixLength = prefixLength;
    private List<Hypothesis>? _snapshot;

    internal const double EmpiricalBoundaryThreshold = 0.015;

    internal static double EffectiveBoundaryVariance(double empiricalBoundaryVar) =>
        empiricalBoundaryVar >= EmpiricalBoundaryThreshold ? empiricalBoundaryVar : 0.0;

    internal static double BoundaryVariance(double step, bool fromExactZero, double empiricalBoundaryVar = 0.0) =>
        fromExactZero ? 0.0 : Math.Max(step * step / 12.0, EffectiveBoundaryVariance(empiricalBoundaryVar));

    private sealed class Hypothesis
    {
        public Hypothesis(int startIndex, double logTheta, double logVar, double initialBoundaryVar = 0.0)
        {
            StartIndex = startIndex;
            _theta0 = Math.Exp(logTheta);
            _linVar0 = Math.Max(1e-12, _theta0 * _theta0 * logVar);
            _linPrec0 = 1.0 / _linVar0;
            _weakPrior = logVar >= 1.5;
            EmpiricalBoundaryVar = Math.Clamp(initialBoundaryVar, 0.0, 0.45);
        }

        private readonly double _theta0, _linVar0, _linPrec0;
        private readonly bool _weakPrior;
        public int StartIndex { get; }
        public double LogWeight { get; set; }
        public double LastExternalProbability { get; set; }
        // Causal online estimator of MA(1) opposite-sign boundary-timing dipole variance
        // (0.0 on clean quantization-limited meters; self-calibrates on async polling lag meters).
        public double EmpiricalBoundaryVar { get; private set; }
        private double _lastRawErr;
        private NormalizedStep? _lastStep;
        private bool _hasLastRawErr;

        // Sufficient statistics over contiguous telescoped runs inside this hypothesis
        public double SumWeightedX2 { get; set; }
        public double SumWeightedXY { get; set; }
        public double CurrentRunX { get; set; }
        public double CurrentRunY { get; set; }
        public int CurrentRunId { get; set; } = -1;
        public DateTimeOffset CurrentRunEndAt { get; set; }
        public double CurrentRunStartStep { get; set; }
        public double CurrentRunEndStep { get; set; }
        public bool CurrentRunStartZero { get; set; }
        public int CleanSteps { get; set; }

        // Filtered MA(1) boundary perturbation eta_{i-1} inside the current contiguous run
        public double BoundaryErrHat { get; set; }

        public HashSet<int>? Glitches { get; set; }

        public Hypothesis Copy()
        {
            var copy = (Hypothesis)MemberwiseClone();
            if (Glitches is not null) copy.Glitches = new HashSet<int>(Glitches);
            return copy;
        }

        public (double Theta, double VarTheta) EstimateTheta()
        {
            double sumX2 = SumWeightedX2;
            double sumXY = SumWeightedXY;
            if (CurrentRunX > 0 && CurrentRunY > 0)
            {
                double vRun = RunVariance(CurrentRunStartStep, CurrentRunEndStep, CurrentRunStartZero, CurrentRunY, EmpiricalBoundaryVar);
                sumX2 += (CurrentRunX * CurrentRunX) / vRun;
                sumXY += (CurrentRunX * CurrentRunY) / vRun;
            }
            if (sumX2 <= 0) return (_theta0, _linVar0);

            double postPrec = _linPrec0 + sumX2;
            double theta;
            if (_weakPrior && sumX2 > 0)
            {
                double dataTheta = sumXY / sumX2;
                double wData = sumX2 / (sumX2 + _linPrec0 * 0.2);
                theta = wData * dataTheta + (1.0 - wData) * _theta0;
            }
            else
            {
                theta = (_linPrec0 * _theta0 + sumXY) / postPrec;
            }
            theta = Math.Clamp(theta, 1e-5, 100.0);
            double postVar = Math.Max(1.0 / postPrec, (0.015 * theta) * (0.015 * theta));
            return (theta, postVar);
        }

        public bool IsAdjacentTo(NormalizedStep s) =>
            CurrentRunId == s.RunId && CurrentRunEndAt == s.FromAt;

        public void AddCleanStep(NormalizedStep s, double x, double dy, double nextBoundaryErrHat, bool adjacent, double rawErr)
        {
            if (!adjacent)
            {
                FlushCurrentRun();
                CurrentRunId = s.RunId;
                CurrentRunX = x;
                CurrentRunY = dy;
                CurrentRunStartStep = s.StepPrev;
                CurrentRunEndStep = s.StepCurr;
                CurrentRunStartZero = s.FromExactZero;
                _hasLastRawErr = false;
                _lastStep = null;
            }
            else
            {
                // Opposite-sign adjacent residuals measure pure MA(1) boundary-timing lag ONLY when
                // consecutive steps have nearly identical model composition (L1 mix distance <= 0.10).
                // Composition shifts (e.g. 100% A next to 80% A + 20% B before beta calibration) are
                // excluded so uncalibrated model-weight differences never masquerade as meter noise.
                if (_hasLastRawErr && _lastStep is not null && HasStableModelMix(_lastStep, s))
                {
                    double dipole = -_lastRawErr * rawErr;
                    double sample = dipole > 0.0 ? Math.Min(dipole, 1.5) : 0.0;
                    EmpiricalBoundaryVar = Math.Clamp(0.75 * EmpiricalBoundaryVar + 0.25 * sample, 0.0, 0.45);
                }
                CurrentRunX += x;
                CurrentRunY += dy;
                CurrentRunEndStep = s.StepCurr;
            }
            _lastRawErr = rawErr;
            _lastStep = s;
            _hasLastRawErr = true;
            CurrentRunEndAt = s.ToAt;
            BoundaryErrHat = nextBoundaryErrHat;
            CleanSteps++;
        }

        public void BreakRunOnGlitch()
        {
            FlushCurrentRun();
            CurrentRunId = -1;
            BoundaryErrHat = 0.0;
            _hasLastRawErr = false;
            _lastStep = null;
        }

        private void FlushCurrentRun()
        {
            if (CurrentRunX > 0 && CurrentRunY > 0)
            {
                double vRun = RunVariance(CurrentRunStartStep, CurrentRunEndStep, CurrentRunStartZero, CurrentRunY, EmpiricalBoundaryVar);
                SumWeightedX2 += (CurrentRunX * CurrentRunX) / vRun;
                SumWeightedXY += (CurrentRunX * CurrentRunY) / vRun;
            }
            CurrentRunX = 0;
            CurrentRunY = 0;
        }

        private static double RunVariance(double stepStart, double stepEnd, bool fromZero, double dy, double empBoundaryVar)
        {
            double qVar = BoundaryVariance(stepStart, fromZero, empBoundaryVar) + BoundaryVariance(stepEnd, false, empBoundaryVar);
            double relVar = (0.055 * dy) * (0.055 * dy);
            return Math.Max(1e-4, qVar + relVar);
        }
    }

    public static RegimeDetectionResult DetectActiveRegime(
        IReadOnlyList<NormalizedStep> steps,
        RegimePriorState? prior,
        IReadOnlyDictionary<string, double>? betaOverride,
        bool retainAlternatives = false,
        BocpdRegimeTracker? prefix = null)
    {
        if (steps.Count == 0)
            return new RegimeDetectionResult(0, false, false, [], EmpiricalBoundaryVar: prior?.EmpiricalBoundaryVar ?? 0.0);

        int count = steps.Count;
        Span<double> spend = count <= 128 ? stackalloc double[count] : new double[count];
        for (int i = 0; i < count; i++) spend[i] = EffectiveSpend(steps[i], betaOverride);
        double firstSpend = Math.Max(1e-6, spend[0]);
        double initLogTheta = prior?.LogThetaMean
            ?? Math.Log(Math.Clamp(steps[0].DeltaPoints / firstSpend, 1e-4, 10.0));
        double initLogVar = prior?.LogThetaVar ?? 2.25;

        // StartIndex == -1 encodes the "Fresh-Round (prior rejected at reset)" hypothesis starting at step 0.
        var hyps = new List<Hypothesis>(Math.Min(count + 1, MaxHyps + 1));
        int first = 0;
        double initBoundaryVar = prior?.EmpiricalBoundaryVar ?? 0.0;
        if (prefix?._snapshot is { } saved)
        {
            first = prefix._prefixLength;
            foreach (var h in saved) hyps.Add(h.Copy());
        }
        else if (prior is not null)
        {
            hyps.Add(new Hypothesis(0, initLogTheta, initLogVar, initBoundaryVar) { LogWeight = LogKeepPrior });
            hyps.Add(new Hypothesis(-1, initLogTheta, 1.6 * 1.6, initBoundaryVar) { LogWeight = LogReset });
        }
        else
        {
            hyps.Add(new Hypothesis(0, initLogTheta, initLogVar, initBoundaryVar));
        }

        for (int i = first; i < count; i++)
        {
            var s = steps[i];
            double x = spend[i];
            double dy = s.DeltaPoints;
            double halfStepBonus = s.HalfStepAdjusted ? s.StepCurr * s.StepCurr / 8.0 : 0.0;

            double minExternalExcess = Math.Max(1.5 * Math.Max(s.StepPrev, s.StepCurr), 1.0);
            bool splitLast = retainAlternatives && i == count - 1;
            var next = i + 1 < count ? steps[i + 1] : null;
            if (next is not null && (next.RunId != s.RunId || next.FromAt != s.ToAt)) next = null;
            var next2 = next is not null && i + 2 < count ? steps[i + 2] : null;
            if (next2 is not null && next is not null && (next2.RunId != next.RunId || next2.FromAt != next.ToAt)) next2 = null;

            double bestOldLogTheta = initLogTheta;
            double bestOldLogW = double.NegativeInfinity;
            double bestOldBoundaryVar = initBoundaryVar;
            double cpMassLog = double.NegativeInfinity;

            foreach (var h in hyps)
            {
                var (theta, varTheta) = h.EstimateTheta();
                if (h.LogWeight > bestOldLogW)
                {
                    bestOldLogW = h.LogWeight;
                    bestOldLogTheta = Math.Log(theta);
                    bestOldBoundaryVar = h.EmpiricalBoundaryVar;
                }

                double empBVar = h.EmpiricalBoundaryVar >= 0.015 ? h.EmpiricalBoundaryVar : 0.0;
                double stepVar = BoundaryVariance(s.StepPrev, s.FromExactZero, empBVar)
                    + BoundaryVariance(s.StepCurr, false, empBVar)
                    + halfStepBonus;
                double effStep = Math.Max(s.StepCurr, Math.Sqrt(12.0 * empBVar));

                double rawPred = theta * x;
                bool adjacent = h.IsAdjacentTo(s);
                double boundaryCarry = adjacent ? h.BoundaryErrHat : 0.0;
                double pred = Math.Max(0.1, rawPred - boundaryCarry);
                double err = dy - pred;
                double rawErr = dy - rawPred;

                // Causal transient boundary-spike rebound check (all steps <= asOf):
                // A temporary reservation spike (+b_i) or async delayed debit (-b_i) on reading i
                // is paid back on step i+1 (or i+2 after a 2-step plateau), whereas real external
                // usage is permanent and a real quota cut persists with same-sign residuals.
                bool isTransientRebound = rawErr != 0.0 && next is not null
                    && IsCausalTransientRebound(effStep, next, next2, spend, i, theta, rawErr);

                double relVar = ProcessVariance(Math.Max(dy, rawPred));
                double baseS = Math.Max(1e-4, stepVar + relVar + x * x * varTheta);
                double evalS = isTransientRebound
                    ? baseS + 0.5 * effStep * effStep + 0.25
                    : baseS;

                double logPNorm = -0.5 * (Math.Log(2.0 * Math.PI * evalS) + (err * err) / evalS);

                // External usage E >= 0 can ONLY cause positive excess (err > 0) and is permanent.
                double logPExt = double.NegativeInfinity;
                if (!isTransientRebound && err > 0.0 && h.CleanSteps >= 2)
                {
                    double sExt = baseS + ExternalSpikeSigma * ExternalSpikeSigma;
                    logPExt = LogExternal
                        - 0.5 * (Math.Log(2.0 * Math.PI * sExt) + (err * err) / sExt)
                        + LogTwo;
                }

                double logPInlier = LogInlier + logPNorm;
                double logLik = LogSumExp(logPInlier, logPExt);
                bool isGlitch = !isTransientRebound
                    && logPExt > logPInlier
                    && err > 2.2 * Math.Sqrt(baseS)
                    && rawErr > minExternalExcess;

                // Each run has exactly one continuation. Accumulate its pre-update
                // mass for the single fresh run before advancing this one in place.
                if (i > 0)
                    cpMassLog = LogSumExp(cpMassLog, h.LogWeight + LogHazard);
                h.LogWeight = h.LogWeight + LogContinuation + logLik;
                if (splitLast)
                    h.LastExternalProbability = Math.Exp(logPExt - logLik);
                if (!isGlitch)
                {
                    double spikeAllowance = isTransientRebound ? Math.Max(1.0, effStep) : 0.5 * effStep;
                    double nextBoundaryHat = Math.Clamp(
                        0.65 * err,
                        -0.5 * effStep - (isTransientRebound && err < 0.0 ? spikeAllowance : 0.0),
                        0.5 * effStep + spikeAllowance);
                    h.AddCleanStep(s, x, dy, nextBoundaryHat, adjacent, rawErr);
                }
                else
                {
                    h.BreakRunOnGlitch();
                    (h.Glitches ??= []).Add(i);
                }
            }

            // Spawn new regime hypothesis starting at step i
            if (i > 0 && double.IsFinite(cpMassLog))
            {
                const double cpPriorLogVar = 1.6 * 1.6;
                var fresh = new Hypothesis(i, bestOldLogTheta, cpPriorLogVar, bestOldBoundaryVar);
                double freshEmp = bestOldBoundaryVar >= 0.015 ? bestOldBoundaryVar : 0.0;
                double freshStepVar = BoundaryVariance(s.StepPrev, s.FromExactZero, freshEmp)
                    + BoundaryVariance(s.StepCurr, false, freshEmp)
                    + halfStepBonus;
                double obsLogTheta = Math.Log(Math.Clamp(dy / Math.Max(1e-6, x), 1e-5, 100.0));
                double obsLogVar = freshStepVar / Math.Max(0.25, dy * dy) + 0.06;
                double sLog = cpPriorLogVar + obsLogVar;
                double diffLog = obsLogTheta - bestOldLogTheta;
                double logLikCp = -0.5 * (Math.Log(2.0 * Math.PI * sLog) + (diffLog * diffLog) / sLog)
                    - Math.Log(Math.Max(0.25, dy));
                fresh.LogWeight = cpMassLog + logLikCp;
                fresh.AddCleanStep(s, x, dy, 0.0, fresh.IsAdjacentTo(s), 0.0);
                hyps.Add(fresh);
            }

            // At most MaxHyps + 1 entries, nearly sorted from the previous step.
            // Keep ties in their previous order, as for OrderByDescending.
            double maxLw = double.NegativeInfinity;
            foreach (var h in hyps) maxLw = Math.Max(maxLw, h.LogWeight);
            double sum = 0;
            foreach (var h in hyps) sum += Math.Exp(h.LogWeight - maxLw);
            double norm = maxLw + Math.Log(sum);
            for (int k = 0; k < hyps.Count; k++)
            {
                var current = hyps[k];
                current.LogWeight -= norm;
                int j = k;
                while (j > 0 && hyps[j - 1].LogWeight < current.LogWeight)
                {
                    hyps[j] = hyps[j - 1];
                    --j;
                }
                hyps[j] = current;
            }
            if (hyps.Count > MaxHyps) hyps.RemoveAt(MaxHyps);
            if (prefix is not null && i + 1 == prefix._prefixLength)
            {
                prefix._snapshot = new List<Hypothesis>(hyps.Count);
                foreach (var h in hyps) prefix._snapshot.Add(h.Copy());
            }
        }

        double cpPosterior = 0;
        foreach (var h in hyps)
            if (h.StartIndex > 0) cpPosterior += Math.Exp(h.LogWeight);
        bool changed = cpPosterior >= ChangePointThreshold;
        var winner = hyps[0];
        foreach (var h in hyps)
        {
            if ((h.StartIndex > 0) != changed) continue;
            winner = h;
            break;
        }
        return new RegimeDetectionResult(Math.Max(0, winner.StartIndex), winner.StartIndex > 0,
            winner.StartIndex == -1, winner.Glitches ?? [],
            retainAlternatives ? SplitLastObservation(hyps, steps.Count - 1) : null,
            winner.EmpiricalBoundaryVar);
    }

    private static List<RegimeAlternative> SplitLastObservation(
        List<Hypothesis> hyps, int last)
    {
        // The continuation likelihood already includes external usage. Undo that marginalization
        // only for the undecided endpoint. A fresh regime has no external component.
        Span<double> mass = stackalloc double[hyps.Count]; // capped at MaxHyps
        double retainedMass = 0.0;
        for (int i = 0; i < hyps.Count; i++)
        {
            mass[i] = Math.Exp(hyps[i].LogWeight);
            retainedMass += mass[i];
        }
        var alternatives = new List<RegimeAlternative>(2 * hyps.Count);
        for (int i = 0; i < hyps.Count; i++)
        {
            var h = hyps[i];
            double weight = mass[i] / retainedMass;
            if (weight == 0.0) continue;
            var excluded = h.Glitches ?? [];
            if (h.LastExternalProbability < 1.0)
            {
                var keep = excluded;
                if (excluded.Contains(last))
                {
                    keep = new HashSet<int>(excluded);
                    keep.Remove(last);
                }
                alternatives.Add(new(h.StartIndex, keep, weight * (1.0 - h.LastExternalProbability)));
            }
            if (h.LastExternalProbability > 0.0)
            {
                var skip = excluded.Contains(last) ? excluded : new HashSet<int>(excluded) { last };
                alternatives.Add(new(h.StartIndex, skip, weight * h.LastExternalProbability));
            }
        }
        return alternatives;
    }

    private static bool IsCausalTransientRebound(
        double step, NormalizedStep next, NormalizedStep? next2, ReadOnlySpan<double> spend,
        int index, double theta, double rawErr)
    {
        double effStep = Math.Max(step, 0.25);
        double absErr = Math.Abs(rawErr);
        if (absErr > Math.Max(2.5, 2.5 * effStep)) return false;
        double nextErr = next.DeltaPoints - theta * spend[index + 1];
        double cancelTolerance = Math.Max(0.75 * effStep, 0.55 * absErr);
        bool oppositeSign = (rawErr > 0.0 && nextErr < 0.0) || (rawErr < 0.0 && nextErr > 0.0);
        if (oppositeSign && Math.Abs(rawErr + nextErr) <= cancelTolerance)
            return true;

        // A two-step plateau can clear on the second adjacent observation.
        if (Math.Abs(nextErr) <= 0.65 * effStep && next2 is not null)
        {
            double next2Err = next2.DeltaPoints - theta * spend[index + 2];
            bool opposite2 = (rawErr > 0.0 && next2Err < 0.0) || (rawErr < 0.0 && next2Err > 0.0);
            return opposite2 && Math.Abs(rawErr + nextErr + next2Err) <= cancelTolerance;
        }
        return false;
    }

    private static bool HasStableModelMix(NormalizedStep prev, NormalizedStep curr)
    {
        if (prev.TotalUsd <= 0.0 || curr.TotalUsd <= 0.0
            || prev.ModelUsd.Count == 0 || curr.ModelUsd.Count == 0)
            return false;
        double l1 = 0.0;
        foreach (var (m, uPrev) in prev.ModelUsd)
        {
            double pShare = uPrev / prev.TotalUsd;
            double cShare = curr.ModelUsd.GetValueOrDefault(m) / curr.TotalUsd;
            l1 += Math.Abs(pShare - cShare);
        }
        foreach (var (m, uCurr) in curr.ModelUsd)
        {
            if (!prev.ModelUsd.ContainsKey(m))
                l1 += uCurr / curr.TotalUsd;
        }
        return l1 <= 0.10;
    }

    internal static double ProcessVariance(double points) => (0.08 * points) * (0.08 * points);

    internal static double EffectiveSpend(NormalizedStep s, IReadOnlyDictionary<string, double>? betaOverride)
    {
        if (betaOverride is null || betaOverride.Count == 0) return s.TotalUsd;
        double sum = 0.0;
        foreach (var (m, u) in s.ModelUsd)
            sum += u * betaOverride.GetValueOrDefault(m, 1.0);
        return sum;
    }

    private static double LogSumExp(double a, double b)
    {
        if (double.IsNegativeInfinity(a)) return b;
        if (double.IsNegativeInfinity(b)) return a;
        double m = Math.Max(a, b);
        return m + Math.Log(1.0 + Math.Exp(Math.Min(a, b) - m));
    }
}
