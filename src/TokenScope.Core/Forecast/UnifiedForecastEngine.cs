namespace TokenScope.Core.Forecast;

/// <summary>
/// r46 Unified Cross-Platform Dynamic Forecast Engine (PR-1 Core).
/// Strictly causal at asOf (zero future leakage across both event time and availability time).
/// Orchestrates all five physical layers:
///   1. UnifiedRateCardRegistry (3-tier graceful degradation, never poisons segments)
///   2. CycleNormalizer (hard account/plan/reset splits + mid-cycle rollback + de-spiking + 0->1% correction)
///   3. BocpdRegimeTracker (online BOCPD + external glitch guard + transient rebound protection + s=-1 reset check)
///   4. HierarchicalGlsPoolSolver (O(n) tridiagonal MA(1) GLS + dipole refinement + hierarchical MAP + Laplace 90% CI)
///   5. AdaptiveWorkloadMeter (price of a million tokens from the last day of use, platform mix for unused models) + T1-T4 grading
/// </summary>
public sealed class UnifiedForecastEngine
{
    internal const double Z90 = 1.645;
    internal const string PendingChangeNote = "本次消耗偏离预期，可能是临时占用、外部使用或额度变化，待下一次读数确认";
    internal const string RegimeChangeNote = "消耗速率已变化，正在按新数据估算";
    private readonly UnifiedRateCardRegistry _rateCards;

    public UnifiedForecastEngine(UnifiedRateCardRegistry? rateCards = null)
    {
        _rateCards = rateCards ?? UnifiedRateCardRegistry.Default;
    }

