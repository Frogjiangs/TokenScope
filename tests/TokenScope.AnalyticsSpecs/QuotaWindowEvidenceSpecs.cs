using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class QuotaWindowEvidenceSpecs
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public static async Task ReplayedWindows()
    {
        var start = DateTimeOffset.Parse("2026-11-25T12:00:00Z");
        var readings = new List<ForecastReading>();
        var calls = new List<ForecastCall>();
        for (var d = 0; d < 4; d++)
        {
            var open = start.AddDays(d);
            for (var i = 0; i <= 20; i++)
            {
                var at = open.AddMinutes(i);
                readings.Add(new(at, at, open.AddDays(1), i, "codex_rollout", Minutes: 1440));
                if (i > 0) calls.Add(new(at, "gpt-6.2-sol", "standard", 1_000_000, 0, 0, 0, 1_000_000));
            }
        }
        var data = new ForecastInput(readings, calls, [], []);
        var now = readings[^1].At;
        QuotaForecastV2 Replay(CalibrationArchive? prior = null) =>
            QuotaForecastV2Service.Calculate(data, now, archive: prior);
        var baseline = Replay();
        var clean = baseline.Calibration!;
        var first = clean.Spans.Values.Single(s => s.Kind == "window" && s.Start == start);
        var otherKey = first.Window.Replace(first.Reset.ToUnixTimeSeconds().ToString(),
            first.Reset.AddSeconds(9).ToUnixTimeSeconds().ToString(), StringComparison.Ordinal);
        var partial = first with
        {
            Id = $"span:{first.Window}:window:{start.AddMinutes(1).UtcTicks}",
            Start = start.AddMinutes(1), Before = 1, Units = 123, Points = 3, Calls = 3, Meter = null
        };
        var shifted = partial with { Id = "shifted", Window = otherKey, Reset = first.Reset.AddSeconds(9) };
        var foreign = first with { Id = "other", Stream = "other:codex:primary", Account = "other" };
        var policy = first with { Id = "policy", Regime = "prior", Window = "prior-policy" };
        var late = first with { Id = "late", End = now.AddMinutes(10), Points = 40, Units = 999 };
        var old = first with { Id = $"span:{first.Window}:window:{start.UtcTicks}" };
        CalibrationArchive Capture(bool inverse)
        {
            var a = new CalibrationArchive();
            var samples = new[] { partial, shifted, old, policy, late, foreign };
            foreach (var x in inverse ? samples.Reverse() : samples)
                a.Remember(a.Spans, x.Id, x);
            return a;
        }
        foreach (var a in new[] { Capture(false), Capture(true) })
        {
            var focus = new QuotaCalibrationFit(a, first.Stream, first.Regime, now, false);
            Check(focus.OwnWindows == 1 && focus.Training.Single() == old,
                "Capture order, a weaker observation, a foreign regime or a future correction won.");
            Check(new QuotaWindowEvidenceIndex(a, first.Stream, late.End).Resolve(first.Regime, otherKey) == first.Window,
                "Same physical reset was counted twice after a jittered backfill.");
            a.ResetTolerance = TimeSpan.FromSeconds(2);
            Check(new QuotaCalibrationFit(a, first.Stream, first.Regime, now, false).OwnWindows == 2,
                "Reset tolerance was not honored.");
            var origin = clean.Journal.Values.Single(x => x.Window == first.Window && x.Used == 5 && x.Trigger == "jump");
            var shadow = origin with { Id = "alias", Window = otherKey, Used = 6 };
            a.Journal[shadow.Id] = shadow;
            var label = clean.Scores[$"score:{origin.Id}:next10"];
            var extra = label with { Id = "score:alias:next10", Window = otherKey, Ratio = 99, SignedError = 98 };
            a.Scores[extra.Id] = extra;
            var result = Replay(a);
            Check(JsonSerializer.Serialize(result.Quality) == JsonSerializer.Serialize(baseline.Quality) &&
                result.Validation == baseline.Validation, "A second capture changed quality, drift, trend or coverage.");
        }

        var dir = Directory.CreateTempSubdirectory("quota-window-evidence-");
        try
        {
            var store = new TelemetryRepository(Path.Combine(dir.FullName, "unused.db"));
            var a = Capture(false);
            // Reproduce pre-fix IDs, then add a more complete capture while
            // the original rows are still in the append-only database.
            await store.SaveCalibrationAsync(a, default);
            var backfill = Replay(await store.ReadCalibrationAsync(now, default));
            await store.SaveCalibrationAsync(backfill.Calibration!, default);
            var restored = await store.ReadCalibrationAsync(now, default);
            Check(restored.Spans.ContainsKey(partial.Id) && restored.Spans.ContainsKey(old.Id) &&
                restored.Spans.ContainsKey(shifted.Id), "The original archived records disappeared.");
            var count = restored.Spans.Count;
            var refreshed = Replay(restored);
            Check(refreshed.Quality.ClosedWindows == 3 && refreshed.Quality.Trend.Length == 3 &&
                refreshed.Validation == baseline.Validation, "Restart duplicated a calibration vote.");
            await store.SaveCalibrationAsync(refreshed.Calibration!, default);
            Check((await store.ReadCalibrationAsync(now, default)).Spans.Count == count, "Replay was not idempotent.");

            var changed = first with { End = now.AddHours(2), Units = 888, Points = 39 };
            restored.Remember(restored.Spans, first.Id, changed);
            await store.SaveCalibrationAsync(restored, default);
            var revised = await store.ReadCalibrationAsync(changed.End, default);
            var asOf = new QuotaWindowEvidenceIndex(revised, first.Stream, now);
            var after = new QuotaWindowEvidenceIndex(revised, first.Stream, changed.End);
            Check(asOf.Windows.Single(x => x.Window == first.Window).Units == first.Units,
                "A later superseding row obscured a visible predecessor.");
            Check(after.Windows.Single(x => x.Window == first.Window).Units == late.Units,
                "Later, stronger evidence was not usable after its end.");
        }
        finally { dir.Delete(recursive: true); }
    }
}
