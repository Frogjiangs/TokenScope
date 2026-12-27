using TokenScope.Core.Accounting;

namespace TokenScope.Core.Domain;

public sealed record UsagePeriodSummary(
    string Key,
    string Label,
    DateTimeOffset? From,
    DateTimeOffset To,
    TokenUsage Exact,
    TokenUsage Estimated)
{
    public TokenUsage Inclusive =>
        AccountingHistoryReadModel.Add(Exact, Estimated);

    public bool HasEstimate => Estimated.ReportedTotalTokens > 0;

    public ProvenanceGrade Provenance =>
        HasEstimate
            ? ProvenanceGrade.DerivedEstimate
            : ProvenanceGrade.LocalExact;
}

public sealed record UsageSummarySnapshot(
    DateTimeOffset GeneratedAt,
    string TimeZoneId,
    string AccountingContractId,
    IReadOnlyList<UsagePeriodSummary> Periods)
{
    public int SchemaVersion => 1;
    public string Provider => "codex";
}

public sealed record RecentModelUsage(string? ModelId, long Tokens, long Calls, long SubagentTokens);

public sealed record RecentLedgerUsage(
    DateTimeOffset From, DateTimeOffset To, IReadOnlyList<RecentModelUsage> Models,
    long TodaySubagentTokens, DateTimeOffset TodayFrom)
{
    public string Scope => "local_all_accounts";
}

public sealed record UsageCapacityPriceEstimate(
    decimal? Amount,
    string Currency,
    long PricedTokens,
    long UnpricedTokens,
    string SourceId,
    string SourceUrl)
{
    public double CoveragePercent =>
        PricedTokens + UnpricedTokens <= 0
            ? 100
            : Math.Clamp(
                PricedTokens * 100d / (PricedTokens + UnpricedTokens),
                0,
                100);
}

// Identifies the actual meter used by the capacity card. It need not
// be the shorter window selected for exhaustion or the last priced jump.
public sealed record CapacityReading(
    DateTimeOffset ObservedAt, DateTimeOffset ResetsAt, DateTimeOffset FreshUntil,
    string State, string? AccountKey, string? AccountKeySource);

public sealed record PriorCapacityReading(
    string WindowName, int WindowMinutes, DateTimeOffset ObservedAt, DateTimeOffset ResetsAt,
    double UsedPercent, decimal? EstimatedCapacityTokens, bool IsLowerBound, string Reason);

public sealed record UsageCapacityEstimateSnapshot(
    DateTimeOffset GeneratedAt,
    string State,
    string Reason,
    string? QuotaWindowName,
    int? QuotaWindowMinutes,
    double? QuotaPercentDelta,
    int QuotaSampleCount,
    DateTimeOffset? EstimateWindowStart,
    DateTimeOffset? EstimateWindowEnd,
    double? EstimateCoverageHours,
    TokenUsage AlignedExact,
    decimal? EstimatedCapacityTokens,
    UsageCapacityPriceEstimate Credits,
    UsageCapacityPriceEstimate StandardApiUsd,
    string Confidence,
    string TokenSource,
    string? QuotaSource)
{
    public int SchemaVersion => 1;
    public string Provider => "codex";
    public string AccountingContractId => TokenAccountingContract.ContractId;

    // The scalar v1 fields cannot represent several alternative models.
    // Never collapse a range into a point or use recorded Token as a budget.
    [System.Text.Json.Serialization.JsonInclude]
    internal CodexCapacity? Capacity { get; init; }
    public CapacityReading? CurrentCycleReading { get; init; }
    public PriorCapacityReading? PreviousCycle { get; init; }
    public double? CurrentCycleUsedPercent { get; init; }
    public long? CurrentCycleExactTokens { get; init; }
    public DateTimeOffset? CurrentCycleStartedAt { get; init; }
    public DateTimeOffset? CurrentCycleAnchorAt { get; init; }
    public double? CurrentCycleAnchorUsedPercent { get; init; }
    public decimal? CurrentCycleCapacityFloorTokens { get; init; }
    public bool CapacityIsLowerBound { get; init; }
    public decimal? EstimatedCapacityTokensLow { get; init; }
    public decimal? EstimatedCapacityTokensHigh { get; init; }
    public string? OneSidedReason { get; init; }
    public int IntervalHits { get; init; }
    public int IntervalTests { get; init; }
    public string EstimateMethod { get; init; } = "unavailable";
    public int HistoricalCycleCount { get; init; }
    public decimal? HistoricalCapacityTokens { get; init; }
    public decimal? HistoricalCapacityMadTokens { get; init; }
    public string HistoricalConsistency { get; init; } = "unavailable";
}
