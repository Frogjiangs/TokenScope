namespace TokenScope.Core.Domain;

/// <summary>
/// One Codex API response as written by a rollout <c>token_usage_record</c>.
/// Identifiers are trimmed and lower-cased; <see cref="Model"/> is null when
/// the record predates the per-record model field.
/// </summary>
public sealed record CodexTokenUsageRecord(
    DateTimeOffset Timestamp,
    long? Ordinal,
    string ResponseId,
    string? ThreadId,
    string? SessionId,
    string? TurnId,
    string? RootTurnId,
    string? Model,
    TokenUsage Usage);

/// <summary>
/// The thread settings in force for a turn: the latest own
/// <c>thread_settings_applied</c> written before the turn's first response.
/// A settings change written while a turn is running therefore only applies
/// from the next turn.
/// </summary>
public sealed record CodexTurnSettingsSnapshot(
    string Model,
    string ServiceTier,
    DateTimeOffset ObservedAt,
    long? Ordinal);

/// <summary>
/// Immutable evidence row for <c>codex_response_ledger</c>. A response is
/// identified by its issuer namespace (the rollout's model provider) and
/// <see cref="ResponseId"/>; <see cref="ContentFingerprint"/> separates
/// conflicting copies of the same identifier so none of them is silently lost.
/// </summary>
public sealed record CodexResponseLedgerEntry(
    string Issuer,
    string ContentFingerprint,
    string ResponseId,
    string SessionId,
    string? RootSessionId,
    string? TurnId,
    string? RootTurnId,
    DateTimeOffset ObservedAt,
    string SourcePath,
    long? SourceOrdinal,
    long SourceLineOffset,
    TokenUsage Usage,
    string? RecordModel,
    string? TurnContextModel,
    CodexTurnSettingsSnapshot? Settings,
    string SessionKind,
    string? ParentSessionId,
    string? ModelProvider,
    string? Originator);

/// <summary>First own <c>turn_context</c> of a turn.</summary>
public sealed record CodexResponseTurnContext(
    string TurnId,
    string SessionId,
    string? Model,
    string? Effort,
    DateTimeOffset ObservedAt,
    string SourcePath,
    long? SourceOrdinal);

/// <summary>
/// A compaction marker that followed a response before any token_count:
/// the response was the context-compaction call.
/// </summary>
public sealed record CodexResponseCompaction(
    string Issuer,
    string ResponseId,
    string SessionId,
    string MarkerKind,
    DateTimeOffset? MarkerObservedAt,
    string SourcePath,
    long? MarkerOrdinal);

/// <summary>
/// The token_count written for a response: the first own token_count after
/// the record whose <c>last_token_usage</c> equals the record's usage. It ties
/// a legacy token sample (keyed by session and token_count time) to exactly one
/// response.
/// </summary>
public sealed record CodexResponseTokenPair(
    string Issuer,
    string ResponseId,
    string SessionId,
    DateTimeOffset TokenCountObservedAt,
    long? TokenCountOrdinal,
    string SourcePath);

/// <summary>Per-file counters kept with the scan checkpoint.</summary>
public sealed class CodexResponseLedgerFileStats
{
    public long RecordsSeen { get; set; }
    public long RecordsInserted { get; set; }
    public long RecordsAlreadyPresent { get; set; }
    public long RecordsInvalid { get; set; }
    public long RecordsForeignThread { get; set; }
    public long CopiedPrefixLinesSkipped { get; set; }
    public long TurnContextsSeen { get; set; }
    public long SettingsSeen { get; set; }
    public long CompactionMarkers { get; set; }
    public long TokenCountsPaired { get; set; }
    public long OversizedLinesSkipped { get; set; }
    public DateTimeOffset? FirstRecordAt { get; set; }
    public DateTimeOffset? LastEventAt { get; set; }
    public bool OwnerMetadataMismatch { get; set; }
}

