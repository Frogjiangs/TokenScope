using System.Globalization;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.OpenTelemetry;

public sealed class CodexOtlpJsonNormalizer
{
    private const string ConversationStarts = "codex.conversation_starts";
    private const string ApiRequest = "codex.api_request";
    private const string SseEvent = "codex.sse_event";
    private const string WebsocketRequest = "codex.websocket_request";
    private const string WebsocketEvent = "codex.websocket_event";
    private const string UserPrompt = "codex.user_prompt";
    private const string ToolDecision = "codex.tool_decision";
    private const string ToolResult = "codex.tool_result";
    private const string StartupPhase = "codex.startup_phase";
    private const long MaximumTokenCount = 1_000_000_000_000;

    private static readonly HashSet<string> SupportedEvents =
        new(StringComparer.Ordinal)
        {
            ConversationStarts,
            ApiRequest,
            SseEvent,
            WebsocketRequest,
            WebsocketEvent,
            UserPrompt,
            ToolDecision,
            ToolResult
        };

    // Deliberately excludes prompt, body, arguments, output, error.message,
    // user/account data, endpoint URLs, auth fields, and arbitrary attributes.
    private static readonly HashSet<string> AllowedAttributeKeys =
        new(StringComparer.Ordinal)
        {
            "event.name",
            "event.timestamp",
            "conversation.id",
            "app.version",
            "originator",
            "terminal.type",
            "model",
            "slug",
            "duration_ms",
            "success",
            "http.response.status_code",
            "attempt",
            "event.kind",
            "provider_name",
            "reasoning_effort",
            "context_window",
            "approval_policy",
            "sandbox_policy",
            "prompt_length",
            "tool_name",
            "call_id",
            "decision",
            "source",
            "input_token_count",
            "cached_token_count",
            "cache_write_token_count",
            "output_token_count",
            "reasoning_token_count",
            "tool_token_count",
            "ttft_ms",
            "service_tier",
            "model_reasoning_effort"
        };

    private readonly CodexOtelReceiverOptions _options;

    public CodexOtlpJsonNormalizer(CodexOtelReceiverOptions? options = null)
    {
        _options = options ?? new CodexOtelReceiverOptions();
        _options.Validate();
    }

