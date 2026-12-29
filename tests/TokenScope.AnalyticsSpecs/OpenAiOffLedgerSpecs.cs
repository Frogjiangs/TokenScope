using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Storage;

internal static class OpenAiOffLedgerSpecs
{
    internal static Task RunAsync()
    {
        var start = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset At(int minute) => start.AddMinutes(minute);
        var reset = start.AddDays(4);
        ForecastReading Read(int minute, double used) =>
            new(At(minute), At(minute), reset, used, "codex_app_server", "one", HasNativeAccountId: true);
        ForecastCall Call(int minute, long tokens, string model = "gpt-6.3-astra") =>
            new(At(minute), model, "standard", tokens, 0, 0, 0, tokens, Account: "one", PairedReset: reset)
            { HasNativeAccountId = true };
        var fit = new OpenAiPerModelCalibration(1600, 800, null, 8, 2);
        var window = new ForecastWindow("primary", 10080, "codex", At(90), At(90), reset, 12, 88,
            Estimate.Exact(88), new("round", ""), "active", new(0, "fresh", []))
            { AccountKeySource = "codex_account_id", AccountKey = "one", Plan = "pro", WindowKey = "week" };
        ForecastReading[] rows = [Read(0, 10), Read(20, 11), Read(60, 12), Read(90, 12)];
        var input = new ForecastInput(rows, [], [], []);
        void Check(string label, bool expected, ForecastInput? data = null, ForecastWindow? w = null,
            OpenAiPerModelCalibration? prices = null, int now = 90)
        {
            var actual = OverviewHeroEstimates.OffLedgerAt(data ?? input, w ?? window, prices ?? fit, At(now));
            if (actual != (expected ? At(60) : null)) throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
        }

        Check("exactly two points with no local calls", true);
        Check("not yet half an hour", false, input with { Readings = [.. rows[..3], Read(89, 12)] },
            window with { ObservedAt = At(89), FetchedAt = At(89) }, now: 89);
        Check("no confirmation", false, input with { Readings = rows[..3] });
        Check("late charge on a flat meter", false, input with { Calls = [Call(90, 4_000_000)] });
        Check("backdated charge", false, input with { Calls = [Call(58, 4_000_000) with { AvailableAt = At(87) }] });
        Check("less than two", false, input with { Calls = [Call(23, 1)] });
        Check("last hour excludes the earlier step", false, input with { Readings = [Read(-10, 10), Read(0, 11), .. rows[2..]] });
        Check("gap", false, input with { Gaps = [At(33)] });
        Check("gap in confirmation", false, input with { Gaps = [At(84)] });
        Check("conflict", false, w: window with { HasConflict = true });
        Check("unverified owner", false, w: window with { AccountKeySource = null });
        Check("expired", false, w: window with { ResetsAt = At(90) });
        Check("stale", false, w: window with { Freshness = new(0, "stale", []) });
        Check("different provider", false, w: window with { LimitId = "claude" });
        Check("short window", false, w: window with { WindowMinutes = 300 });
        Check("not measured", false, prices: default(OpenAiPerModelCalibration));
        foreach (var bad in new[] { rows[1] with { Break = true }, rows[1] with { ClockAmbiguous = true },
            rows[1] with { Account = "two" }, rows[1] with { HasNativeAccountId = false },
            rows[1] with { Plan = "plus" }, rows[1] with { Reset = reset.AddDays(-1) },
            rows[1] with { ConfirmedReset = true }, rows[1] with { Used = 9 } })
            Check("interrupted evidence", false, input with { Readings = [rows[0], bad, .. rows[2..]] });
        Check("conflict at one instant", false, input with { Readings = [.. rows, Read(20, 12)] });
        // $16 buys one point on Astra and two on Sol. At +3, only Astra leaves two unexplained.
        var rise = input with { Readings = [Read(0, 9), Read(20, 10), Read(40, 11), .. rows[2..]] };
        Check("Astra", true, rise with { Calls = [Call(35, 2_000_000)] });
        Check("Sol", false, rise with { Calls = [Call(35, 8_000_000, "gpt-6.2-sol")] });
        Check("mixed", false, rise with { Calls = [Call(35, 1_000_000), Call(39, 4_000_000, "gpt-6.2-sol")] });
        Check("fast", false, rise with { Calls = [Call(35, 2_000_000) with { Tier = "priority" }] });
        var tiny = Call(30, 1);
        foreach (var bad in new[] { tiny with { Account = "two" }, tiny with { HasNativeAccountId = false },
            tiny with { PairedReset = reset.AddDays(-1) }, tiny with { Model = "unknown" }, tiny with { Tier = "unknown" },
            tiny with { Cached = 2 }, tiny with { Tokens = 0 } })
            Check("cannot price this call", false, rise with { Calls = [bad] });
        Check("missing Sol rate", false, rise with { Calls = [Call(30, 1, "gpt-6.2-sol")] }, prices: fit with { Sol62RoundUsd = null });
        Check("older Astra uses three times the allowance", false, rise with { Calls = [Call(35, 1_000_000, "gpt-6.2-astra")] });
        Check("even a response without a receipt counts against the gap", false, rise with
            { Calls = [Call(35, 3_000_000) with { Account = null, HasNativeAccountId = false, PairedReset = null }] });
        Check("withdraw after a late settlement", false, input with
            { Readings = [.. rows, Read(95, 12)], Calls = [Call(94, 4_000_000)] },
            window with { ObservedAt = At(95), FetchedAt = At(95) }, now: 95);
        var echoed = Read(59, 10) with { Source = "codex_rollout", Session = "slow" };
        Check("two independent polls settle a late echo", true, input with
            { Readings = [rows[0], Read(56, 10), Read(58, 11), echoed, .. rows[2..]] });
        Check("polling disagreement cannot be skipped", false, input with
            { Readings = [.. rows[..2], Read(58, 11), Read(59, 10), .. rows[2..]] });

        var complete = ActiveHistoryTrack.Unknown with { State = "complete", Reason = null };
        var manifest = new ActiveHistoryManifest(start, complete, complete, false);
        var good = new CodexRateLimitObservationCollectorStatus { State = "following", Roots = [], FilesComplete = 1,
            InitialBackfillCompletedAt = start, LastPassStartedAt = At(89), LastPassCompletedAt = At(90), CoveragePercent = 100 };
        bool Ready(CodexRateLimitObservationCollectorStatus? status, string state = "complete", ActiveHistoryManifest? history = null) =>
            LocalDashboardHost.LedgerReady(status, At(90), new(state), true, history ?? manifest);
        if (!Ready(good) || Ready(null) || Ready(good, "running") || Ready(good, "failed")
            || Ready(good, history: manifest with { PendingBaseline = true }) || Ready(good, history: ActiveHistoryManifest.Empty)
            || Ready(good with { FilesPending = 1 }) || Ready(good with { FilesFailed = 1 })
            || Ready(good with { CoveragePercent = 99 }) || Ready(good with { LastPassStartedAt = At(91) })
            || Ready(good with { State = "initial_backfill" }) || Ready(good with { LastPassCompletedAt = At(88) }))
            throw new InvalidOperationException("an incomplete or delayed collector must withhold the note");
        return LedgerAsync();
    }

