using System.Text.Json.Serialization;

namespace TokenScope.Core.Domain;

public static class QuotaSources
{
    public const string CodexLocalJsonl = "codex_jsonl";
    public const string CodexAppServerV2 = "codex_app_server_v2";
    public const string LegacyFlat = "legacy_flat";
}

/// <summary>
/// A selected quota window plus enough provenance to distinguish current,
/// stale-last-good, and cross-source-conflict states. Missing windows are
/// omitted instead of being represented as zero usage or unlimited access.
/// </summary>
public sealed record QuotaWindowStatus(
    string WindowName,
    double UsedPercent,
    int? WindowMinutes,
    DateTimeOffset? ResetsAt,
    string? PlanType,
    string Source,
    DateTimeOffset ObservedAt,
    DateTimeOffset FetchedAt,
    bool IsStale,
    bool IsLastGood,
    bool HasConflict,
    ProvenanceGrade Provenance)
{
    // A native, per-reading identity only. Legacy v12 account/read email
    // scopes belong to a different namespace and must never be published here.
    public string? AccountKey { get; internal init; }

    public string? AccountKeySource => AccountKey is null ? null : "codex_account_id";

    // Independent evidence for the preview only. An anonymous poll remains anonymous.
    internal (string Account, DateTimeOffset At)? VerifiedPeer { get; init; }

    /// <summary>The newer official reading that a reset still has to be confirmed for. This window is then the last good one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuotaWaitingReading? Waiting { get; internal init; }
}

public sealed record QuotaWaitingReading(DateTimeOffset ObservedAt, double UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>
/// Canonical, read-only interpretation of quota windows shared by every UI.
/// Presentation layers may format these values, but must not independently
/// select, sort, synthesize, or classify quota windows.
/// </summary>
public sealed record QuotaAssessment(
    IReadOnlyList<QuotaWindowStatus> Windows,
    QuotaWindowStatus? Primary,
    QuotaWindowStatus? Secondary,
    QuotaWindowStatus? Lead,
    IReadOnlyList<string> Sources,
    double? MaximumFreshUsedPercent,
    bool HasFresh,
    bool HasStale,
    bool HasConflict)
{
    public static QuotaAssessment Empty { get; } = new(
        Array.Empty<QuotaWindowStatus>(),
        null,
        null,
        null,
        Array.Empty<string>(),
        null,
        false,
        false,
        false);
}

public enum QuotaAssessmentSeverity
{
    Normal,
    Stale,
    Warning,
    Critical
}

/// <summary>
/// Pure quota semantics. The caller supplies the evaluation time so fixtures,
/// Web snapshots, and native snapshots cannot drift because they evaluated the
/// same reset boundary at different wall-clock instants.
/// </summary>
public static class QuotaAssessmentPolicy
{
    public static QuotaAssessment Assess(
        IReadOnlyList<QuotaWindowStatus>? quotaWindows,
        double? legacyUsedPercent,
        DateTimeOffset? legacyResetsAt,
        ProvenanceGrade legacyProvenance,
        DateTimeOffset observedAt,
        DateTimeOffset? evaluatedAt = null,
        int? legacyWindowMinutes = null,
        string? legacyPlanType = null)
    {
        var windows = (quotaWindows ?? Array.Empty<QuotaWindowStatus>())
            .Where(
                static item =>
                    !string.IsNullOrWhiteSpace(item.WindowName)
                    && double.IsFinite(item.UsedPercent)
                    && item.UsedPercent is >= 0 and <= 100)
            .OrderBy(static item => GetWindowOrder(item.WindowName))
            .ThenBy(static item => item.WindowName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (windows.Length == 0
            && legacyUsedPercent is >= 0 and <= 100
            && double.IsFinite(legacyUsedPercent.Value))
        {
            var now = evaluatedAt ?? observedAt;
            var isStale = legacyProvenance == ProvenanceGrade.StaleOrUnknown
                          || legacyResetsAt is not null
                          && legacyResetsAt <= now;
            windows =
            [
                new QuotaWindowStatus(
                    "primary",
                    legacyUsedPercent.Value,
                    legacyWindowMinutes,
                    legacyResetsAt,
                    legacyPlanType,
                    QuotaSources.LegacyFlat,
                    observedAt,
                    observedAt,
                    isStale,
                    isStale,
                    false,
                    isStale
                        ? ProvenanceGrade.StaleOrUnknown
                        : legacyProvenance)
            ];
        }

        var primary = FindWindow(windows, "primary");
        var secondary = FindWindow(windows, "secondary");
        var fresh = windows.Where(static item => !item.IsStale).ToArray();
        var sources = windows
            .Select(static item => item.Source)
            .Where(static source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new QuotaAssessment(
            windows,
            primary,
            secondary,
            primary ?? windows.FirstOrDefault(),
            sources,
            fresh.Length == 0
                ? null
                : fresh.Max(static item => item.UsedPercent),
            fresh.Length > 0,
            windows.Any(static item => item.IsStale),
            windows.Any(static item => item.HasConflict));
    }

    public static QuotaAssessmentSeverity GetSeverity(
        QuotaAssessment assessment,
        double warningThreshold,
        double criticalThreshold)
    {
        if (assessment.MaximumFreshUsedPercent is double maximum
            && maximum >= criticalThreshold)
        {
            return QuotaAssessmentSeverity.Critical;
        }

        if (assessment.MaximumFreshUsedPercent is double warning
                && warning >= warningThreshold
            || assessment.HasConflict)
        {
            return QuotaAssessmentSeverity.Warning;
        }

        return !assessment.HasFresh || assessment.HasStale
            ? QuotaAssessmentSeverity.Stale
            : QuotaAssessmentSeverity.Normal;
    }

    private static QuotaWindowStatus? FindWindow(
        IReadOnlyList<QuotaWindowStatus> windows,
        string name)
    {
        return windows.FirstOrDefault(
            item => string.Equals(
                item.WindowName,
                name,
                StringComparison.OrdinalIgnoreCase));
    }

    private static int GetWindowOrder(string name)
    {
        return name.ToLowerInvariant() switch
        {
            "primary" => 0,
            "secondary" => 1,
            _ => 2
        };
    }
}
