namespace TokenScope.Core.Domain;

public sealed record TokenAnalyticsFilter(
    string? SessionId = null,
    string? ProjectId = null,
    string? Model = null,
    string? Tool = null,
    string? Agent = null);

public sealed record TokenFlowQuery(
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    int BucketSeconds = 5,
    bool IncludeEmptyBuckets = true,
    string GroupBy = "none",
    int SeriesLimit = 12,
    int PointLimit = 600,
    TokenAnalyticsFilter? Filter = null);

public sealed record TokenFlowAnalysisSnapshot(
    DateTimeOffset GeneratedAt,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    int RequestedBucketSeconds,
    int BucketSeconds,
    int SeriesLimit,
    int PointLimit,
    bool Downsampled,
    string GroupBy,
    string AttributionPolicy,
    TokenAnalyticsFilter Filter,
    TokenFlowCoverageSummary Coverage,
    IReadOnlyList<TokenFlowSeries> Series)
{
    public int SchemaVersion => 3;
    public string Provider => "codex";
}

public sealed record TokenFlowSeries(
    string Key,
    string Label,
    string Attribution,
    long TotalTokens,
    TokenFlowCoverageSummary Coverage,
    IReadOnlyList<TokenFlowAnalysisPoint> Points)
{
    public ProjectIdentity? Project { get; init; }

    public ProvenanceGrade CostProvenance { get; init; } =
        ProvenanceGrade.DerivedEstimate;
}

public sealed record TokenFlowAnalysisPoint(
    DateTimeOffset BucketStart,
    int BucketSeconds,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens,
    int SampleCount,
    bool HasSamples,
    string? GapReason,
    string Coverage,
    ProvenanceGrade Provenance)
{
    public string TimeCoverageState { get; init; } = HasSamples
        ? TokenFlowCoverageStates.Exact
        : TokenFlowCoverageStates.Unavailable;
}

public sealed record TokenFlowCoverageSummary(
    string State,
    int ObservedPointCount,
    int FilledGapPointCount,
    long ObservedSampleCount,
    double CoveragePercent,
    IReadOnlyList<string> SourceCoverageStates)
{
    public int NoEventPointCount { get; init; }
    public int PendingPointCount { get; init; }
}

public sealed record TokenBurnWindow(
    int WindowMinutes,
    string State,
    string? Reason,
    long? TotalTokens,
    double? TokensPerMinute,
    long SampleCount,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt,
    ProvenanceGrade Provenance);

public sealed record QuotaRunwaySnapshot(
    string State,
    string? Reason,
    string? WindowName,
    double? UsedPercent,
    int? WindowMinutes,
    DateTimeOffset? ObservedAt,
    DateTimeOffset? ResetsAt,
    double? BurnPercentPerHour,
    double? EstimatedMinutesRemaining,
    DateTimeOffset? EstimatedExhaustedAt,
    bool? LastsUntilReset,
    int SampleCount,
    string Confidence,
    ProvenanceGrade Provenance)
{
    public string? Source { get; init; }
    public DateTimeOffset? ObservationStartedAt { get; init; }
    public DateTimeOffset? ObservationEndedAt { get; init; }
    public double? CoverageMinutes { get; init; }
    public int DistinctValueCount { get; init; }
    public string SlopeStability { get; init; } = "unknown";
    public IReadOnlyList<QuotaRunwayModeSnapshot> Modes { get; init; } = [];
    public string SourceMetric { get; init; } = "none";
    [System.Text.Json.Serialization.JsonInclude]
    internal ForecastPace? Pace { get; init; }
}

public sealed record QuotaRunwayModeSnapshot(
    string Mode,
    string State,
    string? Reason,
    double? BurnPercentPerHour,
    double? EstimatedMinutesRemaining,
    DateTimeOffset? EstimatedExhaustedAt,
    bool? LastsUntilReset,
    int SampleCount,
    DateTimeOffset? ObservationStartedAt,
    DateTimeOffset? ObservationEndedAt,
    double CoverageMinutes,
    int ActiveIntervalCount,
    double? ActiveDutyCyclePercent,
    string Confidence,
    ProvenanceGrade Provenance)
{
    public string SourceMetric { get; init; } = "none";
    public int? HorizonMinutes { get; init; }
}

public sealed record ContextRunwayReading(
    DateTimeOffset ObservedAt, long ContextTokens, long ContextWindow, long RemainingTokens);

public sealed record ContextRunwayInterval(string Method, int Rank, double? GrowthLow, double? GrowthHigh,
    double? MinutesLow, double? MinutesHigh, string? OneSided);

