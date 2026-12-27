using System.Text.Json.Serialization;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode.Forecast;

// Local calibration surface only. This graph is NOT an HTTP response.
internal sealed record ClaudePoolId(string AccountKey, string OrgKey, string Plan, string Regime,
    string LimitKind, string? Scope, int WindowMinutes, string LimitId, string WindowKey,
    DateTimeOffset Start, DateTimeOffset Reset, string[] Members)
{
    public string Provider => "claude";
    public string StreamKey => $"{Provider}:{AccountKey}.{OrgKey}:{Plan}:{LimitId}:{WindowMinutes}";
}

internal sealed record ClaudeChargeBranch(string Id, string Payment, string[]? BilledLimits,
    DateTimeOffset Earliest, DateTimeOffset Latest, bool Applies,
    DateTimeOffset? FromAt, DateTimeOffset? To, bool InvalidClock = false);
internal sealed record ClaudeDebit(string Key, DateTimeOffset At, DateTimeOffset RecordedAt,
    DateTimeOffset VisibleAt, long? FactRevision, long? DecisionRevision, string Model, string Tier,
    string Column, ClaudeTokenParts Parts, bool Subagent, string? PriceVersion, decimal? Units,
    string Route, bool Required, ClaudeChargeBranch[] Branches)
{
    public bool Possible => Branches.Any(b => b.Applies);
    public bool Confirmed => Required && Units.HasValue && !Branches.Any(b => b.InvalidClock);
    public bool SettledBy(DateTimeOffset at) => Required && Branches.All(b => b.To <= at && !b.InvalidClock);
    public bool MaySettleBy(DateTimeOffset at) => Branches.Any(b => b.Applies && b.FromAt <= at);
    public ClaudeRateFact? Price { get; init; }
    public string? DecisionRule { get; init; }
    public DateTimeOffset? DecisionRecordedAt { get; init; }
    public string? OwnerKey { get; init; }
}

internal sealed record ClaudeEndpoint(string Key, string FrameKey, DateTimeOffset At, DateTimeOffset EffectiveAt,
    DateTimeOffset VisibleAt, double Used, double Low, double High, double Capacity, double Factor,
    JointReading Reading, bool Censored, bool Exact, bool Active, bool Exhausted,
    bool Proven, string[] WatermarkKeys, string[] ClosureKeys)
{
    public bool Closed => ClosureKeys.Length != 0;
    public long? Revision { get; init; }
}

internal sealed record ClaudeGap(string Key, string Kind, DateTimeOffset Earliest, DateTimeOffset Latest,
    bool OpenLower = false, double? Points = null);
internal sealed record ClaudeReportPair(string StartKey, string EndKey, DateTimeOffset From, DateTimeOffset To,
    double Points, double Error, decimal Units, long Tokens, string[] UsageKeys, string[] GapKeys);
internal sealed record ClaudeSegment(string SourceKey, string[] ReadingKeys, string[] UsageKeys, string[] GapKeys,
    JointWindow Window, IReadOnlyDictionary<string, double> Normalization, string? RestartKey)
{
    public JointFit Solve() => JointEstimator.Solve([Window], Normalization);
}

internal sealed record ClaudeTargetSet(string[] Necessary, string[] Possible, string[] Pending,
    string[] Contamination, ClaudeDebit[] Calls, IReadOnlyDictionary<string, double> Vector)
{
    public bool Exact => Pending.Length == 0 && Contamination.Length == 0;
    public bool Scorable => Exact && Calls.Length != 0 && Calls.All(x => x.Confirmed);
}

// Same values shown by the forecast, null when there is no finite display centre.
internal sealed record ClaudeFrozenModel(string Model, string Tier, string Scenario, double? UnitsPerMillionTokens,
    Estimate? TokensPerPoint, Estimate? RemainingTokens, Estimate? Hours);
internal sealed record ClaudeFrozenDisplay(double? UnitsPerHour, double? TokensPerHour, Estimate? UnitsPerPoint,
    Estimate? TokensPerPoint, Estimate? RemainingTokens, Estimate? Hours, ClaudeFrozenModel[] Models);
