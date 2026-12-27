using TokenScope.Core.Accounting;

namespace TokenScope.Core.Domain;

public sealed record TokenFlowSeriesSnapshot(
    DateTimeOffset GeneratedAt,
    int Hours,
    int RequestedBucketMinutes,
    int BucketMinutes,
    int MaximumPoints,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    IReadOnlyList<TokenFlowPoint> Points)
{
    public int SchemaVersion => 4;
    public string Provider => "codex";
    public bool Truncated => false;
    public string AccountingContractId =>
        AccountingHistoryReadModel.ContractId;
    public string Selection { get; init; } = "relative";
    public DateTimeOffset EffectiveFrom { get; init; } = WindowStart;
    public DateTimeOffset EffectiveTo { get; init; } = WindowEnd;
    public DateTimeOffset? DatabaseCoverageStart { get; init; }
    public DateTimeOffset? DatabaseCoverageEnd { get; init; }
    public DateTimeOffset? ExactCoverageStart { get; init; }
    public DateTimeOffset? ExactCoverageEnd { get; init; }
    public DateTimeOffset? EstimatedCoverageStart { get; init; }
    public DateTimeOffset? EstimatedCoverageEnd { get; init; }
}

public sealed record TokenFlowPoint(
    DateTimeOffset BucketStart,
    int BucketMinutes,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens,
    bool HasSamples,
    ProvenanceGrade Provenance)
{
    public string CoverageState { get; init; } = HasSamples
        ? TokenFlowCoverageStates.Exact
        : TokenFlowCoverageStates.Unavailable;

    public string? CoverageReason { get; init; }

    public long EstimatedInputTokens { get; init; }
    public long EstimatedCachedInputTokens { get; init; }
    public long EstimatedCacheWriteInputTokens { get; init; }
    public long EstimatedOutputTokens { get; init; }
    public long EstimatedReasoningOutputTokens { get; init; }
    public long EstimatedTotalTokens { get; init; }
    public bool HasEstimatedSamples { get; init; }

    public long InclusiveInputTokens =>
        checked(InputTokens + EstimatedInputTokens);

    public long InclusiveCachedInputTokens =>
        checked(CachedInputTokens + EstimatedCachedInputTokens);

    public long InclusiveCacheWriteInputTokens =>
        checked(CacheWriteInputTokens + EstimatedCacheWriteInputTokens);

    public long InclusiveOutputTokens =>
        checked(OutputTokens + EstimatedOutputTokens);

    public long InclusiveReasoningOutputTokens =>
        checked(ReasoningOutputTokens + EstimatedReasoningOutputTokens);

    public long InclusiveTotalTokens =>
        checked(TotalTokens + EstimatedTotalTokens);
}

public static class TokenFlowCoverageStates
{
    public const string Exact = "exact";
    public const string Estimated = "estimated";
    public const string NoEvent = "no_event";
    public const string Pending = "pending";
    public const string SourceGap = "source_gap";
    public const string Unavailable = "unavailable";

    public static bool BreaksContinuity(string? value) =>
        string.Equals(value, SourceGap, StringComparison.Ordinal)
        || string.Equals(value, Unavailable, StringComparison.Ordinal);
}
