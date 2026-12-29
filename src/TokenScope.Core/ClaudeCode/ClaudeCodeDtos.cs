using System.Text.Json.Serialization;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeUsageTotals(
    long Messages,
    long Sessions,
    long InputTokens,
    long OutputTokens,
    long CacheWriteTokens,
    long CacheReadTokens,
    long TotalTokens,
    decimal CostUsd);

public sealed record ClaudeUsagePeriod(
    string Key,
    string Label,
    DateTimeOffset? Start,
    DateTimeOffset End,
    ClaudeUsageTotals Totals)
{
    /// <summary>What all accounts used in this time, as the overview counts it.</summary>
    public long AllTokens { get; init; }
    /// <summary>How much of that belongs to no account.</summary>
    public long UnassignedTokens { get; init; }
    /// <summary>What of the totals side calls used. They are no messages.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClaudeSideShare? Side { get; init; }
}

/// <summary>Native response counters. Subagent use is a subset, not another component.</summary>
public sealed record ClaudeExactTotals(
    long Messages,
    long InputTokens,
    long OutputTokens,
    long CacheWrite5mTokens,
    long CacheWrite1hTokens,
    long CacheReadTokens,
    long SubagentMessages,
    long SubagentTokens)
{
    public long TotalTokens => InputTokens + OutputTokens + CacheWrite5mTokens + CacheWrite1hTokens + CacheReadTokens;
}

public sealed record ClaudeExactModel(string Model, string Label, ClaudeExactTotals Totals);

public sealed record ClaudeExactAccount(
    string AccountKey, ClaudeExactTotals Totals, IReadOnlyList<ClaudeExactModel> Models);

/// <summary>The selected scope over [From, To); UnassignedTotals always refers to this machine.</summary>
public sealed record ClaudeRollingUsage(
    DateTimeOffset GeneratedAt,
    DateTimeOffset From,
    DateTimeOffset To,
    string AccountScope,
    string Status,
    string Detail,
    ClaudeExactTotals? Totals,
    IReadOnlyList<ClaudeExactModel> Models,
    IReadOnlyList<ClaudeExactAccount> Accounts,
    ClaudeExactTotals? UnassignedTotals)
{
    public string Scope => "main_and_subagents";
    /// <summary>What of the totals side calls used. They are no messages.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClaudeSideShare? Side { get; init; }
}

public sealed record ClaudeModelUsage(
    string Model,
    string Label,
    string Family,
    bool Priced,
    ClaudeUsageTotals Totals,
    double CostShare,
    double TokenShare,
    decimal? CostPerMillionTokens);

public sealed record ClaudeAccountModelUsage(
    string AccountKey,
    string Label,
    bool IsCurrent,
    ClaudeUsageTotals Totals,
    IReadOnlyList<ClaudeModelUsage> Models)
{
    /// <summary>
    /// The same usage split by the evidence it was attributed by
    /// (session-owner, session-owner-parent, desktop, instance-dir) or, for
    /// the unattributed row, why it is not (none, conflict, pending).
    /// </summary>
    public IReadOnlyList<ClaudeEvidenceTotals> Evidence { get; init; } = [];
    /// <summary>personal or school, the name of this account in the quota figures. Null while that is not known.</summary>
    public string? Slot { get; init; }
    public ClaudeAccountQuota? Quota { get; init; }
    public ClaudeAccountIdentityMap? IdentityMap { get; init; }
    public ClaudeRecordedUsage? Recorded24h { get; init; }
}

public sealed record ClaudeRecordedUsage(DateTimeOffset From, DateTimeOffset To, int KeepWarmCalls,
    decimal? KeepWarmEstimatedUsd, int VerifiedCreditsCalls, long? VerifiedCreditsTokens,
    long UnverifiedRouteTokens, IReadOnlyList<ClaudeRecordedDelta> PoolDeltas,
    IReadOnlyList<ClaudeRecordedCost> Models, IReadOnlyList<ClaudeWeeklyShare> WeeklyScopedShares);

public sealed record ClaudeRecordedCost(string Model, long Tokens, decimal? EquivalentUsd, long UnpricedTokens);
public sealed record ClaudeWeeklyShare(string Scope, int LimitIndex, DateTimeOffset ObservedAt,
    DateTimeOffset? ResetsAt, double? AllowancePercentOfWeekly, double? UsedPercentOfWeekly);

public sealed record ClaudeRecordedDelta(string LimitScope, string Source, DateTimeOffset ResetsAt,
    DateTimeOffset From, DateTimeOffset To, double Points, long? ConfirmedPlanTokens);

public sealed record ClaudeAccountIdentityMap(string Status, string? AccountKey = null, string? OrgKey = null,
    string? Plan = null, string? Tier = null);

