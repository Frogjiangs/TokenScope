using System.Text.Json.Serialization;

namespace TokenScope.Core.Domain;

public sealed record DashboardOverview(
    DateTimeOffset GeneratedAt,
    ProviderOverview Codex,
    IReadOnlyList<SessionListItem> ActiveSessions,
    IReadOnlyList<HistoryPoint> RecentHistory,
    IReadOnlyList<ToolSummaryItem> TopTools,
    IReadOnlyList<SourceDiagnostic> Diagnostics);

public sealed record DashboardLiveSnapshot(
    DateTimeOffset GeneratedAt,
    ProviderOverview Codex,
    IReadOnlyList<SessionListItem> ActiveSessions,
    IReadOnlyList<SourceDiagnostic> Diagnostics)
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal CapacityPreview? CapacityPreview { get; init; }
}

internal sealed record CapacityPreview(DateTimeOffset GeneratedAt, ForecastWindow Window, CodexCapacity Capacity,
    DateTimeOffset? VerifiedPeerAt)
{
    // A different raw second already witnessed in this very account and
    // quota cycle. Never rewrite the forecast's own reset or observation.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? MatchedResetAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PossibleOffLedger { get; init; }
}

/// <summary>How many conversations of Codex are at work, and how full the fullest of them is.</summary>
public sealed record SessionActivity(int Sessions, double MaxContextPercent);

/// <summary>What the tray shows. The quota is that of the small windows; only the conversations are counted for it.</summary>
public sealed record TraySummary(int ActiveSessionCount, double MaxActiveContextPercent, IReadOnlyList<QuotaFigure> Quota)
{
    private static bool Counts(QuotaFigure figure) => figure.State is "current" or "idle";

    /// <summary>The least that is left now. The icon draws it, and it never draws a number that is not the current one.</summary>
    public double? Left => Quota.Where(Counts).Min(figure => figure.Left);

    public QuotaAssessmentSeverity Severity(double warningPercent, double criticalPercent) =>
        100 - Left >= criticalPercent ? QuotaAssessmentSeverity.Critical
        : 100 - Left >= warningPercent || Quota.Any(figure => figure.State == "conflict") ? QuotaAssessmentSeverity.Warning
        : Left is null || Quota.Any(figure => figure.State is "last" or "reset") ? QuotaAssessmentSeverity.Stale
        : QuotaAssessmentSeverity.Normal;

    public string QuotaText => Quota.Count == 0 ? "未知(非0/非无限)" : string.Join(" · ", Quota.Select(figure =>
        (figure.Minutes == 10080 ? "周" : figure.Minutes % 1440 == 0 ? $"{figure.Minutes / 1440}天" : $"{figure.Minutes / 60}h") + " " + figure.State switch
        {
            "current" or "idle" => $"{figure.Left:0}% 剩余", "last" => $"上次 {figure.Left:0}%", "reset" => "已重置", "conflict" => "冲突", _ => "--"
        }));
}

public sealed record ProviderOverview(
    string Provider,
    int IndexedSessions,
    int ActiveSessionCount,
    // Null in /live, which does not read the ledger.
    long? TotalIndexedTokens,
    long? ExactDeltaTokensToday,
    double? QuotaUsedPercent,
    int? QuotaWindowMinutes,
    DateTimeOffset? QuotaResetsAt,
    string? PlanType,
    DateTimeOffset? LastObservedAt,
    ProvenanceGrade QuotaProvenance,
    double IndexCoveragePercent)
{
    public int ChildSessionCount { get; init; }

    public int ActiveChildSessionCount { get; init; }

    public long CumulativeSnapshotTokens { get; init; }

    public IReadOnlyList<QuotaWindowStatus> QuotaWindows { get; init; } =
        Array.Empty<QuotaWindowStatus>();

    public QuotaAssessment QuotaAssessment { get; init; } =
        QuotaAssessment.Empty;

    /// <summary>
    /// Threshold-aware presentation state supplied by the dashboard host.
    /// The underlying quota assessment remains threshold-independent.
    /// </summary>
    public string QuotaSeverity { get; init; } = "stale";

    /// <summary>
    /// Codex source coverage (overlap-coverage contract §2): rollouts the
    /// per-response ledger has not read and oversized lines it skipped.
    /// </summary>
    public SourceCoverage? Coverage { get; init; }
}

