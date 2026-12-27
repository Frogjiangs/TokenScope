using TokenScope.Core.Contracts;

namespace TokenScope.Core.Domain;

public enum ProvenanceGrade
{
    OfficialLive,
    LocalExact,
    DerivedEstimate,
    StaleOrUnknown
}

public sealed record TokenUsage(
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long ReportedTotalTokens)
{
    public static TokenUsage Empty { get; } = new(0, 0, 0, 0, 0, 0);

    public TokenUsage DeltaFrom(TokenUsage previous)
    {
        return new TokenUsage(
            Math.Max(0, InputTokens - previous.InputTokens),
            Math.Max(0, CachedInputTokens - previous.CachedInputTokens),
            Math.Max(0, CacheWriteInputTokens - previous.CacheWriteInputTokens),
            Math.Max(0, OutputTokens - previous.OutputTokens),
            Math.Max(0, ReasoningOutputTokens - previous.ReasoningOutputTokens),
            Math.Max(0, ReportedTotalTokens - previous.ReportedTotalTokens));
    }

    public bool IsMonotonicFrom(TokenUsage previous)
    {
        return InputTokens >= previous.InputTokens
            && CachedInputTokens >= previous.CachedInputTokens
            && CacheWriteInputTokens >= previous.CacheWriteInputTokens
            && OutputTokens >= previous.OutputTokens
            && ReasoningOutputTokens >= previous.ReasoningOutputTokens
            && ReportedTotalTokens >= previous.ReportedTotalTokens;
    }
}

[Flags]
internal enum TokenUsageFieldPresence
{
    None = 0,
    InputTokens = 1 << 0,
    CachedInputTokens = 1 << 1,
    CacheWriteInputTokens = 1 << 2,
    OutputTokens = 1 << 3,
    ReasoningOutputTokens = 1 << 4,
    TotalTokens = 1 << 5,
    All = InputTokens
          | CachedInputTokens
          | CacheWriteInputTokens
          | OutputTokens
          | ReasoningOutputTokens
          | TotalTokens
}

public sealed record QuotaWindow(
    string WindowName,
    double UsedPercent,
    int? WindowMinutes,
    DateTimeOffset? ResetsAt,
    string? PlanType,
    ProvenanceGrade Provenance)
{
    public string Source { get; init; } = QuotaSources.CodexLocalJsonl;

    public DateTimeOffset? FetchedAt { get; init; }
}

public sealed record SchemaCompatibilityWarning(
    string EventType,
    string FieldPath,
    string Reason)
{
    public bool DegradesCompatibility { get; init; } = true;
}

