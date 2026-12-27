using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

internal static class CodexJointMeterSpecs
{
    private const string A = "gpt-6.2-sol";
    private const string B = "gpt-6.2-astra";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T00:00:00Z");

    private static void Check(bool yes, string text)
    {
        if (!yes) throw new InvalidOperationException(text);
    }

    public static Task Concurrent()
    {
        // Every interval has both releases. Only the proportions move.
        // In alternating minutes each consumes [100,200] or [200,100]
        // units, and the truth is beta=[.02,.05]. No labels by model.
        var calls = new List<ForecastCall>();
        var reads = new List<ForecastReading>();
        var used = 0;
        for (var i = 0; i <= 8; i++)
        {
            var time = Start.AddMinutes(i);
            if (i > 0)
            {
                var tokensA = i % 2 == 1 ? 2_000_000 : 4_000_000;
                var tokensB = i % 2 == 1 ? 1_000_000 : 500_000;
                calls.Add(new(time, A, "standard", tokensA, 0, 0, 0, tokensA, ChargeLatest: time));
                calls.Add(new(time, B, "standard", tokensB, 0, 0, 0, tokensB, ChargeLatest: time));
                used += i % 2 == 1 ? 12 : 9;
            }
            reads.Add(new(time, time, Start.AddDays(7), used, "codex_rollout",
                Earliest: time, Latest: time, VerifiedOpening: i == 0));
        }
        var result = QuotaForecastV2Service.Calculate(new(reads, calls, [], []), reads[^1].At);
        Check(result.Ruler.Joint is { Status: "optimal", CardStatus: "incompatible" },
            "An equal-cost scenario failed to separate from the mixed evidence.");
        foreach (var m in result.Models)
        {
            var truth = m.ModelId == A ? .02 : .05;
            var b = (JointValue)m.Joint!.Coefficient;
            Check(b.Low <= truth && b.High >= truth && b is { Value: > 0, PointStatus: "compromise" },
                "A known coefficient escaped its mixed interval.");
            var t = (JointValue)m.Joint.Targets.TokensPerPoint;
            var count = m.ModelId == A ? 1_000_000 : 100_000;
            Check(t.Low <= count && t.High >= count && t.Value is { } v &&
                Math.Abs(v - 2 * t.Low!.Value * t.High!.Value / (t.Low.Value + t.High.Value)) < 1e-6,
                "The user-visible objective did not get its own minimax point.");
        }

        var unclocked = new ForecastInput(reads.Select(r => r with { Earliest = null, Latest = null }).ToArray(),
            calls.Select(c => c with { ChargeLatest = null }).ToArray(), [], []);
        var open = QuotaForecastV2Service.Calculate(unclocked, reads[^1].At);
        var mix = (JointValue)open.Ruler.Joint!.Targets.TokensPerPoint;
        Check(mix is { PointStatus: "bound_only", Value: null, High: > 0 } && open.Ruler.UnitsPerPoint is Estimate,
            "An unverified clock created a measured point or removed the card scenario.");
        var text = JsonSerializer.Serialize(mix, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Check(!text.Contains("\"value\"") && !text.Contains("Infinity"), "An open target leaked a fake point.");
        var noData = QuotaForecastV2Service.Calculate(unclocked with { Readings = [] }, reads[^1].At);
        Check(noData.Ruler.Joint?.Status == "unresolved" &&
            noData.Models.All(m => m.Joint?.Coefficient is Unavailable), "No-meter targets became null.");
        return Task.CompletedTask;
    }

    public static Task Clocks()
    {
        var reset = Start.AddDays(7);
        ForecastReading Read(int minute, double value) => new(Start.AddMinutes(minute), Start.AddMinutes(minute),
            reset, value, "codex_rollout", Session: "session");
        var meter = new[] { Read(0, 0), Read(1, 2) with { ResponseLag = TimeSpan.FromSeconds(1) },
            Read(3, 1) with { Source = "codex_app_server", EffectiveAt = Start.AddSeconds(30) },
            Read(4, 1.5) with { Step = .1 }, Read(5, 4) with { ResponseLag = TimeSpan.FromSeconds(200) } };
        var windows = QuotaRuler.Split(meter, TimeSpan.Zero);
        var tokens = new ForecastCall(Start.AddSeconds(20), B, "unknown", 1_000_000, 0, 0, 0, 1_000_000);
        QuotaForecastV2Service.PriceWindows(windows, [tokens], "round", TimeSpan.Zero, []);
        var source = windows.Single().Meter;
        var before = source.Freeze("w", Start.AddMinutes(2));
        var all = source.Freeze("w", Start.AddMinutes(5));
        Check(before.Readings.Length == 2 && before.LagMax == 1 && before.Usage.Single().Latest == DateTimeOffset.MaxValue,
            "A late correction leaked backwards or a delay observation became a settlement deadline.");
        Check(all.Readings.Length == 5 && all.Readings[1].At == Start.AddSeconds(30) &&
            all.Readings.Select(x => x.Family).Distinct().Count() == 3 && all.LagMax == 200,
            "An older snapshot was dropped, or unlike quantizers shared an offset.");
        Check(all.Usage.Single() is { Low: 200, High: 1200 } && !all.ZeroOpening,
            "Unknown speed lost a possible tier or a nominal reset was mistaken for proof of zero.");
        var p = source.Freeze("w", Start.AddMinutes(2), clock: "p95");
        Check(p.LagP95 == 1 && p.Usage.Single().Latest == tokens.At.AddSeconds(1),
            "Sensitivity clocks must be frozen before seeing the future tail.");
        var input = new ForecastInput([Read(0, 40), Read(1, 30) with { SnapshotKey = "one" },
            Read(3, 30) with { SnapshotKey = "one" }], [], [], []);
        Check(QuotaRuler.Split(input.Readings, TimeSpan.Zero).Count == 1, "Repeated cache confirmed H2.");

        // Exact projection after eliminating windows with unrestricted positive directions.
        var a = source.Freeze("a", Start.AddMinutes(2));
        var b = all with { Source = all.Source with { Key = "b" } };
        Check(CodexJointProjection.FreeDirection(a) && CodexJointProjection.FreeDirection(b),
            "An unclocked older window should be eliminable here.");
        var complete = JointEstimator.Solve([a.Expand(B), b.Expand(B)]);
        var reduced = JointEstimator.Solve(b.Expand(B));
        var q = new Dictionary<string, double> { [B] = 1 };
        Check(complete.Project(q).Interval == reduced.Project(q).Interval &&
            complete.CardProject(q).Interval == reduced.CardProject(q).Interval,
            "Eliminating free scales changed a displayed bound.");
        return Task.CompletedTask;
    }
}
