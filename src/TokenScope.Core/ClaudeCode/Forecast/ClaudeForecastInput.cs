namespace TokenScope.Core.ClaudeCode.Forecast;

// These are local, sanitized evidence rows, not HTTP request/response types.
// T = GeneratedAt; K = RecordedThrough. A missing timestamp is not a receipt.
internal sealed record ClaudeForecastInput(DateTimeOffset GeneratedAt, DateTimeOffset RecordedThrough)
{
    public bool Live { get; init; }
    public IReadOnlyList<ClaudeIdentityBridge> Bridges { get; init; } = [];
    public IReadOnlyList<ClaudeIdentityLink> Links { get; init; } = [];
    public IReadOnlyList<ClaudePlanFact> Profiles { get; init; } = [];
    public IReadOnlyList<ClaudeReadingFact> Readings { get; init; } = [];
    public IReadOnlyList<ClaudeUsageFact> Calls { get; init; } = [];
    public IReadOnlyList<ClaudeDecisionFact> Decisions { get; init; } = [];
    public IReadOnlyList<ClaudeMeterEvidence> Evidence { get; init; } = [];
    public IReadOnlyList<ClaudeSideFact> SideCalls { get; init; } = [];
    public IReadOnlyList<ClaudeRateFact> Prices { get; init; } = [];
    public IReadOnlyDictionary<string, string[]> Members { get; init; } = new Dictionary<string, string[]>();
}

// Scope is the configured alias; NativeKey is opaque and never goes on the wire.
// AccountKey and OrgKey are verified quota keys. A bridge is not a historical login.
internal sealed record ClaudeIdentityBridge(string Scope, string Instance, string AccountKey, string OrgKey,
    string NativeKey, bool Verified = true);
internal sealed record ClaudeIdentityLink(string Key, string Instance, string AccountKey, string OrgKey,
    string Action, DateTimeOffset At, DateTimeOffset? RecordedAt, string Rule);
internal sealed record ClaudePlanFact(string Key, string Instance, string AccountKey, string OrgKey,
    string Plan, string Tier, DateTimeOffset At, DateTimeOffset? RecordedAt, string? RegimeId = null,
    string? SourceChannel = null, DateTimeOffset? IngestedAt = null);

// Percent and Step are in percentage points (not raw ratios). Use one preferred
// reading per original limit; keep the source index even after filtering.
internal sealed record ClaudeReadingFact(string Key, string FrameKey, string Source, string Instance,
    DateTimeOffset At, DateTimeOffset? RecordedAt, string Kind, DateTimeOffset? Reset, double? Percent)
{
    public string? AccountKey { get; init; }
    public string? OrgKey { get; init; }
    public string? Plan { get; init; }
    public string? Scope { get; init; }
    public int? LimitIndex { get; init; }
    public bool? IsActive { get; init; }
    public bool NotApplicableVerified { get; init; }
    public string[]? ApplicableModels { get; init; }
    public double? AllowanceWeekly { get; init; }
    public double? UsedWeekly { get; init; }
    public double? Step { get; init; }
    public string? Rounding { get; init; }
    public string? Family { get; init; }
    public DateTimeOffset? Earliest { get; init; }
    public DateTimeOffset? Latest { get; init; }
    public DateTimeOffset? ProofVisibleAt { get; init; }
    public bool Quarantined { get; init; }
    public bool Rejected { get; init; }
    public long? Revision { get; init; }
    public IReadOnlyDictionary<string, double>? Channels { get; init; }
}

internal sealed record ClaudeTokenParts(long FreshInput, long Output, long CacheWrite5m, long CacheWrite1h, long CachedInput)
{
    public long Total => checked(FreshInput + Output + CacheWrite5m + CacheWrite1h + CachedInput);
}

// One immutable declaration per row. Same key + version may have several
// exclusive declarations. Never flatten the payment/limits/clock tuple.
internal sealed record ClaudeUsageFact(string Key, DateTimeOffset At, DateTimeOffset? RecordedAt,
    string Model, string Tier, ClaudeTokenParts Parts, bool Subagent = false)
{
    public string? Instance { get; init; }
    public string? AccountKey { get; init; }
    public string? OrgKey { get; init; }
    public string? OwnerKey { get; init; }
    public DateTimeOffset? OwnerRecordedAt { get; init; }
    public DateTimeOffset? ProofVisibleAt { get; init; }
    public long? ChargeRevision { get; init; }
    public long? DecisionRevision { get; init; }
    public string? Billing { get; init; }
    public string? Route { get; init; }
    public bool? IsUsingOverage { get; init; }
    public string[]? BilledLimits { get; init; }
    public DateTimeOffset? PaymentRecordedAt { get; init; }
    public DateTimeOffset? SettlementRecordedAt { get; init; }
    public DateTimeOffset? SettledAt { get; init; }
    public DateTimeOffset? Earliest { get; init; }
    public DateTimeOffset? Latest { get; init; }
}
internal sealed record ClaudeDecisionFact(string ChargeKey, long Revision, string? AccountKey, string Evidence,
    string Rule, DateTimeOffset? DecidedAt, DateTimeOffset? RecordedAt);
internal sealed record ClaudeSideFact(string Key, DateTimeOffset At, DateTimeOffset? RecordedAt,
    string? AccountKey, string? OrgKey, string Kind, string? Model = null, decimal? EstimatedUsd = null,
    DateTimeOffset? EvidenceThrough = null);
internal sealed record ClaudeRateFact(string Version, string Model, string Tier, DateTimeOffset EffectiveAt,
    DateTimeOffset? RecordedAt, decimal Fresh, decimal Output, decimal Write5m, decimal Write1h, decimal Cached,
    string? Url = null);

// Target = reading key, or channel increment key. Independent debit evidence
// must identify the charge keys as well as its exact pool and effective times.
internal sealed record ClaudeMeterEvidence(string Key, string Kind, string Target, string Instance,
    string AccountKey, string OrgKey, DateTimeOffset At, DateTimeOffset? RecordedAt)
{
    public string? Source { get; init; }
    public string? State { get; init; }
    public string? LimitId { get; init; }
    public DateTimeOffset? Through { get; init; }
    public double? OpeningLow { get; init; }
    public double? OpeningHigh { get; init; }
    public string? Model { get; init; }
    public string? Tier { get; init; }
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public string[] UsageKeys { get; init; } = [];
    public double? Points { get; init; }
    public double Resolution { get; init; }
    public long? Revision { get; init; }
}
