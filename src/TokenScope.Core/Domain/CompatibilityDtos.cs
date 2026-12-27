namespace TokenScope.Core.Domain;

public sealed record CodexCompatibilityManifest(
    string AdapterName,
    string AdapterVersion,
    string SchemaProfile,
    string CapabilityRevision,
    bool IgnoresUnknownFields,
    IReadOnlyList<string> SupportedEnvelopeTypes,
    IReadOnlyList<string> SupportedEventMessageTypes,
    IReadOnlyList<string> SupportedResponseItemTypes,
    IReadOnlyList<string> RequiredTokenCountPaths,
    IReadOnlyList<string> OptionalTokenCountPaths,
    IReadOnlyList<string> PrivacyGuarantees);

public sealed record CompatibilityAnomaly(
    DateTimeOffset ObservedAt,
    string Code,
    string EventType,
    string FieldPath,
    string SourceFile,
    string Message)
{
    public bool DegradesCompatibility { get; init; } = true;
}

public sealed record CodexCompatibilityReport(
    string State,
    CodexCompatibilityManifest Capabilities,
    IReadOnlyList<CompatibilityAnomaly> RecentAnomalies,
    IReadOnlyList<SourceDiagnostic> SourceDiagnostics);