public sealed record ContextRunwaySnapshot(
    string State,
    string? Reason,
    string? SessionId,
    long? ContextWindow,
    long? CurrentContextTokens,
    double? GrowthTokensPerMinute,
    double? EstimatedMinutesRemaining,
    DateTimeOffset? EstimatedExhaustedAt,
    int SampleCount,
    string Confidence,
    string ObservationSource,
    ProvenanceGrade Provenance)
{
    public string Source => ObservationSource;
    public ContextRunwayReading? Latest { get; init; }
    public string ReasonCode { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool IsStale { get; init; }
    public int PairCount { get; init; }
    public int DistinctTimeCount { get; init; }
    public ContextRunwayInterval Interval { get; init; } =
        new("no_elapsed_pair", 0, null, null, null, null, null);
    public DateTimeOffset? ObservationStartedAt { get; init; }
    public DateTimeOffset? ObservationEndedAt { get; init; }
    public double? CoverageMinutes { get; init; }
    public int DistinctValueCount { get; init; }
    public string SlopeStability { get; init; } = "unknown";
}

public sealed record RunwayAnalyticsSnapshot(
    DateTimeOffset GeneratedAt,
    TokenAnalyticsFilter Filter,
    IReadOnlyList<TokenBurnWindow> TokenBurn,
    QuotaRunwaySnapshot Quota,
    ContextRunwaySnapshot Context)
{
    public int SchemaVersion => 2;
    public int ContractVersion => 2;
    public string Provider => "codex";
}

public sealed record UsageReportQuery(
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    string Period = "day",
    string GroupBy = "none",
    int DimensionLimit = 50,
    int RowLimit = 10_000,
    TokenAnalyticsFilter? Filter = null,
    int TimeZoneOffsetMinutes = 0,
    string? TimeZone = null);

public sealed record UsageReportSnapshot(
    DateTimeOffset GeneratedAt,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    string Period,
    string TimeZone,
    string GroupBy,
    string AttributionPolicy,
    TokenAnalyticsFilter Filter,
    IReadOnlyList<UsageReportRow> Rows,
    UsageReportTotals Totals,
    bool Truncated)
{
    public int SchemaVersion => 1;
    public string Provider => "codex";
    public DateTimeOffset From => WindowStart;
    public DateTimeOffset To => WindowEnd;
}

public sealed record UsageReportRow(
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    string DimensionKey,
    string DimensionLabel,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens,
    long SampleCount,
    int SessionCount,
    string Coverage,
    decimal? CostAmount,
    string CostCurrency,
    string CostSource,
    ProvenanceGrade Provenance)
{
    public ProjectIdentity? Project { get; init; }

    public ProvenanceGrade CostProvenance { get; init; } =
        ProvenanceGrade.DerivedEstimate;

    public long CreditPricedTokens { get; init; }

    public long CreditUnpricedTokens { get; init; }

    public int TechnicalTaskCount { get; init; }

    public int AuxiliarySessionCount { get; init; }

    /// <summary>
    /// Exact-token partition for this report row. A descendant's own exact
    /// delta is represented once as Family at its proven task boundary;
    /// copied fork history remains provenance-only and is never additive.
    /// </summary>
    public ExactTokenAttribution ExactTokenAttribution { get; init; } =
        ExactTokenAttribution.Empty;

    public double CreditCoveragePercent =>
        TotalTokens <= 0
            ? 100
            : Math.Clamp(CreditPricedTokens * 100d / TotalTokens, 0, 100);
}

public sealed record UsageReportTotals(
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens,
    long SampleCount,
    int SessionCount,
    decimal? CostAmount,
    string CostCurrency,
    string CostSource,
    ProvenanceGrade Provenance)
{
    public ProvenanceGrade CostProvenance { get; init; } =
        ProvenanceGrade.DerivedEstimate;

    public long CreditPricedTokens { get; init; }

    public long CreditUnpricedTokens { get; init; }

    public int TechnicalTaskCount { get; init; }

    public int AuxiliarySessionCount { get; init; }

    /// <summary>
    /// Exact-token partition for the complete report window. It is additive
    /// with TotalTokens; inherited fork history is deliberately zero.
    /// </summary>
    public ExactTokenAttribution ExactTokenAttribution { get; init; } =
        ExactTokenAttribution.Empty;

    public double CreditCoveragePercent =>
        TotalTokens <= 0
            ? 100
            : Math.Clamp(CreditPricedTokens * 100d / TotalTokens, 0, 100);
}

/// <summary>
/// A fail-closed accounting partition for exact local token deltas.
/// Direct is the task/root session's own delta; Family is a uniquely proven
/// descendant's own delta aggregated at that task boundary; Inherited is
/// copied fork provenance and must never be included in arithmetic; and
/// Unresolved retains exact data that cannot be safely attached to a task.
/// </summary>
public sealed record ExactTokenAttribution(
    long DirectExactTokens,
    long FamilyExactTokens,
    long InheritedExactTokens,
    long UnresolvedExactTokens)
{
    public static ExactTokenAttribution Empty { get; } = new(0, 0, 0, 0);

    public long ConservedExactTokens =>
        DirectExactTokens
        + FamilyExactTokens
        + InheritedExactTokens
        + UnresolvedExactTokens;

    public bool InheritedIsProvenanceOnly => InheritedExactTokens == 0;
}

public sealed record QuotaHistoryPoint(
    DateTimeOffset ObservedAt,
    string WindowName,
    double UsedPercent,
    double RemainingPercent,
    DateTimeOffset? ResetsAt,
    string Source,
    ProvenanceGrade Provenance)
{
    public string? SeriesKey { get; init; }

    public bool BreakBefore { get; init; }

    // Keep the start for every sampled point. The overview can clip the last point of a run.
    internal DateTimeOffset? SampledSince { get; init; }
    internal bool HasLaterInRun { get; init; }
    internal bool LocalReset { get; init; }

    // A run ending at its own start covers no earlier time. A gap or BreakBefore already separates it.
    internal DateTimeOffset? CoverageAtEnd => SampledSince == ObservedAt ? null : SampledSince;

    /// <summary>First actual reading of a sampled run, sent only on its last retained point.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ContinuousSince
    {
        get => HasLaterInRun ? null : CoverageAtEnd;
        init => SampledSince = value;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public int? WindowMinutes { get; init; }
}

public sealed record QuotaResetEvent(
    DateTimeOffset ObservedAt,
    string WindowName,
    double BeforeUsedPercent,
    double AfterUsedPercent)
{
    public string? SeriesKey { get; init; }

    /// <summary>Time of the reading behind BeforeUsedPercent, even if sampled out. Only sent with account history.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? BeforeObservedAt { get; init; }
}

/// <summary>Two local readings straddled a window change, without an account confirmation.</summary>
public sealed record QuotaLocalBoundary(
    DateTimeOffset ObservedAt,
    DateTimeOffset PreviousObservedAt,
    string WindowName,
    double BeforeUsedPercent,
    double AfterUsedPercent,
    DateTimeOffset PreviousResetsAt,
    DateTimeOffset ResetsAt)
{
    public string Source => QuotaSources.CodexLocalJsonl;
}

/// <summary>Verified app-server readings of one window and series in this response, inclusive.</summary>
public sealed record QuotaHistoryAccountRun(
    string WindowName,
    string? SeriesKey,
    DateTimeOffset From,
    DateTimeOffset Through,
    string AccountKey)
{
    public string AccountKeySource => "codex_account_id";

    public IReadOnlyList<DateTimeOffset> ResetTimes { get; init; } = [];

    // Most times refer to events already in the series. A different login's
    // later deadline can suppress a real reset in that older, unscoped list.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QuotaResetEvent>? AdditionalResets { get; init; }
}

public sealed record QuotaHistorySnapshot(
    DateTimeOffset GeneratedAt,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    IReadOnlyList<QuotaHistoryPoint> Points,
    IReadOnlyList<QuotaResetEvent> ResetEvents)
{
    public IReadOnlyList<QuotaLocalBoundary> LocalBoundaries { get; init; } = [];

    /// <summary>Null when not requested. An empty array means no displayed poll could be verified.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QuotaHistoryAccountRun>? AccountRuns { get; init; }

    public int SchemaVersion => 1;

    public string Provider => "codex";
}

public sealed record QuotaRunwayObservation(
    DateTimeOffset ObservedAt,
    string WindowName,
    double UsedPercent,
    int? WindowMinutes,
    DateTimeOffset? ResetsAt,
    string? PlanType,
    string Source,
    DateTimeOffset? FetchedAt,
    ProvenanceGrade Provenance)
{
    public string? SeriesKey { get; init; }
    public bool BreakBefore { get; init; }
}

public sealed record ContextRunwayObservation(
    DateTimeOffset ObservedAt,
    string SessionId,
    long ContextTokens,
    long ContextWindow,
    ProvenanceGrade Provenance);
