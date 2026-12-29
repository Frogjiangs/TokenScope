using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Forecast;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;
using ModelRates = System.Collections.Generic.Dictionary<string, decimal>; // USD per Token

namespace TokenScope.Core.Analytics;

internal sealed record HeroModelQuote(
    string ModelId,
    string Label,
    string WindowLabel,
    double? RemainingPercent,
    DateTimeOffset? ResetsAt,
    long? LeftTokens,
    long? RoundTokens,
    decimal? UsdPerMillion,
    decimal? ApiRefLeftUsd = null,
    decimal? ApiRefRoundUsd = null,
    decimal? WeightRatio = null)
{
    // Says that the figures were not measured in the round on screen. A page can print it as it is.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

internal sealed record HeroLastObservation(DateTimeOffset ObservedAt, double RemainingPercent,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? WindowScope = null,
    // Without the end of its window the page cannot tell a last reading from one of the window before.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? ResetsAt = null);

internal sealed record HeroOpenAiColumn(
    string WindowLabel,
    double? RemainingPercent,
    DateTimeOffset? ObservedAt,
    DateTimeOffset? ResetsAt,
    string Basis,
    decimal? ApiRefLeftUsd,
    decimal? ApiRefRoundUsd,
    HeroModelQuote[] Models)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HeroLastObservation? LastObservation { get; init; }
    // Why a model has no quote although everything was looked through, by model. A page can print it as it is.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Unpriced { get; init; }
}

internal sealed record HeroAnthropicAccount(
    string Slot,
    string WindowScope,
    string WindowLabel,
    double? RemainingPercent,
    DateTimeOffset? ObservedAt,
    DateTimeOffset? ResetsAt,
    decimal? ApiRefLeftUsd,
    decimal? ApiRefRoundUsd,
    HeroModelQuote[] Models)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HeroLastObservation? LastObservation { get; init; }

    /// <summary>The answer of the last run, with the percentage and the time it was made from. A newer one is on its way.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Saved { get; init; }

    /// <summary>The published offer that holds for this account now. The figures already count with it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HeroOffer? Offer { get; init; }

    /// <summary>What was used after the reading, and what that leaves.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HeroSince? Since { get; init; }
}

internal sealed record HeroAnthropicColumn(HeroAnthropicAccount[] Accounts);

internal sealed record HeroObservedWindow(
    string WindowKind,
    string WindowLabel,
    string PoolLabel,
    double? RemainingPercent,
    DateTimeOffset? ObservedAt,
    DateTimeOffset? ResetsAt,
    long? LeftTokens,
    long? RoundTokens,
    decimal? ApiRefLeftUsd,
    decimal? ApiRefRoundUsd)
{
    /// <summary>What was used after the reading, and what that leaves.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HeroSince? Since { get; init; }
}

internal sealed record HeroObservedColumn(HeroObservedWindow[] Windows);

internal sealed record HeroEstimatesResponse(
    DateTimeOffset AsOf,
    HeroOpenAiColumn Openai,
    HeroAnthropicColumn Anthropic,
    HeroObservedColumn Google)
{
    // A figure in this answer has aged and its successor is being read right now: ask again soon.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Refreshing { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ForecastProviders { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UnifiedForecastWireResponse>? Forecasts { get; init; }
}

internal readonly record struct AgCalibrationSample(DateTimeOffset CheckedAt, double UsedPercent, DateTimeOffset? ResetAt);

internal readonly record struct AgTurnSample(DateTimeOffset At, string? Model, decimal TotalTokens,
    decimal? FreshInput = null, decimal? CachedInput = null, decimal? OutputTokens = null);

internal readonly record struct AgWindowEstimate(
    long? RoundTokens,
    long? LeftTokens,
    double? RemainingPercent,
    decimal? ApiRefLeftUsd = null,
    decimal? ApiRefRoundUsd = null,
    HeroSince? Since = null);

// The meter spends plan units. The same calls may have a different API
// schedule, so only the model's own observed mix converts its unit budget.
internal readonly record struct OpenAiQuotaJump(
    double DeltaPoints,
    decimal Astra63Units,
    decimal Sol62Units,
    decimal OtherUnits,
    DateTimeOffset At,
    DateTimeOffset? From = null,
    double MeterStep = 1);

internal readonly record struct OpenAiPriceSample(decimal Units, decimal ApiUsd, decimal Tokens)
{
    public OpenAiPriceSample Add(decimal units, decimal usd, decimal tokens) =>
        new(Units + units, ApiUsd + usd, Tokens + tokens);
    public decimal? UsdPerMillion => Tokens > 0 ? ApiUsd * 1_000_000m / Tokens : null;
    public decimal? UsdFor(decimal? units) => Units > 0 ? units * ApiUsd / Units : null;
}

// Whole-round API-equivalent USD fitted separately per model, so heavier gpt-6.2-sol use never moves gpt-6.3-astra.
internal readonly record struct OpenAiPerModelCalibration(
    decimal? Astra63RoundUsd,
    decimal? Sol62RoundUsd,
    decimal? OtherRoundUsd,
    decimal? Astra63UsdPerM,
    decimal? Sol62UsdPerM)
{
    // A fresh fit that cannot separate models differs from a cold request
    // still waiting for its forecast. A saved point must not override it.
    internal bool AstraAmbiguous { get; init; }
    internal bool SolAmbiguous { get; init; }
    // Transient evidence, never part of the price history or the saved card.
    internal DateTimeOffset? PossibleOffLedgerAt { get; init; }
    // 0: the figures of this model are measured in the round on screen alone. Otherwise that round has too few of its
    // calls so far, and the figures are, whole and unmixed, those of the round before it (1) or of an earlier one (2).
    internal int AstraBack { get; init; }
    internal int SolBack { get; init; }
    // When the window of that earlier round ended.
    internal DateTimeOffset? AstraEnd { get; init; }
    internal DateTimeOffset? SolEnd { get; init; }
    // Astra's whole round in dollars over Sol's, both measured in the round that Sol's figures are from.
    internal decimal? SolWeight { get; init; }
    // The published offers that hold for the account. The figures are of the time without any.
    internal OfficialOffer[]? Offers { get; init; }
    internal OpenAiPerModelCalibration InForce(DateTimeOffset at) => OfficialOffers.Factor(Offers, at) is var factor && factor == 1m ? this
        : this with { Astra63RoundUsd = Astra63RoundUsd * factor, Sol62RoundUsd = Sol62RoundUsd * factor, OtherRoundUsd = OtherRoundUsd * factor };
    internal bool Ambiguous(string id) => id switch
    {
        CodexRateLedger.Astra63 => AstraAmbiguous,
        "gpt-6.2-sol" => SolAmbiguous,
        _ => false
    };
    internal string? Note(string id) => (id == CodexRateLedger.Astra63 ? AstraBack : id == "gpt-6.2-sol" ? SolBack : 0) switch
    {
        0 => null,
        1 => "沿用上一轮数据",
        _ => "沿用较早一轮数据"
    };
}

// An account under one plan and one price list.
internal readonly record struct OpenAiRounds(string Account, string Plan, bool IntroductoryUltra);

internal static partial class OverviewHeroEstimates
{
    private const string OpenAiAstra63 = CodexRateLedger.Astra63;   // "gpt-6.3-astra"
    private const string OpenAiSol62 = "gpt-6.2-sol";
    private const string OpenAiWeeklyLabel = "7 天主窗";
    private const string OpenAiTooLittle = "最近用得太少，暂不换算";
    private static readonly TimeSpan OpenAiSameResetTolerance = TimeSpan.FromMinutes(30);
    private const decimal LeastModelUnits = 1_000m;   // below that a round says nothing about a model
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, PersistedHeroCache> CacheByDir = new(StringComparer.OrdinalIgnoreCase);

