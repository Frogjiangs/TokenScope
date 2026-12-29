using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

/// <summary>
/// Regression specs for r46 P4 + Google full-chain no-hide:
/// 1. AntigravityTranscriptLedger incremental tail-read, streaming UTF-8 large-line decoding (no 16 MiB LOH
///    double allocation), safe fallback on truncation/rewrite/replacement, and avoiding unnecessary RequireFullRound.
/// 2. B3: AntigravityObservationStore remembers verified Gemini group mapping across probe failures, timestamp
///    mismatches, and restarts, while clearing it on real group changes or same-timestamp conflicts.
/// 3. Clock skew tolerance (no 0ms false rejection) and preserving non-5h/7d window percentages and durations.
/// 4. #13: LocalDashboardHost.ReadAntigravityOverviewAsync merges renamed Gemini pool history into one line
///    (aligned with cards/QuickLook/Hero/pool grid) while preserving genuinely retired old pools.
/// </summary>
internal static class GoogleP4AndNoHideSpecs
{
    private const string Model = "gemini-4-neon-xhigh";
    private static readonly DateTimeOffset Base = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public static async Task TranscriptIncrementalTailAndStreamingAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-tail-");
        try
        {
            await PureAppendReadsTailOnlyAndAvoidsLohSpikeAsync(root.FullName);
            await TruncationRewriteAndReplacementFallbackSafelyAsync(root.FullName);
            await IncompleteHalfLineAndLossyCarryAcrossTailAsync(root.FullName);
            await TransientHotLockDoesNotForceFullDirectoryScanAsync(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    public static async Task ProbeFailureAndSkewKeepGeminiGroupMappingAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-b3-");
        try
        {
            var home = Path.Combine(root.FullName, "t3");
            var dbDir = Path.Combine(root.FullName, "obs");
            await WriteSettingsAsync(home);
            var now = Base;
            var clock = now;
            var tracker = new SnapshotRevisionTracker("b3");
            var store = new AntigravityObservationStore(dbDir, tracker);
            var service = new T3CodeAnalyticsService([home], () => clock);
            var worker = new AntigravityObservationWorker(service, store);

            var t0 = now.AddMinutes(-10);
            var resetW = now.AddDays(6);
            var reset5 = now.AddHours(4);
            await WriteCacheAsync(home, t0,
                Window("gemini-weekly", "Weekly", "weekly", 10080, 22, resetW),
                Window("gemini-5h", "Session", "session", 300, 15, reset5),
                Window("other-weekly", "Claude and GPT weekly", "weekly", 10080, 40, resetW));
            await worker.PollAsync(default);

            // 0. Healthy baseline: verify QuickLook reports live current percentages (78% weekly, 85% session).
            var healthyOverview = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, now, 1, default);
            var healthyQl = QuickLookProjector.Build(healthyOverview, null, now, TimeZoneInfo.Utc);
            Expect(healthyQl.Rows.SingleOrDefault(r => r.Provider == "google" && r.Minutes == 10080) is { State: "current", RemainingPercent: 78 }
                && healthyQl.Rows.SingleOrDefault(r => r.Provider == "google" && r.Minutes == 300) is { State: "current", RemainingPercent: 85 },
                $"Healthy baseline QuickLook mismatch: {string.Join(", ", healthyQl.Rows.Select(r => $"{r.Provider}:{r.Minutes}:{r.State}:{r.RemainingPercent}"))}");

            // 1. Live probe fails (probeFailed) -> Gemini Models grouping must NOT drop to google.other.7d.weekly!
            clock = now.AddMinutes(1);
            await WriteUnavailableCacheAsync(home, clock, "probeFailed");
            await worker.PollAsync(default);
            await AssertGeminiKeptOnFailureAsync(store, tracker, clock, expectedWeeklyLeft: 78, expectedSessionLeft: 85, "probe_failed");

            // 2. Cache file becomes unreadable/corrupted -> grouping still preserved.
            clock = now.AddMinutes(2);
            await File.WriteAllTextAsync(CachePath(home), "{");
            await worker.PollAsync(default);
            await AssertGeminiKeptOnFailureAsync(store, tracker, clock, expectedWeeklyLeft: 78, expectedSessionLeft: 85, "cache_invalid");

            // 3. Process restart followed immediately by a failed probe -> persisted mapping still preserves Gemini Models!
            var tracker2 = new SnapshotRevisionTracker("b3-restart");
            var store2 = new AntigravityObservationStore(dbDir, tracker2);
            var service2 = new T3CodeAnalyticsService([home], () => clock);
            var worker2 = new AntigravityObservationWorker(service2, store2);
            await worker2.PollAsync(default);
            await AssertGeminiKeptOnFailureAsync(store2, tracker2, clock, expectedWeeklyLeft: 78, expectedSessionLeft: 85, "restart_after_failure");

            // 4. Out-of-order older cache timestamp (instance.CheckedAt != latest.At) -> still Gemini Models!
            var tOlder = t0.AddMinutes(-2);
            clock = now.AddMinutes(3);
            await WriteCacheAsync(home, tOlder,
                Window("gemini-weekly", "Weekly", "weekly", 10080, 19, resetW),
                Window("gemini-5h", "Session", "session", 300, 10, reset5));
            await worker2.PollAsync(default);
            var outOfOrder = await LocalDashboardHost.ReadAntigravityOverviewAsync(store2, tracker2, clock, 1, default);
            var wkOutOfOrder = outOfOrder.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Weekly", WindowSeconds: 604800 });
            Expect(wkOutOfOrder?.Pool?.GroupName == "Gemini Models" && wkOutOfOrder.UsedPercent == 22,
                $"Out-of-order timestamp lost Gemini Models mapping: group={wkOutOfOrder?.Pool?.GroupName ?? "null"}, used={wkOutOfOrder?.UsedPercent}.");

            // 5. Real group change: live probe reports Weekly with non-Gemini window id -> MUST clear Gemini Models on live reading!
            var tChanged = now.AddMinutes(4);
            clock = tChanged.AddSeconds(1);
            await WriteCacheAsync(home, tChanged,
                Window("not-gemini", "Weekly", "weekly", 10080, 5, resetW));
            await worker2.PollAsync(default);
            var changed = await LocalDashboardHost.ReadAntigravityOverviewAsync(store2, tracker2, clock, 1, default);
            var wkChangedLive = changed.Balances.Single(b => b.Pool is { PoolName: "Weekly", WindowSeconds: 604800 } && b.State == "observed");
            Expect(wkChangedLive.Pool?.GroupName is null && wkChangedLive.UsedPercent == 5,
                $"Real non-Gemini window id kept stale Gemini Models group: {wkChangedLive.Pool?.GroupName}/{wkChangedLive.UsedPercent}.");
            Expect(changed.Balances.Where(b => b.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 })
                .All(b => b.State != "observed" && b.UsedPercent != 5),
                "Non-Gemini 5% leaked onto a Gemini Models Weekly balance.");
            var heroAfterChange = await OverviewHeroEstimates.BuildAsync(clock, null, null, null, null, home, null, null, null,
                store2, tracker2, OverviewT3.Missing, default);
            Expect(heroAfterChange.Google.Windows.All(w => w.WindowKind != "weekly"),
                "Real non-Gemini Weekly leaked into Hero Gemini window.");

            // 6. Probe fails AFTER real group change -> the 5% non-Gemini reading must NOT resurrect Gemini Models mapping.
            clock = now.AddMinutes(5);
            await WriteUnavailableCacheAsync(home, clock, "probeFailed");
            await worker2.PollAsync(default);
            var afterChangeFail = await LocalDashboardHost.ReadAntigravityOverviewAsync(store2, tracker2, clock, 1, default);
            var wk5Last = afterChangeFail.Balances.Single(b => b.Pool is { PoolName: "Weekly", WindowSeconds: 604800 } && b.Last?.UsedPercent == 5);
            Expect(wk5Last.Pool?.GroupName is null,
                "Failed probe after real group change resurrected old Gemini Models mapping for 5%.");
            Expect(afterChangeFail.Balances.Where(b => b.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 })
                .All(b => b.Last?.UsedPercent != 5 && b.State != "observed"),
                "Non-Gemini 5% appeared as Gemini Models last reading after probe failure.");

