using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal sealed record OverviewBalance(string Provider, string? ScopeKey, string? Slot, string? PoolKey,
    string? Model, DateTimeOffset? ObservedAt, DateTimeOffset? ResetAt, double? UsedPercent,
    double? RemainingPercent, long? FullTokens, long? RemainingTokens, string[] LimitingFamilies,
    string State, string Basis, DateTimeOffset? ValidUntil, string[] Reasons)
{
    /// <summary>Whose it is, by a name that lasts. The scope key is another one after a start or at another place.</summary>
    internal string? Owner { get; init; }
    /// <summary>Which pool it is, also when the history that is shown has no line of it.</summary>
    internal OverviewHistoryPool? Pool { get; init; }
    /// <summary>What was read last, however long ago, where the balance itself has no number.</summary>
    internal OverviewPoint? Last { get; init; }
    /// <summary>Which verdict of the source this comes from, where a later one can take a reading back. Zero: none.</summary>
    internal long Verdicts { get; init; }
    /// <summary>Of Claude: the short handle that its ledger names the account by.</summary>
    internal string? Account { get; init; }

    public static OverviewBalance Gap(string provider, string model, string? slot = null) =>
        new(provider, null, slot, null, model, null, null, null, null, null, null, [],
            "unavailable", "gap", null, ["balance_unavailable"]);
}

internal sealed record OverviewPoint(DateTimeOffset At, double? UsedPercent, DateTimeOffset? ResetAt, string? Gap)
{
    /// <summary>The first reading after a reset, also where the line is broken for another reason.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Reset { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ContinuousSince { get; init; }
}
// The history and its display identity must come from the same read. Do
// not require a later, independently refreshed provider page to label it.
internal sealed record OverviewHistoryPool(string? Slot = null, string? Scope = null, string? Model = null,
    string? GroupName = null, string? PoolName = null, int? WindowSeconds = null);
internal sealed record OverviewLine(string Provider, string? ScopeKey, string? PoolKey, OverviewPoint[] Points, string[] Reasons)
{
    // Sampled lines carry the pre-sampling verdict, including when there were no resets.
    internal bool ResetsFromHistory { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OverviewHistoryPool? Pool { get; init; }
}
internal sealed record OverviewBucket(DateTimeOffset From, DateTimeOffset To, long? Exact, long? OpenaiEstimatedDelta, string? Gap);
internal sealed record OverviewSeries(string Provider, int BucketSeconds, OverviewBucket[] Buckets, string[] Reasons);
internal sealed record OverviewModel(string Provider, string? Model, long? Exact, string[] Reasons);
internal sealed record OverviewPart(string Provider, long? Exact, long? NativeExact, long? T3Unique,
    long? PendingKnown, int MismatchCount, string Coverage, string[] Reasons)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DeepSeekSlice[]? Details { get; init; }
}
internal sealed record OverviewPeriod(string Period, DateTimeOffset? From, DateTimeOffset To, long? Exact,
    long? OpenaiEstimatedDelta, OverviewPart[] Parts, string Coverage, string[] Reasons);
internal sealed record OverviewPanel(OverviewBalance[] Balances, OverviewPeriod[] Usage, OverviewLine[] QuotaHistory,
    OverviewSeries[] TokenFlow, OverviewModel[] Models48h, string[] Reasons);
internal sealed record OverviewViews(OverviewPanel Overview, OverviewPanel Openai, OverviewPanel Anthropic, OverviewPanel Google, OverviewPanel Deepseek)
{
    public OverviewPanel Select(string view) => view switch
    {
        "overview" => Overview, "openai" => Openai, "anthropic" => Anthropic, "google" => Google, "deepseek" => Deepseek,
        _ => throw new ArgumentOutOfRangeException(nameof(view))
    };
}