    private sealed class PersistedHeroCache
    {
        public HeroOpenAiColumn? OpenAi { get; set; }
        public string? OpenAiScope { get; set; }
        // Keep identical readings current in memory without updating the file on every poll.
        internal Dictionary<string, (string Scope, HeroLastObservation Last)> ClaudeLatest { get; } = new(StringComparer.Ordinal);
        public string? GoogleScope { get; set; }
        public Dictionary<string, string> AnthropicScopes { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, HeroAnthropicAccount> AnthropicBySlot { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        // When its figures were worked out: an offer that has begun or ended since changes what they are worth.
        public Dictionary<string, DateTimeOffset> AnthropicMadeAt { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HeroObservedWindow> GoogleByKind { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class OpenAiQuotaCycle
    {
        // Cycles with one number are one round: a window whose end was restated by more than the tolerance.
        public int Round { get; set; }
        public DateTimeOffset FirstAt { get; init; }
        public DateTimeOffset LastAt { get; set; }
        public DateTimeOffset? FullAt { get; set; }    // the first reading of 100%
        public DateTimeOffset? After { get; set; }     // the last reading under another plan before it
        public DateTimeOffset? Until { get; set; }     // the one reading of a later window before its last ones
        public DateTimeOffset MinReset { get; set; }
        public DateTimeOffset MaxReset { get; set; }
        public DateTimeOffset LastReset { get; set; }
        public bool Begun { get; set; }                // something was used, so the end of the window is fixed
        public List<(DateTimeOffset At, double Used)> Steps { get; } = [];
    }

    private static PersistedHeroCache LoadCache(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return new();
        lock (CacheGate)
        {
            if (CacheByDir.TryGetValue(dataDir, out var existing)) return existing;
            var loaded = new PersistedHeroCache();
            try
            {
                var path = Path.Combine(dataDir, "hero-calibration-cache.json");
                if (File.Exists(path))
                {
                    var parsed = JsonSerializer.Deserialize<PersistedHeroCache>(File.ReadAllText(path));
                    if (parsed is not null) loaded = parsed;
                }
            }
            catch { /* best-effort calibration cache */ }
            CacheByDir[dataDir] = loaded;
            return loaded;
        }
    }

    private static void SaveCache(string? dataDir, PersistedHeroCache cache)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        lock (CacheGate)
        {
            CacheByDir[dataDir] = cache;
            var json = JsonSerializer.Serialize(cache);
            try
            {
                var path = Path.Combine(dataDir, "hero-calibration-cache.json");
                if (File.Exists(path) && File.ReadAllText(path) == json) return;
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            catch { /* best-effort persistence */ }
        }
    }

    public static async Task<HeroEstimatesResponse> BuildAsync(
        DateTimeOffset at,
        CapacityPreview? openAiForecast,
        ForecastWindow? fallbackOpenAiWindow,
        CodexCapacity? fallbackOpenAiCapacity,
        QuotaWindowStatus? openAiLead,
        string? dataDir,
        ClaudeCodeStore? claudeStore,
        ClaudeCodeCollectorStatus? claudeStatus,
        ClaudeQuotaSignalCollector? claudeSignals,
        AntigravityObservationStore? agStore,
        ISnapshotRevisionTracker revisions,
        OverviewT3 t3Turns,
        CancellationToken token,
        IReadOnlyList<AntigravityStepUsage>? agSteps = null,
        OpenAiPerModelCalibration? openAiFit = null,
        DateTimeOffset? googleThrough = null,
        UnifiedHeroColumns? unified = null)
    {
        var cache = unified?.Policy.IsAllEnabled == true ? new PersistedHeroCache() : LoadCache(dataDir);
        bool dirty = false;
        var agedBefore = Interlocked.Read(ref AgedFiguresServed);
        var openAi = unified?.Policy.IsEnabled("openai") == true ? unified.OpenAi()
            : BuildOpenAi(openAiForecast, fallbackOpenAiWindow, fallbackOpenAiCapacity, openAiLead, openAiFit, at, cache, ref dirty);
        var (anthropic, anDirty) = unified?.Policy.IsEnabled("claude") == true ? (unified.Anthropic(), false)
            : await BuildAnthropicAsync(at, claudeStore, claudeStatus, claudeSignals, cache, token);
        dirty |= anDirty;
        var observed = unified?.Policy.IsEnabled("google") == true ? unified.Google()
            : BuildObservedColumn(at, agStore, revisions, t3Turns, agSteps, googleThrough, cache, ref dirty, token);
        if (dirty) SaveCache(dataDir, cache);
        // Another request counting at the same moment only makes this one ask once more.
        return new(at, openAi, anthropic, observed)
        {
            Refreshing = Interlocked.Read(ref AgedFiguresServed) != agedBefore
                || unified is not null && (unified.Refreshing || unified.Responses.Count < unified.Policy.EnabledProviders.Count),
            ForecastProviders = unified?.Policy.OrderedEnabledProviders,
            Forecasts = unified?.Responses
        };
    }

    private static HeroOpenAiColumn BuildOpenAi(
        CapacityPreview? matched,
        ForecastWindow? fallbackWindow,
        CodexCapacity? fallbackCapacity,
        QuotaWindowStatus? lead,
        OpenAiPerModelCalibration? openAiFit,
        DateTimeOffset at,
        PersistedHeroCache cache,
        ref bool dirty)
    {
        openAiFit = openAiFit?.InForce(at);
        // Only a live reading can supply the percentage. The saved cache
        // contains conversion factors, never authority to identify today's user.
        if (lead is null || lead.HasConflict || lead.ObservedAt > at || lead.UsedPercent is not (>= 0 and <= 100))
            return new("主窗", null, null, null, "unavailable", null, null, []);
        var winLabel = FormatOpenAiWindowLabel(lead.WindowMinutes, lead.WindowName);
        double? remPct = OpenAiTenths(100.0 - lead.UsedPercent);
        var observedAt = lead.ObservedAt;
        var resetsAt = lead.ResetsAt;
        var weeklyPrimary = IsWeeklyPrimary(lead.WindowMinutes, lead.WindowName);
        var plan = KnownOpenAiPlan(lead.PlanType) ?? KnownOpenAiPlan(matched?.Window.Plan);
        // A reading that has only become old is worth what it was when it was read, until its round is over. One that a
        // newer reading puts in doubt is not.
        var aged = lead.IsLastGood || lead.IsStale || at - lead.ObservedAt >= TimeSpan.FromMinutes(15);
        // A verified peer says whose an unnamed one is, also when it has become old before the one that repeats it.
        // Nothing is saved under that name.
        var owner = lead.AccountKey ?? lead.VerifiedPeer?.Account;
        var account = string.IsNullOrWhiteSpace(owner) ? null : owner;
        var scopeKey = account is not null && plan is not null
            ? ClaudeQuotaSignalKeys.Digest(JsonSerializer.Serialize(new {
                account, plan, lead.WindowName, lead.WindowMinutes, tariff = CodexRateLedger.CardVersion,
                introductoryUltra = CodexRateLedger.IntroductoryUltra(at), pricing = 4
            }))
            : null;
        HeroOpenAiColumn? cachedOpenAi;
        lock (CacheGate)
            cachedOpenAi = scopeKey is not null && scopeKey == cache.OpenAiScope ? cache.OpenAi : null;
        var sameWindow = scopeKey is not null && fallbackWindow is
                { AccountKeySource: "codex_account_id", LimitId: "codex", HasConflict: false }
            && fallbackWindow.AccountKey == account && KnownOpenAiPlan(fallbackWindow.Plan) == plan
            && fallbackWindow.WindowName == lead.WindowName && fallbackWindow.WindowMinutes == lead.WindowMinutes
            && SameOpenAiReset(fallbackWindow.ResetsAt, resetsAt)
            && !(fallbackWindow is { ObservedAt: { } read, ResetsAt: { } named, RemainingPercent: < 100, WindowMinutes: { } length }
                && resetsAt is { } newest && BeganAfter(read, named, newest, length));
        HeroOpenAiColumn Historical() => new(winLabel, null, null, null, "historical", null, null, [])
        {
            LastObservation = lead.AccountKey is not null && (sameWindow || cachedOpenAi is not null && fallbackWindow is null)
                ? new(observedAt, remPct.Value, ResetsAt: resetsAt) : null
        };
        if (lead.Waiting is not null || resetsAt is not { } liveReset || liveReset <= at) return Historical();

        // A verified peer can support a matched preview, not a persistent account mapping.
        // The per-model fit travels with its forecast; never look up a second, plan-wide ledger.
        // Nearby reset times can identify a historical observation even after its deadline.
        // Only a still-open forecast available at the time of this request can price the live reading.
        var liveFallback = sameWindow && fallbackWindow is { ObservedAt: { } seen, ResetsAt: { } end }
            && seen <= at && end > at && (fallbackWindow.FetchedAt is not { } fetched || fetched <= at);
        var capModels = (matched?.Capacity ?? (liveFallback ? fallbackCapacity : null))?.Models ?? [];
        var hasForecast = matched is not null || liveFallback && (fallbackCapacity is not null || openAiFit is not null);
        var perModel = weeklyPrimary && hasForecast ? openAiFit : null;
        // The scope names an account and a window, never a round. Saved figures were proven under the
        // reset they were read with: reuse them only while the live reset pairs with it and that reading
        // is not later than now. Across a reset only the forecast's own fit, which admits closed earlier
        // rounds itself, carries a model's price forward.
        bool CurrentRound(HeroOpenAiColumn? saved) =>
            saved is { ObservedAt: { } savedAt, ResetsAt: { } savedReset }
            && savedAt <= at && savedReset > at && SameOpenAiReset(savedReset, liveReset)
            && !(saved.RemainingPercent < 100 && BeganAfter(savedAt, savedReset, liveReset, lead.WindowMinutes ?? 0))
            && !OfficialOffers.Between("openai", lead.WindowMinutes ?? 0, savedAt, at);
        var roundCache = CurrentRound(cachedOpenAi) ? cachedOpenAi : null;
        var models = new List<HeroModelQuote>();

        foreach (var (id, label) in new[] { ("gpt-6.3-astra", "GPT-6.3 Astra"), ("gpt-6.2-sol", "GPT-6.2 Sol") })
        {
            if (perModel?.Ambiguous(id) == true) continue;
            bool isAstra = id == OpenAiAstra63;
            var rawMix = capModels.FirstOrDefault(x => string.Equals(x.ModelId, id, StringComparison.OrdinalIgnoreCase))?.HistoryMix;
            // A standard-tier composition is not the weekly per-model fit.
            var mix = !weeklyPrimary && rawMix is not null && rawMix.FullTokens.Value > 0m ? rawMix : null;
            var prev = hasForecast ? null : roundCache?.Models.FirstOrDefault(x => string.Equals(x.ModelId, id, StringComparison.OrdinalIgnoreCase));

            // A price and a round budget are an inseparable pair: the same
            // model can have a different API-to-plan ratio in another mix.
            var modelRoundUsd = isAstra ? perModel?.Astra63RoundUsd : perModel?.Sol62RoundUsd;
            var usdPerM = isAstra ? perModel?.Astra63UsdPerM : perModel?.Sol62UsdPerM;
            if (ModelEstimate(modelRoundUsd, usdPerM, remPct.Value) is { } priced)
            {
                models.Add(new(id, label, winLabel, priced.RemainingPercent, resetsAt, priced.RemainingTokens,
                    priced.FullTokens, priced.UsdPerMillion,
                    Math.Round(priced.ApiRefRoundUsd * (decimal)priced.RemainingPercent / 100m, 2), priced.ApiRefRoundUsd)
                    { Note = perModel?.Note(id) });
            }
            else if (prev is { RoundTokens: > 0, ApiRefRoundUsd: > 0 } && prev.UsdPerMillion > 0)
            {
                // Do not divide rounded display prices to reconstruct a saved token count.
                var ratio = (decimal)remPct.Value / 100m;
                models.Add(new(id, label, winLabel, remPct, resetsAt, SafeLong(prev.RoundTokens.Value * ratio),
                    prev.RoundTokens, prev.UsdPerMillion, Math.Round(prev.ApiRefRoundUsd.Value * ratio, 2), prev.ApiRefRoundUsd,
                    prev.WeightRatio) { Note = prev.Note });
            }
            else if (mix is not null)
            {
                // The composition-based fallback is a standard-tier estimate.
                // Its API price includes writes, which are part of fresh input.
                var fullTok = SafeLong(mix.FullTokens.Value);
                var remTok = matched is not null ? SafeLong(mix.RemainingTokens.Value)
                    : SafeLong(mix.FullTokens.Value * (decimal)remPct.Value / 100m);
                var price = mix.StandardApiUsdPerMillion;
                decimal? Dollars(long? tokens) => price is > 0 && tokens.HasValue
                    ? Math.Round(tokens.Value * price.Value / 1_000_000m, 2) : null;
                models.Add(new(id, label, winLabel, remPct, resetsAt, remTok, fullTok,
                    price is > 0 ? Math.Round(price.Value, 3) : null, Dollars(remTok), Dollars(fullTok)));
            }
            else if (prev is { RoundTokens: > 0 })
            {
                models.Add(new(id, label, winLabel, remPct, resetsAt,
                    SafeLong(prev.RoundTokens.Value * (decimal)remPct.Value / 100m), prev.RoundTokens, prev.UsdPerMillion)
                    { Note = prev.Note });
            }
        }

        if (aged && models.Count == 0) return Historical();

        // Weight = how many times faster a model drains the shared pool per API-equivalent dollar than gpt-6.3-astra.
        // Both sides are of one round, also where the two rows are not. Saved rows bring it with them.
        int astraIdx = models.FindIndex(q => string.Equals(q.ModelId, OpenAiAstra63, StringComparison.OrdinalIgnoreCase));
        int solIdx = models.FindIndex(q => string.Equals(q.ModelId, OpenAiSol62, StringComparison.OrdinalIgnoreCase));
        if (hasForecast && astraIdx >= 0 && solIdx >= 0
            && models[astraIdx].ApiRefRoundUsd is decimal astraRoundUsd && astraRoundUsd > 0m
            && models[solIdx].ApiRefRoundUsd is decimal solRoundUsd && solRoundUsd > 0m
            && (perModel is { } fit ? fit.SolWeight : astraRoundUsd / solRoundUsd) is { } weight)
        {
            models[astraIdx] = models[astraIdx] with { WeightRatio = 1.0m };
            models[solIdx] = models[solIdx] with { WeightRatio = Math.Round(weight, 2) };
        }

        // Column headline = gpt-6.3-astra's own round (else the first model with USD), never a blend of models.
        var headline = (astraIdx >= 0 && models[astraIdx].ApiRefRoundUsd.HasValue ? models[astraIdx] : null)
            ?? models.FirstOrDefault(q => q.ApiRefRoundUsd.HasValue);
        decimal? roundUsd = headline?.ApiRefRoundUsd;
        decimal? leftUsd = headline?.ApiRefLeftUsd;
        var built = new HeroOpenAiColumn(winLabel, remPct, observedAt, resetsAt,
            models.Count > 0 ? "calibrated" : "unavailable", leftUsd, roundUsd, [.. models])
        {
            Unpriced = perModel is null || astraIdx >= 0 && solIdx >= 0 ? null
                : new[] { OpenAiAstra63, OpenAiSol62 }.Where(id => !models.Exists(q => q.ModelId == id)).ToDictionary(id => id, _ => OpenAiTooLittle)
        };
        // Only a cold read may borrow a same-round result. A completed
        // forecast also supersedes old prices when it returns no quotes.
        if (!aged && lead.AccountKey is not null && scopeKey is not null && hasForecast && (models.Count > 0 || roundCache is { Models.Length: > 0 }))
        {
            lock (CacheGate)
            {
                var old = cache.OpenAi;
                // A new round with unchanged figures must still record its reset, or the next glance would
                // refuse figures this round has proven. Second-level jitter inside one round writes nothing.
                bool changed = old is null || cache.OpenAiScope != scopeKey
                    || !CurrentRound(old)
                    || old.ApiRefRoundUsd != built.ApiRefRoundUsd
                    || old.RemainingPercent != built.RemainingPercent
                    || old.Models.Length != built.Models.Length;
                if (!changed && old is not null)
                {
                    foreach (var builtModel in built.Models)
                    {
                        var oldModel = Array.Find(old.Models,
                            q => string.Equals(q.ModelId, builtModel.ModelId, StringComparison.OrdinalIgnoreCase));
                        if (oldModel is null
                            || oldModel.ApiRefRoundUsd != builtModel.ApiRefRoundUsd
                            || oldModel.UsdPerMillion != builtModel.UsdPerMillion
                            || oldModel.RoundTokens != builtModel.RoundTokens
                            || oldModel.Note != builtModel.Note)
                        {
                            changed = true;
                            break;
                        }
                    }
                }
                if (changed)
                {
                    cache.OpenAiScope = scopeKey;
                    cache.OpenAi = built;
                    dirty = true;
                }
            }
        }
        return built;

        static string FormatOpenAiWindowLabel(int? windowMinutes, string? windowName) =>
            windowName == "secondary" ? "次窗"
            : windowMinutes >= 10080 ? OpenAiWeeklyLabel
            : windowMinutes > 0 ? $"{windowMinutes / 60} 小时主窗"
            : "主窗";

        static bool IsWeeklyPrimary(int? windowMinutes, string? windowName) =>
            windowMinutes == 10080 && string.Equals(windowName, "primary", StringComparison.OrdinalIgnoreCase);
    }

    // ── OpenAI per-model separate calibration ─────────────────────────────────────────────────
    // Fit changes in the shared pool against each model's included units. Use
    // the same units for the evidence thresholds, independent of API promotions.
    // A model that one round cannot measure takes everything from the earlier one, and says so.
    internal static OpenAiPerModelCalibration FitOpenAiPerModelCalibration(
        IReadOnlyList<OpenAiQuotaJump> currentRoundJumps,
        IReadOnlyList<OpenAiQuotaJump> earlierRoundJumps,
        OpenAiPriceSample astra,
        OpenAiPriceSample sol,
        OpenAiPriceSample other = default) =>
        OrEarlier(FitOpenAiRound(currentRoundJumps, astra, sol, other), FitOpenAiRound(earlierRoundJumps, astra, sol, other), back: 1);

    // What one round says by itself. A price and a round budget are an inseparable pair.
    private static OpenAiPerModelCalibration FitOpenAiRound(IReadOnlyList<OpenAiQuotaJump> jumps,
        OpenAiPriceSample astra, OpenAiPriceSample sol, OpenAiPriceSample other)
    {
        var fit = FitHuber(jumps);
        var astraRound = HasModelEvidence(fit.Rows, j => j.Astra63Units, fit.Astra) ? astra.UsdFor(fit.Astra) : null;
        var solRound = HasModelEvidence(fit.Rows, j => j.Sol62Units, fit.Sol) ? sol.UsdFor(fit.Sol) : null;
        return new(astraRound, solRound, other.UsdFor(fit.Other),
            astraRound is null ? null : astra.UsdPerMillion, solRound is null ? null : sol.UsdPerMillion)
        {
            AstraAmbiguous = astraRound is null && fit.AstraAmbiguous,
            SolAmbiguous = solRound is null && fit.SolAmbiguous,
            SolWeight = astraRound / solRound
        };
    }

    private static OpenAiPerModelCalibration OrEarlier(OpenAiPerModelCalibration own, OpenAiPerModelCalibration earlier, int back)
    {
        var (astra, sol) = (own.Astra63RoundUsd is null && earlier.Astra63RoundUsd is not null,
            own.Sol62RoundUsd is null && earlier.Sol62RoundUsd is not null);
        return new(astra ? earlier.Astra63RoundUsd : own.Astra63RoundUsd, sol ? earlier.Sol62RoundUsd : own.Sol62RoundUsd,
            own.OtherRoundUsd, astra ? earlier.Astra63UsdPerM : own.Astra63UsdPerM,
            sol ? earlier.Sol62UsdPerM : own.Sol62UsdPerM)
        {
            AstraAmbiguous = !astra && own.Astra63RoundUsd is null && (own.AstraAmbiguous || earlier.AstraAmbiguous),
            SolAmbiguous = !sol && own.Sol62RoundUsd is null && (own.SolAmbiguous || earlier.SolAmbiguous),
            AstraBack = astra ? Math.Max(back, earlier.AstraBack) : own.AstraBack,
            SolBack = sol ? Math.Max(back, earlier.SolBack) : own.SolBack,
            AstraEnd = astra ? earlier.AstraEnd : own.AstraEnd,
            SolEnd = sol ? earlier.SolEnd : own.SolEnd,
            SolWeight = sol ? earlier.SolWeight : own.SolWeight
        };
    }

    // The evidence for one model, counted over intervals in which it was called itself: five of them and 1,000 units,
    // with either 2,000 units or a visible share in three. Its own calls must also have moved the meter by a whole
    // step besides the largest interval. One big debit next to a few trace calls is a single observation.
    private static bool HasModelEvidence(IReadOnlyList<OpenAiQuotaJump> jumps, Func<OpenAiQuotaJump, decimal> units,
        decimal? round)
    {
        if (round is not > 0m) return false;
        int usable = 0, shareJumps = 0;
        decimal sum = 0m;
        double steps = 0, largest = 0;
        foreach (var j in jumps)
        {
            var total = j.Astra63Units + j.Sol62Units + j.OtherUnits;
            var own = units(j);
            if (!(j.DeltaPoints > 0) || !double.IsFinite(j.DeltaPoints) || own <= 0m) continue;
            usable++;
            sum += own;
            if (own >= 0.15m * total) shareJumps++;
            var moved = (double)(own * 100m / round.Value) / j.MeterStep;
            steps += moved;
            largest = Math.Max(largest, moved);
        }
        return usable >= 5 && sum >= LeastModelUnits && (sum >= 2_000m || shareJumps >= 3) && steps - largest >= 1;
    }

    // Rows: the intervals in which these were measured.
    private readonly record struct OpenAiUnitFit(decimal? Astra, decimal? Sol, decimal? Other,
        bool AstraAmbiguous, bool SolAmbiguous, IReadOnlyList<OpenAiQuotaJump> Rows);

    // Huber IRLS over the active spend columns (0 = gpt-6.3-astra, 1 = gpt-6.2-sol, 2 = other priced models).
    // A whole round in plan units is 100 / beta. Convert to USD only after the fit.
    private static OpenAiUnitFit FitHuber(
        IReadOnlyList<OpenAiQuotaJump> jumps)
    {
        var rows = new List<OpenAiQuotaJump>(jumps.Count);
        foreach (var j in jumps)
        {
            if (j.DeltaPoints > 0 && double.IsFinite(j.DeltaPoints) && j.Astra63Units + j.Sol62Units + j.OtherUnits > 0m)
                rows.Add(j);
        }
        if (rows.Count == 0) return default;

        var columnTotals = new decimal[3];
        foreach (var j in rows)
        {
            columnTotals[0] += j.Astra63Units;
            columnTotals[1] += j.Sol62Units;
            columnTotals[2] += j.OtherUnits;
        }
        var active = new List<int>(3);
        for (int c = 0; c < 3; c++)
        {
            if (columnTotals[c] > 0m) active.Add(c);
        }
        if (active.Count == 0) return default;

        int n = rows.Count, k = active.Count;
        var x = new double[n, k];
        var y = new double[n];
        var weight = new double[n];
        for (int i = 0; i < n; i++)
        {
            var j = rows[i];
            for (int p = 0; p < k; p++)
                x[i, p] = (double)(active[p] switch { 0 => j.Astra63Units, 1 => j.Sol62Units, _ => j.OtherUnits });
            y[i] = j.DeltaPoints;
            weight[i] = 1.0;
        }

        const double huberDelta = 0.35;  // percentage points
        var beta = new double[k];
        var identified = new bool[k];
        for (int iter = 0; iter < 8; iter++)
        {
            var normal = new double[k, k + 1];
            for (int i = 0; i < n; i++)
            {
                for (int p = 0; p < k; p++)
                {
                    double wx = weight[i] * x[i, p];
                    for (int q = 0; q < k; q++) normal[p, q] += wx * x[i, q];
                    normal[p, k] += wx * y[i];
                }
            }
            SolveIdentifiable(normal, beta, identified, n);

            for (int i = 0; i < n; i++)
            {
                double pred = 0;
                for (int p = 0; p < k; p++) pred += beta[p] * x[i, p];
                double res = Math.Abs(y[i] - pred);
                weight[i] = res <= huberDelta ? 1.0 : huberDelta / res;
            }
        }
        // A negative debit would offset another model's spend. Such a model has
        // no figure, and the intervals with its calls measure nothing. A few
        // calls of it must not take the figure of a model that has many others.
        if (Enumerable.Range(0, k).Any(q => identified[q] && !(beta[q] > 0)))
        {
            var rest = FitHuber(rows.Where((_, i) => !Enumerable.Range(0, k)
                .Any(q => identified[q] && !(beta[q] > 0) && x[i, q] > 0)).ToArray());
            return rest with
            {
                AstraAmbiguous = rest.Astra is null && columnTotals[0] > 0m,
                SolAmbiguous = rest.Sol is null && columnTotals[1] > 0m
            };
        }
        var units = new decimal?[3];
        for (int p = 0; p < k; p++)
        {
            if (!identified[p]) continue;
            if (k > 1 && !MeterSeparates(rows, x, weight, p, beta[p]))
            {
                identified[p] = false;
                continue;
            }
            var round = 100.0 / beta[p];
            if (double.IsFinite(round) && round is >= 5_000 and <= 375_000)
                units[active[p]] = (decimal)round;
        }
        bool Ambiguous(int bucket)
        {
            var index = active.IndexOf(bucket);
            return index >= 0 && !identified[index];
        }
        return new(units[0], units[1], units[2], Ambiguous(0), Ambiguous(1), rows);
    }

    // Project this model's units on its peers. If the remaining effect
    // never spans one reported increment, changing the other rates can
    // explain the same meter at its available precision. A gap starts a
    // fresh span; never add evidence across a reset or an unobserved debit.
    private static bool MeterSeparates(IReadOnlyList<OpenAiQuotaJump> rows,
        double[,] x, double[] weight, int model, double rate)
    {
        int peers = x.GetLength(1) - 1;
        int Column(int i) => i < model ? i : i + 1;
        var gram = new double[peers, peers + 1];
        for (int i = 0; i < rows.Count; i++)
            for (int p = 0; p < peers; p++)
            {
                var w = weight[i] * x[i, Column(p)];
                for (int q = 0; q < peers; q++) gram[p, q] += w * x[i, Column(q)];
                gram[p, peers] += w * x[i, model];
            }
        var factors = new double[peers];
        SolveIdentifiable(gram, factors, new bool[peers], rows.Count);
        double effect = 0, low = 0, high = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (i == 0 || row.From is { } from && from != rows[i - 1].At)
            {
                effect = 0;
                low = -row.MeterStep / 2;
                high = row.MeterStep / 2;
            }
            double excess = x[i, model];
            for (int p = 0; p < peers; p++) excess -= factors[p] * x[i, Column(p)];
            effect += excess * rate;
            low = Math.Max(low, effect - row.MeterStep / 2);
            high = Math.Min(high, effect + row.MeterStep / 2);
            if (low > high) return true;
        }
        return false;
    }

    // At most three columns. If two models always occur in the same ratio,
    // the observed jumps constrain their sum but not their individual rates.
    // Reduce the scaled normal equations, keeping independently determined
    // coefficients even when other columns are dependent. Free variables
    // can be zero for computing residuals but cannot support a model quote.
    private static void SolveIdentifiable(double[,] a, double[] beta, bool[] identified, int observations)
    {
        int k = beta.Length;
        Span<double> scale = stackalloc double[k];
        Span<int> row = stackalloc int[k];
        row.Fill(-1);
        Array.Clear(beta);
        for (int p = 0; p < k; p++) scale[p] = Math.Sqrt(a[p, p]);
        for (int p = 0; p < k; p++)
        {
            for (int q = 0; q < k; q++) a[p, q] /= scale[p] * scale[q];
            a[p, k] /= scale[p];
        }
        // Accumulated double-precision roundoff, not a quota or price cutoff.
        var tolerance = 16 * Math.ScaleB(1.0, -52) * observations;
        int rank = 0;
        for (int col = 0; col < k; col++)
        {
            int pivot = rank;
            for (int r = rank + 1; r < k; r++)
                if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;
            if (Math.Abs(a[pivot, col]) <= tolerance) continue;
            if (pivot != rank)
                for (int c = 0; c <= k; c++) (a[rank, c], a[pivot, c]) = (a[pivot, c], a[rank, c]);
            double divisor = a[rank, col];
            for (int c = 0; c <= k; c++) a[rank, c] /= divisor;
            for (int r = 0; r < k; r++)
            {
                if (r == rank) continue;
                double factor = a[r, col];
                for (int c = 0; c <= k; c++) a[r, c] -= factor * a[rank, c];
            }
            row[col] = rank++;
        }
        for (int p = 0; p < k; p++)
        {
            identified[p] = row[p] >= 0;
            if (!identified[p]) continue;
            beta[p] = a[row[p], k] / scale[p];
            for (int q = 0; q < k; q++)
                if (row[q] < 0 && Math.Abs(a[row[p], q]) > tolerance) identified[p] = false;
        }
    }

    // Round only for presentation, after deriving both token counts from
    // the same unrounded price. Both the dashboard and provider call this.
    private static MeteredTokenEstimate? ModelEstimate(decimal? whole, decimal? unit, double percent)
    {
        if (whole is not > 0 || unit is not > 0 || percent is not (>= 0 and <= 100)) return null;
        var rate = Math.Round(unit.Value, 3);
        if (rate <= 0) return null;
        var full = SafeLong(whole.Value / unit.Value * 1_000_000m);
        var left = SafeLong(whole.Value * (decimal)percent / 100m / unit.Value * 1_000_000m);
        return full is > 0 && left is not null
            ? new(full.Value, left.Value, percent, Math.Round(whole.Value, 2), rate) : null;
    }

    internal static CodexCapacity WithModelEstimates(CodexCapacity capacity, ForecastWindow window,
        OpenAiPerModelCalibration fit, DateTimeOffset at)
    {
        if (window is not { AccountKeySource: "codex_account_id", LimitId: "codex", HasConflict: false,
            WindowKey: not null, WindowName: "primary", WindowMinutes: 10080, Freshness.State: "fresh",
            Phase: "active" or "credits" or "exhausted", RemainingPercent: >= 0 and <= 100, ObservedAt: { } observed,
            ResetsAt: { } reset } || observed > at || at - observed >= QuotaForecastV2Service.ReadingLifetime
            || reset <= at || window.AccountKey == "local" || string.IsNullOrWhiteSpace(window.AccountKey)) return capacity;
        fit = fit.InForce(at);
        var remaining = OpenAiTenths(window.RemainingPercent.Value);
        var notes = new List<string>();
        CodexCapacityModel Project(CodexCapacityModel model)
        {
            if (fit.Ambiguous(model.ModelId)) return model with { Metered = null };
            var quote = model.ModelId switch
            {
                OpenAiAstra63 => ModelEstimate(fit.Astra63RoundUsd, fit.Astra63UsdPerM, remaining),
                OpenAiSol62 => ModelEstimate(fit.Sol62RoundUsd, fit.Sol62UsdPerM, remaining),
                _ => null
            };
            if (quote is null) return model;
            var note = fit.Note(model.ModelId);
            if (note is not null) notes.Add($" {(model.ModelId == OpenAiAstra63 ? "Astra" : "Sol")} 的整轮和单价：{note}。");
            return model with { Metered = quote with { Note = note,
                WeightRatio = model.ModelId == OpenAiSol62 && fit.SolWeight is { } weight ? Math.Round(weight, 2) : null } };
        }
        var models = capacity.Models.Select(Project).ToArray();
        return capacity with { Models = models, BasisText = capacity.BasisText + string.Concat(notes) };
    }

    // Same half-up display as the browser, after removing subtraction noise.
    private static double OpenAiTenths(double value) =>
        (double)Math.Round((decimal)value, 1, MidpointRounding.AwayFromZero);

    private static string? KnownOpenAiPlan(string? plan) =>
        string.IsNullOrWhiteSpace(plan) || string.Equals(plan.Trim(), "unknown", StringComparison.OrdinalIgnoreCase)
            ? null
            : plan.Trim().ToLowerInvariant();

    private static bool SameOpenAiReset(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } ra ? b is { } rb && (ra - rb).Duration() <= OpenAiSameResetTolerance : b is null;

    // Two rounds can end within the tolerance of each other when the meter is reset soon after the first began. But a window
    // that began after a reading was taken is not the one that it names. Sessions name the old one for some minutes more.
    private static bool BeganAfter(DateTimeOffset read, DateTimeOffset named, DateTimeOffset reset, int minutes) =>
        reset - named > TimeSpan.FromMinutes(1) && reset.AddMinutes(-minutes) >= read.AddMinutes(-5);

    // Whose rounds they are and what a call costs in them. Null for a window whose models get no figures.
    internal static OpenAiRounds? RoundsOf(ForecastWindow window, DateTimeOffset at) =>
        window is { AccountKeySource: "codex_account_id", HasConflict: false, LimitId: "codex", WindowName: "primary",
                WindowMinutes: 10080, ResetsAt: { } target } && target > at && window.AccountKey != "local"
            && !string.IsNullOrWhiteSpace(window.AccountKey) && KnownOpenAiPlan(window.Plan) is { } plan
            ? new(window.AccountKey, plan, CodexRateLedger.IntroductoryUltra(at)) : null;

    // Use the forecast's deduplicated, as-of event pairs, never the plan as an identity.
    // A gap or unknown call makes the affected interval unusable for a price fit, but
    // never removes usage from the ledger or hides the official percentage.
    // A round that is over is measured whole or not at all. A service that runs on reads only the rows from a time on
    // again. What they no longer hold from its beginning keeps the figures it had while they did (known).
    internal static OpenAiPerModelCalibration? ComputeOpenAiPerModelCalibration(ForecastInput input, ForecastWindow window,
        DateTimeOffset at, DateTimeOffset? from = null, ConcurrentDictionary<OpenAiRounds, OpenAiPerModelCalibration>? known = null)
    {
        if (RoundsOf(window, at) is not { } rounds || window.ResetsAt is not { } target) return null;
        var (owner, plan, _) = rounds;
        var since = from ?? DateTimeOffset.MinValue;
        var gaps = input.Gaps.Where(t => t >= since && t <= at).ToList();
        var readings = input.Readings.Where(r => r.HasNativeAccountId && r.Account == owner
            && r.Limit == "codex" && r.Window == "primary" && r.Minutes == 10080
            && r.At >= since && r.At <= at && r.Fetched <= at && !(r.AvailableAt > at)).OrderBy(r => r.At).ToArray();
        var cycles = OpenAiCycles(readings, plan, gaps);
        var calls = new List<ForecastCall>(Math.Min(input.Calls.Count, readings.Length));
        bool inOrder = true;
        foreach (var c in input.Calls)
        {
            if (c.Limit != "codex" || c.At < since || c.At > at || c.AvailableAt > at || c.Tokens <= 0) continue;
            if (c.HasNativeAccountId && c.Account is not null && c.Account != owner) continue;
            if (calls.Count > 0 && c.At < calls[^1].At) inOrder = false;
            calls.Add(c);
        }
        if (!inOrder) calls.Sort((a, b) => a.At.CompareTo(b.At));
        gaps.Sort();

        var offers = OpenAiOffers(cycles, calls, gaps, readings, plan, at);
        // The round on screen, or none if no reading of its window can be used yet. Then only earlier ones can speak.
        int last = -1;
        for (int i = cycles.Count - 1; i >= 0; i--)
            if (Near(cycles[i], target) && (last < 0 || Off(cycles[i], target) < Off(cycles[last], target))) last = i;
        var own = last >= 0;
        if (!own) last = cycles.FindLastIndex(c => c.MaxReset < target);
        while (last >= 0 && last + 1 < cycles.Count && cycles[last + 1].Round == cycles[last].Round) last++;
        OpenAiPerModelCalibration result = default, earlier = default;
        if (own)
        {
            result = MeasureOpenAiRound(cycles, First(last), last, calls, gaps, readings, plan, at, known: null, offers.Metered);
            last = First(last) - 1;
        }
        var before = last >= 0 ? cycles[last].MaxReset : (DateTimeOffset?)null;
        // The whole ledger is read seldom. Then the latest figures of both models are looked for, wanted now or not.
        for (int back = 1; last >= 0; back = 2)
        {
            var have = from is null ? earlier : OrEarlier(result, earlier, back: 0);
            if (have is { Astra63RoundUsd: not null, Sol62RoundUsd: not null } || !Whole(First(last))) break;
            var alone = MeasureOpenAiRound(cycles, First(last), last, calls, gaps, readings, plan, at, have, offers.Metered);
            earlier = OrEarlier(earlier, alone with { AstraAmbiguous = false, SolAmbiguous = false,
                AstraEnd = cycles[last].MaxReset, SolEnd = cycles[last].MaxReset }, back);
            last = First(last) - 1;
        }
        // What was measured before an offer was known to hold is of another measure.
        if (from is not null && known?.GetValueOrDefault(rounds) is { } past && (past.Offers ?? []).SequenceEqual(offers.Stated))
            earlier = OrEarlier(earlier, past with { AstraBack = Back(past.AstraEnd, past.AstraBack), SolBack = Back(past.SolEnd, past.SolBack) }, back: 0);
        if (known is not null) known[rounds] = offers.Stated.Length == 0 ? earlier : earlier with { Offers = offers.Stated };
        if (cycles.Count == 0 && earlier == default) return null;
        var fit = OrEarlier(result, earlier, back: 0);
        if (offers.Stated.Length != 0) fit = fit with { Offers = offers.Stated };
        return fit with { PossibleOffLedgerAt = OffLedgerAt(input, window, fit, at) };

        int First(int index)
        {
            while (index > 0 && cycles[index - 1].Round == cycles[index].Round) index--;
            return index;
        }

        int Back(DateTimeOffset? end, int then) => before is null ? then : SameOpenAiReset(end, before) ? 1 : 2;

        // The rows hold the round before it as well, or a moment when nothing was used, or they begin long before it.
        // The end of a window can be restated by days, so the one it names is no proof that it began after the first row.
        bool Whole(int first) => from is null || cycles[first] is var c && c.MinReset.AddDays(-7) >= from
            && (first > 0 || c.Steps is [(_, 0), ..] || c.FirstAt >= from.Value.AddDays(1));
    }

    // This is an explanation of a recent change, never an input to the estimate. Only
    // the weekly Codex meter has evidence for this threshold and these model ratios.
    internal static DateTimeOffset? OffLedgerAt(ForecastInput input, ForecastWindow window,
        OpenAiPerModelCalibration fit, DateTimeOffset now)
    {
        if (RoundsOf(window, now) is not { } owner || owner.Plan is not ("pro" or "plus")
            || window is not { Phase: "active", Freshness.State: "fresh", WindowKey: not null,
                ResetsAt: { } reset, ObservedAt: { } observed, UsedPercent: > 0 and < 100 }
            || observed > now || window.FetchedAt is null || window.FetchedAt > now
            || now - observed >= QuotaForecastV2Service.ReadingLifetime
            || fit.Astra63RoundUsd is not > 0 || fit.AstraAmbiguous) return null;

        var since = now.AddHours(-4);
        var readings = input.Readings.Where(r => r.At >= since && r.At <= now && r.Limit == "codex"
            && r.Window == "primary" && r.Minutes == 10080).OrderBy(r => r.At).ToArray();
        var gaps = input.Gaps.Where(t => t >= since && t <= now).ToList();
        foreach (var r in readings)
            if (!r.HasNativeAccountId || r.Account != owner.Account || r.Plan != owner.Plan || r.ConfirmedReset
                || r.Step is not (null or 1) || (r.Reset - reset).Duration() > TimeSpan.FromMinutes(3)
                || r.AvailableAt > now || r.Fetched > now || r.Source is not ("codex_app_server" or "codex_rollout"))
                gaps.Add(r.At);
        // A session can echo a previous plateau as the next poll arrives. Only
        // discard a single late echo bracketed by direct, agreeing polls. A
        // simultaneous disagreement, a fall in the polls or a reset is a gap.
        var cycles = OpenAiCycles(readings.Where((r, i) => !LateEcho(i, r)).ToArray(), owner.Plan, gaps);
        if (cycles.Count == 0 || cycles[^1] is not { Until: null, FullAt: null } round || !Near(round, reset)
            || round.LastAt != observed || round.Steps.Count < 2 || round.Steps[^1].Used != window.UsedPercent) return null;
        var steps = round.Steps;
        var after = gaps.Count == 0 ? DateTimeOffset.MinValue : gaps.Max();
        if (input.Unanchored is { } lost && lost.At > after && lost.At <= now) after = lost.At;

        // Compare the same baseline twice. Count even calls after the last tick:
        // a local response settling on a flat meter can erase the entire difference.
        var calls = input.Calls.Where(c => c.At >= since && c.At <= now && c.Limit == "codex").OrderBy(c => c.At).ToArray();
        var debit = new decimal[calls.Length + 1];
        for (int i = 0; i < calls.Length; i++)
        {
            var c = calls[i];
            if (Points(c) is { } points) debit[i + 1] = debit[i] + points;
            else if (c.At > after) after = c.At;
        }

        // 'start' and 'end' index meter steps, the other cursors index calls.
        // Do not carry an old discrepancy past three hours or a later settlement.
        int start = 0, end = 0, first = 0, last = 0, held = 0, reading = 0;
        for (int i = 1; i < steps.Count; i++)
        {
            var (at, used) = steps[i];
            var confirm = at.AddMinutes(30);
            if (confirm > observed) break;
            if (at < now.AddHours(-3) || at.AddHours(-1) <= after) continue;
            while (reading + 1 < readings.Length && readings[reading + 1].At <= at.AddHours(-1)) reading++;
            if (at.AddHours(-1) - readings[reading].At >= QuotaForecastV2Service.ReadingLifetime) continue;
            while (steps[start + 1].At <= at.AddHours(-1)) start++;
            var (from, level) = steps[start];
            if (from <= after || from > at.AddHours(-1) || level <= 0 || used - level < 2
                || fit.Offers?.Any(o => OfficialOffers.Unsettled(o, from, confirm)) == true) continue;
            while (end + 1 < steps.Count && steps[end + 1].At <= confirm) end++;
            while (first < calls.Length && calls[first].At <= from) first++;
            while (last < calls.Length && calls[last].At <= at) last++;
            while (held < calls.Length && calls[held].At <= confirm) held++;
            if ((decimal)(used - level) - (debit[last] - debit[first]) >= 2m
                && (decimal)(steps[end].Used - level) - (debit[held] - debit[first]) >= 2m
                && (decimal)(steps[^1].Used - level) - (debit[^1] - debit[first]) >= 2m) return at;
        }
        return null;

        bool LateEcho(int i, ForecastReading r)
        {
            if (r.Source != "codex_rollout" || r.Break || r.ClockAmbiguous || r.Session is null || i == 0
                || i + 1 >= readings.Length || readings[i + 1].Source != "codex_app_server") return false;
            var next = readings[i + 1];
            var prev = readings[i - 1];
            if (prev.At >= r.At || r.At >= next.At || r.Reset != next.Reset || r.Used < 0
                || prev.Used - r.Used is <= 0 or > 2 || next.Used - prev.Used is < 0 or > 1) return false;
            // Other sessions can repeat the preceding poll. This one must not
            // have seen that higher value, and the low value must be a known one.
            var poll = false;
            for (int j = i - 1; j >= 0 && next.At - readings[j].At <= TimeSpan.FromMinutes(5); j--)
            {
                var row = readings[j];
                if (row.Reset != r.Reset) return false;
                if (poll && row.Used == r.Used) return true;
                if (poll) continue;
                if (row.Used != prev.Used || row.Session == r.Session || next.At - row.At > TimeSpan.FromMinutes(2)) return false;
                poll = row.Source == "codex_app_server";
            }
            return false;
        }

        decimal? Points(ForecastCall c)
        {
            // A fully priced response without a meter receipt can only reduce
            // the discrepancy. Charge it all locally, never infer an owner.
            var unpaired = !c.HasNativeAccountId && c.Account is null && c.PairedReset is null;
            if (!unpaired && (!c.HasNativeAccountId || c.Account != owner.Account || c.PairedReset is not { } named
                    || (named - reset).Duration() > TimeSpan.FromMinutes(3) || !Near(round, named))
                || c.AvailableAt > now || c.Tokens <= 0 || c.Reasoning < 0 || c.Reasoning > c.Output
                || c.Input + c.Output != c.Tokens) return null;
            var price = CodexRateLedger.Quote(c.Model, c.At, owner.Plan, c.Tier);
            var usd = price.ApiEquivalent(c.Input, c.Cached, c.CacheWrite, c.Output);
            var budget = c.Model switch
            {
                OpenAiAstra63 => fit.Astra63RoundUsd,
                OpenAiSol62 when !fit.SolAmbiguous => fit.Sol62RoundUsd,
                "gpt-6.2-astra" => fit.Astra63RoundUsd / 3,
                _ => null
            };
            return usd > 0 && budget > 0 && price.IncludedMultiplier == price.ApiMultiplier
                ? usd * 100 / budget / OfficialOffers.Factor(fit.Offers, c.At) : null;
        }
    }

    private static TimeSpan Off(OpenAiQuotaCycle c, DateTimeOffset reset) =>
        reset < c.MinReset ? c.MinReset - reset : reset > c.MaxReset ? reset - c.MaxReset : TimeSpan.Zero;

    // One tolerance in all, centred on the resets that the readings of a cycle name. Whatever is this near to it is also
    // within one tolerance of everything else that is, so two calls that contradict each other can never both be in.
    private static bool Near(OpenAiQuotaCycle c, DateTimeOffset reset) =>
        2 * Off(c, reset) <= OpenAiSameResetTolerance - (c.MaxReset - c.MinReset);

    // One round by itself. A call is part of it if its own reading names this window and no other one as closely, taken
    // before a later window was seen and before the first 100%, after which paid calls look the same. Its price counts
    // whether or not the meter could be read around it: leaving out the calls between two steps would select unusual ones.
    // The meter is measured only in intervals between two steps in which every call is of this kind, and not from 0%: it
    // rounds to the nearest percent, so the first one is reached with half of what every other one takes.
    // An earlier round is asked for the models that are not known yet, if it had enough of them.
    private static OpenAiPerModelCalibration MeasureOpenAiRound(List<OpenAiQuotaCycle> cycles, int first, int last,
        List<ForecastCall> calls, List<DateTimeOffset> gaps, ForecastReading[] readings, string plan, DateTimeOffset at,
        OpenAiPerModelCalibration? known, IReadOnlyList<OfficialOffer>? offers = null, List<OpenAiQuotaJump>? seen = null)
    {
        var opened = cycles[first].MinReset.AddDays(-7);
        if (cycles[first].FirstAt < opened) opened = cycles[first].FirstAt;
        var after = cycles[first].After;
        var until = last + 1 < cycles.Count ? cycles[last + 1].FirstAt : cycles[last].Until ?? DateTimeOffset.MaxValue;
        var full = DateTimeOffset.MaxValue;
        for (int i = first; i <= last; i++) if (cycles[i].FullAt < full) full = cycles[i].FullAt!.Value;
        int next = Later(calls.Count, i => calls[i].At >= opened);
        if (known is { } so && !(so.Astra63RoundUsd is null && Enough(OpenAiAstra63)) && !(so.Sol62RoundUsd is null && Enough(OpenAiSol62)))
            return default;
        int gap = Later(gaps.Count, i => gaps[i] >= opened), meter = Later(readings.Length, i => readings[i].At >= opened);
        var mix = new OpenAiPriceSample[3];
        var interval = new decimal[3];
        var jumps = new List<OpenAiQuotaJump>();
        for (int i = first; i <= last; i++)
        {
            var steps = cycles[i].Steps;
            for (int k = 1; k < steps.Count; k++)
            {
                var (fromAt, fromUsed) = steps[k - 1];
                var (toAt, toUsed) = steps[k];
                for (; next < calls.Count && calls[next].At <= fromAt; next++) Take(calls[next]);
                Array.Clear(interval);
                var whole = true;
                for (; next < calls.Count && calls[next].At <= toAt; next++)
                    if (Take(calls[next]) is { } taken) interval[taken.Bucket] += taken.Units;
                    else whole = false;
                while (gap < gaps.Count && gaps[gap] <= fromAt) gap++;
                if (!whole || !(fromUsed > 0) || gap < gaps.Count && gaps[gap] <= toAt || interval[0] + interval[1] + interval[2] <= 0m
                    || offers?.Any(o => OfficialOffers.Unsettled(o, fromAt, toAt)) == true) continue;
                jumps.Add(new(toUsed - fromUsed, interval[0], interval[1], interval[2],
                    toAt, fromAt, Math.Max(Resolution(fromAt), Resolution(toAt))));
            }
        }
        for (; next < calls.Count && calls[next].At < until; next++) Take(calls[next]);
        if (seen is not null)
        {
            seen.AddRange(jumps);
            return default;
        }
        return FitOpenAiRound(jumps, mix[0], mix[1], mix[2]);

        bool Enough(string model)
        {
            var sum = 0m;
            for (int i = next; i < calls.Count && calls[i].At < until && sum < LeastModelUnits; i++)
                if (calls[i] is var c && string.Equals(c.Model, model, StringComparison.OrdinalIgnoreCase))
                    sum += CodexRateLedger.Quote(c.Model, c.At, plan, c.Tier).Included(c.Input, c.Cached, c.Output) ?? 0m;
            return sum >= LeastModelUnits;
        }

        (int Bucket, decimal Units)? Take(ForecastCall c)
        {
            // Historical debits retain their original tariff. A projection
            // prices that composition at the API schedule effective today.
            if (!c.HasNativeAccountId || c.Account is null || c.PairedReset is not { } reset || c.At <= after || c.At >= until
                || c.Reasoning < 0 || c.Reasoning > c.Output || c.Input + c.Output != c.Tokens || !Names(reset)) return null;
            var quote = CodexRateLedger.Quote(c.Model, c.At, plan, c.Tier);
            var api = CodexRateLedger.IntroductoryUltra(c.At) != CodexRateLedger.IntroductoryUltra(at)
                ? CodexRateLedger.Quote(c.Model, at, plan, c.Tier) : quote;
            if (quote.Included(c.Input, c.Cached, c.Output) is not decimal units || units <= 0
                || api.ApiEquivalent(c.Input, c.Cached, c.CacheWrite, c.Output) is not decimal usd || usd <= 0) return null;
            int bucket = string.Equals(c.Model, OpenAiAstra63, StringComparison.OrdinalIgnoreCase) ? 0
                : string.Equals(c.Model, OpenAiSol62, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
            if (c.At < full) mix[bucket] = mix[bucket].Add(units, usd, c.Tokens);
            return (bucket, units / OfficialOffers.Factor(offers, c.At));
        }

        bool Names(DateTimeOffset reset)
        {
            // A call can be known before the reading that came with it. If its window began after the last reading of
            // this round, it is of the next one, however close the two ends are.
            var end = cycles[last];
            if (reset - end.MaxReset > end.MaxReset - end.MinReset && BeganAfter(end.LastAt, end.MaxReset, reset, 10080)) return false;
            var off = TimeSpan.MaxValue;
            for (int i = first; i <= last; i++) if (Near(cycles[i], reset) && Off(cycles[i], reset) < off) off = Off(cycles[i], reset);
            return off < TimeSpan.MaxValue && !(first > 0 && Off(cycles[first - 1], reset) < off)
                && !(last + 1 < cycles.Count && Off(cycles[last + 1], reset) < off);
        }

        double Resolution(DateTimeOffset time)
        {
            while (meter < readings.Length && readings[meter].At < time) meter++;
            var step = 0d;
            for (int i = meter; i < readings.Length && readings[i].At == time; i++)
                step = Math.Max(step, (double)(QuotaFallBoundary.Cell.From(readings[i])?.Step ?? 1m));
            return step > 0 ? step : 1;
        }

        // The first index of an ordered list from which on the condition holds.
        static int Later(int count, Func<int, bool> holds)
        {
            int low = 0;
            while (low < count)
            {
                int middle = (low + count) / 2;
                if (holds(middle)) count = middle;
                else low = middle + 1;
            }
            return low;
        }
    }

    private static async Task<(HeroAnthropicColumn Column, bool Dirty)> BuildAnthropicAsync(
        DateTimeOffset at,
        ClaudeCodeStore? store,
        ClaudeCodeCollectorStatus? status,
        ClaudeQuotaSignalCollector? signals,
        PersistedHeroCache cache,
        CancellationToken token)
    {
        bool dirty = false;
        if (store is null) return (new([]), false);
        var view = await ClaudeSchemeBService.ProjectAsync(store, status, signals, at, token,
            overviewDays: 1, includeHistory: false);
        var result = new List<HeroAnthropicAccount>();
        Dictionary<string, ModelRates>? rates = null;
        static string AccountPrefix(string key) => key.Length >= 10 ? key[..10] : key;

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await db.OpenAsync(token);
        await SqliteSession.ConfigureReadOnlyAsync(db, token);

        var saved = new List<(string Key, string Account, string Scope, string Window, double Percent)>();
        foreach (var account in view.Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.AccountKey) || string.IsNullOrWhiteSpace(account.ScopeKey))
                continue;
            var acct10 = AccountPrefix(account.AccountKey);
            HeroAnthropicAccount? cachedAcct;
            DateTimeOffset cachedAt;
            lock (CacheGate)
            {
                cachedAcct = cache.AnthropicScopes.GetValueOrDefault(account.Slot) == account.ScopeKey
                    ? cache.AnthropicBySlot.GetValueOrDefault(account.Slot) : null;
                // An older file does not say it. Then it was not before the reading.
                cachedAt = cache.AnthropicMadeAt.TryGetValue(account.Slot, out var made) ? made : cachedAcct?.ObservedAt ?? at;
            }
            // An old reading is worth what it was when it was read, until its round is over.
            var activePool = SelectClaudeWindow(account.Pools, at) ?? SelectClaudeWindow(account.Pools, at, old: true);
            if (activePool is null)
            {
                // A reset says nothing about post-reset usage. Retain the
                // dated old observation, never a made-up 100% or an old quote.
                var last = cachedAcct is { ObservedAt: { } prior, RemainingPercent: { } pct }
                    && prior <= at ? new HeroLastObservation(prior, pct, cachedAcct.WindowScope, cachedAcct.ResetsAt) : null;
                lock (CacheGate)
                {
                    if (cache.ClaudeLatest.TryGetValue(account.Slot, out var recent)
                        && recent.Scope == account.ScopeKey && recent.Last.ObservedAt <= at
                        && (last is null || recent.Last.ObservedAt > last.ObservedAt))
                        last = recent.Last;
                }
                last = LatestClaudeObservation(account.Pools, at, last);
                result.Add(new HeroAnthropicAccount(account.Slot, "", "", null, null, null, null, null, [])
                    { LastObservation = last, Offer = ClaudeOfferNow(db.DataSource, account.ScopeKey, at) });
                continue;
            }
            var scope = activePool.Scope;
            var obsAt = activePool.ObservedAt;
            var resetAt = activePool.ResetAt;
            var winLabel = scope == "five_hour" ? "5 小时" : "7 天周窗";
            var pctVal = activePool.RemainingPercent ?? (double)(100m - (decimal)activePool.UsedPercent!.Value);
            // An explicit idle percentage does not establish a charge window.
            // Never borrow a price, reset or token count from a previous round.
            if (resetAt is null)
            {
                result.Add(new(account.Slot, scope, winLabel, pctVal, obsAt, null, null, null, [])
                    { Offer = ClaudeOfferNow(db.DataSource, account.ScopeKey, at) });
                continue;
            }
            lock (CacheGate)
            {
                if (!cache.ClaudeLatest.TryGetValue(account.Slot, out var recent)
                    || obsAt >= recent.Last.ObservedAt)
                    cache.ClaudeLatest[account.Slot] = (account.ScopeKey, new(obsAt, pctVal, scope, resetAt));
            }
            // Nothing of an answer that may be of another measure is used, no single model of it either.
            if (OfficialOffers.Between("claude", ClaudeMinutes(scope), cachedAt, at)) cachedAcct = null;
            if (cachedAcct?.WindowScope == scope && SameClaudeReset(cachedAcct.ResetsAt, resetAt)
                && AnswersFirst(db.DataSource, acct10, account.ScopeKey, cachedAcct))
            {
                result.Add(await WithClaudeUseSinceAsync(db, acct10, cachedAcct with { Saved = true }, obsAt, pctVal, null, at, token));
                saved.Add((KeptKey(db.DataSource, account.ScopeKey, scope), acct10, account.ScopeKey, scope, pctVal));
                continue;
            }
            var cal = (await CalibrateClaudePoolUsdKeptAsync(db, acct10, account.ScopeKey, scope, pctVal, token, at)).InForce(at);
            // A saved account-wide USD amount from an older app can describe
            // Opus 5.5. Only an exact model quote in this same account window
            // may fill a temporarily missing model conversion.
            if (cachedAcct?.WindowScope == scope && SameClaudeReset(cachedAcct.ResetsAt, resetAt))
            {
                var opus = cal.StandardRoundUsd ?? SavedRound(cachedAcct, ClaudeModelPricing.CurrentOpus);
                var fable = cal.FableRoundUsd ?? SavedRound(cachedAcct, "claude-fable-5-2");
                cal = AtPercent(new(opus, null, fable, null, Ratio(opus, fable)) { Offers = cal.Offers }, pctVal);
            }

            rates ??= await ReadAccountModelRatesKeptAsync(db,
                view.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.AccountKey))
                    .Select(a => AccountPrefix(a.AccountKey!)), at, token);
            var perModelMix = rates[acct10];

            var models = new List<HeroModelQuote>();
            foreach (var (modelId, label) in new[] { (ClaudeModelPricing.CurrentOpus, "Opus 5.6"), ("claude-fable-5-2", "Fable 5.2") })
            {
                decimal usdPerTok;
                if (perModelMix.TryGetValue(modelId, out var rate) && rate > 0m)
                {
                    usdPerTok = rate;
                }
                else if (cachedAcct?.Models.FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase)) is { UsdPerMillion: > 0m } prevM)
                {
                    usdPerTok = prevM.UsdPerMillion.Value / 1_000_000m;
                }
                else
                {
                    continue;
                }
                bool isFable = IsFableModel(modelId);
                var modelRoundUsd = isFable ? cal.FableRoundUsd : cal.StandardRoundUsd;
                var modelLeftUsd = isFable ? cal.FableLeftUsd : cal.StandardLeftUsd;
                decimal? weightRatio = isFable ? cal.FableWeightRatio : (cal.StandardRoundUsd.HasValue ? 1m : null);
                long? fullTok = modelRoundUsd.HasValue ? SafeLong(modelRoundUsd.Value / usdPerTok) : null;
                long? remTok = modelLeftUsd.HasValue ? SafeLong(modelLeftUsd.Value / usdPerTok) : null;
                models.Add(new(modelId, label, winLabel, pctVal, resetAt, remTok, fullTok,
                    Math.Round(usdPerTok * 1_000_000m, 3), modelLeftUsd, modelRoundUsd, weightRatio));
            }

