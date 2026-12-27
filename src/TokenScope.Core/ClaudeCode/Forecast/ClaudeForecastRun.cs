using System.Text.Json.Serialization;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal interface IClaudeForecastEngine
{
    ClaudeForecastRun Evaluate(ClaudeForecastInput input, CancellationToken cancellationToken = default);
}

internal sealed record ClaudeTrend(DateTimeOffset ResetsAt, object PointsMape, object TokenMape, object HoursMape,
    object SignedError, Coverage Next10, Coverage ToWindowEnd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WindowKey = null);
internal sealed record ClaudeForecastQuality(string RegimeId, string MethodVersion, int ClosedWindows,
    string Source, ClaudeTrend[] Trend, Coverage Next10, Coverage ToWindowEnd, PromotionEvidence[] Promoted,
    PromotionEvidence[] Candidates, CalendarDrift Drift,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Borrowed = null);
internal sealed record ClaudeQualityUpdate(ClaudeForecastQuality Quality, object? Validation = null);

internal sealed record ClaudeForecastRun(ClaudeForecastEnvelope Envelope,
    [property: JsonIgnore] IReadOnlyList<ClaudePoolSlice> Pools)
{
    public const string Method = "claude-joint-c1-v036";

    // Quality is attached after calibration has seen this exact immutable set of slices.
    public ClaudeForecastRun WithQuality(IReadOnlyDictionary<string, ClaudeQualityUpdate> byWindow)
    {
        var accounts = Envelope.Accounts.Select(a =>
        {
            if (a.Binding.WindowKey is not { } key || !byWindow.TryGetValue(key, out var update)
                || update.Quality.MethodVersion != Method || update.Quality.RegimeId != a.Account.Regime) return a;
            return a with { Quality = update.Quality, Validation = update.Validation ?? a.Validation,
                Ruler = a.Ruler with { RangeCoverage = update.Quality.Next10 } };
        }).ToArray();
        return this with { Envelope = Envelope with { Accounts = accounts } };
    }
}

internal sealed record ClaudeForecastEnvelope(DateTimeOffset GeneratedAt, DateTimeOffset RecordedThrough,
    string Mode, IReadOnlyList<ClaudeForecastAccount> Accounts, IReadOnlyDictionary<string, object> Bridges)
{
    public int SchemaVersion => 2;
    public string Provider => "claude";
    public string MethodVersion => ClaudeForecastRun.Method;
}
internal sealed record ClaudeForecastIdentity(string Scope, string[] Aliases, string AccountKey,
    string OrgKey, string? Plan, string? RateLimitTier, string? Regime, string? LimitId, string? Evidence);
internal sealed record ClaudeForecastBinding(string? WindowKey, string State, string? ResolvedWindowKey,
    string[] CandidateWindowKeys, string Metric, string Plan, string Tier, string Basis,
    object HoursToExhaustion, string ResetOrder)
{
    public IReadOnlyDictionary<string, ClaudeForecastBinding>? ByMetric { get; init; }
    public IReadOnlyDictionary<string, string?>? ByModel { get; init; }
}
internal sealed record ClaudeForecastRuler(
    string? WindowKey, object UnitsPerPoint, object PairedUnits, object PairedPoints, object PairedTokens,
    object Joint, string Basis, string BasisText, Coverage RangeCoverage)
{
    public string[] SourceKeys { get; init; } = [];
    public string? RouteAssumption { get; init; }
    public object? ReportRange { get; init; }
    public object? PairedFrom { get; init; }
    public object? PairedTo { get; init; }
    public PairedTokens[] PairedTokensByModel { get; init; } = [];
    public object? OpeningOffsetUnits { get; init; }
    public object? OpenTailUnits { get; init; }
    public object? KnownOpeningOffsetUnits { get; init; }
    public object? KnownOpenTailUnits { get; init; }
    public object? OpenTailUnpricedTokens { get; init; }
    public object[] ExcludedSpans { get; init; } = [];
    public object? ExternalPoints { get; init; }
    public object? ByModel { get; init; }
    public bool ChangeCandidate { get; init; }
    public object? Change { get; init; }
    public string RangeMethod { get; init; } = "quantization";
}

internal sealed record ClaudeForecastAccount(DateTimeOffset GeneratedAt, DateTimeOffset RecordedThrough, string Mode,
    ClaudeForecastIdentity Account, IReadOnlyList<object> Windows, ClaudeForecastBinding Binding, object Window,
    ClaudeForecastRuler Ruler, IReadOnlyList<object> RulerHistory, IReadOnlyList<object> Models, object Pace,
    object Validation, ClaudeForecastQuality Quality, object Credits, object KeepWarm, object ExternalUsage, object Diagnostics)
{
    public int SchemaVersion => 2;
    public string Provider => "claude";
    public string MethodVersion => ClaudeForecastRun.Method;
    public object? RouteSupport { get; init; }
}
