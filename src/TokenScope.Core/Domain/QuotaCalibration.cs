using System.Text.Json.Serialization;

namespace TokenScope.Core.Domain;

// Numeric observations and derived prices only. No thread, request, title
// or provider credential is stored in the calibration journal.
internal sealed record MeterPart(string Model, string Tier, long Tokens, double Units);

// recorded_at is storage metadata, never part of the immutable JSON or a
// replay's simulated visibility. event_at keeps its original physical meaning.
internal interface ICalibrationEntry
{
    DateTimeOffset? RecordedAt { get; set; }
    DateTimeOffset VisibleAt { get; }
}

internal sealed record CalibrationSpan(
    string Id, string Stream, string Regime, string Window, string Kind, string Account,
    string Plan, string Limit, DateTimeOffset Reset, DateTimeOffset Start, DateTimeOffset End,
    double Before, double After, double Points, double Units, Estimate? Bounds, MeterPart[] Parts,
    string[] Quality, string PriceVersion,
    Dictionary<string, double[]>? Composition = null, int Runs = 1, int Calls = 0, FrozenMeter? Meter = null) : ICalibrationEntry
{
    public DateTimeOffset? AvailableAt { get; init; }
    public decimal? CardUnits { get; init; }
    [JsonIgnore] public DateTimeOffset? RecordedAt { get; set; }
    [JsonIgnore] public DateTimeOffset VisibleAt => CalibrationArchive.Latest(End, AvailableAt, RecordedAt);
}

internal sealed record ModelProjection(string Model, double CostPerToken, Estimate PerPoint,
    Estimate Remaining, Estimate? Hours);

internal sealed record FrozenProjection(
    string Id, string Stream, string Regime, string Window, DateTimeOffset At,
    double Used, string Trigger, string Basis, Estimate? UnitsPerPoint, Estimate? RemainingUnits,
    Estimate? TokensPerPoint, Estimate? RemainingTokens, Estimate? Hours,
    double? UnitsPerHour, double? TokensPerHour, double Points, Dictionary<string, double> PrefixUnits,
    ModelProjection[] Models, FrozenMeter? Meter = null) : ICalibrationEntry
{
    // At is the effective crossing, not necessarily the time this forecast was issued.
    public DateTimeOffset? AvailableAt { get; init; }
    public DateTimeOffset? IssuedAt { get; init; }
    public string? Family { get; init; }
    public string? Rounding { get; init; }
    public double Step { get; init; } = 1;
    public string? PriceVersion { get; init; }
    public FrozenCardBand? NextBand { get; init; }
    public FrozenCardBand? TailBand { get; init; }
    public FrozenMeter[]? PriorMeters { get; init; }
    [JsonIgnore] public DateTimeOffset? RecordedAt { get; set; }
    [JsonIgnore] public DateTimeOffset VisibleAt => CalibrationArchive.Latest(At, IssuedAt, AvailableAt, RecordedAt);
}

// Retain the two physical quotients before binary division. Empirical
// endpoints without a physical quotient keep their actual displayed value.
internal sealed record FrozenCardEdge(decimal Units, decimal Points);
internal sealed record FrozenCardBand(FrozenCardEdge? Low, FrozenCardEdge? High);

internal sealed record PairedError(string Model, double Card, double Candidate, double Resolution,
    double K = 1, double Low = 1, double High = 1);
internal sealed record PendingDebit(DateTimeOffset At, long Tokens, int Count);
internal sealed record TargetDispute(string Reason, DateTimeOffset KnownAt,
    PendingDebit[] Unresolved, long ObservedTokens);
internal sealed record DebitWitness(DateTimeOffset At, long Tokens, DateTimeOffset Seen,
    DateTimeOffset? Earliest, DateTimeOffset? Latest, bool Outside, double? Units);

internal interface ICalibrationRevision : ICalibrationEntry
{
    int Revision { get; }
}