/// <summary>Original pool reading and current capacity, evaluated at the response time.</summary>
public sealed record ClaudeNativePool(
    string LimitScope, string WindowKey, string? ScopeModel, DateTimeOffset ObservedAt,
    DateTimeOffset? ResetsAt, bool? IsActive, double? Percent, string Source, string? WindowStatus)
{
    public string State { get; init; } = "observed";
    internal bool PlanConfirmed { get; init; }
    internal bool Rejected { get; init; }
    /// <summary>What this very reading said, when <see cref="Percent"/> shows the finer one it agrees with.</summary>
    internal double? ReadPercent { get; init; }
    public double? UsedPercent => Percent;
    public double? FullPercent { get; init; }
    public double? RemainingPercent { get; init; }
    public double? LastObservedRemainingPercent => CapacityState == "stale" && Percent is >= 0 and <= 100
        ? (double)(100m - (decimal)Percent.Value) : null;
    public string CapacityState { get; init; } = "unverified";
    public string? CapacityDetail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClaudeHeldReading? Held { get; init; }
}

/// <summary>
/// Readings of this pool that are newer than the one shown and not used yet:
/// the latest of them, since when they wait and what is missing.
/// </summary>
public sealed record ClaudeHeldReading(DateTimeOffset ObservedAt, DateTimeOffset Since, int Count,
    double? Percent, DateTimeOffset? ResetsAt, string Reason)
{
    /// <summary>The account itself may have been reset. Usage that looks like another account's says nothing about this one.</summary>
    internal bool Doubts => Reason is ClaudeQuotaSignalReader.ResetUnconfirmed or ClaudeQuotaSignalReader.ResetUnexplained;
    public string Detail => Reason switch
    {
        ClaudeQuotaSignalReader.ResetUnconfirmed => "重置时刻变了，等下一条读数核对",
        ClaudeQuotaSignalReader.ResetUnexplained => "重置时刻变了但不像刚重置，还在核对",
        ClaudeQuotaSignalReader.ConflictsWithOtherAccount => "重置时刻与另一账户相同，没有采用",
        _ => "重置时刻与此账户对不上，没有采用"
    };
}

public sealed record ClaudeAccountQuota(string Status, string Detail, IReadOnlyList<ClaudeNativePool> Pools);

public sealed record ClaudeQuotaSummary(
    string CollectorState, DateTimeOffset? LastPassAt, bool ReplayPending,
    int QuarantinedObservations, int UnlinkedObservations);

public sealed record ClaudeEvidenceTotals(
    string Evidence,
    string Label,
    ClaudeUsageTotals Totals);

/// <summary>All-time responses per evidence kind and account (account "unassigned" when none).</summary>
public sealed record ClaudeAttributionTotal(
    string Evidence,
    string Label,
    string Account,
    long Messages,
    long TotalTokens,
    decimal CostUsd);

public sealed record ClaudeAttributionSummary(
    string Rules,
    bool InstanceDirectory,
    long Pending,
    IReadOnlyList<ClaudeAttributionTotal> Totals);

public sealed record ClaudeAttributionRootReport(
    string? ProjectsPath,
    string? RootKey,
    IReadOnlyList<ClaudeAttributionTotal> Totals);

public sealed record ClaudeAttributionReport(
    DateTimeOffset GeneratedAt,
    ClaudeAttributionSummary Summary,
    IReadOnlyList<ClaudeRootStatus> Roots,
    IReadOnlyList<ClaudeAttributionRootReport> ByRoot,
    IReadOnlyList<ClaudeAttributionRecordRow> Records);

public sealed record ClaudeDesktopQuotaReading(
    DateTimeOffset ObservedAt,
    double? FiveHourPercent,
    double? SevenDayPercent);

public sealed record ClaudeBlockModel(
    string Model,
    string Label,
    long TotalTokens,
    decimal CostUsd,
    decimal? CostPerHour);

/// <summary>
/// A Claude subscription usage window: it opens at the first request after
/// the previous window closed, rounded down to ten minutes, and lasts five
/// hours. A reset time Claude Code recorded overrides the inferred bounds.
/// </summary>
public sealed record ClaudeBlock(
    DateTimeOffset Start,
    DateTimeOffset End,
    bool IsActive,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt,
    long Messages,
    long TotalTokens,
    decimal CostUsd,
    decimal? CostPerHour,
    long? TokensPerHour,
    [property: JsonIgnore] decimal? ProjectedCostUsd,
    [property: JsonIgnore] long? ProjectedTokens,
    IReadOnlyList<ClaudeBlockModel> Models)
{
    /// <summary>The bounds come from a reset time Claude Code recorded.</summary>
    public bool OfficialBounds { get; init; }

    /// <summary>First "usage limit reached" notice inside this window.</summary>
    public DateTimeOffset? LimitHitAt { get; init; }

    [JsonIgnore]
    public double? CapacityPercent { get; init; }
}

