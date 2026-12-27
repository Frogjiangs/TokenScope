namespace TokenScope.Core.Domain;

/// <summary>
/// Read-only proof of the currently active quota retention policy. Counts may
/// overlap because one sample can be both the latest source value and a Runway
/// input. The current policy deliberately keeps every raw row.
/// </summary>
public sealed record QuotaRetentionPreview(
    string PolicyVersion,
    DateTimeOffset GeneratedAt,
    string Provider,
    long TotalRows,
    long ProtectedRows,
    long EligibleDeleteRows,
    long LatestWindowSourceRows,
    long UnfinishedResetCycleRows,
    long RunwayInputRows,
    long AuditEvidenceRows,
    long MinuteBucketedAppServerRows,
    long RawJsonlRows,
    bool DestructiveActionExecuted,
    bool BackupRequiredBeforePurge,
    string Strategy);
