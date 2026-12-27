namespace TokenScope.Core.Domain;

public enum SourceRepresentationKind
{
    DetailedTokenEvent,
    CumulativeSnapshot,
    Summary,
    LiveNotification,
    OtelDelivery,
    ArchivedCopy
}

public enum SourceObservationParseStatus
{
    Parsed,
    UnsupportedSchema,
    CriticalDrift,
    Unparseable,
    IgnoredNonToken
}

public enum CanonicalTokenEventStatus
{
    Staged,
    Counted,
    QuarantinedConflict,
    Partial,
    Superseded
}

public enum CanonicalTokenExactness
{
    Exact,
    Estimated,
    Unknown
}

public enum CanonicalTokenCompleteness
{
    Complete,
    Partial,
    Unknown
}

public enum EventEvidenceRelation
{
    PrimaryEvidence,
    Corroborates,
    Summarizes,
    Duplicates,
    Conflicts,
    Supersedes
}

public enum EventEvidenceAuthority
{
    OfficialApi,
    OfficialLocalStore,
    Otel,
    Derived,
    Manual
}

/// <summary>
/// A source fact. Locators and payloads are represented only by opaque hashes;
/// raw paths and raw JSON are deliberately absent from this contract.
/// </summary>
public sealed record CanonicalSourceObservation(
    int QualityEpoch,
    string ObservationId,
    string SourceInstanceId,
    string SourceKind,
    string SourceLocatorHash,
    long SourceGeneration,
    string SourcePosition,
    DateTimeOffset ObservedAt,
    DateTimeOffset? EventTime,
    string SourceSchemaId,
    string ParserContractId,
    string PayloadFingerprint,
    SourceRepresentationKind RepresentationKind,
    string CollectionRunId,
    SourceObservationParseStatus ParseStatus);

/// <summary>
/// A single accounting fact. OwnerThreadId is the only additive owner; task
/// families and copied context are read-model relationships, never owners.
/// </summary>
public sealed record CanonicalTokenEvent(
    int QualityEpoch,
    string CanonicalEventId,
    string AccountingContractId,
    string Provider,
    string? OwnerThreadId,
    DateTimeOffset? EventTime,
    long? DeltaInputTokens,
    long? DeltaCachedInputTokens,
    long? DeltaCacheWriteInputTokens,
    long? DeltaOutputTokens,
    long? DeltaReasoningOutputTokens,
    long? DeltaTotalTokens,
    CanonicalTokenExactness Exactness,
    CanonicalTokenCompleteness Completeness,
    CanonicalTokenEventStatus Status,
    string? SemanticFingerprint);

public sealed record CanonicalEventEvidence(
    int QualityEpoch,
    string AccountingContractId,
    string CanonicalEventId,
    string ObservationId,
    EventEvidenceRelation Relation,
    EventEvidenceAuthority Authority,
    string SelectionReason,
    string? ConflictCode = null);

public enum CanonicalMeteringWriteOutcome
{
    Applied,
    Duplicate
}

public sealed record CanonicalMeteringContractStatus(
    int SchemaVersion,
    int ShadowQualityEpoch,
    bool ShadowEpochActivated,
    long ObservationCount,
    long EventCount,
    long ExactCountedEventCount,
    long EvidenceCount);
