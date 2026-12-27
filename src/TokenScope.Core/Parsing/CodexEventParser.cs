using System.Globalization;
using System.Text.Json;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Parsing;

public sealed class CodexEventParser
{
    private const string CanonicalAccountRateLimitId = "codex";

    private static readonly string[] RelevantMarkers =
    [
        "\"session_meta\"",
        "\"turn_context\"",
        "\"token_count\"",
        "\"task_started\"",
        "\"task_complete\"",
        "\"task_completed\"",
        "\"sub_agent_activity\"",
        "\"context_compacted\"",
        "\"function_call\"",
        "\"custom_tool_call\"",
        "\"tool_search_call\"",
        "\"message\"",
        "\"user_message\""
    ];

    public bool MightContainRelevantEvent(string line)
    {
        foreach (var marker in RelevantMarkers)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public ParsedTelemetryEvent? Parse(string sourcePath, string line, bool includeContent)
    {
        if (!MightContainRelevantEvent(line))
        {
            return null;
        }

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var topType = GetString(root, "type");
        if (topType is null || !root.TryGetProperty("payload", out var payload))
        {
            return null;
        }

        var timestamp = ParseTimestamp(root, topType);
        var eventKey = EventKeyFactory.Create(sourcePath, line);

        return topType switch
        {
            "session_meta" => ParseSessionMeta(sourcePath, eventKey, timestamp, payload),
            "turn_context" => ParseTurnContext(sourcePath, eventKey, timestamp, payload),
            "event_msg" => ParseEventMessage(sourcePath, eventKey, timestamp, payload, includeContent),
            "response_item" => ParseResponseItem(sourcePath, eventKey, timestamp, payload, includeContent),
            _ => null
        };
    }

    /// <summary>
    /// Reads one top-level <c>token_usage_record</c> line: one API response,
    /// identified by a globally unique <c>response_id</c>, with its own usage
    /// and (in newer rollouts) the model that served it. This is independent
    /// of <see cref="Parse"/> so the cumulative token_count path is unchanged.
    /// A malformed record is rejected with a reason; nothing is defaulted
    /// except the optional usage components that token_count also defaults.
    /// </summary>
    public static bool TryParseTokenUsageRecord(
        string line,
        out CodexTokenUsageRecord? record,
        out string? rejectReason)
    {
        record = null;
        rejectReason = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !string.Equals(GetString(root, "type"), "token_usage_record", StringComparison.Ordinal))
            {
                rejectReason = "not_token_usage_record";
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                rejectReason = "payload_missing";
                return false;
            }

            var timestamp = ParseTimestamp(root, "token_usage_record");
            var responseId = GetString(payload, "response_id")?.Trim();
            if (string.IsNullOrEmpty(responseId))
            {
                rejectReason = "response_id_missing";
                return false;
            }

            if (!payload.TryGetProperty("usage", out var usageElement)
                || usageElement.ValueKind != JsonValueKind.Object)
            {
                rejectReason = "usage_missing";
                return false;
            }

            var (usage, _) = ParseTokenUsage(usageElement, "payload.usage");
            long? ordinal = root.TryGetProperty("ordinal", out var ordinalElement)
                            && ordinalElement.ValueKind == JsonValueKind.Number
                            && ordinalElement.TryGetInt64(out var ordinalValue)
                ? ordinalValue
                : null;
            var model = GetString(payload, "model")?.Trim();
            record = new CodexTokenUsageRecord(
                timestamp,
                ordinal,
                responseId,
                NormalizeIdentifier(GetString(payload, "thread_id")),
                NormalizeIdentifier(GetString(payload, "session_id")),
                NormalizeIdentifier(GetString(payload, "turn_id")),
                NormalizeIdentifier(GetString(payload, "root_turn_id")),
                string.IsNullOrEmpty(model) ? null : model.ToLowerInvariant(),
                usage);
            return true;
        }
        catch (CodexSchemaDriftException exception)
        {
            rejectReason = "schema:" + exception.FieldPath;
            return false;
        }
        catch (JsonException)
        {
            rejectReason = "invalid_json";
            return false;
        }

