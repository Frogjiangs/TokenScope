namespace TokenScope.Core.Domain;

public sealed record OfficialAccountActivitySummary(
    long? LifetimeTokens,
    long? PeakDailyTokens,
    long? LongestRunningTurnSeconds,
    int? CurrentStreakDays,
    int? LongestStreakDays);

public sealed record OfficialAccountDailyUsageBucket(
    DateOnly StartDate,
    long Tokens);

/// <summary>
/// ChatGPT account-level activity reported by Codex services. It is separate
/// evidence and must never replace, reconcile, or increment LocalExact session
/// token samples.
/// </summary>
public sealed record OfficialAccountActivitySnapshot(
    string State,
    string? FailureCode,
    OfficialAccountActivitySummary? Summary,
    IReadOnlyList<OfficialAccountDailyUsageBucket> DailyUsageBuckets,
    DateTimeOffset FetchedAt,
    string? CliVersion)
{
    public const string SourceId = "codex-app-server-account-usage";

    public string Source { get; init; } = SourceId;

    public ProvenanceGrade Provenance { get; init; } = ProvenanceGrade.OfficialLive;
}
