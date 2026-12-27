using System.Text.Json.Serialization;

namespace TokenScope.Core.Domain;

// Raw identity is confined to the read model. It must not reach the wire.
// AvailableAt records when the row and evidence used to assemble it were
// available. It is not the effective meter time or a settlement watermark.
internal sealed record ForecastReading(
    DateTimeOffset At, DateTimeOffset Fetched, DateTimeOffset Reset, double Used, string Source,
    string? Account = null, string Plan = "pro", string Limit = "codex", int Minutes = 10080,
    string Window = "primary", bool Break = false, bool ConfirmedReset = false,
    string? Session = null, TimeSpan? ResponseLag = null, DateTimeOffset? EffectiveAt = null,
    DateTimeOffset? Earliest = null, DateTimeOffset? Latest = null, string? Family = null,
    double? Step = null, string Rounding = "unknown", string Censor = "auto",
    string? SnapshotKey = null, bool ClockAmbiguous = false, bool VerifiedOpening = false,
    bool HasNativeAccountId = false, DateTimeOffset? AvailableAt = null);

// The same immutable call appears in the timeline, reset and calibration
// indexes. Copy references rather than each timestamp and token counter.
internal sealed record ForecastCall(
    DateTimeOffset At, string Model, string Tier, long Input, long Cached, long Output, long Reasoning,
    long Tokens, bool Subagent = false, long CacheWrite = 0, string? Account = null, DateTimeOffset? PairedReset = null,
    string Limit = "codex", DateTimeOffset? ChargeEarliest = null, DateTimeOffset? ChargeLatest = null,
    DateTimeOffset? AvailableAt = null)
{
    // Only a native meter paired to this exact event can prove the account.
    // Keep this proof local and out of the serialized forecast/replay format.
    internal bool HasNativeAccountId { get; init; }
}

internal sealed record ForecastBalance(
    DateTimeOffset At, string? Balance, bool HasCredits, bool Unlimited, string Plan,
    string Limit, DateTimeOffset? Reset, string? Account = null, long? BalanceE10 = null,
    double? Used = null, int? Minutes = null, string? Session = null);

internal sealed record ForecastInput(
    IReadOnlyList<ForecastReading> Readings, IReadOnlyList<ForecastCall> Calls,
    IReadOnlyList<DateTimeOffset> Gaps, IReadOnlyList<ForecastBalance> Balances,
    ForecastReading? Unanchored = null,
    IReadOnlyList<ForecastReading>? UnanchoredReadings = null);

[JsonDerivedType(typeof(Estimate))]
[JsonDerivedType(typeof(Unavailable))]
internal abstract record ForecastValue
{
    public ForecastValue Scale(double factor) => this is Estimate e
        ? new Estimate(e.Value * factor, e.Low * factor, e.High * factor) : this;

    public ForecastValue Times(ForecastValue other) => (this, other) switch
    {
        (Estimate e, Estimate f) => new Estimate(e.Value * f.Value, e.Low * f.Low, e.High * f.High),
        (Unavailable, _) => this,
        _ => other
    };
}

internal sealed record Estimate(double Value, double Low, double? High) : ForecastValue
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OneSided => High is null ? "lower" : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason => High is null ? "量化带的分母可趋于零，无法推出有限上界。" : null;
    public static Estimate Exact(double value) => new(value, value, value);
}

internal sealed record Unavailable(string ReasonCode, string Detail) : ForecastValue
{
    [JsonPropertyName("unavailable")]
    public bool IsUnavailable => true;
}