            var builtAcct = new HeroAnthropicAccount(account.Slot, scope, winLabel, pctVal, obsAt, resetAt,
                cal.StandardLeftUsd, cal.StandardRoundUsd, [.. models]) { Offer = OfficialOffers.Running(cal.Offers, at) };
            if (activePool.State == "active" && models.Any(m => m.ApiRefRoundUsd > 0))
            {
                lock (CacheGate)
                {
                    if (cache.AnthropicScopes.GetValueOrDefault(account.Slot) != account.ScopeKey
                        || !cache.AnthropicBySlot.TryGetValue(account.Slot, out var old)
                        || old.WindowScope != scope
                        || !SameClaudeReset(old.ResetsAt, builtAcct.ResetsAt)
                        || old.RemainingPercent != builtAcct.RemainingPercent
                        || old.ApiRefRoundUsd != builtAcct.ApiRefRoundUsd
                        || !old.Models.Select(m => (m.ModelId, m.ApiRefRoundUsd))
                            .SequenceEqual(builtAcct.Models.Select(m => (m.ModelId, m.ApiRefRoundUsd))))
                    {
                        cache.AnthropicScopes[account.Slot] = account.ScopeKey;
                        cache.AnthropicBySlot[account.Slot] = builtAcct;
                        cache.AnthropicMadeAt[account.Slot] = at;
                        dirty = true;
                    }
                }
            }
            // Never saved: the next answer counts it anew.
            result.Add(await WithClaudeUseSinceAsync(db, acct10, builtAcct, obsAt, pctVal, cal.Offers, at, token));
        }

