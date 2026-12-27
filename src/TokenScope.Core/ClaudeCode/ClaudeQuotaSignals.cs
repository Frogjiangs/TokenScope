using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TokenScope.Core.ClaudeCode;

/// <summary>Where a Claude quota observation was read from (column <c>source</c>).</summary>
public static class ClaudeQuotaSources
{
    /// <summary>T3 Code provider log line carrying a Claude Agent SDK <c>rate_limit_event</c>.</summary>
    public const string T3ProviderLog = "t3_provider_log";

    /// <summary>The same events exported before the logs rotated (one-time seed CSV).</summary>
    public const string T3SeedCsv = "t3_seed_csv";

    /// <summary><c>cachedUsageUtilization</c> in a Claude Code config directory's <c>.claude.json</c>.</summary>
    public const string ClaudeConfigCache = "claude_config_cache";

    /// <summary>Claude Desktop <c>plan-usage-history.json</c> sample.</summary>
    public const string DesktopPlanHistory = "desktop_plan_history";

    /// <summary>A transcript rejection notice already stored in <c>cc_limit_events</c>.</summary>
    public const string TranscriptLimitEvent = "transcript_limit_event";

    /// <summary>Separate attempted calls in WS-C. Never added to the usage or quota reading tables.</summary>
    public const string SideCall = "side_call";

    /// <summary>Plan metadata of a config directory's <c>oauthAccount</c> (enums and times only).</summary>
    public const string ClaudeConfigProfile = "claude_config_profile";
}

/// <summary>
/// Normalized limit families (column <c>limit_scope</c>). The raw label is kept
/// in <c>window_key</c>; families are never merged: the shared weekly limit,
/// a model-scoped weekly limit and the overage-included weekly limit stay apart.
/// </summary>
public static class ClaudeQuotaScopes
{
    public const string FiveHour = "five_hour";
    public const string WeeklyAll = "weekly_all";
    public const string WeeklyScoped = "weekly_scoped";
    public const string WeeklyOauthApps = "weekly_oauth_apps";
    public const string WeeklyOpus = "weekly_opus";
    public const string WeeklySonnet = "weekly_sonnet";
    public const string WeeklyCowork = "weekly_cowork";
    public const string ChatWindow = "desktop_cw";
    public const string Other = "other";

    /// <summary>Maps a raw window or limit label to its family; unknown labels stay <see cref="Other"/>.</summary>
    public static string Normalize(string? rawKey)
    {
        var key = (rawKey ?? string.Empty).Trim().ToLowerInvariant();
        if (key.StartsWith("limit:", StringComparison.Ordinal))
        {
            key = key["limit:".Length..];
            var colon = key.IndexOf(':');
            if (colon >= 0)
            {
                key = key[..colon];
            }
        }

        return key switch
        {
            "five_hour" or "session" or "fh" => FiveHour,
            "seven_day" or "weekly_all" or "sd" or "weekly" => WeeklyAll,
            "weekly_scoped" => WeeklyScoped,
            "seven_day_oauth_apps" => WeeklyOauthApps,
            "seven_day_opus" or "opus_weekly" => WeeklyOpus,
            "seven_day_sonnet" or "sonnet_weekly" => WeeklySonnet,
            "seven_day_cowork" => WeeklyCowork,
            // This type alone says weekly. A model-specific rejection needs
            // independent text evidence from the transcript.
            "seven_day_overage_included" => WeeklyAll,
            "cw" => ChatWindow,
            _ => Other
        };
    }
}

/// <summary>How a stored number must be read (column <c>value_scale</c>).</summary>
public static class ClaudeQuotaValueScales
{
    /// <summary>A 0–1 ratio as written by the source (T3 / Agent SDK <c>utilization</c>).</summary>
    public const string Ratio = "0_1";

    /// <summary>A 0–100 percentage as written by the source (<c>.claude.json</c>, Desktop).</summary>
    public const string Percent = "0_100";

