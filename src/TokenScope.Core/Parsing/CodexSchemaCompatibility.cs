using TokenScope.Core.Domain;

namespace TokenScope.Core.Parsing;

public sealed class CodexSchemaDriftException : FormatException
{
    public CodexSchemaDriftException(string eventType, string fieldPath, string reason)
        : base($"Unsupported {eventType} shape at {fieldPath}: {reason}.")
    {
        EventType = eventType;
        FieldPath = fieldPath;
        Reason = reason;
    }

    public string Code => "codex_schema_drift";

    public string EventType { get; }

    public string FieldPath { get; }

    public string Reason { get; }
}

public static class CodexSchemaCompatibility
{
    private const int MaximumRecentAnomalies = 32;
    private static readonly object RecentGate = new();
    private static readonly Dictionary<AnomalyKey, CompatibilityAnomaly> Recent = new();
    private static readonly LinkedList<AnomalyKey> RecentOrder = new();

    public static CodexCompatibilityManifest Capabilities { get; } = new(
        AdapterName: "TokenScope Codex local JSONL adapter",
        AdapterVersion: "0.2.0",
        SchemaProfile: "codex-local-jsonl-v1",
        CapabilityRevision: "2026-08-11",
        IgnoresUnknownFields: true,
        SupportedEnvelopeTypes:
        [
            "session_meta",
            "turn_context",
            "event_msg",
            "response_item"
        ],
        SupportedEventMessageTypes:
        [
            "token_count",
            "task_started",
            "task_completed",
            "task_complete (legacy)",
            "context_compacted",
            "sub_agent_activity",
            "user_message (content opt-in only)"
        ],
        SupportedResponseItemTypes:
        [
            "function_call (metadata only)",
            "custom_tool_call (metadata only)",
            "tool_search_call (metadata only)",
            "message (content opt-in only)"
        ],
        RequiredTokenCountPaths:
        [
            "payload.info",
            "payload.info.total_token_usage",
            "payload.info.total_token_usage.input_tokens",
            "payload.info.total_token_usage.output_tokens",
            "payload.info.total_token_usage.total_tokens"
        ],
        OptionalTokenCountPaths:
        [
            "payload.info.last_token_usage",
            "payload.info.last_token_usage.input_tokens",
            "payload.info.last_token_usage.cached_input_tokens",
            "payload.info.last_token_usage.cache_write_input_tokens",
            "payload.info.last_token_usage.output_tokens",
            "payload.info.last_token_usage.reasoning_output_tokens",
            "payload.info.last_token_usage.total_tokens",
            "payload.info.total_token_usage.cached_input_tokens",
            "payload.info.total_token_usage.cache_write_input_tokens",
            "payload.info.total_token_usage.reasoning_output_tokens",
            "payload.info.model_context_window",
            "payload.rate_limits.primary.used_percent",
            "payload.rate_limits.primary.window_minutes",
            "payload.rate_limits.primary.resets_at",
            "payload.rate_limits.secondary.used_percent",
            "payload.rate_limits.secondary.window_minutes",
            "payload.rate_limits.secondary.resets_at",
            "payload.rate_limits.plan_type"
        ],
        PrivacyGuarantees:
        [
            "Compatibility diagnostics never retain JSONL lines or message content.",
            "Tool arguments and tool results are never parsed into compatibility diagnostics.",
            "Only anomaly code, field path, event type, timestamp, and source file name are retained."
        ]);

    public static void Record(
        CodexSchemaDriftException exception,
        string sourcePath,
        bool degradesCompatibility = true)
    {
        var anomaly = new CompatibilityAnomaly(
            DateTimeOffset.UtcNow,
            exception.Code,
            exception.EventType,
            exception.FieldPath,
            Path.GetFileName(sourcePath),
            exception.Message)
        {
            DegradesCompatibility = degradesCompatibility
        };
        var key = new AnomalyKey(
            anomaly.Code,
            anomaly.EventType,
            anomaly.FieldPath,
            anomaly.SourceFile,
            anomaly.DegradesCompatibility);

        lock (RecentGate)
        {
            if (Recent.ContainsKey(key))
            {
                RecentOrder.Remove(key);
            }

            Recent[key] = anomaly;
            RecentOrder.AddLast(key);
            while (Recent.Count > MaximumRecentAnomalies
                   && RecentOrder.First is { } oldest)
            {
                RecentOrder.RemoveFirst();
                Recent.Remove(oldest.Value);
            }
        }
    }

    public static IReadOnlyList<CompatibilityAnomaly> GetRecentAnomalies()
    {
        lock (RecentGate)
        {
            return Recent.Values
                .OrderByDescending(static item => item.ObservedAt)
                .ToArray();
        }
    }

    public static CodexCompatibilityReport CreateReport(IReadOnlyList<SourceDiagnostic> diagnostics)
    {
        var anomalies = GetRecentAnomalies();
        var compatibilityDiagnostic = diagnostics.FirstOrDefault(
            static item => item.SourceId == "codex-schema-compatibility");
        var hasUnresolvedDegradingAnomaly = anomalies.Any(
            item => item.DegradesCompatibility
                    && (compatibilityDiagnostic is null
                        || item.ObservedAt > compatibilityDiagnostic.UpdatedAt));
        var persistedSchemaDegradation =
            compatibilityDiagnostic is not null
            && !string.Equals(
                compatibilityDiagnostic.State,
                "healthy",
                StringComparison.OrdinalIgnoreCase);
        return new CodexCompatibilityReport(
            hasUnresolvedDegradingAnomaly || persistedSchemaDegradation
                ? "degraded"
                : "compatible",
            Capabilities,
            anomalies,
            diagnostics);
    }

    private readonly record struct AnomalyKey(
        string Code,
        string EventType,
        string FieldPath,
        string SourceFile,
        bool DegradesCompatibility);
}
