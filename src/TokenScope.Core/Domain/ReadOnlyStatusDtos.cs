using System.Text.Json.Serialization;
using TokenScope.Core.Configuration;

namespace TokenScope.Core.Domain;

public enum ReadOnlyInspectionLevel
{
    Metadata,
    Quick,
    Full
}

public sealed record ReadOnlyDatabaseVersion(
    int Supported,
    int? Observed);

public sealed record ReadOnlyDatabaseCounts(
    long? Bytes,
    long? Pages,
    long? FreePages,
    long? Tables,
    long? Indexes,
    long? RequiredContracts,
    long ExpectedRequiredContracts);

public sealed record ReadOnlyDatabaseTimes(
    DateTimeOffset? LastWriteAt);

public sealed record ReadOnlyIntegrityStatus(
    bool Performed,
    string State,
    string Code,
    long? ResultCount);

/// <summary>
/// Stable, content-free output for commands that must inspect an existing
/// TokenScope database without initializing or mutating it.
/// </summary>
public sealed record ReadOnlyStatusDocument(
    string Contract,
    int ContractVersion,
    string Command,
    bool ReadOnly,
    string Inspection,
    string State,
    string Code,
    DateTimeOffset CheckedAt,
    ReadOnlyDatabaseVersion Version,
    ReadOnlyDatabaseCounts Counts,
    ReadOnlyDatabaseTimes Times,
    ReadOnlyIntegrityStatus Integrity)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FixtureSourceStatus? Fixture { get; init; }

    public const string ContractName = "tokenscope.read_only_status";

    public const int CurrentContractVersion = 1;

    public RuntimeDiagnosticWriteReport? DiagnosticWrites { get; init; }
}