    public async Task<UnifiedForecastSnapshot> EvaluateProviderAsync(
        IQuotaProviderAdapter adapter,
        DateTimeOffset asOf,
        bool live,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        var inputs = await adapter.ReadPoolsAsync(asOf, live, cancellationToken);
        var pools = new List<UnifiedPoolForecast>(inputs.Count);
        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pools.Add(EvaluatePool(input, asOf));
        }
        return new UnifiedForecastSnapshot(
            UnifiedForecastContract.SchemaVersion,
            UnifiedForecastContract.MethodVersion,
            UnifiedRateCardRegistry.NormalizeProvider(adapter.ProviderId),
            asOf,
            pools);
    }

    public UnifiedPoolForecast EvaluatePool(UnifiedPoolInput input, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(input);
        var provider = UnifiedRateCardRegistry.NormalizeProvider(input.ProviderId);

        // Strict causal filtering: neither event time nor receipt/availability time may exceed asOf.
        // Readings with UsedPercent > 100 are clamped to 100 (overage stays exhausted at 0% remaining
        // rather than falling back to a stale earlier reading). When a conflicted or invalid reading
        // is discarded, any IsGapBefore flag on it is carried forward to the next kept reading.
        var causalReadings = FilterAndOrder(input.Readings ?? [],
            r => r.At <= asOf && (r.AvailableAt ?? r.At) <= asOf, CompareReadings);
        var (readings, accountBoundaries) = NormalizeCausalReadings(causalReadings);

        if (readings.Length == 0)
        {
            double fallbackRem = input.OverrideRemainingPercent is { } ovEmpty && double.IsFinite(ovEmpty)
                ? Math.Clamp(ovEmpty, 0.0, 100.0)
                : 0.0;
            return new UnifiedPoolForecast(
                provider,
                input.AccountId ?? string.Empty,
                input.PlanId ?? string.Empty,
                input.PoolKey ?? string.Empty,
                input.PoolLabel ?? string.Empty,
                input.WindowMinutes,
                fallbackRem,
                null,
                ForecastConfidenceTier.T4_OfficialOnly,
                null,
                new ForecastRegimeState(false, 0.0, 0, 0, false, false),
                [],
                UnavailableReason: "no_verified_readings");
        }

        // Layer 2: Segment physical cycles (account / plan / reset / mid-cycle rollback) and de-spike.
        var cycles = CycleNormalizer.SegmentCycles(readings);
        var currentCycle = cycles[^1];
        var latestReading = currentCycle.Readings[^1];
        double remPct = input.OverrideRemainingPercent is { } ov && double.IsFinite(ov)
            ? Math.Clamp(ov, 0.0, 100.0)
            : Math.Clamp(100.0 - latestReading.UsedPercent, 0.0, 100.0);

        // Layer 1: Pre-price all causal calls with 3-tier prior fallback (never discards unknown models).
        var calls = FilterAndOrder(input.Calls ?? [],
            c => c.At <= asOf && (c.AvailableAt ?? c.At) <= asOf
                // TotalTokens sums the five nonnegative parts and saturates at long.MaxValue.
                && (c.FreshInput > 0 || c.CachedInput > 0 || c.CacheWrite5m > 0
                    || c.CacheWrite1h > 0 || c.OutputTokens > 0 || c.SideChargeUsd > 0m
                    || (c.SideChargeUsd is null && c.WebSearchRequests > 0 && IsClaudeProvider(c.Provider, provider))),
            CompareCalls);
        var pricedCalls = new PricedUnifiedCall[calls.Length];
        // O(1) advancing cursor for FindPlanAt (skipping any empty cycle) + exact unit-rate cache
        // for linear built-in rate cards (bypassing custom cards, side charges, web search fees,
        // Claude long-prompt thresholds, negative/over-limit counts, and non-standard providers).
        int cycleCursor = -1;
        for (int ci = 0; ci < cycles.Count; ci++)
        {
            if (cycles[ci].Readings.Count > 0) { cycleCursor = ci; break; }
        }
        bool allowFastPriceCache = !_rateCards.HasCustomCards;
        var unitQuoteCache = allowFastPriceCache
            ? new Dictionary<(string Provider, string RawModel, string Tier, string Plan, int DayKey), UnifiedPricingQuote>()
            : null;
        string prevRowProv = string.Empty, prevRowRawModel = string.Empty;
        string lastCacheProv = string.Empty, lastCacheRawModel = string.Empty, lastCacheTier = string.Empty, lastCachePlan = string.Empty;
        int lastCacheDayKey = -1;
        UnifiedPricingQuote lastUnitQuote = default;

        for (int i = 0; i < calls.Length; i++)
        {
            var c = calls[i];
            var callWithProvider = string.IsNullOrWhiteSpace(c.Provider) ? c with { Provider = provider } : c;
            var callProv = string.Equals(callWithProvider.Provider, provider, StringComparison.Ordinal)
                ? provider
                : UnifiedRateCardRegistry.NormalizeProvider(callWithProvider.Provider);
            var rawModel = callWithProvider.ModelId ?? string.Empty;
            var norm = i > 0
                && string.Equals(rawModel, prevRowRawModel, StringComparison.Ordinal)
                && string.Equals(callProv, prevRowProv, StringComparison.Ordinal)
                ? pricedCalls[i - 1].NormalizedModel
                : UnifiedRateCardRegistry.NormalizeModel(callProv, rawModel);
            prevRowProv = callProv;
            prevRowRawModel = rawModel;

            if (cycleCursor >= 0)
            {
                for (int nextCi = cycleCursor + 1; nextCi < cycles.Count; nextCi++)
                {
                    if (cycles[nextCi].Readings.Count == 0) continue;
                    if (cycles[nextCi].Readings[0].At <= c.At) cycleCursor = nextCi;
                    else break;
                }
            }
            var plan = cycleCursor >= 0 && cycles[cycleCursor].Readings[0].At <= c.At
                ? cycles[cycleCursor].PlanId
                : currentCycle.PlanId;

            const long MaxTok = 1_000_000_000_000_000L;
            bool countsInLinearRange = c.FreshInput >= 0 && c.FreshInput <= MaxTok
                && c.CachedInput >= 0 && c.CachedInput <= MaxTok
                && c.CacheWrite5m >= 0 && c.CacheWrite5m <= MaxTok
                && c.CacheWrite1h >= 0 && c.CacheWrite1h <= MaxTok
                && c.OutputTokens >= 0 && c.OutputTokens <= MaxTok;

            bool canCache = allowFastPriceCache
                && countsInLinearRange
                && c.SideChargeUsd is null
                && c.WebSearchRequests <= 0
                && (callProv is "openai" or "claude" or "google");

            if (canCache && callProv == "claude"
                && ClaudeCode.ClaudeModelPricing.TryGetPrice(norm, out var claudePrice)
                && claudePrice.LongPromptThresholdTokens > 0)
            {
                long promptTok = c.FreshInput + c.CachedInput + c.CacheWrite5m + c.CacheWrite1h;
                if (promptTok > claudePrice.LongPromptThresholdTokens)
                    canCache = false;
            }

            UnifiedPricingQuote quote;
            if (!canCache)
            {
                quote = _rateCards.Price(callWithProvider, plan);
            }
            else
            {
                var utcDt = c.At.UtcDateTime;
                int flags = 0;
                if (callProv == "openai")
                {
                    if (Accounting.CodexRateLedger.IntroductoryUltra(c.At)) flags |= 1;
                    if (c.At <= Accounting.CodexCreditRateCard.Metadata.ReviewDueAtUtc) flags |= 2;
                    if (c.At <= Accounting.OpenAiApiStandardRateCard.Metadata.ReviewDueAtUtc) flags |= 4;
                }
                int dayKey = (((utcDt.Year * 10000) + (utcDt.Month * 100) + utcDt.Day) << 3) | flags;
                var tierKey = (c.Tier ?? "standard").Trim().ToLowerInvariant();
                UnifiedPricingQuote uq;
                if (dayKey == lastCacheDayKey
                    && string.Equals(callProv, lastCacheProv, StringComparison.Ordinal)
                    && string.Equals(rawModel, lastCacheRawModel, StringComparison.Ordinal)
                    && string.Equals(tierKey, lastCacheTier, StringComparison.Ordinal)
                    && string.Equals(plan, lastCachePlan, StringComparison.Ordinal))
                {
                    uq = lastUnitQuote;
                }
                else
                {
                    var cacheKey = (callProv, rawModel, tierKey, plan, dayKey);
                    if (!unitQuoteCache!.TryGetValue(cacheKey, out uq))
                    {
                        // Probe with original rawModel/tierKey and 1,000 fresh tokens (well below any
                        // Claude long-prompt threshold) to retrieve exact per-million rates & tier.
                        uq = _rateCards.Price(new UnifiedCall(c.At, callProv, rawModel, tierKey, 1_000L, 0, 0, 0, 0), plan);
                        unitQuoteCache[cacheKey] = uq;
                    }
                    lastCacheProv = callProv;
                    lastCacheRawModel = rawModel;
                    lastCacheTier = tierKey;
                    lastCachePlan = plan;
                    lastCacheDayKey = dayKey;
                    lastUnitQuote = uq;
                }
                decimal usd = (c.FreshInput * uq.InputPerMillion
                    + c.CachedInput * uq.CachedPerMillion
                    + c.CacheWrite5m * uq.CacheWrite5mPerMillion
                    + c.CacheWrite1h * uq.CacheWrite1hPerMillion
                    + c.OutputTokens * uq.OutputPerMillion) / 1_000_000m;
                quote = uq with { ApiUsd = usd };
            }
            pricedCalls[i] = new PricedUnifiedCall(callWithProvider, norm, quote);
        }

        // Isolate calls belonging to the active account immediately after pricing so foreign-account
        // calls (e.g. A -> B -> A, including when a switch instant's reading was dropped for
        // ResetAt/usage conflict while every row at that instant agreed on the switched account)
        // never pollute price tiers, prior sigmas, solver steps, or the price of tokens.
        bool hasForeignAccounts = accountBoundaries.Any(
            b => !string.Equals(b.AccountId, currentCycle.AccountId, StringComparison.Ordinal));
        var ownAccountCalls = hasForeignAccounts
            ? FilterCallsForAccount(accountBoundaries, currentCycle.AccountId, pricedCalls)
            : pricedCalls;

        var modelPriceTier = new Dictionary<string, ForecastPriceTier>(StringComparer.Ordinal);
        var modelPriorSigma = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < ownAccountCalls.Length; i++)
        {
            var pc = ownAccountCalls[i];
            if (!modelPriceTier.ContainsKey(pc.NormalizedModel))
            {
                modelPriceTier[pc.NormalizedModel] = pc.Quote.Tier;
                modelPriorSigma[pc.NormalizedModel] = pc.Quote.PriorLogSigma;
            }
        }

        // Carry soft prior across same-(account, plan) cycles:
        // - Another account's cycles neither inform nor erase the current account's own prior (A -> B -> A).
        // - A plan-tier change on the same account hard-resets the prior (Pro -> Plus).
        RegimePriorState? prior = null;
        for (int ci = 0; ci < cycles.Count - 1; ci++)
        {
            var cyc = cycles[ci];
            if (!string.Equals(cyc.AccountId, currentCycle.AccountId, StringComparison.Ordinal))
            {
                continue;
            }
            if (!string.Equals(cyc.PlanId, currentCycle.PlanId, StringComparison.Ordinal))
            {
                prior = null;
                continue;
            }

            var steps = CycleNormalizer.ExtractSteps(cyc, ownAccountCalls);
            if (steps.Count == 0) continue;

            var solved = SolveCycle(steps, prior, modelPriorSigma);
            if (solved.Theta is > 0.0)
            {
                double logTheta = Math.Log(solved.Theta.Value);
                double carriedLogVar = Math.Clamp(solved.LogThetaVar * 6.0 + 0.04, 0.06, 0.35);
                var carriedBetas = new Dictionary<string, (double Mean, double Var)>(StringComparer.Ordinal);

                // Retain previously learned relative multipliers for models absent in this cycle
                // (with gentle variance diffusion) instead of erasing them back to beta = 1.0.
                if (prior is not null)
                {
                    foreach (var (m, prevBv) in prior.LogBetaByModel)
                    {
                        if (solved.Betas.ContainsKey(m)) continue;
                        double sig = modelPriorSigma.GetValueOrDefault(m, UnifiedRateCardRegistry.ExactOfficialPriorLogSigma);
                        double cap = Math.Max(sig * sig, prevBv.Var);
                        carriedBetas[m] = (prevBv.Mean, Math.Min(prevBv.Var + 0.015, cap));
                    }
                }

                double gaugeWeightSum = 0.0, gaugeWeightedShift = 0.0;
                foreach (var (m, bv) in solved.Betas)
                {
                    double sig = modelPriorSigma.GetValueOrDefault(m, UnifiedRateCardRegistry.ExactOfficialPriorLogSigma);
                    carriedBetas[m] = (bv.LogMean, Math.Min(bv.LogVar * 3.0 + 0.02, sig * sig));
                    if (bv.OwnPoints > 0.0)
                    {
                        gaugeWeightSum += bv.OwnPoints;
                        gaugeWeightedShift += bv.OwnPoints * bv.LogMean;
                    }
                }

                // Canonical gauge re-centering: shift logTheta by the cycle's spend-weighted mean
                // logBeta and subtract the SAME common shift from every carried model (clamped to
                // the intersection of valid bounds across theta and all carried betas so no model
                // ever saturates individually and theta*beta_m stays strictly invariant).
                double gaugeShift = gaugeWeightSum > 0.0 ? gaugeWeightedShift / gaugeWeightSum : 0.0;
                if (Math.Abs(gaugeShift) > 1e-6)
                {
                    double minShift = -12.0 - logTheta;
                    double maxShift = 5.0 - logTheta;
                    foreach (var bv in carriedBetas.Values)
                    {
                        minShift = Math.Max(minShift, bv.Mean - 3.5);
                        maxShift = Math.Min(maxShift, bv.Mean + 3.5);
                    }
                    if (minShift <= maxShift)
                    {
                        gaugeShift = Math.Clamp(gaugeShift, minShift, maxShift);
                        if (Math.Abs(gaugeShift) > 1e-6)
                        {
                            logTheta += gaugeShift;
                            foreach (var key in carriedBetas.Keys.ToArray())
                            {
                                var bv = carriedBetas[key];
                                carriedBetas[key] = (bv.Mean - gaugeShift, bv.Var);
                            }
                        }
                    }
                }

                prior = new RegimePriorState(cyc.PlanId, logTheta, carriedLogVar, carriedBetas,
                    EmpiricalBoundaryVar: solved.EmpiricalBoundaryVar);
            }
        }

        // Layers 3 & 4: Solve active cycle with BOCPD + MA(1) GLS Hierarchical MAP (+ EM recheck).
        var currentSteps = CycleNormalizer.ExtractSteps(currentCycle, ownAccountCalls, out var unfinished);
        var currentSolved = SolveCycle(currentSteps, prior, modelPriorSigma, checkEndpoint: true, unfinished);

        if (currentSolved.Theta is not > 0.0)
        {
            // Genuine T4_OfficialOnly: zero historical calibration and zero current usable transitions.
            return new UnifiedPoolForecast(
                provider,
                currentCycle.AccountId,
                currentCycle.PlanId,
                input.PoolKey,
                input.PoolLabel,
                input.WindowMinutes,
                remPct,
                latestReading.ResetAt ?? currentCycle.ResetAt,
                ForecastConfidenceTier.T4_OfficialOnly,
                null,
                new ForecastRegimeState(
                    currentSolved.ChangePointDetected,
                    currentSolved.ActivePoints,
                    currentSolved.ActiveSteps,
                    currentSolved.ExternalGlitchCount,
                    prior is not null,
                    currentSolved.PriorRejected),
                [],
                UnavailableReason: "insufficient_initial_evidence");
        }

        double thetaOpt = currentSolved.Theta.Value;
        double poolRoundUsd = Math.Clamp(100.0 / thetaOpt, 0.01, 1e9);
        double poolSd = Math.Sqrt(Math.Max(1e-6, currentSolved.LogThetaVar));
        var mixture = currentSolved.Mixture;
        var (poolMedian, poolLow, poolHigh) = mixture?.Estimate()
            ?? (poolRoundUsd, poolRoundUsd * Math.Exp(-Z90 * poolSd), poolRoundUsd * Math.Exp(Z90 * poolSd));
        var poolInterval = new ForecastInterval(SafeUsd(poolMedian), SafeUsd(poolLow), SafeUsd(poolHigh));

        // Layer 5: price of a million tokens per model + the platform's mix for models without calls,
        // computed strictly on the active account's own isolated calls.
        var workload = AdaptiveWorkloadMeter.Compute(ownAccountCalls);

        // Emit forecasts for all highlighted target models + every observed model (never dropping minor/new models).
        var allModels = (input.HighlightModelIds ?? [])
            .Select(m => UnifiedRateCardRegistry.NormalizeModel(provider, m))
            .Concat(ownAccountCalls.Select(x => x.NormalizedModel))
            .Where(m => !string.IsNullOrWhiteSpace(m) && m != "(unknown)")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var models = new List<UnifiedModelForecast>(allModels.Length);
        var bestTier = ForecastConfidenceTier.T4_OfficialOnly;

        foreach (var m in allModels)
        {
            var pTier = modelPriceTier.TryGetValue(m, out var pt)
                ? pt
                : _rateCards.UnitQuoteForMix(provider, m, asOf, 0.2, 0.7, 0.0, 0.0, 0.1, currentCycle.PlanId).Tier;
            double priorSig = modelPriorSigma.TryGetValue(m, out var ps)
                ? ps
                : pTier switch
                {
                    ForecastPriceTier.ExactOfficial => UnifiedRateCardRegistry.ExactOfficialPriorLogSigma,
                    ForecastPriceTier.FamilyPrior => UnifiedRateCardRegistry.FamilyPriorLogSigma,
                    _ => UnifiedRateCardRegistry.UnlistedPriorLogSigma
                };

            double logBeta;
            double logRateVar;
            double ownEffectivePoints;
            bool hasOrtho;
            // Always resolve prior carried beta independently so any mixture branch missing model m
            // (e.g. a last-step fresh-regime branch containing only model B) inherits m's carried
            // historical multiplier rather than reverting to beta = 1.0.
            (double Mean, double Var) carriedBm = default;
            bool hasCarried = prior is not null && prior.LogBetaByModel.TryGetValue(m, out carriedBm);
            double carriedMean = hasCarried ? carriedBm.Mean : 0.0;
            double? carriedVar = hasCarried ? carriedBm.Var : null;

            if (currentSolved.Betas.TryGetValue(m, out var bm))
            {
                logBeta = bm.LogMean;
                logRateVar = bm.CombinedLogRateVar;
                ownEffectivePoints = bm.OwnPoints;
                hasOrtho = bm.HasOrthogonalEvidence;
            }
            else if (hasCarried)
            {
                logBeta = carriedMean;
                logRateVar = currentSolved.LogThetaVar + carriedVar!.Value;
                ownEffectivePoints = 0.0;
                hasOrtho = false;
            }
            else
            {
                logBeta = 0.0;
                logRateVar = currentSolved.LogThetaVar + priorSig * priorSig;
                ownEffectivePoints = 0.0;
                hasOrtho = false;
            }

            double beta = Math.Exp(logBeta);
            double modelBurnRate = thetaOpt * beta;
            double roundUsd = Math.Clamp(100.0 / modelBurnRate, 0.01, 1e9);
            double sd = Math.Sqrt(Math.Max(1e-6, logRateVar));
            double rLo = roundUsd * Math.Exp(-Z90 * sd);
            double rHi = roundUsd * Math.Exp(+Z90 * sd);
            if (mixture is not null)
            {
                (roundUsd, rLo, rHi) = mixture.Estimate(m, priorSig, carriedMean, carriedVar);
                beta = poolMedian / roundUsd;
            }
            double leftUsd = roundUsd * remPct / 100.0;

            decimal usdPerM;
            if (workload.UsdPerMillionByModel.TryGetValue(m, out var liveRate) && liveRate > 0m)
            {
                usdPerM = liveRate;
            }
            else
            {
                var fb = workload.PlatformFallback;
                var unitQuote = _rateCards.UnitQuoteForMix(
                    provider, m, asOf,
                    fb.Fresh, fb.Cached, fb.CacheWrite5m, fb.CacheWrite1h, fb.Output,
                    currentCycle.PlanId);
                usdPerM = unitQuote.ApiUsd > 0m ? unitQuote.ApiUsd : 2.5m;
            }

            long roundTok = SafeTokens(roundUsd / (double)usdPerM * 1_000_000.0);
            long leftTok = SafeTokens(leftUsd / (double)usdPerM * 1_000_000.0);
            double relHalf = (rHi - rLo) / (2.0 * roundUsd);

            ForecastConfidenceTier conf;
            string note;
            if (mixture is not null)
            {
                conf = ForecastConfidenceTier.T3_Adapting;
                note = PendingChangeNote;
            }
            else if ((currentSolved.ChangePointDetected || currentSolved.PriorRejected) && currentSolved.ActiveSteps < 4)
            {
                conf = ForecastConfidenceTier.T3_Adapting;
                note = RegimeChangeNote;
            }
            else if (pTier != ForecastPriceTier.ExactOfficial)
            {
                conf = currentSolved.ActiveSteps > 1 && ownEffectivePoints >= 3.0
                    ? ForecastConfidenceTier.T2_PoolExtrapolated
                    : ForecastConfidenceTier.T3_Adapting;
                note = pTier == ForecastPriceTier.FamilyPrior
                    ? "新模型按同族价卡先验自校准"
                    : "未知模型按通用先验在线学习";
            }
            else if (currentSolved.ActiveSteps < 2 || currentSolved.ActivePoints < 2.0)
            {
                conf = ForecastConfidenceTier.T3_Adapting;
                note = prior is not null ? "新轮初期，融合上轮弱先验" : "新轮首段实测";
            }
            else if (currentSolved.ActivePoints >= 5.0 && ownEffectivePoints >= 1.5 && hasOrtho && relHalf <= 0.25)
            {
                conf = ForecastConfidenceTier.T1_Calibrated;
                note = Math.Abs(beta - 1.0) > 0.12
                    ? $"实测校准（相对价卡约 {beta:F2}×）"
                    : "本轮实测校准";
            }
            else
            {
                conf = ForecastConfidenceTier.T2_PoolExtrapolated;
                note = carriedVar.HasValue && Math.Abs(beta - 1.0) > 0.12
                    ? $"共享池容量 × 历史实测倍率（约 {beta:F2}×）"
                    : "共享池容量 × API 价卡外推";
            }

            if (conf < bestTier) bestTier = conf;

            models.Add(new UnifiedModelForecast(
                m,
                conf,
                pTier,
                Math.Round(beta, 4),
                new ForecastInterval(
                    SafeUsd(roundUsd),
                    SafeUsd(rLo),
                    SafeUsd(rHi)),
                SafeUsd(leftUsd),
                Math.Round(usdPerM, 4),
                roundTok,
                leftTok,
                Math.Round(relHalf, 4),
                note));
        }

        if (models.Count == 0)
        {
            bestTier = mixture is null && currentSolved.ActiveSteps > 1 && currentSolved.ActivePoints >= 5.0
                ? ForecastConfidenceTier.T1_Calibrated
                : ForecastConfidenceTier.T3_Adapting;
        }

        return new UnifiedPoolForecast(
            provider,
            currentCycle.AccountId,
            currentCycle.PlanId,
            input.PoolKey,
            input.PoolLabel,
            input.WindowMinutes,
            remPct,
            latestReading.ResetAt ?? currentCycle.ResetAt,
            bestTier,
            poolInterval,
            new ForecastRegimeState(
                currentSolved.ChangePointDetected || currentSolved.PriorRejected,
                Math.Round(currentSolved.ActivePoints, 3),
                currentSolved.ActiveSteps,
                currentSolved.ExternalGlitchCount,
                prior is not null && !currentSolved.PriorRejected && !currentSolved.ChangePointDetected,
                currentSolved.PriorRejected) { PendingChange = mixture is not null },
            models);
    }

    private static T[] FilterAndOrder<T>(IReadOnlyList<T> source, Func<T, bool> include, Comparison<T> compare)
    {
        int n = source.Count;
        Span<int> order = n <= 256 ? stackalloc int[n] : new int[n];
        int count = 0;
        bool sorted = true;
        for (int i = 0; i < n; i++)
        {
            var item = source[i];
            if (!include(item)) continue;
            if (sorted && count > 0 && compare(source[order[count - 1]], item) > 0)
                sorted = false;
            order[count++] = i;
        }
        if (!sorted)
        {
            // Sort indices, not the large records. The last tie-break preserves LINQ stability.
            order[..count].Sort((a, b) =>
            {
                int comparison = compare(source[a], source[b]);
                return comparison != 0 ? comparison : a.CompareTo(b);
            });
        }
        var result = new T[count];
        for (int i = 0; i < count; i++) result[i] = source[order[i]];
        return result;
    }

    private static int CompareReadings(UnifiedReading a, UnifiedReading b)
    {
        int c = a.At.CompareTo(b.At);
        if (c != 0) return c;
        c = a.HasConflict.CompareTo(b.HasConflict);
        if (c != 0) return c;
        c = NormalizeStep(a.Step).CompareTo(NormalizeStep(b.Step));
        if (c != 0) return c;
        c = HasValidStep(b.Step).CompareTo(HasValidStep(a.Step));
        if (c != 0) return c;
        c = FiniteKey(a.Step).CompareTo(FiniteKey(b.Step));
        if (c != 0) return c;
        c = FiniteKey(a.UsedPercent).CompareTo(FiniteKey(b.UsedPercent));
        if (c != 0) return c;
        c = string.CompareOrdinal(a.AccountId ?? string.Empty, b.AccountId ?? string.Empty);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.PlanId ?? string.Empty, b.PlanId ?? string.Empty);
        if (c != 0) return c;
        bool validA = HasValidResetAt(a.ResetAt), validB = HasValidResetAt(b.ResetAt);
        c = validB.CompareTo(validA);
        if (c != 0) return c;
        if (validA)
        {
            c = a.ResetAt!.Value.UtcTicks.CompareTo(b.ResetAt!.Value.UtcTicks);
            if (c != 0) return c;
        }
        c = string.CompareOrdinal((a.Rounding ?? string.Empty).Trim().ToLowerInvariant(),
            (b.Rounding ?? string.Empty).Trim().ToLowerInvariant());
        if (c != 0) return c;
        c = (a.AvailableAt ?? a.At).UtcTicks.CompareTo((b.AvailableAt ?? b.At).UtcTicks);
        if (c != 0) return c;
        c = b.IsGapBefore.CompareTo(a.IsGapBefore);
        return c != 0 ? c : a.At.Offset.CompareTo(b.At.Offset);

        static double FiniteKey(double x) => double.IsFinite(x) ? x : double.MaxValue;
    }

    private static int CompareCalls(UnifiedCall a, UnifiedCall b)
    {
        int c = a.At.CompareTo(b.At);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.ModelId ?? string.Empty, b.ModelId ?? string.Empty);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Tier ?? string.Empty, b.Tier ?? string.Empty);
        if (c != 0) return c;
        c = a.FreshInput.CompareTo(b.FreshInput);
        if (c != 0) return c;
        c = a.CachedInput.CompareTo(b.CachedInput);
        if (c != 0) return c;
        c = a.CacheWrite5m.CompareTo(b.CacheWrite5m);
        if (c != 0) return c;
        c = a.CacheWrite1h.CompareTo(b.CacheWrite1h);
        if (c != 0) return c;
        c = a.OutputTokens.CompareTo(b.OutputTokens);
        if (c != 0) return c;
        c = a.WebSearchRequests.CompareTo(b.WebSearchRequests);
        return c != 0 ? c : (a.SideChargeUsd ?? -1m).CompareTo(b.SideChargeUsd ?? -1m);
    }

    private readonly record struct AccountBoundary(DateTimeOffset At, string AccountId);

    private static void RecordAccountBoundary(List<AccountBoundary> boundaries, DateTimeOffset at, string accountId)
    {
        if (boundaries.Count == 0
            || !string.Equals(boundaries[^1].AccountId, accountId, StringComparison.Ordinal))
        {
            boundaries.Add(new AccountBoundary(at.ToUniversalTime(), accountId));
        }
    }

    private static (UnifiedReading[] Readings, AccountBoundary[] AccountBoundaries) NormalizeCausalReadings(
        UnifiedReading[] causalReadings)
    {
        // FilterAndOrder owns this buffer. Each instant produces at most one row,
        // and we finish reading the group before writing into its prefix.
        int kept = 0;
        var boundaries = new List<AccountBoundary>();
        bool carryGap = false;
        int i = 0;
        while (i < causalReadings.Length)
        {
            var instant = causalReadings[i].At;
            int j = i + 1;
            while (j < causalReadings.Length && causalReadings[j].At == instant) j++;

            bool instantGap = carryGap;
            string? unanimousAccount = null;
            bool accountUniform = true;
            bool hasAccountEvidence = false;

            string? firstValidAccount = null;
            string? firstValidPlan = null;
            bool accountOrPlanConflict = false;
            double minEffectiveStep = double.PositiveInfinity;
            DateTimeOffset? minValidReset = null;
            DateTimeOffset? maxValidReset = null;
            int validCount = 0;

            for (int k = i; k < j; k++)
            {
                var r = causalReadings[k];
                instantGap |= r.IsGapBefore;

                string rowAccount = r.AccountId ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rowAccount))
                {
                    accountUniform = false;
                }
                else if (unanimousAccount is null)
                {
                    unanimousAccount = rowAccount;
                }
                else if (!string.Equals(unanimousAccount, rowAccount, StringComparison.Ordinal))
                {
                    accountUniform = false;
                }

                bool validPercent = double.IsFinite(r.UsedPercent) && r.UsedPercent >= 0.0;
                if (r.HasConflict || validPercent)
                {
                    hasAccountEvidence = true;
                }

                if (r.HasConflict || !validPercent)
                    continue;

                validCount++;
                string plan = r.PlanId ?? string.Empty;
                if (firstValidAccount is null)
                {
                    firstValidAccount = rowAccount;
                    firstValidPlan = plan;
                }
                else if (!string.Equals(firstValidAccount, rowAccount, StringComparison.Ordinal)
                    || !string.Equals(firstValidPlan, plan, StringComparison.Ordinal))
                {
                    accountOrPlanConflict = true;
                }

                double effStep = NormalizeStep(r.Step);
                if (effStep < minEffectiveStep)
                    minEffectiveStep = effStep;

                if (HasValidResetAt(r.ResetAt))
                {
                    var utcReset = r.ResetAt!.Value.ToUniversalTime();
                    if (minValidReset is null || utcReset < minValidReset.Value)
                        minValidReset = utcReset;
                    if (maxValidReset is null || utcReset > maxValidReset.Value)
                        maxValidReset = utcReset;
                }
            }

            bool resetConflict = minValidReset.HasValue && maxValidReset.HasValue
                && (maxValidReset.Value - minValidReset.Value) > CycleNormalizer.ResetTolerance;
            bool instantConflict = accountOrPlanConflict || resetConflict;
            UnifiedReading? chosen = null;

            if (validCount > 0 && !instantConflict)
            {
                double minFinestUsed = double.PositiveInfinity;
                double maxFinestUsed = double.NegativeInfinity;
                for (int k = i; k < j; k++)
                {
                    var r = causalReadings[k];
                    if (r.HasConflict || !double.IsFinite(r.UsedPercent) || r.UsedPercent < 0.0)
                        continue;

                    double effStep = NormalizeStep(r.Step);
                    if (Math.Abs(effStep - minEffectiveStep) > 1e-9)
                        continue;

                    var clamped = r.UsedPercent > 100.0 ? r with { UsedPercent = 100.0 } : r;
                    if (clamped.UsedPercent < minFinestUsed) minFinestUsed = clamped.UsedPercent;
                    if (clamped.UsedPercent > maxFinestUsed) maxFinestUsed = clamped.UsedPercent;

                    if (chosen is null)
                    {
                        chosen = clamped;
                    }
                }

                if (chosen is not null && (maxFinestUsed - minFinestUsed) > 1e-6)
                {
                    instantConflict = true;
                }
            }

            if (chosen is { } winner && !instantConflict)
            {
                if (minValidReset.HasValue)
                {
                    winner = winner with { ResetAt = minValidReset.Value };
                }
                else if (winner.ResetAt.HasValue && !HasValidResetAt(winner.ResetAt))
                {
                    winner = winner with { ResetAt = null };
                }
                causalReadings[kept++] = instantGap && !winner.IsGapBefore ? winner with { IsGapBefore = true } : winner;
                RecordAccountBoundary(boundaries, instant, winner.AccountId ?? string.Empty);
                carryGap = false;
            }
            else
            {
                if (accountUniform && hasAccountEvidence && unanimousAccount is not null)
                {
                    RecordAccountBoundary(boundaries, instant, unanimousAccount);
                }
                // Only propagate an actual IsGapBefore flag from discarded readings.
                // A conflicting meter reading at one instant means the poll at that instant is
                // unknown, NOT that local calls were lost across the surrounding span.
                carryGap = instantGap;
            }

            i = j;
        }

        if (kept != causalReadings.Length) Array.Resize(ref causalReadings, kept);
        return (causalReadings, boundaries.ToArray());
    }

    private readonly record struct CycleSolveResult(
        double? Theta,
        double LogThetaVar,
        Dictionary<string, ModelBetaPosterior> Betas,
        bool ChangePointDetected,
        bool PriorRejected,
        double ActivePoints,
        int ActiveSteps,
        int ExternalGlitchCount,
        RegimeCapacityMixture? Mixture = null,
        double EmpiricalBoundaryVar = 0.0);

    // Compare the selected sequence itself. This also covers ignored pre-start glitches,
    // leading exclusions and SelectActiveSteps' last-step fallback.
    private readonly record struct FitInput(IReadOnlyList<NormalizedStep> Steps, RegimePriorState? Prior)
    {
        public bool Equals(FitInput other)
        {
            if (!ReferenceEquals(Prior, other.Prior) || Steps.Count != other.Steps.Count) return false;
            for (int i = 0; i < Steps.Count; i++)
                if (!ReferenceEquals(Steps[i], other.Steps[i])) return false;
            return true;
        }

        public override int GetHashCode() => HashCode.Combine(Steps.Count, Prior is not null);
    }

    private static CycleSolveResult SolveCycle(
        IReadOnlyList<NormalizedStep> steps,
        RegimePriorState? prior,
        IReadOnlyDictionary<string, double> modelPriorSigma,
        bool checkEndpoint = false,
        NormalizedStep? unfinished = null)
    {
        if (steps.Count == 0)
        {
            if (prior is not null)
            {
                var carryBetas = new Dictionary<string, ModelBetaPosterior>(StringComparer.Ordinal);
                foreach (var (m, bv) in prior.LogBetaByModel)
                    carryBetas[m] = new ModelBetaPosterior(bv.Mean, bv.Var, prior.LogThetaVar + bv.Var, 0.0, false);
                return new CycleSolveResult(Math.Exp(prior.LogThetaMean), prior.LogThetaVar, carryBetas, false, false, 0.0, 0, 0);
            }
            return new CycleSolveResult(null, 1.0, new Dictionary<string, ModelBetaPosterior>(StringComparer.Ordinal), false, false, 0.0, 0, 0);
        }

        // CheckEndpoint can remove or replace either of the last two steps. A rebound
        // looks ahead by two more, so all beta=1 passes agree strictly before n - 4.
        var shared = checkEndpoint && steps.Count > 4 ? new BocpdRegimeTracker(steps.Count - 4) : null;
        RegimeDetectionResult? baseline = null;
        if (checkEndpoint && (steps.Count > 1 || prior is not null))
            (steps, baseline) = CheckEndpoint(steps, unfinished, prior, modelPriorSigma, shared);

        var (regime, activeSteps, gls) = FitRegime(steps, prior, modelPriorSigma, shared, retainAlternatives: baseline is not null);
        RegimeCapacityMixture? mixture = null;
        if (baseline is not null && regime.Alternatives is { } alternatives
            && regime.ActiveStartIndex <= baseline.ActiveStartIndex
            && (!regime.PriorRejected || baseline.PriorRejected))
        {
            // A change selected earlier in this cycle does not confirm a new surprise.
            var betaOnlyPrior = prior is { LogBetaByModel.Count: > 0 } ? prior with { ThetaUninformative = true } : null;
            var winner = new FitInput(activeSteps, regime.ChangePointDetected || regime.PriorRejected ? betaOnlyPrior : prior);
            var weights = new Dictionary<FitInput, double>(alternatives.Count);
            foreach (var branch in alternatives)
            {
                var selected = SelectActiveSteps(steps, Math.Max(0, branch.StartIndex), branch.ExternalGlitchIndices);
                var key = new FitInput(selected, branch.StartIndex == 0 ? prior : betaOnlyPrior);
                weights[key] = weights.GetValueOrDefault(key) + branch.Weight;
            }

            mixture = new RegimeCapacityMixture(weights.Count);
            foreach (var (key, weight) in weights)
            {
                var fit = winner.Equals(key) ? gls : HierarchicalGlsPoolSolver.Solve(
                    key.Steps, key.Prior, modelPriorSigma, empiricalBoundaryVar: regime.EmpiricalBoundaryVar);
                mixture.Add(weight, fit);
            }
        }

        return new CycleSolveResult(gls.Theta, gls.LogThetaVar, gls.Betas,
            regime.ChangePointDetected, regime.PriorRejected, activeSteps.Sum(s => s.DeltaPoints),
            activeSteps.Count, regime.ExternalGlitchIndices.Count, mixture, regime.EmpiricalBoundaryVar);
    }

    private static (IReadOnlyList<NormalizedStep> Steps, RegimeDetectionResult? Baseline) CheckEndpoint(
        IReadOnlyList<NormalizedStep> steps, NormalizedStep? unfinished, RegimePriorState? prior,
        IReadOnlyDictionary<string, double> modelPriorSigma, BocpdRegimeTracker? shared)
    {
        // Neither the rebound classifier nor the EM multipliers may use the observation
        // being checked. Fit the prefix independently of the full-cycle confirmation pass.
        var last = steps[^1];
        var history = steps.Take(steps.Count - 1).ToArray();
        var prefix = FitRegime(history, prior, modelPriorSigma, shared, enablePrediction: true);
        if (prefix.Gls.Predict is not { } predict || predict(last).Contains(last.DeltaPoints))
            return (steps, null);
        if (unfinished is not null && TryRebound(last, unfinished, predict, out var combined))
            return ([.. history, combined], null);

        // The endpoint can itself be the payback (either +then- reservation spike or -then+
        // delayed debit), or the first normal span after an external excess. Try symmetric
        // boundary-cancelling rebound BEFORE the positive-excess-only early return.
        if (history.Length == 0 || (history.Length == 1 && prior is null) || !Adjacent(history[^1], last))
            return (steps, prefix.Regime);
        var earlier = history[..^1];
        var before = FitRegime(earlier, prior, modelPriorSigma, shared, enablePrediction: true);
        if (before.Gls.Predict is not { } previous)
            return (steps, prefix.Regime);
        var preceding = previous(history[^1]);
        if (preceding.Contains(history[^1].DeltaPoints))
            return (steps, prefix.Regime);
        if (TryRebound(history[^1], last, previous, out combined))
            return ([.. earlier, combined], null);
        if (history[^1].DeltaPoints <= preceding.Mean)
            return (steps, prefix.Regime);
        if (previous(last).Contains(last.DeltaPoints))
            return (steps, null);
        return (steps, prefix.Regime);
    }

    private static bool Adjacent(NormalizedStep a, NormalizedStep b) =>
        a.RunId == b.RunId && a.ToAt == b.FromAt;

    private static bool TryRebound(NormalizedStep a, NormalizedStep b,
        Func<NormalizedStep, StepPrediction> predict, out NormalizedStep combined)
    {
        combined = a;
        // Symmetric boundary-timing cancellation: both +then- (reservation spike payback)
        // and -then+ (async delayed debit catch-up) cancel their shared boundary perturbation.
        var predA = predict(a).Mean;
        var predB = predict(b).Mean;
        bool oppositeSign = (a.DeltaPoints > predA && b.DeltaPoints < predB)
            || (a.DeltaPoints < predA && b.DeltaPoints > predB);
        if (!Adjacent(a, b) || !oppositeSign)
            return false;

        // Difference the two outer readings: the unknown perturbation of their shared
        // boundary cancels exactly. No cancellation across missing readings or calls.
        var spend = new Dictionary<string, double>(a.ModelUsd, StringComparer.Ordinal);
        foreach (var (model, usd) in b.ModelUsd)
            spend[model] = spend.GetValueOrDefault(model) + usd;
        combined = new NormalizedStep
        {
            RunId = a.RunId, FromAt = a.FromAt, ToAt = b.ToAt, FromUsed = a.FromUsed, ToUsed = b.ToUsed,
            StepPrev = a.StepPrev, StepCurr = b.StepCurr, FromExactZero = a.FromExactZero,
            HalfStepAdjusted = a.HalfStepAdjusted, DeltaPoints = a.DeltaPoints + b.DeltaPoints,
            RawDeltaPoints = a.RawDeltaPoints + b.RawDeltaPoints, TotalUsd = a.TotalUsd + b.TotalUsd,
            ModelUsd = spend
        };
        return combined.DeltaPoints > 0.0 && predict(combined).Contains(combined.DeltaPoints);
    }

    private static (RegimeDetectionResult Regime, IReadOnlyList<NormalizedStep> ActiveSteps, HierarchicalGlsResult Gls) FitRegime(
        IReadOnlyList<NormalizedStep> steps,
        RegimePriorState? prior,
        IReadOnlyDictionary<string, double> modelPriorSigma,
        BocpdRegimeTracker? shared,
        bool enablePrediction = false,
        bool retainAlternatives = false)
    {
        // Pass 1: BOCPD on carried relative model weights (or beta = 1 when none learned yet)
        // so switching between two known models with different quota weights (e.g. Astra vs Sol)
        // never triggers a false capacity changepoint or erases learned model multipliers.
        Dictionary<string, double>? priorBetaLin = null;
        if (prior is { LogBetaByModel.Count: > 0 })
        {
            bool anyNonUnit = false;
            foreach (var bv in prior.LogBetaByModel.Values)
            {
                if (Math.Abs(bv.Mean) > 0.12) { anyNonUnit = true; break; }
            }
            if (anyNonUnit)
                priorBetaLin = prior.LogBetaByModel.ToDictionary(kv => kv.Key, kv => Math.Exp(kv.Value.Mean), StringComparer.Ordinal);
        }
        var regime = BocpdRegimeTracker.DetectActiveRegime(
            steps, prior, betaOverride: priorBetaLin, retainAlternatives, priorBetaLin is null ? shared : null);
        var activeSteps = SelectActiveSteps(steps, regime.ActiveStartIndex, regime.ExternalGlitchIndices);

        // Pass 2: O(n) tridiagonal MA(1) GLS Hierarchical MAP on active steps.
        // When a global capacity change is detected, drop the old pool theta prior while keeping
        // previously learned relative model multipliers (beta_m) intact.
        var betaOnlyPrior = prior is { LogBetaByModel.Count: > 0 } ? prior with { ThetaUninformative = true } : null;
        var usedPrior = (regime.ChangePointDetected || regime.PriorRejected) ? betaOnlyPrior : prior;
        var gls = HierarchicalGlsPoolSolver.Solve(activeSteps, usedPrior, modelPriorSigma, enablePrediction, regime.EmpiricalBoundaryVar);

        // Pass 3 (EM single-pass anti-false-changepoint check):
        // Case B first: if BOCPD triggered a mid-cycle changepoint across a major model-composition
        // switch, test a full-cycle multi-model fit BEFORE Case A — EXCEPT when the same model
        // appears on both sides of the split with a genuine rate shift (e.g. real quota halving
        // immediately followed by a model switch), in which case full-cycle refitting would distort
        // relative betas to erase the real capacity change.
        // Case A fallback: Hierarchical MAP on activeSteps found a significant multiplier (|log beta_m| > 0.15).
        Dictionary<string, double>? emBetaLin = null;
        if (regime.ChangePointDetected && steps.Count >= 4
            && HasCrossChangepointModelMixShift(steps, regime.ActiveStartIndex)
            && !HasSameModelRateShiftAcrossSplit(steps, regime.ActiveStartIndex, regime.ExternalGlitchIndices, regime.EmpiricalBoundaryVar))
        {
            var fullNonGlitch = steps.Where((_, idx) => !regime.ExternalGlitchIndices.Contains(idx)).ToList();
            if (fullNonGlitch.Count >= 4)
            {
                var fullGls = HierarchicalGlsPoolSolver.Solve(fullNonGlitch, prior, modelPriorSigma, empiricalBoundaryVar: regime.EmpiricalBoundaryVar);
                if (fullGls.Betas.Count >= 2)
                {
                    double minLog = fullGls.Betas.Values.Min(b => b.LogMean);
                    double maxLog = fullGls.Betas.Values.Max(b => b.LogMean);
                    if (maxLog - minLog > 0.15)
                        emBetaLin = fullGls.Betas.ToDictionary(kv => kv.Key, kv => Math.Exp(kv.Value.LogMean), StringComparer.Ordinal);
                }
            }
        }
        if (emBetaLin is null && gls.Betas.Values.Any(b => Math.Abs(b.LogMean) > 0.15) && steps.Count >= 4)
        {
            emBetaLin = gls.Betas.ToDictionary(kv => kv.Key, kv => Math.Exp(kv.Value.LogMean), StringComparer.Ordinal);
        }

        if (emBetaLin is not null)
        {
            // Merge carried betas for models absent from activeSteps so EM re-check stays consistent
            if (priorBetaLin is not null)
            {
                foreach (var (k, v) in priorBetaLin)
                    emBetaLin.TryAdd(k, v);
            }
            var refinedRegime = BocpdRegimeTracker.DetectActiveRegime(steps, prior, emBetaLin, retainAlternatives);
            double prevEffBVar = BocpdRegimeTracker.EffectiveBoundaryVariance(regime.EmpiricalBoundaryVar);
            double nextEffBVar = BocpdRegimeTracker.EffectiveBoundaryVariance(refinedRegime.EmpiricalBoundaryVar);
            if (refinedRegime.ActiveStartIndex != regime.ActiveStartIndex
                || refinedRegime.PriorRejected != regime.PriorRejected
                || !refinedRegime.ExternalGlitchIndices.SetEquals(regime.ExternalGlitchIndices)
                || Math.Abs(nextEffBVar - prevEffBVar) > 1e-6)
            {
                activeSteps = SelectActiveSteps(steps, refinedRegime.ActiveStartIndex, refinedRegime.ExternalGlitchIndices);
                usedPrior = (refinedRegime.ChangePointDetected || refinedRegime.PriorRejected) ? betaOnlyPrior : prior;
                gls = HierarchicalGlsPoolSolver.Solve(activeSteps, usedPrior, modelPriorSigma, enablePrediction, refinedRegime.EmpiricalBoundaryVar);
            }
            // Even with the same winning run, EM changes the alternative likelihoods.
            regime = refinedRegime;
        }

        return (regime, activeSteps, gls);
    }

    private static bool HasSameModelRateShiftAcrossSplit(
        IReadOnlyList<NormalizedStep> steps,
        int splitIndex,
        HashSet<int> excluded,
        double empiricalBoundaryVar)
    {
        if (splitIndex <= 0 || splitIndex >= steps.Count) return false;
        double empBVar = BocpdRegimeTracker.EffectiveBoundaryVariance(empiricalBoundaryVar);
        var preStats = new Dictionary<string, (double Pts, double Usd, double VarSum)>(StringComparer.Ordinal);
        var postStats = new Dictionary<string, (double Pts, double Usd, double BoundaryVarSum)>(StringComparer.Ordinal);
        for (int i = 0; i < steps.Count; i++)
        {
            if (excluded.Contains(i)) continue;
            var s = steps[i];
            if (s.TotalUsd <= 0.0 || s.DeltaPoints <= 0.0) continue;
            string? dom = null;
            double domUsd = 0.0;
            foreach (var (m, u) in s.ModelUsd)
            {
                if (u > domUsd) { domUsd = u; dom = m; }
            }
            if (dom is null || domUsd < 0.85 * s.TotalUsd) continue;
            double bVar = BocpdRegimeTracker.BoundaryVariance(s.StepPrev, s.FromExactZero, empBVar)
                + BocpdRegimeTracker.BoundaryVariance(s.StepCurr, false, empBVar)
                + (s.HalfStepAdjusted ? s.StepCurr * s.StepCurr / 8.0 : 0.0);
            if (i < splitIndex)
            {
                double stepVar = bVar + (0.03 * s.DeltaPoints) * (0.03 * s.DeltaPoints);
                var prev = preStats.GetValueOrDefault(dom);
                preStats[dom] = (prev.Pts + s.DeltaPoints, prev.Usd + s.TotalUsd, prev.VarSum + stepVar);
            }
            else
            {
                var prev = postStats.GetValueOrDefault(dom);
                postStats[dom] = (prev.Pts + s.DeltaPoints, prev.Usd + s.TotalUsd, prev.BoundaryVarSum + bVar);
            }
        }

        foreach (var (m, post) in postStats)
        {
            if (post.Pts < 0.25 || post.Usd <= 0.0) continue;
            if (!preStats.TryGetValue(m, out var pre) || pre.Pts < 0.5 || pre.Usd <= 0.0) continue;
            double preRate = pre.Pts / pre.Usd;
            double postRate = post.Pts / post.Usd;
            double ratio = postRate / Math.Max(1e-9, preRate);
            if (ratio < 1.35 && ratio > 1.0 / 1.35) continue;

            // Require the rate change to stand >= 3 sigma above meter quantization + async lag variance
            // rather than dropping resolved sub-point steps (e.g. 0.5 pts on a 0.1-step meter).
            double muPost = preRate * post.Usd;
            double relNoise = 0.03 * Math.Max(post.Pts, muPost);
            double postVarNull = post.BoundaryVarSum + relNoise * relNoise;
            double preRateVar = pre.VarSum / (pre.Usd * pre.Usd);
            double sd = Math.Sqrt(Math.Max(1e-12, postVarNull + post.Usd * post.Usd * preRateVar));
            if (Math.Abs(post.Pts - muPost) / sd >= 3.0)
                return true;
        }
        return false;
    }

    private static bool HasCrossChangepointModelMixShift(IReadOnlyList<NormalizedStep> steps, int splitIndex)
    {
        if (splitIndex <= 0 || splitIndex >= steps.Count) return false;
        var preTotals = new Dictionary<string, double>(StringComparer.Ordinal);
        var postTotals = new Dictionary<string, double>(StringComparer.Ordinal);
        double preSum = 0.0, postSum = 0.0;
        for (int i = 0; i < steps.Count; i++)
        {
            var target = i < splitIndex ? preTotals : postTotals;
            foreach (var (m, u) in steps[i].ModelUsd)
            {
                target[m] = target.GetValueOrDefault(m) + u;
                if (i < splitIndex) preSum += u;
                else postSum += u;
            }
        }
        if (preSum <= 0.0 || postSum <= 0.0) return false;
        var allModels = preTotals.Keys.Concat(postTotals.Keys).Distinct(StringComparer.Ordinal).ToArray();
        if (allModels.Length < 2) return false;
        double l1 = 0.0;
        foreach (var m in allModels)
            l1 += Math.Abs(preTotals.GetValueOrDefault(m) / preSum - postTotals.GetValueOrDefault(m) / postSum);
        return l1 > 0.30;
    }

    private static PricedUnifiedCall[] FilterCallsForAccount(
        IReadOnlyList<AccountBoundary> accountBoundaries,
        string accountId,
        PricedUnifiedCall[] pricedCalls)
    {
        var owned = new List<PricedUnifiedCall>(pricedCalls.Length);
        foreach (var pc in pricedCalls)
        {
            string? ownerAt = null;
            for (int i = accountBoundaries.Count - 1; i >= 0; i--)
            {
                if (accountBoundaries[i].At <= pc.Call.At)
                {
                    ownerAt = accountBoundaries[i].AccountId;
                    break;
                }
            }
            if (ownerAt is null && accountBoundaries.Count > 0)
                ownerAt = accountBoundaries[0].AccountId;
            if (ownerAt is null || string.Equals(ownerAt, accountId, StringComparison.Ordinal))
                owned.Add(pc);
        }
        return [.. owned];
    }

    private static bool IsClaudeProvider(string? callProvider, string normalizedPoolProvider)
    {
        var p = string.IsNullOrWhiteSpace(callProvider)
            ? normalizedPoolProvider
            : UnifiedRateCardRegistry.NormalizeProvider(callProvider);
        return string.Equals(p, "claude", StringComparison.Ordinal);
    }

    private static bool HasValidStep(double step) =>
        double.IsFinite(step) && step > 0.0 && step <= 25.0;

    private static double NormalizeStep(double step) =>
        HasValidStep(step) ? step : 1.0;

    private static bool HasValidResetAt(DateTimeOffset? resetAt) =>
        resetAt is { } dt && dt > DateTimeOffset.MinValue && dt < DateTimeOffset.MaxValue;

    private static decimal SafeUsd(double value)
    {
        if (!double.IsFinite(value) || value <= 0.0) return 0m;
        double clamped = Math.Clamp(value, 0.0, 1e12);
        return (decimal)Math.Round(clamped, 2);
    }

    private static IReadOnlyList<NormalizedStep> SelectActiveSteps(
        IReadOnlyList<NormalizedStep> steps, int start, HashSet<int> excluded)
    {
        if (start == 0 && excluded.Count == 0) return steps;
        var active = new List<NormalizedStep>(steps.Count - start);
        for (int i = start; i < steps.Count; i++)
        {
            if (!excluded.Contains(i))
                active.Add(steps[i]);
        }
        if (active.Count == 0 && steps.Count > 0)
            active.Add(steps[^1]);
        return active;
    }

    private static long SafeTokens(double value)
    {
        if (!double.IsFinite(value) || value <= 0.0) return 0L;
        if (value >= 9e15) return 9_000_000_000_000_000L;
        return (long)Math.Round(value, MidpointRounding.AwayFromZero);
    }
}
