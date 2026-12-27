using System.Text.Json.Serialization;
using TokenScope.Core.Analytics.Joint;

namespace TokenScope.Core.Domain;

// A bound without a finite minimax point is not an Estimate. Only these
// sanitized DTOs cross the API boundary; the LP itself may contain infinity.
internal sealed record JointBounds(double? Low, double? High);
internal sealed record JointValue(string Status, string PointStatus, double? Low, double? High,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RelativeError,
    IReadOnlyList<string> Models, IReadOnlyList<string> SourceKeys, string Detail);

internal sealed record JointSource(string Key, DateTimeOffset From, DateTimeOffset To,
    int Readings, int Responses, string PriceVersion, string Clock);
internal sealed record JointConflictRow(string Segment, string Side, DateTimeOffset? At,
    IReadOnlyList<string> Models, IReadOnlyList<string> SourceKeys);

internal sealed record JointModelView(string Identification, object Coefficient, object Ratio,
    object UnitsPerPoint, JointModelTargets Targets, JointModelTargets Card, int ConstraintCount,
    double ShareRange, string Detail);
internal sealed record JointModelTargets(object TokensPerPoint, object RemainingTokens, object HoursAtCurrentThroughput);
internal sealed record JointMixTargets(object Coefficient, object UnitsPerPoint, object TokensPerPoint,
    object RemainingTokens, object Hours60m, object Hours24h);
internal sealed record JointRulerView(string Status, string Method, string Reference, string ReferenceStatus,
    string CardStatus, JointMixTargets Targets, JointMixTargets Card, IReadOnlyDictionary<string, double> Composition,
    JointSource[] Sources, int ConstraintCount, int GapCount, int ClockConflicts, int LagObservations,
    object MaxLagSeconds, JointConflictRow[] Conflict, string Detail);

// Numerical replay only; no source path, thread, request or native account ID.
// A null upper cost represents an unknown card with no finite upper price.
internal sealed record FrozenUsage(DateTimeOffset At, string Model, double Low, double? High,
    long Tokens, DateTimeOffset Earliest, DateTimeOffset Latest);
internal sealed record FrozenMeter(JointSource Source, JointReading[] Readings,
    FrozenUsage[] Usage, DateTimeOffset[] Gaps, bool ZeroOpening, int ClockConflicts,
    int LagCount, double? LagMax, double? LagP95, DateTimeOffset? DeltaAfter = null)
{
    public JointWindow Expand(string reference) => new(reference, Readings,
        Usage.Select(u => new JointUsage(u.At, u.Model, u.Low, u.High ?? double.PositiveInfinity,
            u.Tokens, u.Earliest, u.Latest)).ToArray(), Gaps,
        // Capture has already assigned each response by settlement bracket.
        // Source.From is a regime cut, not necessarily the physical opening:
        // filtering by occurrence again would drop an earlier pending debit.
        ResetAt: Usage.Aggregate(Source.From, (t, u) => u.At < t ? u.At : t),
        Opening: ZeroOpening ? new JointInterval(0, 0) : null);
}

internal sealed record JointScore(string Status, string PointStatus, double? Low, double? High,
    double? Value, double? RelativeError, string Outcome);
