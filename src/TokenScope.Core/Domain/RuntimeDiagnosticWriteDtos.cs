namespace TokenScope.Core.Domain;

public sealed record RuntimeDiagnosticWriteCounter(
    string SourceId,
    long Attempts,
    long Failures,
    long BusyFailures,
    string? LastResult,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastFailureAt,
    string? LastFailureCode);

public sealed record RuntimeDiagnosticWriteReport(
    string State,
    IReadOnlyList<RuntimeDiagnosticWriteCounter> Sources);