/// <summary>
/// Usage recorded by the time of a limit notice or manual reading.
/// </summary>
public sealed record ClaudeCapacitySample(
    DateTimeOffset WindowStart,
    DateTimeOffset ObservedAt,
    string Source,
    double Percent,
    decimal UsedUsd,
    long UsedTokens,
    [property: JsonIgnore] decimal? CapacityUsd);

public sealed record ClaudeLimitCalibration(
    int FiveHourHits,
    int WeeklyHits,
    DateTimeOffset? LastHitAt,
    string? LastHitKind,
    DateTimeOffset? LastHitResetsAt,
    [property: JsonIgnore] decimal? FiveHourCapacityUsd,
    [property: JsonIgnore] decimal? WeeklyCapacityUsd,
    string Basis)
{
    [JsonIgnore] public decimal? FiveHourCapacityLowUsd { get; init; }

    [JsonIgnore] public decimal? FiveHourCapacityHighUsd { get; init; }

    public int OfficialPercentSamples { get; init; }

    public IReadOnlyList<ClaudeCapacitySample> FiveHourSamples { get; init; } = [];

    public IReadOnlyList<ClaudeCalibrationPoint> ManualReadings { get; init; } = [];

    [JsonIgnore] public double CacheReadWeight { get; init; } = 1;
}

public sealed record ClaudeCalibrationPoint(DateTimeOffset At, double Percent);

public sealed record ClaudeCalibrationInput(double? FiveHourPercent);

public sealed record ClaudeBudgets(
    decimal? FiveHourUsd,
    decimal? WeeklyUsd);

public sealed record ClaudeObservedRate(string Model, string Label, long Tokens, decimal? CostPerActiveHour);

public sealed record ClaudeModelRunway(
    string Model,
    string Label,
    decimal? CostPerActiveHour,
    double? MinutesIfOnlyThisModel,
    long? TokensIfOnlyThisModel);

public sealed record ClaudeWindowForecast(
    string Window,
    decimal? CapacityUsd,
    string? CapacitySource,
    decimal UsedUsd,
    decimal? RemainingUsd,
    double? UsedPercent,
    decimal? CostPerHour,
    [property: JsonIgnore] double? MinutesToLimit,
    [property: JsonIgnore] DateTimeOffset? LimitAt,
    DateTimeOffset? WindowEndsAt,
    [property: JsonIgnore] bool? LastsUntilWindowEnd,
    [property: JsonIgnore] IReadOnlyList<ClaudeModelRunway> Models)
{
    /// <summary>
    /// False when no limit of this kind was ever seen or configured, as on
    /// plans that only have a five-hour window.
    /// </summary>
    public bool Observed { get; init; } = true;

    public long UsedTokens { get; init; }

    [JsonIgnore] public long? CapacityTokens { get; init; }
    [JsonIgnore] public long? RemainingTokens { get; init; }
    [JsonIgnore] public double? ProjectedUsedPercent { get; init; }

    /// <summary>Last manual reading inside this local block, without extrapolation.</summary>
    public DateTimeOffset? ReadingAt { get; init; }

    public double? ReadingPercent { get; init; }

    /// <summary>Measured average over the recorded activity span.</summary>
    public decimal? WindowCostPerHour { get; init; }

    public double? RecentMinutes { get; init; }

    /// <summary>Claude refused a request in this window: it is at 100 %.</summary>
    public DateTimeOffset? LimitHitAt { get; init; }
}