        static string? NormalizeIdentifier(string? value)
        {
            var trimmed = value?.Trim();
            return string.IsNullOrEmpty(trimmed) ? null : trimmed.ToLowerInvariant();
        }
    }

    private static ParsedTelemetryEvent ParseSessionMeta(
        string sourcePath,
        string eventKey,
        DateTimeOffset timestamp,
        JsonElement payload)
    {
        var sessionId = GetString(payload, "id") ?? GetString(payload, "session_id");
        var forkedFrom = GetString(payload, "forked_from_id");
        var parentThread = GetString(payload, "parent_thread_id");
        var legacySessionId = GetString(payload, "session_id");
        var threadSource = GetString(payload, "thread_source");
        JsonElement threadSpawn = default;
        var hasNestedSubagent =
            payload.TryGetProperty("source", out var source)
            && source.ValueKind == JsonValueKind.Object
            && source.TryGetProperty("subagent", out var subagent)
            && subagent.ValueKind == JsonValueKind.Object
            && subagent.TryGetProperty("thread_spawn", out threadSpawn)
            && threadSpawn.ValueKind == JsonValueKind.Object;
        var nestedParentThread = hasNestedSubagent
            ? GetString(threadSpawn, "parent_thread_id")
            : null;
        var ancestryCandidates = new[] { forkedFrom, parentThread, nestedParentThread }
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .ToList();
        if (ancestryCandidates.Count == 0
            && !string.IsNullOrWhiteSpace(legacySessionId)
            && !string.Equals(legacySessionId, sessionId, StringComparison.OrdinalIgnoreCase))
        {
            ancestryCandidates.Add(legacySessionId);
        }

        var distinctParents = ancestryCandidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var isSubagent = string.Equals(
                             threadSource,
                             "subagent",
                             StringComparison.OrdinalIgnoreCase)
                         || string.Equals(
                             threadSource,
                             "sub_agent",
                             StringComparison.OrdinalIgnoreCase)
                         || hasNestedSubagent;
        var ancestryAmbiguous =
            distinctParents.Length > 1
            || (distinctParents.Length == 1
                && string.Equals(
                    distinctParents[0],
                    sessionId,
                    StringComparison.OrdinalIgnoreCase))
            || (isSubagent && distinctParents.Length == 0);
        var rawAgentDepth = GetInt64(payload, "agent_depth")
                            ?? (hasNestedSubagent ? GetInt64(threadSpawn, "depth") : null);
        int? agentDepth = rawAgentDepth is >= 0 and <= int.MaxValue
            ? checked((int)rawAgentDepth.Value)
            : null;
        var warnings = ancestryAmbiguous
            ? new[]
            {
                new SchemaCompatibilityWarning(
                    "session_meta",
                    "payload.forked_from_id",
                    "Fork ancestry fields disagreed or referenced the current session; history attribution was not inferred.")
                {
                    DegradesCompatibility = false
                }
            }
            : Array.Empty<SchemaCompatibilityWarning>();
        return new ParsedTelemetryEvent
        {
            EventKey = eventKey,
            SourcePath = sourcePath,
            Timestamp = timestamp,
            Kind = "session_meta",
            SessionId = sessionId,
            ForkedFromSessionId = ancestryAmbiguous || distinctParents.Length == 0
                ? null
                : distinctParents[0],
            ForkAncestryAmbiguous = ancestryAmbiguous,
            SessionKind = isSubagent
                ? "subagent"
                : ancestryAmbiguous
                    ? "fork_ambiguous"
                    : distinctParents.Length == 1
                        ? "fork"
                        : "root",
            ThreadSource = threadSource ?? (isSubagent ? "subagent" : null),
            AgentNickname = GetString(payload, "agent_nickname")
                            ?? (hasNestedSubagent
                                ? GetString(threadSpawn, "agent_nickname")
                                : null),
            AgentRole = GetString(payload, "agent_role")
                        ?? (hasNestedSubagent
                            ? GetString(threadSpawn, "agent_role")
                            : null),
            AgentPath = GetString(payload, "agent_path")
                        ?? (hasNestedSubagent
                            ? GetString(threadSpawn, "agent_path")
                            : null),
            AgentDepth = agentDepth,
            ProjectPath = GetString(payload, "cwd"),
            CliVersion = GetString(payload, "cli_version"),
            CompatibilityWarnings = warnings
        };
    }

    private static ParsedTelemetryEvent ParseTurnContext(
        string sourcePath,
        string eventKey,
        DateTimeOffset timestamp,
        JsonElement payload)
    {
        return new ParsedTelemetryEvent
        {
            EventKey = eventKey,
            SourcePath = sourcePath,
            Timestamp = timestamp,
            Kind = "turn_context",
            ProjectPath = GetString(payload, "cwd"),
            Model = GetString(payload, "model"),
            TurnId = GetString(payload, "turn_id")
        };
    }

    private static ParsedTelemetryEvent? ParseEventMessage(
        string sourcePath,
        string eventKey,
        DateTimeOffset timestamp,
        JsonElement payload,
        bool includeContent)
    {
        var payloadType = GetString(payload, "type");
        return payloadType switch
        {
            "token_count" => ParseTokenCount(sourcePath, eventKey, timestamp, payload),
            "task_started" => new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = "task_started",
                TurnId = GetString(payload, "turn_id"),
                ContextWindow = GetInt64(payload, "model_context_window")
            },
            "task_complete" or "task_completed" => new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = payloadType,
                TurnId = GetString(payload, "turn_id"),
                DurationMilliseconds = GetInt64(payload, "duration_ms")
            },
            "context_compacted" => new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = "context_compacted"
            },
            "sub_agent_activity" => new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = "sub_agent_activity",
                SubAgentKind = GetString(payload, "kind"),
                SubAgentPath = GetString(payload, "agent_path"),
                SubAgentThreadId = GetString(payload, "agent_thread_id")
            },
            "user_message" when includeContent => new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = "message",
                Role = "user",
                Content = GetString(payload, "message")
            },
            _ => null
        };
    }

    private static ParsedTelemetryEvent ParseTokenCount(
        string sourcePath,
        string eventKey,
        DateTimeOffset timestamp,
        JsonElement payload)
    {
        TokenUsage? last = null;
        TokenUsage? total = null;
        var lastFieldPresence = TokenUsageFieldPresence.None;
        var totalFieldPresence = TokenUsageFieldPresence.None;
        long? contextWindow = null;
        var warnings = new List<SchemaCompatibilityWarning>();

        if (!payload.TryGetProperty("info", out var info))
        {
            throw SchemaDrift("payload.info", "required object or explicit null is missing");
        }

        if (info.ValueKind == JsonValueKind.Object)
        {
            try
            {
                if (info.TryGetProperty("last_token_usage", out var lastElement)
                    && lastElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (lastElement.ValueKind != JsonValueKind.Object)
                    {
                        throw SchemaDrift(
                            "payload.info.last_token_usage",
                            "expected an object or null");
                    }

                    (last, lastFieldPresence) = ParseTokenUsage(
                        lastElement,
                        "payload.info.last_token_usage");
                }
            }
            catch (CodexSchemaDriftException exception)
            {
                warnings.Add(ToWarning(exception));
            }

            if (!info.TryGetProperty("total_token_usage", out var totalElement)
                || totalElement.ValueKind != JsonValueKind.Object)
            {
                throw SchemaDrift(
                    "payload.info.total_token_usage",
                    "required object is missing or has a different type");
            }

            (total, totalFieldPresence) = ParseTokenUsage(
                totalElement,
                "payload.info.total_token_usage");
            try
            {
                contextWindow = GetOptionalNonNegativeInt64(
                    info,
                    "model_context_window",
                    "payload.info.model_context_window");
            }
            catch (CodexSchemaDriftException exception)
            {
                warnings.Add(ToWarning(exception));
            }
        }
        else if (info.ValueKind != JsonValueKind.Null)
        {
            throw SchemaDrift(
                "payload.info",
                "expected an object or explicit null");
        }

        QuotaWindow? primaryQuota = null;
        QuotaWindow? secondaryQuota = null;
        if (payload.TryGetProperty("rate_limits", out var rateLimits)
            && rateLimits.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (rateLimits.ValueKind != JsonValueKind.Object)
            {
                warnings.Add(
                    ToWarning(
                        SchemaDrift(
                            "payload.rate_limits",
                            "expected an object or null")));
            }
            else
            {
                var planType = GetString(rateLimits, "plan_type");
                if (IsCanonicalAccountRateLimit(rateLimits))
                {
                    primaryQuota = ParseQuotaWindow(
                        rateLimits,
                        "primary",
                        planType,
                        timestamp,
                        warnings);
                    secondaryQuota = ParseQuotaWindow(
                        rateLimits,
                        "secondary",
                        planType,
                        timestamp,
                        warnings);
                }
            }
        }

        return new ParsedTelemetryEvent
        {
            EventKey = eventKey,
            SourcePath = sourcePath,
            Timestamp = timestamp,
            Kind = "token_count",
            LastTokenUsage = last,
            TotalTokenUsage = total,
            LastTokenUsageFieldPresence = lastFieldPresence,
            TotalTokenUsageFieldPresence = totalFieldPresence,
            ContextWindow = contextWindow,
            PrimaryQuota = primaryQuota,
            SecondaryQuota = secondaryQuota,
            HasSupplementalRateLimit = rateLimits.ValueKind == JsonValueKind.Object &&
                primaryQuota is null && secondaryQuota is null,
            CompatibilityWarnings = warnings
        };
    }

    private static bool IsCanonicalAccountRateLimit(JsonElement rateLimits)
    {
        if (!rateLimits.TryGetProperty("limit_id", out var limitId)
            || limitId.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            // Older Codex JSONL events predate limit identity. Preserve their
            // established account-quota interpretation.
            return true;
        }

        return limitId.ValueKind == JsonValueKind.String
               && string.Equals(
                   limitId.GetString()?.Trim(),
                   CanonicalAccountRateLimitId,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static QuotaWindow? ParseQuotaWindow(
        JsonElement rateLimits,
        string windowName,
        string? planType,
        DateTimeOffset fetchedAt,
        ICollection<SchemaCompatibilityWarning> warnings)
    {
        if (!rateLimits.TryGetProperty(windowName, out var window)
            || window.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var fieldPrefix = $"payload.rate_limits.{windowName}";
        try
        {
            if (window.ValueKind != JsonValueKind.Object)
            {
                throw SchemaDrift(fieldPrefix, "expected an object or null");
            }

            var usedPercent = GetRequiredPercentage(
                window,
                "used_percent",
                fieldPrefix + ".used_percent");
            int? windowMinutes = null;
            DateTimeOffset? resetsAt = null;
            try
            {
                windowMinutes = GetOptionalNonNegativeInt32(
                    window,
                    "window_minutes",
                    fieldPrefix + ".window_minutes");
            }
            catch (CodexSchemaDriftException exception)
            {
                warnings.Add(ToWarning(exception));
            }

            try
            {
                resetsAt = ParseOptionalUnixTimestamp(
                    window,
                    "resets_at",
                    fieldPrefix + ".resets_at");
            }
            catch (CodexSchemaDriftException exception)
            {
                warnings.Add(ToWarning(exception));
            }

            return new QuotaWindow(
                windowName,
                usedPercent,
                windowMinutes,
                resetsAt,
                planType,
                ProvenanceGrade.OfficialLive)
            {
                Source = QuotaSources.CodexLocalJsonl,
                FetchedAt = fetchedAt
            };
        }
        catch (CodexSchemaDriftException exception)
        {
            warnings.Add(ToWarning(exception));
            return null;
        }
    }

    private static SchemaCompatibilityWarning ToWarning(CodexSchemaDriftException exception)
    {
        return new SchemaCompatibilityWarning(
            exception.EventType,
            exception.FieldPath,
            exception.Reason);
    }

    private static ParsedTelemetryEvent? ParseResponseItem(
        string sourcePath,
        string eventKey,
        DateTimeOffset timestamp,
        JsonElement payload,
        bool includeContent)
    {
        var payloadType = GetString(payload, "type");
        if (payloadType is "function_call" or "custom_tool_call")
        {
            return new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = "tool_call",
                ToolName = GetString(payload, "name") ?? "unknown",
                ToolNamespace = GetString(payload, "namespace"),
                ToolCallId = GetString(payload, "call_id"),
                ProjectPath = ExtractAbsoluteToolProjectPath(payload)
            };
        }

        if (payloadType == "tool_search_call")
        {
            return new ParsedTelemetryEvent
            {
                EventKey = eventKey,
                SourcePath = sourcePath,
                Timestamp = timestamp,
                Kind = "tool_call",
                ToolName = "tool_search",
                ToolCallId = GetString(payload, "call_id")
            };
        }

        if (payloadType != "message" || !includeContent)
        {
            return null;
        }

        var role = GetString(payload, "role");
        if (!string.Equals(role, "assistant", StringComparison.Ordinal))
        {
            return null;
        }

        var text = ExtractMessageText(payload);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return new ParsedTelemetryEvent
        {
            EventKey = eventKey,
            SourcePath = sourcePath,
            Timestamp = timestamp,
            Kind = "message",
            Role = role,
            Content = text
        };
    }

    private static string? ExtractMessageText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            var type = GetString(item, "type");
            if (type is not ("input_text" or "output_text"))
            {
                continue;
            }

            var text = GetString(item, "text");
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add(text);
            }
        }

        return parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private static string? ExtractAbsoluteToolProjectPath(JsonElement payload)
    {
        if (!payload.TryGetProperty("arguments", out var arguments))
        {
            return null;
        }

        if (arguments.ValueKind == JsonValueKind.Object)
        {
            return ExtractAbsoluteToolProjectPathFromObject(arguments);
        }

        if (arguments.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var serializedArguments = arguments.GetString();
        if (string.IsNullOrWhiteSpace(serializedArguments))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(serializedArguments);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? ExtractAbsoluteToolProjectPathFromObject(document.RootElement)
                : null;
        }
        catch (JsonException)
        {
            // Tool arguments are otherwise intentionally opaque. A malformed or
            // non-JSON payload is ignored without retaining or reporting its text.
            return null;
        }
    }

    private static string? ExtractAbsoluteToolProjectPathFromObject(JsonElement arguments)
    {
        return NormalizeAbsoluteToolProjectPath(GetString(arguments, "workdir"))
               ?? NormalizeAbsoluteToolProjectPath(GetString(arguments, "cwd"));
    }

    private static string? NormalizeAbsoluteToolProjectPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        try
        {
            var trimmed = candidate.Trim();
            return Path.IsPathFullyQualified(trimmed) ? trimmed : null;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            return null;
        }
    }

    private static (TokenUsage Usage, TokenUsageFieldPresence Presence) ParseTokenUsage(
        JsonElement element,
        string fieldPath)
    {
        var presence = TokenUsageFieldPresence.None;
        var input = GetRequiredNonNegativeInt64(
            element,
            "input_tokens",
            fieldPath + ".input_tokens");
        presence |= TokenUsageFieldPresence.InputTokens;
        var cached = GetOptionalNonNegativeInt64(
            element,
            "cached_input_tokens",
            fieldPath + ".cached_input_tokens");
        if (cached.HasValue)
        {
            presence |= TokenUsageFieldPresence.CachedInputTokens;
        }

        var cacheWrite = GetOptionalNonNegativeInt64(
            element,
            "cache_write_input_tokens",
            fieldPath + ".cache_write_input_tokens");
        if (cacheWrite.HasValue)
        {
            presence |= TokenUsageFieldPresence.CacheWriteInputTokens;
        }

        var output = GetRequiredNonNegativeInt64(
            element,
            "output_tokens",
            fieldPath + ".output_tokens");
        presence |= TokenUsageFieldPresence.OutputTokens;
        var reasoning = GetOptionalNonNegativeInt64(
            element,
            "reasoning_output_tokens",
            fieldPath + ".reasoning_output_tokens");
        if (reasoning.HasValue)
        {
            presence |= TokenUsageFieldPresence.ReasoningOutputTokens;
        }

        var total = GetRequiredNonNegativeInt64(
            element,
            "total_tokens",
            fieldPath + ".total_tokens");
        presence |= TokenUsageFieldPresence.TotalTokens;
        return (
            new TokenUsage(
                input,
                cached ?? 0,
                cacheWrite ?? 0,
                output,
                reasoning ?? 0,
                total),
            presence);
    }

    private static DateTimeOffset ParseTimestamp(JsonElement root, string eventType)
    {
        var raw = GetString(root, "timestamp");
        if (!DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new CodexSchemaDriftException(
                eventType,
                "timestamp",
                "required ISO-8601 timestamp is missing or invalid");
        }

        return parsed;
    }

    private static DateTimeOffset? ParseOptionalUnixTimestamp(
        JsonElement element,
        string name,
        string fieldPath)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var seconds = GetInt64(element, name);
        if (seconds is null)
        {
            throw SchemaDrift(fieldPath, "expected a Unix timestamp");
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw SchemaDrift(fieldPath, "Unix timestamp is outside the supported range");
        }
    }

    private static long GetRequiredNonNegativeInt64(
        JsonElement element,
        string name,
        string fieldPath)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Number
            || !property.TryGetInt64(out var value))
        {
            throw SchemaDrift(fieldPath, "required integer is missing or has a different type");
        }

        if (value < 0)
        {
            throw SchemaDrift(fieldPath, "token values cannot be negative");
        }

        return value;
    }

    private static long? GetOptionalNonNegativeInt64(
        JsonElement element,
        string name,
        string fieldPath)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var value = GetInt64(element, name);
        if (value is null)
        {
            throw SchemaDrift(fieldPath, "expected an integer or null");
        }

        if (value < 0)
        {
            throw SchemaDrift(fieldPath, "value cannot be negative");
        }

        return value;
    }

    private static int? GetOptionalNonNegativeInt32(
        JsonElement element,
        string name,
        string fieldPath)
    {
        var value = GetOptionalNonNegativeInt64(element, name, fieldPath);
        if (value is null)
        {
            return null;
        }

        if (value > int.MaxValue)
        {
            throw SchemaDrift(fieldPath, "value is outside the supported integer range");
        }

        return (int)value.Value;
    }

    private static double GetRequiredPercentage(
        JsonElement element,
        string name,
        string fieldPath)
    {
        var value = GetDouble(element, name);
        if (value is null || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
        {
            throw SchemaDrift(fieldPath, "required number is missing or has a different type");
        }

        if (value < 0 || value > 100)
        {
            throw SchemaDrift(fieldPath, "percentage must be between 0 and 100");
        }

        return value.Value;
    }

    private static CodexSchemaDriftException SchemaDrift(string fieldPath, string reason)
    {
        return new CodexSchemaDriftException("token_count", fieldPath, reason);
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }

    private static long? GetInt64(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var value))
        {
            return value;
        }

        return property.ValueKind == JsonValueKind.String
            && long.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value
                : null;
    }

    private static double? GetDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value))
        {
            return value;
        }

        return property.ValueKind == JsonValueKind.String
            && double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                ? value
                : null;
    }
}