// Evidence belongs to an issued forecast and a physical endpoint, not a
// particular horizon. Null witnesses mean pending; no numeric vote is implied.
// A legacy meter may corroborate only a previously graded total, without
// individual witnesses. MeterAt identifies that version of the closed window.
internal sealed record TargetRecord(string Id, string Stream, string Regime, string Window,
    string ForecastId, DateTimeOffset End, int Revision, TargetDispute Dispute,
    DebitWitness[]? Witnesses, DateTimeOffset KnownAt, DateTimeOffset ObservedAt,
    DateTimeOffset? MeterAt = null) : ICalibrationRevision
{
    [JsonIgnore] public DateTimeOffset? RecordedAt { get; set; }
    [JsonIgnore] public DateTimeOffset VisibleAt => CalibrationArchive.Latest(End, KnownAt, ObservedAt, RecordedAt);
}

internal sealed record ForwardScore(
    string Id, string Stream, string Regime, string Window, string Horizon, DateTimeOffset At,
    DateTimeOffset End, double Points, double Units, long Tokens, double Hours,
    double Ratio, double SignedError, double? TokenError, double? HourError, bool Hit, PairedError[] Pairs) : ICalibrationRevision
{
    // Stable Id = frozen prediction + horizon. Zero is the immutable
    // first assessment. Later assessments append to the same SQL chain.
    public int Revision { get; init; }
    // With a withdrawal the carried numeric fields describe the last
    // assessment, not a new numeric observation. Do not use it as a vote.
    public TargetDispute? Withdrawal { get; init; }
    public string Outcome { get; init; } = "unresolved";
    public Dictionary<string, double> FutureUnits { get; init; } = [];
    public Dictionary<string, long> FutureTokens { get; init; } = [];
    public JointScore? Joint { get; init; }
    public double ActualLow { get; init; }
    public double? ActualHigh { get; init; }
    public DateTimeOffset? TargetAvailableAt { get; init; }
    public DateTimeOffset? MaturedAt { get; init; }
    [JsonIgnore] public DateTimeOffset? RecordedAt { get; set; }
    [JsonIgnore] public DateTimeOffset VisibleAt => CalibrationArchive.Latest(End, TargetAvailableAt, MaturedAt, RecordedAt);
}

internal sealed record PromotionEvidence(string ModelId, double K, double Low, double High,
    int Blocks, int Windows, int Pairs, double CardMape, double CandidateMape, double Gain,
    double QuantizationFloor, double PracticalFloor, double GainLow90, double GainHigh90,
    int PairWins, int PairLosses, double PairSignP, int WindowWins, int WindowLosses, double WindowSignP,
    string Status, string StatusText);
internal sealed record PromotionEvent(string Id, string Stream, string Regime, string Window,
    DateTimeOffset At, string Model, string State, PromotionEvidence Evidence) : ICalibrationEntry
{
    [JsonIgnore] public DateTimeOffset? RecordedAt { get; set; }
    [JsonIgnore] public DateTimeOffset VisibleAt => RecordedAt > At ? RecordedAt.Value : At;
}
internal sealed record CalibrationTrend(DateTimeOffset ResetsAt, object PointsMape, object TokenMape,
    object HoursMape, object SignedError, Coverage Next10, Coverage ToWindowEnd);
internal sealed record CalendarDrift(string State, int WindowsChecked, string Direction, string Detail);
internal sealed record ForecastQuality(string RegimeId, string MethodVersion, int ClosedWindows,
    string Source, CalibrationTrend[] Trend, Coverage Next10, Coverage ToWindowEnd,
    PromotionEvidence[] Promoted, PromotionEvidence[] Candidates, CalendarDrift Drift)
{
    public string ScoringClock { get; init; } = "event_replay";
    public int RevisedTargets { get; init; }
    public int WithdrawnTargets { get; init; }
}

internal sealed class CalibrationArchive
{
    public const string Version = "codex-joint-c3";
    public bool Live { get; init; }
    public string ScoringClock => Live ? "live" : "event_replay";
    internal static DateTimeOffset Latest(DateTimeOffset at, DateTimeOffset? a, DateTimeOffset? b,
        DateTimeOffset? c = null)
    {
        if (a > at) at = a.Value;
        if (b > at) at = b.Value;
        return c > at ? c.Value : at;
    }
    public Dictionary<string, CalibrationSpan> Spans { get; } = [];
    public Dictionary<string, FrozenProjection> Journal { get; } = [];
    public Dictionary<string, ForwardScore> Scores { get; } = [];
    public Dictionary<string, PromotionEvent> Events { get; } = [];
    public Dictionary<string, TargetRecord> Targets { get; } = [];
    public HashSet<string> Pending { get; } = [];
    public TimeSpan ResetTolerance { get; set; } = TimeSpan.FromSeconds(180);
    private readonly Dictionary<string, List<CalibrationSpan>> _predecessors = [];
    private readonly Dictionary<string, List<ICalibrationRevision>> _history = [];
    private readonly List<(string Id, ICalibrationEntry Row)> _pendingHistory = [];