    public CodexOtelNormalizeResult Normalize(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            return Rejected("empty_body");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                utf8Json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 32
                });
        }
        catch (JsonException)
        {
            return Rejected("invalid_json");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("resourceLogs", out var resourceLogs)
                || resourceLogs.ValueKind != JsonValueKind.Array)
            {
                return Rejected("unsupported_otlp_structure");
            }

            var records = new List<JsonElement>();
            var malformedStructures = 0;
            foreach (var resourceLog in resourceLogs.EnumerateArray())
            {
                if (resourceLog.ValueKind != JsonValueKind.Object
                    || !resourceLog.TryGetProperty("scopeLogs", out var scopeLogs)
                    || scopeLogs.ValueKind != JsonValueKind.Array)
                {
                    malformedStructures++;
                    continue;
                }

                foreach (var scopeLog in scopeLogs.EnumerateArray())
                {
                    if (scopeLog.ValueKind != JsonValueKind.Object
                        || !scopeLog.TryGetProperty("logRecords", out var logRecords)
                        || logRecords.ValueKind != JsonValueKind.Array)
                    {
                        malformedStructures++;
                        continue;
                    }

                    foreach (var record in logRecords.EnumerateArray())
                    {
                        if (records.Count >= _options.MaximumRecordsPerRequest)
                        {
                            return Rejected("record_limit_exceeded");
                        }

                        records.Add(record);
                    }
                }
            }

            var events = new List<CodexOtelEvent>(records.Count);
            var unknownRecords = 0;
            var malformedRecords = malformedStructures;
            foreach (var record in records)
            {
                var outcome = TryNormalizeRecord(record);
                switch (outcome.State)
                {
                    case RecordState.Accepted:
                        events.Add(outcome.Event!);
                        break;
                    case RecordState.Ignored:
                        break;
                    case RecordState.Unknown:
                        unknownRecords++;
                        break;
                    default:
                        malformedRecords++;
                        break;
                }
            }

            var state = malformedRecords > 0
                ? "degraded"
                : unknownRecords > 0
                    ? "accepted_with_unknown_events"
                    : "accepted";
            return new CodexOtelNormalizeResult(
                false,
                state,
                null,
                events,
                records.Count,
                unknownRecords,
                malformedRecords);
        }
    }

    internal RecordOutcome TryNormalizeRecord(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object
            || !record.TryGetProperty("attributes", out var attributesElement))
        {
            return RecordOutcome.Malformed;
        }

        if (!TryReadAttributes(attributesElement, out var attributes, out var hasErrorAttribute))
        {
            return RecordOutcome.Malformed;
        }

        if (!TryGetRequiredText(attributes, "event.name", 96, out var eventName))
        {
            return RecordOutcome.Malformed;
        }

        // Codex 0.142+ emits startup lifecycle telemetry. It has no token or
        // tool accounting meaning, so recognize and ignore it without storing
        // arbitrary phase metadata or flagging a forward-compatibility error.
        if (string.Equals(eventName, StartupPhase, StringComparison.Ordinal))
        {
            return RecordOutcome.Ignored;
        }

        if (!SupportedEvents.Contains(eventName))
        {
            return RecordOutcome.Unknown;
        }

        if (!TryGetRequiredIdentifier(attributes, "conversation.id", 128, out var conversationId)
            || !TryReadTimestamp(record, attributes, out var timestamp, out var timestampIdentity)
            || !TryGetText(attributes, "model", 192, out var model)
            || !TryGetText(attributes, "slug", 192, out var slug)
            || !TryGetText(attributes, "app.version", 64, out var appVersion)
            || !TryGetText(attributes, "originator", 128, out var originator)
            || !TryGetText(attributes, "terminal.type", 128, out var terminalType)
            || !TryGetLong(attributes, "duration_ms", 0, 7L * 24 * 60 * 60 * 1000, out var duration)
            || !TryGetBoolean(attributes, "success", out var explicitSuccess)
            || !TryGetLong(attributes, "http.response.status_code", 100, 599, out var status)
            || !TryGetLong(attributes, "attempt", 0, 10_000, out var attempt)
            || !TryGetText(attributes, "event.kind", 128, out var eventKind)
            || !TryGetText(attributes, "provider_name", 128, out var providerName)
            || !TryGetText(attributes, "reasoning_effort", 64, out var reasoningEffort)
            || !TryGetLong(attributes, "context_window", 1, 100_000_000, out var contextWindow)
            || !TryGetText(attributes, "approval_policy", 128, out var approvalPolicy)
            || !TryGetText(attributes, "sandbox_policy", 128, out var sandboxPolicy)
            || !TryGetLong(attributes, "prompt_length", 0, 1_000_000_000, out var promptLength)
            || !TryGetText(attributes, "tool_name", 256, out var toolName)
            || !TryGetIdentifier(attributes, "call_id", 256, out var callId)
            || !TryGetText(attributes, "decision", 64, out var decision)
            || !TryGetText(attributes, "source", 64, out var decisionSource)
            || !TryGetLong(attributes, "ttft_ms", 0, 7L * 24 * 60 * 60 * 1000, out var ttft)
            || !TryGetText(attributes, "service_tier", 64, out var serviceTier)
            || !TryGetText(attributes, "model_reasoning_effort", 64, out var modelReasoningEffort))
        {
            return RecordOutcome.Malformed;
        }

        if (eventName == ToolDecision
            && (string.IsNullOrWhiteSpace(toolName) || string.IsNullOrWhiteSpace(callId)))
        {
            return RecordOutcome.Malformed;
        }

        if (eventName == ToolResult && string.IsNullOrWhiteSpace(toolName))
        {
            return RecordOutcome.Malformed;
        }

        TokenUsage? usage = null;
        if ((eventName == SseEvent || eventName == WebsocketEvent)
            && string.Equals(eventKind, "response.completed", StringComparison.Ordinal))
        {
            if (!TryReadCompletedUsage(attributes, out usage))
            {
                return RecordOutcome.Malformed;
            }
        }

        bool? success = explicitSuccess;
        if (success is null && eventName == ApiRequest && status is not null)
        {
            success = status is >= 200 and <= 299 && !hasErrorAttribute;
        }
        else if (success is null && (eventName == SseEvent || eventName == WebsocketEvent))
        {
            success = !hasErrorAttribute;
        }

        var normalized = new CodexOtelEvent
        {
            EventKey = string.Empty,
            Timestamp = timestamp,
            EventName = eventName,
            ConversationId = conversationId,
            Model = model,
            Slug = slug,
            AppVersion = appVersion,
            Originator = originator,
            TerminalType = terminalType,
            DurationMilliseconds = duration,
            Success = success,
            HttpStatusCode = status is null ? null : checked((int)status.Value),
            Attempt = attempt,
            EventKind = eventKind,
            ProviderName = providerName,
            ReasoningEffort = reasoningEffort,
            ContextWindow = contextWindow,
            ApprovalPolicy = approvalPolicy,
            SandboxPolicy = sandboxPolicy,
            PromptLength = promptLength,
            ToolName = toolName,
            CallId = callId,
            Decision = decision,
            DecisionSource = decisionSource,
            Usage = usage,
            TimeToFirstTokenMilliseconds = ttft,
            ServiceTier = serviceTier,
            ModelReasoningEffort = modelReasoningEffort
        };
        return RecordOutcome.AcceptedWith(
            normalized with
            {
                EventKey = CreateEventKey(normalized, record, timestampIdentity)
            });
    }

    private static bool TryReadCompletedUsage(
        IReadOnlyDictionary<string, OtelScalar> attributes,
        out TokenUsage? usage)
    {
        usage = null;
        if (!TryGetLong(attributes, "input_token_count", 0, MaximumTokenCount, out var input)
            || !TryGetLong(attributes, "cached_token_count", 0, MaximumTokenCount, out var cached)
            || !TryGetLong(attributes, "cache_write_token_count", 0, MaximumTokenCount, out var cacheWrite)
            || !TryGetLong(attributes, "output_token_count", 0, MaximumTokenCount, out var output)
            || !TryGetLong(attributes, "reasoning_token_count", 0, MaximumTokenCount, out var reasoning)
            || !TryGetLong(attributes, "tool_token_count", 0, MaximumTokenCount, out var total)
            || input is null
            || output is null
            || total is null)
        {
            return false;
        }

        cached ??= 0;
        cacheWrite ??= 0;
        reasoning ??= 0;
        if (cached > input
            || reasoning > output
            || total < input
            || total < output)
        {
            return false;
        }

        usage = new TokenUsage(
            input.Value,
            cached.Value,
            cacheWrite.Value,
            output.Value,
            reasoning.Value,
            total.Value);
        return true;
    }

    private bool TryReadAttributes(
        JsonElement element,
        out IReadOnlyDictionary<string, OtelScalar> attributes,
        out bool hasErrorAttribute)
    {
        var result = new Dictionary<string, OtelScalar>(StringComparer.Ordinal);
        attributes = result;
        hasErrorAttribute = false;
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var count = 0;
        foreach (var item in element.EnumerateArray())
        {
            count++;
            if (count > _options.MaximumAttributesPerRecord
                || item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("key", out var keyElement)
                || keyElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var key = keyElement.GetString();
            if (string.Equals(key, "error.message", StringComparison.Ordinal))
            {
                hasErrorAttribute = true;
                continue;
            }

            if (key is null || !AllowedAttributeKeys.Contains(key))
            {
                continue;
            }

            if (result.ContainsKey(key)
                || !item.TryGetProperty("value", out var valueElement)
                || !TryReadScalar(valueElement, out var value))
            {
                return false;
            }

            result.Add(key, value);
        }

        return true;
    }

    private static bool TryReadScalar(JsonElement element, out OtelScalar value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var matches = 0;
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case "stringValue" when property.Value.ValueKind == JsonValueKind.String:
                    var text = property.Value.GetString();
                    if (text is null || text.Length > 1024)
                    {
                        return false;
                    }

                    value = OtelScalar.FromString(text);
                    matches++;
                    break;
                case "intValue":
                    if (!TryReadJsonInteger(property.Value, out var integer))
                    {
                        return false;
                    }

                    value = OtelScalar.FromInteger(integer);
                    matches++;
                    break;
                case "boolValue" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    value = OtelScalar.FromBoolean(property.Value.GetBoolean());
                    matches++;
                    break;
                case "doubleValue" when property.Value.ValueKind == JsonValueKind.Number:
                    if (!property.Value.TryGetDouble(out var number) || !double.IsFinite(number))
                    {
                        return false;
                    }

                    value = OtelScalar.FromDouble(number);
                    matches++;
                    break;
            }
        }

        return matches == 1;
    }

    private static bool TryReadTimestamp(
        JsonElement record,
        IReadOnlyDictionary<string, OtelScalar> attributes,
        out DateTimeOffset timestamp,
        out string identity)
    {
        timestamp = default;
        identity = string.Empty;
        if (attributes.TryGetValue("event.timestamp", out var attributeTimestamp))
        {
            if (!attributeTimestamp.TryGetString(out var timestampText)
                || !DateTimeOffset.TryParse(
                    timestampText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out timestamp)
                || !IsPlausibleTimestamp(timestamp))
            {
                return false;
            }

            identity = timestampText;
            return true;
        }

        if (!record.TryGetProperty("timeUnixNano", out var timeElement)
            || !TryReadJsonInteger(timeElement, out var unixNanoseconds)
            || unixNanoseconds < 0)
        {
            return false;
        }

        try
        {
            timestamp = DateTimeOffset.UnixEpoch.AddTicks(unixNanoseconds / 100);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        if (!IsPlausibleTimestamp(timestamp))
        {
            return false;
        }

        identity = unixNanoseconds.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static bool IsPlausibleTimestamp(DateTimeOffset timestamp)
    {
        return timestamp >= new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)
            && timestamp <= DateTimeOffset.UtcNow.AddDays(1);
    }

    private static string CreateEventKey(
        CodexOtelEvent item,
        JsonElement record,
        string timestampIdentity)
    {
        var builder = new StringBuilder(768);
        AppendIdentity(builder, timestampIdentity);
        AppendValidatedTraceIdentifier(builder, record, "traceId", 32);
        AppendValidatedTraceIdentifier(builder, record, "spanId", 16);
        AppendIdentity(builder, item.EventName);
        AppendIdentity(builder, item.ConversationId);
        AppendIdentity(builder, item.Model);
        AppendIdentity(builder, item.Slug);
        AppendIdentity(builder, item.AppVersion);
        AppendIdentity(builder, item.Originator);
        AppendIdentity(builder, item.TerminalType);
        AppendIdentity(builder, item.DurationMilliseconds);
        AppendIdentity(builder, item.Success);
        AppendIdentity(builder, item.HttpStatusCode);
        AppendIdentity(builder, item.Attempt);
        AppendIdentity(builder, item.EventKind);
        AppendIdentity(builder, item.ProviderName);
        AppendIdentity(builder, item.ReasoningEffort);
        AppendIdentity(builder, item.ContextWindow);
        AppendIdentity(builder, item.ApprovalPolicy);
        AppendIdentity(builder, item.SandboxPolicy);
        AppendIdentity(builder, item.PromptLength);
        AppendIdentity(builder, item.ToolName);
        AppendIdentity(builder, item.CallId);
        AppendIdentity(builder, item.Decision);
        AppendIdentity(builder, item.DecisionSource);
        AppendIdentity(builder, item.Usage?.InputTokens);
        AppendIdentity(builder, item.Usage?.CachedInputTokens);
        AppendIdentity(builder, item.Usage?.CacheWriteInputTokens);
        AppendIdentity(builder, item.Usage?.OutputTokens);
        AppendIdentity(builder, item.Usage?.ReasoningOutputTokens);
        AppendIdentity(builder, item.Usage?.ReportedTotalTokens);
        AppendIdentity(builder, item.TimeToFirstTokenMilliseconds);
        AppendIdentity(builder, item.ServiceTier);
        AppendIdentity(builder, item.ModelReasoningEffort);
        return EventKeyFactory.Create("codex-otlp-json", builder.ToString());
    }

    private static void AppendValidatedTraceIdentifier(
        StringBuilder builder,
        JsonElement record,
        string propertyName,
        int expectedLength)
    {
        if (record.TryGetProperty(propertyName, out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (value?.Length == expectedLength && value.All(Uri.IsHexDigit))
            {
                AppendIdentity(builder, value.ToLowerInvariant());
                return;
            }
        }

        AppendIdentity(builder, null);
    }

    private static void AppendIdentity(StringBuilder builder, object? value)
    {
        var text = value switch
        {
            null => string.Empty,
            bool boolean => boolean ? "true" : "false",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
        builder.Append(text.Length);
        builder.Append(':');
        builder.Append(text);
        builder.Append('|');
    }

    private static bool TryGetRequiredText(
        IReadOnlyDictionary<string, OtelScalar> values,
        string key,
        int maximumLength,
        out string result)
    {
        result = string.Empty;
        return TryGetText(values, key, maximumLength, out var optional)
            && !string.IsNullOrWhiteSpace(optional)
            && (result = optional) is not null;
    }

    private static bool TryGetRequiredIdentifier(
        IReadOnlyDictionary<string, OtelScalar> values,
        string key,
        int maximumLength,
        out string result)
    {
        result = string.Empty;
        return TryGetIdentifier(values, key, maximumLength, out var optional)
            && !string.IsNullOrWhiteSpace(optional)
            && (result = optional) is not null;
    }

    private static bool TryGetText(
        IReadOnlyDictionary<string, OtelScalar> values,
        string key,
        int maximumLength,
        out string? result)
    {
        result = null;
        if (!values.TryGetValue(key, out var scalar))
        {
            return true;
        }

        if (!scalar.TryGetString(out var text)
            || string.IsNullOrEmpty(text)
            || text.Length > maximumLength
            || text.Any(char.IsControl))
        {
            return false;
        }

        result = text;
        return true;
    }

    private static bool TryGetIdentifier(
        IReadOnlyDictionary<string, OtelScalar> values,
        string key,
        int maximumLength,
        out string? result)
    {
        if (!TryGetText(values, key, maximumLength, out result))
        {
            return false;
        }

        return result is null || result.All(IsIdentifierCharacter);
    }

    private static bool IsIdentifierCharacter(char character)
    {
        return char.IsAsciiLetterOrDigit(character)
            || character is '-' or '_' or '.' or ':' or '/';
    }

    private static bool TryGetLong(
        IReadOnlyDictionary<string, OtelScalar> values,
        string key,
        long minimum,
        long maximum,
        out long? result)
    {
        result = null;
        if (!values.TryGetValue(key, out var scalar))
        {
            return true;
        }

        if (!scalar.TryGetInteger(out var value) || value < minimum || value > maximum)
        {
            return false;
        }

        result = value;
        return true;
    }

    private static bool TryGetBoolean(
        IReadOnlyDictionary<string, OtelScalar> values,
        string key,
        out bool? result)
    {
        result = null;
        if (!values.TryGetValue(key, out var scalar))
        {
            return true;
        }

        if (!scalar.TryGetBoolean(out var value))
        {
            return false;
        }

        result = value;
        return true;
    }

    private static bool TryReadJsonInteger(JsonElement element, out long value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt64(out value);
        }

        return element.ValueKind == JsonValueKind.String
            && long.TryParse(
                element.GetString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out value);
    }

    private static CodexOtelNormalizeResult Rejected(string errorCode)
    {
        return new CodexOtelNormalizeResult(
            true,
            "rejected",
            errorCode,
            Array.Empty<CodexOtelEvent>(),
            0,
            0,
            0);
    }

    internal enum RecordState
    {
        Accepted,
        Ignored,
        Unknown,
        Malformed
    }

    internal sealed record RecordOutcome(RecordState State, CodexOtelEvent? Event)
    {
        public static RecordOutcome Malformed { get; } = new(RecordState.Malformed, null);
        public static RecordOutcome Ignored { get; } = new(RecordState.Ignored, null);
        public static RecordOutcome Unknown { get; } = new(RecordState.Unknown, null);

        public static RecordOutcome AcceptedWith(CodexOtelEvent item)
        {
            return new RecordOutcome(RecordState.Accepted, item);
        }
    }

    private enum OtelScalarKind
    {
        String,
        Integer,
        Boolean,
        Double
    }

    private readonly record struct OtelScalar(
        OtelScalarKind Kind,
        string? StringValue,
        long IntegerValue,
        bool BooleanValue,
        double DoubleValue)
    {
        public static OtelScalar FromString(string value) =>
            new(OtelScalarKind.String, value, 0, false, 0);

        public static OtelScalar FromInteger(long value) =>
            new(OtelScalarKind.Integer, null, value, false, 0);

        public static OtelScalar FromBoolean(bool value) =>
            new(OtelScalarKind.Boolean, null, 0, value, 0);

        public static OtelScalar FromDouble(double value) =>
            new(OtelScalarKind.Double, null, 0, false, value);

        public bool TryGetString(out string value)
        {
            value = StringValue ?? string.Empty;
            return Kind == OtelScalarKind.String;
        }

        public bool TryGetInteger(out long value)
        {
            value = 0;
            switch (Kind)
            {
                case OtelScalarKind.Integer:
                    value = IntegerValue;
                    return true;
                case OtelScalarKind.String:
                    return long.TryParse(
                        StringValue,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out value);
                case OtelScalarKind.Double
                    when DoubleValue >= long.MinValue
                         && DoubleValue <= long.MaxValue
                         && Math.Truncate(DoubleValue) == DoubleValue:
                    value = checked((long)DoubleValue);
                    return true;
                default:
                    return false;
            }
        }

        public bool TryGetBoolean(out bool value)
        {
            value = false;
            if (Kind == OtelScalarKind.Boolean)
            {
                value = BooleanValue;
                return true;
            }

            return Kind == OtelScalarKind.String
                && bool.TryParse(StringValue, out value);
        }
    }
}