public sealed record SessionListItem(
    string Provider,
    string SessionId,
    string? ProjectName,
    string? ProjectPath,
    string? Model,
    DateTimeOffset? StartedAt,
    DateTimeOffset LastEventAt,
    TokenUsage TotalUsage,
    TokenUsage? LastUsage,
    long? ContextWindow,
    double? ContextPercentEstimate,
    string Coverage,
    ProvenanceGrade Provenance)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentSessionId { get; init; }

    public string SessionKind { get; init; } = "root";

    public string TaskVisibility { get; init; } = "user";

    public string SourceScope { get; init; } = "unknown";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadSource { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentNickname { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentRole { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentPath { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AgentDepth { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExactDeltaTokens { get; init; }

    public int ChildSessionCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectIdentity? Project { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayTitle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OfficialTitle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OfficialTitleProvenance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OfficialTitleUpdatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PromptPreview { get; init; }

    // Legacy wire name retained until every dashboard surface reads DisplayTitle.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DerivedTitle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleProvenance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TitleUpdatedAt { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}

public sealed record SessionCatalogQuery
{
    public int Offset { get; init; }

    public int Limit { get; init; } = 100;

    public string Sort { get; init; } = "lastEvent";

    public string Direction { get; init; } = "desc";

    public string? Filter { get; init; }

    public string? ProjectId { get; init; }

    public string? Model { get; init; }

    public string? SessionKind { get; init; }

    public string? TaskVisibility { get; init; }

    public string? FilterTag { get; init; }

    public string? SortTag { get; init; }

    public string TitleMode { get; init; } = "smart";

    public string CatalogScope { get; init; } = "all";

    public bool IncludeHistoricalGhosts { get; init; }

    // Legacy filter name retained for older local dashboard clients.
    public string? Tag { get; init; }

    public bool IncludeDerivedTitle { get; init; }

    /// <summary>
    /// Includes the per-session exact-delta ledger aggregate. Full catalog
    /// pages keep it enabled; the frequent live snapshot omits it and lets the
    /// authoritative catalog retain the last exact value during UI merges.
    /// </summary>
    public bool IncludeExactDelta { get; init; } = true;

    /// <summary>
    /// Restricts the task-activity surface to sessions which are still active
    /// and have an official Codex task title. Technical, untitled, missing and
    /// archived sessions remain accounted for through ArchivedAndOther.
    /// </summary>
    public bool VisibleTitledOnly { get; init; }

    /// <summary>
    /// Includes the expensive archived/other exact-token aggregate. Periodic
    /// dashboard refreshes request it; sort and paging requests can retain the
    /// last complete aggregate instead of rescanning the full token ledger.
    /// </summary>
    public bool IncludeActivityAggregate { get; init; } = true;
}

public sealed record SessionActivityAggregate(
    long ExactDeltaTokens,
    long ArchivedExactDeltaTokens,
    long OtherExactDeltaTokens,
    long ArchivedConversationCount,
    long OtherActivityCount,
    DateTimeOffset? LastEventAt);

public sealed record SessionCatalogPage(
    IReadOnlyList<SessionListItem> Items,
    int Offset,
    int Limit,
    long Total,
    string Sort,
    string Direction)
{
    public string Scope { get; init; } = "all";

    public DateTimeOffset GeneratedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionActivityAggregate? ArchivedAndOther { get; init; }
}

public sealed record ProjectAliasEntry(
    string ProjectId,
    string DisplayAlias,
    DateTimeOffset UpdatedAt);

public sealed record ProjectAliasUpdate(string DisplayAlias);

public sealed record SessionTitleAliasUpdate(string? DisplayAlias);

public sealed record TagUpdate(string Tag);

public sealed record TagSummary(string Tag, long SessionCount, long ProjectCount);

public sealed record HistoryPoint(
    DateTimeOffset BucketStart,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens,
    ProvenanceGrade Provenance);

public sealed record ToolSummaryItem(
    string ToolName,
    string? ToolNamespace,
    long CallCount,
    DateTimeOffset LastUsedAt);

public sealed record SessionActivityDay(
    string LocalDate,
    int SessionCount)
{
    public int TechnicalTaskCount { get; init; }

    public int AuxiliarySessionCount { get; init; }
}

public sealed record MessageSearchResult(
    string SessionId,
    string Provider,
    string Role,
    string Snippet,
    DateTimeOffset ObservedAt,
    string? ProjectPath);
