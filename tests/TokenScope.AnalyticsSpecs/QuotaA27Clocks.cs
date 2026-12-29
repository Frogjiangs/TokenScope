using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

internal static class QuotaA27Clocks
{
    private static readonly DateTimeOffset Epoch = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset T(int minute) => Epoch.AddMinutes(minute);
    private static ForecastReading Read(int minute, int value, string session = "first") =>
        new(T(minute), T(minute), Epoch.AddDays(7), value, "codex_rollout", "test", Session: session);
    private static ForecastCall Call(int minute, long count = 1_000_000) =>
        new(T(minute), "gpt-6.2-sol", "standard", count, 0, 0, 0, count, Account: "test",
            ChargeLatest: T(minute));
    private static QuotaForecastV2 Run(ForecastInput input, int minute = 7) =>
        QuotaForecastV2Service.Calculate(input, T(minute));
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public static Task Effective()
    {
        QuotaA28Debits.Crossing();
        QuotaA28Debits.Opening();
        QuotaA28Debits.Brackets();
        var high = Enumerable.Range(0, 5).Select(i => Read(i, i * 10) with
            { Earliest = T(i), Latest = T(i) }).ToArray();
        var calls = Enumerable.Range(1, 4).Select(i => Call(i)).ToArray();
        ForecastInput Fall(ForecastReading a, ForecastReading b) => new([.. high, a, b], calls, [], []);
        foreach (var point in new[] { true, false })
        {
            ForecastReading Frame(int arrival, int time) => point
                ? Read(arrival, 20) with { EffectiveAt = T(time) }
                : Read(arrival, 20) with { Earliest = T(time), Latest = T(time) };
            var late = Fall(Frame(5, 2), Frame(7, 2));
            var a = Run(late);
            Require(a.Ruler.Change.State == "none" && a.RulerHistory.Count == 1 &&
                a.Ruler.UnitsPerPoint is Estimate { Value: 5 } &&
                a.Models.Single().RemainingTokens is Estimate { Value: 6_000_000 },
                "Two deliveries of one stale snapshot rebased the ruler.");
            var sequence = QuotaRuler.Split(late.Readings, TimeSpan.Zero).Single();
            Require(sequence.Readings.Count(r => r.At == T(2)) == 3 &&
                sequence.Meter.Freeze("early", T(4)).Source.Readings == 5 &&
                sequence.Meter.Freeze("seen", T(6)).Source.Readings == 6,
                "Reordering a frame changed its original visibility.");
            var delayed = Frame(7, 6) with { AvailableAt = T(8) };
            var fresh = Fall(Frame(5, 5), delayed);
            Require(Run(fresh).Ruler.Change.State != "confirmed" &&
                Run(fresh, 8).Ruler.Change is { Basis: "H2", State: "confirmed",
                    At: { } at, To: Estimate { Value: 10 } } && at == T(8),
                "Independent effective low readings did not confirm at their first known availability.");
            var replay = Fall(Frame(5, 5), Frame(7, 5));
            Require(Run(replay).Ruler.Change.State != "confirmed", "The same effective frame confirmed itself.");
        }
        var future = Read(2, 20) with { Fetched = T(3), Earliest = T(3), Latest = T(3) };
        var preserved = QuotaRuler.Split([future], TimeSpan.Zero).Single().First;
        Require(preserved.At == T(2) && preserved.ClockAmbiguous && QuotaEvidenceClock.Seen(preserved) == T(3),
            "A late fetch moved an earlier reported observation to an impossible future time.");
        var overlapping = Fall(Read(5, 20) with { Earliest = T(3), Latest = T(5) },
            Read(7, 20) with { Earliest = T(4), Latest = T(7) });
        Require(Run(overlapping).RulerHistory.Count == 1, "Delivery time proved freshness for overlapping brackets.");
        var valid = Fall(Read(5, 20) with { EffectiveAt = T(5) }, Read(7, 20) with { EffectiveAt = T(7) });
        var pending = valid with { Calls = [.. calls, Call(4) with { ChargeLatest = T(6) }] };
        Require(Run(pending).Ruler.Change is { Basis: "H2", State: "confirmed", Kind: "undetermined",
            To: Unavailable }, "A pending old response was assumed to have settled by the high.");
        var known = pending with { Calls = [.. calls, Call(4) with { ChargeEarliest = T(5), ChargeLatest = T(5) }] };
        Require(Run(known).Ruler.Change.To is Estimate { Value: > 12 and < 13 },
            "A response definitely settled between high and low was not included exactly once.");
        return Task.CompletedTask;
    }

    public static Task Both()
    {
        var rows = new[] { 0, 10, 20, 30, 40, 20, 21, 22 }
            .Select((y, i) => Read(i, y, i < 5 ? "first" : "other")).ToArray();
        foreach (var gap in new[] { false, true })
        {
            var calls = Enumerable.Range(1, 7).Where(i => !gap || i != 2)
                .Select(i => Call(i, i <= 4 ? 1_000_000 : 100_000) with { ChargeLatest = null }).ToArray();
            ForecastInput data = new(rows, calls, [], []);
            var result = Run(data);
            var change = result.Ruler.Change;
            Require(change is { Basis: "H2", State: "conflict", Boundary.Old.RemainingPointsUpper: 61d } &&
                result.Models.Single().Boundary?.Old.RemainingTokensUpper is 6_100_000d &&
                result.Ruler.UnitsPerPoint is Estimate { Value: 5 } &&
                result.Models.Single().RemainingTokens is Estimate { Value: 7_800_000 },
                "An earlier gap obscured the later conditional fall bound or changed the approved estimate.");
            if (gap)
            {
                var earlier = Run(data, 4).Ruler.Change;
                Require(change.RelatedChange is { Basis: "H3", State: "undetermined", RelatedChange: null } rise &&
                    rise.At == earlier.At && rise.From == earlier.From && rise.To == earlier.To &&
                    change.Text.Contains(rise.Text) && result.Ruler.ExternalPoints == 10,
                    "Both unresolved causes must survive without a second event or a nested chain.");
                var cases = result.Models.Single().Scenarios;
                Require(cases.Any(s => s.Id == "unchanged") && cases.Any(s => s.Id == "recent_scale") &&
                    cases.Any(s => s.Id == "external" && s.Label.Contains("最近读数余量")) &&
                    cases.Any(s => s.Id == "capacity_drop" && s.Label.Contains("最近读数余量")),
                    "Preserve both earlier and later conditions in the model scenarios.");
                Require(Run(data with { Readings = [.. rows, Read(8, 40)] }, 8).Ruler.Change is
                    { Basis: "H3", RelatedChange: null }, "A recovered low removed the unrelated rise.");
            }
            else Require(change.RelatedChange is null, "A clean prefix invented a gap.");
        }
        return Task.CompletedTask;
    }
}