        // One pass for all of them, after the loop: what an account without a saved answer has just read is not read twice.
        if (saved.Count > 0)
        {
            var accounts = view.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.AccountKey))
                .Select(a => AccountPrefix(a.AccountKey!)).ToArray();
            AnswerAged("saved\u001f" + db.DataSource, new(Environment.TickCount64, db.ConnectionString, () => null,
                _ => Task.FromResult(false), async own =>
                {
                    foreach (var one in saved)
                        await CalibrateClaudePoolUsdKeptAsync(own, one.Account, one.Scope, one.Window, one.Percent, CancellationToken.None, at);
                    await ReadAccountModelRatesKeptAsync(own, accounts, at, CancellationToken.None);
                }, () => { foreach (var one in saved) ClaudeSavedSpent.Add(one.Key); }));
        }
        return (new([.. result]), dirty);
    }

    // A disk quote need not be saved again when only the clock changed.
    // Recover the newest verified observation from this account's own pools.
    internal static HeroLastObservation? LatestClaudeObservation(ClaudeSchemeBPool[] pools,
        DateTimeOffset at, HeroLastObservation? last)
    {
        ClaudeSchemeBPool? session = null, week = null;
        foreach (var pool in pools)
        {
            if (pool is not { Scope: "five_hour" or "weekly_all", State: "stale" or "reset_pending",
                    UsedPercent: >= 0 and <= 100 }
                || pool.ObservedAt > at || pool.ObservedAt < last?.ObservedAt) continue;
            if (pool.State == "reset_pending" && !(pool.ResetAt > pool.ObservedAt && pool.ResetAt <= at)) continue;
            if (pool.Scope == "five_hour" && pool.ResetAt is null && HasSharedWeek(pools)) continue;
            if (pool.Scope == "five_hour") session = pool;
            else week = pool;
        }
        // One snapshot may contain two different balances. Once it ages out,
        // preserve the same window we showed while the snapshot was live.
        var selected = session?.ObservedAt > week?.ObservedAt ? session
            : week?.ObservedAt > session?.ObservedAt ? week
            : PreferredClaudeWindow(session, week);
        return selected is null ? last : new(selected.ObservedAt,
            (double)(100m - (decimal)selected.UsedPercent!.Value), selected.Scope, selected.ResetAt);
    }

    private static ClaudeSchemeBPool? PreferredClaudeWindow(ClaudeSchemeBPool? session, ClaudeSchemeBPool? week)
    {
        if (week is { RemainingPercent: 0 } or { UsedPercent: 100 }) return week;
        return session?.ResetAt is not null ? session : week ?? session;
    }

    private static bool HasSharedWeek(ClaudeSchemeBPool[] pools) =>
        pools.Any(p => p.Scope == "weekly_all" && p.State != "inactive");

    /// <param name="old">Also a reading that has only become old. A newer one that is still being checked puts it in doubt.</param>
    internal static ClaudeSchemeBPool? SelectClaudeWindow(ClaudeSchemeBPool[] pools, DateTimeOffset at, bool old = false)
    {
        ClaudeSchemeBPool? Single(string scope)
        {
            ClaudeSchemeBPool? found = null;
            foreach (var p in pools)
            {
                if (p.Scope != scope || p.State == "inactive") continue;
                if (found is not null) return null;
                found = p;
            }
            if (old && found is { State: "stale", UsedPercent: >= 0 and <= 100 } && found.ResetAt > at
                && !found.ConversionReasons.Any(r => r is ClaudeQuotaSignalReader.ResetUnconfirmed or ClaudeQuotaSignalReader.ResetUnexplained))
                return found;
            return found is { State: "active", RemainingPercent: >= 0 and <= 100 }
                && found.ObservedAt <= at && at - found.ObservedAt < TimeSpan.FromMinutes(15)
                && (found.ResetAt > at || found is { ResetAt: null, Source: ClaudeQuotaSources.ClaudeConfigCache,
                    UsedPercent: 0, RemainingPercent: 100 }) ? found : null;
        }

        var week = Single("weekly_all");
        var session = Single("five_hour");
        // An exhausted shared week still blocks a running session. An idle
        // five-hour reading cannot lift an unresolved weekly restriction.
        if (session?.ResetAt is null && HasSharedWeek(pools)) return week;
        return PreferredClaudeWindow(session, week);
    }

    internal readonly record struct ClaudePoolCalibration(
        decimal? StandardRoundUsd,
        decimal? StandardLeftUsd,
        decimal? FableRoundUsd,
        decimal? FableLeftUsd,
        decimal? FableWeightRatio)
    {
        /// <summary>The published offers that hold for the account. The figures are of the time without any.</summary>
        internal OfficialOffer[]? Offers { get; init; }

        internal ClaudePoolCalibration InForce(DateTimeOffset at) => OfficialOffers.Factor(Offers, at) is var factor && factor == 1m ? this
            : this with { StandardRoundUsd = StandardRoundUsd * factor, StandardLeftUsd = StandardLeftUsd * factor,
                FableRoundUsd = FableRoundUsd * factor, FableLeftUsd = FableLeftUsd * factor };
    }

    // The same reset can have fractional seconds in a snapshot and whole
    // seconds in the log. Never let a missing reset match a saved quote.
    internal static bool SameClaudeReset(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } old && b is { } current && (old - current).Duration() <= TimeSpan.FromSeconds(1);

    internal static decimal? SavedRound(HeroAnthropicAccount account, string model) =>
        account.Models.FirstOrDefault(m => m.ModelId == model && m.ApiRefRoundUsd > 0)?.ApiRefRoundUsd;

    private static decimal? Ratio(decimal? opus, decimal? fable) =>
        opus > 0 && fable > 0 ? Math.Round(opus.Value / fable.Value, 2) : null;

    internal readonly record struct ClaudeDebitSegment(Dictionary<string, decimal> Usd, double Points);

    private static bool IsFableModel(string? model)
    {
        var norm = ClaudeModelPricing.NormalizeModel(model);
        return norm is not null && norm.Contains("fable", StringComparison.OrdinalIgnoreCase);
    }

    // The page asks for these rows every time it is brought to the front, and a glance lasts seconds.
    // The calibration walks an account's whole reading history and sums usage for every segment: seconds of
    // work whose result moves only as weeks of history accumulate. The model rates go through two or three
    // days of messages one by one. Both are kept for a few minutes. The percentage, the reset time and the
    // remaining share are never kept: they are taken from the live reading on every request.
    private static readonly long ClaudeKeptMilliseconds = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
    // At: when the figure was last known to be current. ReadAt: when it was worked out, and Made: the same by the clock.
    // Through: the newest settled reading of the account at that moment.
    private readonly record struct KeptCalibration(DateTimeOffset Made, long At, long ReadAt, string? Through, ClaudePoolCalibration Round);
    private static readonly Dictionary<string, KeptCalibration> ClaudeCalibrationsKept = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (long At, EarlierClaudeUse Earlier, ModelRates Rates)>
        ClaudeModelRatesKept = new(StringComparer.Ordinal);

    internal static void ForgetKeptClaudeFigures()
    {
        lock (CacheGate)
        {
            ClaudeCalibrationsKept.Clear();
            ClaudeModelRatesKept.Clear();
            ClaudeFigureReaders.Clear();
            ClaudeSavedSpent.Clear();
            ClaudeEarlierUseKept.Clear();
        }
    }

    // Right after a start nothing is kept yet, and walking weeks of history from a cold disk takes seconds: the
    // whole overview waited for it, although the answer of the last run is on the disk. It is given as it was made, with
    // its own percentage and time, only within the same round, and only until the background pass has read the ledger.
    // If that pass fails, the next request reads the ledger itself and reports what is wrong.
    private static readonly HashSet<string> ClaudeSavedSpent = new(StringComparer.Ordinal);
    private static string KeptKey(string source, string scopeKey, string scope) => source + "\u001f" + scopeKey + "\u001f" + scope;
    internal static bool AnswersFirst(string source, string acct10, string scopeKey, HeroAnthropicAccount saved)
    {
        if (!saved.Models.Any(m => m is { ApiRefRoundUsd: > 0m, RoundTokens: > 0 })) return false;
        var key = KeptKey(source, scopeKey, saved.WindowScope);
        lock (CacheGate)
            return !ClaudeSavedSpent.Contains(key)
                && !(ClaudeCalibrationsKept.ContainsKey(key) && ClaudeModelRatesKept.ContainsKey(source + "\u001f" + acct10));
    }

    // Specs only: makes every kept figure look this much older.
    internal static void AgeKeptClaudeFigures(TimeSpan by)
    {
        var milliseconds = (long)by.TotalMilliseconds;
        lock (CacheGate)
        {
            foreach (var (key, kept) in ClaudeCalibrationsKept.ToArray())
                ClaudeCalibrationsKept[key] = kept with { At = kept.At - milliseconds, ReadAt = kept.ReadAt - milliseconds };
            foreach (var (key, kept) in ClaudeEarlierUseKept.ToArray())
                ClaudeEarlierUseKept[key] = kept with { At = kept.At - milliseconds };
            foreach (var (key, kept) in ClaudeModelRatesKept.ToArray())
                ClaudeModelRatesKept[key] = (kept.At - milliseconds,
                    kept.Earlier with { ReadAt = kept.Earlier.ReadAt - milliseconds }, kept.Rates);
            foreach (var (key, reader) in ClaudeFigureReaders.ToArray())
                ClaudeFigureReaders[key] = reader with { AskedAt = reader.AskedAt - milliseconds };
        }
    }

    private static bool StillKept(long at, long now) => now - at >= 0 && now - at < ClaudeKeptMilliseconds;

    // The walk takes seconds and so does the glance waiting for it. A figure past its few minutes
    // therefore still answers the request that finds it, and one background pass replaces it for the
    // next. A figure that was never read is not guessed: that request reads it first, as before.
    private static readonly HashSet<string> ClaudeFiguresRefreshing = new(StringComparer.Ordinal);
    internal static long AgedFiguresServed;

    // How to renew a kept figure. Each part looks at the figure as it is when it is called: when the
    // host should look after it, whether it still holds, how to read it again and how to drop it.
    private sealed record FigureReader(long AskedAt, string ConnectionString, Func<long?> DueAt,
        Func<SqliteConnection, Task<bool>> StillCurrent, Func<SqliteConnection, Task> Read, Action Forget);
    private static readonly Dictionary<string, FigureReader> ClaudeFigureReaders = new(StringComparer.Ordinal);
    private static readonly long ClaudeAskedMilliseconds = (long)TimeSpan.FromHours(24).TotalMilliseconds;
    // Looked after a little before a glance would call the figure aged.
    private static readonly long ClaudeCheckedMilliseconds = ClaudeKeptMilliseconds - 90_000;
    private static readonly long ClaudeWalkedMilliseconds = (long)TimeSpan.FromMinutes(15).TotalMilliseconds;

    private static async Task RefreshKeptFigureAsync(string key, FigureReader reader,
        Monitoring.RuntimeOperationMetrics? metrics = null)
    {
        lock (CacheGate)
        {
            if (!ClaudeFiguresRefreshing.Add(key)) return;
        }
        try
        {
            // The request that noticed the age closes its own connection when it answers.
            await using var db = new SqliteConnection(reader.ConnectionString);
            await db.OpenAsync();
            await SqliteSession.ConfigureAsync(db, CancellationToken.None);
            await using (var map = db.CreateCommand())
            {
                // The walk goes through weeks of the local ledger. Map it, as the collector's own passes do.
                map.CommandText = "PRAGMA mmap_size=2147483648;";
                await map.ExecuteNonQueryAsync();
            }
            if (await reader.StillCurrent(db)) return;
            using (metrics?.Measure("overview.hero.renew")) await reader.Read(db);
        }
        catch
        {
            // A ledger that cannot be read must not go on answering with its last figure. The next
            // request reads it itself and reports what is wrong, as it always has.
            lock (CacheGate) reader.Forget();
        }
        finally
        {
            lock (CacheGate) ClaudeFiguresRefreshing.Remove(key);
        }
    }

    private static void AnswerAged(string key, FigureReader reader)
    {
        Interlocked.Increment(ref AgedFiguresServed);
        _ = Task.Run(() => RefreshKeptFigureAsync(key, reader));
    }

    // The first seconds of a glance are answered with the kept figures. The host looks after them while
    // nobody looks, so that a return after hours starts from the current ones. What no page has asked
    // for in a day is left alone.
    internal static async Task RenewKeptClaudeFiguresAsync(
        Monitoring.RuntimeOperationMetrics? metrics, CancellationToken token)
    {
        KeyValuePair<string, FigureReader>[] known;
        lock (CacheGate) known = ClaudeFigureReaders.ToArray();
        foreach (var (key, reader) in known)
        {
            token.ThrowIfCancellationRequested();
            lock (CacheGate)
            {
                var now = Environment.TickCount64;
                if (now - reader.AskedAt >= ClaudeAskedMilliseconds) ClaudeFigureReaders.Remove(key);
                if (!ClaudeFigureReaders.ContainsKey(key) || reader.DueAt() is not { } due || now < due) continue;
            }
            await RefreshKeptFigureAsync(key, reader, metrics);
        }
    }

    // The newest reading whose usage has had time to be stored: responses arrive within a minute or so.
    private static async Task<string?> LatestSettledReadingAsync(
        SqliteConnection db, string acct10, string scope, CancellationToken token)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT observed_at FROM cc_quota_readings
            WHERE account_hash = $acct AND limit_scope = $scope AND is_active = 1 AND used_percent IS NOT NULL
              AND observed_at <= $settled
            ORDER BY observed_at DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$acct", acct10);
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$settled", ClaudeCodeStore.Format(DateTimeOffset.UtcNow.AddSeconds(-90)));
        return await cmd.ExecuteScalarAsync(token) as string;
    }

    // Every return of the calibration derives the remaining figure as round * percent / 100, so the
    // kept round figures give exactly the same result for the percentage read now.
    private static ClaudePoolCalibration AtPercent(ClaudePoolCalibration round, double remPct) => new(
        round.StandardRoundUsd,
        round.StandardRoundUsd is { } standard ? Math.Round(standard * (decimal)remPct / 100m, 2) : null,
        round.FableRoundUsd,
        round.FableRoundUsd is { } fable ? Math.Round(fable * (decimal)remPct / 100m, 2) : null,
        round.FableWeightRatio) { Offers = round.Offers };

    // The figures are kept without any offer, together with those that hold: when one begins or ends, the next answer is
    // right without a new walk. Whether one holds that only the meter can show is asked again after its beginning.
    internal static async Task<ClaudePoolCalibration> CalibrateClaudePoolUsdKeptAsync(
        SqliteConnection db, string acct10, string scopeKey, string scope, double remPct, CancellationToken token,
        DateTimeOffset? at = null)
    {
        var key = KeptKey(db.DataSource, scopeKey, scope);
        var now = Environment.TickCount64;
        var asked = at ?? DateTimeOffset.UtcNow;
        bool Crossed(KeptCalibration kept, long tick) =>
            OfficialOffers.Between("claude", ClaudeMinutes(scope), kept.Made, asked.AddMilliseconds(tick - now));
        var reader = new FigureReader(now, db.ConnectionString,
            () => ClaudeCalibrationsKept.TryGetValue(key, out var kept) ? kept.At + ClaudeCheckedMilliseconds : null,
            StillCurrentAsync, own => ReadAsync(own, CancellationToken.None), () => ClaudeCalibrationsKept.Remove(key));
        lock (CacheGate)
        {
            ClaudeFigureReaders[key] = reader;
            if (ClaudeCalibrationsKept.TryGetValue(key, out var kept))
            {
                if (!StillKept(kept.At, now) || Crossed(kept, now)) AnswerAged(key, reader);
                return AtPercent(kept.Round, remPct);
            }
        }
        return await ReadAsync(db, token);

        async Task<ClaudePoolCalibration> ReadAsync(SqliteConnection own, CancellationToken cancel)
        {
            var started = Environment.TickCount64;
            var through = await LatestSettledReadingAsync(own, acct10, scope, cancel);
            var round = await CalibrateClaudePoolUsdAsync(own, acct10, scope, remPct, cancel);
            lock (CacheGate) ClaudeCalibrationsKept[key] = new(asked.AddMilliseconds(started - now), started, started, through, round);
            return round;
        }

        // Readings are only ever added, and a round follows from the usage between two of them: without
        // a new one the figure stands. Usage that is stored late or moves to another account changes it
        // too, so it is worked out anew every quarter of an hour all the same.
        async Task<bool> StillCurrentAsync(SqliteConnection own)
        {
            var through = await LatestSettledReadingAsync(own, acct10, scope, CancellationToken.None);
            lock (CacheGate)
            {
                var at = Environment.TickCount64;
                if (!ClaudeCalibrationsKept.TryGetValue(key, out var kept) || kept.Through != through || Crossed(kept, at)
                    || at - kept.ReadAt >= ClaudeWalkedMilliseconds) return false;
                ClaudeCalibrationsKept[key] = kept with { At = at };
                return true;
            }
        }
    }

    // A cold page needs the same time slice for both slots. Read that slice
    // once, retaining account keys through aggregation and individual fallback.
    internal static async Task<Dictionary<string, ModelRates>> ReadAccountModelRatesKeptAsync(
        SqliteConnection db, IEnumerable<string> accounts, DateTimeOffset at, CancellationToken token)
    {
        var result = new Dictionary<string, ModelRates>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        var aged = new List<string>();
        var now = Environment.TickCount64;
        var source = db.DataSource;
        string Key(string id) => source + "\u001f" + id;
        foreach (var id in accounts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            lock (CacheGate)
            {
                if (!ClaudeModelRatesKept.TryGetValue(Key(id), out var kept))
                {
                    missing.Add(id);
                    continue;
                }
                result[id] = kept.Rates;
                if (!StillKept(kept.At, now)) aged.Add(id);
            }
        }
        // One pass over the messages serves every account, so they are renewed together.
        var known = result.Keys.Concat(missing).Order(StringComparer.Ordinal).ToList();
        var connectionString = db.ConnectionString;
        FigureReader Reader(List<string> ids) => new(now, connectionString,
            () => ids.Min(id => ClaudeModelRatesKept.TryGetValue(Key(id), out var kept)
                ? kept.At + ClaudeWalkedMilliseconds : (long?)null),
            // Every new response changes them a little.
            _ => Task.FromResult(false),
            own => ReadAndKeepAsync(own, ids, CancellationToken.None),
            () => ids.ForEach(id => ClaudeModelRatesKept.Remove(Key(id))));
        if (known.Count > 0)
            lock (CacheGate) ClaudeFigureReaders["rates\u001f" + Key(string.Join('\u001f', known))] = Reader(known);
        if (aged.Count > 0) AnswerAged("rates\u001f" + Key(string.Join('\u001f', aged)), Reader(aged));
        if (missing.Count == 0) return result;
        var rates = await ReadAndKeepAsync(db, missing, token);
        foreach (var id in missing) result[id] = rates[id];
        return result;

        async Task<Dictionary<string, ModelRates>> ReadAndKeepAsync(
            SqliteConnection connection, List<string> ids, CancellationToken cancel)
        {
            var started = Environment.TickCount64;
            var today = at.AddMilliseconds(started - now);
            var earlier = new Dictionary<string, EarlierClaudeUse>(StringComparer.OrdinalIgnoreCase);
            lock (CacheGate)
            {
                foreach (var id in ids)
                    if (ClaudeModelRatesKept.TryGetValue(Key(id), out var kept)
                        && started - kept.Earlier.ReadAt < (long)AdaptiveWorkloadMeter.Look.TotalMilliseconds)
                        earlier[id] = kept.Earlier;
            }
            var decided = await LastClaudeOwnerDecisionAsync(connection, cancel);
            foreach (var (id, use) in earlier.ToArray())
            {
                if (await OwnerDecidedBeforeAsync(connection, use, decided, cancel)) earlier.Remove(id);
                else earlier[id] = use with { Decided = decided };
            }
            var unknown = ids.Where(id => !earlier.ContainsKey(id)).ToArray();
            if (unknown.Length > 0)
            {
                foreach (var (id, use) in await ReadEarlierClaudeUseAsync(connection, unknown, today, started, decided, cancel)) earlier[id] = use;
            }
            var read = await ReadAccountModelRatesAsync(connection, earlier, cancel);
            lock (CacheGate)
            {
                foreach (var id in ids) ClaudeModelRatesKept[Key(id)] = (started, earlier[id], read[id]);
            }
            return read;
        }
    }

    // Joint mixed-interval set-membership LP (A-9 / Appendix C):
    // solves feasible (a, b) with |a * x_standard + b * x_fable - delta_pct| <= eps across all
    // observed same-reset sub-segments, avoiding pooled-family bias when Fable has a higher burn rate.
    // The figures are of the time without an offer. InForce makes them those of a moment.
    internal static async Task<ClaudePoolCalibration> CalibrateClaudePoolUsdAsync(
        SqliteConnection db, string acct10, string scope, double remPct, CancellationToken token)
    {
        var pts = new List<(DateTimeOffset At, double Used, DateTimeOffset? Reset)>();
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT observed_at, used_percent, resets_at
                FROM cc_quota_readings
                WHERE account_hash = $acct AND limit_scope = $scope AND is_active = 1 AND used_percent IS NOT NULL
                ORDER BY observed_at;
                """;
            cmd.Parameters.AddWithValue("$acct", acct10);
            cmd.Parameters.AddWithValue("$scope", scope);
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token))
            {
                if (!DateTimeOffset.TryParse(r.GetString(0), out var obs)) continue;
                var used = r.GetDouble(1);
                DateTimeOffset? reset = r.IsDBNull(2) ? null
                    : DateTimeOffset.TryParse(r.GetString(2), out var rs) ? rs : null;
                pts.Add((obs, used, reset));
            }
        }
        if (pts.Count < 2) return default;

        var cycles = new List<List<(DateTimeOffset At, double Used, DateTimeOffset? Reset)>> { new() { pts[0] } };
        for (int i = 1; i < pts.Count; i++)
        {
            var prev = cycles[^1][^1];
            bool sameCycle = pts[i].Reset.HasValue && prev.Reset.HasValue
                && (pts[i].Reset!.Value - prev.Reset!.Value).Duration() < TimeSpan.FromMinutes(10);
            // The first sample after a manual reset may already be above zero.
            // A single dip followed directly by recovery within the same window
            // is a correction. Do not charge the rebound as another debit.
            if (sameCycle && pts[i].Used > 0 && pts[i].Used < prev.Used && i + 1 < pts.Count)
            {
                var next = pts[i + 1];
                if (next.Used >= prev.Used && next.At - pts[i].At <= TimeSpan.FromMinutes(10)
                    && next.Reset is { } boundary && (boundary - prev.Reset!.Value).Duration() < TimeSpan.FromMinutes(10))
                    continue;
            }
            if (!sameCycle || pts[i].Used < prev.Used) cycles.Add([pts[i]]);
            else cycles[^1].Add(pts[i]);
        }

        // Side calls (WebSearch, compact, fork, keep-warm) attributed to this account, once across all cycles. A segment
        // is skipped for those whose usage is not known. The others are added to the messages.
        var highCostSideCalls = await ReadAccountHighCostSideCallsAsync(
            db, acct10, pts[0].At, pts[^1].At, token);
        var offers = await ClaudeOffersAsync(db, acct10, scope, cycles, [.. highCostSideCalls.Select(x => x.At).Order()], token);

        // Use a model's latest observed cycle, with all models from its mixed
        // intervals. An earlier model's charge is a separate unknown even if
        // Anthropic publishes the same price per million tokens for both.
        const string opus = ClaudeModelPricing.CurrentOpus, fable = "claude-fable-5-2";
        var opusEvidence = new ClaudeRoundEvidence(opus);
        var fableEvidence = new ClaudeRoundEvidence(fable);
        for (var w = cycles.Count - 1; w >= 0 && !(opusEvidence.Confirmed && fableEvidence.Confirmed); w--)
        {
            token.ThrowIfCancellationRequested();
            var cycle = cycles[w];
            if (cycle.Count < 2 || !cycle[0].Reset.HasValue) continue;
            if (fableEvidence.Confirmed && cycle[^1].At < ClaudeModelPricing.Opus56EffectiveAt) break;
            var side = await ClaudeSideUse.ReadAsync(db, acct10, cycle[0].At, cycle[^1].At, highCostSideCalls, token);
            var segments = new List<ClaudeDebitSegment>();
            var first = cycle[0];
            foreach (var last in cycle.Skip(1))
            {
                var dp = (double)((decimal)last.Used - (decimal)first.Used);
                if (dp < 0.8 && !(last == cycle[^1] && dp >= 0.5)) continue;
                if (!HasTimestampInRange(side.Unknown, first.At, last.At) && !offers.Unsettled(first.At, last.At))
                {
                    var usage = await ReadMeteredUsdAsync(db, acct10, offers.Metered, first.At, last.At, token);
                    if (usage.Count > 0 && side.TryAdd(usage, first.At, last.At, dp, offers.Metered)) segments.Add(new(usage, dp));
                }
                first = last;
            }
            opusEvidence.Observe(segments);
            fableEvidence.Observe(segments);
        }
        return AtPercent(new(opusEvidence.Round, null, fableEvidence.Round, null,
            Ratio(opusEvidence.Round, fableEvidence.Round)) { Offers = offers.Stated }, remPct);
    }

    internal static bool IsHighCostClaudeSideCall(string? source, string? plugin) =>
        string.Equals(source, "WebSearch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(source, "compact", StringComparison.OrdinalIgnoreCase)
        || string.Equals(source, "fork", StringComparison.OrdinalIgnoreCase)
        || string.Equals(plugin, "cache-keepwarm", StringComparison.OrdinalIgnoreCase);

    // The resolution of the quota meter in points.
    private const double ClaudeMeterPoint = 0.1;

    /// <param name="Unknown">When the account made high-cost side calls nobody knows the usage of, in order.</param>
    private sealed record ClaudeSideUse(DateTimeOffset[] Unknown, ClaudeSideUsage[] Known)
    {
        internal static async Task<ClaudeSideUse> ReadAsync(SqliteConnection db, string acct10, DateTimeOffset from,
            DateTimeOffset to, List<(DateTimeOffset At, string Key)> calls, CancellationToken token)
        {
            var book = await ClaudeSideBook.ReadAsync(db, null, from, to, DateTimeOffset.MaxValue, token);
            return new(
                [.. calls.Where(x => !book.Settled.Contains(x.Key)).Select(x => x.At)
                    .Concat(book.Open.Where(x => x.Account == acct10).Select(x => x.At)).Order()],
                [.. book.Usage.Where(x => x.Account == acct10
                    && (x.Source == "unrecorded" || IsHighCostClaudeSideCall(x.Source, x.Plugin)))]);
        }

        /// <summary>
        /// Adds what the account used beside its messages. False when a turn was only partly in the segment, nobody knows on
        /// which side the calls were, and by the segment's own rate they move the meter.
        /// </summary>
        internal bool TryAdd(Dictionary<string, decimal> usage, DateTimeOffset from, DateTimeOffset to, double points, OfficialOffer[] offers)
        {
            var astride = 0m;
            foreach (var x in Known)
            {
                if (x.At <= from || (x.From < x.At ? x.From >= to : x.At > to)) continue;
                var usd = x.Tokens.Usd / OfficialOffers.Factor(offers, x.At);
                if (x.At <= to && (x.From == x.At || x.From >= from)) usage[x.Model] = usage.GetValueOrDefault(x.Model) + usd;
                else astride += usd;
            }
            return astride == 0m || (double)(astride / usage.Values.Sum()) * points < ClaudeMeterPoint;
        }
    }

    private static async Task<List<(DateTimeOffset At, string Key)>> ReadAccountHighCostSideCallsAsync(
        SqliteConnection db, string acct10, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        await using (var check = db.CreateCommand())
        {
            check.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type = 'table' AND name IN ('cc_side_calls', 'claude_signal_decisions');
                """;
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token)) < 2)
                return [];
        }

        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.observed_at, s.source, s.plugin, s.call_key
            FROM cc_side_calls s
            JOIN claude_signal_decisions d ON d.id = (
                SELECT id FROM claude_signal_decisions
                WHERE event_key = s.call_key
                ORDER BY id DESC LIMIT 1)
            WHERE s.observed_at > $from AND s.observed_at <= $to
              AND d.reason IS NULL
              AND d.account_key LIKE $acctPrefix
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("s.model")}
            ORDER BY s.observed_at;
            """;
        cmd.Parameters.AddWithValue("$from", ClaudeCodeStore.Format(from));
        cmd.Parameters.AddWithValue("$to", ClaudeCodeStore.Format(to));
        cmd.Parameters.AddWithValue("$acctPrefix", acct10 + "%");

        var calls = new List<(DateTimeOffset, string)>();
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            var source = r.IsDBNull(1) ? null : r.GetString(1);
            var plugin = r.IsDBNull(2) ? null : r.GetString(2);
            if (!IsHighCostClaudeSideCall(source, plugin)) continue;
            if (DateTimeOffset.TryParse(r.GetString(0), out var obs))
                calls.Add((obs, r.GetString(3)));
        }
        return calls;
    }

    private static bool HasTimestampInRange(DateTimeOffset[] sorted, DateTimeOffset fromExclusive, DateTimeOffset toInclusive)
    {
        if (sorted.Length == 0 || toInclusive <= fromExclusive) return false;
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (sorted[mid] <= fromExclusive) lo = mid + 1;
            else hi = mid;
        }
        return lo < sorted.Length && sorted[lo] <= toInclusive;
    }

    // Prefer the latest identifiable cycle with more than one independently
    // measured movement. A single short step cannot replace a better observed
    // cycle. Never pool amounts or average estimates across resets.
    private sealed class ClaudeRoundEvidence(string model)
    {
        private double _points;
        internal bool Confirmed { get; private set; }
        internal decimal? Round { get; private set; }

        internal void Observe(List<ClaudeDebitSegment> segments)
        {
            if (Confirmed) return;
            var count = 0;
            double points = 0;
            foreach (var s in segments)
            {
                if (!s.Usd.ContainsKey(model)) continue;
                count++;
                points += s.Points;
            }
            if (count == 0 || count == 1 && points <= _points) return;
            if (ClaudeRound(segments, model) is not { } estimate || estimate <= 0) return;
            Confirmed = count >= 2;
            if (points > _points)
            {
                _points = points;
                Round = estimate;
            }
        }
    }

    // Every complete interval constrains the same nonnegative cost coefficients
    // for this cycle. No dominant-model assignment or share-weighted estimate.
    internal static decimal? ClaudeRound(IReadOnlyList<ClaudeDebitSegment> segments, string model)
    {
        var names = segments.SelectMany(s => s.Usd.Keys).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var target = Array.IndexOf(names, model);
        if (target < 0) return null;
        if (names.Length == 1)
        {
            var total = (decimal)segments.Sum(s => s.Points);
            return total > 0 ? Math.Round(segments.Sum(s => s.Usd[model]) * 100m / total, 2) : null;
        }

        // Minimize the largest settlement discrepancy before projecting one
        // model. Keep the measured 0.1 point precision even on an exact fit.
        // Decimal components become separate rational terms, so a boundary
        // like 23.4 - 17.2 cannot slide outside the interval by a binary ulp.
        var rows = segments.Select(s => (
            Terms: s.Usd.ToDictionary(k => Array.IndexOf(names, k.Key), k => Q.From((double)k.Value)),
            Points: Q.From(s.Points))).ToArray();
        var precision = Q.From(ClaudeMeterPoint);
        Region Constraints(Q slack, bool minimize)
        {
            var r = new Region(names.Length + (minimize ? 1 : 0));
            foreach (var (terms, points) in rows)
            {
                var upper = new Dictionary<int, Q>(terms);
                var lower = terms.ToDictionary(p => p.Key, p => -p.Value);
                if (minimize) upper[names.Length] = lower[names.Length] = -1;
                r.Rows.Add(new(upper, points + slack));
                r.Rows.Add(new(lower, slack - points));
            }
            return r;
        }
        var region = Constraints(precision, false);
        if (region.Check().Status == LpStatus.Infeasible)
        {
            var elastic = Constraints(0, true);
            if (elastic.Range(elastic.Unit(names.Length)) is not { } mismatch ||
                mismatch.Low >= rows.Min(r => r.Points)) return null;
            // Tightening exactly to the minimax optimum makes an uncertain
            // mixture look point-identified. Retain the meter's resolution.
            region = Constraints(mismatch.Low + precision, false);
        }
        if (region.Range(region.Unit(target)) is not { PositiveFinite: true } projected) return null;
        var bounds = projected.Bounds;
        if (bounds.Low <= 1e-6 || bounds.High > bounds.Low * 2.5) return null;
        var estimate = JointTarget.Create(projected, [model], reciprocal: true, multiplier: 100);
        return estimate.Value is > 0 and < 1e28 ? Math.Round((decimal)estimate.Value.Value, 2) : null;
    }

    private static async Task<Dictionary<string, decimal>> ReadSegmentUsdAsync(
        SqliteConnection db, string acct10, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT m.model, m.input_tokens, m.output_tokens,
                   m.cache_write_5m_tokens, m.cache_write_1h_tokens, m.cache_read_tokens, m.speed
            FROM cc_messages m
            JOIN cc_message_attribution a ON a.message_key = m.message_key
            WHERE a.account LIKE $acctPrefix
              AND m.observed_at > $from AND m.observed_at <= $to
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")};
            """;
        cmd.Parameters.AddWithValue("$acctPrefix", acct10 + "%");
        cmd.Parameters.AddWithValue("$from", ClaudeCodeStore.Format(from));
        cmd.Parameters.AddWithValue("$to", ClaudeCodeStore.Format(to));
        var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            var model = ClaudeModelPricing.NormalizeModel(r.IsDBNull(0) ? null : r.GetString(0));
            var speed = r.IsDBNull(6) ? null : r.GetString(6);
            var usd = ClaudeModelPricing.Estimate(model, r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
                r.GetInt64(4), r.GetInt64(5), speed);
            // A Fast list price does not establish the subscription debit.
            if (string.Equals(speed, "fast", StringComparison.OrdinalIgnoreCase)) model += ":fast";
            // A missing rate must not shrink the other models' measured costs.
            if (usd is null) return [];
            if (usd > 0) totals[model] = totals.GetValueOrDefault(model) + usd.Value;
        }
        return totals;
    }

    // What a million Tokens costs comes from the last day a model was used, by the rule of the unified forecast and for
    // every account alone: an average of thirty days notices a new way of working only weeks later.
    // What was used a day ago or earlier changes its price only by being used again, so weeks of messages are gone through
    // once a day, and at the next renewal when a message from before `Until` has been given to an account since: it was
    // stored late, or it has moved. Every renewal reads what came after `Until` and the day before it.
    // Decided: the last such decision that has been looked at. Calls: the last hundred of every model that are older than
    // that day. Settled: the models that had a hundred, whose price needs nothing else.
    private sealed record EarlierClaudeUse(
        long ReadAt, long Decided, DateTimeOffset Until, List<PricedUnifiedCall> Calls, ModelRates Rates, HashSet<string> Settled)
    {
        public DateTimeOffset ReadAgainFrom => Until - AdaptiveWorkloadMeter.Look;
    }

    // Whose a message is gets a row of its own when it is stored, and another one whenever that changes.
    private static async Task<long> LastClaudeOwnerDecisionAsync(SqliteConnection db, CancellationToken token)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(decision_id), 0) FROM cc_attribution_decisions;";
        return (long)(await cmd.ExecuteScalarAsync(token))!;
    }

    // Goes through the decisions made since the last renewal, never through the messages.
    private static async Task<bool> OwnerDecidedBeforeAsync(SqliteConnection db, EarlierClaudeUse use, long decided, CancellationToken token)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS (SELECT 1 FROM cc_attribution_decisions d CROSS JOIN cc_messages m ON m.message_key = d.message_key
                           WHERE d.decision_id > $seen AND d.decision_id <= $decided AND m.observed_at <= $until);
            """;
        cmd.Parameters.AddWithValue("$seen", use.Decided);
        cmd.Parameters.AddWithValue("$decided", decided);
        cmd.Parameters.AddWithValue("$until", ClaudeCodeStore.Format(use.Until));
        return (long)(await cmd.ExecuteScalarAsync(token))! != 0;
    }

    private static async Task<Dictionary<string, EarlierClaudeUse>> ReadEarlierClaudeUseAsync(
        SqliteConnection db, IReadOnlyList<string> accounts, DateTimeOffset at, long readAt, long decided, CancellationToken token)
    {
        var until = at - AdaptiveWorkloadMeter.Look;
        var calls = await ReadClaudeCallsAsync(db, accounts, at.AddDays(-30), until, token);
        var idle = accounts.Where(id => calls[id].Count == 0).ToArray();
        if (idle.Length > 0)
        {
            foreach (var (id, own) in await ReadClaudeCallsAsync(db, idle, at.AddDays(-90), at.AddDays(-30), token)) calls[id] = own;
        }
        return calls.ToDictionary(account => account.Key, account =>
        {
            var models = account.Value.GroupBy(call => call.NormalizedModel, StringComparer.Ordinal).ToArray();
            return new EarlierClaudeUse(readAt, decided, until,
                [.. models.SelectMany(own => own.TakeLast(AdaptiveWorkloadMeter.MinCalls))
                    .Where(call => call.Call.At <= until - AdaptiveWorkloadMeter.Look).OrderBy(call => call.Call.At)],
                ClaudeRatesOf(account.Value),
                models.Where(own => own.Count() >= AdaptiveWorkloadMeter.MinCalls).Select(own => own.Key).ToHashSet(StringComparer.Ordinal));
        }, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<Dictionary<string, ModelRates>> ReadAccountModelRatesAsync(
        SqliteConnection db, IReadOnlyDictionary<string, EarlierClaudeUse> accounts, CancellationToken token)
    {
        var recent = await ReadClaudeCallsAsync(db, [.. accounts.Keys], accounts.Values.Min(use => use.ReadAgainFrom), null, token);
        return accounts.ToDictionary(account => account.Key, account =>
        {
            var earlier = account.Value;
            var used = recent[account.Key].Where(call => call.Call.At > earlier.Until)
                .Select(call => call.NormalizedModel).ToHashSet(StringComparer.Ordinal);
            if (used.Count == 0) return earlier.Rates;
            var rates = ClaudeRatesOf([.. earlier.Calls, .. recent[account.Key].Where(call => call.Call.At > earlier.ReadAgainFrom)]);
            foreach (var model in earlier.Settled)
                if (!used.Contains(model) && earlier.Rates.TryGetValue(model, out var rate)) rates[model] = rate;
            return rates;
        }, StringComparer.OrdinalIgnoreCase);
    }

    private static ModelRates ClaudeRatesOf(List<PricedUnifiedCall> calls) => AdaptiveWorkloadMeter.Compute(calls)
        .UsdPerMillionByModel.ToDictionary(rate => rate.Key, rate => rate.Value / 1_000_000m, StringComparer.OrdinalIgnoreCase);

    // Oldest first, and no more than the meter looks at: the last day of every model and of the account, or a hundred calls.
    private static async Task<Dictionary<string, List<PricedUnifiedCall>>> ReadClaudeCallsAsync(
        SqliteConnection db, IReadOnlyList<string> accounts, DateTimeOffset after, DateTimeOffset? until, CancellationToken token)
    {
        var parameters = accounts.Select((_, i) => "$id" + i).ToArray();
        await using var cmd = db.CreateCommand();
        // Prefixes are the same ten hex digits used in the quota ledger.
        // Bind values as parameters, including when only one slot is cold.
        cmd.CommandText = $"""
            SELECT substr(a.account, 1, 10) COLLATE NOCASE AS owner, m.model, m.speed, m.observed_at, m.input_tokens,
                   m.cache_read_tokens, m.cache_write_5m_tokens, m.cache_write_1h_tokens, m.output_tokens
            FROM cc_messages m
            JOIN cc_message_attribution a ON a.message_key = m.message_key
            WHERE m.observed_at > $after AND m.observed_at <= $until
              AND substr(a.account, 1, 10) COLLATE NOCASE IN ({string.Join(",", parameters)})
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")}
            ORDER BY m.observed_at DESC;
            """;
        for (var i = 0; i < accounts.Count; i++) cmd.Parameters.AddWithValue(parameters[i], accounts[i]);
        cmd.Parameters.AddWithValue("$after", ClaudeCodeStore.Format(after));
        cmd.Parameters.AddWithValue("$until", until is { } end ? ClaudeCodeStore.Format(end) : "9999");
        var result = accounts.ToDictionary(id => id, _ => (Calls: new List<PricedUnifiedCall>(),
            Models: new Dictionary<string, (DateTimeOffset From, int Calls)>(StringComparer.Ordinal)), StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            var model = ClaudeModelPricing.NormalizeModel(r.IsDBNull(1) ? null : r.GetString(1));
            if (string.IsNullOrEmpty(model) || !DateTimeOffset.TryParse(r.GetString(3), out var observed)) continue;
            var speed = r.IsDBNull(2) ? "standard" : r.GetString(2);
            if (string.Equals(speed, "fast", StringComparison.OrdinalIgnoreCase)) model += ":fast";
            var (calls, models) = result[r.GetString(0)];
            var known = models.GetValueOrDefault(model, (From: observed - AdaptiveWorkloadMeter.Look, Calls: 0));
            var inUse = calls.Count == 0 || observed > calls[0].Call.At - AdaptiveWorkloadMeter.Look;
            if (!inUse && observed <= known.From && known.Calls >= AdaptiveWorkloadMeter.MinCalls) continue;
            var call = new UnifiedCall(observed, "claude", r.GetString(1), speed,
                r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8));
            if (call.TotalTokens <= 0) continue;
            models[model] = known with { Calls = known.Calls + 1 };
            var quote = UnifiedRateCardRegistry.Default.Price(call);
            // A model without a list price has none here either. Its calls still belong to the account's mix.
            calls.Add(new(call, model, quote.Tier == ForecastPriceTier.ExactOfficial ? quote : quote with { ApiUsd = 0m }));
        }
        foreach (var (calls, _) in result.Values) calls.Reverse();
        return result.ToDictionary(account => account.Key, account => account.Value.Calls, StringComparer.OrdinalIgnoreCase);
    }

    // ── Antigravity Gemini whole-cycle calibration ──────────────────────────────────────────
    // Upstream quota emits transient +~0.9% reservation spikes that bounce back minutes later; a
    // per-step positive-delta loop counts every spike and drops every bounce-back. Instead: split
    // history into same-reset cycles, de-spike each with a suffix minimum, and pair each cycle's
    // net settled delta with ALL Gemini turns inside it (API-weighted token equivalents).
    // Gemini 4 Neon official Global Standard API list prices, USD per 1M tokens (output includes thinking).
    private const decimal AgGeminiFreshUsdPerMillion = 3.00m;
    private const decimal AgGeminiCachedUsdPerMillion = 0.15m;
    private const decimal AgGeminiOutputUsdPerMillion = 15.00m;
    private const decimal AgCachedWeight = AgGeminiCachedUsdPerMillion / AgGeminiFreshUsdPerMillion;   // 0.05m
    private const decimal AgOutputWeight = AgGeminiOutputUsdPerMillion / AgGeminiFreshUsdPerMillion;   // 5.0m

    private readonly record struct AgCycle(
        DateTimeOffset Start, DateTimeOffset End, double SettledStart, double SettledEnd);

    private static bool HasCompleteBreakdown(in AgTurnSample t) =>
        t.FreshInput is >= 0m && t.CachedInput is >= 0m && t.OutputTokens is >= 0m
        && t.FreshInput.Value + t.CachedInput.Value + t.OutputTokens.Value > 0m;

    private static decimal RawEquiv(in AgTurnSample t) =>
        t.FreshInput!.Value + AgCachedWeight * t.CachedInput!.Value + AgOutputWeight * t.OutputTokens!.Value;

    private static decimal GeminiApiUsd(in AgTurnSample t) =>
        (t.FreshInput!.Value * AgGeminiFreshUsdPerMillion
            + t.CachedInput!.Value * AgGeminiCachedUsdPerMillion
            + t.OutputTokens!.Value * AgGeminiOutputUsdPerMillion) / 1_000_000m;

    private static bool IsTransientRollbackGlitch(AgCalibrationSample[] sorted, int index, double prevUsed)
    {
        var curr = sorted[index];
        for (int j = index + 1; j < sorted.Length; j++)
        {
            var next = sorted[j];
            if (next.CheckedAt - curr.CheckedAt > TimeSpan.FromMinutes(15))
                break;
            bool sameReset = curr.ResetAt is { } ra && next.ResetAt is { } rb
                && (rb - ra).Duration() < TimeSpan.FromMinutes(10);
            if (sameReset && next.UsedPercent >= prevUsed - 1.0)
                return true;
        }
        return false;
    }

    private static List<(AgCycle Cycle, AgCalibrationSample[] Samples, double[] Settled)> SplitSettledCycles(
        IReadOnlyList<AgCalibrationSample> history)
    {
        var sorted = history.OrderBy(h => h.CheckedAt).ToArray();
        var result = new List<(AgCycle, AgCalibrationSample[], double[])>();
        var current = new List<AgCalibrationSample>();

        void Flush()
        {
            if (current.Count == 0) return;
            var cycle = current.ToArray();
            var settled = new double[cycle.Length];
            settled[^1] = cycle[^1].UsedPercent;
            for (int k = cycle.Length - 2; k >= 0; k--)
                settled[k] = Math.Min(cycle[k].UsedPercent, settled[k + 1]);
            result.Add((new AgCycle(cycle[0].CheckedAt, cycle[^1].CheckedAt, settled[0], settled[^1]), cycle, settled));
            current.Clear();
        }

        for (int i = 0; i < sorted.Length; i++)
        {
            var sample = sorted[i];
            if (current.Count > 0)
            {
                var prev = current[^1];
                bool sameReset = prev.ResetAt is { } ra && sample.ResetAt is { } rb
                    && (rb - ra).Duration() < TimeSpan.FromMinutes(10);
                // Detect real mid-cycle quota rollbacks (full reset to 0%, missed-zero rollback,
                // or partial rollback > 2.9 points) when ResetAt stays unchanged, while ignoring
                // transient dip polls that rebound within 15 minutes.
                double drop = prev.UsedPercent - sample.UsedPercent;
                bool midCycleRollback = sameReset && (
                    drop > 2.9
                    || (sample.UsedPercent <= 0.01 && prev.UsedPercent >= 2.0));
                if (midCycleRollback)
                {
                    if (IsTransientRollbackGlitch(sorted, i, prev.UsedPercent))
                        continue;
                    Flush();
                }
                else if (!sameReset)
                {
                    Flush();
                }
            }
            current.Add(sample);
        }
        Flush();
        return result;
    }

    internal static (AgWindowEstimate FiveHour, AgWindowEstimate Weekly) CalibrateAntigravityWindows(
        IReadOnlyList<AgCalibrationSample> fiveHourHistory,
        double? fiveHourCurrentRemaining,
        IReadOnlyList<AgCalibrationSample> weeklyHistory,
        double? weeklyCurrentRemaining,
        IReadOnlyList<AgTurnSample> turns,
        DateTimeOffset at,
        long? cachedFiveHourRound = null,
        long? cachedWeeklyRound = null,
        decimal? cachedFiveHourRoundUsd = null,
        decimal? cachedWeeklyRoundUsd = null,
        DateTimeOffset? fiveHourReadAt = null,
        DateTimeOffset? weeklyReadAt = null)
    {
        fiveHourHistory ??= [];
        weeklyHistory ??= [];
        turns ??= [];

        // 1. Gemini-only turns (blank model = Gemini-bearing Antigravity turn), ordered by time.
        var gemini = turns
            .Where(t => t.TotalTokens > 0m
                && (string.IsNullOrWhiteSpace(t.Model) || t.Model.Contains("gemini", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.At)
            .ToArray();

        // 2. Recent 30-day API-weighted token mix.
        var mixSet = gemini.Where(t => t.At >= at.AddDays(-30) && t.At <= at).ToArray();
        if (mixSet.Length == 0) mixSet = gemini;
        decimal mixEquiv = 0m, mixTok = 0m, mixUsd = 0m;
        foreach (var t in mixSet)
        {
            if (!HasCompleteBreakdown(t)) continue;
            mixEquiv += RawEquiv(t);
            mixTok += t.TotalTokens;
            mixUsd += GeminiApiUsd(t);
        }
        decimal avgEquivPerTok = mixTok > 0m && mixEquiv > 0m ? mixEquiv / mixTok : 1.0m;
        // The user's own 30-day complete Gemini mix priced at the official card: API-equivalent USD per 1M raw tokens.
        decimal? geminiUsdPerM = mixTok > 0m && mixUsd > 0m ? mixUsd / (mixTok / 1_000_000m) : null;

        decimal TurnEquiv(in AgTurnSample t) =>
            HasCompleteBreakdown(t) ? RawEquiv(t) : t.TotalTokens * avgEquivPerTok;

        // Prefix sums over time-ordered turns → O(log n) per cycle range query.
        var times = new DateTimeOffset[gemini.Length];
        var preEquiv = new decimal[gemini.Length + 1];
        var preTok = new decimal[gemini.Length + 1];
        for (int i = 0; i < gemini.Length; i++)
        {
            times[i] = gemini[i].At;
            preEquiv[i + 1] = preEquiv[i] + TurnEquiv(gemini[i]);
            preTok[i + 1] = preTok[i] + gemini[i].TotalTokens;
        }
        int LowerBound(DateTimeOffset x)
        {
            int lo = 0, hi = times.Length;
            while (lo < hi) { int mid = lo + (hi - lo) / 2; if (times[mid] < x) lo = mid + 1; else hi = mid; }
            return lo;
        }
        int UpperBound(DateTimeOffset x)
        {
            int lo = 0, hi = times.Length;
            while (lo < hi) { int mid = lo + (hi - lo) / 2; if (times[mid] <= x) lo = mid + 1; else hi = mid; }
            return lo;
        }
        (decimal Equiv, decimal Tok) RangeSum(DateTimeOffset from, DateTimeOffset to)
        {
            int a = LowerBound(from), b = UpperBound(to);
            return b > a ? (preEquiv[b] - preEquiv[a], preTok[b] - preTok[a]) : (0m, 0m);
        }

        // 3–4. Same-reset cycles, suffix-minimum de-spiking, whole-cycle net calibration.
        var cycles5 = SplitSettledCycles(fiveHourHistory);
        var cyclesW = SplitSettledCycles(weeklyHistory);

        var offers5 = GoogleOffers(300, cycles5, (from, to) => RangeSum(from, to).Equiv);
        var offersW = GoogleOffers(10080, cyclesW, (from, to) => RangeSum(from, to).Equiv);

        long? CalibrateWindow(List<(AgCycle Cycle, AgCalibrationSample[] Samples, double[] Settled)> cycles, HeldOffers offers)
        {
            var valid = new List<(double Dp, decimal Equiv, decimal Implied)>();
            foreach (var (c, _, _) in CutAtEdges(cycles, offers))
            {
                double dp = c.SettledEnd - c.SettledStart;
                if (dp < 0.5) continue;
                var (cycleEquiv, cycleTok) = RangeSum(c.Start, c.End);
                if (cycleEquiv <= 0m || cycleTok <= 0m) continue;
                cycleEquiv /= OfficialOffers.Factor(offers.Metered, c.End);
                decimal implied = cycleEquiv / (decimal)dp * 100m / avgEquivPerTok;
                valid.Add((dp, cycleEquiv, implied));
            }
            if (valid.Count == 0) return null;

            // External usage E ≥ 0 can only push implied capacity DOWN: reject downward outliers.
            if (valid.Count >= 3)
            {
                var heavy = valid.Where(v => v.Dp >= 2.0).ToList();
                var refSet = (heavy.Count >= 2 ? heavy : valid).Select(v => v.Implied).OrderBy(v => v).ToArray();
                decimal p75 = refSet[(int)Math.Floor((refSet.Length - 1) * 0.75)];
                valid = valid.Where(v => v.Implied >= 0.60m * p75).ToList();
                if (valid.Count == 0) return null;
            }

            decimal sumEquiv = valid.Sum(v => v.Equiv);
            double sumDp = valid.Sum(v => v.Dp);
            if (sumDp <= 0) return null;
            return SafeLong(sumEquiv / (decimal)sumDp * 100m / avgEquivPerTok * OfficialOffers.Factor(offers.Stated, at));
        }

        long? direct5h = CalibrateWindow(cycles5, offers5);
        long? directWeekly = CalibrateWindow(cyclesW, offersW);

        // 5. Observed 5h→Weekly physical ratio from simultaneous same-reset cycles.
        var wTimes = new List<DateTimeOffset>();
        var wCycle = new List<int>();
        var wSettled = new List<double>();
        for (int ci = 0; ci < cyclesW.Count; ci++)
        {
            var (_, samples, settled) = cyclesW[ci];
            for (int k = 0; k < samples.Length; k++)
            {
                wTimes.Add(samples[k].CheckedAt);
                wCycle.Add(ci);
                wSettled.Add(settled[k]);
            }
        }
        int NearestWeekly(DateTimeOffset x)
        {
            if (wTimes.Count == 0) return -1;
            int idx = wTimes.BinarySearch(x);
            if (idx >= 0) return idx;
            idx = ~idx;
            int best = -1;
            TimeSpan bestGap = TimeSpan.FromMinutes(2);
            foreach (var cand in new[] { idx - 1, idx })
            {
                if (cand < 0 || cand >= wTimes.Count) continue;
                var gap = (wTimes[cand] - x).Duration();
                if (gap <= bestGap) { bestGap = gap; best = cand; }
            }
            return best;
        }
        double sumD5 = 0, sumDw = 0;
        int pairs = 0;
        // Two offers that do not cover the same days change the ratio itself: then only cycles under today's rates count.
        var uneven = !offers5.Stated.Select(o => (o.From, o.Until, o.Factor)).SequenceEqual(offersW.Stated.Select(o => (o.From, o.Until, o.Factor)));
        foreach (var (c, _, _) in cycles5)
        {
            if (uneven && offers5.Stated.Concat(offersW.Stated).Any(o => c.Start < o.From && o.From <= at || c.Start < o.Until && o.Until <= at)) continue;
            double d5 = c.SettledEnd - c.SettledStart;
            if (d5 < 1.0) continue;
            int ws = NearestWeekly(c.Start), we = NearestWeekly(c.End);
            if (ws < 0 || we < 0 || wCycle[ws] != wCycle[we]) continue;
            double dw = wSettled[we] - wSettled[ws];
            if (dw < 0.2) continue;
            sumD5 += d5;
            sumDw += dw;
            pairs++;
        }
        bool hasObservedRatio = pairs >= 1 && sumDw > 0;
        double observedRatio = hasObservedRatio ? Math.Clamp(sumD5 / sumDw, 2.0, 8.0) : 4.0;

        bool usedCachedWeekly = !directWeekly.HasValue && !hasObservedRatio && cachedWeeklyRound.HasValue;
        long? fiveHourRound = direct5h ?? cachedFiveHourRound;
        long? weeklyRound = directWeekly
            ?? (hasObservedRatio && fiveHourRound.HasValue
                ? SafeLong(fiveHourRound.Value * (decimal)observedRatio)
                : cachedWeeklyRound
                    ?? (fiveHourRound.HasValue ? SafeLong(fiveHourRound.Value * (decimal)observedRatio) : null));
        if (!usedCachedWeekly && fiveHourRound.HasValue && weeklyRound.HasValue
            && SafeLong(fiveHourRound.Value * 1.5m) is { } floor && weeklyRound.Value < floor)
        {
            weeklyRound = SafeLong(fiveHourRound.Value * (decimal)observedRatio);
        }

        // 6. Remaining percent & left tokens.
        static double? ResolveRemaining(double? current, IReadOnlyList<AgCalibrationSample> hist)
        {
            if (current.HasValue) return current;
            if (hist.Count == 0) return null;
            var last = hist.MaxBy(h => h.CheckedAt);
            return Math.Round(Math.Clamp(100.0 - last.UsedPercent, 0.0, 100.0), 1);
        }
        static long? Left(long? round, double? rem) =>
            round.HasValue && rem.HasValue ? SafeLong(round.Value * (decimal)rem.Value / 100m) : null;

        // 7. Official-card API-equivalent USD of each whole round / what is left (persisted value when unpriceable).
        (decimal? LeftUsd, decimal? RoundUsd) ApiUsd(long? roundTok, double? remPct, decimal? cachedUsd)
        {
            decimal? rUsd = roundTok is > 0 && geminiUsdPerM is > 0m
                ? Math.Round(roundTok.Value * geminiUsdPerM.Value / 1_000_000m, 2)
                : cachedUsd;
            decimal? lUsd = rUsd.HasValue && remPct is { } rp && double.IsFinite(rp)
                ? Math.Round(rUsd.Value * (decimal)rp / 100m, 2)
                : null;
            return (LeftUsd: lUsd, RoundUsd: rUsd);
        }

        var fiveHourRem = ResolveRemaining(fiveHourCurrentRemaining, fiveHourHistory);
        var weeklyRem = ResolveRemaining(weeklyCurrentRemaining, weeklyHistory);
        var (fiveHourLeftUsd, fiveHourRoundUsd) = ApiUsd(fiveHourRound, fiveHourRem, cachedFiveHourRoundUsd);
        var (weeklyLeftUsd, weeklyRoundUsd) = ApiUsd(weeklyRound, weeklyRem, cachedWeeklyRoundUsd);

        // 8. What came after the reading, in the unit that the round was measured in.
        HeroSince? Since(DateTimeOffset? read, double? rem, long? round, decimal? usd, HeldOffers offers)
        {
            if (read is not { } from || from >= at || rem is not { } left || round is not > 0) return null;
            decimal used = 0m, tokens = 0m;
            // The round is that of now. What was used under another offer took another part of it.
            foreach (var to in offers.Stated.SelectMany(o => new[] { o.From, o.Until }).Where(edge => edge > from && edge < at).Append(at).Order().ToArray())
            {
                // An offer begins with the moment of its edge.
                var last = to.AddTicks(-1);
                var (equiv, tok) = RangeSum(from.AddTicks(1), last);
                used += equiv * OfficialOffers.Factor(offers.Stated, at) / OfficialOffers.Factor(offers.Stated, last);
                tokens += tok;
                from = last;
            }
            return HeroSince.Of(read.Value, left, SafeLong(tokens) ?? 0, used / avgEquivPerTok / round.Value, round, usd);
        }
        return (new AgWindowEstimate(fiveHourRound, Left(fiveHourRound, fiveHourRem), fiveHourRem, fiveHourLeftUsd, fiveHourRoundUsd,
                    Since(fiveHourReadAt, fiveHourRem, fiveHourRound, fiveHourRoundUsd, offers5)),
                new AgWindowEstimate(weeklyRound, Left(weeklyRound, weeklyRem), weeklyRem, weeklyLeftUsd, weeklyRoundUsd,
                    Since(weeklyReadAt, weeklyRem, weeklyRound, weeklyRoundUsd, offersW)));
    }

    private static HeroObservedColumn BuildObservedColumn(
        DateTimeOffset at,
        AntigravityObservationStore? store,
        ISnapshotRevisionTracker revisions,
        OverviewT3 turns,
        IReadOnlyList<AntigravityStepUsage>? agSteps,
        DateTimeOffset? callsThrough,
        PersistedHeroCache cache,
        ref bool dirty,
        CancellationToken token)
    {
        // A saved calibration can price a fresh reading, never supply its percentage.
        if (store is null) return new([]);

        var providerTurns = turns.Turns
            .Where(t => t.Provider == "google" && t.At.HasValue && t.Known.HasValue && t.Known.Value > 0m)
            .OrderBy(t => t.At!.Value)
            .ToArray();
        // Calibration filters to Gemini-bearing samples internally.
        AgTurnSample[] agTurns;
        if (agSteps is { Count: > 0 })
        {
            // Native transcript steps own every conversation they cover; a T3 turn stays only for a
            // conversation the ledger does not hold (for example one whose brain directory is gone).
            var covered = agSteps.Select(s => s.ConversationId).Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            var combined = new List<AgTurnSample>(agSteps.Count);
            foreach (var s in agSteps)
            {
                if (s.At < at && s.TotalTokens > 0)
                    combined.Add(new AgTurnSample(s.At, s.Model, s.TotalTokens, s.FreshInput, s.CachedInput, s.OutputTokens));
            }
            foreach (var t in providerTurns)
            {
                if (string.IsNullOrWhiteSpace(t.Session) || !covered.Contains(t.Session!))
                    combined.Add(new AgTurnSample(t.At!.Value, t.Model, t.Known!.Value, t.FreshInput, t.CachedInput, t.OutputTokens));
            }
            agTurns = [.. combined];
        }
        else
        {
            agTurns = [.. providerTurns.Select(t =>
                new AgTurnSample(t.At!.Value, t.Model, t.Known!.Value, t.FreshInput, t.CachedInput, t.OutputTokens))];
        }

        using var snapshot = store.OpenSnapshot(revisions);
        // Look back 30 days so previous rounds always keep calibration populated across resets and quiet periods.
        var view = snapshot.Project(at, at.AddDays(-30), at, null, token, out _);
        var windows = new List<HeroObservedWindow>();

        foreach (var inst in view.Instances)
        {
            // Group and duration belong to the same instance. Expired labels may
            // inform the fit but cannot compete with an active window.
            var gemini = inst.Pools.Where(p => string.Equals(p.GroupName ?? p.PoolName, "Gemini Models",
                StringComparison.OrdinalIgnoreCase) || p.GroupName is null &&
                p.PoolName.StartsWith("Gemini ", StringComparison.OrdinalIgnoreCase)).ToArray();
            // A reading that has only become old, or that nothing could be read after, is worth what it was when it was
            // read, until its round is over. Whatever a later reading leaves out or names otherwise is withdrawn.
            var newest = inst.Pools.Max(p => p.Last?.CheckedAt);
            AgPoint? Reading(AgPool? p) => p?.Current ?? (p?.Last?.ResetAt > at && p.Last.CheckedAt == newest
                && !p.Reasons.Contains("conflict") ? p.Last : null);
            AgPool? Latest(int seconds)
            {
                var read = gemini.Where(p => p.WindowSeconds == seconds && Reading(p)?.RemainingPercent is not null)
                    .OrderByDescending(p => Reading(p)!.CheckedAt).ToArray();
                if (read.Length > 1 && Reading(read[0])!.CheckedAt == Reading(read[1])!.CheckedAt)
                    return null;
                return read.FirstOrDefault();
            }
            var pool5 = Latest(18000);
            var poolW = Latest(604800);
            if (pool5 is null && poolW is null) continue;

            // A percentage read after the last known call would be priced with calls that are not there.
            AgCalibrationSample[] Samples(AgPool[] pools, AgPool? current)
            {
                if (current is null) return [];
                var history = current.History.AsEnumerable();
                if (current.MappingSource == "t3_cache_window_id")
                {
                    var oldName = current.WindowSeconds == 18000 ? "Gemini Models · 5-hour" : "Gemini Models · Weekly";
                    var first = current.History.Min(p => (DateTimeOffset?)p.CheckedAt) ?? Reading(current)!.CheckedAt;
                    history = history.Concat(pools.Where(p => p.PoolName == oldName && p.WindowSeconds == current.WindowSeconds)
                        .SelectMany(p => p.History).Where(h => h.CheckedAt < first));
                }
                return [.. history.Where(h => h.UsedPercent.HasValue && !(h.CheckedAt > callsThrough)).OrderBy(h => h.CheckedAt)
                    .Select(h => new AgCalibrationSample(h.CheckedAt, h.UsedPercent!.Value, h.ResetAt))];
            }
            var hist5 = Samples(gemini, pool5);
            var histW = Samples(gemini, poolW);
            // InstanceKey embeds BootId and changes on every restart; Owner is the stable
            // cross-restart identity for persisted hero calibration scope.
            var googleScope = inst.Owner ?? inst.InstanceKey;
            HeroObservedWindow? cached5h, cachedWk;
            lock (CacheGate)
            {
                var sameInstance = view.Instances.Length == 1
                    && !string.IsNullOrWhiteSpace(googleScope)
                    && cache.GoogleScope == googleScope;
                HeroObservedWindow? Kept(string kind, int minutes) => sameInstance && cache.GoogleByKind.GetValueOrDefault(kind) is { } kept
                    && !OfficialOffers.Between("google", minutes, kept.ObservedAt ?? at, at) ? kept : null;
                (cached5h, cachedWk) = (Kept("5h", 300), Kept("weekly", 10080));
            }

            // A combined usage stream is not proof of spending on any
            // particular instance. Keep native readings on the detail page.
            var (est5, estW) = CalibrateAntigravityWindows(
                hist5, Reading(pool5)?.RemainingPercent,
                histW, Reading(poolW)?.RemainingPercent,
                view.Instances.Length == 1 ? agTurns : [], at,
                cached5h?.RoundTokens, cachedWk?.RoundTokens,
                cached5h?.ApiRefRoundUsd, cachedWk?.ApiRefRoundUsd,
                Reading(pool5)?.CheckedAt, Reading(poolW)?.CheckedAt);

            foreach (var (kind, pool, est) in new[] { ("5h", pool5, est5), ("weekly", poolW, estW) })
            {
                if (Reading(pool) is not { RemainingPercent: not null } reading || !est.RemainingPercent.HasValue) continue;
                var label = pool!.GroupName ?? pool.PoolName;
                var obsAt = reading.CheckedAt;
                var resetAt = reading.ResetAt;
                var winLabel = kind == "5h" ? "5 小时" : "7 天周窗";
                var builtWin = new HeroObservedWindow(kind, winLabel, label, est.RemainingPercent.Value, obsAt, resetAt,
                    est.LeftTokens, est.RoundTokens, est.ApiRefLeftUsd, est.ApiRefRoundUsd);
                if (pool.Current is not null && est.RoundTokens.HasValue && view.Instances.Length == 1 && !string.IsNullOrWhiteSpace(googleScope))
                {
                    lock (CacheGate)
                    {
                        if (cache.GoogleScope != googleScope)
                        {
                            cache.GoogleScope = googleScope;
                            cache.GoogleByKind.Clear();
                        }
                        if (!cache.GoogleByKind.TryGetValue(kind, out var old)
                            || old.RemainingPercent != builtWin.RemainingPercent
                            || old.RoundTokens != builtWin.RoundTokens
                            || old.ApiRefRoundUsd != builtWin.ApiRefRoundUsd)
                        {
                            cache.GoogleByKind[kind] = builtWin;
                            dirty = true;
                        }
                    }
                }
                // Never saved: the next answer counts it anew.
                windows.Add(builtWin with { Since = est.Since });
            }
        }

        // Keep 5h first, weekly second.
        windows.Sort((a, b) => string.CompareOrdinal(a.WindowKind, b.WindowKind));
        return new([.. windows]);
    }

    private static long? SafeLong(decimal value)
    {
        if (value < 0m || value > OverviewUsageProjector.MaxSafe) return null;
        return (long)Math.Round(value, MidpointRounding.AwayFromZero);
    }
}