internal sealed record ClaudePrefix(string[] ReadingKeys, string[] UsageKeys, string[] SettledKeys, string Basis);
internal sealed record ClaudePoolSlice(ClaudePoolId Id, DateTimeOffset T, DateTimeOffset K, bool Live,
    string Phase, string SourceKey, ClaudeEndpoint[] Readings, ClaudeDebit[] Calls, ClaudeGap[] Gaps,
    ClaudeReportPair[] Pairs, ClaudeSegment[] Segments, ClaudeMeterEvidence[] Evidence, Estimate? ReportRuler)
{
    public string WindowKey => Id.WindowKey;
    public ClaudeSegment? Current => Segments.LastOrDefault();
    public bool IsClosed => T >= Id.Reset;
    public string MethodVersion => ClaudeForecastRun.Method;
    public ClaudeFrozenDisplay? Display { get; init; }
    public bool ReportConditional { get; init; }
    [JsonIgnore] public JointFit? Fit { get; init; }

    public ClaudeTargetSet Settlement(DateTimeOffset after, DateTimeOffset through)
    {
        var necessary = new List<ClaudeDebit>();
        var possible = new List<string>();
        var pending = new List<string>();
        foreach (var x in Calls)
        {
            if (!x.Branches.Any(b => b.Applies && b.To > after && b.FromAt <= through)) continue;
            possible.Add(x.Key);
            if (x.Required && x.Branches.All(b => b.Applies && !b.InvalidClock && b.FromAt > after && b.To <= through))
                necessary.Add(x);
            else pending.Add(x.Key);
        }
        var contamination = Gaps.Where(g => g.Latest > after &&
            (g.OpenLower ? g.Earliest < through : g.Earliest <= through)).Select(g => g.Key).ToArray();
        var vector = necessary.Where(x => x.Units.HasValue).GroupBy(x => x.Column)
            .ToDictionary(g => g.Key, g => (double)g.Sum(x => x.Units!.Value), StringComparer.Ordinal);
        return new(necessary.Select(x => x.Key).ToArray(), possible.ToArray(), pending.ToArray(),
            contamination, necessary.ToArray(), vector);
    }

    public ClaudePrefix? Prefix(DateTimeOffset cutoff, IReadOnlyList<string> readingKeys)
    {
        var index = Readings.ToDictionary(r => r.Key, StringComparer.Ordinal);
        if (readingKeys.Any(k => !index.ContainsKey(k))) return null;
        var frozen = readingKeys.Select(k => index[k]).ToArray();
        var rows = Calls.Where(x => x.At <= cutoff && x.Possible && (x.Required || x.MaySettleBy(cutoff))).ToArray();
        foreach (var call in rows)
        {
            foreach (var r in frozen)
            {
                var lo = r.Reading.Earliest ?? r.At;
                var hi = r.Reading.Latest ?? r.At;
                // Compare the contribution at this endpoint, not different clocks that
                // are equally irrelevant because they all settle after this endpoint.
                if (call.Branches.Select(b => (b.Applies && b.FromAt <= hi, b.Applies && b.To <= lo))
                    .Distinct().Skip(1).Any()) return null;
            }
        }
        // Semantic identity, not just a revision number. A redundant copy must not change a frozen prefix.
        var basis = System.Text.Json.JsonSerializer.Serialize(new
        {
            levels = frozen.Select(r => new { r.Key, r.Reading, r.Capacity, r.Active, r.Exhausted }),
            rows = rows.Select(x => new
            {
                x.Key, x.At, x.PriceVersion, x.Route, x.Model, x.Tier, x.Parts, x.Units,
                relation = frozen.Select(r => new[] {
                    x.MaySettleBy(r.Reading.Latest ?? r.At),
                    x.SettledBy(r.Reading.Earliest ?? r.At) })
            }),
            gaps = Gaps.Where(g => g.Earliest < cutoff || (!g.OpenLower && g.Earliest == cutoff))
        });
        return new(readingKeys.ToArray(), rows.Select(x => x.Key).ToArray(),
            rows.Where(x => x.SettledBy(cutoff)).Select(x => x.Key).ToArray(), basis);
    }
}