    /// <summary>No number: the request was refused at this limit (at least 100 %).</summary>
    public const string CensoredAtLimit = "censored";

    /// <summary>No number: the source confirmed the window and its reset but gave no utilization.</summary>
    public const string Absent = "absent";
}

/// <summary>Quantization is specific to the source field, independent of grid spacing.</summary>
public static class ClaudeQuotaRounding
{
    public const string Precise = "precise";
    public const string Ceil = "ceil";
    public const string Unknown = "unknown";
}

/// <summary>How <c>account_hash</c> was obtained (column <c>account_basis</c>).</summary>
public static class ClaudeQuotaAccountBases
{
    public const string InstanceLink = "instance_at_event_time";
    public const string OwnerSegment = "session_owner_segment";

    /// <summary><c>oauthAccount</c> of the config directory the snapshot was read from.</summary>
    public const string ConfigOauthAccount = "config_oauth_account";

    /// <summary>The account <c>cachedUsageUtilization.accountUuid</c> itself names.</summary>
    public const string ConfigCachedUsageAccount = "config_cached_usage_account";

    /// <summary>Desktop sample's organization equals the organization of exactly one signed-in config account.</summary>
    public const string DesktopOrgMatchesConfig = "desktop_org_matches_config";

    /// <summary>The same Claude session logged a rejected rate_limit_event within two minutes.</summary>
    public const string SameSessionRateLimitEvent = "same_session_rate_limit_event";

    /// <summary>An existing desktop evidence interval of the same session covers the notice time.</summary>
    public const string DesktopEvidenceInterval = "desktop_evidence_interval";

    /// <summary>No evidence; the observation stays unassigned.</summary>
    public const string None = "none";
}

/// <summary>One source record as stored in <c>cc_quota_observations</c>.</summary>
public sealed record ClaudeQuotaObservation(
    string ObservationKey,
    string Source,
    string? SourceRecordId,
    string? SourceDetail,
    DateTimeOffset ObservedAt,
    string ObservedAtRaw,
    DateTimeOffset IngestedAt,
    string? Instance,
    string? SessionKey,
    string? AccountHash,
    string? OrgHash,
    string AccountBasis,
    string? AccountCheck,
    string? PlanType,
    string? RateLimitTier,
    string? EventStatus,
    string? EventLimitType,
    DateTimeOffset? EventResetsAt,
    string? EventUtilizationRaw,
    string? SurpassedThresholdRaw,
    string? OverageStatus,
    string? ExtraJson,
    DateTimeOffset? PreviousFetchAt);

/// <summary>One window or limit inside an observation, as stored in <c>cc_quota_readings</c>.</summary>
public sealed record ClaudeQuotaReading(
    string ReadingKey,
    string ObservationKey,
    string Source,
    DateTimeOffset ObservedAt,
    string? AccountHash,
    string WindowKey,
    string LimitScope,
    string? ScopeModel,
    double? UsedPercent,
    string? ValueRaw,
    string ValueScale,
    double? ValuePrecision,
    string? Rounding,
    double? ResolutionPoints,
    double? ReportedPercent,
    DateTimeOffset? ResetsAt,
    string? ResetsAtRaw,
    string? WindowStatus,
    bool? IsActive,
    string? ExtraJson);

public sealed record ClaudeQuotaRecord(
    ClaudeQuotaObservation Observation,
    IReadOnlyList<ClaudeQuotaReading> Readings);

/// <summary>Identity and number helpers shared by every Claude quota source.</summary>
public static class ClaudeQuotaSignalKeys
{
    public const int HashLength = 10;

    /// <summary>Canonical account / organization UUIDs are immediately reduced to hashes.</summary>
    public static string? Hash(string? uuid) =>
        Guid.TryParse(uuid, out var value) && value != Guid.Empty ? ShortHash(value.ToString("D")) : null;

    internal static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static string? ShortHash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Digest(value.Trim().ToLowerInvariant())[..HashLength];