/// <summary>
/// Coverage of the per-response ledger. Every rollout under the session roots
/// is counted; a rollout that is not yet read to its end (pending, failed, or a
/// compressed archive still in the backlog) is a gap in the ledger and is
/// reported here, never hidden.
/// </summary>
public sealed record CodexResponseLedgerStatus(
    bool Enabled,
    string State,
    DateTimeOffset? LastScanCompletedAt,
    int RolloutFilesSeen,
    int RolloutFilesFullyScanned,
    int RolloutFilesPending,
    int CompressedFilesUnread,
    int CompressedFilesRead,
    long ResponsesInLedger,
    long ResponsesWithModel,
    long CompactionResponses,
    long ConflictingResponseIds,
    long InvalidRecordsSkipped,
    long CopiedPrefixLinesSkipped,
    long ForeignThreadRecordsSkipped,
    long OversizedLinesSkipped,
    DateTimeOffset? FirstResponseAt,
    DateTimeOffset? LastResponseAt,
    string? LastError)
{
    public int CompressedFilesSeen { get; init; }

    /// <summary>Rollouts whose last read failed (moved, locked, corrupt); retried every sweep.</summary>
    public int FailedSources { get; init; }
}

/// <summary>
/// One response with model, service tier and compaction resolved by the
/// documented evidence order. Sources name the evidence that decided them.
/// </summary>
public sealed record CodexResponseUsage(
    string ResponseId,
    DateTimeOffset ObservedAt,
    string SessionId,
    string? RootSessionId,
    string? TurnId,
    string? Model,
    string ModelSource,
    string? ServiceTier,
    string ServiceTierSource,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens,
    bool IsCompaction,
    string SessionKind,
    string? ModelProvider)
{
    /// <summary>Issuer namespace of <see cref="ResponseId"/>.</summary>
    public string Issuer { get; init; } = "unknown";

    /// <summary>Distinct contents seen for this id; above 1 is a conflict.</summary>
    public int VariantCount { get; init; } = 1;
}

public sealed record CodexResponseLedgerDailyRow(
    string Day,
    string? Model,
    string? ServiceTier,
    long Responses,
    long CompactionResponses,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long TotalTokens);

public sealed record CodexResponseLedgerDailySnapshot(
    DateTimeOffset GeneratedAt,
    string TimeZone,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    CodexResponseLedgerStatus Status,
    IReadOnlyList<CodexResponseLedgerDailyRow> Rows,
    IReadOnlyList<CodexResponseLedgerDailyRow> LegacyResidualRows,
    string Notes);