public sealed record ClaudeCodeOverview(
    DateTimeOffset GeneratedAt,
    ClaudeCodeCollectorStatus Collector,
    string PricingSource,
    IReadOnlyList<ClaudeUsagePeriod> Periods,
    IReadOnlyList<ClaudeModelUsage> Models,
    ClaudeBlock? ActiveBlock,
    IReadOnlyList<ClaudeBlock> RecentBlocks,
    ClaudeLimitCalibration Limits,
    ClaudeBudgets Budgets,
    ClaudeWindowForecast FiveHour,
    ClaudeWindowForecast Weekly)
{
    public int SchemaVersion => 1;
    public string Provider => "claude-code";
    public string CapacityMethod => ClaudeCapacityResponse.Method;
    public IReadOnlyList<ClaudeAccountModelUsage> AccountModels { get; init; } = [];
    public string AccountScope { get; init; } = "all";
    public ClaudeRollingUsage? Rolling1HoursExact { get; init; }
    public ClaudeRollingUsage? Rolling48HoursExact { get; init; }
    public ClaudeRollingUsage? Rolling24HoursExact { get; init; }
    public IReadOnlyList<ClaudeObservedRate> ObservedRates7d { get; init; } = [];
    public ClaudeQuotaSummary? QuotaSummary { get; init; }
    public bool CanCalibrateAccount { get; init; }
    public ClaudeDesktopQuotaReading? DesktopQuota { get; init; }

    /// <summary>How every stored response is attributed, by evidence kind.</summary>
    public ClaudeAttributionSummary? Attribution { get; init; }

    /// <summary>Which Claude roots were read and which could not be (contract overlap-coverage.md).</summary>
    public ClaudeCoverage? Coverage { get; init; }

    /// <summary>Overlap with the T3 page, per contract overlap-coverage.md.</summary>
    public ClaudeOverlap? Overlap { get; init; }
}

public sealed record ClaudeCoverageSource(string Source, string Status, string Detail);

public sealed record ClaudeUnreadFiles(int ClaudeRootsMissing);

public sealed record ClaudeCoverage(ClaudeUnreadFiles UnreadFiles, IReadOnlyList<ClaudeCoverageSource> Sources);

/// <summary>The contract's unavailable object: a reason, never a zero.</summary>
public sealed record ClaudeUnavailable(string ReasonCode, string Detail)
{
    public bool Unavailable => true;
}

/// <summary>
/// Cross-page totals over one window. Scope describes the native Claude
/// view; the T3 side always records main-agent turns only.
/// </summary>
public sealed record ClaudeOverlap(
    DateTimeOffset From,
    DateTimeOffset To,
    string TimeZone,
    string Scope,
    object ClaudeTokens)
{
    public string AccountScope => "all";
    public string WindowKind { get; init; } = "rolling";
    public ClaudeAccountOverlap? SelectedAccount { get; init; }
}

public sealed record ClaudeAccountOverlap(
    string AccountScope, ClaudeExactTotals? Native, ClaudeUnavailable Intersection);

public sealed record ClaudeTimelinePoint(
    DateTimeOffset BucketStart,
    long TotalTokens,
    decimal CostUsd,
    long Messages);

public sealed record ClaudeTimelineSeries(
    string Model,
    string Label,
    long TotalTokens,
    decimal CostUsd,
    IReadOnlyList<ClaudeTimelinePoint> Points);

public sealed record ClaudeTimelineWindow(
    DateTimeOffset Start,
    DateTimeOffset End,
    bool IsActive,
    bool OfficialBounds,
    DateTimeOffset? LimitHitAt);

public sealed record ClaudeTimeline(
    DateTimeOffset Start,
    DateTimeOffset End,
    int BucketMinutes,
    IReadOnlyList<ClaudeTimelineSeries> Series)
{
    /// <summary>The five-hour windows the range overlaps, for boundary marks.</summary>
    public IReadOnlyList<ClaudeTimelineWindow> Windows { get; init; } = [];

    /// <summary>
    /// "window" when the range is the current five-hour window, whose end is
    /// still ahead; "rolling" for the last N hours.
    /// </summary>
    public string Mode { get; init; } = "rolling";

    public DateTimeOffset GeneratedAt { get; init; }
}

/// <summary>What a full rescan of every transcript read and changed.</summary>
public sealed record ClaudeRescanResult(
    int Files,
    long BytesRead,
    long RecordsRead,
    long NewMessages,
    long AddedTokens,
    decimal AddedCostUsd,
    double ElapsedMilliseconds,
    DateTimeOffset FinishedAt);

public sealed record ClaudeRescanResponse(
    ClaudeRescanResult Scan,
    ClaudeCodeOverview Overview);

public sealed record ClaudeSessionSummary(
    string SessionId,
    string Title,
    string Project,
    string? Cwd,
    string? GitBranch,
    string? Entrypoint,
    IReadOnlyList<string> Models,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    long? Prompts,
    long Messages,
    long SubagentMessages,
    ClaudeUsageTotals Totals,
    decimal? ReportedCostUsd)
{
    /// <summary>Accounts the session's responses are attributed to ("unassigned" for the rest).</summary>
    public IReadOnlyList<string> AccountKeys { get; init; } = [];

    /// <summary>Evidence kinds behind those attributions.</summary>
    public IReadOnlyList<string> AttributionEvidence { get; init; } = [];
}

public sealed record ClaudeSessionList(
    DateTimeOffset GeneratedAt,
    int Total,
    IReadOnlyList<ClaudeSessionSummary> Sessions);
