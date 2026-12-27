using TokenScope.Core.Analytics;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudeCalibrationStore;

namespace TokenScope.Core.ClaudeCode.Calibration;

// No display alias or instance path participates in a stream. Scoped and
// shared limits, organizations and membership changes cannot borrow votes.
internal static class ClaudePartition
{
    internal static string Stream(ClaudePoolId p) => Key("claude", p.AccountKey, p.OrgKey, p.Plan,
        p.LimitId, p.LimitKind, p.Scope ?? "all", p.WindowMinutes, p.Members.Order(StringComparer.Ordinal).ToArray(),
        "subscription");

    internal static string Record(ClaudePoolId p, params object?[] parts) =>
        Key(Method, Stream(p), p.Regime, p.WindowKey, parts);
}

internal sealed record ClaudePart(string Model, string Tier, long Tokens, decimal? Units);

internal sealed record ClaudeSpan(string Id, string Stream, string Regime, string Window, string Kind,
    string Account, string Plan, string Limit, DateTimeOffset Reset, DateTimeOffset Start, DateTimeOffset End,
    double? Before, double? After, double? Points, decimal? Units, JointInterval? Bounds,
    ClaudePart[] Parts, string[] Quality, string[] PriceVersion, string[] SourceKeys, string TimingVersion,
    string? StartKey, string? EndKey, DateTimeOffset AvailableAt, ClaudeConstraintPack Pack,
    string EvidenceVersion) : IClaudeRecord;

internal sealed record ClaudeConstraintPack(ClaudePoolId Pool, ClaudeEndpoint[] Readings, ClaudeDebit[] Responses,
    ClaudeGap[] Gaps, ClaudeMeterEvidence[] Evidence, ClaudeSegment[] Segments, ClaudeReportPair[] Pairs,
    string? Predecessor, string Solver = "joint_c1");

internal sealed record ClaudeRule(string Kind, string Id, string Version, string Model, string Tier,
    string Reference, double? FixedK = null)
{
    // A fixed k is part of the identity. A rolling output is per-origin evidence.
    public string Identity => Key(Kind, Id, Version, Model, Tier, Reference, Kind == "fixed" ? FixedK : null,
        "reference_coefficient", "confirmed_model_debit", Method);
}

internal sealed record ClaudeTraining(string SpanId, long Revision, string WindowKey, string ReferenceModel,
    DateTimeOffset ClosedAt, DateTimeOffset AvailableAt, DateTimeOffset RecordedAt,
    string[] SourceKeys, JointInterval Ratio, double Output, string Column, string[] PriceVersions);

internal sealed record ClaudeTrial(ClaudeRule Rule, double AppliedK, double Reference, ClaudeTraining Training)
{
    public string CandidateId => Rule.Id;
    public string CandidateVersion => Rule.Version;
    public string CandidateType => Rule.Kind;
}

internal sealed record ClaudeOrigin(string Id, string Stream, string Regime, string Window, DateTimeOffset FrozenAt,
    DateTimeOffset IssuedRecordedAt, DateTimeOffset TrainedThrough, string Trigger, string Basis,
    string TargetKey, string CompositionKey, string[] PriceVersion, string ReferenceModel, string CardStatus,
    string? Ineligible, ClaudeEndpoint Origin, ClaudePrefix? Prefix, ClaudeConstraintPack Pack,
    ClaudeFrozenDisplay? Display, double Points, IReadOnlyDictionary<string, decimal> PrefixUnits,
    ClaudeTrial[] Candidates, PredictionBand NextBand, PredictionBand EndBand) : IClaudeRecord
{
    public string ForecastId => Id;
    internal string ScoreKey(string horizon, ClaudeTrial? trial) =>
        Key(Id, horizon, trial?.Rule.Identity ?? "joint", TargetKey);
    public string MethodVersion => Method;
    public string CandidateId => "joint";
    public string CandidateVersion => Method;
    public string CandidateType => "joint_c1";
    public double? AppliedK => null; // No promotion is authorized in v036.
    public object[] Applied => [];
    public DateTimeOffset At => FrozenAt;
    public double Used => Origin.Used;
    public Estimate? UnitsPerPoint => Display?.UnitsPerPoint;
    public Estimate? RemainingUnits => UnitsPerPoint?.Scale(Math.Max(0, Origin.Capacity - Used)) as Estimate;
    public Estimate? TokensPerPoint => Display?.TokensPerPoint;
    public Estimate? RemainingTokens => Display?.RemainingTokens;
    public Estimate? Hours => Display?.Hours;
    public double? UnitsPerHour => Display?.UnitsPerHour;
    public double? TokensPerHour => Display?.TokensPerHour;
    public object[] Models => (Display?.Models ?? []).Select(m => (object)new
    {
        m.Model, m.Tier, m.Scenario, costPerToken = m.UnitsPerMillionTokens / 1e6,
        perPoint = m.TokensPerPoint, remaining = m.RemainingTokens, m.Hours
    }).ToArray();
    public ClaudeTraining[] TrainingEvidence => Candidates.Select(c => c.Training).ToArray();
    public string[] ReadingKeys => Prefix?.ReadingKeys ?? [];
    public string? PrefixBasis => Prefix?.Basis;
    public string[] SettledAtOrigin => Prefix?.SettledKeys ?? [];
    public string[] PossibleAtIssue => Pack.Responses.Where(x => x.Possible).Select(x => x.Key).ToArray();
    public string[] DebitWitnesses => Origin.WatermarkKeys;
}

internal sealed record ClaudePair(string Model, string Tier, double Card, double Candidate, double Resolution,
    string RuleIdentity, double AppliedK, double CardPoints, double CandidatePoints, string[] ScoredUsageKeys,
    double Nominal, JointInterval TruthInterval, double WorstGain, double BestGain);

internal sealed record ClaudeScore(string Id, string Stream, string Regime, string Window, string ForecastId,
    string TargetKey, string TruthKey, JointInterval TruthInterval, string[] UsageKeys, string Horizon,
    DateTimeOffset At, DateTimeOffset End, DateTimeOffset ScoredAt, DateTimeOffset RecordedAt,
    double Points, decimal Units, long Tokens, double Hours, double? Ratio, double? SignedError,
    double? TokenError, double? HourError, string Outcome, ClaudePair[] Pairs, string? RuleIdentity,
    string EndKey, string[] WatermarkKeys, string[] ClosureKeys, string ActualBasis,
    IReadOnlyDictionary<string, double> TargetVector, double? JointPoints, double? CardPoints,
    JointInterval? Prediction, string CardStatus, JointInterval? CardProjection) : IClaudeRecord
{
    public DateTimeOffset ActualFrom => At;
    public DateTimeOffset ActualTo => End;
    public DateTimeOffset TargetAt => End;
    public bool Hit => Outcome == "hit";
}

internal sealed record ClaudeCalibrationEvent(string Id, string Stream, string Regime, string Window,
    DateTimeOffset At, string Model, string Tier, string State, string RuleIdentity, string RuleVersion,
    double? OldK, double? NewK, DateTimeOffset EffectiveAt, string[] SpanKeys, string[] ScoreKeys,
    string? Revokes, PromotionEvidence? Evidence, string[] SourceKeys) : IClaudeRecord
{
    // Separate from rule approval. Older receipts have only RuleIdentity,
    // Revokes and SourceKeys; they are still read by the eligibility fold.
    public ClaudeEligibilityChange? Eligibility { get; init; }
}

internal sealed record ClaudeAssessment(string Status, ClaudeScore? Score = null, ClaudeTargetSet? Settlement = null,
    ClaudeEndpoint? Terminal = null);