    public static string? NormalizeAccountHash(string? value)
    {
        var text = value?.Trim().ToLowerInvariant();
        return text is { Length: HashLength or 16 or 64 } && text.All(char.IsAsciiHexDigit)
            ? text[..HashLength] : null;
    }

    // The export omits window status and isUsingOverage. Use the common,
    // canonical projection, never an event/session identifier or a path.
    public static string RateLimitEventKey(ClaudeRateLimitEvent item)
    {
        static string Number(string? raw) =>
            decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value.ToString("G29", CultureInfo.InvariantCulture) : "";
        var windows = item.Windows.OrderBy(w => w.Name, StringComparer.Ordinal)
            .Select(w => $"{w.Name}:{Number(w.UtilizationRaw)}:{w.ResetsAtRaw}");
        return Key("tsc.claude.s1.v1", item.Instance ?? "", item.ObservedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            item.Status ?? "", item.LimitType ?? "", Number(item.UtilizationRaw), item.ResetsAtRaw ?? "",
            Number(item.SurpassedThresholdRaw), item.OverageStatus ?? "", string.Join(';', windows));
    }

    public static string ConfigSnapshotKey(ClaudeConfigSnapshot snapshot, long fetchedAtMs) =>
        Key("tsc.claude.s2.v1", snapshot.CachedAccountHash ?? "-", fetchedAtMs.ToString(CultureInfo.InvariantCulture),
            snapshot.Fingerprint);

    public static string DesktopSampleKey(ClaudeDesktopUsageSample sample) =>
        Key("tsc.claude.s3.v1", sample.OrgHash ?? "-", sample.SampleMs.ToString(CultureInfo.InvariantCulture),
            string.Join(';', sample.Values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}:{v.Raw}")));

    public static string LimitEventKey(DateTimeOffset at, string kind, string? model) =>
        Key("tsc.claude.s4.v1", at.UtcTicks.ToString(CultureInfo.InvariantCulture), kind, model ?? "");

    public static string ProfileKey(string? accountHash, string? profileFetchedAt, string fieldsJson) =>
        Key("tsc.claude.s6.v1", accountHash ?? "-", profileFetchedAt ?? "-", fieldsJson);

    public static string ReadingKey(string observationKey, string windowKey) => Key("reading", observationKey, windowKey);

    private static string Key(params string[] parts)
    {
        return Digest(string.Join('\0', parts));
    }

    /// <summary>
    /// Converts a number exactly as the source wrote it into percentage points:
    /// a ratio is multiplied by 100 in decimal arithmetic, so "0.29" is 29, not
    /// 28.999999999999996.
    /// </summary>
    public static double? ToPercent(string? raw, string scale)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        return scale switch
        {
            ClaudeQuotaValueScales.Ratio => (double)(value * 100m),
            ClaudeQuotaValueScales.Percent => (double)value,
            _ => null
        };
    }

    public static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>Reads an epoch (seconds or milliseconds) or an ISO-8601 time.</summary>
    public static DateTimeOffset? ParseResets(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
        {
            return epoch switch
            {
                > 1_000_000_000 and < 100_000_000_000 => DateTimeOffset.FromUnixTimeSeconds(epoch),
                >= 100_000_000_000 and < 100_000_000_000_000 => DateTimeOffset.FromUnixTimeMilliseconds(epoch),
                _ => null
            };
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static readonly System.Text.RegularExpressions.Regex IdentityInLabel =
        new("[A-Fa-f0-9]{8}-?[A-Fa-f0-9]{4}-?[A-Fa-f0-9]{4}-?[A-Fa-f0-9]{4}-?[A-Fa-f0-9]{12}");

    /// <summary>A short label or enum value that is safe to store, or null.</summary>
    public static string? SafeLabel(string? value, int maximumLength = 64)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength || value.Contains('@')
            || IdentityInLabel.IsMatch(value))
        {
            return null;
        }

        return value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ' ')
            ? value
            : null;
    }
}
