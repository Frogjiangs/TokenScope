using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TokenScope.Core.ClaudeCode;

/// <summary>One window of a Claude Agent SDK rate_limit_event (<c>unifiedWindows.*</c>).</summary>
public sealed record ClaudeRateLimitWindow(
    string Name,
    string? UtilizationRaw,
    string? ResetsAtRaw,
    string? Status,
    string? SurpassedThresholdRaw);

/// <summary>A rate_limit_event as T3 Code logged it (or as the seed CSV kept it).</summary>
public sealed record ClaudeRateLimitEvent(
    string? EventKey,
    string? Instance,
    string? SessionKey,
    DateTimeOffset ObservedAt,
    string ObservedAtRaw,
    string? Status,
    string? LimitType,
    string? ResetsAtRaw,
    string? UtilizationRaw,
    string? SurpassedThresholdRaw,
    string? OverageStatus,
    string? ExtraJson,
    IReadOnlyList<ClaudeRateLimitWindow> Windows);

/// <summary>One limit or window inside <c>cachedUsageUtilization</c>.</summary>
public sealed record ClaudeConfigWindow(
    string WindowKey,
    string? PreciseRaw,
    string? ReportedRaw,
    string? ResetsAtRaw,
    bool? IsActive,
    string? Severity,
    string? ScopeModel,
    int? LimitIndex = null,
    string? Group = null,
    string? Surface = null);

/// <summary>
/// The numeric part of one <c>.claude.json</c>: who it is signed in to (as
/// hashes and plan enums) and its cached usage utilization. Nothing else is
/// materialized; e-mail, names and credentials are skipped unread.
/// </summary>
public sealed record ClaudeConfigSnapshot(
    long? FetchedAtMs,
    string? CachedAccountHash,
    string? OauthAccountHash,
    string? OauthOrgHash,
    string? PlanType,
    string? RateLimitTier,
    IReadOnlyList<ClaudeConfigWindow> Windows,
    string? ExtraJson)
{
    /// <summary>Plan enums of <c>oauthAccount</c> (no names, addresses, ids or creation dates).</summary>
    public ClaudeAccountProfile? Profile { get; init; }

    public bool HasUsage => FetchedAtMs is > 0;

    /// <summary>Identical snapshots share this text; any change in a value, reset, state or account changes it.</summary>
    public string Fingerprint => JsonSerializer.Serialize(new
    {
        windows = Windows.OrderBy(w => w.WindowKey, StringComparer.Ordinal),
        ExtraJson
    });
}

/// <summary>
/// The plan metadata of a signed-in account: enum values and the time the
/// profile was fetched. Identity fields, names, addresses and subscription
/// dates are never read.
/// </summary>
public sealed record ClaudeAccountProfile(
    string? OrganizationType,
    string? OrganizationRateLimitTier,
    string? UserRateLimitTier,
    string? SeatTier,
    string? BillingType,
    bool? HasExtraUsageEnabled,
    string? ProfileFetchedAtRaw)
{
    public string FieldsJson => JsonSerializer.Serialize(new SortedDictionary<string, object?>(StringComparer.Ordinal)
    {
        ["organizationType"] = OrganizationType,
        ["organizationRateLimitTier"] = OrganizationRateLimitTier,
        ["userRateLimitTier"] = UserRateLimitTier,
        ["seatTier"] = SeatTier,
        ["billingType"] = BillingType,
        ["hasExtraUsageEnabled"] = HasExtraUsageEnabled
    });
}

/// <summary>One Desktop <c>plan-usage-history.json</c> sample.</summary>
public sealed record ClaudeDesktopUsageSample(
    long SampleMs,
    string? OrgHash,
    IReadOnlyList<(string Key, string Raw)> Values);