            // 7. Same-timestamp conflict (same checkedAt reports both gemini-weekly and not-gemini) -> must NOT claim Gemini!
            var tConflict = now.AddMinutes(6);
            clock = tConflict.AddSeconds(1);
            await WriteCacheAsync(home, tConflict, Window("gemini-weekly", "Weekly", "weekly", 10080, 30, resetW));
            await worker2.PollAsync(default);
            var restored = await LocalDashboardHost.ReadAntigravityOverviewAsync(store2, tracker2, clock, 1, default);
            var wkRestoredLive = restored.Balances.Single(b => b.Pool is { PoolName: "Weekly", WindowSeconds: 604800 } && b.State == "observed");
            Expect(wkRestoredLive.Pool?.GroupName == "Gemini Models" && wkRestoredLive.UsedPercent == 30,
                "Restored gemini-weekly did not recover Gemini Models mapping.");
            await WriteCacheAsync(home, tConflict, Window("not-gemini", "Weekly", "weekly", 10080, 30, resetW));
            await worker2.PollAsync(default);
            var conflicted = await LocalDashboardHost.ReadAntigravityOverviewAsync(store2, tracker2, clock, 1, default);
            var wkConflictedLive = conflicted.Balances.Single(b => b.Pool is { PoolName: "Weekly", WindowSeconds: 604800 } && b.State == "observed");
            Expect(wkConflictedLive.Pool?.GroupName is null,
                "Same-timestamp Gemini vs non-Gemini conflict still claimed Gemini Models.");
            Expect(conflicted.Balances.Where(b => b.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 })
                .All(b => b.State != "observed" && b.Last?.UsedPercent != 30),
                "Same-timestamp conflicted 30% leaked onto Gemini Models pool.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static async Task ClockToleranceAndNonStandardWindowsPreserveValuesAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-clock-win-");
        try
        {
            var home = Path.Combine(root.FullName, "t3");
            var dbDir = Path.Combine(root.FullName, "obs");
            await WriteSettingsAsync(home);
            var now = Base;
            var clock = now;
            var service = new T3CodeAnalyticsService([home], () => clock);
            var tracker = new SnapshotRevisionTracker("clock-win");
            var store = new AntigravityObservationStore(dbDir, tracker);
            var worker = new AntigravityObservationWorker(service, store);

            // 1. Small forward clock skew (+15s, +60s) must NOT be rejected with invalid_limits.
            var skewed = now.AddSeconds(15);
            await WriteCacheAsync(home, skewed,
                Window("gemini-weekly", "Weekly", "weekly", 10080, 31.5, now.AddDays(5)),
                Window("daily-cap", "Gemini Models · Daily", "daily", 1440, 24.5, now.AddHours(12)),
                Window("hourly-cap", "Burst · Hourly", "other", 60, 12.0, now.AddMinutes(45)),
                Window("monthly-cap", "Monthly Pool", null, 43200, 8.25, now.AddDays(20)),
                Window("bad-session", "Mismatch Session", "session", 60, 50.0, now.AddHours(1)),
                Window("bad-weekly", "Mismatch Weekly", "weekly", 300, 50.0, now.AddHours(1)),
                Window("bad-zero", "Zero Duration", "other", 0, 50.0, now.AddHours(1)),
                Window("bad-neg", "Negative Duration", "other", -10, 50.0, now.AddHours(1)));

            var limits = await service.GetAntigravityLimitsAsync();
            var inst = limits.Instances.Single();
            Expect(inst.State is "ready" or "partial" && inst.Reason is null && inst.CheckedAt == skewed,
                $"15-second forward clock skew was rejected: state={inst.State}, reason={inst.Reason}.");

            var daily = inst.Windows.Single(w => w.Id == "daily-cap");
            var hourly = inst.Windows.Single(w => w.Id == "hourly-cap");
            var monthly = inst.Windows.Single(w => w.Id == "monthly-cap");
            Expect(daily is { State: "observed", UsedPercent: 24.5, WindowDurationMins: 1440, Group: "Gemini Models" },
                $"Daily 1440m window lost its percentage or duration: {daily}.");
            Expect(hourly is { State: "observed", UsedPercent: 12.0, WindowDurationMins: 60, Group: "Burst" },
                $"Hourly 60m window lost its percentage or duration: {hourly}.");
            Expect(monthly is { State: "observed", UsedPercent: 8.25, WindowDurationMins: 43200, Group: null },
                $"Monthly 43200m window lost its percentage or duration: {monthly}.");

            foreach (var badId in new[] { "bad-session", "bad-weekly", "bad-zero", "bad-neg" })
            {
                var bad = inst.Windows.Single(w => w.Id == badId);
                Expect(bad is { State: "invalid", UsedPercent: null },
                    $"Contradictory/corrupt window {badId} was not marked invalid: {bad}.");
            }

            // Verify skewed reading and non-5h/7d windows flow cleanly through ObservationStore and Overview!
            await worker.PollAsync(default);
            var overview = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, now, 1, default);
            var weeklyBal = overview.Balances.SingleOrDefault(b => b.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 });
            var dailyBal = overview.Balances.SingleOrDefault(b => b.Pool is { GroupName: "Gemini Models", PoolName: "Gemini Models · Daily", WindowSeconds: 86400 });
            var hourlyBal = overview.Balances.SingleOrDefault(b => b.Pool is { GroupName: "Burst", PoolName: "Burst · Hourly", WindowSeconds: 3600 });
            var monthlyBal = overview.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Monthly Pool", WindowSeconds: 2592000 });
            Expect(weeklyBal is { State: "observed", UsedPercent: 31.5, RemainingPercent: 68.5 },
                $"Skewed weekly reading did not stay live in overview: {weeklyBal}.");
            Expect(dailyBal is { State: "observed", UsedPercent: 24.5, RemainingPercent: 75.5 },
                $"Daily 1440m window did not survive observation store/overview: {dailyBal}.");
            Expect(hourlyBal is { State: "observed", UsedPercent: 12.0, RemainingPercent: 88.0 },
                $"Hourly 60m window did not survive observation store/overview: {hourlyBal}.");
            Expect(monthlyBal is { State: "observed", UsedPercent: 8.25, RemainingPercent: 91.75 },
                $"Monthly 43200m window did not survive observation store/overview: {monthlyBal}.");

            // 2. Exact boundary +60s is accepted; far-future +61s and +5m are still rejected as invalid_limits.
            await WriteCacheAsync(home, now.AddSeconds(60),
                Window("gemini-weekly", "Weekly", "weekly", 10080, 10, now.AddDays(5)));
            var atEdge = (await service.GetAntigravityLimitsAsync()).Instances.Single();
            Expect(atEdge.State == "ready" && atEdge.Windows.Single().UsedPercent == 10,
                $"Exact +60s clock tolerance boundary was rejected: {atEdge.State}/{atEdge.Reason}.");

            foreach (var badSkew in new[] { now.AddSeconds(61), now.AddMinutes(5) })
            {
                await WriteCacheAsync(home, badSkew,
                    Window("gemini-weekly", "Weekly", "weekly", 10080, 10, now.AddDays(5)));
                var rejected = (await service.GetAntigravityLimitsAsync()).Instances.Single();
                Expect(rejected.State == "unavailable" && rejected.Reason == "invalid_limits" && rejected.Windows.Count == 0,
                    $"Beyond-tolerance future timestamp ({badSkew - now}) was accepted: {rejected.State}/{rejected.Reason}.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static async Task RenamedWeeklyAndSessionPoolsMergeWithoutDroppingRetiredPoolsAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-merge-");
        try
        {
            // Case A: Continuous handover within 17m (no gap at seam) + genuinely retired old pool preserved separately.
            await VerifyContinuousRenameAndRetiredPoolAsync(Path.Combine(root.FullName, "continuous"));

            // Case B: Outage (>17m) across rename places an explicit gap at the seam + works even during probe failure (B3 + #13).
            await VerifyOutageSeamAndProbeFailureMergeAsync(Path.Combine(root.FullName, "outage"));

            // Case C: Overlapping timestamps or non-Gemini "Weekly" must NEVER merge!
            await VerifyOverlapAndUnverifiedNeverMergeAsync(Path.Combine(root.FullName, "guards"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task PureAppendReadsTailOnlyAndAvoidsLohSpikeAsync(string root)
    {
        var brain = Path.Combine(root, "large-brain");
        var path = TranscriptPath(brain, "conv-big");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Build a synthetic ~16 MiB transcript containing:
        // - one giant ~4 MiB single JSONL line with huge "content" string (triggers 16+ MiB LOH double-alloc on 530f251)
        // - ~12 MiB of ordinary steps and non-token lines
        var bigContent = new string('x', 4 * 1024 * 1024);
        var filler = new string('a', 12 * 1024);
        var expectedSteps = 0;
        long expectedTokens = 0;
        await using (var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 65536))
        {
            // Line 1: giant 4 MiB step line
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                type = "PLANNER_RESPONSE",
                created_at = Base.AddMinutes(-200).ToString("O"),
                model = Model,
                content = bigContent,
                input_tokens = 1000,
                cache_read_tokens = 2000,
                output_tokens = 500
            }));
            expectedSteps++;
            expectedTokens += 3500;

            // ~950 lines * ~12.5 KiB ~= 12 MiB -> total file ~16 MiB
            for (var i = 0; i < 950; i++)
            {
                if (i % 3 == 0)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        type = "PLANNER_RESPONSE",
                        created_at = Base.AddMinutes(-190).AddSeconds(i * 5).ToString("O"),
                        model = Model,
                        content = filler,
                        input_tokens = 100 + i,
                        cache_read_tokens = 500,
                        output_tokens = 50
                    }));
                    expectedSteps++;
                    expectedTokens += 650 + i;
                }
                else
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        type = "USER_INPUT",
                        created_at = Base.AddMinutes(-190).AddSeconds(i * 5).ToString("O"),
                        content = filler
                    }));
                }
            }
        }

        var fileBytes = new FileInfo(path).Length;
        Expect(fileBytes >= 15L * 1024 * 1024, $"Synthetic fixture was smaller than 15 MiB: {fileBytes}.");

        var ledger = new AntigravityTranscriptLedger([brain]) { ColdFileTiering = true };
        var clock = 1_000_000L;
        ledger.MonotonicMilliseconds = () => clock;

        // Warm up JIT/ArrayPool on a tiny separate ledger first so GC allocation numbers reflect steady-state.
        var warmRoot = Path.Combine(root, "warm");
        WriteTranscript(warmRoot, "w", StepLine(Base.AddMinutes(-10), 10));
        new AntigravityTranscriptLedger([warmRoot]).ReadSnapshot(Base);

        // Initial full read of the ~16 MiB file (including the 4 MiB single JSONL line).
        var fullRcharBefore = ReadProcessRchar();
        var fullAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var snap1 = ledger.ReadSnapshot(Base);
        var fullAlloc = GC.GetAllocatedBytesForCurrentThread() - fullAllocBefore;
        var fullRchar = ReadProcessRchar() - fullRcharBefore;
        var fullMetricBytes = ReadLedgerMetric(ledger, "TotalBytesRead");

        Expect(snap1.Steps.Length == expectedSteps && snap1.Steps.Sum(s => s.TotalTokens) == expectedTokens && snap1.Ledger.Complete,
            $"Initial 16 MiB read mismatch: steps={snap1.Steps.Length}/{expectedSteps}, tokens={snap1.Steps.Sum(s => s.TotalTokens)}/{expectedTokens}, complete={snap1.Ledger.Complete}.");

        // Append a single 200-byte step and read again in a hot round.
        var appendedLine = StepLine(Base.AddMinutes(-1), 777) + "\n";
        await File.AppendAllTextAsync(path, appendedLine, new UTF8Encoding(false));
        clock += 2_000;

        var tailRcharBefore = ReadProcessRchar();
        var tailAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var tailMetricBefore = ReadLedgerMetric(ledger, "TotalBytesRead");
        var tailVerifyBefore = ReadLedgerMetric(ledger, "TotalPrefixVerifyBytes");
        var tailJsonBefore = ReadLedgerMetric(ledger, "TotalJsonBytesParsed");
        var snap2 = ledger.ReadSnapshot(Base);
        var tailAlloc = GC.GetAllocatedBytesForCurrentThread() - tailAllocBefore;
        var tailRchar = ReadProcessRchar() - tailRcharBefore;
        var tailMetricDelta = ReadLedgerMetric(ledger, "TotalBytesRead") - tailMetricBefore;
        var tailVerifyDelta = ReadLedgerMetric(ledger, "TotalPrefixVerifyBytes") - tailVerifyBefore;
        var tailJsonDelta = ReadLedgerMetric(ledger, "TotalJsonBytesParsed") - tailJsonBefore;
        var incReads = ReadLedgerMetric(ledger, "IncrementalReadCount");
        var fullReads = ReadLedgerMetric(ledger, "FullReadCount");

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"BENCH_AG_TAIL fileBytes={fileBytes} fullAllocBytes={fullAlloc} fullRchar={fullRchar?.ToString() ?? "na"} fullMetricBytes={fullMetricBytes?.ToString() ?? "na"} " +
            $"tailAllocBytes={tailAlloc} tailRchar={tailRchar?.ToString() ?? "na"} tailMetricBytes={tailMetricDelta?.ToString() ?? "na"} " +
            $"tailVerifyBytes={tailVerifyDelta?.ToString() ?? "na"} tailJsonBytes={tailJsonDelta?.ToString() ?? "na"} incReads={incReads?.ToString() ?? "na"} fullReads={fullReads?.ToString() ?? "na"}"));

        Expect(snap2.Steps.Length == expectedSteps + 1
            && snap2.Steps.Sum(s => s.TotalTokens) == expectedTokens + 777
            && snap2.Fingerprint != snap1.Fingerprint
            && snap2.Ledger.Complete,
            $"Tail append read lost step or fingerprint: steps={snap2.Steps.Length}, tokens={snap2.Steps.Sum(s => s.TotalTokens)}.");

        // Streaming decoding of the initial 16 MiB file (with a 4 MiB single line) must NOT double-allocate giant LOH strings + byte[].
        // On 530f251, fullAlloc is > 45 MiB; streaming UTF-8 stays well under 8 MiB.
        Expect(fullAlloc < 8L * 1024 * 1024,
            $"Initial read of 16 MiB transcript with 4 MiB line still allocated {fullAlloc:N0} bytes (expected < 8 MiB streaming).");

        // Incremental tail append verifies the confirmed prefix cryptographically (no mid-file rewrite blind spot),
        // parses ONLY the newly appended tail bytes, and keeps allocation well under 1 MiB (vs >45 MiB on 530f251).
        Expect(tailAlloc < 1L * 1024 * 1024,
            $"Single-step tail append on 16 MiB file allocated {tailAlloc:N0} bytes (expected < 1 MiB incremental).");
        if (incReads is { } inc && fullReads is { } full)
        {
            Expect(inc == 1 && full == 1,
                $"Single-step tail append did not use incremental tail-parse fast path: inc={inc}, full={full}.");
        }
        if (tailJsonDelta is { } jsonDelta)
        {
            Expect(jsonDelta < 4L * 1024,
                $"Single-step tail append JSON-parsed {jsonDelta:N0} bytes (expected < 4 KiB tail-only).");
        }
    }

    private static async Task TruncationRewriteAndReplacementFallbackSafelyAsync(string root)
    {
        var brain = Path.Combine(root, "fallback-brain");
        var path = TranscriptPath(brain, "conv-mut");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var pad = new string('p', 6000);
        string MakeStep(int minuteOffset, long tokens, string? extra = null) => JsonSerializer.Serialize(new
        {
            type = "PLANNER_RESPONSE",
            created_at = Base.AddMinutes(minuteOffset).ToString("O"),
            model = Model,
            content = extra ?? pad,
            input_tokens = tokens,
            cache_read_tokens = 0,
            output_tokens = 0
        });

        await File.WriteAllLinesAsync(path, [MakeStep(-50, 100), MakeStep(-40, 200), MakeStep(-30, 300)]);
        var ledger = new AntigravityTranscriptLedger([brain]);
        var s1 = ledger.ReadSnapshot(Base);
        Expect(s1.Steps.Length == 3 && s1.Steps.Sum(s => s.TotalTokens) == 600, "Initial fallback fixture wrong.");

        // 1. Truncation / shortening: file shrinks to 1 step -> must fall back to full read and drop removed steps.
        await File.WriteAllLinesAsync(path, [MakeStep(-50, 111)]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        var s2 = ledger.ReadSnapshot(Base);
        Expect(s2.Steps.Length == 1 && s2.Steps[0].TotalTokens == 111,
            $"Truncation did not fall back to full read: count={s2.Steps.Length}, sum={s2.Steps.Sum(s => s.TotalTokens)}.");

        // 2. Atomic replacement with a LONGER file (different content in prefix, larger total size!) -> must fall back!
        var tmp = path + ".tmp";
        await File.WriteAllLinesAsync(tmp, [MakeStep(-50, 222, new string('q', 6000)), MakeStep(-40, 333), MakeStep(-30, 444)]);
        File.Move(tmp, path, overwrite: true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(4));
        var s3 = ledger.ReadSnapshot(Base);
        Expect(s3.Steps.Length == 3 && s3.Steps.Sum(s => s.TotalTokens) == 999,
            $"Replacement with longer file did not fall back to full read: count={s3.Steps.Length}, sum={s3.Steps.Sum(s => s.TotalTokens)}.");

        // 3. Same-length in-place overwrite with updated mtime -> must fall back to full read!
        var text = await File.ReadAllTextAsync(path);
        var overwritten = text.Replace("\"input_tokens\":333", "\"input_tokens\":777", StringComparison.Ordinal);
        Expect(overwritten.Length == text.Length, "Same-length overwrite fixture length mismatch.");
        await File.WriteAllTextAsync(path, overwritten);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(6));
        var s4 = ledger.ReadSnapshot(Base);
        Expect(s4.Steps.Length == 3 && s4.Steps.Sum(s => s.TotalTokens) == 1443,
            $"Same-length overwrite did not fall back to full read: sum={s4.Steps.Sum(s => s.TotalTokens)}.");

        // 4. Truncate + re-append LONGER than previous length with altered tail witness -> must fall back!
        await File.WriteAllLinesAsync(path, [
            MakeStep(-50, 222, new string('q', 6000)),
            MakeStep(-40, 888),
            MakeStep(-30, 555, new string('r', 6000)),
            MakeStep(-20, 10)
        ]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(8));
        var s5 = ledger.ReadSnapshot(Base);
        Expect(s5.Steps.Length == 4 && s5.Steps.Sum(s => s.TotalTokens) == 1675,
            $"Truncate+extend rewrite did not fall back to full read: sum={s5.Steps.Sum(s => s.TotalTokens)}.");
    }

    private static async Task IncompleteHalfLineAndLossyCarryAcrossTailAsync(string root)
    {
        var brain = Path.Combine(root, "half-brain");
        var path = TranscriptPath(brain, "conv-half");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var ledger = new AntigravityTranscriptLedger([brain]);

        // Write UTF-8 BOM + one complete line + one half-written line without newline.
        var line1 = StepLine(Base.AddMinutes(-20), 50) + "\n";
        var halfHead = """{"type":"CHECKPOINT","created_at":"2026-12-20T11:45:00Z","input_tokens":12""";
        var halfTail = """3,"cache_read_tokens":0,"output_tokens":0}""" + "\n";
        await File.WriteAllBytesAsync(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(line1 + halfHead)]);

        var s1 = ledger.ReadSnapshot(Base);
        Expect(s1.Steps.Length == 1 && s1.Steps[0].TotalTokens == 50 && s1.Ledger.Complete,
            $"Half-line initial read failed: steps={s1.Steps.Length}, complete={s1.Ledger.Complete}.");

        // Complete the half line incrementally.
        await File.AppendAllTextAsync(path, halfTail, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        var s2 = ledger.ReadSnapshot(Base);
        Expect(s2.Steps.Length == 2 && s2.Steps.Sum(s => s.TotalTokens) == 173 && s2.Ledger.Complete,
            $"Completing half-line across tail failed: steps={s2.Steps.Length}, sum={s2.Steps.Sum(s => s.TotalTokens)}.");

        // Append a broken token line WITH a newline (still last line -> not lossy yet).
        await File.AppendAllTextAsync(path, "{\"input_tokens\": 9, \"created_at\": \n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(4));
        var s3 = ledger.ReadSnapshot(Base);
        Expect(s3.Steps.Length == 2 && s3.Ledger.Complete,
            $"Trailing broken line before any following line should not be lossy yet: complete={s3.Ledger.Complete}.");

        // Now append a valid line after the broken line -> carried ConfirmedUnfinished must flip Lossy to true!
        await File.AppendAllTextAsync(path, StepLine(Base.AddMinutes(-10), 27) + "\n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(6));
        var s4 = ledger.ReadSnapshot(Base);
        Expect(s4.Steps.Length == 3 && s4.Steps.Sum(s => s.TotalTokens) == 200 && !s4.Ledger.Complete,
            $"Carried unfinished broken line did not become lossy after next append: steps={s4.Steps.Length}, complete={s4.Ledger.Complete}.");
    }

    private static Task TransientHotLockDoesNotForceFullDirectoryScanAsync(string root)
    {
        var brain = Path.Combine(root, "hot-lock-brain");
        var hotPath = WriteTranscript(brain, "conv-hot", StepLine(Base.AddMinutes(-20), 10));
        var coldPath = WriteTranscript(brain, "conv-cold", StepLine(Base.AddMinutes(-60), 20));
        File.SetLastWriteTimeUtc(coldPath, DateTime.UtcNow.AddMinutes(-30));

        var clock = 1_000_000L;
        var ledger = new AntigravityTranscriptLedger([brain])
        {
            ColdFileTiering = true,
            MonotonicMilliseconds = () => clock
        };

        // Full round 1 reads both; full round 2 at +30s settles conv-cold out of the hot set while conv-hot stays hot.
        var r1 = ledger.ReadSnapshot(Base);
        Expect(r1.Steps.Length == 2 && r1.Ledger.Complete, "lock/r1 unexpected.");
        clock += 30_000;
        var r2 = ledger.ReadSnapshot(Base);
        Expect(r2.Steps.Length == 2 && r2.Ledger.Complete, "lock/r2 unexpected.");

        // Add a brand-new conversation (only discoverable by a full directory scan) and append to conv-hot while locking it.
        WriteTranscript(brain, "conv-new", StepLine(Base.AddMinutes(-5), 99));
        File.AppendAllText(hotPath, StepLine(Base.AddMinutes(-4), 30) + "\n");
        clock += 2_000;

        using (new FileStream(hotPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var duringLock = ledger.ReadSnapshot(Base);
            Expect(duringLock.Steps.Length == 2 && !duringLock.Ledger.Complete,
                "lock/during: locked hot file must temporarily drop completeness.");
        }

        // 2s later (still well inside the 30s interval): must recover conv-hot via HOT round WITHOUT full directory scan!
        clock += 2_000;
        var recovered = ledger.ReadSnapshot(Base);
        Expect(recovered.Steps.Length == 3 && recovered.Steps.Sum(s => s.TotalTokens) == 60 && recovered.Ledger.Complete,
            $"lock/recovered: transient lock on known hot file forced an unnecessary full directory scan (steps={recovered.Steps.Length}, complete={recovered.Ledger.Complete}).");

        // Once the 30s interval elapses, the scheduled full round picks up conv-new.
        clock += 26_000;
        var afterInterval = ledger.ReadSnapshot(Base);
        Expect(afterInterval.Steps.Length == 4 && afterInterval.Steps.Sum(s => s.TotalTokens) == 159 && afterInterval.Ledger.Complete,
            $"lock/after-interval: scheduled full round did not discover conv-new (steps={afterInterval.Steps.Length}).");
        return Task.CompletedTask;
    }

    private static async Task AssertGeminiKeptOnFailureAsync(
        AntigravityObservationStore store, SnapshotRevisionTracker tracker, DateTimeOffset at,
        double expectedWeeklyLeft, double expectedSessionLeft, string phase)
    {
        var overview = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, at, 1, default);
        var wk = overview.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Weekly", WindowSeconds: 604800 });
        var ses = overview.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Session", WindowSeconds: 18000 });
        Expect(wk?.Pool?.GroupName == "Gemini Models" && ses?.Pool?.GroupName == "Gemini Models",
            $"[{phase}] B3 regression: lost Gemini Models group on failure (weekly={wk?.Pool?.GroupName ?? "null"}, session={ses?.Pool?.GroupName ?? "null"}).");

        var figures = QuotaFigures.Build(overview, at).ToDictionary(f => f.Id);
        Expect(figures.TryGetValue("google.gemini.7d", out var figW) && figW.Left == expectedWeeklyLeft && figW.State == "last"
            && figures.TryGetValue("google.gemini.5h", out var fig5) && fig5.Left == expectedSessionLeft && fig5.State == "last"
            && !figures.ContainsKey("google.other.7d.weekly") && !figures.ContainsKey("google.other.5h.session"),
            $"[{phase}] QuotaFigures lost google.gemini.* or drifted to google.other.*: {string.Join(", ", figures.Values.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");

        var ql = QuickLookProjector.Build(overview, null, at, TimeZoneInfo.Utc);
        Expect(ql.Rows.Any(r => r.Provider == "google" && r.Minutes == 10080)
            && ql.Rows.Any(r => r.Provider == "google" && r.Minutes == 300),
            $"[{phase}] QuickLook dropped Gemini rows on failure: {string.Join(", ", ql.Rows.Select(r => $"{r.Provider}:{r.Slot}:{r.Minutes}:{r.State}"))}");
    }

    private static async Task VerifyContinuousRenameAndRetiredPoolAsync(string root)
    {
        var home = Path.Combine(root, "t3");
        var dbDir = Path.Combine(root, "obs");
        await WriteSettingsAsync(home);
        var t0 = Base.AddMinutes(-20);
        var t1 = Base.AddMinutes(-15);
        var t2 = Base.AddMinutes(-10); // rename happens 5m after t1 (same cycle, continuous!)
        var t3 = Base.AddMinutes(-5);
        var resetW = Base.AddDays(5);
        var reset5 = Base.AddHours(4);
        var clock = Base;

        var tracker = new SnapshotRevisionTracker("merge-cont");
        var store = new AntigravityObservationStore(dbDir, tracker);
        var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

        await WriteCacheAsync(home, t0,
            Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 10, resetW),
            Window("gemini-5h", "Gemini Models · 5-hour", "session", 300, 5, reset5),
            Window("retired-pool", "Legacy Partner · Weekly", "weekly", 10080, 40, resetW));
        await worker.PollAsync(default);

        await WriteCacheAsync(home, t1,
            Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 12, resetW),
            Window("gemini-5h", "Gemini Models · 5-hour", "session", 300, 8, reset5),
            Window("retired-pool", "Legacy Partner · Weekly", "weekly", 10080, 42, resetW));
        await worker.PollAsync(default);

        // Rename Gemini pools and retire "Legacy Partner · Weekly" (no longer reported).
        await WriteCacheAsync(home, t2,
            Window("gemini-weekly", "Weekly", "weekly", 10080, 15, resetW),
            Window("gemini-5h", "Session", "session", 300, 11, reset5),
            Window("other-weekly", "Claude and GPT weekly", "weekly", 10080, 30, resetW));
        await worker.PollAsync(default);

        await WriteCacheAsync(home, t3,
            Window("gemini-weekly", "Weekly", "weekly", 10080, 18, resetW),
            Window("gemini-5h", "Session", "session", 300, 14, reset5),
            Window("other-weekly", "Claude and GPT weekly", "weekly", 10080, 33, resetW));
        await worker.PollAsync(default);

        var overview = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, Base, 1, default);

        // Must be 4 lines total (Weekly merged, Session merged, Claude and GPT weekly, retired Legacy Partner · Weekly), NOT 6!
        Expect(overview.Lines.Length == 4,
            $"#13 expected 4 merged lines (Weekly, Session, Claude/GPT, retired Legacy Partner), got {overview.Lines.Length}: " +
            string.Join(" | ", overview.Lines.Select(l => $"{l.Pool?.GroupName}/{l.Pool?.PoolName}({l.Pool?.WindowSeconds}):{l.Points.Length}")));

        var weeklyLine = overview.Lines.Single(l => l.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 });
        Expect(weeklyLine.Points.Length == 4
            && weeklyLine.Points.Select(p => p.UsedPercent).SequenceEqual(new double?[] { 10, 12, 15, 18 })
            && weeklyLine.Points[2].At == t2 && weeklyLine.Points[2].Gap is null,
            $"#13 weekly merged line points/seam mismatch: {string.Join(", ", weeklyLine.Points.Select(p => $"{p.UsedPercent}({p.Gap ?? "ok"})"))}");

        var sessionLine = overview.Lines.Single(l => l.Pool is { GroupName: "Gemini Models", PoolName: "Session", WindowSeconds: 18000 });
        Expect(sessionLine.Points.Length == 4
            && sessionLine.Points.Select(p => p.UsedPercent).SequenceEqual(new double?[] { 5, 8, 11, 14 })
            && sessionLine.Points[2].At == t2 && sessionLine.Points[2].Gap is null,
            $"#13 session merged line points/seam mismatch: {string.Join(", ", sessionLine.Points.Select(p => $"{p.UsedPercent}({p.Gap ?? "ok"})"))}");

        // Genuinely retired pool MUST remain separate with its last timestamp at t1 (< t3, so UI marks "· 历史").
        var retiredLine = overview.Lines.Single(l => l.Pool is { GroupName: "Legacy Partner", PoolName: "Legacy Partner · Weekly", WindowSeconds: 604800 });
        Expect(retiredLine.Points.Length == 2 && retiredLine.Points[^1].At == t1,
            $"Genuinely retired pool was altered or merged: count={retiredLine.Points.Length}, last={retiredLine.Points.LastOrDefault()?.At:O}.");

        // Cards / QuickLook remain completely aligned with the merged lines!
        var figures = QuotaFigures.Build(overview, Base).ToDictionary(f => f.Id);
        Expect(figures["google.gemini.7d"] is { Left: 82, State: "current" }
            && figures["google.gemini.5h"] is { Left: 86, State: "current" },
            "QuotaFigures disagreed with merged lines.");
    }

    private static async Task VerifyOutageSeamAndProbeFailureMergeAsync(string root)
    {
        var home = Path.Combine(root, "t3");
        var dbDir = Path.Combine(root, "obs");
        await WriteSettingsAsync(home);
        var tOld = Base.AddHours(-3);
        var tNew = Base.AddMinutes(-5); // >17m outage across rename
        var reset1 = Base.AddHours(-1);
        var reset2 = Base.AddDays(6);
        var clock = Base;

        var tracker = new SnapshotRevisionTracker("merge-outage");
        var store = new AntigravityObservationStore(dbDir, tracker);
        var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

        await WriteCacheAsync(home, tOld,
            Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 95, reset1));
        await worker.PollAsync(default);
        await WriteCacheAsync(home, tNew,
            Window("gemini-weekly", "Weekly", "weekly", 10080, 4, reset2));
        await worker.PollAsync(default);

        // Now trigger a probe failure right after the rename (tests B3 + #13 combined!).
        clock = Base.AddMinutes(1);
        await WriteUnavailableCacheAsync(home, clock, "probeFailed");
        await worker.PollAsync(default);

        var overview = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
        Expect(overview.Lines.Length == 1,
            $"#13+B3 expected 1 merged line even after probe failure, got {overview.Lines.Length}.");
        var line = overview.Lines.Single();
        Expect(line.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 }
            && line.Points.Length == 2
            && line.Points[0].UsedPercent == 95 && line.Points[1].UsedPercent == 4
            && line.Points[1].Gap == "gap",
            $"#13 outage seam must stay merged as one line with gap at seam: {string.Join(", ", line.Points.Select(p => $"{p.UsedPercent}({p.Gap ?? "ok"})"))}");

        var fig = QuotaFigures.Build(overview, clock).Single(f => f.Id == "google.gemini.7d");
        Expect(fig is { Left: 96, State: "last" }, $"#13+B3 card lost last reading: {fig}.");
    }

    private static async Task VerifyOverlapAndUnverifiedNeverMergeAsync(string root)
    {
        var home = Path.Combine(root, "t3");
        var dbDir = Path.Combine(root, "obs");
        await WriteSettingsAsync(home);
        var t0 = Base.AddMinutes(-10);
        var t1 = Base.AddMinutes(-5);
        var reset = Base.AddDays(5);
        var clock = Base;

        var tracker = new SnapshotRevisionTracker("merge-guard");
        var store = new AntigravityObservationStore(dbDir, tracker);
        var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

        // 1. Same-timestamp overlap: both legacy name and shortened name appear at t0 -> MUST NOT merge!
        await WriteCacheAsync(home, t0,
            Window("gemini-weekly-old", "Gemini Models · Weekly", "weekly", 10080, 20, reset),
            Window("gemini-weekly", "Weekly", "weekly", 10080, 25, reset));
        await worker.PollAsync(default);
        var overlap = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
        Expect(overlap.Lines.Length == 2,
            $"Same-timestamp overlapping pools must NOT be merged: got {overlap.Lines.Length} lines.");

        // 2. Separate instance where "Weekly" is NOT verified Gemini ("not-gemini") -> MUST NOT merge with "Gemini Models · Weekly"!
        var home2 = Path.Combine(root, "t3-unverified");
        var dbDir2 = Path.Combine(root, "obs-unverified");
        await WriteSettingsAsync(home2);
        var tracker2 = new SnapshotRevisionTracker("merge-unverified");
        var store2 = new AntigravityObservationStore(dbDir2, tracker2);
        var worker2 = new AntigravityObservationWorker(new T3CodeAnalyticsService([home2], () => clock), store2);
        await WriteCacheAsync(home2, t0, Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 20, reset));
        await worker2.PollAsync(default);
        await WriteCacheAsync(home2, t1, Window("not-gemini", "Weekly", "weekly", 10080, 30, reset));
        await worker2.PollAsync(default);
        var unverified = await LocalDashboardHost.ReadAntigravityOverviewAsync(store2, tracker2, clock, 1, default);
        Expect(unverified.Lines.Length == 2,
            $"Unverified non-Gemini Weekly must NOT merge with Gemini Models · Weekly: got {unverified.Lines.Length} lines.");
    }

    private static long? ReadProcessRchar()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/io")) return null;
        foreach (var line in File.ReadLines("/proc/self/io"))
        {
            if (line.StartsWith("rchar:", StringComparison.Ordinal))
                return long.TryParse(line.AsSpan(6).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value : null;
        }
        return null;
    }

    private static long? ReadLedgerMetric(AntigravityTranscriptLedger ledger, string propertyName)
    {
        var prop = typeof(AntigravityTranscriptLedger).GetProperty(propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return prop?.GetValue(ledger) is long value ? value : null;
    }

    private static string TranscriptPath(string root, string conversation) =>
        Path.Combine(root, conversation, ".system_generated", "logs", "transcript.jsonl");

    private static string WriteTranscript(string root, string conversation, params string[] lines)
    {
        var path = TranscriptPath(root, conversation);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string StepLine(DateTimeOffset at, long fresh) => JsonSerializer.Serialize(new
    {
        type = "PLANNER_RESPONSE",
        created_at = at.ToString("O"),
        model = Model,
        input_tokens = fresh,
        cache_read_tokens = 0,
        output_tokens = 0
    });

    public static Task P0LongJsonWhitespaceBetweenPropertyAndColonDoesNotHangAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-p0-");
        var timedOut = false;
        try
        {
            var brain = Path.Combine(root.FullName, "brain");
            var t1 = Base.AddMinutes(-10).ToString("O");

            // Case 1 (exact P0 counterexample): empty property name + 65,534 spaces before ':', valid JSON, followed by normal line.
            var hangLine = "{\"\" " + new string(' ', 65533) + ":1,\"created_at\":\"" + t1 + "\",\"input_tokens\":7}";
            using (JsonDocument.Parse(hangLine)) { }
            var normalLine = StepLine(Base.AddMinutes(-5), 7);
            WriteTranscript(brain, "conv-empty-prop-spaces", hangLine, normalLine);

            // Case 2: target property name "input_tokens" followed by 65,522 spaces before ':' -> must preserve property name!
            var targetPropSpaces = "{\"created_at\":\"" + t1 + "\",\"input_tokens\"" + new string(' ', 65522) + ":13}";
            using (JsonDocument.Parse(targetPropSpaces)) { }
            WriteTranscript(brain, "conv-target-prop-spaces", targetPropSpaces, normalLine);

            // Case 3: 65,534 spaces before a non-string token (number / boolean) + normal line.
            var spacesBeforeNum = "{\"a\":" + new string(' ', 65534) + "1,\"created_at\":\"" + t1 + "\",\"input_tokens\":11}";
            using (JsonDocument.Parse(spacesBeforeNum)) { }
            WriteTranscript(brain, "conv-spaces-before-num", spacesBeforeNum, normalLine);

            // Case 4: oversized 70 KiB number token (bounded slow-path fallback) + normal line.
            var giantNumber = "{\"num\":1." + new string('0', 70_000) + "1,\"created_at\":\"" + t1 + "\",\"input_tokens\":19}";
            using (JsonDocument.Parse(giantNumber)) { }
            WriteTranscript(brain, "conv-giant-number", giantNumber, normalLine);

            // Run with a hard timeout so an infinite loop fails fast instead of hanging the suite.
            var ledger = new AntigravityTranscriptLedger([brain]);
            var task = Task.Run(() => ledger.ReadSnapshot(Base));
            if (!task.Wait(TimeSpan.FromSeconds(5)))
            {
                timedOut = true;
                throw new TimeoutException("P0 regression: AntigravityTranscriptLedger.ReadSnapshot hung on valid long JSON with whitespace before ':'.");
            }
            var snap = task.Result;
            var expectedTokens = (7 + 7) + (13 + 7) + (11 + 7) + (19 + 7);
            Expect(snap.Steps.Length == 8 && snap.Steps.Sum(s => s.TotalTokens) == expectedTokens && snap.Ledger.Complete,
                $"P0 long JSON cases mismatch: steps={snap.Steps.Length}/8, tokens={snap.Steps.Sum(s => s.TotalTokens)}/{expectedTokens}, complete={snap.Ledger.Complete}.");
            return Task.CompletedTask;
        }
        finally
        {
            if (timedOut)
            {
                try { root.Delete(recursive: true); } catch { }
            }
            else
            {
                root.Delete(recursive: true);
            }
        }
    }

    public static async Task MidFileRewriteFollowedByGrowthNeverReusesStaleCountsAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-mid-");
        try
        {
            var pad = new string('p', 900);
            string CallRow(int index, long tokens) => JsonSerializer.Serialize(new
            {
                type = "PLANNER_RESPONSE",
                created_at = Base.AddMinutes(-200).AddSeconds(index * 5).ToString("O"),
                model = Model,
                content = pad,
                input_tokens = tokens,
                cache_read_tokens = 0,
                output_tokens = 0
            });
            string NoteRow(int index, int extraPad = 0) => JsonSerializer.Serialize(new
            {
                type = "USER_INPUT",
                created_at = Base.AddMinutes(-200).AddSeconds(index * 5).ToString("O"),
                content = new string('n', 900 + extraPad)
            });

            // 1. Edit line 51 (100 -> 900) in-place + append 7 tokens, then RequireFullRound, then append 8 tokens.
            {
                var brain = Path.Combine(root.FullName, "edit");
                var lines = Enumerable.Range(0, 100).Select(i => CallRow(i, 100)).ToArray();
                var path = WriteTranscript(brain, "c1", lines);
                var ledger = new AntigravityTranscriptLedger([brain]);
                var s1 = ledger.ReadSnapshot(Base);
                Expect(s1.Steps.Length == 100 && s1.Steps.Sum(s => s.TotalTokens) == 10_000 && s1.Ledger.Complete, "edit/first mismatch.");

                lines[50] = CallRow(50, 900);
                var rewritten = string.Join("\n", lines) + "\n" + CallRow(100, 7) + "\n";
                await WriteInPlacePreservingHandleIdentityAsync(path, rewritten);
                var s2 = ledger.ReadSnapshot(Base);
                Expect(s2.Steps.Length == 101 && s2.Steps.Sum(s => s.TotalTokens) == 10_807 && s2.Ledger.Complete,
                    $"edit/second missed mid-file rewrite: steps={s2.Steps.Length}/101, tokens={s2.Steps.Sum(s => s.TotalTokens)}/10807.");

                ledger.RequireFullRound();
                var sForced = ledger.ReadSnapshot(Base);
                Expect(sForced.Steps.Length == 101 && sForced.Steps.Sum(s => s.TotalTokens) == 10_807 && sForced.Ledger.Complete,
                    $"edit/forced mismatch: steps={sForced.Steps.Length}, tokens={sForced.Steps.Sum(s => s.TotalTokens)}.");

                await File.AppendAllTextAsync(path, CallRow(101, 8) + "\n", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(4));
                var s3 = ledger.ReadSnapshot(Base);
                Expect(s3.Steps.Length == 102 && s3.Steps.Sum(s => s.TotalTokens) == 10_815 && s3.Ledger.Complete,
                    $"edit/further mismatch: steps={s3.Steps.Length}/102, tokens={s3.Steps.Sum(s => s.TotalTokens)}/10815.");
            }

            // 2. Cancel middle call (line 51 becomes non-call) + append 7 tokens.
            {
                var brain = Path.Combine(root.FullName, "deletecall");
                var lines = Enumerable.Range(0, 100).Select(i => CallRow(i, 100)).ToArray();
                var path = WriteTranscript(brain, "c2", lines);
                var ledger = new AntigravityTranscriptLedger([brain]);
                var s1 = ledger.ReadSnapshot(Base);
                Expect(s1.Steps.Length == 100 && s1.Steps.Sum(s => s.TotalTokens) == 10_000, "deletecall/first mismatch.");

                lines[50] = NoteRow(50, extraPad: 100);
                var rewritten = string.Join("\n", lines) + "\n" + CallRow(100, 7) + "\n";
                await WriteInPlacePreservingHandleIdentityAsync(path, rewritten);
                var s2 = ledger.ReadSnapshot(Base);
                Expect(s2.Steps.Length == 100 && s2.Steps.Sum(s => s.TotalTokens) == 9_907 && s2.Ledger.Complete,
                    $"deletecall/second overcounted removed middle call: steps={s2.Steps.Length}/100, tokens={s2.Steps.Sum(s => s.TotalTokens)}/9907.");
            }

            // 3. Turn middle non-call into a 101-token call + append 7 tokens.
            {
                var brain = Path.Combine(root.FullName, "insertcall");
                var lines = Enumerable.Range(0, 100).Select(i => i == 50 ? NoteRow(50) : CallRow(i, 100)).ToArray();
                var path = WriteTranscript(brain, "c3", lines);
                var ledger = new AntigravityTranscriptLedger([brain]);
                var s1 = ledger.ReadSnapshot(Base);
                Expect(s1.Steps.Length == 99 && s1.Steps.Sum(s => s.TotalTokens) == 9_900, "insertcall/first mismatch.");

                lines[50] = CallRow(50, 101);
                var rewritten = string.Join("\n", lines) + "\n" + CallRow(100, 7) + "\n";
                await WriteInPlacePreservingHandleIdentityAsync(path, rewritten);
                var s2 = ledger.ReadSnapshot(Base);
                Expect(s2.Steps.Length == 101 && s2.Steps.Sum(s => s.TotalTokens) == 10_008 && s2.Ledger.Complete,
                    $"insertcall/second missed inserted middle call: steps={s2.Steps.Length}/101, tokens={s2.Steps.Sum(s => s.TotalTokens)}/10008.");
            }

            // 4. Truncate original file and rewrite with line 51 edited (100 -> 900) + append 7 tokens.
            {
                var brain = Path.Combine(root.FullName, "truncgrow");
                var lines = Enumerable.Range(0, 100).Select(i => CallRow(i, 100)).ToArray();
                var path = WriteTranscript(brain, "c4", lines);
                var ledger = new AntigravityTranscriptLedger([brain]);
                var s1 = ledger.ReadSnapshot(Base);
                Expect(s1.Steps.Length == 100 && s1.Steps.Sum(s => s.TotalTokens) == 10_000, "truncgrow/first mismatch.");

                lines[50] = CallRow(50, 900);
                await using (var fs = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite))
                {
                    var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n" + CallRow(100, 7) + "\n");
                    await fs.WriteAsync(bytes);
                }
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
                var s2 = ledger.ReadSnapshot(Base);
                Expect(s2.Steps.Length == 101 && s2.Steps.Sum(s => s.TotalTokens) == 10_807 && s2.Ledger.Complete,
                    $"truncgrow/second missed truncated+grown rewrite: steps={s2.Steps.Length}/101, tokens={s2.Steps.Sum(s => s.TotalTokens)}/10807.");
            }

            // 5. Move deleted middle call verbatim to the end (must NOT double-count!).
            {
                var brain = Path.Combine(root.FullName, "moved");
                var lines = Enumerable.Range(0, 100).Select(i => CallRow(i, 100)).ToArray();
                var movedLine = lines[50];
                var path = WriteTranscript(brain, "c5", lines);
                var ledger = new AntigravityTranscriptLedger([brain]);
                var s1 = ledger.ReadSnapshot(Base);
                Expect(s1.Steps.Length == 100 && s1.Steps.Sum(s => s.TotalTokens) == 10_000, "moved/first mismatch.");

                lines[50] = NoteRow(50, extraPad: 100);
                var rewritten = string.Join("\n", lines) + "\n" + movedLine + "\n";
                await WriteInPlacePreservingHandleIdentityAsync(path, rewritten);
                var s2 = ledger.ReadSnapshot(Base);
                Expect(s2.Steps.Length == 100 && s2.Steps.Sum(s => s.TotalTokens) == 10_000 && s2.Ledger.Complete,
                    $"moved/second double-counted moved middle call: steps={s2.Steps.Length}/100, tokens={s2.Steps.Sum(s => s.TotalTokens)}/10000.");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    public static async Task LegacyR45DatabaseUpgradeSeparatesSameNameDifferentDurationsAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-r45db-");
        try
        {
            var home = Path.Combine(root.FullName, "t3");
            var dbDir = Path.Combine(root.FullName, "obs");
            await WriteSettingsAsync(home);
            Directory.CreateDirectory(dbDir);
            var slot = AntigravityObservationStore.SourceSlot(home);
            var dbPath = Path.Combine(dbDir, slot + ".db");

            var t0 = Base.AddMinutes(-20);
            var t1 = Base.AddMinutes(-10);
            var t2 = Base.AddMinutes(-5);
            var t3 = Base.AddMinutes(-1);
            var reset = Base.AddDays(5);

            // Seed an actual r45 (530f251) schema database with strict IN (18000,604800) constraints,
            // containing Weekly (604800s, 22%) and Burst (NULL duration, 33%).
            SeedLegacyR45Database(dbPath, slot, "same-id",
                (1, "Weekly", null, 604800, t0.UtcTicks, 22.0, reset.UtcTicks),
                (2, "Burst", null, null, t0.UtcTicks, 33.0, null));

            var clock = Base;
            var tracker = new SnapshotRevisionTracker("r45-upgrade");
            var store = new AntigravityObservationStore(dbDir, tracker);
            var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

            // Cross-poll: Burst 60m (10%) then Burst 1440m (70%).
            await WriteCacheAsync(home, t1, Window("burst-60", "Burst", "other", 60, 10, reset));
            await worker.PollAsync(default);
            await WriteCacheAsync(home, t2, Window("burst-1440", "Burst", "other", 1440, 70, reset));
            await worker.PollAsync(default);

            var afterCross = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
            var burstNull = afterCross.Lines.SingleOrDefault(l => l.Pool is { PoolName: "Burst", WindowSeconds: null });
            var burst60 = afterCross.Lines.SingleOrDefault(l => l.Pool is { PoolName: "Burst", WindowSeconds: 3600 });
            var burst1440 = afterCross.Lines.SingleOrDefault(l => l.Pool is { PoolName: "Burst", WindowSeconds: 86400 });
            Expect(burstNull is not null && burstNull.Points.Select(p => p.UsedPercent).SequenceEqual(new double?[] { 33 })
                && burst60 is not null && burst60.Points.Select(p => p.UsedPercent).SequenceEqual(new double?[] { 10 })
                && burst1440 is not null && burst1440.Points.Select(p => p.UsedPercent).SequenceEqual(new double?[] { 70 }),
                $"r45 upgrade collapsed same-name custom/NULL durations: " +
                string.Join(" | ", afterCross.Lines.Select(l => $"{l.Pool?.PoolName}/{l.Pool?.WindowSeconds}=[{string.Join(",", l.Points.Select(p => p.UsedPercent))}]")));
            var bal1440 = afterCross.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Burst", WindowSeconds: 86400 });
            Expect(bal1440 is { State: "observed", UsedPercent: 70 },
                $"r45 upgrade lost current value of Burst 1440m: {bal1440}.");

            // Simultaneous same-timestamp reporting of both Burst 60m (15%) and Burst 1440m (75%) -> NO conflict!
            await WriteCacheAsync(home, t3,
                Window("burst-60", "Burst", "other", 60, 15, reset),
                Window("burst-1440", "Burst", "other", 1440, 75, reset));
            await worker.PollAsync(default);
            var afterSimul = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
            var bal60Now = afterSimul.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Burst", WindowSeconds: 3600 });
            var bal1440Now = afterSimul.Balances.SingleOrDefault(b => b.Pool is { PoolName: "Burst", WindowSeconds: 86400 });
            Expect(bal60Now is { State: "observed", UsedPercent: 15 } && bal1440Now is { State: "observed", UsedPercent: 75 },
                $"Simultaneous Burst 60m + 1440m conflicted after r45 upgrade: 60m={bal60Now?.State}/{bal60Now?.UsedPercent}, 1440m={bal1440Now?.State}/{bal1440Now?.UsedPercent}.");

            // Verify schema migration preserved IDs, foreign keys, unique index, and all 6 ag_* append-only triggers.
            using var db = store.Open(slot, SqliteOpenMode.ReadWrite);
            using (var fk = db.CreateCommand())
            {
                fk.CommandText = "PRAGMA foreign_key_check;";
                using var r = fk.ExecuteReader();
                Expect(!r.Read(), "Migrated DB has foreign key violations.");
            }
            using (var trg = db.CreateCommand())
            {
                trg.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND name LIKE 'ag_%';";
                Expect((long)trg.ExecuteScalar()! == 6, "Migrated DB lost ag_* append-only triggers.");
            }
            using (var ids = db.CreateCommand())
            {
                ids.CommandText = "SELECT binding_id, pool_name, window_seconds FROM ag_pool_binding WHERE binding_id IN (1,2) ORDER BY binding_id;";
                using var r = ids.ExecuteReader();
                Expect(r.Read() && r.GetInt64(0) == 1 && r.GetString(1) == "Weekly" && r.GetInt32(2) == 604800
                    && r.Read() && r.GetInt64(0) == 2 && r.GetString(1) == "Burst" && r.IsDBNull(2),
                    "Migrated DB did not preserve original binding IDs and NULL window_seconds.");
            }
            foreach (var badSql in new[] { "UPDATE ag_pool_binding SET status='missing'", "DELETE FROM ag_quota_observation", "DELETE FROM ag_quota_transition" })
            {
                var blocked = false;
                try
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = badSql;
                    cmd.ExecuteNonQuery();
                }
                catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 1811 && ex.Message.Contains("append-only", StringComparison.Ordinal))
                {
                    blocked = true;
                }
                Expect(blocked, $"Migrated DB failed to block append-only violation: {badSql}");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static async Task StaleOrMixedEvidenceNeverPollutesGeminiMappingOrMergedHistoryAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-ev-");
        try
        {
            var reset = Base.AddDays(5);

            // Case A (oldunverified): r45 wrote not-gemini Weekly 83% at t1; after upgrade an earlier t0=t1-1m gemini-weekly 11% arrives.
            // 83% MUST NOT be tagged as Gemini Models!
            {
                var home = Path.Combine(root.FullName, "oldunverified", "t3");
                var dbDir = Path.Combine(root.FullName, "oldunverified", "obs");
                await WriteSettingsAsync(home);
                Directory.CreateDirectory(dbDir);
                var slot = AntigravityObservationStore.SourceSlot(home);
                var t1 = Base.AddMinutes(-2);
                var t0 = t1.AddMinutes(-1);
                SeedLegacyR45Database(Path.Combine(dbDir, slot + ".db"), slot, "same-id",
                    (1, "Weekly", null, 604800, t1.UtcTicks, 83.0, reset.UtcTicks));

                var clock = Base;
                var tracker = new SnapshotRevisionTracker("ev-old");
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);
                await WriteCacheAsync(home, t0, Window("gemini-weekly", "Weekly", "weekly", 10080, 11, reset));
                await worker.PollAsync(default);

                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var figs = QuotaFigures.Build(ov, clock).ToDictionary(f => f.Id);
                Expect(!(figs.TryGetValue("google.gemini.7d", out var gem) && gem.Left == 17 && gem.State == "current"),
                    $"Unverified r45 83% reading was wrongly labeled Gemini current: {string.Join(", ", figs.Values.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
                Expect(figs.TryGetValue("google.other.7d.weekly", out var other) && other is { Left: 17, State: "current" },
                    $"Unverified r45 83% reading did not remain google.other.7d.weekly=17:current: {string.Join(", ", figs.Values.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
            }

            // Case B (mix & mixed-fail): Gemini Models · Weekly 11% -> not-gemini Weekly 83% -> gemini-weekly Weekly 33% (and 19% + probeFailed).
            // 83% MUST NEVER appear on any Gemini Models line, and legacy [11] must NOT merge across foreign 83% into [11, 83, 33]!
            foreach (var probeFailAfter in new[] { false, true })
            {
                var tag = probeFailAfter ? "mix-fail" : "mix";
                var home = Path.Combine(root.FullName, tag, "t3");
                var dbDir = Path.Combine(root.FullName, tag, "obs");
                await WriteSettingsAsync(home);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker(tag);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

                await WriteCacheAsync(home, Base.AddMinutes(-15), Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 11, reset));
                await worker.PollAsync(default);
                await WriteCacheAsync(home, Base.AddMinutes(-10), Window("not-gemini", "Weekly", "weekly", 10080, 83, reset));
                await worker.PollAsync(default);
                var latestUsed = probeFailAfter ? 19.0 : 33.0;
                await WriteCacheAsync(home, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, latestUsed, reset));
                await worker.PollAsync(default);
                if (probeFailAfter)
                {
                    await WriteUnavailableCacheAsync(home, Base.AddMinutes(-1), "probeFailed");
                    await worker.PollAsync(default);
                }

                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var geminiLines = ov.Lines.Where(l => string.Equals(l.Pool?.GroupName, "Gemini Models", StringComparison.Ordinal)).ToArray();
                Expect(geminiLines.All(l => l.Points.All(p => p.UsedPercent != 83.0)),
                    $"[{tag}] Non-Gemini 83% leaked into Gemini Models history line: " +
                    string.Join(" | ", geminiLines.Select(l => $"{l.Pool?.PoolName}=[{string.Join(",", l.Points.Select(p => p.UsedPercent))}]")));
                var figs = QuotaFigures.Build(ov, clock).ToDictionary(f => f.Id);
                var expectedLeft = 100.0 - latestUsed;
                var expectedState = probeFailAfter ? "last" : "current";
                Expect(figs.TryGetValue("google.gemini.7d", out var gem) && gem.Left == expectedLeft && gem.State == expectedState,
                    $"[{tag}] google.gemini.7d expected {expectedLeft}:{expectedState}, got {gem?.Left}:{gem?.State}.");
            }

            // Case C (mixmissing): not-gemini Weekly 83% -> gemini-weekly Weekly missing (null usedPercent).
            // Failure/missing fallback MUST verify the displayed reading's evidence -> google.gemini.7d must NOT get 17/last!
            {
                var home = Path.Combine(root.FullName, "mixmissing", "t3");
                var dbDir = Path.Combine(root.FullName, "mixmissing", "obs");
                await WriteSettingsAsync(home);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker("mixmissing");
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

                await WriteCacheAsync(home, Base.AddMinutes(-10), Window("not-gemini", "Weekly", "weekly", 10080, 83, reset));
                await worker.PollAsync(default);
                await WriteCacheAsync(home, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, null, reset));
                await worker.PollAsync(default);

                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var figs = QuotaFigures.Build(ov, clock).ToDictionary(f => f.Id);
                Expect(!(figs.TryGetValue("google.gemini.7d", out var gem) && gem.Left.HasValue),
                    $"mixmissing wrongly attributed non-Gemini 83% as google.gemini.7d last reading: {gem}.");
            }

            // Case D (inactive-legacy overlap guard): legacy pool has Current==null, yet legacyLast (t2) >= targetFirst (t1) -> must NOT merge!
            {
                var home = Path.Combine(root.FullName, "inactive-overlap", "t3");
                var dbDir = Path.Combine(root.FullName, "inactive-overlap", "obs");
                await WriteSettingsAsync(home);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker("inactive-overlap");
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

                await WriteCacheAsync(home, Base.AddMinutes(-20), Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 20, reset));
                await worker.PollAsync(default);
                await WriteCacheAsync(home, Base.AddMinutes(-15), Window("gemini-weekly", "Weekly", "weekly", 10080, 25, reset));
                await worker.PollAsync(default);
                await WriteCacheAsync(home, Base.AddMinutes(-10), Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 24, reset));
                await worker.PollAsync(default);
                await WriteCacheAsync(home, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, 28, reset));
                await worker.PollAsync(default);

                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                Expect(ov.Lines.Length == 2,
                    $"Inactive legacy pool with overlapping timestamps (legacyLast > targetFirst) was wrongly merged: lines={ov.Lines.Length}.");
            }

            // Case E (short-interval across reset): 1m apart crossing old reset into next week -> merged AND OverviewProjection marks reset!
            {
                var home = Path.Combine(root.FullName, "short-reset", "t3");
                var dbDir = Path.Combine(root.FullName, "short-reset", "obs");
                await WriteSettingsAsync(home);
                var tOld = Base.AddMinutes(-5);
                var oldReset = tOld.AddSeconds(30);
                var tNew = tOld.AddMinutes(1);
                var newReset = tNew.AddDays(7);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker("short-reset");
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

                await WriteCacheAsync(home, tOld, Window("gemini-weekly", "Gemini Models · Weekly", "weekly", 10080, 71, oldReset));
                await worker.PollAsync(default);
                await WriteCacheAsync(home, tNew, Window("gemini-weekly", "Weekly", "weekly", 10080, 13, newReset));
                await worker.PollAsync(default);

                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                Expect(ov.Lines.Length == 1 && ov.Lines[0].Points.Length == 2,
                    $"Short-interval reset rename should merge to 1 line with 2 points, got {ov.Lines.Length}.");
                var views = OverviewUsageProjector.Build(new OverviewQuery("bootstrap", TimeZoneInfo.Utc), clock,
                    OverviewLedger.Missing, OverviewLedger.Missing, OverviewT3.Missing, ov);
                var projectedLine = views.Google.QuotaHistory.Single();
                Expect(projectedLine.Points.Length == 2 && !projectedLine.Points[0].Reset && projectedLine.Points[1].Reset,
                    $"Short-interval reset across rename was not marked as Reset=true: [{string.Join(", ", projectedLine.Points.Select(p => $"{p.UsedPercent}:reset={p.Reset}"))}]");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static async Task MultibyteLongLinesAndShortLongTokenGateMatchR45Async()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-mb-");
        try
        {
            // Case A: 5,600,000 CJK chars ("中" = 3 UTF-8 bytes => 16.8 MiB UTF-8 > 16 MiB, but 5.6M UTF-16 chars < 16,777,216!).
            // Test both mid-file and at EOF.
            var bigCjk = new string('中', 5_600_000);
            var line1 = StepLine(Base.AddMinutes(-30), 1);
            var line2Big = "{\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"" + Base.AddMinutes(-20).ToString("O")
                + "\",\"model\":\"" + Model + "\",\"content\":\"" + bigCjk + "\",\"input_tokens\":2,\"cache_read_tokens\":0,\"output_tokens\":0}";
            var line3 = StepLine(Base.AddMinutes(-10), 3);

            foreach (var bigAtEnd in new[] { false, true })
            {
                var brain = Path.Combine(root.FullName, bigAtEnd ? "cjk-eof" : "cjk-mid");
                var path = TranscriptPath(brain, "conv-cjk");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                await using (var writer = new StreamWriter(path, append: false, utf8NoBom, 65536))
                {
                    if (!bigAtEnd)
                    {
                        await writer.WriteLineAsync(line1);
                        await writer.WriteLineAsync(line2Big);
                        await writer.WriteLineAsync(line3);
                    }
                    else
                    {
                        await writer.WriteLineAsync(line1);
                        await writer.WriteLineAsync(line3);
                        await writer.WriteLineAsync(line2Big);
                    }
                }
                var ledger = new AntigravityTranscriptLedger([brain]);
                var snap = ledger.ReadSnapshot(Base);
                Expect(snap.Steps.Length == 3 && snap.Steps.Sum(s => s.TotalTokens) == 6 && snap.Ledger.Complete,
                    $"Multibyte 5.6M CJK line (bigAtEnd={bigAtEnd}) was dropped or incomplete: steps={snap.Steps.Length}/3, tokens={snap.Steps.Sum(s => s.TotalTokens)}/6, complete={snap.Ledger.Complete}.");
            }

            // Case B: cache_read_tokens-only (no input_tokens/output_tokens) must be skipped on BOTH short (<64 KiB) and long (>64 KiB) lines.
            {
                var brain = Path.Combine(root.FullName, "cacheonly");
                var shortCacheOnly = JsonSerializer.Serialize(new
                {
                    type = "PLANNER_RESPONSE",
                    created_at = Base.AddMinutes(-25).ToString("O"),
                    model = Model,
                    content = "tiny",
                    cache_read_tokens = 2
                });
                var longCacheOnly = JsonSerializer.Serialize(new
                {
                    type = "PLANNER_RESPONSE",
                    created_at = Base.AddMinutes(-15).ToString("O"),
                    model = Model,
                    content = new string('a', 180_000),
                    cache_read_tokens = 2
                });
                WriteTranscript(brain, "conv-cacheonly", line1, shortCacheOnly, longCacheOnly, line3);
                var snap = new AntigravityTranscriptLedger([brain]).ReadSnapshot(Base);
                Expect(snap.Steps.Length == 2 && snap.Steps.Sum(s => s.TotalTokens) == 4 && snap.Ledger.Complete,
                    $"Short/long cache_read_tokens-only rule disagreed: steps={snap.Steps.Length}/2, tokens={snap.Steps.Sum(s => s.TotalTokens)}/4, complete={snap.Ledger.Complete}.");
            }

            // Case C: UTF-16 LE BOM and bare CR line separators (r45 StreamReader parity).
            {
                var brainUtf16 = Path.Combine(root.FullName, "utf16");
                var pathUtf16 = TranscriptPath(brainUtf16, "conv-u16");
                Directory.CreateDirectory(Path.GetDirectoryName(pathUtf16)!);
                var three = string.Join("\n", line1, StepLine(Base.AddMinutes(-20), 2), line3) + "\n";
                await File.WriteAllBytesAsync(pathUtf16, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(three)]);
                var snapU16 = new AntigravityTranscriptLedger([brainUtf16]).ReadSnapshot(Base);
                Expect(snapU16.Steps.Length == 3 && snapU16.Steps.Sum(s => s.TotalTokens) == 6 && snapU16.Ledger.Complete,
                    $"UTF-16 BOM transcript lost steps: steps={snapU16.Steps.Length}/3, tokens={snapU16.Steps.Sum(s => s.TotalTokens)}/6.");

                var brainCr = Path.Combine(root.FullName, "cronly");
                var pathCr = TranscriptPath(brainCr, "conv-cr");
                Directory.CreateDirectory(Path.GetDirectoryName(pathCr)!);
                var crContent = line1 + "\r" + StepLine(Base.AddMinutes(-20), 2) + "\r" + line3 + "\r";
                await File.WriteAllBytesAsync(pathCr, Encoding.UTF8.GetBytes(crContent));
                var snapCr = new AntigravityTranscriptLedger([brainCr]).ReadSnapshot(Base);
                Expect(snapCr.Steps.Length == 3 && snapCr.Steps.Sum(s => s.TotalTokens) == 6 && snapCr.Ledger.Complete,
                    $"Bare CR transcript lost steps: steps={snapCr.Steps.Length}/3, tokens={snapCr.Steps.Sum(s => s.TotalTokens)}/6.");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    public static async Task SkewedFutureReadingsSurviveCardsQuickLookAndSubsequentFailureAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-skew-");
        try
        {
            var reset = Base.AddDays(5);

            // Verify both +15s and +60s across Overview, QuotaFigures.Build + .At(now), QuickLookProjector + .At(now), and subsequent failure!
            foreach (var skewSeconds in new[] { 15, 60 })
            {
                var home = Path.Combine(root.FullName, $"s{skewSeconds}", "t3");
                var dbDir = Path.Combine(root.FullName, $"s{skewSeconds}", "obs");
                await WriteSettingsAsync(home);
                var now = Base;
                var clock = now;
                var tracker = new SnapshotRevisionTracker($"skew-{skewSeconds}");
                var store = new AntigravityObservationStore(dbDir, tracker);
                var service = new T3CodeAnalyticsService([home], () => clock);
                var worker = new AntigravityObservationWorker(service, store);

                // Seed prior reading 27% at now - 5m.
                await WriteCacheAsync(home, now.AddMinutes(-5),
                    Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset));
                await worker.PollAsync(default);

                // Valid future reading 39% at now + skewSeconds.
                await WriteCacheAsync(home, now.AddSeconds(skewSeconds),
                    Window("gemini-weekly", "Weekly", "weekly", 10080, 39, reset));
                await worker.PollAsync(default);

                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, now, 1, default);
                var bal = ov.Balances.Single(b => b.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 });
                Expect(bal is { State: "observed", UsedPercent: 39, RemainingPercent: 61 },
                    $"[+{skewSeconds}s] Overview balance wrong: {bal.State}/{bal.UsedPercent}.");

                var fig = QuotaFigures.Build(ov, now).Single(f => f.Id == "google.gemini.7d").At(now);
                Expect(fig is { Left: 61, State: "current" },
                    $"[+{skewSeconds}s] QuotaFigure.At(now) dropped skewed reading: {fig.Left}/{fig.State} (ReadAt={fig.ReadAt:O}, now={now:O}).");

                var ql = QuickLookProjector.Build(ov, null, now, TimeZoneInfo.Utc).At(now);
                var qlRow = ql.Rows.SingleOrDefault(r => r.Provider == "google" && r.Minutes == 10080);
                Expect(qlRow is { State: "current", RemainingPercent: 61 },
                    $"[+{skewSeconds}s] QuickLookProjector dropped skewed reading: state={qlRow?.State ?? "absent"}, rem={qlRow?.RemainingPercent}.");

                // Now cache read fails at the same wall-clock moment (still before now + skewSeconds) -> MUST stay 61/last, NOT revert to 73%!
                await File.WriteAllTextAsync(CachePath(home), "{");
                await worker.PollAsync(default);
                var ovFail = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, now, 1, default);
                var figFail = QuotaFigures.Build(ovFail, now).Single(f => f.Id == "google.gemini.7d").At(now);
                Expect(figFail is { Left: 61, State: "last" },
                    $"[+{skewSeconds}s] Failure after skewed reading reverted to older value: {figFail.Left}/{figFail.State}.");
            }

            // Only-reading case: single reading at +15s followed immediately by cache failure -> pool MUST NOT disappear!
            {
                var home = Path.Combine(root.FullName, "only-future", "t3");
                var dbDir = Path.Combine(root.FullName, "only-future", "obs");
                await WriteSettingsAsync(home);
                var now = Base;
                var clock = now;
                var tracker = new SnapshotRevisionTracker("skew-only");
                var store = new AntigravityObservationStore(dbDir, tracker);
                var service = new T3CodeAnalyticsService([home], () => clock);
                var worker = new AntigravityObservationWorker(service, store);

                await WriteCacheAsync(home, now.AddSeconds(15),
                    Window("gemini-weekly", "Weekly", "weekly", 10080, 39, reset));
                await worker.PollAsync(default);
                await WriteUnavailableCacheAsync(home, now, "probeFailed");
                await worker.PollAsync(default);

                var ovFail = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, now, 1, default);
                var figFail = QuotaFigures.Build(ovFail, now).SingleOrDefault(f => f.Id == "google.gemini.7d")?.At(now);
                Expect(figFail is { Left: 61, State: "last" },
                    $"Only-future reading vanished on subsequent failure: {figFail?.Left}/{figFail?.State ?? "missing"}.");

                // +61s is still rejected!
                await WriteCacheAsync(home, now.AddSeconds(61),
                    Window("gemini-weekly", "Weekly", "weekly", 10080, 50, reset));
                var rejected = (await service.GetAntigravityLimitsAsync()).Instances.Single();
                Expect(rejected.State == "unavailable" && rejected.Reason == "invalid_limits" && rejected.Windows.Count == 0,
                    $"+61s skew was not rejected: {rejected.State}/{rejected.Reason}.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static async Task InvalidatedOrReaddedInstanceDoesNotRegenerateOldGeminiCardAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix2-revoke-");
        try
        {
            var reset = Base.AddDays(5);

            async Task<(string Home, string OtherHome, string DbDir, SnapshotRevisionTracker Tracker, AntigravityObservationStore Store, AntigravityObservationWorker Worker, QuotaFigureBook Book, string Key1, long Epoch1)>
                SeedPairAsync(string name)
            {
                var home1 = Path.Combine(root.FullName, name, "t3-1");
                var home2 = Path.Combine(root.FullName, name, "t3-2");
                var dbDir = Path.Combine(root.FullName, name, "obs");
                await WriteSettingsAsync(home1);
                await WriteSettingsAsync(home2);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker(name);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => clock), store);

                await WriteCacheAsync(home1, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset));
                await WriteCacheAsync(home2, Base.AddMinutes(-4), Window("gemini-weekly", "Weekly", "weekly", 10080, 68, reset));
                await worker.PollAsync(default);

                var fence = tracker.Capture();
                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var book = new QuotaFigureBook(tracker, (provider, key, boot, ep) =>
                    provider == "google" ? store.Has(key, boot, ep) : false);
                book.Take(fence, QuotaFigures.Read(ov, clock, "google"), clock, clock);
                var key1 = ov.Balances.Single(b => b.UsedPercent == 27).ScopeKey!;
                Expect(book.Peek(clock)!.Length == 2 && store.Has(key1, fence.BootId, fence.ScopeEpoch),
                    $"[{name}] Initial seeded pair unexpected.");
                return (home1, home2, dbDir, tracker, store, worker, book, key1, fence.ScopeEpoch);
            }

            async Task AssertRevokedAsync(string label, AntigravityObservationStore store, SnapshotRevisionTracker tracker,
                QuotaFigureBook book, string key1, long epoch1, DateTimeOffset now, bool expectHistoryLine = true)
            {
                var boot = tracker.Capture().BootId;
                Expect(!store.Has(key1, boot, epoch1), $"[{label}] Revoked instance still reported as held by store.Has.");
                var ov = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, now, 1, default);
                if (expectHistoryLine)
                {
                    Expect(ov.Lines.Any(l => l.Points.Any(p => p.UsedPercent == 27)),
                        $"[{label}] Revoked configured instance dropped historical observations from lines.");
                }
                var figs = QuotaFigures.Build(ov, now);
                Expect(figs.Length == 1 && figs[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{label}] Revoked instance regenerated a card (expected only sibling 32:current): " +
                    string.Join(", ", figs.Select(f => $"{f.Id}={f.Left}:{f.State}")));
                book.Take(tracker.Capture(), QuotaFigures.Read(ov, now, "google"), now, now);
                var bookFigs = book.Peek(now) ?? [];
                Expect(bookFigs.Length == 1 && bookFigs[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{label}] Hot QuotaFigureBook kept revoked card: " +
                    string.Join(", ", bookFigs.Select(f => $"{f.Id}={f.Left}:{f.State}")));
            }

            // 1. status="signedOut" (returns reason=not_ready) -> revokes holding and generates NO card, sibling untouched.
            {
                var (home1, _, _, tracker, store, worker, book, key1, epoch1) = await SeedPairAsync("signedOut");
                await File.WriteAllTextAsync(CachePath(home1), JsonSerializer.Serialize(new
                {
                    driver = "antigravity",
                    instanceId = "same-id",
                    status = "signedOut",
                    usageLimits = new { checkedAt = Base.AddMinutes(-1), windows = new[] { Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset) } }
                }));
                await worker.PollAsync(default);
                await AssertRevokedAsync("signedOut", store, tracker, book, key1, epoch1, Base);
            }

            // 2. disabled (enabled=false in settings) -> revokes holding and generates NO card, sibling untouched.
            {
                var (home1, _, _, tracker, store, worker, book, key1, epoch1) = await SeedPairAsync("disabled");
                await File.WriteAllTextAsync(Path.Combine(home1, "userdata", "settings.json"),
                    """{"providerInstances":{"same-id":{"driver":"antigravity","enabled":false}}}""");
                await worker.PollAsync(default);
                await AssertRevokedAsync("disabled", store, tracker, book, key1, epoch1, Base);
            }

            // 3. instance_mismatch (cache instanceId != configured id) -> revokes holding and generates NO card.
            {
                var (home1, _, _, tracker, store, worker, book, key1, epoch1) = await SeedPairAsync("mismatch");
                await File.WriteAllTextAsync(CachePath(home1), JsonSerializer.Serialize(new
                {
                    driver = "antigravity",
                    instanceId = "different-id",
                    usageLimits = new { checkedAt = Base.AddMinutes(-1), windows = new[] { Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset) } }
                }));
                await worker.PollAsync(default);
                await AssertRevokedAsync("mismatch", store, tracker, book, key1, epoch1, Base);
            }

            // 4. Remove from settings, re-add with same ID + corrupted cache (both same process and after restart) -> NO old card!
            // Then receive a fresh valid reading under the new identity -> recovers cleanly and survives subsequent probe_failed!
            {
                var (home1, home2, dbDir, tracker, store, worker, book, key1, epoch1) = await SeedPairAsync("readd");
                await File.WriteAllTextAsync(Path.Combine(home1, "userdata", "settings.json"), """{"providerInstances":{}}""");
                await worker.PollAsync(default);
                await AssertRevokedAsync("removed", store, tracker, book, key1, epoch1, Base, expectHistoryLine: false);

                // Re-add with same ID and broken cache.
                await WriteSettingsAsync(home1);
                await File.WriteAllTextAsync(CachePath(home1), "{");
                await worker.PollAsync(default);
                await AssertRevokedAsync("readd-broken", store, tracker, book, key1, epoch1, Base);

                // Restart process while still re-added with broken cache -> still NO old card!
                var trackerRestart = new SnapshotRevisionTracker("readd-restart");
                var storeRestart = new AntigravityObservationStore(dbDir, trackerRestart);
                var workerRestart = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => Base), storeRestart);
                await workerRestart.PollAsync(default);
                var ovRestart = await LocalDashboardHost.ReadAntigravityOverviewAsync(storeRestart, trackerRestart, Base, 1, default);
                var restartFigs = QuotaFigures.Build(ovRestart, Base);
                Expect(restartFigs.Length == 1 && restartFigs[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"readd-restart regenerated old Gemini card: {string.Join(", ", restartFigs.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");

                // Valid reading under new identity arrives (41% used -> 59% left), then transient probe_failed -> keeps 59/last (NOT 73/last)!
                await WriteCacheAsync(home1, Base.AddMinutes(-1), Window("gemini-weekly", "Weekly", "weekly", 10080, 41, reset));
                await workerRestart.PollAsync(default);
                await WriteUnavailableCacheAsync(home1, Base, "probeFailed");
                await workerRestart.PollAsync(default);
                var ovAfterRecover = await LocalDashboardHost.ReadAntigravityOverviewAsync(storeRestart, trackerRestart, Base, 1, default);
                var recFigs = QuotaFigures.Build(ovAfterRecover, Base);
                Expect(recFigs.Length == 2
                    && recFigs.Any(f => f is { Left: 59, State: "last" })
                    && recFigs.Any(f => f is { Left: 32, State: "current" }),
                    $"Recovered new identity did not keep 59/last across transient probeFailed: {string.Join(", ", recFigs.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static async Task RevokedInstanceUnchangedCacheSameTimestampOutOfOrderAndHotBookIsolationAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-ag-fix3-revoke-");
        try
        {
            var reset = Base.AddDays(5);

            static long CountVerifiedEvents(AntigravityObservationStore store, string home, string instanceId)
            {
                var slot = AntigravityObservationStore.SourceSlot(home);
                using var db = store.Open(slot, SqliteOpenMode.ReadOnly);
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT COUNT(*) FROM instance_identity_event
                    WHERE source_slot = $slot AND instance_id = $id AND kind = 'verified';
                    """;
                cmd.Parameters.AddWithValue("$slot", slot);
                cmd.Parameters.AddWithValue("$id", instanceId);
                return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            }

            // 1. Disable -> re-enable with UNCHANGED cache bytes (both within-17m current and past-17m stale/last)
            //    plus process restart -> MUST NOT write 'verified' and MUST NOT revive old current/last card.
            foreach (var minutesAgo in new[] { 5, 20 })
            {
                var tag = $"disable-unchanged-{minutesAgo}m";
                var home1 = Path.Combine(root.FullName, tag, "t3-1");
                var home2 = Path.Combine(root.FullName, tag, "t3-2");
                var dbDir = Path.Combine(root.FullName, tag, "obs");
                await WriteSettingsAsync(home1);
                await WriteSettingsAsync(home2);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker(tag);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => clock), store);

                await WriteCacheAsync(home1, Base.AddMinutes(-minutesAgo), Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset));
                await WriteCacheAsync(home2, Base.AddMinutes(-4), Window("gemini-weekly", "Weekly", "weekly", 10080, 68, reset));
                await worker.PollAsync(default);

                var fence0 = tracker.Capture();
                var ov0 = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var book = new QuotaFigureBook(tracker, (provider, key, boot, ep) =>
                    provider == "google" ? store.Has(key, boot, ep) : false);
                book.Take(fence0, QuotaFigures.Read(ov0, clock, "google"), clock, clock);
                var key1 = ov0.Balances.Single(b => (b.UsedPercent ?? b.Last?.UsedPercent) == 27).ScopeKey!;
                Expect(book.Peek(clock)!.Length == 2 && store.Has(key1, fence0.BootId, fence0.ScopeEpoch),
                    $"[{tag}] Initial seeded pair unexpected.");

                // Disable home1 -> revokes holding.
                await File.WriteAllTextAsync(Path.Combine(home1, "userdata", "settings.json"),
                    """{"providerInstances":{"same-id":{"driver":"antigravity","enabled":false}}}""");
                await worker.PollAsync(default);

                // Re-enable home1 while keeping the cache file completely untouched (identical bytes).
                await WriteSettingsAsync(home1);
                await worker.PollAsync(default);

                Expect(CountVerifiedEvents(store, home1, "same-id") == 0,
                    $"[{tag}] Re-enabling with unchanged cache wrote a bogus 'verified' event.");
                Expect(!store.Has(key1, fence0.BootId, fence0.ScopeEpoch),
                    $"[{tag}] Re-enabling with unchanged cache revived store.Has.");

                var ovRe = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                Expect(ovRe.Lines.Any(l => l.Points.Any(p => p.UsedPercent == 27)),
                    $"[{tag}] Historical 27% line was dropped while awaiting a new post-revocation reading.");
                var figsRe = QuotaFigures.Build(ovRe, clock);
                Expect(figsRe.Length == 1 && figsRe[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{tag}] Unchanged cache revived old card: {string.Join(", ", figsRe.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
                var qlRe = QuickLookProjector.Build(ovRe, null, clock, TimeZoneInfo.Utc);
                Expect(qlRe.Rows.All(r => r.RemainingPercent != 73),
                    $"[{tag}] QuickLook leaked old 73% after unchanged re-enable.");
                book.Take(tracker.Capture(), QuotaFigures.Read(ovRe, clock, "google"), clock, clock);
                var bookRe = book.Peek(clock) ?? [];
                Expect(bookRe.Length == 1 && bookRe[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{tag}] QuotaFigureBook revived old card: {string.Join(", ", bookRe.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");

                // Process restart with the same untouched cache must STILL not write 'verified' or revive old card.
                var trackerR = new SnapshotRevisionTracker(tag + "-restart");
                var storeR = new AntigravityObservationStore(dbDir, trackerR);
                var workerR = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => clock), storeR);
                await workerR.PollAsync(default);
                Expect(CountVerifiedEvents(storeR, home1, "same-id") == 0,
                    $"[{tag}] Restart with unchanged cache wrote a bogus 'verified' event.");
                var ovRestart = await LocalDashboardHost.ReadAntigravityOverviewAsync(storeR, trackerR, clock, 1, default);
                var figsRestart = QuotaFigures.Build(ovRestart, clock);
                Expect(figsRestart.Length == 1 && figsRestart[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{tag}] Restart with unchanged cache revived old card: {string.Join(", ", figsRestart.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
            }

            // 2. Remove from settings.json -> re-add with identical untouched valid cache + restart -> NO 'verified', NO old card.
            {
                const string tag = "remove-readd-unchanged";
                var home1 = Path.Combine(root.FullName, tag, "t3-1");
                var home2 = Path.Combine(root.FullName, tag, "t3-2");
                var dbDir = Path.Combine(root.FullName, tag, "obs");
                await WriteSettingsAsync(home1);
                await WriteSettingsAsync(home2);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker(tag);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => clock), store);

                await WriteCacheAsync(home1, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset));
                await WriteCacheAsync(home2, Base.AddMinutes(-4), Window("gemini-weekly", "Weekly", "weekly", 10080, 68, reset));
                await worker.PollAsync(default);

                var fence0 = tracker.Capture();
                var ov0 = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var key1 = ov0.Balances.Single(b => b.UsedPercent == 27).ScopeKey!;
                var book = new QuotaFigureBook(tracker, (provider, key, boot, ep) =>
                    provider == "google" ? store.Has(key, boot, ep) : false);
                book.Take(fence0, QuotaFigures.Read(ov0, clock, "google"), clock, clock);

                await File.WriteAllTextAsync(Path.Combine(home1, "userdata", "settings.json"), """{"providerInstances":{}}""");
                await worker.PollAsync(default);

                // Re-add identical settings while keeping valid cache bytes intact.
                await WriteSettingsAsync(home1);
                await worker.PollAsync(default);

                Expect(CountVerifiedEvents(store, home1, "same-id") == 0,
                    $"[{tag}] Re-adding with untouched cache wrote 'verified'.");
                Expect(!store.Has(key1, fence0.BootId, fence0.ScopeEpoch),
                    $"[{tag}] Re-adding with untouched cache revived store.Has.");
                var ovRe = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                Expect(ovRe.Lines.Any(l => l.Points.Any(p => p.UsedPercent == 27)),
                    $"[{tag}] Historical 27% line disappeared after re-add.");
                var figsRe = QuotaFigures.Build(ovRe, clock);
                Expect(figsRe.Length == 1 && figsRe[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{tag}] Re-add with untouched cache revived old card: {string.Join(", ", figsRe.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
                book.Take(tracker.Capture(), QuotaFigures.Read(ovRe, clock, "google"), clock, clock);
                var bookRe = book.Peek(clock) ?? [];
                Expect(bookRe.Length == 1 && bookRe[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{tag}] Book revived old card after remove+re-add.");

                var trackerR = new SnapshotRevisionTracker(tag + "-restart");
                var storeR = new AntigravityObservationStore(dbDir, trackerR);
                var workerR = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => clock), storeR);
                await workerR.PollAsync(default);
                Expect(CountVerifiedEvents(storeR, home1, "same-id") == 0,
                    $"[{tag}] Restart after remove+re-add wrote 'verified'.");
                var ovR = await LocalDashboardHost.ReadAntigravityOverviewAsync(storeR, trackerR, clock, 1, default);
                var figsR = QuotaFigures.Build(ovR, clock);
                Expect(figsR.Length == 1 && figsR[0] is { Id: "google.gemini.7d", Left: 32, State: "current" },
                    $"[{tag}] Restart after remove+re-add revived old card: {string.Join(", ", figsR.Select(f => $"{f.Id}={f.Left}:{f.State}"))}");
            }

            // 3. Post-revocation new reading with the EXACT SAME checked_at as pre-revocation (39% vs 27%, both
            //    when pre-revocation was gemini-weekly and when pre-revocation was not-gemini) -> MUST NOT become
            //    a false conflict or drop into google.other; must render google.gemini.7d=61:current and 61:last.
            foreach (var priorWasGemini in new[] { true, false })
            {
                var tag = priorWasGemini ? "same-ts-prior-gemini" : "same-ts-prior-other";
                var home = Path.Combine(root.FullName, tag, "t3");
                var dbDir = Path.Combine(root.FullName, tag, "obs");
                await WriteSettingsAsync(home);
                var clock = Base;
                var tSame = Base.AddMinutes(-5);
                var tracker = new SnapshotRevisionTracker(tag);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

                var priorId = priorWasGemini ? "gemini-weekly" : "not-gemini";
                await WriteCacheAsync(home, tSame, Window(priorId, "Weekly", "weekly", 10080, 27, reset));
                await worker.PollAsync(default);

                // Remove -> revokes obs_id=1.
                await File.WriteAllTextAsync(Path.Combine(home, "userdata", "settings.json"), """{"providerInstances":{}}""");
                await worker.PollAsync(default);

                // Re-add with same checked_at=tSame but new reading 39% under gemini-weekly.
                await WriteSettingsAsync(home);
                await WriteCacheAsync(home, tSame, Window("gemini-weekly", "Weekly", "weekly", 10080, 39, reset));
                await worker.PollAsync(default);

                Expect(CountVerifiedEvents(store, home, "same-id") == 1,
                    $"[{tag}] Genuine post-revocation observation did not verify the new identity.");
                var ovNew = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var figsNew = QuotaFigures.Build(ovNew, clock);
                Expect(figsNew.Length == 1 && figsNew[0] is { Id: "google.gemini.7d", Left: 61, State: "current" },
                    $"[{tag}] Post-revocation same-timestamp reading was polluted into conflict/other: " +
                    string.Join(", ", figsNew.Select(f => $"{f.Id}={f.Left}:{f.State}")));
                var qlNew = QuickLookProjector.Build(ovNew, null, clock, TimeZoneInfo.Utc);
                Expect(qlNew.Rows.SingleOrDefault(r => r.Provider == "google" && r.Minutes == 10080) is { State: "current", RemainingPercent: 61 },
                    $"[{tag}] QuickLook failed for post-revocation same-timestamp reading.");

                // Transient probe_failed afterwards must keep 61:last (never conflict or 73:last).
                await WriteUnavailableCacheAsync(home, Base, "probeFailed");
                await worker.PollAsync(default);
                var ovFail = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var figsFail = QuotaFigures.Build(ovFail, clock);
                Expect(figsFail.Length == 1 && figsFail[0] is { Id: "google.gemini.7d", Left: 61, State: "last" },
                    $"[{tag}] probeFailed after post-revocation same-timestamp reading broke card: " +
                    string.Join(", ", figsFail.Select(f => $"{f.Id}={f.Left}:{f.State}")));
            }

            // 4. Post-revocation new reading has an EARLIER checked_at than the revoked old row (41% @ -6m vs 27% @ -5m)
            //    -> MUST show 59:current and (after probeFailed or >17m staleness) 59:last, NEVER 73:last via history fallback!
            {
                const string tag = "earlier-ts-after-revoke";
                var home = Path.Combine(root.FullName, tag, "t3");
                var dbDir = Path.Combine(root.FullName, tag, "obs");
                await WriteSettingsAsync(home);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker(tag);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home], () => clock), store);

                await WriteCacheAsync(home, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset));
                await worker.PollAsync(default);

                await File.WriteAllTextAsync(Path.Combine(home, "userdata", "settings.json"),
                    """{"providerInstances":{"same-id":{"driver":"antigravity","enabled":false}}}""");
                await worker.PollAsync(default);

                await WriteSettingsAsync(home);
                await WriteCacheAsync(home, Base.AddMinutes(-6), Window("gemini-weekly", "Weekly", "weekly", 10080, 41, reset));
                await worker.PollAsync(default);

                var ovCur = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var figsCur = QuotaFigures.Build(ovCur, clock);
                Expect(figsCur.Length == 1 && figsCur[0] is { Id: "google.gemini.7d", Left: 59, State: "current" },
                    $"[{tag}] Earlier post-revocation reading did not show 59:current: " +
                    string.Join(", ", figsCur.Select(f => $"{f.Id}={f.Left}:{f.State}")));

                // Stale check (+15m -> -6m reading is 21m old > 17m freshness) must yield 59:last, NOT 73:last.
                var staleAt = Base.AddMinutes(15);
                var ovStale = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, staleAt, 1, default);
                var figsStale = QuotaFigures.Build(ovStale, staleAt);
                Expect(figsStale.Length == 1 && figsStale[0] is { Id: "google.gemini.7d", Left: 59, State: "last" },
                    $"[{tag}] Stale check exposed pre-revocation 73% via history fallback: " +
                    string.Join(", ", figsStale.Select(f => $"{f.Id}={f.Left}:{f.State}")));

                // Transient probeFailed must also yield 59:last, NOT 73:last.
                await WriteUnavailableCacheAsync(home, clock, "probeFailed");
                await worker.PollAsync(default);
                var ovFail = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var figsFail = QuotaFigures.Build(ovFail, clock);
                Expect(figsFail.Length == 1 && figsFail[0] is { Id: "google.gemini.7d", Left: 59, State: "last" },
                    $"[{tag}] probeFailed exposed pre-revocation 73% via history fallback: " +
                    string.Join(", ", figsFail.Select(f => $"{f.Id}={f.Left}:{f.State}")));
            }

            // 5. Hot QuotaFigureBook NOT polled during disabled window + re-enable with EARLIER timestamp (41% @ -6m vs 27% @ -5m)
            //    -> store.Has must reject the pre-revocation epoch key (while keeping continuously held sibling),
            //    and neither hot QuotaFigureBook nor persisted quota-last.json may let older SeenAt revive 73%!
            {
                const string tag = "hot-book-unpolled-revoke";
                var home1 = Path.Combine(root.FullName, tag, "t3-1");
                var home2 = Path.Combine(root.FullName, tag, "t3-2");
                var dbDir = Path.Combine(root.FullName, tag, "obs");
                var quotaFile = Path.Combine(root.FullName, tag, QuotaFigureBook.FileName);
                await WriteSettingsAsync(home1);
                await WriteSettingsAsync(home2);
                var clock = Base;
                var tracker = new SnapshotRevisionTracker(tag);
                var store = new AntigravityObservationStore(dbDir, tracker);
                var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home1, home2], () => clock), store);

                await WriteCacheAsync(home1, Base.AddMinutes(-5), Window("gemini-weekly", "Weekly", "weekly", 10080, 27, reset));
                await WriteCacheAsync(home2, Base.AddMinutes(-4), Window("gemini-weekly", "Weekly", "weekly", 10080, 68, reset));
                await worker.PollAsync(default);

                var fence0 = tracker.Capture();
                var ov0 = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var key1 = ov0.Balances.Single(b => b.UsedPercent == 27).ScopeKey!;
                var key2 = ov0.Balances.Single(b => b.UsedPercent == 68).ScopeKey!;
                var book = new QuotaFigureBook(tracker, (provider, key, boot, ep) =>
                    provider == "google" ? store.Has(key, boot, ep) : false, quotaFile);
                book.Take(fence0, QuotaFigures.Read(ov0, clock, "google"), clock, clock);
                book.Keep(ending: true);
                Expect(book.Peek(clock)!.Length == 2, $"[{tag}] Initial book state unexpected.");

                // Disable home1 and then re-enable with an EARLIER-timestamp new reading WITHOUT touching book in between.
                await File.WriteAllTextAsync(Path.Combine(home1, "userdata", "settings.json"),
                    """{"providerInstances":{"same-id":{"driver":"antigravity","enabled":false}}}""");
                await worker.PollAsync(default);

                await WriteSettingsAsync(home1);
                await WriteCacheAsync(home1, Base.AddMinutes(-6), Window("gemini-weekly", "Weekly", "weekly", 10080, 41, reset));
                await worker.PollAsync(default);

                Expect(!store.Has(key1, fence0.BootId, fence0.ScopeEpoch),
                    $"[{tag}] store.Has still returned true for pre-revocation epoch key after revoke+reverify.");
                Expect(store.Has(key2, fence0.BootId, fence0.ScopeEpoch),
                    $"[{tag}] store.Has dropped continuously held sibling instance.");

                var ovAfter = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, tracker, clock, 1, default);
                var fenceAfter = tracker.Capture();
                book.Take(fenceAfter, QuotaFigures.Read(ovAfter, clock, "google"), clock, clock);
                var bookAfter = book.Peek(clock) ?? [];
                Expect(bookAfter.Length == 2
                    && bookAfter.Any(f => f is { Left: 59, State: "current" })
                    && bookAfter.Any(f => f is { Left: 32, State: "current" })
                    && bookAfter.All(f => f.Left != 73),
                    $"[{tag}] Hot QuotaFigureBook kept pre-revocation 73% via SeenAt precedence: " +
                    string.Join(", ", bookAfter.Select(f => $"{f.Id}={f.Left}:{f.State}")));

                // Persisted quota-last.json loaded into a fresh book on restart must also replace old 73% (distinct post-revocation Owner).
                var bookLoaded = new QuotaFigureBook(tracker, (provider, key, boot, ep) =>
                    provider == "google" ? store.Has(key, boot, ep) : false, quotaFile);
                bookLoaded.Take(fenceAfter, QuotaFigures.Read(ovAfter, clock, "google"), clock, clock);
                var loadedAfter = bookLoaded.Peek(clock) ?? [];
                Expect(loadedAfter.Length == 2
                    && loadedAfter.Any(f => f is { Left: 59, State: "current" })
                    && loadedAfter.Any(f => f is { Left: 32, State: "current" })
                    && loadedAfter.All(f => f.Left != 73),
                    $"[{tag}] Persisted quota-last.json revived pre-revocation 73% via SeenAt precedence: " +
                    string.Join(", ", loadedAfter.Select(f => $"{f.Id}={f.Left}:{f.State}")));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task WriteInPlacePreservingHandleIdentityAsync(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            fs.Position = 0;
            await fs.WriteAsync(bytes);
            fs.SetLength(bytes.Length);
        }
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
    }

    private static void SeedLegacyR45Database(string dbPath, string slot, string instanceId,
        params (long BindingId, string PoolName, string? GroupName, int? WindowSeconds, long CheckedAt, double Used, long? ResetAt)[] seeds)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ConnectionString);
        db.Open();
        using var tx = db.BeginTransaction();
        using (var ddl = db.CreateCommand())
        {
            ddl.Transaction = tx;
            ddl.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA recursive_triggers = ON;
                CREATE TABLE ag_pool_binding(
                  binding_id INTEGER PRIMARY KEY,
                  source_slot TEXT NOT NULL CHECK(length(source_slot)=64 AND source_slot NOT GLOB '*[^0-9a-f]*'),
                  instance_id TEXT NOT NULL CHECK(length(instance_id) BETWEEN 1 AND 128),
                  pool_name TEXT NOT NULL CHECK(length(trim(pool_name))>0),
                  group_name TEXT CHECK(group_name IS NULL OR length(trim(group_name))>0),
                  window_seconds INTEGER CHECK(window_seconds IN (18000,604800)),
                  status TEXT NOT NULL CHECK(status IN ('observed','missing')),
                  mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
                  CHECK((group_name IS NOT NULL)=(mapping_source='t3_cache_group_label'))
                );
                CREATE UNIQUE INDEX ag_binding_uq
                ON ag_pool_binding(source_slot,instance_id,pool_name,ifnull(group_name,''),ifnull(window_seconds,-1));
                CREATE TABLE ag_quota_observation(
                  observation_id INTEGER PRIMARY KEY,
                  binding_id INTEGER NOT NULL REFERENCES ag_pool_binding(binding_id),
                  checked_at INTEGER NOT NULL CHECK(checked_at>=0),
                  window_seconds INTEGER CHECK(window_seconds IN (18000,604800)),
                  status TEXT NOT NULL CHECK(status IN ('observed','missing')),
                  mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
                  used_percent REAL CHECK(used_percent BETWEEN 0 AND 100),
                  reset_at INTEGER CHECK(reset_at IS NULL OR reset_at>=0),
                  CHECK((status='observed')=(used_percent IS NOT NULL))
                );
                CREATE UNIQUE INDEX ag_observation_uq
                ON ag_quota_observation(binding_id,checked_at,status,ifnull(used_percent,-1),ifnull(reset_at,-1));
                CREATE TABLE ag_quota_transition(
                  left_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
                  right_id INTEGER NOT NULL REFERENCES ag_quota_observation(observation_id),
                  window_seconds INTEGER CHECK(window_seconds IN (18000,604800)),
                  status TEXT NOT NULL CHECK(status IN ('observed','missing')),
                  mapping_source TEXT NOT NULL CHECK(mapping_source IN ('t3_cache_group_label','t3_cache_label')),
                  kind TEXT NOT NULL CHECK(kind IN ('rise','flat','fall_unverified','reset_changed','gap')),
                  PRIMARY KEY(left_id,right_id),
                  CHECK(left_id<>right_id)
                );
                CREATE TRIGGER ag_pool_binding_bu BEFORE UPDATE ON ag_pool_binding
                BEGIN SELECT RAISE(ABORT,'ag_pool_binding_bu append-only'); END;
                CREATE TRIGGER ag_pool_binding_bd BEFORE DELETE ON ag_pool_binding
                BEGIN SELECT RAISE(ABORT,'ag_pool_binding_bd append-only'); END;
                CREATE TRIGGER ag_quota_observation_bu BEFORE UPDATE ON ag_quota_observation
                BEGIN SELECT RAISE(ABORT,'ag_quota_observation_bu append-only'); END;
                CREATE TRIGGER ag_quota_observation_bd BEFORE DELETE ON ag_quota_observation
                BEGIN SELECT RAISE(ABORT,'ag_quota_observation_bd append-only'); END;
                CREATE TRIGGER ag_quota_transition_bu BEFORE UPDATE ON ag_quota_transition
                BEGIN SELECT RAISE(ABORT,'ag_quota_transition_bu append-only'); END;
                CREATE TRIGGER ag_quota_transition_bd BEFORE DELETE ON ag_quota_transition
                BEGIN SELECT RAISE(ABORT,'ag_quota_transition_bd append-only'); END;
                """;
            ddl.ExecuteNonQuery();
        }

        long obsId = 1;
        foreach (var seed in seeds)
        {
            var mapping = seed.GroupName is null ? "t3_cache_label" : "t3_cache_group_label";
            using (var insB = db.CreateCommand())
            {
                insB.Transaction = tx;
                insB.CommandText = """
                    INSERT INTO ag_pool_binding(binding_id,source_slot,instance_id,pool_name,group_name,window_seconds,status,mapping_source)
                    VALUES($id,$slot,$inst,$pool,$grp,$sec,'observed',$map);
                    """;
                insB.Parameters.AddWithValue("$id", seed.BindingId);
                insB.Parameters.AddWithValue("$slot", slot);
                insB.Parameters.AddWithValue("$inst", instanceId);
                insB.Parameters.AddWithValue("$pool", seed.PoolName);
                insB.Parameters.AddWithValue("$grp", (object?)seed.GroupName ?? DBNull.Value);
                insB.Parameters.AddWithValue("$sec", (object?)seed.WindowSeconds ?? DBNull.Value);
                insB.Parameters.AddWithValue("$map", mapping);
                insB.ExecuteNonQuery();
            }
            using (var insO = db.CreateCommand())
            {
                insO.Transaction = tx;
                insO.CommandText = """
                    INSERT INTO ag_quota_observation(observation_id,binding_id,checked_at,window_seconds,status,mapping_source,used_percent,reset_at)
                    VALUES($oid,$bid,$at,$sec,'observed',$map,$used,$reset);
                    """;
                insO.Parameters.AddWithValue("$oid", obsId++);
                insO.Parameters.AddWithValue("$bid", seed.BindingId);
                insO.Parameters.AddWithValue("$at", seed.CheckedAt);
                insO.Parameters.AddWithValue("$sec", (object?)seed.WindowSeconds ?? DBNull.Value);
                insO.Parameters.AddWithValue("$map", mapping);
                insO.Parameters.AddWithValue("$used", seed.Used);
                insO.Parameters.AddWithValue("$reset", (object?)seed.ResetAt ?? DBNull.Value);
                insO.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private static Task WriteSettingsAsync(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "userdata"));
        Directory.CreateDirectory(Path.Combine(root, "caches"));
        return File.WriteAllTextAsync(Path.Combine(root, "userdata", "settings.json"),
            """{"providerInstances":{"same-id":{"driver":"antigravity","enabled":true}}}""");
    }

    private static string CachePath(string root) => Path.Combine(root, "caches", "same-id.json");

    private static Task WriteCacheAsync(string root, DateTimeOffset checkedAt, params object[] windows) =>
        File.WriteAllTextAsync(CachePath(root), JsonSerializer.Serialize(new
        {
            driver = "antigravity",
            instanceId = "same-id",
            usageLimits = new { checkedAt, windows }
        }));

    private static Task WriteUnavailableCacheAsync(string root, DateTimeOffset checkedAt, string reason) =>
        File.WriteAllTextAsync(CachePath(root), JsonSerializer.Serialize(new
        {
            driver = "antigravity",
            instanceId = "same-id",
            usageLimits = new { checkedAt, unavailable = new { reason } }
        }));

    private static object Window(string id, string label, string? kind, int? duration, double? used, DateTimeOffset? reset) =>
        new { id, label, kind, windowDurationMins = duration, usedPercent = used, resetsAt = reset };

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