// Each row spends the same included pool on one model. Component prices
// are separate from estimates using that model's recorded token composition.
internal sealed record CodexTokenRange(decimal Low, decimal? High);
internal sealed record CapacityAtPrice(decimal UnitsPerMillion, CodexTokenRange FullTokens, CodexTokenRange RemainingTokens);
internal sealed record CapacityByPrice(CapacityAtPrice Input, CapacityAtPrice Cached, CapacityAtPrice Output);
internal sealed record MixTokenEstimate(decimal Value, decimal Low, decimal? High);
// Point estimates calibrated to one model's meter steps. The measured mix
// and the alternative input / output ranges retain their own meaning.
internal sealed record MeteredTokenEstimate(long FullTokens, long RemainingTokens, double RemainingPercent,
    decimal ApiRefRoundUsd, decimal UsdPerMillion)
{
    // Says that the figures were not measured in the round on screen. A page can print it as it is.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
    // How many times faster than Astra it drains the pool per dollar, both measured in the round of these figures.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? WeightRatio { get; init; }
}
internal sealed record HistoricalTokenMix(long UncachedInputTokens, long CachedInputTokens, long OutputTokens,
    long TotalTokens, int Calls, DateTimeOffset From, DateTimeOffset Through, decimal UnitsPerMillion,
    MixTokenEstimate FullTokens, MixTokenEstimate RemainingTokens)
{
    [JsonIgnore] public decimal? StandardApiUsdPerMillion { get; init; }
}
internal sealed record CodexCapacityModel(string ModelId, CodexTokenRange? FullTokens,
    CodexTokenRange? RemainingTokens, string BasisText)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CapacityByPrice? ByPrice { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HistoricalTokenMix? HistoryMix { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MeteredTokenEstimate? Metered { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HistoryMixReason { get; init; }
}
internal sealed record CompletedQuotaUsage(int Cycles, decimal MedianTokens);
internal sealed record CodexCapacity(IReadOnlyList<CodexCapacityModel> Models, string BasisText)
{
    public int Version => 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompletedQuotaUsage? CompletedUsage { get; init; }
}
internal sealed record CodexUnsettledUsage(DateTimeOffset From, DateTimeOffset Through,
    int Calls, long Tokens, double? Units, long UnpricedTokens);

internal sealed record QuotaForecastV2(
    DateTimeOffset GeneratedAt, ForecastAccount Account, ForecastWindow Window,
    ForecastRuler Ruler, IReadOnlyList<RulerHistoryEntry> RulerHistory,
    IReadOnlyList<ForecastModel> Models, ForecastPace Pace, ForecastValidation Validation,
    ForecastCredits Credits, ForecastDiagnostics Diagnostics)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodexCapacity? Capacity { get; init; }
    public IReadOnlyList<WindowOverview> Windows { get; init; } = [];
    public IReadOnlyList<UnanchoredWindow> UnanchoredWindows { get; init; } = [];
    public required Binding Binding { get; init; }
    public required ForecastQuality Quality { get; init; }
    [JsonIgnore]
    public CalibrationArchive? Calibration { get; init; }
    [JsonIgnore]
    public IReadOnlyList<AlarmReversal> Reversals { get; init; } = [];
    [JsonIgnore]
    public QuotaWindowEvidence Evidence { get; init; } = new();
    [JsonIgnore]
    public QuotaWindowEvidence? CapacityEvidence { get; init; }
    [JsonIgnore]
    public QuotaWindowEvidence? PreviousCapacity { get; init; }
    public int SchemaVersion => 2;
    public string Provider => "codex";
}

internal sealed record ForecastAccount(string Scope, string Plan, string LimitId, string Evidence);
internal sealed record SourceAge(string Source, DateTimeOffset LastAt);
internal sealed record Freshness(long? AgeSeconds, string State, IReadOnlyList<SourceAge> Sources);
internal sealed record Quantization(string Mode, string Text);
// A conditional spend plan, not a change to the provider's last reading or its quantization.
internal sealed record LocalQuotaReserve(DateTimeOffset From, DateTimeOffset Through, int Calls,
    double Units, Estimate Points, Estimate RemainingPoints, ForecastValue Hours60m, ForecastValue Hours24h)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Estimate? TripleRemainingPoints { get; init; }
}
internal sealed record ReversalEvidence(string Rule, DateTimeOffset ConfirmedAt, DateTimeOffset At,
    double Point, Estimate Predicted, Estimate Observed);
internal sealed record AlarmReversal(string WindowKey, ReversalEvidence Evidence);
internal sealed record Binding(string? WindowKey, string Metric, ForecastValue HoursToExhaustion, string ResetOrder, string Basis);
internal sealed record UnanchoredWindow(string WindowName, int WindowMinutes, string LimitId,
    DateTimeOffset ObservedAt, double UsedPercent);

