namespace TokenScope.Core.Domain;

public sealed record UsageAnalyticsSnapshot(
    DateTimeOffset GeneratedAt,
    int WindowHours,
    int DimensionLimit,
    UsageAttributionPolicy AttributionPolicy,
    IReadOnlyList<UsageDimensionSummary> Projects,
    IReadOnlyList<UsageDimensionSummary> Models,
    IReadOnlyList<UsageActivitySummary> Tools,
    IReadOnlyList<UsageActivitySummary> SubAgents)
{
    public bool Lifetime => WindowHours == 0;
}

public sealed record UsageAttributionPolicy(
    string DimensionAttribution,
    string IndexedTokenTotal,
    string PeriodExactDelta,
    string ObservedDistinctCallIds);

public sealed record UsageDimensionSummary(
    string Key,
    string Label,
    long AttributedIndexedTokens,
    long PeriodExactDeltaTokens,
    int SessionCount,
    int ActiveSessionCount,
    DateTimeOffset? LastEventAt)
{
    public ProjectIdentity? Project { get; init; }

    /// <summary>
    /// Top-level automation or lab tasks retained for audit but excluded from
    /// the user-visible task count.
    /// </summary>
    public int TechnicalTaskCount { get; init; }

    /// <summary>
    /// Child-agent, fork, or other technical session records attributed to the
    /// corresponding top-level task.
    /// </summary>
    public int AuxiliarySessionCount { get; init; }
}

public sealed record UsageActivitySummary(
    string Name,
    string? Namespace,
    long EventCount,
    long ObservedDistinctCallIds,
    int SessionCount,
    int ProjectCount,
    DateTimeOffset LastUsedAt);
