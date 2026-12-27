namespace TokenScope.Core.Domain;

public sealed record ContentAnalyticsSnapshot(
    DateTimeOffset GeneratedAt,
    bool CaptureEnabled,
    string State,
    string Notice,
    int WindowHours,
    long MessageCount,
    long SessionCount,
    long CharacterCount,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt,
    IReadOnlyList<MessageDimensionSummary> Projects,
    IReadOnlyList<MessageDimensionSummary> Models,
    IReadOnlyList<MessageDimensionSummary> Roles,
    IReadOnlyList<SessionContentSummary> Sessions,
    KeywordSearchSummary? Search)
{
    public long? AnalyticsGeneration { get; init; }
}

public sealed record MessageDimensionSummary(
    string Key,
    string? Detail,
    long MessageCount,
    long CharacterCount,
    DateTimeOffset LastObservedAt)
{
    public ProjectIdentity? Project { get; init; }
}

public sealed record SessionContentSummary(
    string SessionId,
    string? ProjectName,
    string? ProjectPath,
    string? Model,
    long MessageCount,
    long UserMessageCount,
    long AssistantMessageCount,
    long OtherMessageCount,
    long CharacterCount,
    DateTimeOffset FirstObservedAt,
    DateTimeOffset LastObservedAt)
{
    public ProjectIdentity? Project { get; init; }
    public string? DisplayTitle { get; init; }
    public string? OfficialTitle { get; init; }
    public string? OfficialTitleProvenance { get; init; }
    public DateTimeOffset? OfficialTitleUpdatedAt { get; init; }
    public string? PromptPreview { get; init; }
    public string? DerivedTitle { get; init; }
    public string? TitleProvenance { get; init; }
    public DateTimeOffset? TitleUpdatedAt { get; init; }
    public string SessionKind { get; init; } = "root";
    public string? ParentSessionId { get; init; }
    public string? ThreadSource { get; init; }
    public string? AgentNickname { get; init; }
    public string? AgentRole { get; init; }
    public string? AgentPath { get; init; }
    public int? AgentDepth { get; init; }
    public int ChildSessionCount { get; init; }
}

public sealed record KeywordSearchSummary(
    IReadOnlyList<string> Keywords,
    long MessageCount,
    long SessionCount,
    long ProjectCount,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt,
    IReadOnlyList<MessageDimensionSummary> Roles)
{
    /// <summary>
    /// "fts5", "cjk_trigram", or "cjk_like_slow_path". The slow path is
    /// deliberately exposed instead of making a potentially expensive CJK
    /// substring scan look equivalent to a normal FTS query.
    /// </summary>
    public string SearchMode { get; init; } = "fts5";

    public string? SearchNotice { get; init; }
}

public sealed record ContentAnalyticsSessionsSnapshot(
    DateTimeOffset GeneratedAt,
    bool CaptureEnabled,
    string State,
    string Notice,
    int WindowHours,
    IReadOnlyList<SessionContentSummary> Sessions);

public sealed record ContentAnalyticsTotals(
    long MessageCount,
    long SessionCount,
    long CharacterCount,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt);

public sealed record ContentAnalyticsData(
    ContentAnalyticsTotals Totals,
    IReadOnlyList<MessageDimensionSummary> Projects,
    IReadOnlyList<MessageDimensionSummary> Models,
    IReadOnlyList<MessageDimensionSummary> Roles,
    IReadOnlyList<SessionContentSummary> Sessions);

public sealed record KeywordSearchData(
    long MessageCount,
    long SessionCount,
    long ProjectCount,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt,
    IReadOnlyList<MessageDimensionSummary> Roles)
{
    public string SearchMode { get; init; } = "fts5";

    public string? SearchNotice { get; init; }
}

public sealed record ContentStorageSnapshot(
    DateTimeOffset GeneratedAt,
    long MessageCount,
    DateTimeOffset? OldestMessageAt,
    DateTimeOffset? NewestMessageAt,
    long DatabaseBytes,
    long WalBytes)
{
    public long? PageCount { get; init; }

    public long? FreePageCount { get; init; }

    public long? EstimatedReclaimableBytes { get; init; }
}

public sealed record ContentSearchCapability(
    DateTimeOffset CheckedAt,
    string State,
    bool CjkTrigramAvailable,
    string? SlowPathReason,
    string Message,
    DatabaseMaintenancePreflight? MaintenancePreflight);
