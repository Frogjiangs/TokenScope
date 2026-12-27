using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeQuotaNotice(string? EventHash, string? SessionKey, DateTimeOffset ObservedAt,
    string Kind, DateTimeOffset? ResetsAt, string? ScopeModel, string? RawType = null);

/// <summary>
/// Turns parsed source records into stored observations and readings. Every
/// reading keeps the number exactly as written, its scale (0–1 or 0–100), its
/// precision in that scale and how the source rounded it.
/// </summary>
public static class ClaudeQuotaSignalRecords
{
    private static readonly Regex LimitNameInNotice = new(
        "hit your ([A-Za-z0-9][A-Za-z0-9 .\\-]{0,30}?) limit",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericLimitNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "session", "usage", "weekly", "5-hour", "five-hour", "5 hour", "daily", "monthly", "rate", "opus weekly", "sonnet weekly"
    };

    public static ClaudeQuotaRecord FromRateLimitEvent(
        ClaudeRateLimitEvent @event,
        string source,
        string? sourceDetail,
        DateTimeOffset ingestedAt)
    {
        var key = ClaudeQuotaSignalKeys.RateLimitEventKey(@event);
        var readings = new List<ClaudeQuotaReading>();
        foreach (var window in @event.Windows)
        {
            readings.Add(RatioReading(
                key,
                source,
                @event.ObservedAt,
                window.Name,
                window.UtilizationRaw,
                window.ResetsAtRaw,
                window.Status,
                window.Status == "rejected",
                window.SurpassedThresholdRaw));
        }

        if (@event.Windows.Count == 0 && @event.LimitType is { } limitType)
        {
            readings.Add(RatioReading(
                key,
                source,
                @event.ObservedAt,
                limitType,
                @event.UtilizationRaw,
                @event.ResetsAtRaw,
                null,
                @event.Status == "rejected",
                null));
        }

        return new ClaudeQuotaRecord(
            new ClaudeQuotaObservation(
                key,
                source,
                @event.EventKey,
                ClaudeQuotaSignalKeys.SafeLabel(sourceDetail),
                @event.ObservedAt,
                @event.ObservedAtRaw,
                ingestedAt,
                @event.Instance,
                @event.SessionKey,
                null, null, ClaudeQuotaAccountBases.None, null, null, null,
                @event.Status,
                @event.LimitType,
                ClaudeQuotaSignalKeys.ParseResets(@event.ResetsAtRaw),
                @event.UtilizationRaw,
                @event.SurpassedThresholdRaw,
                @event.OverageStatus,
                @event.ExtraJson,
                null),
            readings);
    }

    public static ClaudeQuotaRecord? FromConfigSnapshot(
        ClaudeConfigSnapshot snapshot,
        string configLabel,
        DateTimeOffset? previousFetchAt,
        DateTimeOffset ingestedAt)
    {
        if (snapshot.FetchedAtMs is not { } fetchedMs || fetchedMs <= 0)
        {
            return null;
        }

        var observedAt = DateTimeOffset.FromUnixTimeMilliseconds(fetchedMs);
        var key = ClaudeQuotaSignalKeys.ConfigSnapshotKey(snapshot, fetchedMs);
        var account = snapshot.CachedAccountHash;
        var agrees = account is not null && account == snapshot.OauthAccountHash;
        var readings = new List<ClaudeQuotaReading>();
        foreach (var window in snapshot.Windows)
        {
            // The 0.1-point field is stored as the value; the integer field
            // travels with it in reported_percent, without assuming how it was rounded.
            var precise = window.PreciseRaw is not null;
            var raw = window.PreciseRaw ?? window.ReportedRaw;
            readings.Add(new ClaudeQuotaReading(
                ClaudeQuotaSignalKeys.ReadingKey(key, window.WindowKey),
                key,
                ClaudeQuotaSources.ClaudeConfigCache,
                observedAt,
                account,
                window.WindowKey,
                ClaudeQuotaScopes.Normalize(window.WindowKey),
                window.ScopeModel,
                ClaudeQuotaSignalKeys.ToPercent(raw, ClaudeQuotaValueScales.Percent),
                raw,
                raw is null ? ClaudeQuotaValueScales.Absent : ClaudeQuotaValueScales.Percent,
                raw is null ? null : precise ? 0.1 : 1.0,
                raw is null ? null : precise ? ClaudeQuotaRounding.Precise
                    : window.LimitIndex.HasValue ? ClaudeQuotaRounding.Unknown : ClaudeQuotaRounding.Ceil,
                raw is null ? null : precise ? 0.1 : 1.0,
                precise ? ClaudeQuotaSignalKeys.ToPercent(window.ReportedRaw, ClaudeQuotaValueScales.Percent) : null,
                ClaudeQuotaSignalKeys.ParseResets(window.ResetsAtRaw),
                window.ResetsAtRaw,
                window.Severity,
                window.IsActive,
                window.LimitIndex is null ? null : JsonSerializer.Serialize(new
                {
                    limit_index = window.LimitIndex, group = window.Group, surface = window.Surface
                })));
        }

        return new ClaudeQuotaRecord(
            new ClaudeQuotaObservation(
                key,
                ClaudeQuotaSources.ClaudeConfigCache,
                fetchedMs.ToString(CultureInfo.InvariantCulture),
                configLabel,
                observedAt,
                fetchedMs.ToString(CultureInfo.InvariantCulture),
                ingestedAt,
                configLabel,
                null,
                account,
                agrees ? snapshot.OauthOrgHash : null,
                account is null ? ClaudeQuotaAccountBases.None : ClaudeQuotaAccountBases.ConfigCachedUsageAccount,
                agrees ? null : snapshot.OauthAccountHash is null ? "missing_identity" : "account_conflict",
                agrees ? snapshot.PlanType : null,
                agrees ? snapshot.RateLimitTier : null,
                null,
                null,
                null,
                null,
                null,
                null,
                snapshot.ExtraJson,
                previousFetchAt),
            readings);
    }

