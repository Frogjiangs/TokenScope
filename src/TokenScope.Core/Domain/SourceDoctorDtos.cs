using TokenScope.Core.IO;

namespace TokenScope.Core.Domain;

public sealed record DatabaseIntegritySnapshot(
    DateTimeOffset CheckedAt,
    string State,
    string? ErrorCode,
    string Message,
    bool DatabaseExists,
    long? DatabaseBytes,
    long? WalBytes,
    long? ShmBytes,
    int? SchemaVersion,
    long? PageCount,
    long? FreePageCount,
    IReadOnlyList<string> QuickCheck,
    IReadOnlyList<string> IntegrityCheck)
{
    /// <summary>
    /// "quick", "full", or "metadata". A full integrity check is intentionally
    /// opt-in because it can be expensive on a large local history.
    /// </summary>
    public string InspectionLevel { get; init; } = "metadata";

    public bool FullIntegrityCheckPerformed { get; init; }
}

public sealed record SourceDoctorSnapshot(
    DateTimeOffset GeneratedAt,
    string State,
    DatabaseIntegritySnapshot Database,
    IReadOnlyList<SourcePathStatus> Paths,
    IReadOnlyList<SourceDiagnostic> Sources,
    string? SettingsLoadIssue,
    IReadOnlyList<string> Recommendations)
{
    public string CoreState { get; init; } = "healthy";

    public string OptionalState { get; init; } = "neutral";

    public string InspectionLevel { get; init; } = "quick";

    public RuntimeDiagnosticWriteReport? DiagnosticWrites { get; init; }
}

public sealed record DatabaseRepairRequest(
    bool DryRun,
    string? Action,
    string? Confirmation,
    bool AllowDataLoss = false)
{
    public const string RebuildAction = "rebuild";
    public const string BackupAction = "backup";
    public const string RequiredConfirmation = "REPAIR DATABASE";
}

public sealed record DatabaseRepairResult(
    DateTimeOffset CompletedAt,
    string State,
    string Action,
    bool DryRun,
    bool Changed,
    bool RestartRequired,
    bool DataLossExpected,
    string Message,
    string? ErrorCode,
    string? BackupPath,
    string? CandidatePath,
    string? PendingManifestPath,
    DatabaseIntegritySnapshot Before,
    DatabaseIntegritySnapshot? Candidate)
{
    public DatabaseMaintenancePreflight? MaintenancePreflight { get; init; }
}

public sealed record PendingDatabaseRepairResult(
    DateTimeOffset CompletedAt,
    string State,
    bool Applied,
    bool RolledBack,
    string Message,
    string? ErrorCode,
    string? BackupPath,
    string? RollbackPath)
{
    /// <summary>
    /// The live generation may have been moved and automatic rollback could
    /// not be proven. Hosts must stop before opening the canonical path with
    /// ReadWriteCreate, otherwise a missing main file could be replaced by an
    /// empty database and conceal the recovery failure.
    /// </summary>
    public bool UnsafeToContinue =>
        string.Equals(State, "failed", StringComparison.Ordinal)
        && !Applied
        && !RolledBack
        && !string.IsNullOrWhiteSpace(RollbackPath);
}