internal sealed record OverviewQuota(OverviewBalance[] Balances, OverviewLine[] Lines, DateTimeOffset? RecordedThrough = null)
{
    internal IReadOnlyList<QuotaWindowStatus> CodexWindows { get; init; } = [];
}
internal sealed record OverviewNativeRow(DateTimeOffset At, string? Model, decimal Tokens,
    string? Session = null, bool Sidechain = false, bool Estimated = false) : IOverviewRow
{
    public void AddTo(ref OverviewTotals totals)
    {
        if (Estimated) totals.Estimated.Add(Tokens);
        else totals.Native.Add(Tokens);
    }
}
internal sealed record OverviewAnchor(DateTimeOffset At, decimal Tokens);
/// <summary>A stored ledger by its schema version and its last row. An older copy put in its place lacks one or the other.</summary>
internal sealed record OverviewLedgerEnd(long Schema, long Row, string? Key);
internal sealed record OverviewLedger
{
    internal OverviewLedger(OverviewUsage usage) => Usage = usage;

    public OverviewLedger(OverviewNativeRow[] Rows, Dictionary<(string Session, string Turn), OverviewAnchor> Anchors,
        bool Complete = false) : this(new OverviewUsage(Rows, Anchors)) => this.Complete = Complete;

    /// <summary>The rows and turns themselves. The two properties below spell them out as plain collections.</summary>
    internal OverviewUsage Usage { get; private init; }
    public OverviewNativeRow[] Rows { get => Usage.Rows; init => Usage = new(value, Usage.Anchors); }
    public Dictionary<(string Session, string Turn), OverviewAnchor> Anchors { get => Usage.Anchors; init => Usage = new(Usage.Rows, value); }
    public bool Complete { get; init; }
    // The database compares session IDs verbatim, the overview normalizes
    // them. A ledger with aliases needs a full read to avoid dropping a peer.
    internal bool CanReplaceSessions { get; init; }
    /// <summary>Where the stored ledger ended when this was read from it.</summary>
    internal OverviewLedgerEnd? End { get; init; }
    internal DeepSeekReading[] DeepSeek { get; init; } = [];
    /// <summary>What Claude Code used for calls of its own. No turn of T3 has any of it.</summary>
    internal ClaudeSideRows Side { get; init; } = ClaudeSideRows.Empty;
    public static readonly OverviewLedger Missing = new([], []);
}

internal sealed record OverviewTurn(string Provider, string? Instance, string? Session, string? Turn,
    string Identity, DateTimeOffset? At, string? Model, decimal? Known, bool Complete, bool Conflict = false,
    decimal? FreshInput = null, decimal? CachedInput = null, decimal? OutputTokens = null,
    DateTimeOffset? StartedAt = null)
{
    internal bool OpenCode { get; init; }
}
internal sealed record OverviewT3(OverviewTurn[] Turns, bool Complete)
{
    internal DeepSeekSource OpenCode { get; init; } = DeepSeekSource.Empty;
    public static readonly OverviewT3 Missing = new([], false);
}

// Issued only by an authoritative whole-session coverage reader, never inferred from
// a missed turn. No such certificate is implied by an ordinary native ledger read.
internal sealed record OverviewAbsence(string Provider, string Instance, string Session,
    DateTimeOffset ClosedAt, DateTimeOffset CoveredThrough, bool CompleteLedgerAndIndex, bool UnambiguousOwner);

internal static class OverviewUsageProjector
{
    public const long MaxSafe = 9_007_199_254_740_991;

    /// <summary>One projection from the start. The host keeps an <see cref="OverviewProjection"/> between two of them.</summary>
    public static OverviewViews Build(OverviewQuery query, DateTimeOffset at, OverviewLedger codex,
        OverviewLedger claude, OverviewT3 t3, OverviewQuota quota, IReadOnlyList<OverviewAbsence>? proofs = null,
        OverviewLedger? googleLedger = null) =>
        new OverviewProjection().Build(query, at, codex, claude, t3, quota, proofs, googleLedger);

    internal static OverviewBalance[] MissingBalances(string provider) => provider switch
    {
        "deepseek" => [],
        "openai" => [OverviewBalance.Gap(provider, "gpt-6.3-astra"), OverviewBalance.Gap(provider, "gpt-6.2-sol")],
        "anthropic" => (from slot in new[] { "school", "personal" }
                        from model in new[] { ClaudeModelPricing.CurrentOpus, "claude-fable-5-2" }
                        select OverviewBalance.Gap(provider, model, slot)).ToArray(),
        _ => [OverviewBalance.Gap(provider, "gemini-4-neon")]
    };
}