    /// <summary>
    /// The plan metadata of a config directory as an observation without
    /// readings: enums only, keyed by account, profile fetch time and values.
    /// </summary>
    public static ClaudeQuotaRecord? FromProfile(
        ClaudeConfigSnapshot snapshot,
        string configLabel,
        DateTimeOffset ingestedAt)
    {
        if (snapshot.Profile is not { } profile || snapshot.OauthAccountHash is not { } account)
        {
            return null;
        }

        var fields = profile.FieldsJson;
        var fetchedAt = ClaudeQuotaSignalKeys.ParseResets(profile.ProfileFetchedAtRaw);
        var key = ClaudeQuotaSignalKeys.ProfileKey(account, profile.ProfileFetchedAtRaw, fields);
        return new ClaudeQuotaRecord(
            new ClaudeQuotaObservation(
                key,
                ClaudeQuotaSources.ClaudeConfigProfile,
                profile.ProfileFetchedAtRaw ?? "-",
                configLabel,
                fetchedAt ?? ingestedAt,
                profile.ProfileFetchedAtRaw ?? ClaudeQuotaSignalKeys.Format(ingestedAt),
                ingestedAt,
                configLabel,
                null,
                account,
                snapshot.OauthOrgHash,
                ClaudeQuotaAccountBases.ConfigOauthAccount,
                fetchedAt is null ? "profile_without_fetch_time" : null,
                profile.OrganizationType,
                profile.OrganizationRateLimitTier ?? profile.UserRateLimitTier,
                null,
                null,
                null,
                null,
                null,
                null,
                fields,
                null),
            []);
    }

    public static ClaudeQuotaRecord FromDesktopSample(
        ClaudeDesktopUsageSample sample,
        DateTimeOffset ingestedAt)
    {
        var observedAt = DateTimeOffset.FromUnixTimeMilliseconds(sample.SampleMs);
        var key = ClaudeQuotaSignalKeys.DesktopSampleKey(sample);
        var readings = sample.Values
            .Select(value =>
            {
                var percent = ClaudeQuotaSignalKeys.ToPercent(value.Raw, ClaudeQuotaValueScales.Percent);
                var whole = IsWhole(percent);
                return new ClaudeQuotaReading(
                    ClaudeQuotaSignalKeys.ReadingKey(key, value.Key),
                    key,
                    ClaudeQuotaSources.DesktopPlanHistory,
                    observedAt,
                    null,
                    value.Key,
                    ClaudeQuotaScopes.Normalize(value.Key),
                    null,
                    percent,
                    value.Raw,
                    ClaudeQuotaValueScales.Percent,
                    whole ? 1.0 : null,
                    ClaudeQuotaRounding.Unknown,
                    whole ? 1.0 : null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null);
            })
            .ToArray();
        return new ClaudeQuotaRecord(
            new ClaudeQuotaObservation(
                key,
                ClaudeQuotaSources.DesktopPlanHistory,
                sample.SampleMs.ToString(CultureInfo.InvariantCulture),
                "plan-usage-history.json",
                observedAt,
                sample.SampleMs.ToString(CultureInfo.InvariantCulture),
                ingestedAt,
                null,
                null,
                null, sample.OrgHash, ClaudeQuotaAccountBases.None, null, null, null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null),
            readings);
    }

