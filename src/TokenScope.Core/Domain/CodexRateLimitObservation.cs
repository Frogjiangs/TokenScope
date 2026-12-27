using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TokenScope.Core.Domain;

/// <summary>
/// Source values of <c>codex_rate_limit_observations.source</c>
/// (contract REVIEW\contracts\codex-rate-limit-observations.md v0.2).
/// </summary>
public static class CodexRateLimitObservationSources
{
    public const string CodexJsonl = "codex_jsonl";
    public const string CodexAppServer = "codex_app_server";
}

public static class CodexRateLimitAccountEvidence
{
    public const string RolloutCreatorAccountHash = "rollout.creator_account_hash";
    public const string AppServerAccountHash = "app_server.account_hash";
    /// <summary>Applies to the observations of one rollout file identity: scope_ref = thread_id + "|" + page_id (empty when not paginated).</summary>
    public const string ScopeThreadPage = "thread_page";
    public const string ScopeObservation = "observation";
    public const string Asserts = "asserts";
    public const string Revokes = "revokes";
}

// A native observation names a millisecond. The two quota windows can
// independently lose their minute key to an earlier poll. A pending row
// can even be reassigned in that same tick. Tie the reference to both
// the precise time and the admission scope, never use it to infer a login.
internal static class QuotaPollEvidence
{
    internal const int Both = 3;
    internal const string Pattern = "poll[0-9]:*";
    internal static int Slot(string name) => name switch { "primary" => 1, "secondary" => 2, _ => 0 };

    // Keep the tag within the previous 34-byte batch reference. The
    // admission hash itself never enters the observation ledger.
    internal static UInt128 Fingerprint(DateTimeOffset at, string? scope)
    {
        Span<byte> input = stackalloc byte[8 + 64];
        BinaryPrimitives.WriteInt64LittleEndian(input, at.UtcTicks);
        var length = 8 + (scope is null ? 0 : Encoding.ASCII.GetBytes(scope, input[8..]));
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input[..length], digest);
        return BinaryPrimitives.ReadUInt128LittleEndian(digest);
    }

    internal static string Reference(UInt128 fingerprint, int slots)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(bytes, fingerprint);
        return $"poll2:{slots}:{Convert.ToBase64String(bytes)}";
    }
}

/// <summary>
/// One official Codex rate-limit reading as observed: a rollout
/// <c>token_count.rate_limits</c> object or an app-server rate-limit snapshot.
/// Every limit id is kept. Rows are append-only (INSERT OR IGNORE) under the
/// two-layer identity of contract v0.2: <see cref="SourceEventKey"/> identifies
/// the source event (provider, source class, native identity, normalized
/// payload); <see cref="EquivalenceKey"/> groups the same reading for analysis.
/// </summary>
public sealed record CodexRateLimitObservation
{
    public required string SourceEventKey { get; init; }

    public required string EquivalenceKey { get; init; }

    public required string Source { get; init; }

    /// <summary>Rollout thread (first session_meta.id); null for app-server.</summary>
    public string? ThreadId { get; init; }

    /// <summary>Page id of a paginated rollout file name; null otherwise.</summary>
    public string? PageId { get; init; }

    /// <summary>Thread the event originates from (forked_from_id for copied prefix lines), else ThreadId.</summary>
    public string? OriginThreadId { get; init; }

    /// <summary>Top-level <c>ordinal</c> of the rollout line (unique per page).</summary>
    public long? EventOrdinal { get; init; }

    public long? LineNumber { get; init; }

    /// <summary>Decoded byte offset of the line start (identical for .jsonl and .jsonl.zst).</summary>
    public long? LineOffset { get; init; }

    /// <summary>App-server item: "rateLimits" or "rateLimitsByLimitId.&lt;id&gt;".</summary>
    public string? CollectionItem { get; init; }

    /// <summary>EventKeyFactory.Create(logical .jsonl path, line) of the first line seen.</summary>
    public string? FirstEventKey { get; init; }

