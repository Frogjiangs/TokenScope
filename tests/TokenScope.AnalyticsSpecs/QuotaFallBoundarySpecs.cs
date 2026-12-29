using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

internal static class QuotaFallBoundarySpecs
{
    private static readonly DateTimeOffset Epoch = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private static ForecastReading Meter(double minute, double percent, string session = "first") =>
        new(Epoch.AddMinutes(minute), Epoch.AddMinutes(minute), Epoch.AddDays(7),
            percent, "codex_rollout", "test-scope", Session: session);
    private static ForecastCall Use(double minute, long raw = 2_000_000) =>
        new(Epoch.AddMinutes(minute), "gpt-6.2-sol", "standard", raw, 0, 0, 0, raw,
            Account: "test-scope");
    private static QuotaForecastV2 At(ForecastInput data, double minute = 51) =>
        QuotaForecastV2Service.Calculate(data, Epoch.AddMinutes(minute));

    private static ForecastInput Sequence()
    {
        ForecastReading[] high = Enumerable.Range(0, 13).Select(i => Meter(i, i)).ToArray();
        ForecastCall[] calls = Enumerable.Range(1, 12).Select(i => Use(i)).ToArray();
        return new([.. high, Meter(13, 5, "next"), Meter(14, 6, "next"), Meter(50, 6, "next"),
                Meter(50.5, 7, "next")],
            [.. calls, Use(13, 100_000), Use(14, 200_000), Use(50.5, 4_000_000)], [], []);
    }

    private static void Check(bool ok, string text)
    {
        if (!ok) throw new InvalidOperationException(text);
    }
    private static void Near(object? actual, double expected) => Check(
        actual is double d && Math.Abs(d - expected) <= 1e-12 * Math.Max(1, expected),
        $"Expected {expected}, observed {actual}.");

