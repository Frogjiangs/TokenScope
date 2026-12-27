namespace TokenScope.Core.ClaudeCode;

/// <summary>A stored reading plus its cross-check against the T3 event series.</summary>
public sealed record ClaudeQuotaSignalView(
    ClaudeQuotaSignalRow Reading,
    string SeriesCheck,
    bool Quarantined);

public sealed record ClaudeQuotaAccountView(
    string AccountHash,
    string? Label,
    IReadOnlyList<string> PlanTypes,
    IReadOnlyList<string> RateLimitTiers,
    IReadOnlyList<string> Configs,
    IReadOnlyList<string> Instances);

/// <summary>
/// Read side of the Claude quota signals. A snapshot or sample names its
/// account, but that claim is only as good as the file it came from: the
/// default <c>~/.claude.json</c> was seen carrying the school window (five
/// hours, 53.9 %, reset 02:00) under the personal account. Each reading is
/// therefore checked against the T3 rate_limit_event series, which come from
/// the instance's own process: a reset that belongs to another account's
/// series, or a weekly reset off the account's weekly phase, quarantines the
/// whole observation. Quarantined readings stay stored and listed; they are
/// only kept out of any series. The provider may also reset an account early
/// and give it a new schedule: <c>ClaudeQuotaSignalStore.QuotaClocks</c> says
/// up to when a reset of the series counts, and the check asks only those.
/// </summary>
public static class ClaudeQuotaSignalReader
{
    public const string Reference = "reference";
    public const string MatchesAccountSeries = "matches_account_series";
    public const string ConflictsWithOtherAccount = "conflicts_with_other_account";
    public const string WeeklyPhaseConflict = "weekly_phase_conflict";
    public const string NoReference = "no_reference";
    public const string NoResets = "no_resets";
    public const string Unassigned = "unassigned";
    /// <summary>A new reset time of a window that has just begun, with less used than before: one more reading decides.</summary>
    public const string ResetUnconfirmed = "reset_unconfirmed";
    /// <summary>A new reset time, but nothing began again just now: readings have to agree for a while.</summary>
    public const string ResetUnexplained = "reset_unexplained";
    /// <summary>Was held for its reset time until the reset was confirmed.</summary>
    public const string ResetConfirmed = "reset_confirmed";
    /// <summary>Shows a window that a confirmed reset had already ended.</summary>
    public const string EndedByReset = "window_ended_by_reset";

    internal static readonly TimeSpan ResetTolerance = TimeSpan.FromSeconds(180);
    internal static readonly TimeSpan WeeklyPhaseHorizon = TimeSpan.FromDays(8);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public static bool IsReferenceSource(string source) =>
        source is ClaudeQuotaSources.T3ProviderLog or ClaudeQuotaSources.T3SeedCsv;

    public static bool IsWeekly(string scope) =>
        scope.StartsWith("weekly", StringComparison.Ordinal);

    public static IReadOnlyList<ClaudeQuotaSignalView> Classify(IReadOnlyList<ClaudeQuotaSignalRow> rows) =>
        rows.Select(row => new ClaudeQuotaSignalView(row, row.SeriesCheck ?? Unassigned, row.QuarantineReason != null)).ToArray();

    internal static bool Incompatible(string scope, DateTimeOffset at, DateTimeOffset reset,
        DateTimeOffset priorAt, DateTimeOffset priorReset)
    {
        if ((reset - priorReset).Duration() <= ResetTolerance) return false;
        if (IsWeekly(scope)) return (at - priorAt).Duration() <= WeeklyPhaseHorizon && PhaseDistance(reset, priorReset) > ResetTolerance;
        return scope == ClaudeQuotaScopes.FiveHour && at < priorReset && priorAt < reset;
    }

    /// <summary>Distance between two instants on the weekly clock.</summary>
    internal static TimeSpan PhaseDistance(DateTimeOffset a, DateTimeOffset b)
    {
        var ticks = Math.Abs((a - b).Ticks) % Week.Ticks;
        return TimeSpan.FromTicks(Math.Min(ticks, Week.Ticks - ticks));
    }

    /// <summary>
    /// The accounts the signals know, with the plan enums seen for each. A
    /// label the Claude page already keeps is attached when its 64-digit key
    /// starts with the account hash.
    /// </summary>
    public static IReadOnlyList<ClaudeQuotaAccountView> Accounts(
        IReadOnlyList<ClaudeQuotaConfigLocation> configs,
        IReadOnlyList<ClaudeQuotaSignalCount> counts,
        IReadOnlyDictionary<string, string> labels)
    {
        var hashes = configs.Select(static config => config.AccountHash)
            .Concat(counts.Select(static count => count.AccountHash))
            .Where(static hash => hash is not null)
            .Select(static hash => hash!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        var rows = hashes
            .Select(hash =>
            {
                var own = configs.Where(config => config.AccountHash == hash).ToArray();
                return new ClaudeQuotaAccountView(
                    hash,
                    labels.Where(label => ClaudeQuotaSignalKeys.NormalizeAccountHash(label.Key) == hash)
                        .Select(label => label.Value).FirstOrDefault(value => value is "school" or "personal" or "学校" or "个人"),
                    own.Select(static config => config.PlanType).Where(static value => value is not null)
                        .Select(static value => value!).Distinct(StringComparer.Ordinal).ToArray(),
                    own.Select(static config => config.RateLimitTier).Where(static value => value is not null)
                        .Select(static value => value!).Distinct(StringComparer.Ordinal).ToArray(),
                    own.Select(static config => config.Label).ToArray(),
                    own.SelectMany(static config => config.Instances).Distinct(StringComparer.Ordinal).ToArray());
            })
            .ToArray();
        return labels is ClaudeAccountLabels known ? new ClaudeAccountViews(rows, known.Resolver) : rows;
    }

    public static (string? AccountHash, string? Error) ResolveAccount(
        string? query, IReadOnlyList<ClaudeQuotaAccountView> accounts)
    {
        if (query is null) return (null, null);
        if (accounts is not ClaudeAccountViews directory) return (null, "missing_account");
        var selected = directory.Resolver.Resolve(query);
        return (selected.Account10, selected.Gap);
    }
}
