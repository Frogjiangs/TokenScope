namespace TokenScope.Core.Domain;

public sealed record CodexOtelEvent
{
    public required string EventKey { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required string EventName { get; init; }
    public required string ConversationId { get; init; }
    public string? Model { get; init; }
    public string? Slug { get; init; }
    public string? AppVersion { get; init; }
    public string? Originator { get; init; }
    public string? TerminalType { get; init; }
    public long? DurationMilliseconds { get; init; }
    public bool? Success { get; init; }
    public int? HttpStatusCode { get; init; }
    public long? Attempt { get; init; }
    public string? EventKind { get; init; }
    public string? ProviderName { get; init; }
    public string? ReasoningEffort { get; init; }
    public long? ContextWindow { get; init; }
    public string? ApprovalPolicy { get; init; }
    public string? SandboxPolicy { get; init; }
    public long? PromptLength { get; init; }
    public string? ToolName { get; init; }
    public string? CallId { get; init; }
    public string? Decision { get; init; }
    public string? DecisionSource { get; init; }
    public TokenUsage? Usage { get; init; }
    public long? TimeToFirstTokenMilliseconds { get; init; }
    public string? ServiceTier { get; init; }
    public string? ModelReasoningEffort { get; init; }
    public ProvenanceGrade Provenance { get; init; } = ProvenanceGrade.OfficialLive;
}

public sealed record CodexOtelNormalizeResult(
    bool Rejected,
    string State,
    string? ErrorCode,
    IReadOnlyList<CodexOtelEvent> Events,
    int TotalRecords,
    int UnknownRecords,
    int MalformedRecords);

public sealed record CodexOtelIngestResult(
    bool Accepted,
    string State,
    string? ErrorCode,
    long PayloadBytes,
    int TotalRecords,
    int NormalizedEvents,
    int InsertedEvents,
    int DuplicateEvents,
    int UnknownRecords,
    int MalformedRecords)
{
    public DateTimeOffset ReceivedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record CodexOtelSummary(
    DateTimeOffset? Since,
    long EventCount,
    long ConversationCount,
    long ApiRequestCount,
    long SuccessfulApiRequestCount,
    long SseEventCount,
    long WebsocketRequestCount,
    long SuccessfulWebsocketRequestCount,
    long WebsocketEventCount,
    long ToolResultCount,
    long SuccessfulToolResultCount,
    TokenUsage Usage,
    DateTimeOffset? LastObservedAt,
    ProvenanceGrade Provenance);

public sealed record CodexOtelPruneResult(
    DateTimeOffset OlderThan,
    long MaximumRows,
    long DeletedByAge,
    long DeletedByRowLimit,
    long RemainingRows,
    DateTimeOffset CompletedAt);

public sealed record CodexOtelHttpHostStatus(
    string State,
    int Port,
    Uri? Endpoint,
    DateTimeOffset? StartedAt,
    string? ErrorCode,
    CodexOtelIngestResult? LastBatch,
    DateTimeOffset? LastRejectedRequestAtUtc,
    string? LastRejectedRequestCode,
    long RejectedRequestCount);