    public static Task Limits()
    {
        var input = Sequence();
        var a = At(input);
        var change = a.Ruler.Change;
        var boundary = change.Boundary!;
        Check(change is { Basis: "H2", State: "conflict" } && a.Window.RemainingPercent == 93 &&
            a.Ruler.UnitsPerPoint is Estimate { Value: 100 } &&
            a.Quality.RegimeId.EndsWith(":initial", StringComparison.Ordinal), "A display boundary changed the primary.");
        Near(boundary.UsedLower, 11);
        Near(boundary.Old.RemainingPointsUpper, 89);
        Check(boundary.Low.RemainingPoints is Estimate { Value: 93, Low: 92, High: 94 },
            "A model preference narrowed the unknown quantizer.");
        Check(boundary.Lag is RequiredSnapshotAge { HighPercent: 8, LowPercent: 6, GreaterThanSeconds: 2520 } lag &&
            lag.HighAt == Epoch.AddMinutes(8) && lag.LowAt == Epoch.AddMinutes(50),
            "The strongest age bound is from the end of a plateau, not the last arrival or peak.");
        var initial = At(input, 13).Ruler.Change.Boundary!;
        Check(initial.Lag is RequiredSnapshotAge { HighPercent: 7, LowPercent: 5, GreaterThanSeconds: 360 },
            "A later plateau leaked into the first frame or adjacent touching cells were separated.");
        var m = a.Models.Single();
        var row = m.Boundary!;
        Near(row.Old.RemainingTokensUpper, 89 * 2e6);
        Near(((Estimate)row.Low.RemainingTokens).Value, 93 * 4e6);
        foreach (var (wall, oldPool, newPool, oldRow, newRow) in new[]
        {
            (a.Pace.Wall60m, boundary.Old.Hours60mUpper, boundary.Low.Hours60m, row.Old.Hours60mUpper, row.Low.Hours60m),
            (a.Pace.Wall24h, boundary.Old.Hours24hUpper, boundary.Low.Hours24h, row.Old.Hours24hUpper, row.Low.Hours24h)
        })
        {
            Near(oldPool, 89 * 100 / wall.UnitsPerHour!.Value);
            Near(((Estimate)newPool).Value, 93 * 200 / wall.UnitsPerHour.Value);
            Near(oldRow, 89 * 2e6 / wall.TokensPerHour);
            Near(((Estimate)newRow).Value, 93 * 4e6 / wall.TokensPerHour);
        }
        var control = m.Scenarios.Single(s => s.Id == "unchanged");
        Check(control.RemainingTokens is Estimate { Value: 186_000_000 } && control.Label.Contains("试算") &&
            !change.Text.Contains("同按剩余") && boundary.Detail.Contains("超过") && m.BasisText.Contains("最近读数"),
            "A fixed-remainder control was presented as actual stable-regime headroom.");
        var subMillisecond = At(input with
        {
            Readings = input.Readings.Select(r => r.At == Epoch.AddMinutes(50)
                ? r with { At = r.At.AddTicks(1239999), Fetched = r.Fetched.AddTicks(1239999) } : r).ToArray()
        });
        var precise = subMillisecond.Ruler.Change;
        Near(((RequiredSnapshotAge)precise.Boundary!.Lag).GreaterThanSeconds, 2520.1239999);
        Check(precise.Boundary.Detail.Contains("42 分 0.123 秒") && precise.Text.Contains("42 分 0.123 秒"),
            "The strict age lower bound rounded up.");
        var roundedUp = Math.Ceiling((double)boundary.Old.Hours24hUpper * 100) / 100;
        var caption = FormattableString.Invariant($"至多 {roundedUp:F2} 小时");
        Check(change.Text.Contains(caption) && boundary.Detail.Contains(caption),
            "An upper bound was rounded towards a shorter runway.");
        var json = JsonSerializer.SerializeToElement(a, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var serialized = json.GetProperty("ruler").GetProperty("change").GetProperty("boundary");
        Near(serialized.GetProperty("lag").GetProperty("greaterThanSeconds").GetDouble(), 2520);
        Near(json.GetProperty("models")[0].GetProperty("boundary").GetProperty("old")
            .GetProperty("remainingTokensUpper").GetDouble(), 178_000_000);
        foreach (var (rounding, cap, low, high) in new[]
        {
            ("floor", 88d, 92d, 93d), ("round", 88.5, 92.5, 93.5), ("ceil", 89d, 93d, 94d)
        })
        {
            var s = At(input with { Readings = input.Readings.Select(x => x with { Rounding = rounding }).ToArray() });
            Near(s.Ruler.Change.Boundary!.Old.RemainingPointsUpper, cap);
            var range = (Estimate)s.Ruler.Change.Boundary.Low.RemainingPoints;
            Near(range.Low, low);
            Near(range.High, high);
        }
        var fine = At(input with { Readings = input.Readings.Select(x =>
            x with { Step = .1, Used = x.Used + .2 }).ToArray() });
        Near(fine.Ruler.Change.Boundary!.Old.RemainingPointsUpper, 87.9);
        return Task.CompletedTask;
    }

    public static Task Gaps()
    {
        var input = Sequence();
        var stale = At(input, 24 * 60 + 60);
        var old = stale.Ruler.Change.Boundary!.Old;
        Check(old.Hours60mUpper is Unavailable { ReasonCode: "idle" } &&
            old.Hours24hUpper is Unavailable { ReasonCode: "idle" } &&
            stale.Models.Single().Boundary!.Low.Hours24h is Unavailable { ReasonCode: "idle" },
            "An idle horizon was replaced by another speed or a zero.");
        var quiet = At(input, 150);
        Check(quiet.Ruler.Change.Boundary!.Old.Hours60mUpper is Unavailable &&
            quiet.Ruler.Change.Boundary.Old.Hours24hUpper is double, "The 24-hour rate was mixed into the 60-minute field.");

        var unpriced = At(input with { Calls = [.. input.Calls, Use(50.75) with { Model = "unlisted" }] });
        Check(unpriced.Ruler.Change.Boundary!.Old.Hours60mUpper is Unavailable { ReasonCode: "unpriced" } &&
            unpriced.Models.Single(m => m.ModelId == "unlisted").Boundary!.Old.RemainingTokensUpper is Unavailable &&
            unpriced.Models.Single(m => m.ModelId == "gpt-6.2-sol").Boundary!.Old.Hours60mUpper is double,
            "Missing unit costs must not erase a separately observed token speed.");
        var anonymousMeter = input with { Readings = input.Readings.Select(r => r with { Account = null }).ToArray() };
        Check(At(anonymousMeter).Models.Count == 0, "A named account was matched to anonymous meter rows.");
        var unscoped = At(anonymousMeter with { Calls = input.Calls.Select(c => c with { Account = null }).ToArray() });
        Check(unscoped.Ruler.Change.Boundary is { Lag: Unavailable, Old.RemainingPointsUpper: Unavailable } &&
            unscoped.Models.Single().Boundary!.Old.RemainingTokensUpper is Unavailable,
            "Unscoped observations were assumed to be in one account.");
        var metersOnly = At(new([Meter(0, 39), Meter(1, 19, "next")], [], [], []));
        Check(metersOnly.Ruler.Change.Boundary is { Old.RemainingPointsUpper: 62d,
            Old.Hours60mUpper: Unavailable, Low.Hours24h: Unavailable, Lag: RequiredSnapshotAge } &&
            metersOnly.Ruler.UnitsPerPoint is Unavailable && metersOnly.Quality.Promoted.Length == 0,
            "Missing price evidence must not erase an observed cap or create hours.");
        var uncertainHigh = At(input with { Readings = input.Readings.Select(r => r.Used == 12
            ? r with { Censor = "upper" } : r).ToArray() });
        Check(uncertainHigh.Ruler.Change.Boundary is { Old.RemainingPointsUpper: Unavailable },
            "The low or an upper-censored reading became a high-water lower bound.");
        var families = At(input with { Readings = input.Readings.Select(r =>
            r.Session == "next" ? r with { Family = "independent" } : r).ToArray() });
        Check(families.Ruler.Change.Boundary is { Lag: Unavailable, Old.RemainingPointsUpper: double },
            "A lag proof improperly shared offsets between meters.");
        var ordered = At(input with { Readings = input.Readings.Select(r => r with { Earliest = r.At }).ToArray() });
        Check(ordered.Ruler.Change.Boundary is { UsedLower: 11d, Lag: Unavailable, Old.RemainingPointsUpper: Unavailable } &&
            ordered.Ruler.Change.State == "conflict", "Proven effective order was turned into a stale-clock witness or automatic switch.");
        var censored = At(input with { Readings = [.. input.Readings, Meter(51, 100)] });
        Check(censored.Window.RemainingPoints is Estimate { Value: 0 } && censored.Ruler.Change.Boundary is null &&
            censored.Models.All(m => m.Boundary is null), "An old counterfactual survived exhaustion.");
        var expired = At(input, 8 * 1440);
        Check(expired.Window.Phase == "reset_pending" && expired.Ruler.Change.Boundary is null,
            "An expired high was carried into a new physical window.");
        return Task.CompletedTask;
    }
}
