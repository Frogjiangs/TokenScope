using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

internal static class QuotaChangeScenarioSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private static ForecastReading Read(int minute, double y, string source = "old") =>
        new(Start.AddMinutes(minute), Start.AddMinutes(minute), Start.AddDays(7), y, "codex_rollout",
            Session: source);
    private static ForecastCall Call(int minute, long tokens = 2_000_000) =>
        new(Start.AddMinutes(minute), "gpt-6.2-sol", "standard", tokens, 0, 0, 0, tokens);
    private static ForecastInput Prefix(int high) => new(
        Enumerable.Range(0, high + 1).Select(i => Read(i, i)).ToArray(),
        Enumerable.Range(1, high).Select(i => Call(i)).ToArray(), [], []);
    private static ForecastInput WithPolls(ForecastInput source) => source with
    {
        Readings = source.Readings.SelectMany(r => new[] { r,
            r with { Session = null, Source = "codex_app_server" } }).ToArray()
    };
    private static QuotaForecastV2 AsOf(ForecastInput input, int minute) =>
        QuotaForecastV2Service.Calculate(input, Start.AddMinutes(minute));
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    public static Task Drop()
    {
        var before = Prefix(24);
        var rolled = before with
        {
            Readings = [.. before.Readings, Read(25, 12, "new"), Read(26, 12, "new"),
                Read(27, 13, "new"), Read(28, 14, "new"), Read(29, 15, "new")],
            Calls = [.. before.Calls, Call(25, 100_000), Call(27, 200_000), Call(28, 4_000_000), Call(29, 4_000_000)]
        };
        var a = AsOf(rolled, 29);
        Require(a.Ruler.Change is { Basis: "H2", State: "conflict", Kind: "undetermined",
            From: Estimate { Value: 100 }, To: Estimate { Value: 200 } } &&
            a.Ruler.UnitsPerPoint is Estimate { Value: 100 } && a.RulerHistory.Count == 1 &&
            a.Quality.RegimeId.EndsWith(":initial", StringComparison.Ordinal),
            "An unfamiliar lower reading must produce a contrast, not a cut.");
        var alternative = a.Models.Single().Scenarios.Single(r => r.Id == "recent_scale");
        Require(alternative.TokensPerPoint is Estimate { Value: 4_000_000 } &&
            alternative.RemainingTokens is Estimate { Value: 340_000_000 } &&
            alternative.Hours is Estimate && a.Ruler.Change.Text.Contains("60 分钟") &&
            a.Ruler.Change.Text.Contains("24 小时"), "The optional scenario lost a model, horizon or units.");
        var recovered = AsOf(rolled with { Readings = [.. rolled.Readings, Read(30, 24)] }, 30);
        Require(recovered.Ruler.Change.State == "none" && recovered.Reversals.Count == 0,
            "Withdrawing an unconfirmed contrast invented a reversal.");

        var polled = WithPolls(rolled);
        Require(AsOf(polled, 25).Ruler.Change.State != "confirmed", "Same-time copies confirmed the drop.");
        var confirmed = AsOf(polled, 26);
        Require(confirmed.Ruler.Change is { State: "confirmed", At: { } at, To: Unavailable }
            && at == Start.AddMinutes(26), "Only a later poll can corroborate the observed fall.");
        Require(confirmed.Ruler.UnitsPerPoint is Unavailable &&
            confirmed.Models.Single().Scenarios.Any(x => x.Id == "recent_scale" && x.TokensPerPoint is Estimate),
            "A conditional carry silently became the ruler or was suppressed.");
        var partial = AsOf(polled, 27);
        Require(partial.Ruler.PairedPoints == 1 && partial.Ruler.UnitsPerPoint is Estimate { Value: 10 },
            "A single provisional interval was hidden by future crossings.");
        var b = AsOf(polled, 29);
        Require(b.Ruler.Change is { State: "confirmed", Basis: "H2", Kind: "undetermined",
            To: Estimate { Value: 200 } } && b.Ruler.UnitsPerPoint is Estimate { Value: 200 },
            "A left-censored first tick depressed the new integral or was misreported as a capacity change.");
        Require(b.Ruler.PairedPoints == 2 && b.Ruler.PairedUnits == 400 && b.Ruler.OpeningOffsetUnits == 15 &&
            b.Ruler.PairedTokens == 8_000_000 && b.Ruler.PairedTokensByModel.Single().Tokens == 8_000_000 &&
            b.Evidence.Aligned.ReportedTotalTokens == 8_000_000, "Token and unit numerators must share the two crossing endpoints.");
        var frozen = b.Calibration!.Journal.Values.Single(x => x.At == Start.AddMinutes(29));
        Require(frozen is { Points: 2, UnitsPerPoint.Value: 200 } && frozen.PrefixUnits.Values.Sum() == 400 &&
            b.Calibration.Journal.Values.Single(x => x.At == Start.AddMinutes(27)).UnitsPerPoint?.Value == 10,
            "The journal used a different pairing rule or refitted an earlier forecast.");
        var reset = polled with { Readings = [.. polled.Readings,
            Read(31, 0) with { Reset = Start.AddDays(14), Session = "next" }] };
        var archive = AsOf(reset, 31).Calibration!;
        var window = archive.Spans.Values.Single(x => x.Kind == "window" && x.Start == Start.AddMinutes(25));
        Require(window.Points == 2 && window.Units == 400 && window.Parts.Sum(p => p.Tokens) == 8_000_000,
            "Archival span tallies leaked the entry fragment.");
        return Task.CompletedTask;
    }

    public static Task CandidateAndFall()
    {
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        foreach (var earlierRise in new[] { false, true })
        {
            var high = earlierRise ? 35 : 30;
            var before = Prefix(high);
            before = before with
            {
                Readings = before.Readings.Select(r => r with { Account = "test-scope" }).ToArray(),
                Calls = before.Calls.Where(c => !earlierRise || c.At != Start.AddMinutes(2))
                    .Select(c => c.At <= Start.AddMinutes(high - 10) ? c :
                        c with { Input = 2_600_000, Tokens = 2_600_000 }).ToArray()
            };
            var alone = AsOf(before, high);
            Require(alone.Ruler.Change is { Level: "L2", Basis: "blocks", State: "candidate",
                    Boundary: null, L2Candidate: null } && alone.Ruler.ChangeCandidate is not null,
                "The two blocks should report a candidate without a fall.");

            var input = before with
            {
                Readings = [.. before.Readings, Low(1), Low(2), Low(3)],
                Calls = [.. before.Calls, Call(high + 1), Call(high + 2), Call(high + 3, 4_000_000)]
            };
            ForecastReading Low(int tick) =>
                Read(high + tick, high - 16 + tick, "new") with { Account = "test-scope" };

            var both = AsOf(input, high + 3);
            var fall = both.Ruler.Change;
            Require(fall is { Basis: "H2", State: "conflict", L2Candidate: not null, Boundary: not null } &&
                fall.Boundary.Old.RemainingPointsUpper is double upper && upper == 101 - high &&
                fall.Boundary.Low.RemainingPoints is Estimate low && low.Value == 113 - high &&
                both.Ruler.ChangeCandidate == alone.Ruler.ChangeCandidate &&
                System.Text.Json.JsonSerializer.Serialize(fall.L2Candidate, json) ==
                    System.Text.Json.JsonSerializer.Serialize(alone.Ruler.Change, json),
                "An unresolved fall must expose its own bounds and preserve the complete original L2 evidence.");

            var row = both.Models.Single();
            Require(row.Boundary is not null && row.Scenarios.Any(s => s.Id == "unchanged") &&
                row.Scenarios.Any(s => s.Id == "recent_scale") &&
                row.Scenarios.Single(s => s.Id == "l2_candidate_scale").TokensPerPoint ==
                    alone.Models.Single().Scenarios.Single(s => s.Id == "recent_scale").TokensPerPoint &&
                both.Ruler.UnitsPerPoint == alone.Ruler.UnitsPerPoint &&
                both.Ruler.PairedUnits == alone.Ruler.PairedUnits &&
                both.RulerHistory.Count == 1 && both.Reversals.Count == 0,
                "A display scenario changed the primary ruler or displaced the earlier trial.");
            Require(earlierRise
                ? fall.RelatedChange is { Basis: "H3", State: "undetermined", RelatedChange: null, L2Candidate: null } &&
                    fall.RelatedChange.At == Start.AddMinutes(2) && row.Scenarios.Any(s => s.Id == "capacity_drop")
                : fall.RelatedChange is null,
                "Only a separately evidenced earlier H3 may occupy relatedChange.");

            var confirmed = AsOf(WithPolls(input), high + 3);
            Require(confirmed.Ruler.Change is { Basis: "H2", State: "confirmed", L2Candidate: null, Boundary: null },
                "A later same-source H2 confirmation must retain the existing confirmed path.");
        }
        return Task.CompletedTask;
    }

    public static Task Rise()
    {
        var before = Prefix(33);
        var data = before with
        {
            Readings = [.. before.Readings, Read(34, 33), Read(814, 41, "new"), Read(815, 42, "new")],
            Calls = [.. before.Calls, Call(34, 100_000), Call(814, 100_000), Call(815)]
        };
        foreach (var input in new[] { data, WithPolls(data) })
        {
            var s = AsOf(input, 815);
            Require(s.Ruler.Change is { Basis: "H3", State: "undetermined", Kind: "undetermined",
                From: Estimate { Value: 100 }, To: Estimate, At: { } at } && at == Start.AddMinutes(814),
                "An endpoint response suppressed the unresolved jump.");
            Require(s.Ruler.PairedPoints == 42 && s.Ruler.PairedUnits == 3410 && s.Ruler.ExternalPoints == 0 &&
                s.Ruler.ExcludedSpans.Count == 0 && s.RulerHistory.Count == 1 &&
                s.Ruler.Change.Text.Contains("之间 0 次") && s.Ruler.Change.Text.Contains("同刻 1 次") &&
                s.Ruler.Change.Text.Contains("6.90") && s.Ruler.Change.Text.Contains("延后"),
                "A gap, delayed debit, or coincident duplicate was silently converted into external usage.");
            Require(s.Models.Single().Scenarios.Select(x => x.Id).SequenceEqual(["external", "capacity_drop"]),
                "Missing H3 conditional forecasts.");
        }
        var full = data with { Calls = [.. before.Calls, Call(34, 14_000_000), Call(814, 2_000_000), Call(815)] };
        Require(AsOf(full, 815).Ruler.Change.State == "none",
            "The last response was charged without counting the entire preceding plateau.");
        var zero = data with { Readings = [.. before.Readings, Read(814, 41), Read(815, 42), Read(816, 43),
            Read(817, 44), Read(818, 45)], Calls = [.. before.Calls, Call(815), Call(816), Call(817), Call(818)] };
        Require(AsOf(zero, 818).Ruler.Change.State == "undetermined",
            "Scale compatibility alone cannot prove external usage without a settlement watermark.");
        return Task.CompletedTask;
    }
}