/// <summary>
/// Pure parsers for the Claude quota signal sources. They never throw on
/// malformed input: a line or file that does not have the expected shape
/// yields nothing.
/// </summary>
public static class ClaudeQuotaSignalParsers
{
    private static readonly byte[] EventMarker = "\"rate_limit_event\""u8.ToArray();
    private static readonly byte[] ResultMarker = "\"model_usage_since_last_result\""u8.ToArray();
    private static readonly Regex InstancePattern = new(
        "provider-instance:([A-Za-z0-9_.\\-]{1,64}):",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Cheap byte-level filter before any JSON is parsed.</summary>
    public static bool MayContainRateLimitEvent(ReadOnlySpan<byte> line) =>
        line.IndexOf(EventMarker) >= 0;

    internal static bool MayContainTurnResult(ReadOnlySpan<byte> line) => line.IndexOf(ResultMarker) >= 0;

    /// <summary>
    /// The result message of a provider log line. Its text, the answer to the user, is not read.
    /// </summary>
    internal static ClaudeTurnResult? ParseT3TurnResult(ReadOnlyMemory<byte> line)
    {
        var start = line.Span.IndexOf((byte)'{');
        if (start < 0) return null;
        try
        {
            using var document = JsonDocument.Parse(line[start..]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || String(root, "provider") is { } provider && provider != "claudeAgent"
                || !root.TryGetProperty("event", out var @event) || @event.ValueKind != JsonValueKind.Object
                || !@event.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || String(payload, "type") != "result"
                || String(payload, "uuid") is not { Length: > 0 and <= 64 } id
                || String(payload, "session_id") is not { Length: > 0 and <= 64 } session
                || !DateTimeOffset.TryParse(String(payload, "written_at"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
                || Dollars(payload, "total_cost_usd") is not { } total
                || !payload.TryGetProperty("model_usage_since_last_result", out var since) || since.ValueKind != JsonValueKind.Object)
                return null;

            var models = new Dictionary<string, ClaudeSideTokens>(StringComparer.Ordinal);
            var cost = 0d;
            foreach (var model in since.EnumerateObject())
            {
                if (Dollars(model.Value, "costUSD") is not { } usd) return null;
                cost += usd;
                var written = Count(model.Value, "cacheCreationInputTokens");
                var hour = Count(model.Value, "cacheCreationEphemeral1hInputTokens");
                var used = new ClaudeSideTokens(Count(model.Value, "inputTokens"), Count(model.Value, "outputTokens"), written - hour, hour,
                    Count(model.Value, "cacheReadInputTokens"), Count(model.Value, "webSearchRequests"), (decimal)usd);
                if (used.Negative) return null;
                var name = ClaudeModelPricing.NormalizeModel(model.Name);
                if (name.Length is > 0 and <= 128) models[name] = models.GetValueOrDefault(name) + used;
            }
            var instance = InstancePattern.Match(String(root, "providerSessionId") ?? string.Empty);
            return new(id, session, instance.Success ? ClaudeQuotaSignalKeys.SafeLabel(instance.Groups[1].Value) : null,
                at.AddMilliseconds(-Math.Clamp(Dollars(payload, "duration_ms") ?? 0, 0, TimeSpan.FromDays(30).TotalMilliseconds)), at,
                total - cost, total, models);
        }
        catch (JsonException)
        {
            return null;
        }

        static double? Dollars(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0
                ? number : null;
        static long Count(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? count : 0;
    }

    /// <summary>
    /// Parses one provider log line: <c>[time] TAG: {json}</c>. Only a decoded
    /// incoming payload whose own <c>type</c> is <c>rate_limit_event</c>
    /// counts; the same text inside a tool call or a message does not.
    /// </summary>
    public static ClaudeRateLimitEvent? ParseT3LogLine(string line) =>
        ParseT3LogLine(line, new ClaudeQuotaIdentities());

    internal static ClaudeRateLimitEvent? ParseT3LogLine(string line, ClaudeQuotaIdentities identities)
    {
        var start = line.IndexOf('{');
        if (start < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line.AsMemory(start));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("event", out var @event) || @event.ValueKind != JsonValueKind.Object
                || !@event.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || String(payload, "type") != "rate_limit_event"
                || !payload.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (String(root, "provider") is { } provider
                && !string.Equals(provider, "claudeAgent", StringComparison.Ordinal))
            {
                return null;
            }

            string? prefixTime = null;
            var close = line.IndexOf(']');
            if (line.Length > 0 && line[0] == '[' && close > 1 && close < start)
            {
                prefixTime = line[1..close];
            }

            var writtenRaw = String(payload, "written_at") ?? prefixTime;
            if (writtenRaw is null
                || !DateTimeOffset.TryParse(
                    writtenRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var observedAt))
            {
                return null;
            }

            var eventKey = identities.Event(String(payload, "uuid"));
            var instanceMatch = InstancePattern.Match(String(root, "providerSessionId") ?? string.Empty);
            var windows = new List<ClaudeRateLimitWindow>();
            if (info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object)
            {
                foreach (var window in unified.EnumerateObject())
                {
                    if (window.Value.ValueKind != JsonValueKind.Object
                        || window.Name is not ("five_hour" or "seven_day"))
                    {
                        continue;
                    }

                    windows.Add(new ClaudeRateLimitWindow(
                        window.Name,
                        Number(window.Value, "utilization"),
                        Reset(window.Value, "resetsAt"),
                        ClaudeQuotaSignalKeys.SafeLabel(String(window.Value, "status")),
                        null));
                }
            }

            return new ClaudeRateLimitEvent(
                eventKey,
                instanceMatch.Success ? ClaudeQuotaSignalKeys.SafeLabel(instanceMatch.Groups[1].Value) : null,
                identities.Session(String(payload, "session_id")),
                observedAt,
                writtenRaw,
                ClaudeQuotaSignalKeys.SafeLabel(String(info, "status")),
                ClaudeQuotaSignalKeys.SafeLabel(String(info, "rateLimitType")),
                Reset(info, "resetsAt"),
                Number(info, "utilization"),
                Number(info, "surpassedThreshold"),
                ClaudeQuotaSignalKeys.SafeLabel(String(info, "overageStatus")),
                RateLimitExtras(info),
                windows);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the seed export (header: at_utc, instance, session_id, status,
    /// type, top_util, resets_at, surpassed, overage_status, windows,
    /// util_five_hour, resets_five_hour, util_seven_day, resets_seven_day,
    /// other_windows, event_uuid, file). Sanitized copies use session_key and event_key.
    /// </summary>
    public static IReadOnlyList<(ClaudeRateLimitEvent Event, string? SourceFile)> ParseSeedCsv(string text) =>
        ParseSeedCsv(text, new ClaudeQuotaIdentities());

    internal static IReadOnlyList<(ClaudeRateLimitEvent Event, string? SourceFile)> ParseSeedCsv(string text, ClaudeQuotaIdentities identities)
    {
        var result = new List<(ClaudeRateLimitEvent, string?)>();
        using var reader = new StringReader(text);
        var header = reader.ReadLine();
        if (header is null)
        {
            return result;
        }

        var columns = SplitCsv(header.TrimStart('﻿'));
        int Index(string name) => columns.FindIndex(column => string.Equals(column, name, StringComparison.Ordinal));
        var at = Index("at_utc");
        var instance = Index("instance");
        var session = Index("session_id");
        var status = Index("status");
        var type = Index("type");
        var topUtil = Index("top_util");
        var resets = Index("resets_at");
        var surpassed = Index("surpassed");
        var overage = Index("overage_status");
        var windowsColumn = Index("windows");
        var uuid = Index("event_uuid");
        var eventKey = Index("event_key");
        var sessionKey = Index("session_key");
        if (at < 0 || windowsColumn < 0)
        {
            return result;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                continue;
            }

            var fields = SplitCsv(line);
            string? Field(int index) => index >= 0 && index < fields.Count && fields[index].Length > 0 ? fields[index] : null;
            string? ShortKey(int index) => Field(index) is { Length: 10 } value && value.All(char.IsAsciiHexDigit)
                ? value.ToLowerInvariant() : null;
            string? Numeric(int index) => decimal.TryParse(Field(index), NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? Field(index) : null;
            var atRaw = Field(at);
            if (atRaw is null
                || !DateTimeOffset.TryParse(
                    atRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var observedAt))
            {
                continue;
            }

            var windows = new List<ClaudeRateLimitWindow>();
            foreach (var name in (Field(windowsColumn) ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name is not ("five_hour" or "seven_day"))
                {
                    continue;
                }

                windows.Add(new ClaudeRateLimitWindow(
                    name,
                    Numeric(Index("util_" + name)),
                    Numeric(Index("resets_" + name)),
                    null,
                    null));
            }

            result.Add((
                new ClaudeRateLimitEvent(
                    ShortKey(eventKey) ?? identities.Event(Field(uuid)),
                    ClaudeQuotaSignalKeys.SafeLabel(Field(instance)),
                    ShortKey(sessionKey) ?? identities.Session(Field(session)),
                    observedAt,
                    atRaw,
                    ClaudeQuotaSignalKeys.SafeLabel(Field(status)),
                    ClaudeQuotaSignalKeys.SafeLabel(Field(type)),
                    Numeric(resets),
                    Numeric(topUtil),
                    Numeric(surpassed),
                    ClaudeQuotaSignalKeys.SafeLabel(Field(overage)),
                    null,
                    windows),
                null));
        }

        return result;
    }

    /// <summary>
    /// Walks a <c>.claude.json</c> and materializes only
    /// <c>oauthAccount.{accountUuid, organizationUuid}</c> (hashed at once),
    /// the plan enums <c>organizationType</c> and the rate-limit tiers, and
    /// the numbers inside <c>cachedUsageUtilization</c>. Returns null when the
    /// file is not a JSON object.
    /// </summary>
    public static ClaudeConfigSnapshot? ParseClaudeConfig(ReadOnlySpan<byte> json) =>
        ParseClaudeConfig(json, new ClaudeQuotaIdentities());

    internal static ClaudeConfigSnapshot? ParseClaudeConfig(ReadOnlySpan<byte> json, ClaudeQuotaIdentities identities)
    {
        if (json.StartsWith(Encoding.UTF8.Preamble))
        {
            json = json[Encoding.UTF8.Preamble.Length..];
        }

        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            string? oauthAccount = null;
            string? oauthOrg = null;
            string? planType = null;
            string? organizationTier = null;
            string? userTier = null;
            string? seatTier = null;
            string? billingType = null;
            bool? extraUsage = null;
            string? profileFetchedAt = null;
            var sawProfile = false;
            ClaudeConfigSnapshot? usage = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("oauthAccount"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        reader.Skip();
                        continue;
                    }

                    sawProfile = true;
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        if (reader.ValueTextEquals("accountUuid"u8))
                        {
                            reader.Read();
                            oauthAccount = reader.TokenType == JsonTokenType.String
                                ? identities.Account(reader.GetString())
                                : oauthAccount;
                        }
                        else if (reader.ValueTextEquals("organizationUuid"u8))
                        {
                            reader.Read();
                            oauthOrg = reader.TokenType == JsonTokenType.String
                                ? identities.Organization(reader.GetString())
                                : oauthOrg;
                        }
                        else if (reader.ValueTextEquals("organizationType"u8))
                        {
                            reader.Read();
                            planType = reader.TokenType == JsonTokenType.String
                                ? ClaudeQuotaSignalKeys.SafeLabel(reader.GetString()) ?? planType
                                : planType;
                        }
                        else if (reader.ValueTextEquals("organizationRateLimitTier"u8))
                        {
                            organizationTier = ReadEnum(ref reader) ?? organizationTier;
                        }
                        else if (reader.ValueTextEquals("userRateLimitTier"u8))
                        {
                            userTier = ReadEnum(ref reader) ?? userTier;
                        }
                        else if (reader.ValueTextEquals("seatTier"u8))
                        {
                            seatTier = ReadEnum(ref reader) ?? seatTier;
                        }
                        else if (reader.ValueTextEquals("billingType"u8))
                        {
                            billingType = ReadEnum(ref reader) ?? billingType;
                        }
                        else if (reader.ValueTextEquals("hasExtraUsageEnabled"u8))
                        {
                            reader.Read();
                            extraUsage = reader.TokenType is JsonTokenType.True or JsonTokenType.False
                                ? reader.GetBoolean()
                                : extraUsage;
                        }
                        else if (reader.ValueTextEquals("profileFetchedAt"u8))
                        {
                            reader.Read();
                            profileFetchedAt = reader.TokenType == JsonTokenType.Number
                                ? Encoding.UTF8.GetString(reader.ValueSpan)
                                : reader.TokenType == JsonTokenType.String
                                    ? ValidTime(reader.GetString())
                                    : profileFetchedAt;
                        }
                        else
                        {
                            reader.Read();
                            reader.Skip();
                        }
                    }

                    continue;
                }

                if (reader.ValueTextEquals("cachedUsageUtilization"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        reader.Skip();
                        continue;
                    }

                    using var cached = JsonDocument.ParseValue(ref reader);
                    usage = ReadCachedUsage(cached.RootElement, identities);
                    continue;
                }

                reader.Read();
                reader.Skip();
            }

            return (usage ?? new ClaudeConfigSnapshot(null, null, null, null, null, null, [], null)) with
            {
                OauthAccountHash = oauthAccount,
                OauthOrgHash = oauthOrg,
                PlanType = planType,
                // The organization tier names the plan; a user tier only fills
                // in when the organization gives none.
                RateLimitTier = organizationTier ?? userTier,
                Profile = sawProfile
                    ? new ClaudeAccountProfile(
                        planType, organizationTier, userTier, seatTier, billingType, extraUsage, profileFetchedAt)
                    : null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ClaudeConfigSnapshot ReadCachedUsage(JsonElement cached, ClaudeQuotaIdentities identities)
    {
        long? fetched = cached.TryGetProperty("fetchedAtMs", out var fetchedValue)
                        && fetchedValue.ValueKind == JsonValueKind.Number
                        && fetchedValue.TryGetInt64(out var ms) && ms is > 0 and <= 253402300799999
            ? ms
            : null;
        var cachedAccount = identities.Account(String(cached, "accountUuid"));
        var windows = new List<ClaudeConfigWindow>();
        var extras = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (cached.TryGetProperty("utilization", out var utilization) && utilization.ValueKind == JsonValueKind.Object)
        {
            var mirrors = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            var drift = new SortedSet<string>(StringComparer.Ordinal);
            var limitKinds = new HashSet<string>(StringComparer.Ordinal);
            if (utilization.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                var index = -1;
                foreach (var limit in limits.EnumerateArray())
                {
                    index++;
                    if (limit.ValueKind != JsonValueKind.Object
                        || ClaudeQuotaSignalKeys.SafeLabel(String(limit, "kind")) is not { } kind)
                    {
                        continue;
                    }

                    string? model = null;
                    if (limit.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.Object
                        && scope.TryGetProperty("model", out var scopeModel) && scopeModel.ValueKind == JsonValueKind.Object)
                    {
                        model = ClaudeQuotaSignalKeys.SafeLabel(String(scopeModel, "display_name"), 40);
                    }

                    var key = "limit:" + kind + (model is null ? string.Empty : ":" + model.ToLowerInvariant());
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    if (counts[key] > 1)
                    {
                        key += "#" + counts[key].ToString(CultureInfo.InvariantCulture);
                    }

                    limitKinds.Add(kind);
                    windows.Add(new ClaudeConfigWindow(
                        key,
                        Number(limit, "percent_precise"),
                        Number(limit, "percent"),
                        Reset(limit, "resets_at"),
                        limit.TryGetProperty("is_active", out var active) && active.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? active.GetBoolean()
                            : null,
                        ClaudeQuotaSignalKeys.SafeLabel(String(limit, "severity")),
                        model, index, ClaudeQuotaSignalKeys.SafeLabel(String(limit, "group")),
                        ClaudeQuotaSignalKeys.SafeLabel(String(scope, "surface"))));
                }
            }

            foreach (var window in utilization.EnumerateObject())
            {
                var name = window.Name;
                if (name is not ("five_hour" or "seven_day" or "seven_day_opus" or "seven_day_sonnet"
                    or "seven_day_oauth_apps" or "seven_day_cowork"))
                {
                    if (name is not ("limits" or "extra_usage" or "seven_day_breakdown" or "weekly_scoped_shares")
                        && name.Length <= 48 && name.All(c => c is >= 'a' and <= 'z' or '_'))
                        drift.Add(name);
                    continue;
                }

                if (window.Value.ValueKind != JsonValueKind.Object) continue;
                // The limits list already carries the session and shared weekly
                // windows with their state; the map repeats them.
                if ((name == "five_hour" && limitKinds.Contains("session"))
                    || (name == "seven_day" && limitKinds.Contains("weekly_all")))
                {
                    mirrors[name] = new
                    {
                        utilization = NumberValue(window.Value, "utilization"),
                        utilization_precise = NumberValue(window.Value, "utilization_precise"),
                        resets_at = Reset(window.Value, "resets_at")
                    };
                    continue;
                }

                windows.Add(new ClaudeConfigWindow(
                    name,
                    Number(window.Value, "utilization_precise"),
                    Number(window.Value, "utilization"),
                    Reset(window.Value, "resets_at"),
                    null,
                    null,
                    null));
            }

            if (utilization.TryGetProperty("seven_day_breakdown", out var breakdown)
                && breakdown.ValueKind == JsonValueKind.Object
                && breakdown.TryGetProperty("rows", out var rows)
                && rows.ValueKind == JsonValueKind.Array)
            {
                var items = new List<Dictionary<string, object?>>();
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind == JsonValueKind.Object
                        && ClaudeQuotaSignalKeys.SafeLabel(String(row, "key")) is { } key)
                    {
                        items.Add(new Dictionary<string, object?>
                        {
                            ["key"] = key,
                            ["percent"] = NumberValue(row, "percent"),
                            ["percent_of_limit"] = NumberValue(row, "percent_of_limit")
                        });
                    }
                }

                extras["seven_day_breakdown"] = new Dictionary<string, object?>
                {
                    ["as_of"] = SafeTime(String(breakdown, "as_of")),
                    ["window_started_at"] = SafeTime(String(breakdown, "window_started_at")),
                    ["rows"] = items
                };
            }

            if (utilization.TryGetProperty("weekly_scoped_shares", out var shares) && shares.ValueKind == JsonValueKind.Array)
            {
                var items = new List<Dictionary<string, object?>>();
                foreach (var share in shares.EnumerateArray())
                {
                    if (share.ValueKind == JsonValueKind.Object)
                    {
                        items.Add(new Dictionary<string, object?>
                        {
                            ["limit_index"] = NumberValue(share, "limit_index"),
                            ["used_percent_of_weekly"] = NumberValue(share, "used_percent_of_weekly"),
                            ["allowance_percent_of_weekly"] = NumberValue(share, "allowance_percent_of_weekly")
                        });
                    }
                }

                extras["weekly_scoped_shares"] = items;
            }

            if (utilization.TryGetProperty("extra_usage", out var extra) && extra.ValueKind == JsonValueKind.Object)
            {
                extras["extra_usage"] = new Dictionary<string, object?>
                {
                    ["is_enabled"] = Bool(extra, "is_enabled"),
                    ["utilization"] = NumberValue(extra, "utilization")
                };
            }

            if (mirrors.Count > 0) extras["map_values"] = mirrors;
            if (drift.Count > 0) extras["schema_drift_keys"] = drift;
        }

        return new ClaudeConfigSnapshot(
            fetched,
            cachedAccount,
            null,
            null,
            null,
            null,
            windows,
            extras.Count == 0 ? null : JsonSerializer.Serialize(extras));
    }

    /// <summary>Reads every Desktop sample; org ids are hashed, values kept as written.</summary>
    public static IReadOnlyList<ClaudeDesktopUsageSample> ParseDesktopHistory(ReadOnlySpan<byte> json) =>
        ParseDesktopHistory(json, new ClaudeQuotaIdentities());

    internal static IReadOnlyList<ClaudeDesktopUsageSample> ParseDesktopHistory(ReadOnlySpan<byte> json, ClaudeQuotaIdentities identities)
    {
        var result = new List<ClaudeDesktopUsageSample>();
        if (json.StartsWith(Encoding.UTF8.Preamble))
        {
            json = json[Encoding.UTF8.Preamble.Length..];
        }

        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("samples", out var samples)
                || samples.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var sample in samples.EnumerateArray())
            {
                if (sample.ValueKind != JsonValueKind.Object
                    || !sample.TryGetProperty("t", out var time) || time.ValueKind != JsonValueKind.Number
                    || !time.TryGetInt64(out var ms) || ms is <= 0 or > 253402300799999)
                {
                    continue;
                }

                var values = new List<(string, string)>();
                if (sample.TryGetProperty("u", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    foreach (var value in usage.EnumerateObject())
                    {
                        if (value.Value.ValueKind == JsonValueKind.Number
                            && value.Name is "fh" or "sd" or "cw")
                        {
                            values.Add((value.Name, value.Value.GetRawText()));
                        }
                    }
                }

                result.Add(new ClaudeDesktopUsageSample(ms, identities.Organization(String(sample, "org")), values));
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }

    private static string? ReadEnum(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return null;
        }

        return ClaudeQuotaSignalKeys.SafeLabel(reader.GetString());
    }

    private static string? RateLimitExtras(JsonElement info) =>
        Bool(info, "isUsingOverage") is { } active ? JsonSerializer.Serialize(new { isUsingOverage = active }) : null;

    private static string? ValidTime(string? value) =>
        ClaudeQuotaSignalKeys.ParseResets(value) is not null ? value : null;

    private static string? Reset(JsonElement element, string property) =>
        ValidTime(Number(element, property) ?? String(element, property));

    private static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The number exactly as written in the JSON text, or null.</summary>
    private static string? Number(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
            ? value.GetRawText()
            : null;

    private static decimal? NumberValue(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDecimal(out var number)
            ? number
            : null;

    private static bool? Bool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static string? SafeTime(string? value) =>
        value is not null && ClaudeQuotaSignalKeys.ParseResets(value) is { } parsed
            ? ClaudeQuotaSignalKeys.Format(parsed)
            : null;

    /// <summary>RFC 4180 field splitter (quotes and doubled quotes).</summary>
    internal static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var builder = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var c = line[index];
            if (quoted)
            {
                if (c == '"')
                {
                    if (index + 1 < line.Length && line[index + 1] == '"')
                    {
                        builder.Append('"');
                        index++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    builder.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                fields.Add(builder.ToString());
                builder.Clear();
            }
            else if (c != '\r')
            {
                builder.Append(c);
            }
        }

        fields.Add(builder.ToString());
        return fields;
    }
}