/// <summary>
/// One local day × model × service tier bucket of the decomposition between
/// the legacy ledger and the effective per-response view. A response and
/// its token_count can straddle a day boundary. The adjustment is booked
/// on the response day; only the original amount moves between buckets.
/// </summary>
public sealed class CodexUsageDecompositionBucket
{
    public string Day { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string? ServiceTier { get; set; }
    public long LegacyTokens { get; set; }
    public long LegacySamples { get; set; }
    public long LedgerTokens { get; set; }
    public long LedgerResponses { get; set; }
    public long EffectiveTokens { get; set; }
    public long MatchedResponses { get; set; }
    public long MatchedLedgerTokens { get; set; }
    public long MatchedLegacyTokens { get; set; }
    public long HigherMatchedTokens { get; set; }
    public long HigherMatchedResponses { get; set; }
    public long LowerMatchedTokens { get; set; }
    public long LowerMatchedResponses { get; set; }
    public long MovedInTokens { get; set; }
    public long MovedInResponses { get; set; }
    public long MovedOutTokens { get; set; }
    public long MovedOutResponses { get; set; }
    public long AddedCompactionTokens { get; set; }
    public long AddedCompactionResponses { get; set; }
    public long AddedForkOrSubagentTokens { get; set; }
    public long AddedForkOrSubagentResponses { get; set; }
    public long AddedUnpairedRecordTokens { get; set; }
    public long AddedUnpairedRecordResponses { get; set; }
    public long AddedOtherMissingTokens { get; set; }
    public long AddedOtherMissingResponses { get; set; }
    public long SubtractedTokenCountWithoutResponseTokens { get; set; }
    public long SubtractedTokenCountWithoutResponseSamples { get; set; }
    public long UncoveredLegacyTokens { get; set; }
    public long UncoveredLegacySamples { get; set; }
    public long Residual { get; set; }

    internal CodexLedgerChangeSource[] Changes() =>
    [
        new("compaction", "补计上下文压缩", AddedCompactionResponses, AddedCompactionTokens),
        new("forkOrSubagent", "补计分支与子代理", AddedForkOrSubagentResponses, AddedForkOrSubagentTokens),
        new("withoutTokenCount", "有原生响应、无配对计数", AddedUnpairedRecordResponses, AddedUnpairedRecordTokens),
        new("otherMissing", "有配对计数、旧账无精确增量", AddedOtherMissingResponses, AddedOtherMissingTokens),
        new("correctedUp", "逐响应更正旧账少计", HigherMatchedResponses, HigherMatchedTokens),
        new("correctedDown", "逐响应更正旧账多计", LowerMatchedResponses, -LowerMatchedTokens),
        new("withoutResponse", "移除已覆盖但无独立响应的计数", SubtractedTokenCountWithoutResponseSamples, -SubtractedTokenCountWithoutResponseTokens),
        new("movedIn", "按响应时间或归属移入", MovedInResponses, MovedInTokens),
        new("movedOut", "按响应时间或归属移出", MovedOutResponses, -MovedOutTokens)
    ];

    public void Accumulate(CodexUsageDecompositionBucket other)
    {
        LegacyTokens += other.LegacyTokens;
        LegacySamples += other.LegacySamples;
        LedgerTokens += other.LedgerTokens;
        LedgerResponses += other.LedgerResponses;
        EffectiveTokens += other.EffectiveTokens;
        MatchedResponses += other.MatchedResponses;
        MatchedLedgerTokens += other.MatchedLedgerTokens;
        MatchedLegacyTokens += other.MatchedLegacyTokens;
        HigherMatchedTokens += other.HigherMatchedTokens;
        HigherMatchedResponses += other.HigherMatchedResponses;
        LowerMatchedTokens += other.LowerMatchedTokens;
        LowerMatchedResponses += other.LowerMatchedResponses;
        MovedInTokens += other.MovedInTokens;
        MovedInResponses += other.MovedInResponses;
        MovedOutTokens += other.MovedOutTokens;
        MovedOutResponses += other.MovedOutResponses;
        AddedCompactionTokens += other.AddedCompactionTokens;
        AddedCompactionResponses += other.AddedCompactionResponses;
        AddedForkOrSubagentTokens += other.AddedForkOrSubagentTokens;
        AddedForkOrSubagentResponses += other.AddedForkOrSubagentResponses;
        AddedUnpairedRecordTokens += other.AddedUnpairedRecordTokens;
        AddedUnpairedRecordResponses += other.AddedUnpairedRecordResponses;
        AddedOtherMissingTokens += other.AddedOtherMissingTokens;
        AddedOtherMissingResponses += other.AddedOtherMissingResponses;
        SubtractedTokenCountWithoutResponseTokens += other.SubtractedTokenCountWithoutResponseTokens;
        SubtractedTokenCountWithoutResponseSamples += other.SubtractedTokenCountWithoutResponseSamples;
        UncoveredLegacyTokens += other.UncoveredLegacyTokens;
        UncoveredLegacySamples += other.UncoveredLegacySamples;
        Residual += other.Residual;
    }
}

public sealed record CodexUsageDecompositionSnapshot(
    DateTimeOffset GeneratedAt,
    string TimeZone,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    int ActiveLedgerGeneration,
    IReadOnlyList<CodexUsageDecompositionBucket> Buckets,
    CodexUsageDecompositionBucket Totals)
{
    /// <summary>Source gaps of the per-response ledger at the time of the snapshot.</summary>
    public CodexResponseLedgerStatus? Coverage { get; init; }
}

public sealed record CodexLedgerChangeSource(string Key, string Label, long Events, long DeltaTokens);

public sealed record CodexLedgerChangePeriod(
    DateTimeOffset? From, DateTimeOffset To,
    long Generation1Tokens, long Generation2Tokens, long ActiveTokens,
    long DeltaTokens, long ResidualTokens, IReadOnlyList<CodexLedgerChangeSource> Sources);

public sealed record CodexLedgerChange(
    int ActiveLedgerGeneration, DateTimeOffset? SwitchedAt, string SwitchState,
    DateTimeOffset GeneratedAt, string TimeZone, string Explanation,
    CodexLedgerChangePeriod Lifetime, CodexLedgerChangePeriod Last7Days)
{
    public int SchemaVersion => 1;
}