    public long? FirstScanFileId { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    public required string ObservedAtRaw { get; init; }

    public DateTimeOffset? FetchedAt { get; init; }

    public required DateTimeOffset IngestedAt { get; init; }

    public string? LimitId { get; init; }

    public string? LimitName { get; init; }

    public string? PlanType { get; init; }

    public double? PrimaryUsedPercent { get; init; }

    public long? PrimaryWindowMinutes { get; init; }

    public long? PrimaryResetsAtUnix { get; init; }

    public double? SecondaryUsedPercent { get; init; }

    public long? SecondaryWindowMinutes { get; init; }

    public long? SecondaryResetsAtUnix { get; init; }

    /// <summary>The balance exactly as written, e.g. "27233.7413390000".</summary>
    public string? CreditsBalanceText { get; init; }

    /// <summary>Exact balance × 10^10 parsed with integer arithmetic; null when not exactly representable.</summary>
    public long? CreditsBalanceE10 { get; init; }

    public bool? CreditsHasCredits { get; init; }

    public bool? CreditsUnlimited { get; init; }

    public string? RateLimitReachedType { get; init; }

    public string? SpendControlReachedJson { get; init; }

    public string? IndividualLimitJson { get; init; }

    /// <summary>Keys not mapped to columns (dotted paths); null when none.</summary>
    public string? ExtraJson { get; init; }

    public string? ParseWarnings { get; init; }

    /// <summary>Read side only: resolved account (exactly one active link), never stored in the observation row.</summary>
    public string? AccountScopeHash { get; init; }

    /// <summary>Read side only: scoped | unscoped | conflict.</summary>
    public string? AccountState { get; init; }

    /// <summary>Read side only: equivalence_key + resolved scope (or "unscoped:" + lineage).</summary>
    public string? AnalysisGroupKey { get; init; }
}

/// <summary>Append-only association of observations with a truncated account hash (contract v0.2 §4).</summary>
public sealed record CodexRateLimitAccountLink
{
    public required string LinkKey { get; init; }

    public required string ScopeKind { get; init; }

    public required string ScopeRef { get; init; }

    public long? EffectiveFromOrdinal { get; init; }

    public required string AccountScopeHash { get; init; }

    public required string EvidenceType { get; init; }

    public string? EvidenceRef { get; init; }

    public DateTimeOffset? EvidenceObservedAt { get; init; }

    public required string Relation { get; init; }

    public string? RevokesLinkKey { get; init; }

    public required DateTimeOffset RecordedAt { get; init; }
}

/// <summary>Collector progress, exposed by /api/v1/codex/rate-limit-observations/status.</summary>
public sealed record CodexRateLimitObservationCollectorStatus
{
    public required string State { get; init; }

    public string? Detail { get; init; }

    public required IReadOnlyList<string> Roots { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? LastPassStartedAt { get; init; }

    public DateTimeOffset? LastPassCompletedAt { get; init; }

    /// <summary>First pass in which every rollout was read to its end without a failure.</summary>
    public DateTimeOffset? InitialBackfillCompletedAt { get; init; }

    public double? InitialBackfillSeconds { get; init; }

    public long Passes { get; init; }

    public int JsonlFiles { get; init; }

    public int ZstFiles { get; init; }

    public int FilesComplete { get; init; }

    public int FilesPending { get; init; }

    /// <summary>Rollouts that could not be decoded (bad frame, truncation); retried only when the file changes.</summary>
    public int FilesFailed { get; init; }

    public long DiskBytesTotal { get; init; }

    public long DecodedBytesRead { get; init; }

    public double CoveragePercent { get; init; }

    public long LinesScanned { get; init; }

    public long TokenCountEvents { get; init; }

    public long RateLimitObservationsSeen { get; init; }

    public long NullRateLimits { get; init; }

    public long ObservationsInserted { get; init; }

    public long DuplicateObservationsIgnored { get; init; }

    public long AccountLinksInserted { get; init; }

    public long ParseErrors { get; init; }

    public long OversizedLines { get; init; }

    public long ContinuityRestarts { get; init; }

    public long TransientSourceFailures { get; init; }

    public string? LastError { get; init; }

    public long AppServerObservationsInserted { get; init; }

    public long AppServerAccountLinksInserted { get; init; }

    public long AppServerWriteFailures { get; init; }

    public string? AppServerLastError { get; init; }
}

public sealed record CodexRateLimitObservationCount(
    string Source,
    string? LimitId,
    long Rows,
    long RowsWithBalance,
    long AnalysisGroups,
    long DistinctPrimaryResets,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt);

public sealed record CodexRateLimitObservationTableStats(
    bool TableExists,
    long TotalRows,
    IReadOnlyList<CodexRateLimitObservationCount> ByGroup,
    long AccountLinks,
    IReadOnlyDictionary<string, long> AccountStates,
    long ScanFiles,
    long ScanFilesComplete,
    long ScanFilesFailed);