    private static async Task LedgerAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-off-ledger-");
        var repository = new TelemetryRepository(Path.Combine(root.FullName, "test.db"));
        try
        {
            await repository.InitializeAsync();
            var ledger = new CodexResponseLedgerService(repository, [root.FullName]);
            var now = DateTimeOffset.UtcNow;
            if (ledger.CaughtUp(now)) throw new InvalidOperationException("no sweep yet");
            var path = Path.Combine(root.FullName, "rollout-2026-12-16T10-00-00-00000001-1111-4111-8111-111111111111.jsonl");
            await File.WriteAllTextAsync(path, "{}\n");
            await ledger.SweepOnceAsync();
            if (!ledger.CaughtUp(DateTimeOffset.UtcNow) || ledger.CaughtUp(DateTimeOffset.UtcNow.AddMinutes(2)))
                throw new InvalidOperationException("only a recent complete sweep counts");
            ledger.NotifySourcesChanged();
            if (ledger.CaughtUp(DateTimeOffset.UtcNow)) throw new InvalidOperationException("pending sweep");
            var tracker = new CodexResponseLedgerTracker(path);
            async Task Write(string print)
            {
                var batch = new CodexResponseLedgerBatch();
                tracker.Stats.FirstRecordAt = now;
                tracker.Stats.RecordsSeen++;
                batch.Responses.Add(new("openai", print, "test-response", tracker.OwnerSessionId, null, null, null,
                    now, path, 1, 0, new(50, 0, 0, 0, 0, 50), "gpt-6.3-astra", null, null, "root", null, null, null));
                tracker.ProcessedOffset += 100;
                await repository.ApplyCodexResponseLedgerBatchAsync(tracker, batch, tracker.ProcessedOffset, now.UtcDateTime, true);
            }
            await Write("first");
            if (!await repository.HasCleanCodexLedgerAsync(now.AddHours(-4), default)) throw new InvalidOperationException("clean ledger");
            await Write("conflict");
            if (await repository.HasCleanCodexLedgerAsync(now.AddHours(-4), default)) throw new InvalidOperationException("response conflict");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
