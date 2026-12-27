namespace TokenScope.Core.Domain;

/// <summary>Compatibility projection of the active v2 ruler; legacy fit-only fields stay unset.</summary>
public sealed record ModelQuotaForecastSnapshot(
    DateTimeOffset GeneratedAt,
    string State,
    string? Reason,
    ModelQuotaForecastWindow? Window,
    ModelQuotaForecastFit Fit,
    IReadOnlyList<ModelQuotaForecastModel> Models,
    ModelQuotaForecastProjection? Mix)
{
    public int SchemaVersion => 1;
    public string Provider => "codex";
    [System.Text.Json.Serialization.JsonInclude]
    internal CodexCapacity? Capacity { get; init; }
}

public sealed record ModelQuotaForecastWindow(
    string WindowName,
    int? WindowMinutes,
    double UsedPercent,
    double RemainingPercent,
    DateTimeOffset ObservedAt,
    DateTimeOffset? ResetsAt);

public sealed record ModelQuotaForecastFit(
    DateTimeOffset? FitFrom,
    DateTimeOffset? FitTo,
    int CycleCount,
    int SegmentCount,
    int ExcludedGapSegmentCount,
    int ExcludedExternalSegmentCount,
    double? SegmentMedianErrorPercent,
    double? PooledPercentPerMillionTokens,
    double? BacktestModelErrorPercent,
    double? BacktestPooledErrorPercent,
    int BacktestDays)
{
    /// <summary>Share of fitted tokens whose service tier is known.</summary>
    public double? ServiceTierCoveragePercent { get; init; }

    /// <summary>Share of fitted tokens spent in Fast or Ultrafast mode.</summary>
    public double? FastTokenSharePercent { get; init; }

    /// <summary>Allowance multiplier applied to Fast-mode tokens.</summary>
    public double? FastAllowanceMultiplier { get; init; }

    /// <summary>
    /// False for the per-model, per-tier schedule in v2.
    /// </summary>
    public bool FastMultiplierEstimated { get; init; }

    /// <summary>Fitted segments in which Fast mode is a real share.</summary>
    public int FastEvidenceSegmentCount { get; init; }

    /// <summary>
    /// Segments skipped because their tokens' service tier is unknown.
    /// </summary>
    public int ExcludedUnknownTierSegmentCount { get; init; }
    public int ExcludedUnverifiedContextSegmentCount { get; init; }
    public int RateCardCalibrationSegments { get; init; }
    public double RateCardCalibrationPoints { get; init; }
}

public sealed record ModelQuotaForecastModel(
    string ModelKey,
    string Label,
    double? PercentPerMillionTokens,
    string Confidence,
    long FitTokens,
    int FitSegmentCount,
    long RecentTokens,
    double RecentShare,
    double? RecentPercentPerHour,
    double? RemainingTokens,
    double? ActiveTokensPerHour,
    double? HoursIfOnlyThisModel,
    bool? LastsUntilReset)
{
    public long RecentSubagentTokens { get; init; }
    public double? RateCardTokensPerPoint { get; init; }

    /// <summary>Share of this model's recent tokens spent in Fast mode.</summary>
    public double? FastShare { get; init; }

    /// <summary>Remaining tokens if all of them ran in Standard mode.</summary>
    public double? RemainingTokensAtStandard { get; init; }
}

public sealed record ModelQuotaForecastProjection(
    string Basis,
    double RecentHours,
    double? PredictedPercentPerHour,
    double? ObservedPercentPerHour,
    double? HoursToExhaustion,
    DateTimeOffset? EstimatedExhaustedAt,
    bool? LastsUntilReset)
{
    public double? ObservedHours { get; init; }
    public double? ObservedHoursToExhaustion { get; init; }
    public bool? ObservedLastsUntilReset { get; init; }
    public long? ObservedMixTokens { get; init; }
    public double? ObservedMixPercentagePoints { get; init; }
    public bool ObservedMixHasSourceGaps { get; init; }
}

/// <param name="ServiceTier">
/// The Codex service tier in effect ("priority" is Fast mode), or null when
/// no tier was recorded for the session at that time.
/// </param>
public sealed record ModelTokenBucket(
    DateTimeOffset BucketStart,
    string ModelKey,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    long TotalTokens,
    string? ServiceTier = null)
{
    public long SubagentTokens { get; init; }
}

public sealed record ModelQuotaForecastInputs(
    IReadOnlyList<QuotaRunwayObservation> Quota,
    IReadOnlyList<ModelTokenBucket> Tokens,
    IReadOnlyList<DateTimeOffset> SourceGapBuckets,
    int BucketSeconds);
