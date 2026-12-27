namespace TokenScope.Core.Analytics.Joint;

/// <summary>Earliest/Latest are effective snapshot times, not collection or insertion times.</summary>
public sealed record JointReading(DateTimeOffset At, int Percent, string Source,
    double? PreciseLow = null, double? PreciseHigh = null, string? Family = null,
    string Rounding = "unknown", double? Step = null, DateTimeOffset? Earliest = null,
    DateTimeOffset? Latest = null, string Censor = "auto");

/// <summary>Event-time official value. Optional times bracket settlement of this one response.</summary>
public sealed record JointUsage(DateTimeOffset At, string Model, double Low, double High, long Tokens = 0,
    DateTimeOffset? Earliest = null, DateTimeOffset? Latest = null);

public sealed record JointGap(DateTimeOffset At, string Source, double Low = 0, double High = double.PositiveInfinity,
    DateTimeOffset? Earliest = null, DateTimeOffset? Latest = null);

/// <summary>ResetAt bounds the ledger. Only an evidenced Opening of [0,0] fixes a zero baseline.</summary>
public sealed record JointWindow(string Reference, IReadOnlyList<JointReading> Readings,
    IReadOnlyList<JointUsage> Usage, IReadOnlyList<DateTimeOffset> Gaps,
    TimeSpan MaxLag = default, DateTimeOffset? ResetAt = null, double PointSize = 1,
    JointInterval? Opening = null, IReadOnlyList<JointGap>? GapEvidence = null);

public readonly record struct JointInterval(double Low, double High)
{
    public JointInterval Reciprocal() => new(1 / High, 1 / Low);
}

public sealed record JointChangeEvidence(bool Corroborated = false, bool AlternativesExcluded = false,
    bool CapacityConfirmed = false);
public sealed record JointConstraint(string Segment, string Side, JointReading? Reading, IReadOnlyList<string> Models);
public sealed record JointChange(string Kind, JointInterval? Alpha, IReadOnlyList<JointConstraint> Conflict,
    IReadOnlyList<string> Models, JointProof? Proof = null);

public sealed record JointTarget(JointInterval? Interval, double? Value, double? RelativeError,
    string Status, string PointStatus, IReadOnlyList<string> Models, JointProof? Proof = null)
{
    internal static JointTarget Missing(string status) => new(null, null, null, status, status, []);

    internal static JointTarget Create(Projection range, string[] names,
        bool reciprocal = false, double multiplier = 1, bool combined = false)
    {
        if (multiplier < 0 || !double.IsFinite(multiplier)) throw new ArgumentOutOfRangeException(nameof(multiplier));
        if (reciprocal && range.High is { Sign: 0 })
            return new(new(double.PositiveInfinity, double.PositiveInfinity), null, null,
                "unbounded", "bound_only", names);
        var p = reciprocal ? range.Inverse() : range;
        var factor = Q.From(multiplier);
        if (factor.Sign == 0) p = new(0, 0);
        else p = new(p.Low * factor, p.High * factor, p.Ray);
        var bounds = p.Bounds;
        if (!p.PositiveFinite || !double.IsFinite(bounds.High) || bounds.Low == 0)
            return new(bounds, null, null, p.High is { Sign: 0 } ? "zero" :
                !double.IsFinite(bounds.High) ? "unbounded" : "zero_lower", "bound_only", names, p.Ray);
        var l = p.Low;
        var h = p.High!.Value;
        return new(bounds, (2 * l * h / (l + h)).ToDouble(), ((h - l) / (h + l)).ToDouble(),
            combined ? "combined_only" : l.CompareTo(h) == 0 ? "identified" : "bounded", "compromise", names);
    }
}

public sealed record JointModel(JointTarget CoefficientTarget, JointTarget UnitsTarget,
    JointInterval? Ratio, JointTarget? TokensTarget, double ShareRange, int ConstraintCount)
{
    public string Status => CoefficientTarget.Status;
    public JointInterval Coefficient => CoefficientTarget.Interval!.Value;
    public JointInterval UnitsPerPoint => UnitsTarget.Interval!.Value;
    public JointInterval? TokensPerPoint => TokensTarget?.Interval;
}

public sealed class JointFit
{
    private readonly Region _region;
    private readonly Region? _card;
    private readonly string[] _names;

    internal JointFit(Region region, string[] names, Region? card = null)
    {
        _region = region;
        _card = card;
        _names = names;
        ConstraintCount = region.Rows.Count(row => row.Source is not null);
        VariableCount = region.Size;
    }

    public string Status { get; internal init; } = "unresolved";
    public bool IsFeasible => Status == "optimal";
    public bool HasJump { get; internal init; }
    public string CardStatus { get; internal init; } = "unresolved";
    public bool CardCompatible => CardStatus == "compatible";
    public string ReferenceStatus { get; internal init; } = "unresolved";
    public int ConstraintCount { get; }
    public int VariableCount { get; }
    public int ReadingCount { get; internal init; }
    public IReadOnlyDictionary<string, JointModel> Models { get; internal init; } = new Dictionary<string, JointModel>();
    public IReadOnlyDictionary<string, JointInterval> RatioBounds { get; internal init; } = new Dictionary<string, JointInterval>();
    public IReadOnlyDictionary<string, JointInterval> DirectionBounds { get; internal init; } = new Dictionary<string, JointInterval>();
    public IReadOnlyList<JointInterval> ScaleBounds { get; internal init; } = [];
    public IReadOnlyList<JointConstraint> Conflict { get; internal init; } = [];
    public JointProof? Proof { get; internal init; }

    public JointInterval Combination(IReadOnlyDictionary<string, double> composition) =>
        Project(composition).Interval ?? throw new InvalidOperationException("No certified interval.");

    public JointTarget Project(IReadOnlyDictionary<string, double> composition,
        bool reciprocal = false, double multiplier = 1) =>
        Query(_region, composition, reciprocal, multiplier);

    public JointTarget CardProject(IReadOnlyDictionary<string, double> composition,
        bool reciprocal = false, double multiplier = 1) =>
        Query(_card, composition, reciprocal, multiplier);

    private JointTarget Query(Region? region, IReadOnlyDictionary<string, double> composition,
        bool reciprocal, double multiplier)
    {
        if (!IsFeasible) return JointTarget.Missing(Status);
        if (region is null) return JointTarget.Missing(CardStatus == "incompatible" ? "infeasible" : "unresolved");
        var a = new Q[region.Size];
        foreach (var (name, value) in composition)
        {
            var i = Array.IndexOf(_names, name);
            if (i < 0 || value < 0 || !double.IsFinite(value))
                throw new ArgumentException("Expected known models and nonnegative values.", nameof(composition));
            a[i] = Q.From(value);
        }
        var names = _names.Where((_, i) => a[i].Sign > 0).ToArray();
        var combined = region == _region && names.Length > 1 &&
            names.Any(m => Models[m].CoefficientTarget.PointStatus == "bound_only");
        var range = region.Range(a);
        return range is null ? JointTarget.Missing("unresolved") :
            JointTarget.Create(range, names, reciprocal, multiplier, combined);
    }
}