    /// <summary>
    /// A transcript rejection notice: the request was refused at this limit,
    /// so the reading carries no number (at least 100 %). The kind label is
    /// kept exactly as <c>cc_limit_events</c> stores it; a model named in the
    /// notice ("You've hit your Fable limit") becomes the scope model.
    /// </summary>
    public static ClaudeQuotaRecord FromLimitEvent(
        ClaudeQuotaNotice notice,
        DateTimeOffset ingestedAt)
    {
        var resetsRaw = notice.ResetsAt is { } resets ? ClaudeQuotaSignalKeys.Format(resets) : null;
        var model = notice.ScopeModel;
        var storedKind = ClaudeQuotaSignalKeys.SafeLabel(notice.Kind) ?? "unknown";
        var kind = ClaudeQuotaSignalKeys.SafeLabel(notice.RawType) ?? storedKind;
        var key = ClaudeQuotaSignalKeys.LimitEventKey(notice.ObservedAt, storedKind, model);
        var scope = model != null && kind == "seven_day_overage_included"
            ? ClaudeQuotaScopes.WeeklyScoped : ClaudeQuotaScopes.Normalize(kind);
        return new ClaudeQuotaRecord(
            new ClaudeQuotaObservation(
                key,
                ClaudeQuotaSources.TranscriptLimitEvent,
                notice.EventHash,
                "cc_limit_events",
                notice.ObservedAt,
                ClaudeQuotaSignalKeys.Format(notice.ObservedAt),
                ingestedAt,
                null,
                notice.SessionKey,
                null, null, ClaudeQuotaAccountBases.None, null, null, null,
                "rejected",
                kind,
                notice.ResetsAt,
                null,
                null,
                null,
                null,
                null),
            [
                new ClaudeQuotaReading(
                    ClaudeQuotaSignalKeys.ReadingKey(key, kind),
                    key,
                    ClaudeQuotaSources.TranscriptLimitEvent,
                    notice.ObservedAt,
                    null,
                    kind,
                    scope,
                    model,
                    null,
                    null,
                    ClaudeQuotaValueScales.CensoredAtLimit,
                    null,
                    null,
                    null,
                    null,
                    notice.ResetsAt,
                    resetsRaw,
                    "rejected",
                    null,
                    null)
            ]);
    }

    /// <summary>The model a refusal names ("hit your Fable limit" → Fable); generic limit names give null.</summary>
    public static string? ScopeModelFromNotice(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        var match = LimitNameInNotice.Match(message);
        if (!match.Success)
        {
            return null;
        }

        var name = match.Groups[1].Value.Trim();
        return GenericLimitNames.Contains(name) ? null : ClaudeQuotaSignalKeys.SafeLabel(name, 40);
    }

    private static ClaudeQuotaReading RatioReading(
        string observationKey,
        string source,
        DateTimeOffset observedAt,
        string windowKey,
        string? utilizationRaw,
        string? resetsRaw,
        string? status,
        bool rejected,
        string? surpassedRaw)
    {
        var used = ClaudeQuotaSignalKeys.ToPercent(utilizationRaw, ClaudeQuotaValueScales.Ratio);
        var whole = IsWhole(used);
        return new ClaudeQuotaReading(
            ClaudeQuotaSignalKeys.ReadingKey(observationKey, windowKey),
            observationKey,
            source,
            observedAt,
            null,
            windowKey,
            ClaudeQuotaScopes.Normalize(windowKey),
            null,
            used,
            utilizationRaw,
            utilizationRaw is not null ? ClaudeQuotaValueScales.Ratio
            : rejected ? ClaudeQuotaValueScales.CensoredAtLimit
            : ClaudeQuotaValueScales.Absent,
            used is null ? null : whole ? 0.01 : null,
            used is null ? null : ClaudeQuotaRounding.Unknown,
            used is null ? null : whole ? 1.0 : null,
            null,
            ClaudeQuotaSignalKeys.ParseResets(resetsRaw),
            resetsRaw,
            status,
            null,
            surpassedRaw is null ? null : JsonSerializer.Serialize(new Dictionary<string, string> { ["surpassedThreshold"] = surpassedRaw }));
    }

    private static bool IsWhole(double? value) =>
        value is { } number && Math.Abs(number - Math.Round(number)) < 1e-9;
}