    // For a single record key only, revisions form an explicit supersedes
    // chain. A correction ending later cannot hide the predecessor at an
    // earlier forecast origin in the same replay.
    public void RetainSpanRevision(string id, CalibrationSpan next)
    {
        if (!Spans.TryGetValue(id, out var old) || old.VisibleAt >= next.VisibleAt &&
            !(Live && old.Kind == "window" && old.RecordedAt.HasValue)) return;
        if (!_predecessors.TryGetValue(id, out var chain)) _predecessors[id] = chain = [];
        chain.Add(old);
    }

    public IEnumerable<CalibrationSpan> SpansAt(DateTimeOffset through)
    {
        foreach (var (id, current) in Spans)
        {
            if (current.VisibleAt <= through) yield return current;
            else if (_predecessors.TryGetValue(id, out var chain) &&
                     chain.FindLast(s => s.VisibleAt <= through) is { } visible) yield return visible;
        }
    }

    // Earlier C3 archives can carry an unresolved occurrence only in a
    // previous closed meter, even if its replacement has the same event clock.
    public IEnumerable<CalibrationSpan> SpanVersions(string id)
    {
        if (_predecessors.TryGetValue(id, out var history))
            foreach (var row in history) yield return row;
        if (Spans.TryGetValue(id, out var current)) yield return current;
    }

    private T? At<T>(Dictionary<string, T> rows, string id, DateTimeOffset through)
        where T : class, ICalibrationRevision
    {
        if (!rows.TryGetValue(id, out var row)) return null;
        if (row.VisibleAt <= through) return row;
        return _history.GetValueOrDefault(id)?.FindLast(s => s.VisibleAt <= through) as T;
    }

    public ForwardScore? ScoreAt(string id, DateTimeOffset through) => At(Scores, id, through);
    public TargetRecord? TargetAt(string id, DateTimeOffset through) => At(Targets, id, through);

    public DateTimeOffset[] TrainingChanges(string stream, DateTimeOffset start, DateTimeOffset end) =>
        Spans.Values.Concat(_predecessors.Values.SelectMany(rows => rows))
            .Where(s => s.Stream == stream && s.Kind == "window" && s.End <= start &&
                s.VisibleAt > start && s.VisibleAt <= end)
            .Select(s => s.VisibleAt).Distinct().Order().ToArray();

    public void Restore<T>(Dictionary<string, T> target, string id, T row) where T : ICalibrationEntry
    {
        if (row is CalibrationSpan span) RetainSpanRevision(id, span);
        if (row is ICalibrationRevision next && target.TryGetValue(id, out var prior) && prior is ICalibrationRevision old)
        {
            if (next.Revision <= old.Revision) return;
            if (!_history.TryGetValue(id, out var chain)) _history[id] = chain = [];
            chain.Add(old);
        }
        target[id] = row;
    }

    public void Remember<T>(Dictionary<string, T> target, string id, T row) where T : ICalibrationEntry
    {
        // A cold reconstruction can discover two versions before its first
        // transaction. Write their evidence in order, not just the final map.
        if (Pending.Contains(id) && target.TryGetValue(id, out var previous) &&
            (row is ICalibrationRevision || row is CalibrationSpan && previous.VisibleAt < row.VisibleAt))
            _pendingHistory.Add((id, previous));
        Restore(target, id, row);
        Pending.Add(id);
    }

    public IEnumerable<KeyValuePair<string, T>> PendingRows<T>(Dictionary<string, T> rows)
    {
        foreach (var (id, row) in _pendingHistory)
            if (row is T prior) yield return new(id, prior);
        foreach (var entry in rows)
            if (Pending.Contains(entry.Key)) yield return entry;
    }

    public void Committed()
    {
        _pendingHistory.Clear();
        Pending.Clear();
    }
}
