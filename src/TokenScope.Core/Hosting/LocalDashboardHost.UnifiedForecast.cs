using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Forecast;
using TokenScope.Core.Forecast.Adapters;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private const string UnifiedForecastRoute = "/api/v1/quota/unified-forecast";
    private const string UnifiedForecastMetricName = "dashboard.query.unified_forecast";
    private const string ClaudeFableHighlightModel = "claude-fable-5-2";
    private static readonly int[] GoogleSupportedWindowSeconds =
    [
        GoogleQuotaAdapter.FiveHourWindowSeconds,
        GoogleQuotaAdapter.WeeklyWindowSeconds
    ];
    private static readonly TimeSpan UnifiedForecastInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UnifiedForecastIdleInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UnifiedForecastSaveInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GoogleCycleResetTolerance = TimeSpan.FromMinutes(15);

    private readonly UnifiedForecastEngine _unifiedForecastEngine = new();
    private readonly SemaphoreSlim _unifiedForecastTurn = new(1, 1);
    private readonly Dictionary<string, ForecastFeed> _unifiedFeeds =
        UnifiedForecastWireContract.CanonicalProviders.ToDictionary(p => p, _ => new ForecastFeed());
    private readonly object _unifiedOpenAiOwnerGate = new();
    private OpenAiVerifiedWindowSnapshot _unifiedOpenAiWindowOwners;
    private long _unifiedOpenAiOwnersEpoch = -1;
    private long _unifiedOpenAiOwnerReadSeq;
    private long _unifiedOpenAiOwnerReads;
    private UnifiedForecastRolloutPolicy? _unifiedForecastRolloutOverride;

    internal UnifiedForecastRolloutPolicy? UnifiedForecastRolloutOverride
    {
        get => Volatile.Read(ref _unifiedForecastRolloutOverride);
        set
        {
            Volatile.Write(ref _unifiedForecastRolloutOverride, value);
            if (BaseUri is not null) StartUnifiedForecastWorkers();
        }
    }

    internal bool UnifiedForecastManualRefresh { get; set; }
    internal Func<DateTimeOffset>? UnifiedForecastClock { get; set; }
    internal Func<string, CancellationToken, Task>? UnifiedForecastBeforeEvaluateHook { get; set; }
    internal Func<string, CancellationToken, Task>? UnifiedForecastAfterEvaluateHook { get; set; }
    internal Action<string, int>? UnifiedForecastPoolsEvaluatedHook { get; set; }

    private UnifiedForecastRolloutPolicy ResolveUnifiedForecastRolloutPolicy() =>
        UnifiedForecastRolloutOverride ?? UnifiedForecastRolloutPolicy.FromEnvironment();

    private DateTimeOffset UnifiedForecastUtcNow() =>
        (UnifiedForecastClock?.Invoke() ?? DateTimeOffset.UtcNow).ToUniversalTime();

    private void MapUnifiedForecastEndpoints(WebApplication app) =>
        app.MapGet(UnifiedForecastRoute, (Func<HttpContext, Task<IResult>>)HandleUnifiedForecastRequestAsync);

    private async Task<IResult> HandleUnifiedForecastRequestAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        if (!TryParseUnifiedForecastQuery(context.Request.Query, out var provider, out var slot))
            return UnifiedForecastErrorJson(UnifiedForecastWireError.InvalidQuery, StatusCodes.Status400BadRequest);
        if (!ResolveUnifiedForecastRolloutPolicy().IsEnabled(provider))
            return UnifiedForecastErrorJson(UnifiedForecastWireError.ForecastDisabled, StatusCodes.Status404NotFound);

        using var metric = _runtimeMetrics.Measure(UnifiedForecastMetricName);
        try
        {
            var response = await ReadUnifiedForecastAsync(provider, slot, context.RequestAborted);
            if (!ResolveUnifiedForecastRolloutPolicy().IsEnabled(provider))
                return UnifiedForecastErrorJson(UnifiedForecastWireError.ForecastDisabled, StatusCodes.Status404NotFound);
            return UnifiedForecastJson(response);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            metric.MarkCancelled();
            throw;
        }
        catch (Exception ex)
        {
            metric.MarkFailed();
            return UnifiedForecastErrorJson(UnifiedForecastWireError.FromException(ex), StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult UnifiedForecastJson(UnifiedForecastWireResponse response) =>
        Results.Json(
            response,
            UnifiedForecastWireJson.Options,
            contentType: "application/json; charset=utf-8",
            statusCode: StatusCodes.Status200OK);

    private static IResult UnifiedForecastErrorJson(UnifiedForecastWireError error, int statusCode) =>
        Results.Json(
            error,
            UnifiedForecastWireJson.Options,
            contentType: "application/json; charset=utf-8",
            statusCode: statusCode);

    internal static bool TryParseUnifiedForecastQuery(
        IQueryCollection query,
        out string provider,
        out string? slot)
    {
        provider = string.Empty;
        slot = null;

        string? rawProvider = null;
        string? rawSlot = null;

        foreach (var (name, values) in query)
        {
            if (values.Count != 1)
                return false;

            string? text = values[0];
            if (string.IsNullOrEmpty(text) || text.Length > 32)
                return false;

            if (!string.Equals(text, text.Trim(), StringComparison.Ordinal))
                return false;

            if (string.Equals(name, "provider", StringComparison.Ordinal))
            {
                if (rawProvider is not null)
                    return false;
                rawProvider = text;
            }
            else if (string.Equals(name, "slot", StringComparison.Ordinal))
            {
                if (rawSlot is not null)
                    return false;
                rawSlot = text;
            }
            else
            {
                return false;
            }
        }

        if (rawProvider is null)
            return false;

        var canonical = UnifiedForecastWireProjector.NormalizePublicProvider(rawProvider);
        if (canonical is null)
            return false;

        if (rawSlot is not null && !UnifiedForecastWireContract.IsValidSlotForProvider(rawSlot, canonical))
            return false;

        provider = canonical;
        slot = rawSlot;
        return true;
    }

    private bool IsClaudeNativeCollectorAvailable()
    {
        if (_claudeQuotaSignals is not { } collector)
            return false;

        var status = collector.GetStatus();
        if (status is not { State: "watching", LastPassAt: not null, LastError: null })
            return false;

        for (int i = 0; i < status.Logs.Count; i++)
        {
            if (!status.Logs[i].CaughtUp)
                return false;
        }

        return true;
    }

    private bool IsFenceUnchanged(SnapshotFence fence)
    {
        var current = _snapshotRevisions.Capture();
        return string.Equals(current.BootId, fence.BootId, StringComparison.Ordinal)
            && current.ScopeEpoch == fence.ScopeEpoch;
    }

    private static OpenAiVerifiedWindowSnapshot ExtractUnifiedOpenAiWindowOwners(
        QuotaAssessment assessment,
        DateTimeOffset observedAt,
        out bool hasIntraWindowConflict)
    {
        OpenAiWindowOwnerState? primary = null;
        OpenAiWindowOwnerState? secondary = null;
        hasIntraWindowConflict = false;

        for (int i = 0; i < assessment.Windows.Count; i++)
        {
            var w = assessment.Windows[i];
            if (w.Source is not (QuotaSources.CodexLocalJsonl or QuotaSources.CodexAppServerV2))
                continue;
            if (w.WindowName is not ("primary" or "secondary"))
                continue;

            var verifiedAccount = CodexVerifiedOwnerOf(w, observedAt);
            if (verifiedAccount is null)
                continue;

            string? normalizedPlan = OverviewHeroEstimates.NormalizeOpenAiPlan(w.PlanType);
            var state = new OpenAiWindowOwnerState(verifiedAccount, normalizedPlan);

            if (string.Equals(w.WindowName, "primary", StringComparison.Ordinal))
            {
                if (primary.HasValue && primary.Value != state)
                    hasIntraWindowConflict = true;
                primary = state;
            }
            else
            {
                if (secondary.HasValue && secondary.Value != state)
                    hasIntraWindowConflict = true;
                secondary = state;
            }
        }

        return new OpenAiVerifiedWindowSnapshot(primary, secondary);
    }

    private void RecordUnifiedOpenAiWindowOwners(
        long readSeq,
        OpenAiVerifiedWindowSnapshot observed,
        bool intraConflict)
    {
        lock (_unifiedOpenAiOwnerGate)
        {
            if (readSeq < _unifiedOpenAiOwnerReadSeq)
                return;

            var currentFence = _snapshotRevisions.Capture();
            bool codexScopeAlreadyAdvanced = _unifiedOpenAiOwnersEpoch >= 0
                && currentFence.ScopeEpoch > _unifiedOpenAiOwnersEpoch
                && (_snapshotRevisions.ScopeChangedSince(_unifiedOpenAiOwnersEpoch) & SnapshotSource.Codex) != 0;

            if (!observed.HasAny && !intraConflict && !codexScopeAlreadyAdvanced)
                return;

            _unifiedOpenAiOwnerReadSeq = readSeq;

            // The overview may be the only reader that saw this scope's account. Its one
            // known owner is evidence of a switch in either verified window, never proof
            // for attributing anonymous usage or for seeding the new per-window state.
            bool newBaseline = codexScopeAlreadyAdvanced || !_unifiedOpenAiWindowOwners.HasAny;
            var baseline = _unifiedOpenAiWindowOwners;
            if (newBaseline)
            {
                baseline = default;
                if (_currentQuotaOwner is { } prior
                    && (prior.ScopeEpoch == currentFence.ScopeEpoch
                        || (_snapshotRevisions.ScopeChangedSince(prior.ScopeEpoch) & SnapshotSource.Codex) == 0))
                {
                    var owner = new OpenAiWindowOwnerState(prior.Account, OverviewHeroEstimates.NormalizeOpenAiPlan(prior.Plan));
                    baseline = new(owner, null);
                }
            }
            if ((!newBaseline && intraConflict) || HasOpenAiWindowOwnershipChanged(baseline, observed))
            {
                _snapshotRevisions.Advance(SnapshotSource.None, scopeChanged: true, accountsOf: SnapshotSource.Codex);
                var advancedFence = _snapshotRevisions.Capture();
                _unifiedOpenAiWindowOwners = observed;
                _unifiedOpenAiOwnersEpoch = advancedFence.ScopeEpoch;
                return;
            }

            _unifiedOpenAiWindowOwners = newBaseline
                ? observed
                : MergeUnifiedOpenAiWindowOwners(_unifiedOpenAiWindowOwners, observed);
            _unifiedOpenAiOwnersEpoch = currentFence.ScopeEpoch;
        }
    }

    private static bool HasOpenAiWindowOwnershipChanged(
        OpenAiVerifiedWindowSnapshot baseline,
        OpenAiVerifiedWindowSnapshot observed)
    {
        if (baseline == observed)
            return false;

        if (baseline.Primary is { } bp && observed.Primary is { } op && bp != op)
            return true;

        if (baseline.Secondary is { } bs && observed.Secondary is { } os && bs != os)
            return true;

        if (baseline.Primary is { } bp2 && !baseline.Secondary.HasValue
            && observed.Secondary is { } os2 && bp2 != os2)
        {
            return true;
        }

        if (baseline.Secondary is { } bs2 && !baseline.Primary.HasValue
            && observed.Primary is { } op2 && bs2 != op2)
        {
            return true;
        }

        return false;
    }

    private static OpenAiVerifiedWindowSnapshot MergeUnifiedOpenAiWindowOwners(
        OpenAiVerifiedWindowSnapshot existing,
        OpenAiVerifiedWindowSnapshot observed) =>
        new(
            Primary: observed.Primary ?? existing.Primary,
            Secondary: observed.Secondary ?? existing.Secondary);

    private async Task<ForecastBatch> ReadOpenAiForecastBatchAsync(bool fit, CancellationToken token)
    {
        var batch = new ForecastBatch();
        var seq = Interlocked.Increment(ref _unifiedOpenAiOwnerReads);
        var assessment = await _repository.ReadOverviewQuotaAsync(UnifiedForecastUtcNow(), token);
        var asOf = UnifiedForecastUtcNow();
        var owners = ExtractUnifiedOpenAiWindowOwners(assessment, asOf, out var conflict);
        RecordUnifiedOpenAiWindowOwners(seq, owners, conflict);

        var codexWindows = assessment.Windows
            .Where(w => w.Source is QuotaSources.CodexLocalJsonl or QuotaSources.CodexAppServerV2
                && w.WindowName is "primary" or "secondary"
                && w.WindowMinutes is 300 or 10080
                && w.ObservedAt <= asOf)
            .ToArray();

        // Global verified owners are used ONLY to detect cross-window account conflicts,
        // NEVER to lend attribution to an anonymous window.
        var globalVerifiedOwners = codexWindows
            .Select(w => CodexVerifiedOwnerOf(w, asOf))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        bool hasGlobalOwnerConflict = globalVerifiedOwners.Length > 1;

        ForecastInput? forecastInput = null;
        IReadOnlyList<UnifiedPoolInput>? rawPools = null;

        var evalInputs = new List<UnifiedPoolInput>();
        var evalBindings = new List<BoundPoolMeta>();
        var officialOnlyPools = new List<UnifiedForecastWirePool>();
        var seenFigureIds = new HashSet<string>(StringComparer.Ordinal);

        var windowsByDuration = codexWindows
            .GroupBy(w => w.WindowMinutes!.Value)
            .OrderBy(g => g.Key);

        foreach (var group in windowsByDuration)
        {
            int minutes = group.Key;
            string figureId = UnifiedForecastWireProjector.BuildFigureId(
                UnifiedForecastWireContract.ProviderOpenAi,
                UnifiedForecastWireContract.SlotCurrent,
                minutes);

            if (!seenFigureIds.Add(figureId))
                continue;

            var groupItems = group.ToArray();
            var chosenWindow = SelectBestCodexWindow(groupItems);

            if (hasGlobalOwnerConflict
                || chosenWindow.HasConflict
                || HasCodexDurationGroupConflict(groupItems, asOf))
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderOpenAi,
                    UnifiedForecastWireContract.SlotCurrent,
                    minutes,
                    asOf,
                    observedAt: null,
                    resetsAt: null,
                    remainingPercent: null,
                    unavailableReason: UnifiedForecastWireContract.ReasonUnmatched,
                    figureId: figureId));
                continue;
            }

            // Verify attribution, freshness, active round, and reading strictly on THIS window.
            string? windowOwner = CodexVerifiedOwnerOf(chosenWindow, asOf);
            if (windowOwner is null
                || chosenWindow.ResetsAt is not { } officialReset
                || officialReset <= asOf
                || !double.IsFinite(chosenWindow.UsedPercent)
                || chosenWindow.UsedPercent is < 0.0 or > 100.0)
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderOpenAi,
                    UnifiedForecastWireContract.SlotCurrent,
                    minutes,
                    asOf,
                    observedAt: null,
                    resetsAt: null,
                    remainingPercent: null,
                    unavailableReason: UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    figureId: figureId));
                continue;
            }

            double officialRemaining = ClampRemainingFromUsed(chosenWindow.UsedPercent);
            string? normalizedPlan = OverviewHeroEstimates.NormalizeOpenAiPlan(chosenWindow.PlanType);

            batch.Bind(figureId, chosenWindow.ObservedAt, windowOwner, normalizedPlan, figureId);
            if (!fit)
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    "openai", "current", minutes, asOf, chosenWindow.ObservedAt, officialReset,
                    officialRemaining, UnifiedForecastWireContract.ReasonInsufficientInitialEvidence, figureId));
                continue;
            }

            forecastInput ??= await _repository.ReadQuotaForecastAsync(asOf, token, live: true);

            // Independently inspect raw causal observations at the official window's exact timestamp
            // BEFORE the unknown-plan branch so an equal-precision same-instant conflict (e.g.
            // integer JSONL 60% vs official 25%, even when plan is unknown) can NEVER leak 75%
            // or be masked by an earlier 25% fitting step.
            if (HasSameInstantOpenAiObservationConflict(
                forecastInput,
                windowOwner,
                normalizedPlan,
                minutes,
                chosenWindow.ObservedAt,
                officialReset,
                officialRemaining,
                asOf))
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderOpenAi,
                    UnifiedForecastWireContract.SlotCurrent,
                    minutes,
                    asOf,
                    observedAt: null,
                    resetsAt: null,
                    remainingPercent: null,
                    unavailableReason: UnifiedForecastWireContract.ReasonUnmatched,
                    figureId: figureId));
                continue;
            }

            // When the official window's plan is unknown (and has no same-instant conflict),
            // NEVER fall back to an arbitrary historical plan; preserve the official reading as T4.
            if (normalizedPlan is null)
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderOpenAi,
                    UnifiedForecastWireContract.SlotCurrent,
                    minutes,
                    asOf,
                    observedAt: chosenWindow.ObservedAt,
                    resetsAt: officialReset,
                    remainingPercent: officialRemaining,
                    unavailableReason: UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    figureId: figureId));
                continue;
            }

            rawPools ??= OpenAiQuotaAdapter.FromInput(forecastInput, asOf);

            var matchedPool = SelectMatchingOpenAiPool(rawPools, windowOwner, normalizedPlan, minutes, asOf);
            var latestReading = matchedPool is not null ? FindLatestValidCausalReading(matchedPool, asOf) : null;

            // Defense-in-depth: same-instant differing percentage in adapter steps must never pass.
            if (latestReading is { } sameInstantReading
                && sameInstantReading.At == chosenWindow.ObservedAt
                && Math.Abs(ClampRemainingFromUsed(sameInstantReading.UsedPercent) - officialRemaining) > 1e-6)
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderOpenAi,
                    UnifiedForecastWireContract.SlotCurrent,
                    minutes,
                    asOf,
                    observedAt: null,
                    resetsAt: null,
                    remainingPercent: null,
                    unavailableReason: UnifiedForecastWireContract.ReasonUnmatched,
                    figureId: figureId));
                continue;
            }

            bool poolMatchesCurrentRound = matchedPool is not null
                && latestReading is { } reading
                && reading.ResetAt is { } poolReset
                && poolReset > asOf
                && OverviewHeroEstimates.IsSameOpenAiReset(officialReset, poolReset)
                && ((reading.At == chosenWindow.ObservedAt
                        && Math.Abs(ClampRemainingFromUsed(reading.UsedPercent) - officialRemaining) <= 1e-6)
                    || (reading.At < chosenWindow.ObservedAt
                        && Math.Abs(ClampRemainingFromUsed(reading.UsedPercent) - officialRemaining) <= 1e-6)
                    || (reading.At > chosenWindow.ObservedAt
                        && reading.UsedPercent >= chosenWindow.UsedPercent - 1e-6));

            if (poolMatchesCurrentRound)
            {
                // Bind wire observedAt / resetsAt / remainingPercent strictly to the verified official
                // window (never to the solver's earlier step timestamp or inflated MaxReset) so
                // plateau readings match Overview/UI and cross-reset fences use the true reset time.
                evalInputs.Add(matchedPool!);
                evalBindings.Add(new BoundPoolMeta(
                    EvalIndex: evalInputs.Count - 1,
                    Slot: UnifiedForecastWireContract.SlotCurrent,
                    FigureId: figureId,
                    ScopedModelFamily: null,
                    ObservedAt: chosenWindow.ObservedAt,
                    VerifiedRemainingPercent: officialRemaining,
                    VerifiedResetsAt: officialReset,
                    HasVerifiedResetsAt: true));
            }
            else
            {
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderOpenAi,
                    UnifiedForecastWireContract.SlotCurrent,
                    minutes,
                    asOf,
                    observedAt: chosenWindow.ObservedAt,
                    resetsAt: officialReset,
                    remainingPercent: officialRemaining,
                    unavailableReason: UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    figureId: figureId));
            }
        }

        var wirePools = await EvaluateAndProjectPoolsAsync(
            UnifiedForecastWireContract.ProviderOpenAi,
            evalInputs,
            evalBindings,
            officialOnlyPools,
            asOf,
            token);

        batch.Pools = OrderWirePools(wirePools);
        return batch;
    }

    private static bool HasSameInstantOpenAiObservationConflict(
        ForecastInput forecastInput,
        string windowOwner,
        string? normalizedPlan,
        int minutes,
        DateTimeOffset observedAt,
        DateTimeOffset officialReset,
        double officialRemaining,
        DateTimeOffset asOf)
    {
        var readings = forecastInput.Readings;
        if (readings is null || readings.Count == 0)
            return false;

        for (int i = 0; i < readings.Count; i++)
        {
            var r = readings[i];
            if (!string.Equals(r.Limit, "codex", StringComparison.Ordinal))
                continue;
            if (r.Minutes != minutes)
                continue;
            if (!r.HasNativeAccountId || !string.Equals(r.Account, windowOwner, StringComparison.Ordinal))
                continue;
            if (r.At != observedAt)
                continue;
            if (r.At > asOf || QuotaEvidenceClock.Seen(r) > asOf)
                continue;
            if (r.Break || r.ClockAmbiguous || !double.IsFinite(r.Used) || r.Used < 0.0 || r.Reset <= r.At)
                continue;

            var obsPlan = OverviewHeroEstimates.NormalizeOpenAiPlan(r.Plan);
            if (normalizedPlan is not null
                && obsPlan is not null
                && !string.Equals(obsPlan, normalizedPlan, StringComparison.Ordinal))
            {
                return true;
            }

            if (!OverviewHeroEstimates.IsSameOpenAiReset(r.Reset, officialReset))
                return true;

            if (Math.Abs(ClampRemainingFromUsed(r.Used) - officialRemaining) > 1e-6)
                return true;
        }

        return false;
    }

    private static string? CodexVerifiedOwnerOf(QuotaWindowStatus window, DateTimeOffset asOf)
    {
        if (window.HasConflict
            || window.IsStale
            || window.IsLastGood
            || window.Waiting is not null
            || window.ObservedAt > asOf
            || window.FetchedAt > asOf
            || asOf - window.ObservedAt >= QuotaForecastV2Service.ReadingLifetime
            || asOf - window.FetchedAt >= QuotaForecastV2Service.ReadingLifetime
            || window.ResetsAt is not { } resetAt
            || resetAt <= asOf)
        {
            return null;
        }

        if (window.AccountKey is { Length: > 0 } direct && !string.Equals(direct, "local", StringComparison.Ordinal))
            return direct;

        if (window.VerifiedPeer is { Account: { Length: > 0 } peerAccount, At: var peerAt }
            && !string.Equals(peerAccount, "local", StringComparison.Ordinal)
            && peerAt <= window.ObservedAt
            && peerAt <= asOf
            && asOf - peerAt < QuotaForecastV2Service.ReadingLifetime)
        {
            return peerAccount;
        }

        return null;
    }

    private static bool HasCodexDurationGroupConflict(IReadOnlyList<QuotaWindowStatus> group, DateTimeOffset asOf)
    {
        if (group.Count <= 1)
            return false;

        string? seenOwner = null;
        string? seenPlan = null;
        DateTimeOffset? seenReset = null;
        double? seenUsed = null;

        for (int i = 0; i < group.Count; i++)
        {
            var w = group[i];
            if (w.HasConflict)
                return true;

            var owner = CodexVerifiedOwnerOf(w, asOf);
            if (owner is not null)
            {
                if (seenOwner is not null && !string.Equals(seenOwner, owner, StringComparison.Ordinal))
                    return true;
                seenOwner = owner;
            }

            var plan = OverviewHeroEstimates.NormalizeOpenAiPlan(w.PlanType);
            if (plan is not null)
            {
                if (seenPlan is not null && !string.Equals(seenPlan, plan, StringComparison.Ordinal))
                    return true;
                seenPlan = plan;
            }

            if (w.ResetsAt is { } r)
            {
                if (seenReset is { } prevR && !OverviewHeroEstimates.IsSameOpenAiReset(prevR, r))
                    return true;
                seenReset = r;
            }

            if (double.IsFinite(w.UsedPercent))
            {
                if (seenUsed is { } prevU && Math.Abs(prevU - w.UsedPercent) > 1e-6)
                    return true;
                seenUsed = w.UsedPercent;
            }
        }

        return false;
    }

    private static QuotaWindowStatus SelectBestCodexWindow(IEnumerable<QuotaWindowStatus> group) =>
        group
            .OrderBy(w => w.HasConflict ? 1 : 0)
            .ThenBy(w => w.IsStale ? 1 : 0)
            .ThenBy(w => w.IsLastGood ? 1 : 0)
            .ThenByDescending(w => w.ObservedAt)
            .ThenBy(w => w.WindowName, StringComparer.Ordinal)
            .First();

    private static UnifiedPoolInput? SelectMatchingOpenAiPool(
        IReadOnlyList<UnifiedPoolInput> rawPools,
        string activeAccount,
        string normalizedPlan,
        int windowMinutes,
        DateTimeOffset asOf)
    {
        UnifiedPoolInput? best = null;
        DateTimeOffset bestAt = DateTimeOffset.MinValue;

        for (int i = 0; i < rawPools.Count; i++)
        {
            var pool = rawPools[i];
            if (!string.Equals(pool.AccountId, activeAccount, StringComparison.Ordinal))
                continue;
            if (!string.Equals(pool.PlanId, normalizedPlan, StringComparison.Ordinal))
                continue;
            if (pool.WindowMinutes != windowMinutes)
                continue;

            var latest = FindLatestValidCausalReading(pool, asOf);
            var candidateAt = latest?.At ?? DateTimeOffset.MinValue;
            if (best is null || candidateAt > bestAt)
            {
                best = pool;
                bestAt = candidateAt;
            }
        }

        return best;
    }

    // -------------------------------------------------------------------------
    // Claude / Anthropic adapter -> engine -> redacted v4 wire projection
    // -------------------------------------------------------------------------
    private sealed record ForecastLabels(ClaudeQuotaSignalStore Store, long Epoch, IReadOnlyDictionary<string, string> Labels);
    private volatile ForecastLabels? _forecastLabels;

    private async Task<ForecastBatch> ReadClaudeForecastBatchAsync(bool fit, CancellationToken token)
    {
        var batch = new ForecastBatch();
        if (_claudeQuotaSignals is not { } signals || !IsClaudeNativeCollectorAvailable()) return batch;
        var index = signals.Store.CapturePools();
        if (index.Bindings is not { } bindings) return batch;
        var asOf = UnifiedForecastUtcNow();
        // Label changes advance the Claude scope. Regular usage commits do not.
        var epoch = _snapshotRevisions.Capture().ScopeEpoch;
        var labels = _forecastLabels;
        if (labels is null || labels.Store != signals.Store || labels.Epoch != epoch)
            _forecastLabels = labels = new(signals.Store, epoch, await signals.Store.GetAccountLabelsAsync(token));
        var resolver = new ClaudeAccountAliasResolver(bindings, labels.Labels);

        var primarySlots = new List<ClaudeSlotBinding>(2);
        var boundAccounts = new HashSet<string>(StringComparer.Ordinal);
        TryAddClaudeSlotBinding(
            primarySlots,
            boundAccounts,
            UnifiedForecastWireContract.SlotPersonal,
            resolver.Resolve(UnifiedForecastWireContract.SlotPersonal),
            bindings);
        TryAddClaudeSlotBinding(
            primarySlots,
            boundAccounts,
            UnifiedForecastWireContract.SlotSchool,
            resolver.Resolve(UnifiedForecastWireContract.SlotSchool),
            bindings);

        var selectedSlot = ResolveUniqueSelectedClaudeSlot(bindings, boundAccounts);

        if (selectedSlot is not null) primarySlots.Add(selectedSlot);
        if (primarySlots.Count == 0) return batch;
        IReadOnlyList<UnifiedPoolInput> rawPools = fit
            ? await new ClaudeQuotaAdapter(signals.Store).ReadPoolsAsync(asOf, live: true, token) : [];
        var pools = await BuildClaudeWirePoolsAsync(batch, primarySlots, rawPools, index, asOf, token);
        if (IsClaudeNativeCollectorAvailable()) batch.Pools = OrderWirePools(pools);
        return batch;
    }

    private static void TryAddClaudeSlotBinding(
        List<ClaudeSlotBinding> target,
        HashSet<string> boundAccounts,
        string slot,
        ClaudeAccountSelection selection,
        ClaudeQuotaSignalStore.NativeBindings bindings)
    {
        if (selection.Gap is not null
            || string.IsNullOrWhiteSpace(selection.Account10)
            || string.IsNullOrWhiteSpace(selection.Account64))
        {
            return;
        }

        var identity = bindings.ForScope(selection.Account64);
        if (!string.Equals(identity.Status, "verified", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(identity.Plan)
            || string.IsNullOrWhiteSpace(identity.Tier))
        {
            return;
        }

        if (!boundAccounts.Add(selection.Account10))
            return;

        target.Add(new ClaudeSlotBinding(
            slot,
            selection.Account10,
            selection.Account64,
            $"{identity.Plan}:{identity.Tier}",
            identity));
    }

    private static ClaudeSlotBinding? ResolveUniqueSelectedClaudeSlot(
        ClaudeQuotaSignalStore.NativeBindings bindings,
        HashSet<string> alreadySlottedAccounts)
    {
        ClaudeSlotBinding? candidate = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < bindings.Logins.Length; i++)
        {
            var acct10 = bindings.Logins[i].AccountKey;
            if (string.IsNullOrWhiteSpace(acct10)
                || alreadySlottedAccounts.Contains(acct10)
                || !seen.Add(acct10))
            {
                continue;
            }

            if (bindings.Identities.AccountHandle(acct10) is not { Length: > 0 } acct64)
                continue;

            var identity = bindings.ForScope(acct64);
            if (!string.Equals(identity.Status, "verified", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(identity.Plan)
                || string.IsNullOrWhiteSpace(identity.Tier))
            {
                continue;
            }

            if (candidate is not null)
                return null;

            candidate = new ClaudeSlotBinding(
                UnifiedForecastWireContract.SlotSelected,
                acct10,
                acct64,
                $"{identity.Plan}:{identity.Tier}",
                identity);
        }

        return candidate;
    }

    private async Task<List<UnifiedForecastWirePool>> BuildClaudeWirePoolsAsync(
        ForecastBatch batch,
        IReadOnlyList<ClaudeSlotBinding> slotBindings,
        IReadOnlyList<UnifiedPoolInput> rawPools,
        ClaudeQuotaSignalStore.PoolIndex index,
        DateTimeOffset asOf,
        CancellationToken token)
    {
        if (slotBindings.Count == 0)
            return [];

        var evalInputs = new List<UnifiedPoolInput>();
        var evalBindings = new List<BoundPoolMeta>();
        var officialOnlyPools = new List<UnifiedForecastWirePool>();
        var seenFigureIds = new HashSet<string>(StringComparer.Ordinal);

        for (int s = 0; s < slotBindings.Count; s++)
        {
            var binding = slotBindings[s];

            // Native-first gate: require the unique current account, single organization, verified
            // plan/tier, and current native pool states BEFORE consulting historical adapter clusters.
            var matchingNativeAccounts = index.Accounts.Where(a => a.Matches(binding.Account64)).Take(2).ToArray();
            if (matchingNativeAccounts.Length != 1)
                continue;

            var nativeAccount = matchingNativeAccounts[0];
            if (nativeAccount.MultipleOrganizations)
                continue;

            var nativeByFigure = new Dictionary<string, List<ClaudeMeasuredNativePool>>(StringComparer.Ordinal);
            var orderedFigureIds = new List<string>(nativeAccount.Pools.Length);

            for (int n = 0; n < nativeAccount.Pools.Length; n++)
            {
                var nativePool = nativeAccount.Pools[n];
                var measured = ClaudeCapacityResponse.Measure(nativePool, binding.Identity, asOf);
                if (measured.ObservedAt > asOf)
                    continue;

                int? windowMinutes = measured.LimitScope switch
                {
                    ClaudeQuotaScopes.FiveHour => 300,
                    ClaudeQuotaScopes.WeeklyAll => 10080,
                    ClaudeQuotaScopes.WeeklyScoped => 10080,
                    _ => null
                };
                if (windowMinutes is null)
                    continue;

                string? scopedFamily = null;
                if (string.Equals(measured.LimitScope, ClaudeQuotaScopes.WeeklyScoped, StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(measured.ScopeModel))
                        continue;
                    if (!TryResolveClaudeScopedFamily("weekly_scoped:model:" + measured.ScopeModel, out scopedFamily))
                        continue;
                }

                string figureId = UnifiedForecastWireProjector.BuildFigureId(
                    UnifiedForecastWireContract.ProviderClaude,
                    binding.Slot,
                    windowMinutes.Value,
                    scopedFamily);

                if (!nativeByFigure.TryGetValue(figureId, out var list))
                {
                    list = [];
                    nativeByFigure[figureId] = list;
                    orderedFigureIds.Add(figureId);
                }

                list.Add(new ClaudeMeasuredNativePool(nativePool, measured, windowMinutes.Value, scopedFamily));
            }

            for (int f = 0; f < orderedFigureIds.Count; f++)
            {
                string figureId = orderedFigureIds[f];
                if (!seenFigureIds.Add(figureId))
                    continue;

                var entries = nativeByFigure[figureId];
                if (entries.Count > 1)
                {
                    bool allInactive = entries.All(e =>
                        string.Equals(e.Measured.CapacityState, "inactive", StringComparison.Ordinal));
                    if (!allInactive)
                    {
                        var first = entries[0];
                        officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                            UnifiedForecastWireContract.ProviderClaude,
                            binding.Slot,
                            first.WindowMinutes,
                            asOf,
                            observedAt: null,
                            resetsAt: null,
                            remainingPercent: null,
                            unavailableReason: UnifiedForecastWireContract.ReasonUnmatched,
                            figureId: figureId,
                            scopedModelFamily: first.ScopedFamily));
                    }
                    continue;
                }

                var entry = entries[0];
                var measured = entry.Measured;

                // 1. Deactivated window: withdraw old models and unverified percentages without inventing pools.
                if (string.Equals(measured.CapacityState, "inactive", StringComparison.Ordinal))
                    continue;

                // 2. Fresh active idle new round (0% used, no reset timestamp yet):
                //    return T4, 100% remaining, resetsAt=null, models=[], NEVER fall back to previous round.
                if (IsFreshIdleUnusedClaudePool(entry.Raw, measured, binding.Identity, asOf))
                {
                    officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                        UnifiedForecastWireContract.ProviderClaude,
                        binding.Slot,
                        entry.WindowMinutes,
                        asOf,
                        observedAt: measured.ObservedAt,
                        resetsAt: null,
                        remainingPercent: 100.0,
                        unavailableReason: UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                        figureId: figureId,
                        scopedModelFamily: entry.ScopedFamily));
                    continue;
                }

                // 3. Conflicting native reading: withdraw old models and unverified percentages.
                if (string.Equals(measured.CapacityState, "conflict", StringComparison.Ordinal))
                {
                    officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                        UnifiedForecastWireContract.ProviderClaude,
                        binding.Slot,
                        entry.WindowMinutes,
                        asOf,
                        observedAt: null,
                        resetsAt: null,
                        remainingPercent: null,
                        unavailableReason: UnifiedForecastWireContract.ReasonUnmatched,
                        figureId: figureId,
                        scopedModelFamily: entry.ScopedFamily));
                    continue;
                }

                // 4. Active pool with valid future reset and remaining percent:
                //    verify adapter cluster matches the exact same account, plan, scope, active round, and reading.
                if (string.Equals(measured.CapacityState, "active", StringComparison.Ordinal)
                    && measured.ResetsAt is { } nativeReset
                    && nativeReset > asOf
                    && measured.RemainingPercent is { } nativeRem
                    && double.IsFinite(nativeRem)
                    && nativeRem is >= 0.0 and <= 100.0)
                {
                    batch.Bind(figureId, measured.ObservedAt, binding.Account64, binding.Identity.OrgKey,
                        binding.PlanKey, figureId);
                    // The ledger has the reading as it came, the page may show a finer one that agrees with it.
                    var readRem = entry.Raw.ReadPercent is { } read ? ClampRemainingFromUsed(read) : nativeRem;
                    var matchedPool = SelectMatchingClaudePool(
                        rawPools,
                        binding.Account10,
                        binding.PlanKey,
                        entry.WindowMinutes,
                        entry.ScopedFamily,
                        asOf);
                    var latest = matchedPool is not null ? FindLatestValidCausalReading(matchedPool, asOf) : null;

                    if (latest is { } sameInstant
                        && sameInstant.At == measured.ObservedAt
                        && Math.Abs(ClampRemainingFromUsed(sameInstant.UsedPercent) - readRem) > 1e-6)
                    {
                        officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                            UnifiedForecastWireContract.ProviderClaude,
                            binding.Slot,
                            entry.WindowMinutes,
                            asOf,
                            observedAt: null,
                            resetsAt: null,
                            remainingPercent: null,
                            unavailableReason: UnifiedForecastWireContract.ReasonUnmatched,
                            figureId: figureId,
                            scopedModelFamily: entry.ScopedFamily));
                        continue;
                    }

                    bool poolMatchesNative = matchedPool is not null
                        && latest is { } reading
                        && reading.ResetAt is { } poolReset
                        && poolReset > asOf
                        && (poolReset - nativeReset).Duration() <= ClaudeQuotaSignalReader.ResetTolerance
                        && ((reading.At == measured.ObservedAt
                                && Math.Abs(ClampRemainingFromUsed(reading.UsedPercent) - readRem) <= 1e-6)
                            || (reading.At < measured.ObservedAt
                                && Math.Abs(ClampRemainingFromUsed(reading.UsedPercent) - readRem) <= 1e-6)
                            || (reading.At > measured.ObservedAt
                                && reading.UsedPercent >= (100.0 - readRem) - 1e-6));

                    if (poolMatchesNative)
                    {
                        var prepared = ApplyClaudeHighlightModels(matchedPool!, binding.Slot, entry.ScopedFamily);
                        evalInputs.Add(prepared);
                        evalBindings.Add(new BoundPoolMeta(
                            EvalIndex: evalInputs.Count - 1,
                            Slot: binding.Slot,
                            FigureId: figureId,
                            ScopedModelFamily: entry.ScopedFamily,
                            ObservedAt: measured.ObservedAt,
                            VerifiedRemainingPercent: nativeRem,
                            VerifiedResetsAt: nativeReset,
                            HasVerifiedResetsAt: true));
                    }
                    else
                    {
                        officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                            UnifiedForecastWireContract.ProviderClaude,
                            binding.Slot,
                            entry.WindowMinutes,
                            asOf,
                            observedAt: measured.ObservedAt,
                            resetsAt: nativeReset,
                            remainingPercent: nativeRem,
                            unavailableReason: UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                            figureId: figureId,
                            scopedModelFamily: entry.ScopedFamily));
                    }
                    continue;
                }

                // 5. Any other non-active state (reset_pending, stale, plan_unverified, missing_percent,
                //    no_reset, invalid_window, unknown_state, unverified): withdraw old models & unverified percent.
                officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                    UnifiedForecastWireContract.ProviderClaude,
                    binding.Slot,
                    entry.WindowMinutes,
                    asOf,
                    observedAt: null,
                    resetsAt: null,
                    remainingPercent: null,
                    unavailableReason: UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    figureId: figureId,
                    scopedModelFamily: entry.ScopedFamily));
            }
        }

        return await EvaluateAndProjectPoolsAsync(
            UnifiedForecastWireContract.ProviderClaude,
            evalInputs,
            evalBindings,
            officialOnlyPools,
            asOf,
            token);
    }

    private static bool IsFreshIdleUnusedClaudePool(
        ClaudeNativePool rawPool,
        ClaudeNativePool measured,
        ClaudeAccountIdentityMap identity,
        DateTimeOffset asOf)
    {
        if (string.Equals(measured.CapacityState, "active", StringComparison.Ordinal)
            && measured.ResetsAt is null
            && measured.RemainingPercent is { } rem
            && Math.Abs(rem - 100.0) <= 1e-6)
        {
            return true;
        }

        // ClaudeCapacityResponse.Measure limits its unused-no-reset carve-out to FiveHour/WeeklyAll.
        // Apply the same fresh active 0% idle new-round contract to WeeklyScoped (e.g. Fable).
        return string.Equals(measured.CapacityState, "no_reset", StringComparison.Ordinal)
            && string.Equals(rawPool.Source, ClaudeQuotaSources.ClaudeConfigCache, StringComparison.Ordinal)
            && string.Equals(rawPool.LimitScope, ClaudeQuotaScopes.WeeklyScoped, StringComparison.Ordinal)
            && rawPool.IsActive == true
            && rawPool.Percent is { } pct
            && Math.Abs(pct) <= 1e-6
            && rawPool.ResetsAt is null
            && !rawPool.Rejected
            && !string.Equals(rawPool.WindowStatus, "rejected", StringComparison.Ordinal)
            && rawPool.PlanConfirmed
            && string.Equals(identity.Status, "verified", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(identity.Plan)
            && !string.IsNullOrWhiteSpace(identity.Tier)
            && rawPool.ObservedAt <= asOf
            && asOf - rawPool.ObservedAt < TimeSpan.FromMinutes(15)
            && rawPool.Held?.Doubts != true;
    }

    private static UnifiedPoolInput? SelectMatchingClaudePool(
        IReadOnlyList<UnifiedPoolInput> rawPools,
        string account10,
        string planKey,
        int windowMinutes,
        string? scopedFamily,
        DateTimeOffset asOf)
    {
        UnifiedPoolInput? best = null;
        DateTimeOffset bestAt = DateTimeOffset.MinValue;

        for (int p = 0; p < rawPools.Count; p++)
        {
            var pool = rawPools[p];
            if (!string.Equals(pool.AccountId, account10, StringComparison.Ordinal))
                continue;
            if (!string.Equals(pool.PlanId, planKey, StringComparison.Ordinal))
                continue;
            if (pool.WindowMinutes != windowMinutes)
                continue;
            if (!TryResolveClaudeScopedFamily(pool.PoolKey, out var poolScoped))
                continue;
            if (!string.Equals(poolScoped, scopedFamily, StringComparison.Ordinal))
                continue;

            var latest = FindLatestValidCausalReading(pool, asOf);
            var candidateAt = latest?.At ?? DateTimeOffset.MinValue;
            if (best is null || candidateAt > bestAt)
            {
                best = pool;
                bestAt = candidateAt;
            }
        }

        return best;
    }

    private static UnifiedPoolInput ApplyClaudeHighlightModels(
        UnifiedPoolInput pool,
        string slot,
        string? scopedFamily)
    {
        // Scoped pools strictly obey their explicit membership list (even when empty).
        if (scopedFamily is not null)
            return pool;

        var merged = new List<string>(pool.HighlightModelIds.Count + 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddModel(string modelId)
        {
            if (!string.IsNullOrWhiteSpace(modelId) && seen.Add(modelId))
                merged.Add(modelId);
        }

        AddModel(ClaudeModelPricing.CurrentOpus);
        if (string.Equals(slot, UnifiedForecastWireContract.SlotPersonal, StringComparison.Ordinal))
            AddModel(ClaudeFableHighlightModel);

        for (int i = 0; i < pool.HighlightModelIds.Count; i++)
            AddModel(pool.HighlightModelIds[i]);

        return pool with { HighlightModelIds = merged };
    }

    private static bool TryResolveClaudeScopedFamily(string? poolKey, out string? scopedFamily)
    {
        scopedFamily = null;
        if (string.IsNullOrWhiteSpace(poolKey))
            return true;

        string work = poolKey.Trim().ToLowerInvariant();
        if (work is ClaudeQuotaScopes.FiveHour or ClaudeQuotaScopes.WeeklyAll)
            return true;

        if (!work.StartsWith(ClaudeQuotaScopes.WeeklyScoped + ":", StringComparison.Ordinal))
            return false;

        work = work[(ClaudeQuotaScopes.WeeklyScoped.Length + 1)..];
        if (work.StartsWith("model:", StringComparison.Ordinal))
            work = work["model:".Length..];

        string candidate = "scoped-" + work;
        if (!UnifiedForecastWireContract.IsValidClaudeScopeToken(candidate.AsSpan()))
            return false;

        scopedFamily = candidate;
        return true;
    }

    // -------------------------------------------------------------------------
    // Google / Antigravity adapter -> engine -> redacted v4 wire projection
    // -------------------------------------------------------------------------
    private sealed record GoogleReadings(AntigravityObservationStore Store, long Version, AgView View);
    private volatile GoogleReadings? _googleReadings;

    private async Task<ForecastBatch> ReadGoogleForecastBatchAsync(bool fit, CancellationToken token)
    {
        var batch = new ForecastBatch();
        if (_agStore is not { } agStore) return batch;
        var asOf = UnifiedForecastUtcNow();
        GoogleQuotaReadResult? readResult = null;
        AgView view;
        if (fit)
        {
            string[]? roots = _fixtureSources is { } fixture ? [fixture.T3Home] : null;
            var adapter = new GoogleQuotaAdapter(agStore, _snapshotRevisions, _t3CodeAnalytics, roots);
            readResult = await adapter.ReadPoolsWithMappingAsync(asOf, live: true, token);
            view = readResult.View;
        }
        else if (_googleReadings is { } cached && cached.Store == agStore
            && cached.Version == agStore.State.Version && cached.View.ValidUntil > asOf)
        {
            view = cached.View;
        }
        else
        {
            using var snapshot = agStore.OpenSnapshot(_snapshotRevisions);
            view = snapshot.Project(asOf, asOf - AntigravityObservationStore.Freshness, asOf, null, token, out _);
            if (!GoogleQuotaAdapter.HasReadFailure(view))
                _googleReadings = new(agStore, snapshot.Version, view);
        }

        if (GoogleQuotaAdapter.HasReadFailure(view))
            throw new InvalidOperationException("Google observation store reported read_failed.");

        var rawPools = readResult?.Pools ?? [];
        var poolByAccountMinutes = new Dictionary<(string AccountId, int Minutes), UnifiedPoolInput>();
        for (int i = 0; i < rawPools.Count; i++)
        {
            var pool = rawPools[i];
            poolByAccountMinutes[(pool.AccountId, pool.WindowMinutes)] = pool;
        }

        // Allocate Google slot numbers using the EXACT same instance eligibility (any standard
        // 5h/7d window, including non-Gemini "Claude and GPT" pools per QuotaFigures.cs:109) and
        // historical owner-retention order (QuotaFigureBook.cs:192) BEFORE filtering to Gemini pools.
        var eligibleInstances = new List<(int ViewIndex, AgInstance Instance, string Owner)>(view.Instances.Length);
        for (int i = 0; i < view.Instances.Length; i++)
        {
            var inst = view.Instances[i];
            if (!HasStandardGoogleWindow(inst))
                continue;
            string instOwner = !string.IsNullOrWhiteSpace(inst.Owner) ? inst.Owner : inst.InstanceKey;
            eligibleInstances.Add((i, inst, instOwner));
        }

        var orderedSlots = ResolveGoogleSlotOrder(eligibleInstances);

        var evalInputs = new List<UnifiedPoolInput>();
        var evalBindings = new List<BoundPoolMeta>();
        var sharedEvalIndex = new Dictionary<(string AccountId, int Minutes, long ResetUnixSeconds), int>();
        var officialOnlyPools = new List<UnifiedForecastWirePool>();
        var seenFigureIds = new HashSet<string>(StringComparer.Ordinal);

        for (int slotIdx = 0; slotIdx < orderedSlots.Count; slotIdx++)
        {
            var (viewIndex, inst, owner) = orderedSlots[slotIdx];
            string slot = UnifiedForecastWireProjector.FormatGoogleSlot(slotIdx + 1);
            string groupAccount = readResult?.InstanceGroupAccounts[viewIndex] ?? string.Empty;

            for (int w = 0; w < GoogleSupportedWindowSeconds.Length; w++)
            {
                int windowSeconds = GoogleSupportedWindowSeconds[w];
                if (!HasGeminiWindow(inst, windowSeconds))
                    continue;

                int minutes = windowSeconds / 60;
                string figureId = UnifiedForecastWireProjector.BuildFigureId(
                    UnifiedForecastWireContract.ProviderGoogle,
                    slot,
                    minutes);

                if (!seenFigureIds.Add(figureId))
                    continue;

                if (!TryResolveCurrentGooglePoint(inst, windowSeconds, asOf, out var currentPoint, out bool hasWindowConflict))
                {
                    // Never borrow another instance's timestamp, reset, or balance, and never skip past
                    // a latest missing/conflict/expired/stale status back to History/Last.
                    officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                        UnifiedForecastWireContract.ProviderGoogle,
                        slot,
                        minutes,
                        asOf,
                        observedAt: null,
                        resetsAt: null,
                        remainingPercent: null,
                        unavailableReason: hasWindowConflict
                            ? UnifiedForecastWireContract.ReasonUnmatched
                            : UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                        figureId: figureId));
                    continue;
                }

                var pt = currentPoint!;
                batch.Bind(figureId, pt.CheckedAt, owner, minutes.ToString(System.Globalization.CultureInfo.InvariantCulture));
                double instRemaining = ClampRemainingFromUsed(pt.UsedPercent!.Value);

                if (poolByAccountMinutes.TryGetValue((groupAccount, minutes), out var matchedPool)
                    && FindLatestValidCausalReading(matchedPool, asOf) is { } poolLatest
                    && IsGooglePoolSameActiveRound(pt, poolLatest, asOf))
                {
                    // Solve each (accountGroup, window, activeRound) EXACTLY ONCE in the engine,
                    // then scale leftUsd and leftTokens by each instance's own verified remainingPercent.
                    long resetKey = poolLatest.ResetAt?.ToUnixTimeSeconds() ?? long.MinValue;
                    var dedupKey = (groupAccount, minutes, resetKey);
                    if (!sharedEvalIndex.TryGetValue(dedupKey, out int evalIdx))
                    {
                        evalIdx = evalInputs.Count;
                        evalInputs.Add(matchedPool);
                        sharedEvalIndex[dedupKey] = evalIdx;
                    }

                    evalBindings.Add(new BoundPoolMeta(
                        EvalIndex: evalIdx,
                        Slot: slot,
                        FigureId: figureId,
                        ScopedModelFamily: null,
                        ObservedAt: pt.CheckedAt,
                        VerifiedRemainingPercent: instRemaining,
                        VerifiedResetsAt: pt.ResetAt,
                        HasVerifiedResetsAt: true));
                }
                else
                {
                    officialOnlyPools.Add(UnifiedForecastWireProjector.CreateOfficialOnlyPool(
                        UnifiedForecastWireContract.ProviderGoogle,
                        slot,
                        minutes,
                        asOf,
                        observedAt: pt.CheckedAt,
                        resetsAt: pt.ResetAt,
                        remainingPercent: instRemaining,
                        unavailableReason: UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                        figureId: figureId));
                }
            }
        }

        var wirePools = await EvaluateAndProjectPoolsAsync(
            UnifiedForecastWireContract.ProviderGoogle,
            evalInputs,
            evalBindings,
            officialOnlyPools,
            asOf,
            token);

        batch.Pools = OrderWirePools(wirePools);
        return batch;
    }

    private List<(int ViewIndex, AgInstance Instance, string Owner)> ResolveGoogleSlotOrder(
        List<(int ViewIndex, AgInstance Instance, string Owner)> eligible)
    {
        // Authoritative historical slot order from Overview's QuotaFigureBook (lock-free, never
        // touching Claude or OpenAI locks). When QuotaFigureBook has not yet recorded Google
        // figures, follow Overview's exact first-read order (AntigravityObservationStore ID order)
        // without retaining a separate unified historical order.
        string[] bookOrder = _overviewSnapshots?.Quota.GoogleOwnerOrder() ?? [];

        if (eligible.Count == 0 || bookOrder.Length == 0)
            return eligible;

        var presentOwners = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < eligible.Count; i++)
            presentOwners.Add(eligible[i].Owner);

        var ownerRank = new Dictionary<string, int>(eligible.Count, StringComparer.Ordinal);
        int nextRank = 0;
        for (int i = 0; i < bookOrder.Length; i++)
        {
            string owner = bookOrder[i];
            if (presentOwners.Contains(owner) && !ownerRank.ContainsKey(owner))
                ownerRank[owner] = nextRank++;
        }

        for (int i = 0; i < eligible.Count; i++)
        {
            string owner = eligible[i].Owner;
            if (!ownerRank.ContainsKey(owner))
                ownerRank[owner] = nextRank++;
        }

        return eligible
            .OrderBy(item => ownerRank[item.Owner])
            .ThenBy(item => item.ViewIndex)
            .ToList();
    }

    private static bool HasStandardGoogleWindow(AgInstance instance)
    {
        for (int i = 0; i < instance.Pools.Length; i++)
        {
            if (instance.Pools[i].WindowSeconds is GoogleQuotaAdapter.FiveHourWindowSeconds
                or GoogleQuotaAdapter.WeeklyWindowSeconds)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasGeminiWindow(AgInstance instance, int windowSeconds)
    {
        for (int i = 0; i < instance.Pools.Length; i++)
        {
            var pool = instance.Pools[i];
            if (pool.WindowSeconds == windowSeconds && GoogleQuotaAdapter.IsGeminiPool(pool))
                return true;
        }
        return false;
    }

    private static bool TryResolveCurrentGooglePoint(
        AgInstance instance,
        int windowSeconds,
        DateTimeOffset asOf,
        out AgPoint? currentPoint,
        out bool hasConflict)
    {
        currentPoint = null;
        hasConflict = false;

        AgPool? winningPool = null;
        AgPoint? winningPoint = null;
        DateTimeOffset? latestConflictAt = null;

        for (int i = 0; i < instance.Pools.Length; i++)
        {
            var pool = instance.Pools[i];
            if (pool.WindowSeconds != windowSeconds || !GoogleQuotaAdapter.IsGeminiPool(pool))
                continue;

            bool poolHasConflict = pool.Reasons.Contains("conflict", StringComparer.Ordinal)
                || (pool.History.Length > 0 && string.Equals(pool.History[^1].State, "conflict", StringComparison.Ordinal));
            if (poolHasConflict)
            {
                hasConflict = true;
                DateTimeOffset conflictAt = pool.History.Length > 0
                    ? pool.History[^1].CheckedAt
                    : DateTimeOffset.MaxValue;
                if (latestConflictAt is null || conflictAt > latestConflictAt.Value)
                    latestConflictAt = conflictAt;
            }

            if (pool.Current is not { UsedPercent: { } used } pt
                || string.Equals(pt.State, "conflict", StringComparison.Ordinal)
                || string.Equals(pt.State, "missing", StringComparison.Ordinal)
                || !double.IsFinite(used)
                || used is < 0.0 or > 100.0
                || pt.CheckedAt > asOf
                || AntigravityObservationStore.Expires(pt) <= asOf)
            {
                continue;
            }

            if (winningPoint is null || pt.CheckedAt > winningPoint.CheckedAt)
            {
                winningPool = pool;
                winningPoint = pt;
            }
            else if (pt.CheckedAt == winningPoint.CheckedAt)
            {
                bool samePercent = Math.Abs(used - winningPoint.UsedPercent!.Value) <= 1e-6;
                bool sameReset = (pt.ResetAt is null && winningPoint.ResetAt is null)
                    || (pt.ResetAt is { } r1 && winningPoint.ResetAt is { } r2
                        && (r1 - r2).Duration() <= GoogleCycleResetTolerance);
                if (!samePercent || !sameReset)
                {
                    hasConflict = true;
                    latestConflictAt = pt.CheckedAt;
                }
                else if (CompareGoogleCurrentPoolPreference(pool, winningPool!) < 0)
                {
                    winningPool = pool;
                    winningPoint = pt;
                }
            }
        }

        if (winningPoint is null)
            return false;

        if (latestConflictAt is { } conflictTime && conflictTime >= winningPoint.CheckedAt)
        {
            hasConflict = true;
            return false;
        }

        hasConflict = false;
        currentPoint = winningPoint;
        return true;
    }

    private static int CompareGoogleCurrentPoolPreference(AgPool a, AgPool b)
    {
        bool aId = string.Equals(a.MappingSource, "t3_cache_window_id", StringComparison.Ordinal);
        bool bId = string.Equals(b.MappingSource, "t3_cache_window_id", StringComparison.Ordinal);
        if (aId != bId)
            return aId ? -1 : 1;
        int cmp = string.CompareOrdinal(a.PoolName, b.PoolName);
        return cmp != 0 ? cmp : string.CompareOrdinal(a.PoolKey, b.PoolKey);
    }

    private static bool IsGooglePoolSameActiveRound(
        AgPoint instPoint,
        UnifiedReading poolLatest,
        DateTimeOffset asOf)
    {
        if (instPoint.ResetAt is { } instReset)
        {
            return instReset > asOf
                && poolLatest.ResetAt is { } poolReset
                && poolReset > asOf
                && (instReset - poolReset).Duration() <= GoogleCycleResetTolerance;
        }

        return poolLatest.ResetAt is null;
    }

    // -------------------------------------------------------------------------
    // Shared engine evaluation & sanitized projection helpers
    // -------------------------------------------------------------------------
    private async Task<List<UnifiedForecastWirePool>> EvaluateAndProjectPoolsAsync(
        string canonicalProvider,
        IReadOnlyList<UnifiedPoolInput> evalInputs,
        IReadOnlyList<BoundPoolMeta> evalBindings,
        IReadOnlyList<UnifiedForecastWirePool> officialOnlyPools,
        DateTimeOffset asOf,
        CancellationToken token)
    {
        var wirePools = new List<UnifiedForecastWirePool>(evalInputs.Count + officialOnlyPools.Count);

        if (evalInputs.Count > 0)
        {
            UnifiedForecastPoolsEvaluatedHook?.Invoke(canonicalProvider, evalInputs.Count);
            var capturedAdapter = new CapturedPoolAdapter(canonicalProvider, evalInputs);
            var snapshot = await _unifiedForecastEngine.EvaluateProviderAsync(
                capturedAdapter,
                asOf,
                live: true,
                cancellationToken: token);

            for (int i = 0; i < evalBindings.Count; i++)
            {
                var binding = evalBindings[i];
                var solvedPool = snapshot.Pools[binding.EvalIndex];
                if (binding.VerifiedRemainingPercent is { } verifiedRem
                    && solvedPool.PoolConfidenceTier != ForecastConfidenceTier.T4_OfficialOnly
                    && Math.Abs(solvedPool.RemainingPercent - verifiedRem) > 1e-9)
                {
                    solvedPool = RescalePoolForecastForRemaining(solvedPool, verifiedRem);
                }

                var projection = new UnifiedForecastPoolProjection(
                    Pool: solvedPool,
                    Slot: binding.Slot,
                    ObservedAt: binding.ObservedAt,
                    FigureId: binding.FigureId,
                    ScopedModelFamily: binding.ScopedModelFamily,
                    VerifiedRemainingPercent: binding.VerifiedRemainingPercent,
                    VerifiedResetsAt: binding.VerifiedResetsAt,
                    HasVerifiedResetsAt: binding.HasVerifiedResetsAt);
                wirePools.Add(UnifiedForecastWireProjector.ProjectPool(projection, asOf));
            }
        }

        for (int i = 0; i < officialOnlyPools.Count; i++)
            wirePools.Add(officialOnlyPools[i]);

        return wirePools;
    }

    private static UnifiedPoolForecast RescalePoolForecastForRemaining(
        UnifiedPoolForecast pool,
        double remainingPercent)
    {
        double clampedRem = Math.Clamp(remainingPercent, 0.0, 100.0);
        if (pool.Models.Count == 0)
            return pool with { RemainingPercent = clampedRem };

        var rescaledModels = new UnifiedModelForecast[pool.Models.Count];
        for (int i = 0; i < pool.Models.Count; i++)
        {
            var m = pool.Models[i];
            var (leftUsd, leftTokens) = RemainingBalance(m.RoundUsd.Value, m.RoundTokens, clampedRem);
            rescaledModels[i] = m with
            {
                LeftUsd = leftUsd,
                LeftTokens = leftTokens
            };
        }

        return pool with
        {
            RemainingPercent = clampedRem,
            Models = rescaledModels
        };
    }

    private static (decimal Usd, long Tokens) RemainingBalance(decimal roundUsd, long roundTokens, double left)
    {
        if (left <= 0) return (0m, 0L);
        if (left >= 100) return (roundUsd, roundTokens);
        var fraction = left / 100d;
        var usd = (decimal)Math.Round(Math.Clamp((double)roundUsd * fraction, 0, 1e12), 2);
        var tokens = (long)Math.Round(Math.Min(9e15, roundTokens * fraction), MidpointRounding.AwayFromZero);
        return (Math.Min(usd, roundUsd), Math.Min(tokens, roundTokens));
    }

    private static UnifiedReading? FindLatestValidCausalReading(UnifiedPoolInput input, DateTimeOffset asOf)
    {
        UnifiedReading? latest = null;
        if (input.Readings is null)
            return null;

        for (int i = 0; i < input.Readings.Count; i++)
        {
            var reading = input.Readings[i];
            if (reading.HasConflict)
                continue;
            if (!double.IsFinite(reading.UsedPercent) || reading.UsedPercent < 0.0)
                continue;

            var availableAt = reading.AvailableAt ?? reading.At;
            if (reading.At > asOf || availableAt > asOf)
                continue;

            if (latest is null || reading.At >= latest.Value.At)
                latest = reading;
        }

        return latest;
    }

    private static double ClampRemainingFromUsed(double usedPercent)
    {
        if (!double.IsFinite(usedPercent))
            return 0.0;
        double clampedUsed = Math.Clamp(usedPercent, 0.0, 100.0);
        return Math.Clamp((double)(100m - Math.Round((decimal)clampedUsed, 6, MidpointRounding.AwayFromZero)), 0.0, 100.0);
    }

    private static List<UnifiedForecastWirePool> OrderWirePools(List<UnifiedForecastWirePool> pools)
    {
        pools.Sort(static (a, b) =>
        {
            int cmp = SlotSortOrder(a.Slot).CompareTo(SlotSortOrder(b.Slot));
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Slot, b.Slot);
            if (cmp != 0) return cmp;
            cmp = a.WindowMinutes.CompareTo(b.WindowMinutes);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.FigureId, b.FigureId);
        });
        return pools;
    }

    private static int SlotSortOrder(string slot)
    {
        if (string.Equals(slot, UnifiedForecastWireContract.SlotCurrent, StringComparison.Ordinal)) return 0;
        if (string.Equals(slot, UnifiedForecastWireContract.SlotPersonal, StringComparison.Ordinal)) return 1;
        if (string.Equals(slot, UnifiedForecastWireContract.SlotSchool, StringComparison.Ordinal)) return 2;
        if (string.Equals(slot, UnifiedForecastWireContract.SlotSelected, StringComparison.Ordinal)) return 3;
        if (string.Equals(slot, UnifiedForecastWireContract.SlotGooglePrimary, StringComparison.Ordinal)) return 10;
        if (slot.StartsWith("google-", StringComparison.Ordinal)
            && int.TryParse(slot.AsSpan("google-".Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n))
        {
            return 9 + n;
        }
        return int.MaxValue;
    }

    private readonly record struct OpenAiWindowOwnerState(string Account, string? Plan);

    private readonly record struct OpenAiVerifiedWindowSnapshot(
        OpenAiWindowOwnerState? Primary,
        OpenAiWindowOwnerState? Secondary)
    {
        public bool HasAny => Primary.HasValue || Secondary.HasValue;
    }

    private sealed record ClaudeSlotBinding(
        string Slot,
        string Account10,
        string Account64,
        string PlanKey,
        ClaudeAccountIdentityMap Identity);

    private readonly record struct ClaudeMeasuredNativePool(
        ClaudeNativePool Raw,
        ClaudeNativePool Measured,
        int WindowMinutes,
        string? ScopedFamily);

    private readonly record struct BoundPoolMeta(
        int EvalIndex,
        string Slot,
        string FigureId,
        string? ScopedModelFamily,
        DateTimeOffset? ObservedAt,
        double? VerifiedRemainingPercent,
        DateTimeOffset? VerifiedResetsAt,
        bool HasVerifiedResetsAt);

    private sealed class CapturedPoolAdapter(
        string providerId,
        IReadOnlyList<UnifiedPoolInput> pools) : IQuotaProviderAdapter
    {
        public string ProviderId => providerId;

        public Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(
            DateTimeOffset asOf,
            bool live,
            CancellationToken cancellationToken = default)
        {
            _ = asOf;
            _ = live;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(pools);
        }
    }
}
