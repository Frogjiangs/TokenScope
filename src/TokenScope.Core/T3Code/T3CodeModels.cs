namespace TokenScope.Core.T3Code;

public sealed record T3CodeInstance(string InstanceId, string Provider, bool? Enabled);

public sealed record T3CodeSourceStatus(
    string Name,
    string State,
    string? Version,
    int Turns,
    DateTimeOffset? LastActivityAt,
    string? Error,
    IReadOnlyList<T3CodeInstance> Instances);

public sealed record T3CodeUsageTotals(
    int Turns,
    long? InputTokens,
    long? CachedInputTokens,
    long? CacheCreationTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    long? TotalTokens,
    string TokenStatus,
    DateTimeOffset? LastActivityAt);

public sealed record T3CodeCoverage(
    int CompleteTurns,
    int PartialTurns,
    int UnavailableTurns,
    int ObservedModelTurns,
    int MixedModelTurns,
    int UnknownModelTurns,
    int UndatedTurns,
    int DeduplicatedTurns)
{
    // Turn counters describe observed rows only. Source coverage remains
    // separate because an unreadable database has an unknown turn count.
    public int ReadableSources { get; init; }
    public int UnavailableSources { get; init; }
    public string SourceStatus { get; init; } = "unavailable";
    public int NativeModelRecoveredTurns { get; init; }
    public int NativeUsageRecoveredTurns { get; init; }
    public int NativeUsageLowerBoundTurns { get; init; }
    public long NativeKnownTokensAdded { get; init; }
    public int NativeFilesRead { get; init; }
    public long NativeBytesRead { get; init; }
    public int NativeCacheHits { get; init; }
    /// <summary>Unread native source material (overlap-coverage §2); null when not computed.</summary>
    public TokenScope.Core.Domain.SourceCoverageUnreadFiles? UnreadFiles { get; init; }
    public IReadOnlyList<TokenScope.Core.Domain.SourceCoverageEntry>? Sources { get; init; }
}

public sealed record T3CodeModelUsage(
    string Provider,
    string? InstanceId,
    string? Model,
    string ModelStatus,
    IReadOnlyList<string> ObservedModels,
    IReadOnlyList<string> RequestedModels,
    int Turns,
    long? InputTokens,
    long? CachedInputTokens,
    long? CacheCreationTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    long? TotalTokens,
    string TokenStatus,
    DateTimeOffset? FirstActivityAt,
    DateTimeOffset? LastActivityAt)
{
    public int PartialTurns { get; init; }
    public int UnavailableTurns { get; init; }
    public IReadOnlyList<T3CodeTimelinePoint> Timeline { get; init; } = [];
    public string Provenance { get; init; } = "t3_local_projection";
    public IReadOnlyList<string> EvidenceSources { get; init; } = ["t3_local_projection"];
    public IReadOnlyList<string> ModelEvidenceSources { get; init; } = [];
    public int NativeModelRecoveredTurns { get; init; }
    public int NativeUsageRecoveredTurns { get; init; }
    public long NativeKnownTokensAdded { get; init; }
}

public sealed record T3CodeTimelinePoint(
    DateTimeOffset StartsAt, int Turns, long? TotalTokens, string TokenStatus)
{
    public DateTimeOffset EndsAt { get; init; }
}

public sealed record T3CodeOverview(
    DateTimeOffset GeneratedAt,
    string Range,
    DateTimeOffset? StartsAt,
    DateTimeOffset EndsAt,
    string State,
    IReadOnlyList<T3CodeSourceStatus> Sources,
    T3CodeUsageTotals Totals,
    T3CodeCoverage Coverage,
    IReadOnlyList<T3CodeModelUsage> Models,
    IReadOnlyList<T3CodeTimelinePoint> Timeline,
    int BucketMinutes)
{
    public DateTimeOffset? From => StartsAt;
    public DateTimeOffset To => EndsAt;
    public string TimeZone { get; init; } = "UTC";
    public string UsageScope => "main_agent";
    // The client source is T3. Supplier identifies the service behind it,
    // not the author of the model selected by the user.
    public string Supplier { get; init; } = "all";
    public bool OverlapsNativeLedgers => Supplier is "all" or "openai" or "anthropic";
    /// <summary>Quantified overlap with the native ledgers (overlap-coverage §2).</summary>
    public T3CodeOverlap? Overlap { get; init; }
    public string Provenance { get; init; } = "t3_local_projection";
    public IReadOnlyList<string> EvidenceSources { get; init; } = ["t3_local_projection"];
}
