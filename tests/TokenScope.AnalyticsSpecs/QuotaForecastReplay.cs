using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

/// <summary>Opt-in local validation. Inputs are read-only copies; output contains no account or session keys.</summary>
internal static class QuotaForecastReplay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static void Run(string root)
    {
        void Save(string file, object value) =>
            File.WriteAllText(Path.Combine(root, file), JsonSerializer.Serialize(value, Json));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "events.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH source AS MATERIALIZED (SELECT f, MIN(thread) AS thread FROM usage GROUP BY f)
            SELECT q.t, q.z, q.y, source.thread, q.uid, q.b, q.has, q.unlim
            FROM obs q LEFT JOIN source ON source.f=q.f
            WHERE q.w=10080 AND q.lim='codex' ORDER BY q.t,q.id
            """;
        var readings = new List<ForecastReading>();
        var balances = new List<ForecastBalance>();
        var matched = new Dictionary<long, DateTimeOffset>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0));
                var reset = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1));
                var session = r.IsDBNull(3) ? null : r.GetString(3);
                if (!r.IsDBNull(4)) matched[r.GetInt64(4)] = reset;
                // The prototype's W1-W29 cohort groups missing plan metadata
                // with the sole Pro series in this particular replay.
                readings.Add(new(at, at, reset, r.GetDouble(2), "codex_rollout", Session: session));
                balances.Add(new(at, r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), "pro", "codex",
                    reset, Used: r.GetDouble(2), Session: session));
            }
        }
        cmd.CommandText = """
            SELECT t,model,tier,i,c,o,r,total,sub,cw,id FROM usage WHERE model LIKE 'gpt-%' ORDER BY t,id
            """;
        var calls = new List<ForecastCall>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                calls.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), r.GetString(1),
                    CodexRateLedger.Tier(r.IsDBNull(2) ? null : r.GetString(2)),
                    r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7),
                    r.GetBoolean(8), r.IsDBNull(9) ? 0 : r.GetInt64(9),
                    PairedReset: matched.TryGetValue(r.GetInt64(10), out var z) ? z : null));
            }
        }
        var atEnd = DateTimeOffset.Parse("2026-12-12T02:00:22.696Z");
        var data = new ForecastInput(readings, calls, [], balances);
        var actual = QuotaForecastV2Service.Calculate(data, atEnd);
        Save("golden-v03.json", actual);
        var calibration = actual.Calibration!;
        var repo = new TokenScope.Core.Storage.TelemetryRepository(Path.Combine(root, "events.db"));
        repo.SaveCalibrationAsync(calibration, default).GetAwaiter().GetResult();
        Save("quality.json", actual.Quality);
        Save("promotions.json", calibration.Events.Values);
        // Keep the paired tests even for candidates rejected at the final checkpoint.
        var fit = new QuotaCalibrationFit(calibration, calibration.Spans.Values.Select(s => s.Stream).Distinct().Single(),
            actual.Quality.RegimeId, atEnd, false);
        Save("paired-comparison.json", fit.Evidence.Values.OrderBy(x => x.ModelId));
        Save("paired-evidence.json", calibration.Scores.Values.Where(x => x.Pairs.Length > 0)
            .Select(x => new { x.At, x.End, x.Window, x.Pairs }));
        Console.WriteLine($"Journal: {calibration.Spans.Count} spans, {calibration.Journal.Count} frozen origins, " +
            $"{calibration.Scores.Count} labels, {calibration.Events.Count} decisions.");

        var windows = QuotaRuler.Split(readings, TimeSpan.FromSeconds(180));
        QuotaForecastV2Service.PriceWindows(windows, calls.ToArray(), "round", TimeSpan.FromSeconds(180), []);
        var history = new QuotaBacktest(windows);
        var resets = windows.Select(w => w.Reset).Distinct().Order().ToArray();
        if (resets.Length != 29) throw new InvalidDataException("Expected the W1-W29 frozen evidence.");
        var events = history.Tracks.SelectMany(t => t.Decisions.Events.Select(e =>
            new { window = Array.IndexOf(resets, t.Window.Reset) + 1, e.Change })).ToArray();
        var origins = history.Origins.Where(t => !t.ToEnd && !t.Censored).ToArray();
        object Score(Origin[] sample) => new
        {
            count = sample.Length,
            integral = sample.Average(x => Math.Abs(x.FullRatio - 1)) * 100,
            adaptive = sample.Average(x => Math.Abs(x.Ratio - 1)) * 100,
            changed = sample.Count(x => x.Ratio != x.FullRatio)
        };
        var later = windows.First(w => w.Reset == resets[21]).First.At;
        var summary = new
        {
            windows = resets.Length, segments = windows.Count, actual.Quality.MethodVersion, actual.Quality.ScoringClock,
            all = Score(origins), w22to29 = Score(origins.Where(t => t.At >= later).ToArray()),
            states = events.GroupBy(e => $"{e.Change.Level}/{e.Change.Basis}/{e.Change.State}")
                .ToDictionary(g => g.Key, g => g.Count()), history.Validation
        };
        Save("scores.json", summary);
        Save("changes.json", events);
        Save("origins.json", history.Origins);
        Console.WriteLine(JsonSerializer.Serialize(summary, Json));
        var blocks = new List<object>();
        foreach (var factor in new[] { .5, .7, 1.3, 2d })
        {
            for (int n = 21; n < resets.Length; n++)
            {
                var source = windows.Where(w => w.Reset == resets[n]).MaxBy(w => w.Blocks.Count)!;
                var baseline = new QuotaBacktest(windows.TakeWhile(w => w != source).Append(source).ToArray());
                var clean = source.Blocks.Where(b => b.Clean).ToArray();
                if (clean.Length < 5) continue;
                var origin = clean[4].From;
                var injected = new QuotaRuler { Readings = source.Readings, Reset = source.Reset, Start = source.Start };
                injected.Calls.AddRange(source.Calls.Select(c => c.Call.At <= origin ? c :
                    c with { Included = c.Included * factor }));
                injected.Integrate([]);
                var detection = new QuotaChanges(injected, baseline.ChangeBand, "round", null);
                var after = detection.Events.Where(e => e.Change.Level == "L2" &&
                    injected.Blocks.Count(block => block.Clean && block.From >= origin && block.To <= e.Change.At) >= 2 &&
                    e.Change.From is Estimate a && e.Change.To is Estimate b &&
                    (factor < 1 ? b.Value < a.Value : b.Value > a.Value)).ToArray();
                int? Lag(ScaleChange? e) => e is null ? null :
                    injected.Blocks.Count(b => b.Clean && b.From >= origin && b.To <= e.Change.At);
                blocks.Add(new { window = n + 1, factor,
                    signal = Lag(after.FirstOrDefault(e => e.Change.State is "candidate" or "confirmed" or "composition")),
                    confirmed = Lag(after.FirstOrDefault(e => e.Change.State == "confirmed")) });
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,
                "s2-" + factor.ToString("0.0", CultureInfo.InvariantCulture) + ".json")));
            var fixture = doc.RootElement;
            var start = fixture.GetProperty("change").GetProperty("at").GetDateTimeOffset();
            var meters = new List<ForecastReading>();
            var turns = new List<ForecastCall>();
            foreach (var row in fixture.GetProperty("rows").EnumerateArray())
            {
                var at = row[0].GetDateTimeOffset();
                var reset = DateTimeOffset.FromUnixTimeSeconds(row[9].GetInt64());
                meters.Add(new(at, at, reset, row[8].GetDouble(), "codex_rollout", Session: row[1].GetString()));
                turns.Add(new(at, row[2].GetString()!, CodexRateLedger.Tier(row[3].GetString()),
                    row[4].GetInt64(), row[5].GetInt64(), row[6].GetInt64(), row[7].GetInt64(),
                    row[4].GetInt64() + row[6].GetInt64(), PairedReset: reset));
            }
            var now = fixture.GetProperty("change").GetProperty("at").GetDateTimeOffset().AddHours(30);
            foreach (var variant in new[] { "A", "B" })
            {
                var observed = variant == "A" ? meters : meters.Concat(meters.Select(x => x with
                    { Source = "codex_app_server", Session = null })).ToList();
                var s = QuotaForecastV2Service.Calculate(new(observed, turns, [], []), now, new(180, "floor"));
                var change = s.Ruler.Change;
                var onset = meters.First(m => m.At >= start);
                var report = new
                {
                    variant, factor, onset = onset.At, onset.Used, change,
                    lagReadings = change.At >= onset.At ? meters.Count(m => m.At > onset.At && m.At <= change.At) : (int?)null,
                    lagPoints = change.At >= onset.At ? change.Point - onset.Used : null,
                    secondsAfterFirstRead = (change.At - onset.At)?.TotalSeconds,
                    secondsFromStep = (change.At - start)?.TotalSeconds,
                    expected = fixture.GetProperty("change").GetProperty("A_after").GetDouble(),
                    projected = (s.Ruler.UnitsPerPoint as Estimate)?.Value
                };
                Save($"s2-result-{variant}-{factor}.json", report);
                Console.WriteLine(JsonSerializer.Serialize(report));
            }
        }
        Save("block-injections.json", blocks);
    }
}
