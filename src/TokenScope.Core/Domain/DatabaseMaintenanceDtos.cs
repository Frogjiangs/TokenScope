namespace TokenScope.Core.Domain;

public static class DatabaseMaintenanceOperations
{
    public const string Backup = "backup";
    public const string Rebuild = "rebuild";
    public const string Migration = "migration";
    public const string CjkShadowIndex = "cjk_shadow_index";
    public const string Vacuum = "vacuum";
}

/// <summary>
/// A conservative, read-only disk-space decision made immediately before a
/// database maintenance operation. Unknown capacity blocks writes rather than
/// treating the disk as spacious.
/// </summary>
public sealed record DatabaseMaintenancePreflight(
    DateTimeOffset CheckedAt,
    string Operation,
    string State,
    string? ErrorCode,
    string Message,
    string VolumeRoot,
    long? AvailableBytes,
    long SourceFootprintBytes,
    long EstimatedTemporaryBytes,
    long RequiredFreeBytes)
{
    public bool IsReady => string.Equals(State, "ready", StringComparison.Ordinal);
}

public sealed record ContentLogicalPurgeResult(
    DateTimeOffset CompletedAt,
    string State,
    long DeletedMessages,
    bool PhysicalReclaimPending,
    string Message,
    ContentStorageSnapshot Before,
    ContentStorageSnapshot After);

public sealed record ContentStorageReclaimResult(
    DateTimeOffset CompletedAt,
    string State,
    bool Changed,
    string Message,
    string? ErrorCode,
    DatabaseMaintenancePreflight Preflight,
    ContentStorageSnapshot Before,
    ContentStorageSnapshot? After);
