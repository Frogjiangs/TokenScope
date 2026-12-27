using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class QuotaA28ScoringSpecs
{
    // Live reads check the writer's real recorded_at. Keep simulated times
    // beyond that clock without changing the machine time.
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UtcNow.AddDays(2);
    private static DateTimeOffset T(double minute) => Epoch.AddMinutes(minute);
    private static ForecastReading Read(int minute, double used, int reset, int? seen = null, bool hard = false) =>
        new(T(minute), T(minute), T(reset), used, "codex_rollout", "synthetic", Minutes: 300, Session: "s",
            Earliest: hard ? T(minute) : null, Latest: hard ? T(minute) : null, VerifiedOpening: hard && used == 0,
            AvailableAt: seen is { } at ? T(at) : null);
    private static ForecastCall Call(double minute, int units = 50, int? due = null, int? seen = null) =>
        new(T(minute), "gpt-6.2-sol", "standard", units * 20_000L, 0, 0, 0, units * 20_000L, Account: "synthetic",
            ChargeEarliest: due is { } a ? T(a) : null, ChargeLatest: due is { } b ? T(b) : null,
            AvailableAt: seen is { } at ? T(at) : null);
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("quota-c3-");
        public TelemetryRepository Reopen() => new(Path.Combine(_folder.FullName, "fixture.db"));
        public async Task<QuotaForecastV2> Run(ForecastInput input, int minute, bool live = true)
        {
            var repo = Reopen();
            var data = await repo.ReadCalibrationAsync(T(minute), default, live);
            var result = QuotaForecastV2Service.Calculate(input, T(minute), archive: data);
            await repo.SaveCalibrationAsync(data, default);
            return result;
        }
        public string[] Stored(string table)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Reopen().CalibrationFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT id,record_key,method,payload,supersedes FROM {table} ORDER BY id";
            using var rows = cmd.ExecuteReader();
            var result = new List<string>();
            while (rows.Read())
                result.Add(JsonSerializer.Serialize(new { id = rows.GetInt64(0), key = rows.GetString(1),
                    method = rows.GetString(2), payload = rows.GetString(3),
                    parent = rows.IsDBNull(4) ? null : (long?)rows.GetInt64(4) }));
            return result.ToArray();
        }
        public void Dispose() => _folder.Delete(recursive: true);
    }

    public static async Task Opening()
    {
        foreach (var seen in new[] { 8, 13 })
        {
            var reads = new[] { 0, 10, 20, 30, 40, 20, 25, 30, 35 }
                .Select((y, i) => Read(i, y, 10, hard: true));
            var calls = Enumerable.Range(1, 4).Select(i => Call(i, 50, i));
            ForecastInput input = new([.. reads, Read(11, 0, 310, hard: true), Read(12, 10, 310, hard: true)],
                [.. calls, Call(4, 40, 6, seen), Call(6, 10, 6), Call(7, 50, 7), Call(8, 50, 8), Call(12, 50, 12)], [], []);
            using var db = new Fixture();
            await db.Run(input, 9);
            var early = await db.Run(input, 12);
            var final = await db.Run(input, 14);
            CalibrationSpan Low(CalibrationArchive a, int t) => a.SpansAt(T(t)).Single(s => s.Kind == "window" && s.Start == T(5));
            var expected = seen == 8 ? 150 : 110;
            Check(Low(early.Calibration!, 12).Meter!.Usage.Sum(u => u.Low) == expected, "Opening evidence leaked into t12.");
            var persisted = await db.Reopen().ReadCalibrationAsync(T(14), default, live: true);
            var low = Low(persisted, 14);
            Check(Low(persisted, 12).Meter!.Usage.Sum(u => u.Low) == expected && low.End == T(10) &&
                low.AvailableAt == T(Math.Max(10, seen)) && low.Meter!.Source.Responses == 4 &&
                low.Meter.Usage.Sum(u => u.Low) == 150 && final.Ruler.Joint?.Status == "optimal",
                "The closed view lost a carry-in, its physical end or its original availability.");

            var windows = QuotaRuler.Split(input.Readings, TimeSpan.Zero);
            QuotaForecastV2Service.PriceWindows(windows, input.Calls.ToArray(), "round", TimeSpan.Zero, []);
            var segment = windows.Single(w => w.First.At == T(5));
            var clock = new QuotaScoreClock(segment);
            Check(clock.Prefix(T(10), T(12))!.OpeningDebits.Length == (seen == 8 ? 1 : 0) &&
                clock.Prefix(T(10), T(14))!.OpeningDebits.Length == 1 && clock.Index.Usage(null, T(10)).Units == 110,
                "A visible opening debit was dropped, cloned as activity or applied too early.");
            Console.WriteLine($"Opening +{seen}: +12={expected}; +14=150, 4 responses; end=10 known={Math.Max(10, seen)}.");
        }
    }

    public static async Task Revisions()
    {
        ForecastInput input = new([Read(0, 0, 5), Read(1, 10, 5), Read(2, 20, 5)],
            [Call(1), Call(1.5, seen: 4), Call(2)], [], []);
        using var frequent = new Fixture();
        using var sparse = new Fixture();
        await frequent.Run(input, 1);
        await sparse.Run(input, 1);
        var issued = frequent.Stored("quota_forecast_journal").Single();
        Check(issued == sparse.Stored("quota_forecast_journal").Single(), "Issuance differs across cadences.");
        var first = await frequent.Run(input, 2);
        var initial = frequent.Stored("quota_forecast_scores").Single();
        Check(first.Quality is { RevisedTargets: 0, Next10.Hits: 1 } && first.Validation.RollingMape == 0,
            "The timely first assessment was suppressed.");
        var often = await frequent.Run(input, 6);
        var once = await sparse.Run(input, 6);
        var replay = QuotaForecastV2Service.Calculate(input, T(6));
        foreach (var snapshot in new[] { often, once, replay })
        {
            Check(snapshot.Quality is { MethodVersion: "codex-joint-c3", Next10: { Hits: 0, Tests: 1 },
                ToWindowEnd: { Hits: 0, Tests: 1 }, Promoted.Length: 0 } &&
                snapshot.Validation is { RollingMape: 100, TokenMape: 50 } &&
                snapshot.Ruler.UnitsPerPoint is Estimate { High: 15 }, "Refresh cadence changed current accuracy or training.");
            Check(snapshot.Calibration!.Scores.Values.Count == 2 && snapshot.Calibration.Scores.Values.All(s =>
                s.Units == 100 && s.Tokens == 2_000_000 && s.FutureUnits.Values.Single() == 100 &&
                s.FutureTokens.Values.Single() == 2_000_000 && s.TargetAvailableAt == T(4)),
                "Horizons used different settled calls.");
        }
        Check(often.Quality.RevisedTargets == 1 && once.Quality.RevisedTargets == 0, "A first label counted as a correction.");
        var rows = frequent.Stored("quota_forecast_scores");
        Check(rows.Length == 3 && rows[0] == initial && issued == frequent.Stored("quota_forecast_journal")[0],
            "The frozen journal or original assessment was rewritten.");
        var restored = await frequent.Reopen().ReadCalibrationAsync(T(6), default, live: true);
        var next = restored.Scores.Values.Single(s => s.Horizon == "next10");
        var original = restored.ScoreAt(next.Id, T(2));
        Check(original is { Revision: 0, Units: 50, Hit: true } && next is { Revision: 1, Units: 100, Hit: false } &&
            QuotaCalibration.OriginScores(restored, next.Stream, T(2)).Single() == original &&
            new QuotaCalibrationFit(restored, next.Stream, next.Regime, T(6), false).Next.Ratio is { Low: 2, High: 2 },
            "An as-of query lost the initial observation or fitted both versions.");
        var repeated = await frequent.Run(input, 7);
        Check(repeated.Quality.RevisedTargets == 1 && rows.SequenceEqual(frequent.Stored("quota_forecast_scores")),
            "An unchanged read appended another revision.");
        // One more genuine correction revises BOTH targets. It is not three votes.
        var added = input with { Calls = [.. input.Calls, Call(1.75, seen: 8)] };
        var twice = await frequent.Run(added, 8);
        Check(twice.Quality.RevisedTargets == 2 && twice.Quality.Next10.Tests == 1 &&
            twice.Calibration!.Scores.Values.All(s => s.Units == 150) &&
            (await frequent.Reopen().ReadCalibrationAsync(T(6), default, live: true)).Scores.Values.All(s => s.Units == 100),
            "A later correction changed a past cutoff or inflated the revised target count.");
        Console.WriteLine("C3 live frequent/sparse + replay: 100 units each; 100% point / 50% token MAPE; revised targets 0 -> 1 -> 2.");
    }

    public static async Task Withdrawals()
    {
        ForecastInput input = new([Read(0, 0, 3), Read(1, 10, 3), Read(2, 20, 3)],
            [Call(1), Call(1.5, seen: 4) with { Model = "future-unpriced" }, Call(2)], [], []);
        var rotated = input with { Calls = [Call(1), Call(2)] };
        var repaired = input with { Calls = [Call(1), Call(1.5, seen: 9), Call(2)] };
        using var sparse = new Fixture();
        await sparse.Run(input, 1);
        var ungraded = await sparse.Run(input, 6);
        Check(ungraded.Quality is { Next10.Tests: 0, ToWindowEnd.Tests: 0, WithdrawnTargets: 0, RevisedTargets: 0 },
            "A never-graded label is not a withdrawal.");

        foreach (var gradeTail in new[] { false, true })
        {
            using var db = new Fixture();
            await db.Run(input, 1);
            var original = await db.Run(input, 2);
            if (gradeTail) await db.Run(input, 3);
            var n = gradeTail ? 2 : 1;
            var before = db.Stored("quota_forecast_scores");
            Check(before.Length == n && original.Quality.Next10.Hits == 1, "Missing initial assessment.");
            var held = await db.Run(input, 6);
            var history = db.Stored("quota_forecast_scores");
            Check(history.Length == 2*n && history.Take(n).SequenceEqual(before) &&
                held.Quality.WithdrawnTargets == n && held.Quality.RevisedTargets == 0 &&
                held.Quality.Next10.Tests == 0 && held.Quality.ToWindowEnd.Tests == 0 &&
                held.Validation is { NTests: 0, RollingMape: null, TokenMape: null } &&
                held.Quality.Trend.Single().PointsMape is Unavailable,
                "A withdrawal overwrote an old assessment or leaked into current accuracy.");
            var hold = await db.Run(input, 7);
            var noProof = await db.Run(rotated, 8);
            Check(hold.Quality.WithdrawnTargets == n && noProof.Quality.WithdrawnTargets == n &&
                noProof.Quality.ToWindowEnd.Tests == 0 && history.SequenceEqual(db.Stored("quota_forecast_scores")),
                "Repeated reads or loss of the pending source manufactured a revision.");
            var resolved = await db.Run(repaired, 9);
            var restored = await db.Run(repaired, 10);
            Check(resolved.Quality is { Next10.Tests: 1, ToWindowEnd.Tests: 1, WithdrawnTargets: 0 } &&
                restored.Quality.RevisedTargets == n && restored.Quality.WithdrawnTargets == 0 &&
                restored.Validation is { RollingMape: 100, TokenMape: 50 } &&
                db.Stored("quota_forecast_scores").Length == 2*n + 2,
                "Restoring the same occurrence did not restore one contribution per horizon.");
            var archive = await db.Reopen().ReadCalibrationAsync(T(10), default, live: true);
            var next = archive.Scores.Values.Single(s => s.Horizon == "next10");
            var pending = archive.ScoreAt(next.Id, T(6));
            Check(next is { Revision: 2, Withdrawal: null, Units: 100 } &&
                pending is { Revision: 1, Withdrawal.Reason: "unpriced_model", Pairs.Length: 0 } &&
                pending.Withdrawal.KnownAt == T(4) && pending.Withdrawal.Unresolved.Single().At == T(1.5) &&
                archive.ScoreAt(next.Id, T(2)) is { Revision: 0, Hit: true, Units: 50 } &&
                !QuotaCalibration.OriginScores(archive, next.Stream, T(7)).Any() &&
                new QuotaCalibrationFit(archive, next.Stream, next.Regime, T(7), false) is
                    { Next.Count: 0, Tail.Count: 0, Evidence.Count: 0 } &&
                new QuotaCalibrationFit(archive, next.Stream, next.Regime, T(10), false) is
                    { Next.Count: 1, Tail.Count: 1, Next.Ratio.Low: 2 },
                "Restart lost the effective initial, pending or recovered version.");
            Console.WriteLine($"C3: {n} initial -> {n} pending -> {n} revised, 0 pending; two valid horizons.");
        }

        using var absent = new Fixture();
        await absent.Run(input, 1);
        await absent.Run(input, 2);
        var lost = await absent.Run(input with { Calls = [Call(1)] }, 6);
        Check(lost.Quality is { WithdrawnTargets: 0, RevisedTargets: 0, Next10.Hits: 1 } &&
            absent.Stored("quota_forecast_scores").Length == 1, "Rotation alone invalidated an observation.");
        var truncated = await absent.Run(input with { Calls = [Call(2)], Readings = [Read(2, 20, 3)] }, 7);
        Check(truncated.Quality is { WithdrawnTargets: 0, RevisedTargets: 0, Next10.Hits: 1 } &&
            absent.Stored("quota_forecast_scores").Length == 1, "Lost input history erased a signed origin.");

        using var settlement = new Fixture();
        var straddler = Call(1.5, seen: 4) with { ChargeEarliest = T(1.5), ChargeLatest = T(2.5) };
        var unclear = input with
        {
            Readings = [Read(0, 0, 3, hard: true), Read(1, 10, 3, hard: true), Read(2, 20, 3, hard: true)],
            Calls = [Call(1, due: 1), straddler, Call(2, due: 2)]
        };
        await settlement.Run(unclear, 1);
        await settlement.Run(unclear, 2);
        Check((await settlement.Run(unclear, 6)).Quality is { Next10.Tests: 0, WithdrawnTargets: 1 },
            "An explicitly late unsettled debit was silently assigned to a past target.");
        var precise = unclear with { Calls = [Call(1, due: 1), Call(1.5, due: 2, seen: 8), Call(2, due: 2)] };
        Check((await settlement.Run(precise, 8)).Quality is { Next10.Tests: 1, WithdrawnTargets: 0, RevisedTargets: 1 },
            "A confirmed settlement failed to recover the original target.");
    }

    public static async Task MixedEvidence()
    {
        foreach (var reverse in new[] { false, true })
        foreach (var (arm, priced, outside) in new[]
        {
            ("card", false, false), ("due", false, false), ("mixed", false, false),
            ("mixed", false, true), ("mixed", true, false), ("mixed", true, true)
        })
        {
            var hard = arm != "card";
            var first = Call(1, due: hard ? 1 : null);
            var last = Call(2, due: hard ? 2 : null);
            var extra = Call(1.5, due: arm == "due" ? 2 : null, seen: 4) with
                { Model = priced ? first.Model : "future-unpriced" };
            ForecastInput input = new([Read(0, 0, 5, hard: hard), Read(1, 10, 5, hard: hard),
                Read(2, 20, 5, hard: hard)], [first, extra, last], [], []);
            if (reverse) input = input with
                { Calls = input.Calls.Reverse().ToArray(), Readings = input.Readings.Reverse().ToArray() };
            using var frequent = new Fixture();
            using var sparse = new Fixture();
            await frequent.Run(input, 1);
            await sparse.Run(input, 1);
            var initial = await frequent.Run(input, 2);
            var original = frequent.Stored("quota_forecast_scores").Single();
            Check(initial.Quality.Next10 is { Hits: 1, Tests: 1 } &&
                frequent.Stored("quota_forecast_journal")[0] == sparse.Stored("quota_forecast_journal").Single(),
                "The two paths did not start with the same signed forecast.");
            var held = await frequent.Run(input, 6);
            var later = await sparse.Run(input, 6);
            var cold = QuotaForecastV2Service.Calculate(input, T(6));
            foreach (var result in new[] { held, later, cold })
                Check(result.Quality is { Next10.Tests: 0, ToWindowEnd.Tests: 0, RevisedTargets: 0 } &&
                    result.Validation is { NTests: 0, RollingMape: null, TokenMape: null } &&
                    result.Quality.WithdrawnTargets == (ReferenceEquals(result, held) ? 1 : 0),
                    $"A {arm} label depended on refresh cadence.");
            var rows = frequent.Stored("quota_forecast_scores");
            var db = await frequent.Reopen().ReadCalibrationAsync(T(6), default, live: true);
            var score = db.Scores.Values.Single();
            Check(rows.Length == 2 && rows[0] == original && score is { Revision: 1, Outcome: "withdrawn" } &&
                score.Withdrawal?.KnownAt == T(4) && score.Withdrawal.Unresolved.Single().At == T(1.5) &&
                QuotaCalibration.OriginScores(db, score.Stream, T(2)).Single() is { Units: 50, Hit: true } &&
                !QuotaCalibration.OriginScores(db, score.Stream, T(6)).Any() &&
                new QuotaCalibrationFit(db, score.Stream, score.Regime, T(6), false) is
                    { Next.Count: 0, Tail.Count: 0, Evidence.Count: 0 }, "Restart lost an original or trained a held label.");
            // Keep both databases alive through the same sequence. Only
            // the immutable t2 grade and the resulting counters differ.
            var events = frequent.Stored("quota_calibration_events");
            Check(events.Length == 1 && events.SequenceEqual(sparse.Stored("quota_calibration_events")) &&
                sparse.Stored("quota_forecast_scores").Length == 0, "Facts depended on the existence of a vote.");
            // Keep the original physical-row controls independent of the
            // parameterized assertions; both bind to the database graded at t2.
            void RotationControl(QuotaForecastV2 rotated) => Check(
                rotated.Quality is { WithdrawnTargets: 1, Next10.Tests: 0, ToWindowEnd.Tests: 0 }
                && rows.SequenceEqual(frequent.Stored("quota_forecast_scores")), "Rotation resolved a pending call.");
            var expected = outside ? 50 : 100;
            void RecoveryControl(QuotaForecastV2 final) => Check(
                final.Quality is { Next10.Tests: 1, ToWindowEnd.Tests: 1, WithdrawnTargets: 0, RevisedTargets: 1 }
                && final.Calibration!.Scores.Values.All(s => s.Units == expected && s.Tokens == expected * 20_000 &&
                    s.Hit == outside && s.TargetAvailableAt == T(11)) &&
                frequent.Stored("quota_forecast_scores").Length == 4,
                "Missing affirmative recovery or amount from an excluded response entered the target.");
            foreach (var (path, n) in new[] { (frequent, 1), (sparse, 0) })
            {
                var before = path.Stored("quota_forecast_scores");
                var issued = path.Stored("quota_forecast_journal");
                ForecastInput View(params ForecastCall[] calls) => input with
                    { Calls = reverse ? calls.Reverse().ToArray() : calls };
                async Task Pending(ForecastInput current, int minute)
                {
                    var result = await path.Run(current, minute);
                    if (path == frequent && minute == 8) RotationControl(result);
                    var data = await path.Reopen().ReadCalibrationAsync(T(minute), default, live: true);
                    Check(result.Quality is { Next10.Tests: 0, ToWindowEnd.Tests: 0, RevisedTargets: 0 } &&
                        result.Quality.WithdrawnTargets == n &&
                        result.Validation is { NTests: 0, RollingMape: null, TokenMape: null } &&
                        before.SequenceEqual(path.Stored("quota_forecast_scores")) &&
                        events.SequenceEqual(path.Stored("quota_calibration_events")) &&
                        data.Targets.Values.Single() is { Revision: 0, Witnesses: null } dispute &&
                        dispute.Dispute.KnownAt == T(4) && dispute.Dispute.Unresolved.Single().At == T(1.5) &&
                        new QuotaCalibrationFit(data, score.Stream, score.Regime, T(minute), false) is
                            { Next.Count: 0, Tail.Count: 0, Evidence.Count: 0 },
                        $"{arm} t{minute}, prior={n}: rotation, price alone or an overlap released a pending response.");
                }
                await Pending(input, 7);
                await Pending(View(first, last), 8);
                if (arm == "mixed")
                {
                    var priceOnly = extra with { Model = first.Model, AvailableAt = T(9) };
                    await Pending(View(first, priceOnly, last), 9);
                    await Pending(View(first, priceOnly with { ChargeLatest = T(3), AvailableAt = T(10) }, last), 10);
                }
                // Exclusion is sufficient even when the charge outside this target remains unpriced.
                var confirmed = outside ? extra with { ChargeEarliest = T(3), ChargeLatest = T(3), AvailableAt = T(11) }
                    : Call(1.5, due: hard ? 2 : null, seen: 11);
                var repaired = View(first, confirmed, last);
                var proof = await path.Run(repaired, 11);
                var scores = path.Stored("quota_forecast_scores");
                var facts = path.Stored("quota_calibration_events");
                Check(scores.Length == 2*n + 2 && scores.Take(before.Length).SequenceEqual(before) &&
                    facts.Length == 2 && facts[0] == events[0], "A release rewrote history or manufactured a vote.");
                var reopened = await path.Run(repaired, 12);
                if (path == frequent) RecoveryControl(reopened);
                foreach (var final in new[] { proof, reopened, await path.Run(View(first, last), 13),
                             await path.Run(input, 14) })
                    Check(final.Quality is { Next10.Tests: 1, ToWindowEnd.Tests: 1, WithdrawnTargets: 0 }
                        && final.Quality.RevisedTargets == n && final.Calibration!.Scores.Count == 2 &&
                        final.Calibration.Scores.Values.All(s => s.Units == expected && s.Tokens == expected * 20_000 &&
                            s.Hit == outside && s.TargetAvailableAt == T(11) && s.MaturedAt == T(11)) &&
                        final.Validation.RollingMape == (outside ? 0 : 100) && final.Validation.TokenMape == (outside ? 0 : 50),
                        "Missing affirmative recovery or amount from an excluded response entered the target.");
                var restored = await path.Reopen().ReadCalibrationAsync(T(14), default, live: true);
                var target = restored.Targets.Values.Single();
                Check(scores.SequenceEqual(path.Stored("quota_forecast_scores")) &&
                    facts.SequenceEqual(path.Stored("quota_calibration_events")) &&
                    issued.SequenceEqual(path.Stored("quota_forecast_journal")) &&
                    restored.TargetAt(target.Id, T(2)) is null &&
                    restored.TargetAt(target.Id, T(10)) is { Revision: 0, Witnesses: null } &&
                    target is { Revision: 1, Witnesses.Length: 1 } && target.Witnesses[0].Outside == outside &&
                    target.Witnesses[0].Seen == T(11) && target.KnownAt == T(11) &&
                    (n == 1 ? restored.ScoreAt(score.Id, T(2)) is { Revision: 0, Hit: true } &&
                        restored.ScoreAt(score.Id, T(8)) is { Revision: 1, Outcome: "withdrawn" }
                        : restored.ScoreAt(score.Id, T(10)) is null) &&
                    restored.ScoreAt(score.Id, T(12)) is { Withdrawal: null } next && next.Revision == 2*n &&
                    restored.Scores.Values.Single(s => s.Horizon == "toWindowEnd").Revision == 0 &&
                    new QuotaCalibrationFit(restored, score.Stream, score.Regime, T(10), false) is
                        { Next.Count: 0, Tail.Count: 0 } &&
                    new QuotaCalibrationFit(restored, score.Stream, score.Regime, T(12), false) is
                        { Next.Count: 1, Tail.Count: 1 }, "The as-of evidence or vote chain did not survive restart.");
                Console.WriteLine($"A31 {arm}, initially priced={priced}, reverse={reverse}, prior={n}: t8=0/0, " +
                    $"t11 {(outside ? "outside" : "inside")}={expected} units, t12 one vote per horizon.");
                if (arm != "mixed" || priced) continue;
                var changed = View(first, outside ? Call(1.5, due: 2, seen: 15)
                    : extra with { ChargeEarliest = T(3), ChargeLatest = T(3), AvailableAt = T(15) }, last);
                foreach (var updated in new[] { await path.Run(changed, 15), await path.Run(repaired, 16),
                             await path.Run(changed, 17) })
                    Check(updated.Quality is { Next10.Tests: 1, ToWindowEnd.Tests: 1, RevisedTargets: 2,
                            WithdrawnTargets: 0 } && updated.Calibration!.Scores.Values.All(s =>
                            s.TargetAvailableAt == T(15) && s.Units == (outside ? 100 : 50)) &&
                        path.Stored("quota_calibration_events").Length == 3 &&
                        path.Stored("quota_forecast_scores").Length == scores.Length + 2,
                        "An older settlement reversed the corrective witness or generated a duplicate revision.");
            }
        }
    }

    public static async Task TargetMembership()
    {
        var readings = Enumerable.Range(0, 4).Select(i => Read(i, 10 * i, 5, hard: true)).ToArray();
        var original = Enumerable.Range(1, 3).Select(i => Call(i, due: i)).ToArray();
        var late = Call(1.5, due: 3, seen: 4) with { Model = "future-unpriced" };
        ForecastInput input = new(readings, [.. original, late], [], []);
        using var db = new Fixture();
        await db.Run(input, 1);
        await db.Run(input, 2);
        var prior = await db.Run(input, 3);
        Check(prior.Quality.Next10.Tests == 2, "Both controls must have matured before the correction.");
        var after = await db.Run(input, 6);
        Check(after.Quality is { Next10: { Tests: 1, Hits: 1 }, WithdrawnTargets: 1, RevisedTargets: 0 }
            && after.Calibration!.Scores.Values.Single(s => s.At == T(1)).End == T(2),
            "A debit proven due at t3 affected the independent t1 to t2 target.");
        var rotated = await db.Run(input with { Calls = [original[0], original[2]] }, 7);
        Check(rotated.Quality is { Next10.Tests: 1, WithdrawnTargets: 1 },
            "Loss of a confirmed or disputed occurrence changed its prior status.");

        var mixed = input with { Calls = [.. original, late with { ChargeEarliest = null, ChargeLatest = null }] };
        var window = QuotaRuler.Split(mixed.Readings, TimeSpan.Zero);
        QuotaForecastV2Service.PriceWindows(window, mixed.Calls.OrderBy(c => c.At).ToArray(), "round", TimeSpan.Zero, []);
        var w = window.Single();
        Check(!w.Jumps[0].Boundary.HasOverlap && w.Jumps.Skip(1).All(j => j.Boundary.HasOverlap) &&
            w.Jumps[1].Boundary.PendingThrough(w.Jumps[^1].Boundary).Single().Call.At == T(1.5) &&
            w.Jumps.SelectMany(j => j.Debits).Sum(d => d.Call.Tokens) == 3_000_000 &&
            new WindowIndex(w).Usage(null, T(3)).Tokens == 4_000_000,
            "Open evidence was lost, charged twice, or moved into a previous prefix.");

        // A recovered occurrence can lack its own historical insertion
        // timestamp. Only the live re-read can expose this additional work.
        using var recovered = new Fixture();
        var shortInput = input with { Readings = readings[..3], Calls = original[..2] };
        await recovered.Run(shortInput, 1);
        await recovered.Run(shortInput, 2);
        var more = shortInput with { Calls = [.. shortInput.Calls, Call(1.5)] };
        Check((await recovered.Run(more, 6)).Quality is { WithdrawnTargets: 1, Next10.Tests: 0 } &&
            (await recovered.Reopen().ReadCalibrationAsync(T(2), default, live: true)).Scores.Values.Single().Hit,
            "A missing ingestion timestamp hid an additional visible call or backdated its withdrawal.");
    }

    public static async Task ColdReplay()
    {
        ForecastInput input = new([Read(0, 0, 6), Read(1, 10, 6), Read(2, 10, 6, 9), Read(7, 0, 306), Read(8, 10, 306)],
            [Call(1), Call(8)], [], []);
        using var cold = new Fixture();
        using var resumed = new Fixture();
        using var live = new Fixture();
        var early = await resumed.Run(input, 8, false);
        var fresh = await cold.Run(input, 9, false);
        var continued = await resumed.Run(input, 9, false);
        await live.Run(input, 7);
        await live.Run(input, 8);
        var online = await live.Run(input, 9);
        foreach (var result in new[] { early, fresh, continued, online })
            Check(result.Calibration!.Journal.Values.Single(j => j.At == T(7)) is
                { Basis: "previous_window", UnitsPerPoint.Value: 5 } && result.Quality.Next10 is { Hits: 1, Tests: 1 },
                "A t9 plateau made the t7 forecast disappear.");
        var versions = await cold.Reopen().ReadCalibrationAsync(T(9), default);
        CalibrationSpan At(int minute) => versions.SpansAt(T(minute)).Single(s => s.Kind == "window");
        Check(At(7).AvailableAt == T(6) && At(7).Meter!.Source.Readings == 2 &&
            At(9).AvailableAt == T(9) && At(9).Meter!.Source.Readings == 3,
            "Cold persistence lost the earlier closure or backdated the final evidence.");
        var saved = cold.Stored("quota_calibration_spans");
        await cold.Run(input, 10, false);
        Check(saved.SequenceEqual(cold.Stored("quota_calibration_spans")), "Replaying an identical closure wrote it again.");
        // A real late call changes the final ruler, never the already-visible opening.
        var changed = input with { Calls = [Call(.5, seen: 9), .. input.Calls] };
        var corrected = QuotaForecastV2Service.Calculate(changed, T(9));
        Check(corrected.Calibration!.Journal.Values.Single(j => j.At == T(7)).UnitsPerPoint?.Value == 5 &&
            corrected.Calibration.SpansAt(T(9)).Single(s => s.Kind == "window").Bounds?.Value == 10,
            "A later price numerator was used at the earlier origin.");
        Console.WriteLine("C3 t7 ruler=5 in cold, resumed and live histories; evidence versions t6 and t9 preserved.");
    }
}