public sealed record ParsedTelemetryEvent
{
    public required string EventKey { get; init; }
    public required string SourcePath { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required string Kind { get; init; }
    public string? SessionId { get; init; }
    public string? ForkedFromSessionId { get; init; }
    public bool ForkAncestryAmbiguous { get; init; }
    public string SessionKind { get; init; } = "root";
    public string? ThreadSource { get; init; }
    public string? AgentNickname { get; init; }
    public string? AgentRole { get; init; }
    public string? AgentPath { get; init; }
    public int? AgentDepth { get; init; }
    public string? ProjectPath { get; init; }
    public string? Model { get; init; }
    public string? CliVersion { get; init; }
    public string? TurnId { get; init; }
    public long? ContextWindow { get; init; }
    public TokenUsage? LastTokenUsage { get; init; }
    public TokenUsage? TotalTokenUsage { get; init; }
    // Parser-only schema evidence. These internal members deliberately stay out
    // of the public DTO/JSON contract while allowing the canonical shadow model
    // to distinguish an absent optional field from an explicit numeric zero.
    internal TokenUsageFieldPresence LastTokenUsageFieldPresence { get; init; }
    internal TokenUsageFieldPresence TotalTokenUsageFieldPresence { get; init; }
    internal bool HasSupplementalRateLimit { get; init; }
    internal CanonicalTokenCompleteness LastTokenUsageCompleteness =>
        LastTokenUsage is null
            ? CanonicalTokenCompleteness.Unknown
            : LastTokenUsageFieldPresence == TokenUsageFieldPresence.All
                ? CanonicalTokenCompleteness.Complete
                : CanonicalTokenCompleteness.Partial;
    internal CanonicalTokenCompleteness TotalTokenUsageCompleteness =>
        TotalTokenUsage is null
            ? CanonicalTokenCompleteness.Unknown
            : TotalTokenUsageFieldPresence == TokenUsageFieldPresence.All
                ? CanonicalTokenCompleteness.Complete
                : CanonicalTokenCompleteness.Partial;
    public QuotaWindow? PrimaryQuota { get; init; }
    public QuotaWindow? SecondaryQuota { get; init; }
    public string? Role { get; init; }
    public string? Content { get; init; }
    public string? ToolName { get; init; }
    public string? ToolNamespace { get; init; }
    public string? ToolCallId { get; init; }
    public string? SubAgentKind { get; init; }
    public string? SubAgentPath { get; init; }
    public string? SubAgentThreadId { get; init; }
    public long? DurationMilliseconds { get; init; }
    public IReadOnlyList<SchemaCompatibilityWarning> CompatibilityWarnings { get; init; } =
        Array.Empty<SchemaCompatibilityWarning>();
    public ProvenanceGrade Provenance { get; init; } = ProvenanceGrade.LocalExact;
}

public sealed record SessionSnapshot
{
    public required string Provider { get; init; }
    public required string SessionId { get; init; }
    public required string SourcePath { get; init; }
    public string? ParentSessionId { get; init; }
    public string SessionKind { get; init; } = "root";
    public string? ThreadSource { get; init; }
    public string? AgentNickname { get; init; }
    public string? AgentRole { get; init; }
    public string? AgentPath { get; init; }
    public int? AgentDepth { get; init; }
    public string? ProjectPath { get; init; }
    public string? ProjectName { get; init; }
    public ProjectIdentity? Project { get; init; }
    public string? Model { get; init; }
    public string? CliVersion { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset LastEventAt { get; init; }
    public TokenUsage TotalUsage { get; init; } = TokenUsage.Empty;
    public TokenUsage? LastUsage { get; init; }
    public long? ContextWindow { get; init; }
    public QuotaWindow? PrimaryQuota { get; init; }
    public QuotaWindow? SecondaryQuota { get; init; }
    public string Coverage { get; init; } = "tail_snapshot";
    public ProvenanceGrade Provenance { get; init; } = ProvenanceGrade.LocalExact;
}

public sealed record TokenSample(
    string EventKey,
    string Provider,
    string SessionId,
    DateTimeOffset Timestamp,
    TokenUsage Total,
    TokenUsage? Delta,
    bool IsBaseline,
    ProvenanceGrade Provenance)
{
    public string? LogicalEventKey { get; init; }

    public long? TokenOrdinal { get; init; }

    public string? SemanticFingerprint { get; init; }
}

public sealed record QuotaSampleWrite(
    string EventKey,
    string Provider,
    string? SessionId,
    DateTimeOffset Timestamp,
    QuotaWindow Quota);

public sealed record ToolObservation(
    string EventKey,
    string Provider,
    string SessionId,
    DateTimeOffset Timestamp,
    string ToolName,
    string? ToolNamespace,
    string? CallId,
    long? DurationMilliseconds,
    string? ProjectPath);

public sealed record MessageObservation(
    string EventKey,
    string Provider,
    string SessionId,
    DateTimeOffset Timestamp,
    string Role,
    string Content,
    string? ProjectPath);

public sealed record CollectorCheckpoint(
    string SourcePath,
    long ByteOffset,
    long FileLength,
    DateTimeOffset LastWriteAt,
    string? PendingReason,
    DateTimeOffset UpdatedAt)
{
    public long? NextTokenOrdinal { get; init; }

    public string TokenOrdinalContract { get; init; } =
        CodexSemanticContract.UntrustedTokenOrdinalContractId;
}

public sealed record SourceContinuityMarker(
    string Scope,
    string SourcePath,
    long ByteOffset,
    string Fingerprint,
    DateTimeOffset UpdatedAt);

public sealed record SourceDiagnostic(
    string SourceId,
    string Provider,
    string State,
    string Message,
    DateTimeOffset UpdatedAt,
    long ParsedEvents,
    long ParseErrors,
    long SkippedOversizedLines,
    double CoveragePercent,
    DateTimeOffset? LastAttemptAt = null,
    DateTimeOffset? LastSuccessAt = null,
    string? LastFailureCode = null);
