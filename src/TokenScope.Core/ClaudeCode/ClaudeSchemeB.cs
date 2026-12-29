using System.Text.Json.Serialization;
using TokenScope.Core.Hosting;

namespace TokenScope.Core.ClaudeCode;

internal sealed record ClaudeSchemeBSnapshot(
    string BootId, long ScopeEpoch, long SnapshotSeq, InputRevisions InputRevisions,
    DateTimeOffset AsOf, DateTimeOffset? ValidUntil, string Coverage, string RefreshState, bool RefreshPending,
    string[] Reasons, ClaudeSchemeBAccount[] Accounts, long? Unassigned48h, long? OtherAssigned48h)
{
    public int SchemaVersion => 1;
    public string Stage => "A";
    // The names of the accounts this was read with. Not part of the answer.
    internal IReadOnlyDictionary<string, string>? Labels { get; init; }
    // Which verdict on the readings this is (PoolIndex.Number).
    internal long Verdicts { get; init; }
}

/// <summary>Whose limits an account shows. The scope key also changes when the same account signs in somewhere else.</summary>
internal sealed record ClaudeSchemeBOwner(string Slot, string Account, string? Organization, string? Plan, string? Tier);

internal sealed record ClaudeSchemeBAccount(
    string Slot, string? AccountKey, string? ScopeKey, string State, string[] Reasons,
    ClaudeSchemeBPool[] Pools, ClaudeBottleneck[] Bottlenecks,
    ClaudeSchemeBReading[] History, bool HistoryTruncated, ClaudeSchemeBMinute[] Flow,
    ClaudeSchemeBModel[] Models48h, long? Exact48h)
{
    public string Alias => Slot;
    // What the ledger calls the account in its answers (ClaudeAccountIdentityMap). Not part of this one.
    internal string? Handle { get; init; }
    /// <summary>Not every log was read, so the use of the last 48 hours is only what is known.</summary>
    public bool Partial48h { get; init; }
    internal ClaudeSchemeBOwner? Owner { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HistoryRef { get; init; }
    internal static ClaudeSchemeBAccount Missing(string slot, string reason) =>
        new(slot, null, null, reason == "missing_account" ? "missing" : "ambiguous",
            [reason], [], [], [], false, [], [], null);
}

internal sealed record ClaudeSchemeBPool(
    string PoolKey, string Scope, string? Model, string Source, DateTimeOffset ObservedAt, DateTimeOffset? ResetAt,
    double? UsedPercent, double? FullPercent, double? RemainingPercent, string State, string[] ConversionReasons)
{
    public long? FullTokens => null;
    public long? RemainingTokens => null;
    // Limits are read at different times. Each runs out by itself.
    public DateTimeOffset? ValidUntil => ClaudeSchemeBService.Expires(this);
}

internal sealed record ClaudeBottleneck(string Family, string[] ApplicablePoolKeys, string[] LimitingPoolKeys,
    double? RemainingPercent, string? Gap)
{
    // The bottleneck by the last readings of its limits, while one of them is no longer current.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LastRemainingPercent { get; init; }
}
internal sealed record ClaudeSchemeBReading(string PoolKey, string Scope, string Source, DateTimeOffset ObservedAt,
    DateTimeOffset? ResetAt, double? UsedPercent, string State);
internal sealed record ClaudeSchemeBMinute(DateTimeOffset From, DateTimeOffset To, long? Exact, string? Gap);
internal sealed record ClaudeSchemeBModel(string? Model, long? Exact, long? Subagent,
    ClaudeSchemeBComponents Components, string[] Reasons)
{
    /// <summary>What of <see cref="Exact"/> was used since midnight here. A day of 25 hours still lies within the 48.</summary>
    public long? Today { get; init; }
    /// <summary>What of <see cref="Exact"/> Claude Code used for calls of its own, and what that is worth.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Side { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SideUsd { get; init; }
}
internal sealed record ClaudeSchemeBComponents(long? Input,
    [property: JsonPropertyName("cache_read")] long? CacheRead,
    [property: JsonPropertyName("cache_write_5m")] long? CacheWrite5m,
    [property: JsonPropertyName("cache_write_1h")] long? CacheWrite1h,
    [property: JsonPropertyName("cache_write_unsplit")] long? CacheWriteUnsplit,
    long? Output);
