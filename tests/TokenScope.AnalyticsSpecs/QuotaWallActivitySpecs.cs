using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class QuotaWallActivitySpecs
{
    private static readonly DateTimeOffset Start = new(DateTime.UtcNow.Date.AddDays(2).AddHours(10));
    private static DateTimeOffset T(double minute) => Start.AddMinutes(minute);
    private static ForecastReading Read(int minute, int used) =>
        new(T(minute), T(minute), T(minute < 3 ? 3 : 10083), used, "codex_rollout");
    private static ForecastCall Call(double minute, long tokens = 1_000_000) =>
        new(T(minute), "gpt-6.2-sol", "standard", tokens, 0, 0, 0, tokens);
    private static void Near(string name, double? actual, double expected)
    {
        if (actual is not { } value || !(Math.Abs(value - expected) < 1e-8))
            throw new InvalidOperationException($"{name}: expected {expected}, saw {actual}.");
    }

    public static async Task Issued()
    {
        var dir = Directory.CreateTempSubdirectory("quota-issue-");
        try
        {
            foreach (var paid in new[] { false, true })
            {
                var path = Path.Combine(dir.CreateSubdirectory(paid ? "paid" : "plain").FullName, "fixture.db");
                var calls = new List<ForecastCall> { Call(1, 10_000_000), Call(5), Call(6) };
                if (paid) calls.Add(Call(2, 20_000_000));
                var input = new ForecastInput(
                    [Read(0, 0), Read(1, 100), Read(4, 0), Read(5, 10), Read(6, 20)], calls, [], []);
                async Task<QuotaForecastV2> Query(int minute)
                {
                    var repo = new TelemetryRepository(path);
                    var archive = await repo.ReadCalibrationAsync(T(minute), default, live: true);
                    var result = QuotaForecastV2Service.Calculate(input, T(minute), archive: archive);
                    await repo.SaveCalibrationAsync(archive, default);
                    return result;
                }

                var displayed = await Query(5);
                var hour = displayed.Pace.Wall60m;
                Near("plan", hour.UnitsPerHour, 550);
                Near("raw throughput", hour.TokensPerHour, paid ? 31_000_000 : 11_000_000);
                Near("hours", (hour.HoursToExhaustion as Estimate)?.Value, 450d / 550);
                if (paid) Near("all at plan price", hour.AllAtPlanRate?.UnitsPerHour, 1550);
                var next = await Query(6);
                var log = next.Calibration!.Journal.Values.Single(x => x.At == T(5));
                Near("frozen plan", log.UnitsPerHour, 550);
                Near("frozen tokens", log.TokensPerHour, hour.TokensPerHour);
                Near("frozen hours", log.Hours?.Value, 450d / 550);
                Near("single-model hours", log.Models.Single().Hours?.Value, 9_000_000 / hour.TokensPerHour);
                var closed = await Query(10084);
                var trend = closed.Quality.Trend.Single(x => x.ResetsAt == T(10083));
                Near("one minute to the next 10 points", trend.HoursMape as double?, (50d * 60 / 550 - 1) * 100);
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    public static Task Prefix()
    {
        // At minute five only the second 100% sample was known. The call
        // between samples was still counted. Neither late arrival can change
        // the frozen prefix, even when replay starts with the complete file.
        var input = new ForecastInput(
            [Read(0, 0), Read(1, 100) with { AvailableAt = T(7) }, Read(2, 100), Read(4, 0), Read(5, 10)],
            [Call(-55), Call(1, 10_000_000), Call(1.5), Call(2.5), Call(3),
             Call(3.5) with { AvailableAt = T(7) }, Call(5)], [], []);
        var early = QuotaForecastV2Service.Calculate(input, T(5));
        var replay = QuotaForecastV2Service.Calculate(input, T(8));
        var log = replay.Calibration!.Journal.Values.Single(x => x.At == T(5));
        Near("visible plan", early.Pace.Wall60m.UnitsPerHour, 650);
        Near("visible calls", early.Pace.Wall60m.TokensPerHour, 14_000_000);
        Near("prefix plan", log.UnitsPerHour, 650);
        Near("prefix throughput", log.TokensPerHour, 14_000_000);
        Near("post-limit after correction", replay.Pace.Wall60m.PostLimitTokens, 2_000_000);

        // The first settlement bracket arrives after the original forecast.
        var mixed = new ForecastInput([Read(0, 0), Read(1, 10), Read(2, 20)],
            [Call(1), Call(2) with { ChargeEarliest = T(2), ChargeLatest = T(2) }], [], []);
        var prior = QuotaForecastV2Service.Calculate(mixed, T(1));
        var later = QuotaForecastV2Service.Calculate(mixed, T(2));
        Near("before first bracket", prior.Calibration!.Journal.Values.Single(j => j.At == T(1)).UnitsPerPoint?.Value, 5);
        Near("same origin after first bracket", later.Calibration!.Journal.Values.Single(j => j.At == T(1)).UnitsPerPoint?.Value, 5);
        return Task.CompletedTask;
    }

    public static Task Settled()
    {
        // Each of the final two steps costs 42 + 8. Move only the two small
        // requests to minute five. Their settlement clocks stay at six and seven.
        ForecastCall Debit(int issue, int settle, int units) => Call(issue, units * 20_000) with
            { ChargeEarliest = T(settle), ChargeLatest = T(settle), Account = "test" };
        var rows = Enumerable.Range(0, 8).Select(i => new ForecastReading(T(i), T(i), T(300), 5 * i,
            "codex_rollout", "test", Minutes: 300, Session: "fixture", Earliest: T(i), Latest: T(i),
            VerifiedOpening: i == 0)).ToArray();
        foreach (var early in new[] { false, true })
        {
            var first = Enumerable.Range(1, 5).Select(i => Debit(i, i, 25));
            var input = new ForecastInput(rows, [.. first, Debit(6, 6, 42), Debit(7, 7, 42),
                Debit(early ? 5 : 6, 6, 8), Debit(early ? 5 : 7, 7, 8)], [], []);
            var archive = QuotaForecastV2Service.Calculate(input, T(7)).Calibration!;
            foreach (var (origin, units) in new[] { (3, 50), (4, 75), (5, 100) })
            {
                var score = archive.Scores.Values.Single(x => x.At == T(origin) &&
                    x.Horizon == "next10" && x.End == T(origin + 2));
                Near($"debited after {origin}", score.Units, units);
                Near($"paired tokens after {origin}", score.Tokens, units * 20_000);
            }
            foreach (var (t, activity) in new[] { (5, early ? 141 : 125), (6, early ? 183 : 175), (7, 225) })
            {
                var forecast = archive.Journal.Values.Single(x => x.At == T(t));
                Near($"workload at {t}", forecast.UnitsPerHour, activity);
                Near($"ordinary tokens at {t}", forecast.TokensPerHour, activity * 20_000);
            }
        }
        return Task.CompletedTask;
    }

    public static async Task Unpriced()
    {
        // Same final ledger. In the frequent path the missing price only
        // becomes apparent after the first target has already been graded.
        var input = new ForecastInput([Read(0, 0), Read(1, 10), Read(2, 20)],
            [Call(1), Call(1.5) with { Model = "future-unpriced", AvailableAt = T(4) }, Call(2)], [], []);
        var dir = Directory.CreateTempSubdirectory("quota-unpriced-");
        try
        {
            var repo = new TelemetryRepository(Path.Combine(dir.FullName, "fixture.db"));
            async Task<QuotaForecastV2> Query(int minute)
            {
                var data = await repo.ReadCalibrationAsync(T(minute), default, live: true);
                var projection = QuotaForecastV2Service.Calculate(input, T(minute), archive: data);
                await repo.SaveCalibrationAsync(data, default);
                return projection;
            }
            await Query(1);
            Near("original hit", (await Query(2)).Quality.Next10.Hits, 1);
            var final = await Query(6);
            var replay = QuotaForecastV2Service.Calculate(input, T(6));
            Near("cold unpriced target", replay.Quality.Next10.Tests, 0);
            Near("unpriced after refresh", final.Quality.Next10.Tests, 0);
            Near("unpriced after restart", (await Query(7)).Validation.NTests, 0);
            var restored = await repo.ReadCalibrationAsync(T(7), default, live: true);
            var stream = restored.Journal.Values.First().Stream;
            Near("known before backfill", QuotaCalibration.OriginScores(restored, stream, T(2)).Count(), 1);
            Near("known after backfill", QuotaCalibration.OriginScores(restored, stream, T(7)).Count(), 0);
            Near("trained after backfill", new QuotaCalibrationFit(restored, stream, final.Quality.RegimeId, T(7), false).Next.Count, 0);
        }
        finally { dir.Delete(recursive: true); }
    }
}