internal sealed record WindowOverview : ForecastWindow
{
    public WindowOverview(ForecastWindow source, ForecastPace pace) : base(source) => Pace = pace;
    public ForecastPace Pace { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodexCapacity? Capacity { get; init; }
}
internal record ForecastWindow(
    string WindowName, int? WindowMinutes, string LimitId, DateTimeOffset? ObservedAt,
    DateTimeOffset? FetchedAt, DateTimeOffset? ResetsAt, double? UsedPercent, double? RemainingPercent,
    ForecastValue RemainingPoints, Quantization Quantization, string Phase, Freshness Freshness)
{
    public string? WindowKey { get; init; }
    public string AccountKey { get; init; } = "local";
    public string? AccountKeySource { get; init; }
    public string Plan { get; init; } = "unknown";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasConflict { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodexUnsettledUsage? Unsettled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalQuotaReserve? LocalReserve { get; init; }
}

internal sealed record ExcludedSpan(DateTimeOffset From, DateTimeOffset To, double Points, string Reason);
internal sealed record ChangeCandidate(
    DateTimeOffset Since, ForecastValue RecentUnitsPerPoint, double Ratio, string Status, string Text);
internal sealed record RulerChange(string Level, string State, ForecastValue? From, ForecastValue? To,
    DateTimeOffset? At, double? Point, string Basis, string Text)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JointBounds? Alpha { get; init; }
    public string[] AffectedModels { get; init; } = [];
    public JointConflictRow[] Conflict { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FallBoundary? Boundary { get; init; }

    // An earlier unresolved rise can coexist with a later fall. This is
    // a one-level display link, never a replacement event or a score.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RulerChange? RelatedChange { get; init; }

    // When H2 is unresolved, retain the independent L2 candidate as reported.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RulerChange? L2Candidate { get; init; }
}

// Bounds here condition on one unchanged card estimate and the measured
// speed in each horizon. They are not central forecasts or LP results.
internal sealed record RequiredSnapshotAge(double GreaterThanSeconds, double HighPercent,
    DateTimeOffset HighAt, double LowPercent, DateTimeOffset LowAt);
internal sealed record OldPoolLimit(object RemainingPointsUpper, object Hours60mUpper, object Hours24hUpper);
internal sealed record LowPoolEstimate(ForecastValue RemainingPoints, ForecastValue Hours60m, ForecastValue Hours24h);
internal sealed record FallBoundary(double HighPercent, DateTimeOffset HighAt, object UsedLower, object Lag,
    OldPoolLimit Old, LowPoolEstimate Low, string Detail);
internal sealed record OldModelLimit(object RemainingTokensUpper, object Hours60mUpper, object Hours24hUpper);
internal sealed record LowModelEstimate(ForecastValue RemainingTokens, ForecastValue Hours60m, ForecastValue Hours24h);
internal sealed record ModelFallBoundary(OldModelLimit Old, LowModelEstimate Low);

internal sealed record Coverage(int Hits, int Tests)
{
    public int Partial { get; init; }
    public int Censored { get; init; }
}
internal sealed record Horizon(int N, int K, double? ExpectedCoverage, int Hits, int Tests, string Source);
internal sealed record PairedTokens(string Model, string Tier, long Tokens);
internal sealed record ForecastRuler(
    ForecastValue UnitsPerPoint, string Basis, string BasisText, double PairedPoints, double PairedUnits,
    long PairedTokens, IReadOnlyList<PairedTokens> PairedTokensByModel,
    double OpeningOffsetUnits, double OpenTailUnits, IReadOnlyList<ExcludedSpan> ExcludedSpans,
    double ExternalPoints, ChangeCandidate? ChangeCandidate, string RangeMethod, Coverage RangeCoverage, RulerChange Change)
{
    public JointRulerView? Joint { get; init; }
}
internal sealed record RulerHistoryEntry(
    DateTimeOffset ResetsAt, string Plan, object UnitsPerPoint, double Points, double MaxPercent,
    IReadOnlyList<string> Notes, DateTimeOffset? ClosedAt, string CloseReason);

internal sealed record ModelRecent(int Hours, long Tokens, int Calls, long SubagentTokens, double Share,
    object Units, object UnitShare, ModelWallPace Wall60m, ModelWallPace Wall24h);
internal sealed record ModelWallPace(
    DateTimeOffset From, DateTimeOffset To, double TokensPerHour, object UnitsPerHour,
    ForecastValue EstimatedPointsPerHour, long UnpricedTokens, long PostLimitTokens);
internal sealed record CompositionRange(double Low, double High, int Hours);
internal sealed record TierMix(double Standard, double Fast, double Ultrafast, double Unknown);
internal sealed record ModelComposition(long FreshInput, long CachedInput, long Output, long Reasoning,
    string ProfileWindow);
internal sealed record ModelPrice(
    string Version, string Source, decimal? FreshPerM, decimal? CachedPerM, decimal? OutputPerM,
    double? IncludedMultiplier, double? PaidMultiplier, string Url);
internal sealed record TierComparison(ForecastValue TokensPerPoint, ForecastValue RemainingTokens);
internal sealed record ForecastScenario(string Id, string Label, ForecastValue TokensPerPoint,
    ForecastValue RemainingTokens, ForecastValue Hours, string ResetOrder);
internal sealed record ForecastModel(
    string ModelId, string Label, ModelRecent Recent, TierMix TierMix, ModelComposition Composition,
    ModelPrice Price, ForecastValue UnitsPerMillionTokens, ForecastValue TokensPerPoint,
    ForecastValue RemainingTokens, ForecastValue HoursAtCurrentThroughput,
    TierComparison StandardOnly, TierComparison FastOnly, IReadOnlyList<ForecastScenario> Scenarios,
    string Basis, string BasisText, IReadOnlyList<string> ReasonCodes, object CompositionRange,
    object KDiagnostic)
{
    public JointModelView? Joint { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelFallBoundary? Boundary { get; init; }
}

internal sealed record PlanRateScenario(double? UnitsPerHour, ForecastValue HoursToExhaustion, string ResetOrder);
internal sealed record WallPace(double? UnitsPerHour, double TokensPerHour, ForecastValue HoursToExhaustion,
    DateTimeOffset ProjectedFrom, string ResetOrder)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long PostLimitTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlanRateScenario? AllAtPlanRate { get; init; }
}
internal sealed record OfficialTrend(double? PointsPerHour, object HoursToExhaustion, DateTimeOffset ProjectedFrom,
    string ResetOrder, DateTimeOffset? FirstObservedAt, DateTimeOffset? LastObservedAt, double? CoverageHours);
internal sealed record IdlePace(double IdleMinutes, double LastActiveRate, DateTimeOffset From,
    DateTimeOffset To, ForecastValue HoursToExhaustion);
internal sealed record ForecastPace(WallPace Wall60m, WallPace Wall24h, OfficialTrend OfficialTrend24h,
    double? ResetInHours, bool ResetFirst, IdlePace? Idle);
internal sealed record ForecastValidation(double? RollingMae, double? RollingMape, int NWindows, int NTests,
    Coverage IntervalHitRate, DateTimeOffset? CalibrationAsOf, Horizon Next10, Horizon ToWindowEnd,
    double? TokenMape);
internal sealed record CreditPace(object CreditsPerHour, ForecastValue HoursToExhaustion, ForecastValue CreditsToReset);
internal sealed record CreditBurn(CreditPace Wall60m, CreditPace Wall24h, string Basis,
    IReadOnlyList<CreditScenario> Scenarios);
internal sealed record CreditScenario(string Id, string Label, ForecastValue Ratio,
    CreditPace Wall60m, CreditPace Wall24h, int Segments);
[JsonDerivedType(typeof(ObservedCredits))]
[JsonDerivedType(typeof(MissingCredits))]
internal abstract record ForecastCredits(string State)
{
    public object Burn { get; init; } = new Unavailable("observations_missing", "尚无同窗余额扣减记录。");
}
internal sealed record ObservedCredits(bool HasCredits, bool Unlimited, string Balance,
    DateTimeOffset? LastChangedAt, string State) : ForecastCredits(State);
internal sealed record MissingCredits() : ForecastCredits("unknown")
{
    public bool Unavailable => true;
    public string ReasonCode => "observations_missing";
    public string Detail => "未读到同账户、同窗的余额观测。";
}
internal sealed record ForecastDiagnostics(
    double ComputeMs, int ResponsesInWindow, long UnknownTierTokens, long UnpricedTokens,
    IReadOnlyList<string> SourceGaps, IReadOnlyList<long> RawResetSeconds,
    double? RangeLow, double? RangeHigh, double? ChangeP05, double? ChangeP95,
    int CalibrationTests, IReadOnlyList<ModelCost> ModelCosts, BalanceCheck? BalanceCheck,
    int ResetToleranceSeconds)
{
    public double ReadMetersMs { get; init; }
    public double ReadCalibrationMs { get; init; }
}
internal sealed record ModelCost(string ModelId, long Tokens, int Calls, double? IncludedUnits,
    double? PaidCredits, double? ApiUsd, string ApiUrl, DateOnly CheckedOn);
internal sealed record BalanceCheck(DateTimeOffset From, DateTimeOffset To, decimal NetDecrease,
    double? PaidScenario, int Increases, int Decreases);
