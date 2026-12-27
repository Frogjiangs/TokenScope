using TokenScope.Core.Domain;

namespace TokenScope.Core.OpenTelemetry;

public enum CodexOtelConfigurationOwnership
{
    None,
    TokenScopeManaged,
    UserOwned,
    Mixed
}

public sealed record CodexOtelStatusInput(
    bool ReceiverEnabled,
    bool ConfigurationComplete,
    CodexOtelConfigurationOwnership ConfigurationOwnership,
    bool ConfigurationConflict,
    bool ListenerActive,
    bool AcceptedBatchObserved,
    bool AcceptedBatchStale,
    DateTimeOffset? LastAcceptedAtUtc,
    bool RuntimeAvailable = true,
    bool ConfigurationInspectionReliable = true);

public sealed record CodexOtelStatusContract(
    string State,
    string Reason,
    CodexOtelConfigurationOwnership ConfigurationOwnership,
    bool ConfigurationMutationAllowed,
    DateTimeOffset? LastAcceptedAtUtc,
    ProvenanceGrade Provenance)
{
    public const string Disabled = "disabled";
    public const string Configured = "configured";
    public const string Listening = "listening";
    public const string Accepted = "accepted";
    public const string Stale = "stale";
    public const string Conflict = "conflict";

    /// <summary>
    /// Reduces configuration and receiver observations to mutually exclusive
    /// states. Ownership is also carried as a mutation guard: user-owned or
    /// mixed OTel configuration is never eligible for automatic replacement.
    /// </summary>
    public static CodexOtelStatusContract Evaluate(CodexOtelStatusInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var mutationAllowed = input.RuntimeAvailable
            && input.ConfigurationInspectionReliable
            && input.ConfigurationOwnership is
                CodexOtelConfigurationOwnership.None
                or CodexOtelConfigurationOwnership.TokenScopeManaged;

        if (input.ConfigurationConflict)
        {
            return Create(
                Conflict,
                "configuration_conflict_requires_manual_resolution",
                input.ConfigurationOwnership,
                mutationAllowed: false,
                input.LastAcceptedAtUtc,
                ProvenanceGrade.StaleOrUnknown);
        }

        if (input.AcceptedBatchObserved && input.AcceptedBatchStale)
        {
            return Create(
                Stale,
                "last_accepted_batch_is_stale",
                input.ConfigurationOwnership,
                mutationAllowed,
                input.LastAcceptedAtUtc,
                ProvenanceGrade.StaleOrUnknown);
        }

        if (input.AcceptedBatchObserved)
        {
            return Create(
                Accepted,
                "clean_batch_accepted",
                input.ConfigurationOwnership,
                mutationAllowed,
                input.LastAcceptedAtUtc,
                ProvenanceGrade.OfficialLive);
        }

        if (input.ListenerActive)
        {
            return Create(
                Listening,
                "receiver_listening_without_accepted_batch",
                input.ConfigurationOwnership,
                mutationAllowed,
                null,
                ProvenanceGrade.StaleOrUnknown);
        }

        if (input.ConfigurationComplete)
        {
            return Create(
                Configured,
                input.ReceiverEnabled
                    ? "configuration_complete_receiver_not_listening"
                    : "configuration_complete_receiver_disabled",
                input.ConfigurationOwnership,
                mutationAllowed,
                null,
                ProvenanceGrade.StaleOrUnknown);
        }

        return Create(
            Disabled,
            input.ReceiverEnabled
                ? "receiver_enabled_without_complete_configuration"
                : "receiver_and_configuration_disabled",
            input.ConfigurationOwnership,
            mutationAllowed,
            null,
            ProvenanceGrade.StaleOrUnknown);
    }

    public static CodexOtelStatusContract FromSnapshots(
        CodexOtelRuntimeSnapshot? runtime,
        CodexOtelConfigurationDiagnostic? configuration,
        bool settingsConflict,
        bool configurationInspectionReliable)
    {
        var ownership = InferConservativeOwnership(configuration);
        var configurationComplete = configuration is not null
            && configuration.OtelTableCount == 1
            && string.Equals(configuration.EndpointState, "matches", StringComparison.Ordinal)
            && string.Equals(configuration.ProtocolState, "json", StringComparison.Ordinal)
            && string.Equals(configuration.AuthorizationState, "bearer", StringComparison.Ordinal)
            && string.Equals(configuration.LogUserPromptState, "false", StringComparison.Ordinal);
        var configurationConflict = settingsConflict
            || configuration is
            {
                ConfigExists: true,
                OtelTableCount: > 0
            } && !configurationComplete;
        var listenerActive = runtime is not null
            && (string.Equals(runtime.ListenerState, "running", StringComparison.Ordinal)
                || string.Equals(runtime.ListenerState, "listening", StringComparison.Ordinal));
        var cleanBatch = listenerActive
            && runtime?.LastBatch is
            {
                Accepted: true,
                MalformedRecords: 0
            };
        var batchStale = cleanBatch
            && (string.Equals(runtime!.FreshnessState, "stale", StringComparison.Ordinal)
                || string.Equals(runtime.State, "stale", StringComparison.Ordinal));

        return Evaluate(
            new CodexOtelStatusInput(
                ReceiverEnabled: runtime?.Enabled == true,
                ConfigurationComplete: configurationComplete,
                ConfigurationOwnership: ownership,
                ConfigurationConflict: configurationConflict,
                ListenerActive: listenerActive,
                AcceptedBatchObserved: cleanBatch,
                AcceptedBatchStale: batchStale,
                LastAcceptedAtUtc: cleanBatch ? runtime!.LastReceivedAtUtc : null,
                RuntimeAvailable: runtime is not null,
                ConfigurationInspectionReliable: configurationInspectionReliable));
    }

    public static string FormatOwnership(
        CodexOtelConfigurationOwnership ownership)
    {
        return ownership switch
        {
            CodexOtelConfigurationOwnership.None => "none",
            CodexOtelConfigurationOwnership.TokenScopeManaged => "tokenscope_managed",
            CodexOtelConfigurationOwnership.UserOwned => "user_owned",
            CodexOtelConfigurationOwnership.Mixed => "mixed",
            _ => "mixed"
        };
    }

    private static CodexOtelConfigurationOwnership InferConservativeOwnership(
        CodexOtelConfigurationDiagnostic? configuration)
    {
        if (configuration is null
            || !configuration.ConfigExists
            || configuration.OtelTableCount == 0)
        {
            return CodexOtelConfigurationOwnership.None;
        }

        return configuration.OtelTableCount == 1
            ? CodexOtelConfigurationOwnership.UserOwned
            : CodexOtelConfigurationOwnership.Mixed;
    }

    private static CodexOtelStatusContract Create(
        string state,
        string reason,
        CodexOtelConfigurationOwnership ownership,
        bool mutationAllowed,
        DateTimeOffset? lastAcceptedAtUtc,
        ProvenanceGrade provenance)
    {
        return new CodexOtelStatusContract(
            state,
            reason,
            ownership,
            mutationAllowed,
            lastAcceptedAtUtc,
            provenance);
    }
}
