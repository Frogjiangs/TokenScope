using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class QuotaCalibrationSpecs
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
    private const string Target = "gpt-6.2-astra";
    private const string Source = "gpt-6.2-sol";

    private static void Check(bool ok, string text)
    {
        if (!ok) throw new InvalidOperationException(text);
    }

    private static ForecastInput Series(int count, int policyChange = -1)
    {
        List<ForecastReading> observations = [];
        List<ForecastCall> calls = [];
        for (var n = 0; n < count; n++)
        {
            var from = Start.AddDays(n);
            var plan = policyChange >= 0 && n >= policyChange ? "plus" : "pro";
            for (var i = 0; i <= 20; i++)
            {
                var t = from.AddMinutes(i);
                observations.Add(new(t, t, from.AddDays(1), i, "codex_rollout", Plan: plan, Minutes: 1440, Earliest: t, Latest: t, VerifiedOpening: i == 0));
                if (i == 0) continue;
                var tokens = i <= 10 ? 4000000 : 3000000;
                calls.Add(new(t, i <= 10 ? Source : Target, "standard", tokens, 0, 0, 0, tokens, ChargeLatest: t));
            }
        }
        return new(observations, calls, [], []);
    }

    private static QuotaForecastV2 Project(ForecastInput input, CalibrationArchive? archive = null) =>
        QuotaForecastV2Service.Calculate(input, input.Readings[^1].At.AddHours(2),
            new(PromotionApproved: true), archive);

    public static Task Promotion()
    {
        var cold = Project(Series(1));
        Check(cold.Quality.ClosedWindows == 0 && cold.Quality.Promoted.Length == 0,
            "A cold model must start with card pricing.");
        var first = Series(1).Readings[0];
        var stutter = new ForecastInput([first], [], [], []);
        var a = Project(stutter);
        var b = Project(stutter with { Readings = [first, first with { At = first.At.AddMinutes(1),
            Reset = first.Reset.AddSeconds(4) }, first with { At = first.At.AddMinutes(2), Reset = first.Reset.AddSeconds(4) }] });
        Check(a.Window.WindowKey == b.Window.WindowKey && a.Window.ResetsAt != b.Window.ResetsAt,
            "Modal reset jitter duplicated a journal window.");
        var insufficient = Project(Series(4));
        Check(insufficient.Quality.Promoted.Length == 0, "Two paired windows promoted an unverified multiplier.");
        var pendingInput = Series(5);
        var pending = QuotaForecastV2Service.Calculate(pendingInput, pendingInput.Readings[^1].At.AddHours(2));
        Check(pending.Quality.Candidates.Any(e => e.ModelId == Target && e.Status == "candidate")
            && pending.Quality.Promoted.Length == 0 && !pending.Models.Single(x => x.ModelId == Target).Basis.Contains("calibrated"),
            "The approval boundary did not preserve the card.");
        var active = Project(pendingInput);
        var proof = active.Quality.Promoted.Single(x => x.ModelId == Target);
        // The price-per-point ratio is 600/200. The constrained reciprocal
        // direction is [3*9/11, 3*11/9], not a fraction of the pooled average.
        Check(proof is { Windows: 3, Pairs: 3, Blocks: 8 } && proof.Gain > proof.QuantizationFloor &&
            Math.Abs(proof.Low - 27d / 11) < 1e-10 && Math.Abs(proof.High - 11d / 3) < 1e-10 &&
            Math.Abs(proof.K - 2 * proof.Low * proof.High / (proof.Low + proof.High)) < 1e-10,
            "The third prospective pair did not use the joint direction bounds.");
        Check(active.Calibration!.Events.Values.Any(x => x.Model == Target && x.State == "promoted"),
            "No promotion event.");
        var m = active.Models.Single(x => x.ModelId == Target);
        Check(m.Basis.Contains("calibrated") && m.Scenarios.Any(x => x.Id == "card"),
            "Promoted main value did not preserve a card counterfactual.");
        var per = ((Estimate)m.TokensPerPoint).Value;
        Check(Math.Abs(per - 3000000) < .01 &&
            m.Scenarios.Single(x => x.Id == "card").TokensPerPoint is Estimate { Value: 2000000 },
            "A promoted target must use its own projection, preserving the card scenario.");
        Check(!QuotaCalibrationFit.Eligible(proof with { Windows = 2 }) &&
            !QuotaCalibrationFit.Eligible(proof with { Gain = .999 }) &&
            QuotaCalibrationFit.Eligible(proof with { Gain = 1, GainLow90 = .001 }) &&
            !QuotaCalibrationFit.Eligible(proof with { GainLow90 = 0 }) &&
            !QuotaCalibrationFit.Demote(proof with { Gain = -1, GainHigh90 = 0 }) &&
            QuotaCalibrationFit.Demote(proof with { Gain = -1, GainHigh90 = -.001 }),
            "Promotion/demotion must clear both the signed interval and practical threshold.");
        Check(Math.Abs(QuotaCalibrationFit.SignP(22, 8) - .016124801710247993) < 1e-12 &&
            Math.Abs(QuotaCalibrationFit.SignP(3, 1) - .625) < 1e-12, "Two-sided sign diagnostic changed.");
        var uncertain = QuotaCalibrationFit.ClusterBootstrap([(90, 10), (-20, 10), (-20, 10)]);
        Check(uncertain.Low < 0 && uncertain.High > 0, "Within-window pairs became independent trials.");
        // Exactly 13 of 256 resamples are negative: interpolation across atoms 13/14
        // used to flip the decision. Negating the gains must mirror the decision.
        (double Sum, int Count)[] boundary = [(-7.965434071083, 9), (14.017059764427, 7),
            (17.781604564930, 7), (12.227160016379, 7)];
        var discrete = QuotaCalibrationFit.ClusterBootstrap(boundary);
        var mirror = QuotaCalibrationFit.ClusterBootstrap(boundary.Select(w => (-w.Sum, w.Count)).ToArray());
        Check(discrete.Low < 0 && mirror.High == -discrete.Low &&
            !QuotaCalibrationFit.Eligible(proof with { GainLow90 = discrete.Low }) &&
            !QuotaCalibrationFit.Demote(proof with { Gain = -2, GainHigh90 = mirror.High }),
            "A discrete tail with more than five percent counterevidence crossed zero.");
        var roundoff = QuotaCalibrationFit.ClusterBootstrap([(2.22e-14, 1), (2.84e-14, 2), (22, 2)]);
        Check(roundoff.Low == 0 && !QuotaCalibrationFit.Eligible(proof with { GainLow90 = 1.58e-14 }) &&
            !QuotaCalibrationFit.Demote(proof with { Gain = -2, GainHigh90 = -1.58e-14 }),
            "Floating-point ties cannot promote or demote a candidate.");
        // A hard incompatibility is not a label. Exercise demotion with
        // newly observed, comparable paired errors in independent windows.
        var contrary = Enumerable.Range(0, 5).Select(i => ($"opposite-{i}",
            new PairedError(Target, 2 + i, 8 + i, 10))).ToArray();
        var reversal = QuotaCalibrationFit.Compare(Target, proof.K, new(proof.Low, proof.High), 5, contrary);
        Check(QuotaCalibrationFit.Demote(reversal) && reversal.Gain == -6 && reversal.GainHigh90 == -6,
            "Paired counterevidence failed the symmetric demotion path.");
        Console.WriteLine($"Paired synthetic: {proof.Windows} windows; {proof.CardMape:F2} -> {proof.CandidateMape:F2}; lower {proof.GainLow90:F2}pp, floor {proof.PracticalFloor:F2}pp. Demotion: {reversal.Gain:F2}pp [{reversal.GainLow90:F2},{reversal.GainHigh90:F2}].");
        return Task.CompletedTask;
    }

    public static Task Regimes()
    {
        ScoringOrigins();
        var fresh = Project(Series(5, 4));
        Check(fresh.Quality is { Source: "previous_regime", ClosedWindows: 0 },
            "The first new-regime window must borrow only dimensionless evidence.");
        var next = Project(Series(6, 4));
        Check(next.Quality is { Source: "current_regime", ClosedWindows: 1 } &&
            next.Quality.Promoted.Length == 0, "Old-regime results leaked into the second new window.");
        var gaps = Series(5);
        var unknown = gaps.Calls.Where(c => c.At < Start.AddDays(2) || c.At >= Start.AddDays(3)).ToArray();
        var measured = Project(gaps with { Calls = unknown });
        var fit = new QuotaCalibrationFit(measured.Calibration!, "local:codex:primary", measured.Quality.RegimeId,
            Start.AddDays(4).AddMinutes(40), false);
        Check(fit.Adjacent.Count == 1, "An unmeasurable window was skipped to invent an adjacent ratio.");
        var four = Project(Series(4));
        var five = Project(Series(5));
        var lower = four.Calibration!;
        var higher = five.Calibration!;
        Check(lower.Journal.All(kv => JsonSerializer.Serialize(kv.Value) ==
            JsonSerializer.Serialize(higher.Journal[kv.Key])), "A later window changed a frozen forecast.");
        Check(lower.Scores.All(kv => JsonSerializer.Serialize(kv.Value) ==
            JsonSerializer.Serialize(higher.Scores[kv.Key])), "A future outcome changed a mature score.");
        Check(lower.Journal.Values.Any(x => x.Trigger == "hour") &&
            lower.Journal.Values.Any(x => x.Trigger == "jump"), "Missing an hourly or crossing trigger.");
        Check(lower.Scores.Values.All(x => x.End > x.At), "A score predates its own forecast.");
        var example = next.Quality.Trend.Single();
        CalibrationTrend Trend(double v) => example with { SignedError = v };
        Check(QuotaCalibrationFit.Drift([Trend(1), Trend(-1), Trend(5), Trend(6)]).State == "alert" &&
            QuotaCalibrationFit.Drift([Trend(1), Trend(-1), Trend(-5), Trend(6)]).State == "candidate" &&
            QuotaCalibrationFit.Drift([Trend(1), Trend(-1), Trend(5), Trend(0)]).State == "none",
            "Calendar drift check mixed signs or included the tested windows.");
        return Task.CompletedTask;
    }

    private static void ScoringOrigins()
    {
        var series = Series(1);
        var opening = series.Readings[0];
        var nextDay = Start.AddDays(1);
        ForecastInput Stretch(int hours, bool settled = true)
        {
            DateTimeOffset At(DateTimeOffset t) => t > Start.AddMinutes(10) ? t.AddHours(hours) : t;
            var calls = series.Calls.Select(c =>
            {
                var amount = c.At == Start.AddMinutes(11) ? 500_000 : 1_000_000;
                return c with { At = At(c.At), ChargeLatest = At(c.At), Model = Source, Tokens = amount, Input = amount };
            }).Append(new(Start.AddMinutes(10.5), Source, "standard", 500_000, 0, 0, 0, 500_000,
                ChargeLatest: settled ? Start.AddMinutes(10.5) : null));
            return new([.. series.Readings.Select(r => r with { At = At(r.At), Fetched = At(r.At), Earliest = At(r.At), Latest = At(r.At) }),
                opening with { At = nextDay, Fetched = nextDay, Reset = nextDay.AddDays(1), Earliest = nextDay, Latest = nextDay }],
                calls.OrderBy(c => c.At).ToArray(), [], []);
        }
        QuotaCalibrationFit Fit(QuotaForecastV2 result) => new(result.Calibration!, "local:codex:primary",
            result.Quality.RegimeId, nextDay, false);
        // Hold occurrence and price fixed. Without a deadline the split call
        // can straddle every later crossing; preserve it without grading them.
        foreach (var delay in new[] { 0, 16 })
        {
            var unknown = Project(Stretch(delay, settled: false));
            var window = unknown.Calibration!.Spans.Values.Single(s => s.Kind == "window");
            Check(unknown.Calibration.Scores.Count == 0 && Fit(unknown) is { Next.Count: 0, Tail.Count: 0 } &&
                window.Quality.Contains("source_gap") && window.Meter is { Source.Responses: 21 } meter &&
                meter.Usage.Sum(u => u.Tokens) == 20_000_000 &&
                meter.Usage.Any(u => u.At == Start.AddMinutes(10.5) && u.Tokens == 500_000 &&
                    u.Latest == DateTimeOffset.MaxValue),
                "The unsettled split was lost or assigned to a crossing without evidence.");
        }
        var normal = Project(Stretch(0));
        var delayed = Stretch(16);
        var idle = Project(delayed);
        var archive = idle.Calibration!;
        var hours = archive.Journal.Values.Where(x => x.Trigger == "hour" && x.Used == 10).ToArray();
        var fit = Fit(idle);
        var baseline = Fit(normal);
        Check(hours.Length == 16 && fit.Next.Count == 10 && fit.Tail.Count == 19 &&
            fit.Next == baseline.Next && fit.Tail == baseline.Tail && idle.Validation == normal.Validation &&
            idle.Quality.Trend.Single().PointsMape.Equals(normal.Quality.Trend.Single().PointsMape),
            "Sixteen hours on the same plateau changed votes, interval endpoints or errors.");
        var tenth = archive.Scores.Values.Single(x => x.At == Start.AddMinutes(10) && x.Horizon == "next10");
        Check(archive.Scores.Count == 29 && tenth.Tokens == 10_000_000 && tenth.Ratio == 1,
            "An hourly snapshot scored or discarded the call between crossing and hour.");
        // Reopening an older archive must not revive a truncated label or a repeated crossing.
        foreach (var log in new[] { hours[0], hours[1] with { Trigger = "jump" } })
        {
            archive.Journal[log.Id] = log;
            var id = $"score:{log.Id}:next10";
            archive.Scores[id] = tenth with { Id = id, At = log.At, Ratio = .5, SignedError = -.5, Hit = false };
        }
        Check(Fit(idle).Next == baseline.Next && Project(delayed, archive).Validation == normal.Validation,
            "A legacy duplicate entered the interval or quality totals after restart.");
        var atHour = Stretch(0);
        var aligned = Project(atHour with
        {
            Readings = [.. atHour.Readings.SkipLast(1).Select(r => r with
                { At = r.At.AddMinutes(50), Fetched = r.Fetched.AddMinutes(50), Earliest = r.At.AddMinutes(50), Latest = r.At.AddMinutes(50) }), atHour.Readings[^1]],
            Calls = atHour.Calls.Select(c => c with { At = c.At.AddMinutes(50), ChargeLatest = c.At.AddMinutes(50) }).ToArray()
        });
        Check(aligned.Calibration!.Journal.Values.Count(x => x.Trigger == "jump_hour") == 1 &&
            aligned.Validation == normal.Validation, "A real crossing on the hour must count exactly once.");

        var gap = delayed with { Calls = delayed.Calls.Where(c => c.At != Start.AddHours(16).AddMinutes(15)).ToArray() };
        var clean = Project(gap);
        Check(Fit(clean) is { Next.Count: 4, Tail.Count: 5 } && clean.Validation.RollingMape == 0 &&
            clean.Calibration!.Scores.Values.All(s => s.At >= Start.AddHours(16).AddMinutes(15) ||
                s.End < Start.AddHours(16).AddMinutes(15)), "An external jump leaked into forward calibration.");
        var windows = QuotaRuler.Split(gap.Readings, TimeSpan.Zero);
        QuotaForecastV2Service.PriceWindows(windows, gap.Calls.ToArray(), "round", TimeSpan.Zero, []);
        var fixedOrigins = new QuotaBacktest(windows);
        Check(fixedOrigins.Origins.Count == 0 && fixedOrigins.Validation.RollingMape is null,
            "Fixed-origin scoring crossed a no_local_usage jump.");
    }

    public static async Task AppendOnly()
    {
        var dir = Directory.CreateTempSubdirectory("quota-journal");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(dir.FullName, "telemetry.db"));
            var data = Series(5);
            var first = Project(data).Calibration!;
            await repository.SaveCalibrationAsync(first, default);
            var at = data.Readings[^1].At.AddHours(2);
            var restored = await repository.ReadCalibrationAsync(at, default);
            Check(restored.Journal.Count == first.Journal.Count && restored.Scores.Count == first.Scores.Count
                && restored.Spans.Count == first.Spans.Count && restored.Events.Count == first.Events.Count,
                "Restart lost persisted calibration evidence.");
            var before = restored.Spans.Count;
            var changed = restored.Spans.Values.First(x => x.Kind == "block");
            var again = Project(data, restored);
            await repository.SaveCalibrationAsync(again.Calibration!, default);
            restored.Remember(restored.Spans, changed.Id, changed with { Quality = ["backfilled"] });
            await repository.SaveCalibrationAsync(restored, default);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = repository.CalibrationFile, Pooling = false
            }.ToString());
            db.Open();
            using var c = db.CreateCommand();
            c.CommandText = "SELECT COUNT(*) FROM quota_calibration_spans";
            Check((long)c.ExecuteScalar()! == before + 1, "Replay duplicated facts or discarded a revision.");
            c.CommandText = "SELECT COUNT(*) FROM quota_calibration_spans WHERE supersedes IS NOT NULL";
            Check((long)c.ExecuteScalar()! == 1, "Correction did not reference its predecessor.");
            // A8-APPEND-ONLY-NEGATIVE-TEST: writable, newly created temp_db; compare all four tables after every attempt.
            AssertAppendOnly(c, """
                SELECT 'spans', * FROM quota_calibration_spans
                UNION ALL SELECT 'journal', * FROM quota_forecast_journal
                UNION ALL SELECT 'scores', * FROM quota_forecast_scores
                UNION ALL SELECT 'events', * FROM quota_calibration_events ORDER BY 1, 2
                """,
                ("quota_calibration_spans", "DELETE FROM quota_calibration_spans"),
                ("quota_calibration_spans", "UPDATE quota_calibration_spans SET payload='tampered'"),
                ("quota_forecast_journal", "DELETE FROM quota_forecast_journal"),
                ("quota_forecast_journal", "UPDATE quota_forecast_journal SET payload='tampered'"),
                ("quota_forecast_scores", "DELETE FROM quota_forecast_scores"),
                ("quota_forecast_scores", "UPDATE quota_forecast_scores SET payload='tampered'"),
                ("quota_calibration_events", "DELETE FROM quota_calibration_events"),
                ("quota_calibration_events", "UPDATE quota_calibration_events SET payload='tampered'"));

            // A foreign provider with colliding method, key and predecessor must
            // neither hide a Codex row nor be deserialized as Codex evidence.
            foreach (var name in new[] { "quota_calibration_spans", "quota_forecast_journal",
                "quota_forecast_scores", "quota_calibration_events" })
            {
                c.CommandText = name switch
                {
                    "quota_calibration_spans" => "INSERT INTO quota_calibration_spans SELECT NULL,'claude',record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,'foreign',id FROM quota_calibration_spans ORDER BY id DESC LIMIT 1",
                    "quota_forecast_journal" => "INSERT INTO quota_forecast_journal SELECT NULL,'claude',record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,'foreign',id FROM quota_forecast_journal ORDER BY id DESC LIMIT 1",
                    "quota_forecast_scores" => "INSERT INTO quota_forecast_scores SELECT NULL,'claude',record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,'foreign',id FROM quota_forecast_scores ORDER BY id DESC LIMIT 1",
                    "quota_calibration_events" => "INSERT INTO quota_calibration_events SELECT NULL,'claude',record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,'foreign',id FROM quota_calibration_events ORDER BY id DESC LIMIT 1",
                    _ => throw new InvalidOperationException(name)
                };
                Check(c.ExecuteNonQuery() == 1, "Missing provider collision fixture in " + name);
            }
            var isolated = await repository.ReadCalibrationAsync(at, default);
            Check(isolated.Spans.Count == before && isolated.Journal.Count == first.Journal.Count &&
                isolated.Scores.Count == first.Scores.Count && isolated.Events.Count == first.Events.Count &&
                isolated.Spans[changed.Id].Quality.SequenceEqual(["backfilled"]),
                "A different provider superseded or replaced Codex evidence.");
            isolated.Remember(isolated.Spans, changed.Id, isolated.Spans[changed.Id]);
            await repository.SaveCalibrationAsync(isolated, default);
            c.CommandText = "SELECT COUNT(*) FROM quota_calibration_spans WHERE provider='codex'";
            Check((long)c.ExecuteScalar()! == before + 1, "Foreign evidence polluted the Codex revision chain.");
            var newest = data with
            {
                Readings = data.Readings.Where(r => r.At >= Start.AddDays(4)).ToArray(),
                Calls = data.Calls.Where(r => r.At >= Start.AddDays(4)).ToArray()
            };
            var opening = Project(newest with { Readings = [newest.Readings[0]], Calls = [] },
                await repository.ReadCalibrationAsync(newest.Readings[0].At, default));
            Check(opening.Ruler.Basis == "previous_window" && opening.Ruler.PairedTokens > 0,
                "Rotating raw sources lost the previous ruler before the first new jump.");
            var resumed = Project(newest, await repository.ReadCalibrationAsync(at, default));
            Check(resumed.Quality.ClosedWindows == 4 &&
                resumed.Quality.Promoted.Any(x => x.ModelId == Target),
                "Raw rotation must not discard historical decision evidence.");
        }
        finally { dir.Delete(recursive: true); }
    }

    internal static void AssertAppendOnly(SqliteCommand cmd, string snapshot, params (string Table, string Sql)[] attempts)
    {
        foreach (var (table, sql) in attempts)
        {
            var before = ReadAll();
            cmd.CommandText = sql;
            try
            {
                cmd.ExecuteNonQuery();
                throw new InvalidOperationException("Mutation accepted on " + table);
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 1811 &&
                ex.Message.Contains(table + " is append-only", StringComparison.Ordinal)) { }
            var after = ReadAll();
            Check(before.Count == after.Count && before.Zip(after).All(p => p.First.SequenceEqual(p.Second)),
                "Row count or stored values changed after " + sql);
        }

        List<object[]> ReadAll()
        {
            cmd.CommandText = snapshot;
            using var reader = cmd.ExecuteReader();
            var rows = new List<object[]>();
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(values);
            }
            return rows;
        }
    }

    // tests/test-quota-calibration-generations.ps1 runs each phase in a separate built process.
    internal static async Task ArchiveProbe(int generation, string directory, string phase)
    {
        Check(generation == TelemetryRepository.ActiveCodexUsageLedgerGeneration, "Wrong ledger build.");
        var repository = new TelemetryRepository(Path.Combine(directory, "telemetry.db"));
        var archive = await repository.ReadCalibrationAsync(DateTimeOffset.MaxValue, default);
        string Counts(CalibrationArchive a) => $"spans={a.Spans.Count} journal={a.Journal.Count} scores={a.Scores.Count} events={a.Events.Count}";
        Console.WriteLine($"ledger={generation} {phase} initial {Counts(archive)}");
        if (phase == "inspect") return;
        Check(phase is "seed" or "resume", "Unknown calibration probe phase.");

        // Same keys, different costs and different decisions in the two builds.
        var input = Series(5);
        input = input with { Calls = input.Calls.Select(c => c with
            { Input = c.Input * generation, Tokens = c.Tokens * generation }).ToArray() };
        var at = input.Readings[^1].At.AddHours(2);
        var options = new QuotaForecastV2Service.Options(PromotionApproved: generation == 1);
        var expected = QuotaForecastV2Service.Calculate(input, at, options).Calibration!;
        if (phase == "seed")
        {
            Check(archive.Spans.Count + archive.Journal.Count + archive.Scores.Count + archive.Events.Count == 0,
                "Calibration leaked across ledger generations before the first forecast.");
            var rebuilt = QuotaForecastV2Service.Calculate(input, at, options, archive).Calibration!;
            await repository.SaveCalibrationAsync(rebuilt, default);
            archive = await repository.ReadCalibrationAsync(at, default);
        }
        static bool Matches<T>(Dictionary<string, T> want, Dictionary<string, T> got) =>
            want.Count > 0 && want.Count == got.Count && want.All(x => got.TryGetValue(x.Key, out var row)
                && JsonSerializer.Serialize(x.Value) == JsonSerializer.Serialize(row));
        Check(Matches(expected.Spans, archive.Spans) && Matches(expected.Journal, archive.Journal) &&
            Matches(expected.Scores, archive.Scores) && Matches(expected.Events, archive.Events),
            "Ledger restart lost or replaced same-key calibration evidence.");
        Console.WriteLine($"PASS ledger={generation} {phase} {Counts(archive)}");
    }
}
