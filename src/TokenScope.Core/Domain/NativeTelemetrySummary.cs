namespace TokenScope.Core.Domain;

public sealed record NativeTelemetrySummary(
    DateTimeOffset GeneratedAt,
    double? QuotaUsedPercent,
    DateTimeOffset? QuotaResetsAt,
    ProvenanceGrade QuotaProvenance,
    IReadOnlyList<QuotaWindowStatus> QuotaWindows,
    long ExactDeltaTokensToday,
    int ActiveRootSessionCount,
    double MaxActiveRootContextPercent,
    string? RecentRootSessionId,
    string? RecentRootProjectPath,
    string? RecentRootProjectName,
    string? RecentRootModel,
    DateTimeOffset? RecentRootLastEventAt)
{
    public QuotaAssessment QuotaAssessment { get; init; } =
        QuotaAssessment.Empty;

    public ProjectIdentity? RecentRootProject { get; init; }
}
