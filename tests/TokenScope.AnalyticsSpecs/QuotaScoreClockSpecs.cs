using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class QuotaScoreClockSpecs
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-12-11T10:00:00Z");
    private static DateTimeOffset At(int minute) => Epoch.AddMinutes(minute);
    private static ForecastReading Read(int t, int y) =>
        new(At(t), At(t), Epoch.AddDays(7), y, "codex_rollout", Session: "clock");
    private static ForecastCall Call(int t, long n = 1_000_000, string model = "gpt-6.2-sol") =>
        new(At(t), model, "standard", n, 0, 0, 0, n);
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    private static QuotaForecastV2 Replay(ForecastInput input, int minute, CalibrationArchive? archive = null) =>
        QuotaForecastV2Service.Calculate(input, At(minute), archive: archive);

    public static Task ClosedMeter()
    {
        // A committed call and a fetched reading arrived after this
        // window closed. A later job can reconstruct that window but
        // cannot reissue its predictions or pull in a successor's calls.
        ForecastReading Row(int minute, int used) => Read(minute, used) with { Reset = At(6), Minutes = 300 };
        var simultaneous = Row(1, 10);
        var repeated = simultaneous with { Fetched = At(8) };
        var copied = QuotaRuler.Split([Row(0, 0), repeated, simultaneous], TimeSpan.Zero).Single();
        Check(new QuotaScoreClock(copied).Through(At(2)) == At(2),
            "A later equivalent copy must not postpone the original.");
        var data = new ForecastInput(
            [Row(0, 0), Row(1, 10), Row(2, 20) with { AvailableAt = At(8) },
             Read(7, 0) with { Reset = At(306), Minutes = 300 }],
            [Call(1), Call(2) with { AvailableAt = At(9) }, Call(7, 4_000_000)], [], []);
        var live = new CalibrationArchive { Live = true };
        var early = Replay(data, 7, live);
        var before = live.Spans.Values.Single(s => s.Kind == "window");
        Check(before.Meter?.Source.Responses == 1 && before.Meter.Source.Readings == 2,
            "An unavailable response or reading was visible before ingestion.");
        var later = Replay(data, 10, live);
        var last = live.Spans.Values.Single(s => s.Kind == "window");
        Check(last.AvailableAt == At(9) && last.End == At(6) &&
            last.Meter?.Source is { Readings: 3, Responses: 2 } meter && meter.To == last.End &&
            last.Meter.Usage.Sum(u => u.Tokens) == 2_000_000 &&
            last.Meter.Usage.All(u => u.At <= meter.To),
            "A closed meter must use its evidence clock without extending the effective period.");
        Check(live.SpansAt(At(7)).Single(s => s.Kind == "window") == before &&
            live.Journal.Values.All(s => s.At >= At(7)) && later.Quality.Next10.Tests == 0,
            "Historical reconstruction changed a previously issued origin or score.");
        return Task.CompletedTask;
    }

    public static Task Origins()
    {
        // The second delayed observation arrives first. It already owns the
        // 20-point level when the on-time plateau at minute four is seen.
        var disordered = QuotaRuler.Split([Read(0, 0), Read(1, 21) with { AvailableAt = At(6) },
            Read(2, 20) with { AvailableAt = At(3) }, Read(4, 20), Read(5, 22), Read(8, 24)],
            TimeSpan.Zero).Single();
        var timeline = new QuotaScoreClock(disordered);
        Check(timeline.Replay(At(0), At(8)).Select(x => x.Reading.At)
            .SequenceEqual([At(0), At(5), At(8)]) && timeline.Through(At(2)) == At(6),
            "Arrival order for replay and the full evidence prefix are distinct clocks.");
        var onTime = new ForecastInput([Read(0, 0), Read(1, 10), Read(2, 20)], [Call(1), Call(2)], [], []);
        foreach (var late in new[] { Read(1, 10) with { Fetched = At(4) },
            Read(1, 10) with { AvailableAt = At(4) }, Read(4, 10) with { EffectiveAt = At(1) } })
        {
            var input = onTime with { Readings = [Read(0, 0), late, Read(2, 20)] };
            var early = Replay(input, 2);
            var final = Replay(input, 4);
            Check(early.Quality.Next10.Tests == 0 && final.Quality.Next10.Tests == 0 &&
                final.Calibration!.Journal.Values.All(j => j.At != At(1)),
                "F: a delayed or backdated reading issued a retrospective vote.");
            var windows = QuotaRuler.Split(input.Readings, TimeSpan.Zero);
            QuotaForecastV2Service.PriceWindows(windows, input.Calls.ToArray(), "round", TimeSpan.Zero, []);
            Check(new QuotaBacktest(windows).Origins.Count == 0, "Fixed-origin replay backdated the same vote.");
        }
        var timely = Replay(onTime, 4);
        Check(timely.Quality is { Next10.Tests: 1, ScoringClock: "event_replay", MethodVersion: "codex-joint-c3", RevisedTargets: 0 },
            "The on-time control must still be graded.");
        var copy = onTime with { Readings = [Read(1, 10) with { AvailableAt = At(4) }, .. onTime.Readings] };
        Check(Replay(copy, 4).Quality.Next10 == timely.Quality.Next10,
            "The later copy masked or multiplied the original.");
        var withBackfill = onTime with
        {
            Calls = [Call(1), Call(1, 3_000_000, "gpt-6.2-astra") with { AvailableAt = At(3) }, Call(2)]
        };
        var earlyOrigin = Replay(withBackfill, 1).Calibration!.Journal.Values.Single(j => j.Used == 10);
        var later = Replay(withBackfill, 4).Calibration!;
        Check(JsonSerializer.Serialize(earlyOrigin) == JsonSerializer.Serialize(later.Journal[earlyOrigin.Id]) &&
            earlyOrigin.UnitsPerHour == 50 && earlyOrigin.PrefixUnits.Count == 1 &&
            later.Scores.Values.Single().Ratio == 1, "Late call leaked into the prefix, speed, profile or meter.");
        var missing = onTime with { Calls = [Call(1) with { AvailableAt = At(4) }, Call(2)] };
        Check(Replay(missing, 4).Calibration!.Journal.Values.Single(j => j.Used == 10).UnitsPerPoint is null,
            "A late model attribution supplied a ruler before it existed.");
        var stale = new ForecastInput([Read(0, 0), Read(1, 10), Read(2, 20) with { Fetched = At(5) },
            Read(3, 30), Read(4, 40)], [Call(1), Call(2), Call(3), Call(4)], [], []);
        var shortRun = Replay(stale, 3).Calibration!.Journal.Values.Single(j => j.Used == 30);
        var longRun = Replay(stale, 5).Calibration!.Journal[shortRun.Id];
        Check(JsonSerializer.Serialize(shortRun) == JsonSerializer.Serialize(longRun),
            "A late intervening reading changed an earlier accessible prefix.");
        return Task.CompletedTask;
    }

    public static Task Boundaries()
    {
        ForwardScore Score(long difference, int final = 20)
        {
            var reads = new[] { Read(0, 0), Read(1, 10), Read(2, final) }
                .Select(r => r with { Earliest = r.At, Latest = r.At, VerifiedOpening = r.Used == 0 }).ToArray();
            var calls = new[] { Call(1, 500_000), Call(1, 125_000, "gpt-6.2-astra"),
                Call(2, 500_000 + difference), Call(2, 125_000, "gpt-6.2-astra") }
                .Select(c => c with { ChargeEarliest = c.At, ChargeLatest = c.At }).ToArray();
            var result = Replay(new(reads, calls, [], []), 2);
            return result.Calibration!.Scores.Values.Single(s => s.Horizon == "next10");
        }
        Check(Score(0) is { Hit: true, Outcome: "hit", ActualLow: 9, ActualHigh: 11, Joint.Outcome: "hit" },
            "M: exact 50/(50/11) failed at the shared edge.");
        Check(Score(-1).Outcome == "partial" && Score(1).Outcome == "partial" && Score(1_000_000).Outcome == "miss",
            "A neighboring disjoint or partial interval was widened into a hit.");
        // Supply all 90 displayed points of calls. With only 10 points this
        // would instead be a source-gap test, rejected before grading.
        Check(Score(8_000_000, 100) is { ActualHigh: null, Hit: false, Outcome: "partial", Pairs.Length: 0 },
            "The clipped upper endpoint became an exact label.");
        return Task.CompletedTask;
    }

    public static async Task Maturity()
    {
        var dir = Directory.CreateTempSubdirectory("quota-clock-label-");
        try
        {
            var repo = new TelemetryRepository(Path.Combine(dir.FullName, "test.db"));
            var input = new ForecastInput([Read(0, 0), Read(1, 10), Read(2, 20) with { Fetched = At(4) },
                Read(3, 0) with { Reset = Epoch.AddDays(8), AvailableAt = At(7) }],
                [Call(1), Call(2) with { AvailableAt = At(5) }], [], []);
            var result = Replay(input, 7);
            var archive = result.Calibration!;
            var next = archive.Scores.Values.Single(x => x.Horizon == "next10");
            var tail = archive.Scores.Values.Single(x => x.Horizon == "toWindowEnd");
            Check(next.End == At(2) && next.MaturedAt == At(5) &&
                tail.End == At(2) && tail.MaturedAt == At(7), "An effective endpoint was mistaken for label maturity.");
            Check(!QuotaCalibration.OriginScores(archive, next.Stream, At(4)).Any() &&
                QuotaCalibration.OriginScores(archive, next.Stream, At(5)).Single() == next &&
                QuotaCalibration.OriginScores(archive, next.Stream, At(7)).Count() == 2,
                "In-memory training used later target or reset evidence.");
            await repo.SaveCalibrationAsync(archive, default);
            foreach (var (minute, expected) in new[] { (2, 0), (4, 0), (5, 1), (6, 1), (7, 2) })
            {
                var restored = await repo.ReadCalibrationAsync(At(minute), default);
                Check(restored.Scores.Count == expected &&
                    restored.Spans.Values.Count(s => s.Kind == "window") == (minute == 7 ? 1 : 0),
                    $"Restart exposed a label before its evidence at +{minute}.");
            }
            var old = archive.Spans.Values.Single(s => s.Kind == "window");
            archive.Remember(archive.Spans, old.Id, old with { Units = 222, AvailableAt = At(8) });
            await repo.SaveCalibrationAsync(archive, default);
            var updated = await repo.ReadCalibrationAsync(At(8), default);
            Check(updated.SpansAt(At(7)).Single(s => s.Kind == "window").Units == old.Units &&
                updated.SpansAt(At(8)).Single(s => s.Kind == "window").Units == 222,
                "A same-end revision masked the predecessor before it was available.");
        }
        finally { dir.Delete(recursive: true); }
    }

    public static async Task Service()
    {
        var dir = Directory.CreateTempSubdirectory("quota-clock-service-");
        var path = Path.Combine(dir.FullName, "test.db");
        var repo = new TelemetryRepository(path);
        try
        {
            await repo.InitializeAsync();
            var start = DateTimeOffset.UtcNow.AddDays(1);
            if (start < Epoch) start = Epoch;
            var source = Path.Combine(dir.FullName, "fixture.jsonl");
            await repo.UpsertSessionAsync(new() { Provider = "codex", SessionId = "clock", SourcePath = source,
                StartedAt = start, LastEventAt = start });
            await repo.RecordCodexServiceTiersAsync(source, 0, 1, [new("clock", start, "standard", "gpt-6.2-sol")]);
            for (var t = 0; t <= 3; t++)
            {
                var time = start.AddMinutes(t);
                await repo.InsertQuotaSampleAsync($"reading-{t}", "codex", "clock", time,
                    new("primary", 10*t, 10080, start.AddDays(7), "pro", ProvenanceGrade.OfficialLive) { FetchedAt = time });
                if (t == 0) continue;
                TokenUsage usage = new(1_000_000, 0, 0, 0, 0, 1_000_000);
                TokenUsage sum = new(t*1_000_000, 0, 0, 0, 0, t*1_000_000);
                await repo.InsertTokenSampleAsync(new($"sample-{t}", "codex", "clock", time, sum, usage,
                    false, ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", "clock", time.UtcTicks),
                    TokenOrdinal = time.UtcTicks,
                    SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(time, sum, usage, null)
                });
            }
            var at = start.AddMinutes(3);
            var replay = QuotaForecastV2Service.Calculate(await repo.ReadQuotaForecastAsync(at, default), at);
            Check(replay.Quality.Next10.Tests == 2, "No valid controls in the native fixture.");
            await repo.SaveCalibrationAsync(replay.Calibration!, default);
            // The public capacity service must not issue or consume prediction
            // tickets, even when a previous installation left a replay journal.
            async Task CheckLiveCapacity(TelemetryRepository source, DateTimeOffset cutoff, double used)
            {
                var current = await new QuotaForecastV2Service(source).GetSnapshotAsync(cutoff);
                Check(current is { Calibration: null, Ruler.Joint: null, Capacity.Version: 1,
                        Quality: { MethodVersion: "codex-capacity-v1", ScoringClock: "none", Next10.Tests: 0 } }
                    && current.Window.UsedPercent == used,
                    "The capacity service consumed old predictions or lost the official reading.");
            }
            await CheckLiveCapacity(repo, start.AddMinutes(2), 20);
            Check((await repo.ReadCalibrationAsync(at, default, live: true)).Journal.Count == 0,
                "Reading a capacity window wrote a prediction ticket.");

            // Replay the old issue clock explicitly. Keep the persistence and
            // recovery checks separate from the production service contract.
            static async Task<QuotaForecastV2> ReplayTickets(TelemetryRepository source, DateTimeOffset cutoff) =>
                QuotaForecastV2Service.Calculate(await source.ReadQuotaForecastAsync(cutoff, default, live: true),
                    cutoff, archive: await source.ReadCalibrationAsync(cutoff, default, live: true));
            var initial = await ReplayTickets(repo, start.AddMinutes(2));
            Check(initial.Quality is { ScoringClock: "live", Next10.Tests: 0 } &&
                initial.Calibration!.Journal.Values.Single().IssuedAt == start.AddMinutes(2),
                "The isolated issue clock consumed replay tickets or back-issued earlier predictions.");
            await repo.SaveCalibrationAsync(initial.Calibration!, default);
            var restart = new TelemetryRepository(path);
            await CheckLiveCapacity(restart, at, 30);
            var after = await ReplayTickets(restart, at);
            Check(after.Quality.Next10.Tests == 1 && after.Calibration!.Scores.Values.Single().At == start.AddMinutes(2),
                "Only the signed prediction from minute two may mature after restart.");
            await restart.SaveCalibrationAsync(after.Calibration!, default);
            var again = await ReplayTickets(restart, at);
            Check(again.Quality.Next10.Tests == 1 && (await restart.ReadCalibrationAsync(at, default)).Scores.Count == 2,
                "Resuming mixed the live and event-time histories.");
            var prior = await restart.ReadCalibrationAsync(start.AddMinutes(1), default, live: true);
            Check(prior.Journal.Count == 0 && prior.Scores.Count == 0, "A future issue was visible in the past.");

            // A real persistence timestamp is an additional lower bound for online reads.
            var earlier = DateTimeOffset.UtcNow.AddDays(-1);
            var imported = new CalibrationArchive { Live = true };
            var sample = initial.Calibration!.Journal.Values.Single();
            imported.Remember(imported.Journal, "old", sample with
                { Id = "old", IssuedAt = earlier, At = earlier, AvailableAt = earlier });
            await restart.SaveCalibrationAsync(imported, default);
            Check(!(await restart.ReadCalibrationAsync(earlier, default, live: true)).Journal.ContainsKey("old"),
                "A late append was visible before its recorded_at.");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = repo.CalibrationFile, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO quota_forecast_journal(provider,record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,payload)
                SELECT provider,'c1',stream_key,regime_id,window_key,$legacy,event_at,recorded_at,'historical'
                FROM quota_forecast_journal LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$legacy", TelemetryRepository.ActiveCodexUsageLedgerGeneration == 1
                ? "codex-joint-c1" : "codex-joint-c1:ledger-2");
            Check(cmd.ExecuteNonQuery() == 1, "Missing prior-method fixture.");
            Check(!(await restart.ReadCalibrationAsync(at, default, live: true)).Journal.ContainsKey("c1") &&
                !(await restart.ReadCalibrationAsync(at, default)).Journal.ContainsKey("c1"), "C1 leaked into C3.");
            cmd.CommandText = "SELECT COUNT(*) FROM quota_forecast_journal WHERE method=$legacy AND payload='historical'";
            Check((long)cmd.ExecuteScalar()! == 1, "Prior method evidence was rewritten.");
        }
        finally
        {
            repo.ClearIdleConnectionPool();
            dir.Delete(recursive: true);
        }
    }
}
