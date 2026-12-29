using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TokenScope.Core.ClaudeCode;

public enum ClaudeTranscriptKind
{
    Usage,
    Prompt,
    Title,
    AgentName,
    CostState,
    LimitHit,
    SessionOwner,
    InvalidUsage
}

/// <summary>
/// One fact taken from a Claude Code transcript line. Only metadata and
/// counters are kept: prompt and response text never leaves the parser,
/// except the short error string of a usage-limit notice.
/// </summary>
public sealed record ClaudeTranscriptRecord(
    ClaudeTranscriptKind Kind,
    string SessionId,
    DateTimeOffset? Timestamp)
{
    public string? MessageKey { get; init; }
    public string? RequestId { get; init; }
    public string? Model { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheWrite5mTokens { get; init; }
    public long CacheWrite1hTokens { get; init; }
    // Compatibility counters keep unsplit writes in the old 5m column.
    internal string? WriteSplitKind { get; init; }
    public long CacheReadTokens { get; init; }
    public long WebSearchRequests { get; init; }
    public bool IsSidechain { get; init; }
    public string? AgentId { get; init; }
    public string? Cwd { get; init; }
    public string? GitBranch { get; init; }
    public string? Entrypoint { get; init; }
    public string? Version { get; init; }
    public string? Speed { get; init; }
    public string? ServiceTier { get; init; }
    public string? Text { get; init; }
    public decimal? ReportedCostUsd { get; init; }
    public string? ReportedModelUsageJson { get; init; }
    // Only the counter can borrow a timestamp. It cannot open an owner segment.
    internal DateTimeOffset? CostStateFallbackAt { get; init; }
    public string? LimitKind { get; init; }
    public DateTimeOffset? LimitResetsAt { get; init; }

    /// <summary>The rate-limit type exactly as recorded, kept beside the unified <see cref="LimitKind"/>.</summary>
    public string? LimitType { get; init; }

    /// <summary>
    /// Truncated SHA-256 of the account a <c>session-owner</c> record names
    /// (<see cref="ClaudeCodeTranscriptParser.OwnerHashLength"/> hex digits);
    /// the account UUID itself never leaves the parser.
    /// </summary>
    public string? OwnerAccount { get; init; }
    public string? OwnerOrganization { get; init; }
    public string? OwnerVia { get; init; }

    /// <summary>
    /// The uuid of this transcript line. T3 Code names a Claude turn by the
    /// uuid of one assistant line, so it links T3 turns to message ids.
    /// </summary>
    public string? RecordUuid { get; init; }

    /// <summary>Searches and pages this line asks for. Claude Code answers each with a call of its own.</summary>
    internal IReadOnlyList<(string Id, string Name)> SideTools { get; init; } = [];
}

public static partial class ClaudeCodeTranscriptParser
{
    private const int TitleMaximumLength = 200;
    private const int LimitMessageMaximumLength = 240;

    /// <summary>
    /// Hex digits kept of SHA-256(account or organization UUID, "D" format):
    /// enough to tell accounts apart, not enough to recover anything.
    /// </summary>
    public const int OwnerHashLength = 16;

    /// <summary>
    /// Cheap pre-filter: transcripts also hold request blobs, tool output and
    /// file snapshots that can be megabytes long and carry no usage facts.
    /// </summary>
    public static bool IsCandidate(string line)
    {
        // Bookkeeping records lead with their type; conversation records put
        // it after the (possibly large) message body.
        var head = line.AsSpan(0, Math.Min(line.Length, 256));
        if (head.StartsWith("{\"type\":\"", StringComparison.Ordinal))
        {
            return head.StartsWith("{\"type\":\"custom-title\"", StringComparison.Ordinal)
                   || head.StartsWith("{\"type\":\"session-owner\"", StringComparison.Ordinal)
                   || head.StartsWith("{\"type\":\"agent-name\"", StringComparison.Ordinal)
                   || head.StartsWith("{\"type\":\"summary\"", StringComparison.Ordinal)
                   || head.StartsWith("{\"type\":\"cost-state\"", StringComparison.Ordinal)
                   || head.StartsWith("{\"type\":\"assistant\"", StringComparison.Ordinal)
                   || head.StartsWith("{\"type\":\"user\"", StringComparison.Ordinal);
        }

        // Field order and optional JSON whitespace are not accounting facts.
        // Avoid deserializing unrelated, potentially very large transcript rows.
        // Parse still validates the root type; a nested type is never authoritative.
        var rest = line.AsSpan();
        int index;
        while ((index = rest.IndexOf("\"type\"", StringComparison.Ordinal)) >= 0)
        {
            rest = rest[(index + 6)..].TrimStart();
            if (rest.IsEmpty || rest[0] != ':') continue;
            rest = rest[1..].TrimStart();
            if (rest.IsEmpty || rest[0] != '"') continue;
            rest = rest[1..];
            var end = rest.IndexOf('"');
            if (end < 0) break;
            if (rest[..end] is "assistant" or "session-owner" or "summary" or "custom-title" or "agent-name" or "cost-state"
                || (line.Length < 64 * 1024 && rest[..end] is "user"))
                return true;
            rest = rest[(end+1)..];
        }
        return false;
    }

    public static ClaudeTranscriptRecord? Parse(string line, string fallbackSessionId)
    {
        if (!IsCandidate(line))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var type = GetString(root, "type");
            var sessionId = GetString(root, "sessionId") ?? fallbackSessionId;
            var timestamp = GetTimestamp(root, "timestamp");
            return type switch
            {
                "assistant" => ParseAssistant(root, sessionId, timestamp),
                "user" => ParseUser(root, sessionId, timestamp),
                "custom-title" => Truncate(GetString(root, "customTitle"), TitleMaximumLength) is { Length: > 0 } title
                    ? new ClaudeTranscriptRecord(ClaudeTranscriptKind.Title, sessionId, timestamp) { Text = title }
                    : null,
                "summary" => Truncate(GetString(root, "summary"), TitleMaximumLength) is { Length: > 0 } summary
                    ? new ClaudeTranscriptRecord(ClaudeTranscriptKind.Title, sessionId, timestamp) { Text = summary }
                    : null,
                "agent-name" => Truncate(GetString(root, "agentName"), TitleMaximumLength) is { Length: > 0 } name
                    ? new ClaudeTranscriptRecord(ClaudeTranscriptKind.AgentName, sessionId, timestamp) { Text = name }
                    : null,
                "cost-state" => ParseCostState(root, sessionId, timestamp),
                "session-owner" => ParseSessionOwner(root, sessionId),
                _ => null
            };
        }
    }

    private static ClaudeTranscriptRecord? ParseAssistant(
        JsonElement root,
        string sessionId,
        DateTimeOffset? timestamp)
    {
        if (!root.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var model = GetString(message, "model");
        var isError = root.TryGetProperty("isApiErrorMessage", out var errorFlag)
                      && errorFlag.ValueKind == JsonValueKind.True;
        if (isError || string.Equals(model, "<synthetic>", StringComparison.Ordinal))
        {
            return ParseLimitNotice(root, message, sessionId, timestamp);
        }

        if (!message.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var hasTotal = usage.TryGetProperty("cache_creation_input_tokens", out var rawTotal)
            && rawTotal.ValueKind != JsonValueKind.Null;
        var hasBreakdown = usage.TryGetProperty("cache_creation", out var breakdown)
            && breakdown.ValueKind != JsonValueKind.Null;
        static bool Count(JsonElement field, out long value)
        {
            value = 0;
            return field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out value) && value >= 0;
        }

        var validTotal = Count(rawTotal, out var total);
        long cache5m = 0, cache1h = 0;
        var split = breakdown.ValueKind == JsonValueKind.Object
            && breakdown.TryGetProperty("ephemeral_5m_input_tokens", out var five) && Count(five, out cache5m)
            && breakdown.TryGetProperty("ephemeral_1h_input_tokens", out var hour) && Count(hour, out cache1h)
            && cache5m <= long.MaxValue - cache1h
            && (!hasTotal || validTotal && total == cache5m + cache1h);
        if (!split)
        {
            if (!validTotal && (hasTotal || hasBreakdown))
                return timestamp is null ? null : new ClaudeTranscriptRecord(ClaudeTranscriptKind.InvalidUsage, sessionId, timestamp)
                {
                    MessageKey = GetString(message, "id") ?? GetString(root, "requestId") ?? GetString(root, "uuid")
                };
            cache5m = total;
            cache1h = 0;
        }

        long webSearches = 0;
        if (usage.TryGetProperty("server_tool_use", out var serverTools)
            && serverTools.ValueKind == JsonValueKind.Object)
        {
            webSearches = GetLong(serverTools, "web_search_requests");
        }

        var messageId = GetString(message, "id");
        var requestId = GetString(root, "requestId");
        var key = messageId ?? requestId ?? GetString(root, "uuid");
        if (key is null || timestamp is null)
        {
            return null;
        }

        return new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, sessionId, timestamp)
        {
            MessageKey = key,
            RequestId = requestId,
            Model = string.IsNullOrWhiteSpace(model) ? "unknown" : model.Trim(),
            InputTokens = GetLong(usage, "input_tokens"),
            OutputTokens = GetLong(usage, "output_tokens"),
            WriteSplitKind = split ? "split" : hasBreakdown ? "conflict" : "total_only",
            CacheWrite5mTokens = cache5m,
            CacheWrite1hTokens = cache1h,
            CacheReadTokens = GetLong(usage, "cache_read_input_tokens"),
            WebSearchRequests = webSearches,
            IsSidechain = root.TryGetProperty("isSidechain", out var sidechain)
                          && sidechain.ValueKind == JsonValueKind.True,
            AgentId = GetString(root, "agentId"),
            Cwd = GetString(root, "cwd"),
            GitBranch = GetString(root, "gitBranch"),
            Entrypoint = GetString(root, "entrypoint"),
            Version = GetString(root, "version"),
            Speed = GetString(usage, "speed"),
            ServiceTier = GetString(usage, "service_tier"),
            RecordUuid = messageId is not null ? GetString(root, "uuid") : null,
            SideTools = SideTools(message)
        };
    }

    private static IReadOnlyList<(string Id, string Name)> SideTools(JsonElement message)
    {
        List<(string, string)>? tools = null;
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var block in content.EnumerateArray())
                if (block.ValueKind == JsonValueKind.Object && GetString(block, "type") == "tool_use"
                    && GetString(block, "name") is ("WebSearch" or "WebFetch") and { } name
                    && GetString(block, "id") is { Length: > 0 and <= 128 } id)
                    (tools ??= []).Add((id, name));
        return tools ?? (IReadOnlyList<(string, string)>)[];
    }

    private static ClaudeTranscriptRecord? ParseUser(
        JsonElement root,
        string sessionId,
        DateTimeOffset? timestamp)
    {
        // Tool results, meta records and the summary a compaction writes are
        // turns of the loop, not prompts.
        if (root.TryGetProperty("toolUseResult", out _)
            || (root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True)
            || (root.TryGetProperty("isSidechain", out var sidechain) && sidechain.ValueKind == JsonValueKind.True)
            || (root.TryGetProperty("isCompactSummary", out var summary) && summary.ValueKind == JsonValueKind.True)
            || !root.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content))
        {
            return null;
        }

        string? leadingText = null;
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var blockType = GetString(block, "type");
                if (string.Equals(blockType, "tool_result", StringComparison.Ordinal))
                {
                    return null;
                }

                if (leadingText is null && string.Equals(blockType, "text", StringComparison.Ordinal))
                {
                    leadingText = GetString(block, "text");
                }
            }
        }
        else if (content.ValueKind == JsonValueKind.String)
        {
            leadingText = content.GetString();
        }

        // Claude Code records an interrupted reply as a user line.
        if (leadingText?.TrimStart().StartsWith("[Request interrupted", StringComparison.Ordinal) == true)
        {
            return null;
        }

        return new ClaudeTranscriptRecord(ClaudeTranscriptKind.Prompt, sessionId, timestamp)
        {
            MessageKey = GetString(root, "uuid"),
            Cwd = GetString(root, "cwd"),
            GitBranch = GetString(root, "gitBranch"),
            Entrypoint = GetString(root, "entrypoint"),
            Version = GetString(root, "version")
        };
    }

    /// <summary>
    /// Claude Code writes a <c>session-owner</c> record each time a process
    /// starts (or signs in) on a session: the account and organization that
    /// run it. It carries no timestamp; it holds for the records after it in
    /// the same file until the next one.
    /// </summary>
    private static ClaudeTranscriptRecord? ParseSessionOwner(JsonElement root, string sessionId)
    {
        var account = OwnerHash(GetString(root, "accountUuid"));
        if (account is null)
        {
            return null;
        }

        return new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, sessionId, null)
        {
            OwnerAccount = account,
            OwnerOrganization = OwnerHash(GetString(root, "organizationUuid")),
            OwnerVia = Truncate(GetString(root, "via"), 32)
        };
    }

    /// <summary>
    /// First <see cref="OwnerHashLength"/> hex digits of SHA-256 over the
    /// lower-case "D" form of the UUID; the same digits begin the account key
    /// Claude Desktop evidence uses, so both name one account alike.
    /// </summary>
    public static string? OwnerHash(string? uuid)
    {
        if (!Guid.TryParse(uuid, out var parsed) || parsed == Guid.Empty)
        {
            return null;
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(parsed.ToString("D"))))
            .ToLowerInvariant()[..OwnerHashLength];
    }

    // A tool result or other filtered line can still date the following counter.
    internal static DateTimeOffset? LastTimestamp(IReadOnlyList<string> lines, int start, int end)
    {
        for (var i = end - 1; i >= start; i--)
        {
            if (!lines[i].Contains("\"timestamp\"", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(lines[i]);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && GetTimestamp(document.RootElement, "timestamp") is { } at) return at;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static ClaudeTranscriptRecord? ParseCostState(
        JsonElement root,
        string sessionId,
        DateTimeOffset? timestamp)
    {
        decimal? cost = root.TryGetProperty("totalCostUSD", out var total)
                        && total.ValueKind == JsonValueKind.Number
                        && total.TryGetDecimal(out var value)
            ? value
            : null;
        var modelUsage = root.TryGetProperty("modelUsage", out var usage)
                         && usage.ValueKind == JsonValueKind.Object
            ? usage.GetRawText()
            : null;
        return cost is null && modelUsage is null
            ? null
            : new ClaudeTranscriptRecord(ClaudeTranscriptKind.CostState, sessionId, timestamp)
            {
                ReportedCostUsd = cost,
                ReportedModelUsageJson = modelUsage
            };
    }

    private static ClaudeTranscriptRecord? ParseLimitNotice(
        JsonElement root,
        JsonElement message,
        string sessionId,
        DateTimeOffset? timestamp)
    {
        var text = ReadText(message);
        var (limitType, limitResetsAt) = ReadQuotaLimits(root);
        if (timestamp is null
            || (limitType is null && (text is null || !LooksLikeUsageLimit(text))))
        {
            return null;
        }

        return new ClaudeTranscriptRecord(ClaudeTranscriptKind.LimitHit, sessionId, timestamp)
        {
            MessageKey = GetString(message, "id"),
            Text = Truncate(text, LimitMessageMaximumLength),
            LimitKind = limitType is null ? KindFromText(text!) : KindFromLimitType(limitType),
            LimitResetsAt = limitResetsAt ?? ResetFromText(text, timestamp.Value),
            LimitType = limitType is null ? null : limitType.Length <= 64 ? limitType : limitType[..64]
        };
    }

    /// <summary>
    /// A rejected request also stores the rate-limit state Claude Code got
    /// back: the window type and its exact reset time (epoch seconds).
    /// </summary>
    private static (string? Type, DateTimeOffset? ResetsAt) ReadQuotaLimits(JsonElement root)
    {
        var found = (root.TryGetProperty("quotaLimits", out var limits)
                     && limits.ValueKind == JsonValueKind.Object)
                    || (root.TryGetProperty("apiErrorParams", out var parameters)
                        && parameters.ValueKind == JsonValueKind.Object
                        && parameters.TryGetProperty("rate_limit_info", out limits)
                        && limits.ValueKind == JsonValueKind.Object);
        if (!found)
        {
            return (null, null);
        }

        var type = GetString(limits, "rateLimitType")?.Trim().ToLowerInvariant();
        DateTimeOffset? resetsAt = null;
        if (limits.TryGetProperty("resetsAt", out var reset)
            && reset.ValueKind == JsonValueKind.Number
            && reset.TryGetInt64(out var epoch)
            && epoch > 1_000_000_000)
        {
            resetsAt = epoch < 100_000_000_000
                ? DateTimeOffset.FromUnixTimeSeconds(epoch)
                : DateTimeOffset.FromUnixTimeMilliseconds(epoch);
        }

        return (string.IsNullOrEmpty(type) ? null : type, resetsAt);
    }

    private static string KindFromLimitType(string type) => type switch
    {
        "five_hour" => "five_hour",
        "seven_day" => "weekly",
        // The weekly limit of a plan that also has paid overage; the
        // original type is kept in LimitType.
        "seven_day_overage_included" => "weekly",
        "seven_day_opus" => "opus_weekly",
        "seven_day_sonnet" => "sonnet_weekly",
        _ => type.Length <= 32 ? type : type[..32]
    };

    /// <summary>
    /// Kinds stored before a limit type was unified are read as the unified
    /// kind (rows themselves are never rewritten).
    /// </summary>
    public static string NormalizeLimitKind(string kind) => kind switch
    {
        "seven_day_overage_included" => "weekly",
        _ => kind
    };

    /// <summary>The original type a stored kind still spells out, for rows stored without one.</summary>
    public static string? RawLimitTypeOfStoredKind(string kind) => kind switch
    {
        "seven_day_overage_included" => kind,
        _ => null
    };

    private static string KindFromText(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower.Contains("week", StringComparison.Ordinal))
        {
            return lower.Contains("opus", StringComparison.Ordinal) ? "opus_weekly"
                : lower.Contains("sonnet", StringComparison.Ordinal) ? "sonnet_weekly"
                : "weekly";
        }

        return lower.Contains("5-hour", StringComparison.Ordinal)
               || lower.Contains("5 hour", StringComparison.Ordinal)
               || lower.Contains("session", StringComparison.Ordinal)
               || lower.Contains("usage limit reached", StringComparison.Ordinal)
            ? "five_hour"
            : "unknown";
    }

    /// <summary>
    /// Reads the reset a notice prints, such as "resets 7:10pm (Asia/Shanghai)"
    /// or "resets Oct 30, 9am (Asia/Shanghai)", as the first such moment after
    /// the notice. Older notices end in "|epoch-seconds" instead.
    /// </summary>
    public static DateTimeOffset? ResetFromText(string? text, DateTimeOffset noticeAt)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var epoch = ResetEpochPattern().Match(text);
        if (epoch.Success
            && long.TryParse(epoch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        var clock = ResetClockPattern().Match(text);
        if (!clock.Success)
        {
            return null;
        }

        var hour = int.Parse(clock.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var minute = clock.Groups["minute"].Success
            ? int.Parse(clock.Groups["minute"].Value, CultureInfo.InvariantCulture)
            : 0;
        if (hour is < 1 or > 12 || minute > 59)
        {
            return null;
        }

        hour = (hour % 12)
               + (string.Equals(clock.Groups["ampm"].Value, "pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
        var zone = ResolveZone(clock.Groups["zone"].Success ? clock.Groups["zone"].Value : null);
        var local = TimeZoneInfo.ConvertTime(noticeAt, zone).DateTime;
        DateTime candidate;
        if (clock.Groups["month"].Success)
        {
            if (!DateTime.TryParseExact(
                    clock.Groups["month"].Value[..3],
                    "MMM",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var month))
            {
                return null;
            }

            var day = int.Parse(clock.Groups["day"].Value, CultureInfo.InvariantCulture);
            var year = local.Year;
            if (day < 1 || day > DateTime.DaysInMonth(year, month.Month))
            {
                return null;
            }

            candidate = new DateTime(year, month.Month, day, hour, minute, 0);
            if (candidate < local.AddDays(-1))
            {
                candidate = candidate.AddYears(1);
            }
        }
        else
        {
            candidate = local.Date.AddHours(hour).AddMinutes(minute);
            if (candidate <= local)
            {
                candidate = candidate.AddDays(1);
            }
        }

        return new DateTimeOffset(candidate, zone.GetUtcOffset(candidate)).ToUniversalTime();
    }

    private static TimeZoneInfo ResolveZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
            }
            catch (Exception exception) when (exception is TimeZoneNotFoundException
                                                  or InvalidTimeZoneException)
            {
                // Fall back to this machine's zone, which Claude Code prints by default.
            }
        }

        return TimeZoneInfo.Local;
    }

    public static bool LooksLikeUsageLimit(string text)
    {
        var lower = text.ToLowerInvariant();
        return lower.Contains("usage limit", StringComparison.Ordinal)
               || lower.Contains("limit reached", StringComparison.Ordinal)
               || (lower.Contains("limit", StringComparison.Ordinal)
                   && (lower.Contains("resets", StringComparison.Ordinal)
                       || lower.Contains("hit your", StringComparison.Ordinal)));
    }

    private static string? ReadText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && GetString(block, "text") is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long GetLong(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.Number
               && value.TryGetInt64(out var number)
               && number > 0
            ? number
            : 0;
    }

    private static DateTimeOffset? GetTimestamp(JsonElement element, string name)
    {
        return GetString(element, name) is { } text
               && DateTimeOffset.TryParse(
                   text,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out var value)
            ? value
            : null;
    }

    private static string? Truncate(string? value, int length)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= length ? trimmed : trimmed[..length];
    }

    [GeneratedRegex(@"\|(\d{9,11})\b")]
    private static partial Regex ResetEpochPattern();

    [GeneratedRegex(
        @"\bresets\s+(?:at\s+)?(?:(?<month>[A-Za-z]{3,9})\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?,?\s+(?:at\s+)?)?(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s*(?<ampm>am|pm)\b(?:\s*\((?<zone>[^)]{1,64})\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetClockPattern();
}
