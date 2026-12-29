using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using ZstdSharp;

public static class R46P6MemoryAndProcessSpecs
{
    public static async Task TelemetryIngestorColdEvictionAndResurrectionEquivalenceAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-r46-p6-ingestor",
            Guid.NewGuid().ToString("N"));
        var evictingSessions = Path.Combine(root, "evicting-sessions");
        var controlSessions = Path.Combine(root, "control-sessions");
        var collectorEvictingSessions = Path.Combine(root, "collector-evicting-sessions");
        var collectorControlSessions = Path.Combine(root, "collector-control-sessions");
        Directory.CreateDirectory(evictingSessions);
        Directory.CreateDirectory(controlSessions);
        Directory.CreateDirectory(collectorEvictingSessions);
        Directory.CreateDirectory(collectorControlSessions);

        try
        {
            await VerifyDirectIngestorEvictionAndResurrectionAsync(
                root,
                evictingSessions,
                controlSessions);
            await VerifySamePathGateLifecycleNoLeakOrDoubleDisposeAsync(root);
            await VerifyCollectorEvictionAndAppendEquivalenceAsync(
                root,
                collectorEvictingSessions,
                collectorControlSessions);
            await VerifyIdleTimeAndCapacityEvictionContractsAsync(root);
            await VerifyCrossBatchPinPreventsMidBatchEvictionAsync(root);
            await VerifyUnfinishedForkNotEvictedAndNeverPromotedAsync(root);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task VerifyDirectIngestorEvictionAndResurrectionAsync(
        string root,
        string evictingSessions,
        string controlSessions)
    {
        var evictingDb = Path.Combine(root, "evicting.db");
        var controlDb = Path.Combine(root, "control.db");
        var evictingRepo = new TelemetryRepository(evictingDb);
        var controlRepo = new TelemetryRepository(controlDb);
        await evictingRepo.InitializeAsync();
        await controlRepo.InitializeAsync();

        var parser = new CodexEventParser();
        var evictingIngestor = new TelemetryIngestor(parser, evictingRepo);
        var controlIngestor = new TelemetryIngestor(parser, controlRepo);

        var coldBaseTime = DateTimeOffset.UtcNow.AddHours(-4);
        const int totalColdJsonlFiles = 300;
        const int totalArchivedZstFiles = 20;
        const int targetCount = 6;

        var targetSessionIds = new string[targetCount];
        var evictingTargetPaths = new string[targetCount];
        var controlTargetPaths = new string[targetCount];
        var archivedSessionIds = new string[totalArchivedZstFiles];
        var archivedPaths = new string[totalArchivedZstFiles];

        // Seed 300 synthetic cold .jsonl rollout files + 20 synthetic .jsonl.zst archived paths.
        for (var i = 0; i < totalColdJsonlFiles; i++)
        {
            var sessionId = $"66000000-0000-0000-0000-{i + 1:D12}";
            var fileName = $"rollout-2026-12-20T00-00-00-{sessionId}.jsonl";
            var path = Path.Combine(evictingSessions, fileName);
            var t0 = coldBaseTime.AddSeconds(i * 10);
            var metaLine = MetaLine(sessionId, t0, $"/synth/workspace/project-{i % 5}");
            var turnLine = TurnContextLine(t0.AddSeconds(1), $"gpt-5-synth-{i % 3}");
            var tok0 = TokenLine(t0.AddSeconds(2), total: 1_000 + i * 10, last: 1_000 + i * 10);
            var tok1 = TokenLine(t0.AddSeconds(3), total: 1_250 + i * 10, last: 250);

            var content = metaLine + "\n" + turnLine + "\n" + tok0 + "\n" + tok1 + "\n";
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, t0.AddSeconds(3).UtcDateTime);

            await IngestInitialLinesAsync(evictingIngestor, path, metaLine, turnLine, tok0, tok1);

            if (i < targetCount)
            {
                targetSessionIds[i] = sessionId;
                evictingTargetPaths[i] = path;
                var controlPath = Path.Combine(controlSessions, fileName);
                controlTargetPaths[i] = controlPath;
                await File.WriteAllTextAsync(controlPath, content, new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(controlPath, t0.AddSeconds(3).UtcDateTime);
                await IngestInitialLinesAsync(controlIngestor, controlPath, metaLine, turnLine, tok0, tok1);

                // First half uses explicit durable checkpoints; second half tests checkpoint-free
                // ordinal-bounded prefix reconstruction.
                if (i < targetCount / 2)
                {
                    var info = new FileInfo(path);
                    var checkpoint = new CollectorCheckpoint(
                        path,
                        info.Length,
                        info.Length,
                        info.LastWriteTimeUtc,
                        null,
                        t0.AddSeconds(4))
                    {
                        NextTokenOrdinal = 2,
                        TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
                    };
                    await evictingRepo.UpsertCheckpointAsync(checkpoint);
                }
            }
        }

        for (var z = 0; z < totalArchivedZstFiles; z++)
        {
            var sessionId = $"66000000-0000-0000-0001-{z + 1:D12}";
            var zstPath = Path.Combine(evictingSessions, $"rollout-2026-12-19T00-00-00-{sessionId}.jsonl.zst");
            archivedSessionIds[z] = sessionId;
            archivedPaths[z] = zstPath;
            var t0 = coldBaseTime.AddHours(-2).AddSeconds(z * 5);
            var metaLine = MetaLine(sessionId, t0, "/synth/workspace/archived");
            var tok0 = TokenLine(t0.AddSeconds(1), total: 500, last: 500);
            await evictingIngestor.IngestCodexLineAsync(zstPath, metaLine, false, false, "full_history", tokenOrdinal: 0);
            await evictingIngestor.IngestCodexLineAsync(zstPath, tok0, false, false, "full_history", tokenOrdinal: 0);
        }

        var statesDict = GetStatesDictionary(evictingIngestor);
        var residentAfterColdLoad = statesDict.Count;
        var totalColdIngested = totalColdJsonlFiles + totalArchivedZstFiles;
        Console.WriteLine(
            $"  [R46-P6 Test1] direct ingest: total_cold={totalColdIngested} resident_states={residentAfterColdLoad}");

        Expect(
            residentAfterColdLoad <= 128,
            $"Cold rollout states exceeded the 128 resident cap: resident={residentAfterColdLoad} of {totalColdIngested}.");
        for (var i = 0; i < targetCount; i++)
        {
            Expect(
                !statesDict.Contains(evictingTargetPaths[i]),
                $"Earliest cold target file #{i} was still resident in _states after loading {totalColdIngested} cold files.");
        }

        // Archived .jsonl.zst path #0 was evicted as priority-0 capacity candidate; appending a new
        // token line must preserve its original canonical UUID (NOT file-...) and record exact delta +150.
        Expect(
            !statesDict.Contains(archivedPaths[0]),
            "Expected earliest archived .jsonl.zst path to be evicted after loading 20 archived files over capacity.");
        var zstFollowUp = TokenLine(DateTimeOffset.UtcNow.AddSeconds(-5), total: 650, last: 150);
        var zstRes = await evictingIngestor.IngestCodexLineAsync(
            archivedPaths[0],
            zstFollowUp,
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "full_history",
            tokenOrdinal: 1);
        Expect(
            zstRes.Error is null
            && zstRes.Persisted
            && string.Equals(zstRes.SessionId, archivedSessionIds[0], StringComparison.OrdinalIgnoreCase),
            $"Evicted .jsonl.zst follow-up lost canonical UUID or failed to persist: {zstRes}.");
        var zstRows = await ReadTokenSampleRowsAsync(evictingDb, archivedSessionIds[0]);
        Expect(
            zstRows.Count == 2 && zstRows[1].Contains("|650|150|0|150|0|", StringComparison.Ordinal),
            $"Evicted .jsonl.zst follow-up did not preserve exact delta=+150 under original UUID: {string.Join(" ; ", zstRows)}");

        // Append two new response lines to each of the 6 evicted target files and ingest concurrently.
        var appendNow = DateTimeOffset.UtcNow;
        var appendTasks = new List<Task>();
        for (var i = 0; i < targetCount; i++)
        {
            var idx = i;
            var totalBefore = 1_250 + idx * 10;
            var append1 = TokenLine(appendNow.AddSeconds(idx * 2), total: totalBefore + 350, last: 350);
            var append2 = TokenLine(appendNow.AddSeconds(idx * 2 + 1), total: totalBefore + 800, last: 450);

            await File.AppendAllTextAsync(
                evictingTargetPaths[idx],
                append1 + "\n" + append2 + "\n",
                new UTF8Encoding(false));
            await File.AppendAllTextAsync(
                controlTargetPaths[idx],
                append1 + "\n" + append2 + "\n",
                new UTF8Encoding(false));

            appendTasks.Add(Task.Run(async () =>
            {
                var r1 = await evictingIngestor.IngestCodexLineAsync(
                    evictingTargetPaths[idx],
                    append1,
                    includeContent: false,
                    treatTokenAsBaseline: false,
                    coverage: "live_exact",
                    tokenOrdinal: 2);
                var r2 = await evictingIngestor.IngestCodexLineAsync(
                    evictingTargetPaths[idx],
                    append2,
                    includeContent: false,
                    treatTokenAsBaseline: false,
                    coverage: "live_exact",
                    tokenOrdinal: 3);
                var dup = await evictingIngestor.IngestCodexLineAsync(
                    evictingTargetPaths[idx],
                    append2,
                    includeContent: false,
                    treatTokenAsBaseline: false,
                    coverage: "live_exact",
                    tokenOrdinal: 3);
                Expect(
                    r1.Error is null && r1.Persisted
                    && r2.Error is null && r2.Persisted
                    && dup.Error is null && !dup.Persisted,
                    $"Unexpected resurrect/duplicate outcome for target #{idx}: r1={r1}, r2={r2}, dup={dup}.");
            }));

            var c1 = await controlIngestor.IngestCodexLineAsync(
                controlTargetPaths[idx],
                append1,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                tokenOrdinal: 2);
            var c2 = await controlIngestor.IngestCodexLineAsync(
                controlTargetPaths[idx],
                append2,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                tokenOrdinal: 3);
            Expect(
                c1.Error is null && c1.Persisted && c2.Error is null && c2.Persisted,
                $"Control group failed on target #{idx}.");
        }

        // Concurrently stress GetSessionSnapshot / HasTokenAnchor / ResetSourceState / Ingest.
        for (var s = 10; s < 40; s++)
        {
            var sid = $"66000000-0000-0000-0000-{s + 1:D12}";
            var spath = Path.Combine(evictingSessions, $"rollout-2026-12-20T00-00-00-{sid}.jsonl");
            var extra = TokenLine(appendNow.AddSeconds(100 + s), total: 1_250 + s * 10 + 75, last: 75);
            appendTasks.Add(Task.Run(async () =>
            {
                _ = evictingIngestor.GetSessionSnapshot(spath);
                _ = evictingIngestor.HasTokenAnchor(spath);
                await evictingIngestor.IngestCodexLineAsync(
                    spath,
                    extra,
                    includeContent: false,
                    treatTokenAsBaseline: false,
                    coverage: "live_exact",
                    tokenOrdinal: 2);
                _ = evictingIngestor.GetSessionSnapshot(spath);
                evictingIngestor.ResetSourceState(spath);
            }));
        }

        await Task.WhenAll(appendTasks);

        // Mandatory metric assertions (never silently skipped).
        var evictedCount = GetRequiredInt64Property(evictingIngestor, "EvictedStateCount");
        var disposedCount = GetRequiredInt64Property(evictingIngestor, "DisposedGateCount");
        var resurrectedCount = GetRequiredInt64Property(evictingIngestor, "ResurrectedStateCount");
        Console.WriteLine(
            $"  [R46-P6 Test1] direct ingest post-resurrect: evicted={evictedCount} disposed_gates={disposedCount} resurrected={resurrectedCount} resident={statesDict.Count}");
        Expect(
            evictedCount >= totalColdIngested - 128
            && disposedCount >= evictedCount
            && resurrectedCount >= targetCount + 1,
            $"Unexpected eviction/disposal/resurrection metrics: evicted={evictedCount}, disposed={disposedCount}, resurrected={resurrectedCount}.");

        for (var i = 0; i < targetCount; i++)
        {
            var sid = targetSessionIds[i];
            var evictingRows = await ReadTokenSampleRowsAsync(evictingDb, sid);
            var controlRows = await ReadTokenSampleRowsAsync(controlDb, sid);
            Expect(
                evictingRows.Count == 4 && controlRows.Count == 4,
                $"Session {sid}: expected 4 token_samples rows, got evicted={evictingRows.Count}, control={controlRows.Count}.");
            for (var r = 0; r < controlRows.Count; r++)
            {
                Expect(
                    evictingRows[r] == controlRows[r],
                    $"Session {sid} row {r} mismatch:\n  evicted={evictingRows[r]}\n  control={controlRows[r]}");
            }

            var evictingSession = await ReadSessionSummaryAsync(evictingDb, sid);
            var controlSession = await ReadSessionSummaryAsync(controlDb, sid);
            Expect(
                evictingSession == controlSession,
                $"Session {sid} summary mismatch:\n  evicted={evictingSession}\n  control={controlSession}");
        }
    }

    private static async Task VerifySamePathGateLifecycleNoLeakOrDoubleDisposeAsync(string root)
    {
        var dir = Path.Combine(root, "gate-lifecycle");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "gate.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            maxResidentStates: 128);

        var sid = "66000000-0000-0000-0009-000000000001";
        var path = Path.Combine(dir, $"rollout-2026-12-21T06-00-00-{sid}.jsonl");
        var t0 = clock.GetUtcNow();
        var meta = MetaLine(sid, t0, "/synth/gate");
        var tok0 = TokenLine(t0.AddSeconds(1), total: 100, last: 100);
        await File.WriteAllTextAsync(path, meta + "\n" + tok0 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(path, meta, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(path, tok0, false, false, "live_exact", tokenOrdinal: 0);

        // Evict once so the next ingest enters BeforeReconstructAsync while holding the new entry's gate.
        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(ingestor) == 1, "Expected initial gate lifecycle state to evict.");

        var disposedBefore = GetRequiredInt64Property(ingestor, "DisposedGateCount");
        var holderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetBeforeReconstructHook(ingestor, async (source, _) =>
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(source, path))
            {
                holderEntered.TrySetResult();
                await releaseHolder.Task;
            }
        });

        var tok1 = TokenLine(clock.GetUtcNow().AddSeconds(1), total: 150, last: 50);
        var tok2 = TokenLine(clock.GetUtcNow().AddSeconds(2), total: 200, last: 50);
        await File.AppendAllTextAsync(path, tok1 + "\n" + tok2 + "\n", new UTF8Encoding(false));

        var holderTask = Task.Run(() => ingestor.IngestCodexLineAsync(
            path,
            tok1,
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact",
            tokenOrdinal: 1));
        await holderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var statesDict = GetStatesDictionary(ingestor);
        Expect(statesDict.Contains(path), "Expected active holder entry to be in _states.");
        var activeEntry = statesDict[path]!;
        var activeState = activeEntry.GetType().GetProperty("State", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(activeEntry)!;
        var heldGate = (SemaphoreSlim)activeState.GetType().GetProperty("Gate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(activeState)!;

        // Spawn a waiter on the SAME path and cancel it while holder still holds the gate.
        using var waiterCts = new CancellationTokenSource();
        var waiterTask = Task.Run(() => ingestor.IngestCodexLineAsync(
            path,
            tok2,
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact",
            cancellationToken: waiterCts.Token,
            tokenOrdinal: 2));
        await Task.Delay(50);
        waiterCts.Cancel();
        var waiterCanceled = false;
        try
        {
            await waiterTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
            waiterCanceled = true;
        }
        Expect(waiterCanceled, "Expected concurrent waiter on same path to observe cancellation.");

        // Sweep AND ResetSourceState while holder STILL holds the gate: must NOT dispose heldGate yet!
        clock.Advance(TimeSpan.FromMinutes(31));
        _ = InvokeEvictColdStates(ingestor);
        ingestor.ResetSourceState(path);
        Expect(
            GetRequiredInt64Property(ingestor, "DisposedGateCount") == disposedBefore,
            "Held gate was prematurely disposed before holder released it.");

        releaseHolder.TrySetResult();
        var holderResult = await holderTask.WaitAsync(TimeSpan.FromSeconds(5));
        SetBeforeReconstructHook(ingestor, null);
        Expect(holderResult.Error is null, $"Holder failed after concurrent reset/cancel/sweep: {holderResult}.");

        // Now heldGate must be disposed EXACTLY once.
        Expect(
            GetRequiredInt64Property(ingestor, "DisposedGateCount") == disposedBefore + 1,
            $"Expected DisposedGateCount to increment by exactly 1, got delta={GetRequiredInt64Property(ingestor, "DisposedGateCount") - disposedBefore}.");
        var gateDisposed = false;
        try
        {
            heldGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            gateDisposed = true;
        }
        Expect(gateDisposed, "Retired gate was not actually disposed after last ref released.");
    }

    private static async Task VerifyCollectorEvictionAndAppendEquivalenceAsync(
        string root,
        string evictingSessions,
        string controlSessions)
    {
        var evictingDb = Path.Combine(root, "collector-evicting.db");
        var controlDb = Path.Combine(root, "collector-control.db");
        var evictingRepo = new TelemetryRepository(evictingDb);
        var controlRepo = new TelemetryRepository(controlDb);
        await evictingRepo.InitializeAsync();
        await controlRepo.InitializeAsync();

        var evictingIngestor = new TelemetryIngestor(new CodexEventParser(), evictingRepo);
        var controlIngestor = new TelemetryIngestor(new CodexEventParser(), controlRepo);

        var coldBase = DateTimeOffset.UtcNow.AddHours(-5);
        const int totalFiles = 180;
        const int targetStart = totalFiles - 20;
        const int targetCount = 3;
        var targetIds = new string[targetCount];
        var evictingPaths = new string[targetCount];
        var controlPaths = new string[targetCount];

        for (var i = 0; i < totalFiles; i++)
        {
            var sid = $"66000000-0000-0000-0002-{i + 1:D12}";
            var name = $"rollout-2026-12-21T00-00-00-{sid}.jsonl";
            var t0 = coldBase.AddSeconds(i * 15);
            var body = MetaLine(sid, t0, $"/synth/collector/proj-{i % 4}") + "\n"
                + TurnContextLine(t0.AddSeconds(1), "gpt-5-synth") + "\n"
                + TokenLine(t0.AddSeconds(2), total: 2_000 + i * 5, last: 2_000 + i * 5) + "\n";

            var path = Path.Combine(evictingSessions, name);
            await File.WriteAllTextAsync(path, body, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, t0.AddSeconds(2).UtcDateTime);

            if (i >= targetStart && i < targetStart + targetCount)
            {
                var slot = i - targetStart;
                targetIds[slot] = sid;
                evictingPaths[slot] = path;
                var cpath = Path.Combine(controlSessions, name);
                controlPaths[slot] = cpath;
                await File.WriteAllTextAsync(cpath, body, new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(cpath, t0.AddSeconds(2).UtcDateTime);
            }
        }

        await using var evictingCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = evictingSessions,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            evictingIngestor,
            evictingRepo);
        await using var controlCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = controlSessions,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            controlIngestor,
            controlRepo);

        await evictingCollector.StartAsync();
        await evictingCollector.ColdIndexCompletion;
        await controlCollector.StartAsync();
        await controlCollector.ColdIndexCompletion;

        var statesDict = GetStatesDictionary(evictingIngestor);
        Console.WriteLine(
            $"  [R46-P6 Test1] collector cold index: files={totalFiles} resident_states={statesDict.Count}");
        Expect(
            statesDict.Count <= 128,
            $"Collector cold index exceeded the 128 resident cap: {statesDict.Count} of {totalFiles}.");
        for (var i = 0; i < targetCount; i++)
        {
            Expect(
                !statesDict.Contains(evictingPaths[i]),
                $"Collector target cold file #{i} was not evicted before append.");
        }

        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < targetCount; i++)
        {
            var prev = 2_000 + (targetStart + i) * 5;
            var appended = TokenLine(now.AddSeconds(i), total: prev + 420, last: 420) + "\n";
            await File.AppendAllTextAsync(evictingPaths[i], appended, new UTF8Encoding(false));
            await File.AppendAllTextAsync(controlPaths[i], appended, new UTF8Encoding(false));
        }

        await evictingCollector.ReconcileAsync();
        await controlCollector.ReconcileAsync();

        await evictingCollector.StopAsync();
        await controlCollector.StopAsync();

        for (var i = 0; i < targetCount; i++)
        {
            var sid = targetIds[i];
            var evictingRows = await ReadTokenSampleRowsAsync(evictingDb, sid);
            var controlRows = await ReadTokenSampleRowsAsync(controlDb, sid);
            Expect(
                evictingRows.Count == 2 && controlRows.Count == 2,
                $"Collector session {sid}: expected 2 token_samples rows, got evicted={evictingRows.Count}, control={controlRows.Count}.");
            for (var r = 0; r < controlRows.Count; r++)
            {
                Expect(
                    evictingRows[r] == controlRows[r],
                    $"Collector session {sid} row {r} mismatch:\n  evicted={evictingRows[r]}\n  control={controlRows[r]}");
            }

            var evictingSession = await ReadSessionSummaryAsync(evictingDb, sid);
            var controlSession = await ReadSessionSummaryAsync(controlDb, sid);
            Expect(
                evictingSession == controlSession,
                $"Collector session {sid} summary mismatch:\n  evicted={evictingSession}\n  control={controlSession}");

            var evictingCp = await evictingRepo.GetCheckpointAsync(evictingPaths[i]);
            var controlCp = await controlRepo.GetCheckpointAsync(controlPaths[i]);
            Expect(
                evictingCp is not null && controlCp is not null
                && evictingCp.ByteOffset == controlCp.ByteOffset
                && evictingCp.PendingReason == controlCp.PendingReason
                && evictingCp.NextTokenOrdinal == controlCp.NextTokenOrdinal
                && evictingCp.TokenOrdinalContract == controlCp.TokenOrdinalContract,
                $"Collector checkpoint mismatch for {sid}: evicted={evictingCp}, control={controlCp}.");
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private long _utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    private static async Task VerifyIdleTimeAndCapacityEvictionContractsAsync(string root)
    {
        var idleRoot = Path.Combine(root, "idle-sessions");
        Directory.CreateDirectory(idleRoot);
        var dbPath = Path.Combine(root, "idle.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            maxResidentStates: 4);

        var sidA = "66000000-0000-0000-0003-000000000001";
        var sidB = "66000000-0000-0000-0003-000000000002";
        var pathA = Path.Combine(idleRoot, $"rollout-2026-12-20T10-00-00-{sidA}.jsonl");
        var pathB = Path.Combine(idleRoot, $"rollout-2026-12-20T10-00-00-{sidB}.jsonl");

        var t0 = clock.GetUtcNow();
        var metaA = MetaLine(sidA, t0, "/synth/idle/a");
        var tokA0 = TokenLine(t0.AddSeconds(1), total: 400, last: 400);
        await File.WriteAllTextAsync(pathA, metaA + "\n" + tokA0 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathA, metaA, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathA, tokA0, false, false, "live_exact", tokenOrdinal: 0);

        // Advance past the 30-minute idle threshold and ingest an unrelated file B to trigger sweep.
        clock.Advance(TimeSpan.FromMinutes(31));
        var t1 = clock.GetUtcNow();
        var metaB = MetaLine(sidB, t1, "/synth/idle/b");
        var tokB0 = TokenLine(t1.AddSeconds(1), total: 200, last: 200);
        await File.WriteAllTextAsync(pathB, metaB + "\n" + tokB0 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathB, metaB, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathB, tokB0, false, false, "live_exact", tokenOrdinal: 0);

        var statesDict = GetStatesDictionary(ingestor);
        Expect(!statesDict.Contains(pathA) && statesDict.Contains(pathB),
            $"Idle file A should have been evicted after 31m while active file B stayed resident (resident={statesDict.Count}).");

        // Append a new response to idle-evicted file A and verify exact delta = +175 (not baseline).
        var tokA1 = TokenLine(t1.AddSeconds(5), total: 575, last: 175);
        await File.AppendAllTextAsync(pathA, tokA1 + "\n", new UTF8Encoding(false));
        var res = await ingestor.IngestCodexLineAsync(pathA, tokA1, false, false, "live_exact", tokenOrdinal: 1);
        Expect(res.Error is null && res.Persisted, "Resurrected idle file A failed to persist new delta.");

        var rowsA = await ReadTokenSampleRowsAsync(dbPath, sidA);
        Expect(
            rowsA.Count == 2
            && rowsA[1].Contains("|575|175|0|175|0|", StringComparison.Ordinal),
            $"Resurrected idle file A did not record exact delta=175 (is_baseline=0): rows={string.Join(" ; ", rowsA)}");

        // Capacity eviction must stop IMMEDIATELY at maxResidentStates (4) and NOT wipe freshly
        // accessed priority-0 (.jsonl.zst) entries once resident count reaches 4.
        // Currently resident: pathA, pathB (2). Add 3 fresh .jsonl.zst entries (within 5s idle window)
        // so count hits 5 -> only 1 entry should be evicted, leaving 4 resident (including 2 fresh .zst!).
        for (var z = 0; z < 3; z++)
        {
            var zSid = $"66000000-0000-0000-0003-10000000000{z}";
            var zPath = Path.Combine(idleRoot, $"rollout-2026-12-20T10-31-00-{zSid}.jsonl.zst");
            await ingestor.IngestCodexLineAsync(zPath, MetaLine(zSid, t1.AddSeconds(10 + z), "/synth/zst"), false, false, "full_history");
            await ingestor.IngestCodexLineAsync(zPath, TokenLine(t1.AddSeconds(11 + z), 100, 100), false, false, "full_history", tokenOrdinal: 0);
        }

        Expect(
            statesDict.Count == 4,
            $"Capacity eviction over-evicted freshly accessed priority-0 entries instead of stopping at cap 4 (resident={statesDict.Count}).");
    }

    private static async Task VerifyCrossBatchPinPreventsMidBatchEvictionAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "pin-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "pin.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            maxResidentStates: 2);

        var t0 = clock.GetUtcNow();
        var sidA = "66000000-0000-0000-0006-000000000001";
        var pathA = Path.Combine(sessionsDir, $"rollout-2026-12-21T12-00-00-{sidA}.jsonl");
        await File.WriteAllTextAsync(
            pathA,
            MetaLine(sidA, t0, "/synth/pin/a") + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n",
            new UTF8Encoding(false));

        // Add 3 sibling files so total > maxResidentStates (2).
        for (var i = 2; i <= 4; i++)
        {
            var sidOther = $"66000000-0000-0000-0006-00000000000{i}";
            var pathOther = Path.Combine(sessionsDir, $"rollout-2026-12-21T12-00-0{i}-{sidOther}.jsonl");
            await File.WriteAllTextAsync(
                pathOther,
                MetaLine(sidOther, t0.AddSeconds(i), $"/synth/pin/other-{i}") + "\n"
                + TokenLine(t0.AddSeconds(i + 1), total: 50 * i, last: 50 * i) + "\n",
                new UTF8Encoding(false));
        }

        var sweepInsideBatch = false;
        var residentDuringBatch = false;
        var snapshotDuringBatchNonNull = false;

        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true,
                AfterReadBeforeContinuityProofAsync = (sourcePath, _, _, _) =>
                {
                    if (sweepInsideBatch && StringComparer.OrdinalIgnoreCase.Equals(sourcePath, pathA))
                    {
                        // Simulate 31m idle + forced sweep AFTER lines ingested, BEFORE GetSessionSnapshot & publish.
                        clock.Advance(TimeSpan.FromMinutes(31));
                        _ = InvokeEvictColdStates(ingestor);
                        residentDuringBatch = GetStatesDictionary(ingestor).Contains(pathA);
                        snapshotDuringBatchNonNull = ingestor.GetSessionSnapshot(pathA) is not null;
                    }

                    return Task.CompletedTask;
                }
            },
            ingestor,
            repo);

        await collector.StartAsync();
        await collector.ColdIndexCompletion;

        // Append two new events (120, 140) to A and trigger eviction sweep mid-batch before snapshot/commit.
        sweepInsideBatch = true;
        await File.AppendAllTextAsync(
            pathA,
            TokenLine(t0.AddMinutes(1), total: 120, last: 20) + "\n"
            + TokenLine(t0.AddMinutes(2), total: 140, last: 20) + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();
        sweepInsideBatch = false;

        Expect(
            residentDuringBatch && snapshotDuringBatchNonNull,
            $"Cross-batch pin failed to protect pathA before GetSessionSnapshot/commit (resident={residentDuringBatch}, snapshotNonNull={snapshotDuringBatchNonNull}).");

        var rowsA = await ReadTokenSampleRowsAsync(dbPath, sidA);
        Expect(
            rowsA.Count == 3
            && rowsA[1].Contains("|120|20|0|20|0|", StringComparison.Ordinal)
            && rowsA[2].Contains("|140|20|0|20|0|", StringComparison.Ordinal),
            $"Cross-batch pinned append produced wrong deltas: {string.Join(" ; ", rowsA)}");
        var sessionA = await ReadSessionSummaryAsync(dbPath, sidA);
        Expect(
            sessionA.Contains("|140|20|", StringComparison.Ordinal),
            $"Session snapshot for pinned batch did not persist final total 140: {sessionA}");

        // After the batch finishes and unpins, advancing 31m allows normal idle eviction of pathA.
        clock.Advance(TimeSpan.FromMinutes(31));
        _ = InvokeEvictColdStates(ingestor);
        Expect(
            !GetStatesDictionary(ingestor).Contains(pathA),
            "pathA remained stuck pinned after its batch finished.");
    }

    private static async Task VerifyUnfinishedForkNotEvictedAndNeverPromotedAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "fork-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "fork.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            maxResidentStates: 4);

        var t0 = clock.GetUtcNow();
        const string parentId = "66000000-0000-0000-0007-000000000001";
        const string childId = "66000000-0000-0000-0007-000000000002";
        const string orphanForkId = "66000000-0000-0000-0007-000000000003";
        const string missingParentId = "66000000-0000-0000-0007-999999999999";

        var parentPath = Path.Combine(sessionsDir, $"rollout-2026-12-21T14-00-00-{parentId}.jsonl");
        var childPath = Path.Combine(sessionsDir, $"rollout-2026-12-21T14-01-00-{childId}.jsonl");
        var orphanForkPath = Path.Combine(sessionsDir, $"rollout-2026-12-21T14-02-00-{orphanForkId}.jsonl");

        await File.WriteAllTextAsync(
            parentPath,
            MetaLine(parentId, t0, "/synth/fork/parent") + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n"
            + TokenLine(t0.AddSeconds(2), total: 200, last: 100) + "\n",
            new UTF8Encoding(false));

        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            ingestor,
            repo);

        await collector.StartAsync();
        await collector.ColdIndexCompletion;

        // Create empty child and orphan-fork files, reconcile, then materialize copied prefix up to 100 + partial 200.
        await File.WriteAllTextAsync(childPath, string.Empty, new UTF8Encoding(false));
        await File.WriteAllTextAsync(orphanForkPath, string.Empty, new UTF8Encoding(false));
        await collector.ReconcileAsync();

        var tokCopied200 = TokenLine(t0.AddSeconds(12), total: 200, last: 100);
        await File.AppendAllTextAsync(
            childPath,
            ForkMetaLine(childId, parentId, t0.AddSeconds(10), "/synth/fork/parent") + "\n"
            + TokenLine(t0.AddSeconds(11), total: 100, last: 100) + "\n"
            + tokCopied200[..20],
            new UTF8Encoding(false));

        var orphanCopied200 = TokenLine(t0.AddSeconds(22), total: 200, last: 100);
        await File.AppendAllTextAsync(
            orphanForkPath,
            ForkMetaLine(orphanForkId, missingParentId, t0.AddSeconds(20), "/synth/fork/orphan") + "\n"
            + TokenLine(t0.AddSeconds(21), total: 100, last: 100) + "\n"
            + orphanCopied200[..20],
            new UTF8Encoding(false));

        await collector.ReconcileAsync();

        var childCpBefore = await repo.GetCheckpointAsync(childPath);
        Expect(
            childCpBefore?.PendingReason == "incomplete_tail",
            $"Expected incomplete_tail checkpoint for partial child fork, got {childCpBefore}.");
        var childSummaryBefore = await ReadSessionSummaryAsync(dbPath, childId);
        Expect(
            childSummaryBefore.EndsWith("|fork_partial", StringComparison.Ordinal),
            $"Expected fork_partial coverage on partial child fork, got {childSummaryBefore}.");

        // Trigger BOTH idle timeout (31m) AND capacity overflow (10 extra cold files > cap 4).
        clock.Advance(TimeSpan.FromMinutes(31));
        for (var k = 0; k < 10; k++)
        {
            var extraSid = $"66000000-0000-0000-0007-1000000000{k:D2}";
            var extraPath = Path.Combine(sessionsDir, $"rollout-2026-12-21T14-31-{k:D2}-{extraSid}.jsonl");
            await File.WriteAllTextAsync(
                extraPath,
                MetaLine(extraSid, t0.AddSeconds(30 + k), "/synth/fork/noise") + "\n"
                + TokenLine(t0.AddSeconds(31 + k), total: 50, last: 50) + "\n",
                new UTF8Encoding(false));
        }
        await collector.ReconcileAsync();
        _ = InvokeEvictColdStates(ingestor);

        var statesDict = GetStatesDictionary(ingestor);
        Expect(
            statesDict.Contains(childPath) && statesDict.Contains(orphanForkPath),
            "Unfinished fork state (ForkDeclared && !ForkPrefixComplete) was erroneously evicted.");

        // Complete the copied 200 line on child -> must match parent anchor 200 WITHOUT billing copied +100!
        await File.AppendAllTextAsync(childPath, tokCopied200[20..] + "\n", new UTF8Encoding(false));
        // Complete copied 200 + tool call on orphan fork (no parent anchor) -> must keep suppressing copied tokens & tool!
        await File.AppendAllTextAsync(
            orphanForkPath,
            orphanCopied200[20..] + "\n" + ToolCallLine(t0.AddSeconds(23), 1) + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();

        var childRowsAfterCopy = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            childRowsAfterCopy.Count == 0,
            $"Copied parent history +100 was wrongly billed to child fork: {string.Join(" ; ", childRowsAfterCopy)}");

        var orphanRows = await ReadTokenSampleRowsAsync(dbPath, orphanForkId);
        var orphanTools = await CountToolObservationsAsync(dbPath, orphanForkId);
        Expect(
            orphanRows.Count == 0 && orphanTools == 0,
            $"Missing-parent unfinished fork leaked copied tokens ({orphanRows.Count}) or suppressed tools ({orphanTools}).");

        // Now append a real child-local turn (260, +60) -> must bill exact +60!
        await File.AppendAllTextAsync(
            childPath,
            TokenLine(t0.AddSeconds(40), total: 260, last: 60) + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();

        var childRowsAfterTurn = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            childRowsAfterTurn.Count == 1
            && childRowsAfterTurn[0].Contains("|260|60|0|60|0|", StringComparison.Ordinal),
            $"Child fork did not bill exact +60 after matching parent anchor 200: {string.Join(" ; ", childRowsAfterTurn)}");
    }

    public static Task ProcessMonitorExcludesSelfAppServerWithoutFalseKillsAsync()
    {
        // 1) Direct 4-argument ClassifyProcessTree contract: TokenScope's own spawned codex child
        //    under TokenScope (actual desktop assembly name), TokenScope.App, and TokenScope.Cli
        //    must be excluded along with its descendants, while real Codex CLI and Desktop stay classified.
        var names = new Dictionary<int, string>
        {
            [90] = "TokenScope",
            [91] = "codex.exe",
            [92] = "conhost.exe",
            [95] = "TokenScope.exe",
            [96] = "codex",
            [100] = "TokenScope.App",
            [101] = "codex.exe",
            [102] = "conhost.exe",
            [110] = "TokenScope.Cli.exe",
            [111] = "codex",
            [200] = "powershell.exe",
            [201] = "codex.exe",
            [202] = "node.exe",
            [300] = "ChatGPT.exe",
            [301] = "codex.exe"
        };
        var parents = new Dictionary<int, int>
        {
            [91] = 90,
            [92] = 91,
            [96] = 95,
            [101] = 100,
            [102] = 101,
            [111] = 110,
            [201] = 200,
            [202] = 201,
            [301] = 300
        };

        var classified = CodexProcessMonitor.ClassifyProcessTree(
            names,
            parents,
            trustedDesktopParentIds: new HashSet<int> { 300 });

        Expect(
            !classified.ContainsKey(91) && !classified.ContainsKey(92) && !classified.ContainsKey(96)
            && !classified.ContainsKey(101) && !classified.ContainsKey(102) && !classified.ContainsKey(111),
            "TokenScope's own codex child (under TokenScope, TokenScope.App, or TokenScope.Cli) or its descendants were falsely classified.");
        Expect(
            classified.TryGetValue(201, out var cliRoot) && cliRoot.ProcessRole == "codex-root"
            && classified.TryGetValue(202, out var cliChild) && cliChild.RootProcessId == 201,
            "A normal Codex CLI process under powershell.exe was falsely excluded.");
        Expect(
            classified.TryGetValue(300, out var desktopRoot) && desktopRoot.ProcessRole == "codex-root"
            && classified.TryGetValue(301, out var desktopChild) && desktopChild.RootProcessId == 300,
            "A trusted Codex Desktop process tree was falsely excluded.");

        // 2) Nested probe subtree pruning (P2):
        //    real codex(1) -> TokenScope.Cli(2) -> probe codex(3) -> conhost(4)
        //    and real codex(10) -> TokenScope(11) -> cmd.exe(12) -> probe codex(13) -> conhost(14).
        //    BFS must prune at probe roots 3 and 13 so 3, 4, 13, 14 are NOT pulled back in as descendants.
        var nestedNames = new Dictionary<int, string>
        {
            [1] = "codex.exe",
            [2] = "TokenScope.Cli.exe",
            [3] = "codex.exe",
            [4] = "conhost.exe",
            [10] = "codex",
            [11] = "TokenScope",
            [12] = "cmd.exe",
            [13] = "codex.exe",
            [14] = "conhost.exe"
        };
        var nestedParents = new Dictionary<int, int>
        {
            [2] = 1,
            [3] = 2,
            [4] = 3,
            [11] = 10,
            [12] = 11,
            [13] = 12,
            [14] = 13
        };
        var nestedClassified = CodexProcessMonitor.ClassifyProcessTree(nestedNames, nestedParents);
        Expect(
            nestedClassified.TryGetValue(1, out var root1) && root1.ProcessRole == "codex-root"
            && nestedClassified.TryGetValue(2, out var desc2) && desc2.RootProcessId == 1
            && !nestedClassified.ContainsKey(3) && !nestedClassified.ContainsKey(4),
            "Nested probe subtree under real codex -> TokenScope.Cli -> probe codex -> conhost was not pruned.");
        Expect(
            nestedClassified.TryGetValue(10, out var root10) && root10.ProcessRole == "codex-root"
            && nestedClassified.TryGetValue(11, out var desc11) && desc11.RootProcessId == 10
            && nestedClassified.TryGetValue(12, out var desc12) && desc12.RootProcessId == 10
            && !nestedClassified.ContainsKey(13) && !nestedClassified.ContainsKey(14),
            "Nested probe subtree under real codex -> TokenScope -> cmd -> probe codex -> conhost was not pruned.");

        // 3) Only TokenScope + its own codex app-server child running -> zero classified Codex processes
        //    (prevents CodexQuotaCollector from staying in the 5-minute active-process polling tier when idle).
        var selfOnlyNames = new Dictionary<int, string>
        {
            [100] = "TokenScope",
            [101] = "codex.exe"
        };
        var selfOnlyParents = new Dictionary<int, int> { [101] = 100 };
        var selfOnly = CodexProcessMonitor.ClassifyProcessTree(selfOnlyNames, selfOnlyParents);
        Expect(
            selfOnly.Count == 0,
            $"Expected 0 Codex processes when only TokenScope's own codex child is running, got {selfOnly.Count}.");

        // 4) Synthetic command-line + excludedAncestorProcessId filtering contract.
        var extendedClassify = typeof(CodexProcessMonitor).GetMethod(
            "ClassifyProcessTree",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types:
            [
                typeof(IReadOnlyDictionary<int, string>),
                typeof(IReadOnlyDictionary<int, int>),
                typeof(IEnumerable<int>),
                typeof(IReadOnlySet<int>),
                typeof(int?),
                typeof(IReadOnlyDictionary<int, string?>)
            ],
            modifiers: null);
        Expect(
            extendedClassify is not null,
            "CodexProcessMonitor.ClassifyProcessTree does not expose the 6-parameter excludedAncestorProcessId/commandLines overload.");

        var syntheticNames = new Dictionary<int, string>
        {
            [500] = "dotnet",         // arbitrary host process name representing current TokenScope PID
            [501] = "codex.exe",      // direct app-server child of PID 500 -> EXCLUDE
            [502] = "cmd.exe",
            [503] = "codex.exe",      // grandchild app-server under PID 500 -> EXCLUDE
            [504] = "codex.exe",      // --version probe child of PID 500 -> EXCLUDE
            [505] = "codex.exe",      // unreadable command line child of PID 500 -> EXCLUDE
            [506] = "codex.exe",      // explicit non-probe exec command under PID 500 -> KEEP
            [600] = "powershell.exe",
            [601] = "codex.exe",      // path & prompt contain "app-server" substring -> KEEP
            [700] = "ChatGPT.exe",
            [701] = "codex.exe",      // Codex Desktop app-server -> KEEP
            [800] = "Code.exe",
            [801] = "codex.exe",      // IDE/T3 codex app-server --stdio -> KEEP
            [900] = "wt.exe",
            [901] = "codex.exe"       // bare interactive codex.exe -> KEEP
        };
        var syntheticParents = new Dictionary<int, int>
        {
            [501] = 500,
            [502] = 500,
            [503] = 502,
            [504] = 500,
            [505] = 500,
            [506] = 500,
            [601] = 600,
            [701] = 700,
            [801] = 800,
            [901] = 900
        };
        var syntheticCommandLines = new Dictionary<int, string?>
        {
            [501] = "\"C:\\Program Files\\WindowsApps\\OpenAI.Codex_1.0\\app\\resources\\codex.exe\" app-server --stdio",
            [503] = "codex.exe --profile synth app-server --stdio",
            [504] = "codex.exe --version",
            [505] = null,
            [506] = "codex.exe exec \"run tests\"",
            [601] = "\"C:\\synth\\app-server\\codex.exe\" exec \"fix app-server\"",
            [701] = "\"C:\\Program Files\\WindowsApps\\OpenAI.Codex_1.0\\app\\resources\\codex.exe\" app-server",
            [801] = "codex.exe app-server --stdio",
            [901] = "codex.exe"
        };

        var extendedResult = (IReadOnlyDictionary<int, ProcessTreeClassification>)extendedClassify!.Invoke(
            null,
            [
                syntheticNames,
                syntheticParents,
                null,
                new HashSet<int> { 700 },
                500,
                syntheticCommandLines
            ])!;

        Expect(
            !extendedResult.ContainsKey(501)
            && !extendedResult.ContainsKey(503)
            && !extendedResult.ContainsKey(504)
            && !extendedResult.ContainsKey(505),
            "One or more TokenScope self-spawned app-server/probe children were not excluded.");
        Expect(
            extendedResult.TryGetValue(506, out var nonProbeUnderHost) && nonProbeUnderHost.ProcessRole == "codex-root"
            && extendedResult.TryGetValue(601, out var pathSubstr) && pathSubstr.ProcessRole == "codex-root"
            && extendedResult.TryGetValue(700, out var desk) && desk.ProcessRole == "codex-root"
            && extendedResult.TryGetValue(701, out var deskChild) && deskChild.RootProcessId == 700
            && extendedResult.TryGetValue(801, out var ide) && ide.ProcessRole == "codex-root"
            && extendedResult.TryGetValue(901, out var bare) && bare.ProcessRole == "codex-root",
            "Normal Codex CLI, Codex Desktop, or IDE/T3 Codex processes were falsely killed by app-server exclusion.");

        // 5) Direct command-line classifier edge cases.
        var cmdClassifier = typeof(CodexProcessMonitor).GetMethod(
            "IsCodexAppServerCommandLine",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Expect(cmdClassifier is not null, "IsCodexAppServerCommandLine helper was not found.");
        bool IsAppServer(string? cmd) => (bool)cmdClassifier!.Invoke(null, [cmd])!;
        Expect(IsAppServer("\"C:\\Program Files\\codex.exe\" app-server --stdio"), "Standard app-server --stdio not matched.");
        Expect(IsAppServer("codex --profile default app-server"), "Flag-prefixed app-server not matched.");
        Expect(!IsAppServer("\"C:\\app-server\\codex.exe\" exec \"restart app-server\""), "Directory/prompt substring falsely matched app-server.");
        Expect(!IsAppServer("codex.exe \"explain app-server\""), "Quoted prompt falsely matched app-server.");
        Expect(!IsAppServer("codex.exe app-server-helper"), "Prefix-similar token falsely matched app-server.");
        Expect(!IsAppServer(null), "Null command line falsely matched app-server.");

        Console.WriteLine(
            $"  [R46-P6 Test4] self app-server excluded & nested probe pruned (0 false positives, {extendedResult.Values.Count(static v => v.ProcessRole == "codex-root")} real roots preserved)");
        return Task.CompletedTask;
    }

    public static async Task TelemetryIngestorReconstructionRetryAndBoundarySpecsAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-r46-p6-reconstruct-bounds",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            await VerifyReconstructionRetryAndExceptionIsolationAsync(root);
            await VerifyStreamingPrefixBoundariesAndTruncationAsync(root);
            await VerifyOutOfOrderIdenticalAndNonTokenFirstLineEquivalenceAsync(root);
            await VerifyFailedRetryUnfinishedForkNotPromotedAsync(root);
            await VerifyLateCanonicalForkMetadataTransientRetryAsync(root);
            await VerifyCompletedForkEvictedIncompleteTailTransientRetryAsync(root);
            await VerifyFiveMiBLineAndOversizedLineBoundariesAsync(root);
            await VerifyQuarantinedConflictNotEvictedAsync(root);
            await VerifySameTextDifferentOrdinalConflictReplayAsync(root);
            await VerifyCrossPathConflictRawKeyOverwriteReplayAsync(root);
            await VerifyCompressedArchiveUnterminatedFinalLineVsMidLineTruncationAsync(root);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task VerifyReconstructionRetryAndExceptionIsolationAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "retry-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "retry.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);

        var t0 = clock.GetUtcNow();

        // Case A: Cancellation arriving inside TryReconstructEvictedStateAsync.
        var sidCancel = "66000000-0000-0000-0004-000000000001";
        var pathCancel = Path.Combine(sessionsDir, $"rollout-2026-12-22T08-00-00-{sidCancel}.jsonl");
        var metaCancel = MetaLine(sidCancel, t0, "/synth/retry/cancel");
        var tokCancel0 = TokenLine(t0.AddSeconds(1), total: 1_000, last: 1_000);
        await File.WriteAllTextAsync(pathCancel, metaCancel + "\n" + tokCancel0 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathCancel, metaCancel, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathCancel, tokCancel0, false, false, "live_exact", tokenOrdinal: 0);
        var infoCancel = new FileInfo(pathCancel);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathCancel,
            infoCancel.Length,
            infoCancel.Length,
            infoCancel.LastWriteTimeUtc,
            null,
            t0.AddSeconds(2))
        {
            NextTokenOrdinal = 1,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // Case B: Transient SQLite error at GetCheckpointAsync.
        var sidSqlStart = "66000000-0000-0000-0004-000000000002";
        var pathSqlStart = Path.Combine(sessionsDir, $"rollout-2026-12-22T08-00-10-{sidSqlStart}.jsonl");
        var metaSqlStart = MetaLine(sidSqlStart, t0.AddSeconds(10), "/synth/retry/sql-start");
        var tokSqlStart0 = TokenLine(t0.AddSeconds(11), total: 2_000, last: 2_000);
        await File.WriteAllTextAsync(pathSqlStart, metaSqlStart + "\n" + tokSqlStart0 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathSqlStart, metaSqlStart, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathSqlStart, tokSqlStart0, false, false, "live_exact", tokenOrdinal: 0);
        var infoSqlStart = new FileInfo(pathSqlStart);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathSqlStart,
            infoSqlStart.Length,
            infoSqlStart.Length,
            infoSqlStart.LastWriteTimeUtc,
            null,
            t0.AddSeconds(12))
        {
            NextTokenOrdinal = 1,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // Case C: Head chunk (first 64 KiB containing 1,000) reads & replays into staged,
        //         then tail chunk read fails with IOException before 4,200 is read.
        //         Must NOT swallow IOException or leak 1,000; retry must restore 4,200 and bill +550.
        var sidTailFail = "66000000-0000-0000-0004-000000000003";
        var pathTailFail = Path.Combine(sessionsDir, $"rollout-2026-12-22T08-00-20-{sidTailFail}.jsonl");
        var metaTailFail = MetaLine(sidTailFail, t0.AddSeconds(20), "/synth/retry/tail-io-fail");
        var tokTailFail0 = TokenLine(t0.AddSeconds(21), total: 1_000, last: 1_000);
        var tokTailFail1 = TokenLine(t0.AddSeconds(22), total: 4_200, last: 3_200);
        var tailFailLines = new List<string> { metaTailFail, tokTailFail0 };
        for (var p = 0; p < 72; p++)
        {
            tailFailLines.Add(FixedBytePaddingLine(t0.AddSeconds(21).AddMilliseconds(p + 1), 1_024));
        }
        tailFailLines.Add(tokTailFail1);
        await File.WriteAllTextAsync(pathTailFail, string.Join("\n", tailFailLines) + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathTailFail, metaTailFail, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathTailFail, tokTailFail0, false, false, "live_exact", tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(pathTailFail, tokTailFail1, false, false, "live_exact", tokenOrdinal: 1);
        var infoTailFail = new FileInfo(pathTailFail);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathTailFail,
            infoTailFail.Length,
            infoTailFail.Length,
            infoTailFail.LastWriteTimeUtc,
            null,
            t0.AddSeconds(23))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // Case D: Corrupt/schema-drifted token_count at end of confirmed prefix creates a durable gap.
        var sidGap = "66000000-0000-0000-0004-000000000004";
        var pathGap = Path.Combine(sessionsDir, $"rollout-2026-12-22T08-00-30-{sidGap}.jsonl");
        var metaGap = MetaLine(sidGap, t0.AddSeconds(30), "/synth/retry/corrupt-gap");
        var tokGap0 = TokenLine(t0.AddSeconds(31), total: 1_000, last: 1_000);
        var driftLine = SchemaDriftTokenEnvelopeLine(t0.AddSeconds(32));
        await File.WriteAllTextAsync(pathGap, metaGap + "\n" + tokGap0 + "\n" + driftLine + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathGap, metaGap, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathGap, tokGap0, false, false, "live_exact", tokenOrdinal: 0);
        var driftRes = await ingestor.IngestCodexLineAsync(pathGap, driftLine, false, false, "live_exact", tokenOrdinal: 1);
        Expect(driftRes.Error is not null, "Expected schema-drift token line to report error.");
        ingestor.ResetTokenAnchor(pathGap);
        var infoGap = new FileInfo(pathGap);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathGap,
            infoGap.Length,
            infoGap.Length,
            infoGap.LastWriteTimeUtc,
            null,
            t0.AddSeconds(33))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // Evict all 4 settled cold states.
        clock.Advance(TimeSpan.FromMinutes(31));
        var evicted = InvokeEvictColdStates(ingestor);
        Expect(evicted == 4 && GetResidentStateCount(ingestor) == 0,
            $"Expected all 4 retry test states to be evicted, got evicted={evicted}, resident={GetResidentStateCount(ingestor)}.");

        var tRetry = clock.GetUtcNow();

        // Execute Case A: cancellation inside reconstruction.
        var tokCancel1 = TokenLine(tRetry.AddSeconds(1), total: 1_350, last: 350);
        await File.AppendAllTextAsync(pathCancel, tokCancel1 + "\n", new UTF8Encoding(false));
        using var cts = new CancellationTokenSource();
        var hookFired = 0;
        SetBeforeReconstructHook(ingestor, (source, _) =>
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(source, pathCancel))
            {
                Interlocked.Increment(ref hookFired);
                cts.Cancel();
            }

            return Task.CompletedTask;
        });
        var sawCancellation = false;
        try
        {
            await ingestor.IngestCodexLineAsync(
                pathCancel, tokCancel1, false, false, "live_exact", cts.Token, tokenOrdinal: 1);
        }
        catch (OperationCanceledException)
        {
            sawCancellation = true;
        }
        finally
        {
            SetBeforeReconstructHook(ingestor, null);
        }
        Expect(sawCancellation && hookFired == 1,
            $"Expected OperationCanceledException inside reconstruction (sawCancellation={sawCancellation}, hookFired={hookFired}).");

        var retryCancelRes = await ingestor.IngestCodexLineAsync(
            pathCancel, tokCancel1, false, false, "live_exact", CancellationToken.None, tokenOrdinal: 1);
        Expect(retryCancelRes.Error is null && retryCancelRes.Persisted,
            $"Retry after canceled reconstruction failed: {retryCancelRes}.");
        var cancelRows = await ReadTokenSampleRowsAsync(dbPath, sidCancel);
        Expect(
            cancelRows.Count == 2 && cancelRows[1].Contains("|1350|350|0|350|0|", StringComparison.Ordinal),
            $"Canceled reconstruction retry lost delta (expected +350): {string.Join(" ; ", cancelRows)}");

        // Execute Case B: transient SQLite exception at start of reconstruction (specific table error).
        var tokSqlStart1 = TokenLine(tRetry.AddSeconds(10), total: 2_450, last: 450);
        await File.AppendAllTextAsync(pathSqlStart, tokSqlStart1 + "\n", new UTF8Encoding(false));
        var sawSqlStartFailure = false;
        await ExecuteRawSqlAsync(dbPath, "ALTER TABLE collector_checkpoints RENAME TO collector_checkpoints_offline;");
        try
        {
            await ingestor.IngestCodexLineAsync(
                pathSqlStart, tokSqlStart1, false, false, "live_exact", tokenOrdinal: 1);
        }
        catch (SqliteException ex) when (ex.Message.Contains("collector_checkpoints", StringComparison.OrdinalIgnoreCase))
        {
            sawSqlStartFailure = true;
        }
        finally
        {
            await ExecuteRawSqlAsync(dbPath, "ALTER TABLE collector_checkpoints_offline RENAME TO collector_checkpoints;");
        }
        Expect(sawSqlStartFailure, "Expected SqliteException specifically on collector_checkpoints lookup.");

        var retrySqlStartRes = await ingestor.IngestCodexLineAsync(
            pathSqlStart, tokSqlStart1, false, false, "live_exact", tokenOrdinal: 1);
        Expect(retrySqlStartRes.Error is null && retrySqlStartRes.Persisted,
            $"Retry after transient SQLite start failure failed: {retrySqlStartRes}.");
        var sqlStartRows = await ReadTokenSampleRowsAsync(dbPath, sidSqlStart);
        Expect(
            sqlStartRows.Count == 2 && sqlStartRows[1].Contains("|2450|450|0|450|0|", StringComparison.Ordinal),
            $"Transient SQLite start failure retry lost delta (expected +450): {string.Join(" ; ", sqlStartRows)}");

        // Execute Case C: Head chunk (64 KiB with 1,000) succeeds, tail chunk fails with IOException.
        var tokTailFail2 = TokenLine(tRetry.AddSeconds(20), total: 4_750, last: 550);
        await File.AppendAllTextAsync(pathTailFail, tokTailFail2 + "\n", new UTF8Encoding(false));
        var chunkFailFired = 0;
        SetAfterReconstructChunkReadHook(ingestor, (source, bytesRead, _) =>
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(source, pathTailFail) && bytesRead >= 64 * 1024)
            {
                if (Interlocked.Increment(ref chunkFailFired) == 1)
                {
                    throw new IOException("simulated tail chunk read failure after head chunk");
                }
            }

            return Task.CompletedTask;
        });

        var sawTailChunkIoFailure = false;
        try
        {
            await ingestor.IngestCodexLineAsync(
                pathTailFail, tokTailFail2, false, false, "live_exact", tokenOrdinal: 2);
        }
        catch (IOException ex) when (ex.Message.Contains("simulated tail chunk read failure", StringComparison.Ordinal))
        {
            sawTailChunkIoFailure = true;
        }
        finally
        {
            SetAfterReconstructChunkReadHook(ingestor, null);
        }
        Expect(sawTailChunkIoFailure && chunkFailFired == 1,
            "Head-succeeded / tail-failed chunk IOException was swallowed instead of propagating.");
        Expect(
            !ingestor.HasTokenAnchor(pathTailFail),
            "Partial head-chunk anchor (1,000) leaked into live state after tail-chunk IOException.");

        var retryTailFailRes = await ingestor.IngestCodexLineAsync(
            pathTailFail, tokTailFail2, false, false, "live_exact", tokenOrdinal: 2);
        Expect(retryTailFailRes.Error is null && retryTailFailRes.Persisted,
            $"Retry after tail-chunk IOException failed: {retryTailFailRes}.");
        var tailFailRows = await ReadTokenSampleRowsAsync(dbPath, sidTailFail);
        Expect(
            tailFailRows.Count == 3 && tailFailRows[2].Contains("|4750|550|0|550|0|", StringComparison.Ordinal),
            $"Tail-chunk IO failure retry produced wrong delta (expected +550 from 4200->4750): {string.Join(" ; ", tailFailRows)}");

        // Execute Case D: Corrupt/schema-drifted token envelope at end of confirmed prefix must NOT bridge gap.
        var tokGapAfter = TokenLine(tRetry.AddSeconds(30), total: 1_500, last: 500);
        await File.AppendAllTextAsync(pathGap, tokGapAfter + "\n", new UTF8Encoding(false));
        var gapRes = await ingestor.IngestCodexLineAsync(
            pathGap, tokGapAfter, false, false, "live_exact", tokenOrdinal: 2);
        Expect(gapRes.Error is null && gapRes.Persisted, $"Post-gap token ingest failed: {gapRes}.");
        var gapRows = await ReadTokenSampleRowsAsync(dbPath, sidGap);
        Expect(
            gapRows.Count == 2 && gapRows[1].Contains("|1500|-1|-1|-1|1|", StringComparison.Ordinal),
            $"Reconstruction bridged across a corrupt token gap instead of recording a baseline: {string.Join(" ; ", gapRows)}");

        // Execute Case E: ResetSourceState durability without 5-minute expiry or 256-entry clear.
        var sidReset = "66000000-0000-0000-0004-000000000005";
        var pathReset = Path.Combine(sessionsDir, $"rollout-2026-12-22T08-35-00-{sidReset}.jsonl");
        var metaReset = MetaLine(sidReset, tRetry.AddSeconds(40), "/synth/retry/gen-reset");
        var tokReset0 = TokenLine(tRetry.AddSeconds(41), total: 900, last: 900);
        await File.WriteAllTextAsync(pathReset, metaReset + "\n" + tokReset0 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathReset, metaReset, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathReset, tokReset0, false, false, "live_exact", tokenOrdinal: 0);
        var infoReset = new FileInfo(pathReset);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathReset, infoReset.Length, infoReset.Length, infoReset.LastWriteTimeUtc, null, tRetry.AddSeconds(42))
        {
            NextTokenOrdinal = 1,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        clock.Advance(TimeSpan.FromMinutes(31));
        _ = InvokeEvictColdStates(ingestor);
        ingestor.ResetSourceState(pathReset);

        // Reset 300 unrelated sources AND advance 15 minutes (exceeding old 256 limit and 5-minute retention).
        for (var r = 0; r < 300; r++)
        {
            ingestor.ResetSourceState(Path.Combine(sessionsDir, $"noise-reset-{r}.jsonl"));
        }
        clock.Advance(TimeSpan.FromMinutes(15));
        _ = InvokeEvictColdStates(ingestor);

        var tokNewGen = TokenLine(clock.GetUtcNow().AddSeconds(1), total: 1_200, last: 300);
        await ingestor.IngestCodexLineAsync(pathReset, tokNewGen, false, false, "live_exact", tokenOrdinal: 1);
        var resetRows = await ReadTokenSampleRowsAsync(dbPath, sidReset);
        Expect(
            resetRows.Count == 2 && resetRows[1].Contains("|1200|-1|-1|-1|1|", StringComparison.Ordinal),
            $"ResetSourceState mark was lost after 300 resets + 15m and erroneously resurrected old generation: {string.Join(" ; ", resetRows)}");

        // Execute Case F: Real CodexCollector.ReconcileAsync throwing mid-incomplete_tail and retrying
        // must keep old checkpoint intact and record exact +20 delta ONCE (DiscardUncommittedSourceState
        // must NOT poison retry into a baseline!).
        await VerifyCollectorReconcileRetryOnIncompleteTailAsync(root);

        Console.WriteLine(
            "  [R46-P6 Test5] reconstruction retry & exception isolation passed (cancel, SQLite, tail-chunk IO, gap, durable reset, ReconcileAsync retry)");
    }

    private static async Task VerifyCollectorReconcileRetryOnIncompleteTailAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "reconcile-retry-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "reconcile-retry.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 8, 50, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            maxResidentStates: 128);

        var t0 = clock.GetUtcNow();
        var sid = "66000000-0000-0000-0004-000000000099";
        var path = Path.Combine(sessionsDir, $"rollout-2026-12-22T08-50-00-{sid}.jsonl");
        var tok120 = TokenLine(t0.AddSeconds(5), total: 120, last: 20);
        await File.WriteAllTextAsync(
            path,
            MetaLine(sid, t0, "/synth/reconcile-retry") + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n"
            + tok120[..18],
            new UTF8Encoding(false));

        var failOnce = 0;
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true,
                AfterReadBeforeContinuityProofAsync = (source, _, _, _) =>
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(source, path)
                        && Interlocked.Exchange(ref failOnce, 0) == 1)
                    {
                        throw new IOException("transient reconcile commit failure");
                    }

                    return Task.CompletedTask;
                }
            },
            ingestor,
            repo);

        await collector.StartAsync();
        await collector.ColdIndexCompletion;
        var cpBefore = await repo.GetCheckpointAsync(path);
        Expect(cpBefore?.PendingReason == "incomplete_tail",
            $"Expected incomplete_tail checkpoint before retry test, got {cpBefore}.");

        // Evict the incomplete_tail non-fork source, complete the partial line, fail once during ReconcileAsync.
        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(ingestor) == 1, "Expected settled non-fork incomplete_tail source to evict.");
        await File.AppendAllTextAsync(path, tok120[18..] + "\n", new UTF8Encoding(false));

        Volatile.Write(ref failOnce, 1);
        await collector.ReconcileAsync();

        // After the transient failure, fault must have fired, checkpoint must stay at cpBefore,
        // and NO +20 row was published yet.
        Expect(Volatile.Read(ref failOnce) == 0, "Expected transient ReconcileAsync fault hook to fire.");
        Expect(
            await repo.GetCheckpointAsync(path) == cpBefore,
            "Transient ReconcileAsync failure unexpectedly advanced the durable checkpoint.");
        var rowsAfterFail = await ReadTokenSampleRowsAsync(dbPath, sid);
        Expect(rowsAfterFail.Count == 1, $"Expected only initial baseline row after failed reconcile, got {rowsAfterFail.Count}.");

        // Second ReconcileAsync must reconstruct from cpBefore and publish exact +20 ONCE (not baseline!).
        await collector.ReconcileAsync();
        var cpAfter = await repo.GetCheckpointAsync(path);
        Expect(
            cpAfter is not null && cpAfter.PendingReason is null && cpAfter.ByteOffset == new FileInfo(path).Length,
            $"Retry ReconcileAsync did not advance checkpoint to EOF: {cpAfter}.");
        var rowsAfterRetry = await ReadTokenSampleRowsAsync(dbPath, sid);
        Expect(
            rowsAfterRetry.Count == 2 && rowsAfterRetry[1].Contains("|120|20|0|20|0|", StringComparison.Ordinal),
            $"ReconcileAsync retry poisoned delta into baseline or wrong amount: {string.Join(" ; ", rowsAfterRetry)}");
    }

    private static async Task VerifyStreamingPrefixBoundariesAndTruncationAsync(string root)
    {
        const int oldHeadBudget = 256 * 1024;
        const int oldTailBudget = 256 * 1024;
        var sessionsDir = Path.Combine(root, "boundary-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "boundary.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);

        var t0 = clock.GetUtcNow();

        // 1) Exact 512 KiB - 64 B counterexample (B = 524,224, N = 262,024):
        //    4,200 straddles 256 KiB; non-token padding extends to B = 524,224 so old head+tail
        //    would skip 4,200 completely and bill 3,750 instead of 550.
        var sid512 = "66000000-0000-0000-0005-000000000001";
        var path512 = Path.Combine(sessionsDir, $"rollout-2026-12-22T09-00-00-{sid512}.jsonl");
        var meta512 = MetaLine(sid512, t0, "/synth/boundary/512kb-minus-64");
        var tok512_0 = TokenLine(t0.AddSeconds(1), total: 1_000, last: 1_000);
        var tok512_1 = TokenLine(t0.AddSeconds(2), total: 4_200, last: 3_200);
        var tok512_1Bytes = Encoding.UTF8.GetByteCount(tok512_1) + 1;

        var lines512 = new List<string> { meta512, tok512_0 };
        var bytes512 = Encoding.UTF8.GetByteCount(meta512) + 1 + Encoding.UTF8.GetByteCount(tok512_0) + 1;
        var padIdx512 = 0;
        const int targetStraddleOffset = oldHeadBudget - 120; // 262,024
        while (targetStraddleOffset - bytes512 > 1_536)
        {
            lines512.Add(FixedBytePaddingLine(t0.AddMilliseconds(++padIdx512), 1_024));
            bytes512 += 1_024;
        }
        lines512.Add(FixedBytePaddingLine(t0.AddMilliseconds(++padIdx512), targetStraddleOffset - bytes512));
        bytes512 = targetStraddleOffset;
        Expect(bytes512 + tok512_1Bytes > oldHeadBudget, "4,200 line must straddle 256 KiB.");
        lines512.Add(tok512_1);
        bytes512 += tok512_1Bytes;

        const int targetTotal512Minus64 = oldHeadBudget + oldTailBudget - 64; // 524,224
        while (targetTotal512Minus64 - bytes512 > 1_536)
        {
            lines512.Add(FixedBytePaddingLine(t0.AddSeconds(3).AddMilliseconds(++padIdx512), 1_024));
            bytes512 += 1_024;
        }
        lines512.Add(FixedBytePaddingLine(t0.AddSeconds(3).AddMilliseconds(++padIdx512), targetTotal512Minus64 - bytes512));
        bytes512 = targetTotal512Minus64;

        await File.WriteAllTextAsync(path512, string.Join("\n", lines512) + "\n", new UTF8Encoding(false));
        Expect(new FileInfo(path512).Length == targetTotal512Minus64,
            $"Expected exact 524,224-byte fixture, got {new FileInfo(path512).Length}.");

        await ingestor.IngestCodexLineAsync(path512, meta512, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(path512, tok512_0, false, false, "live_exact", tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(path512, tok512_1, false, false, "live_exact", tokenOrdinal: 1);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            path512,
            bytes512,
            bytes512,
            new FileInfo(path512).LastWriteTimeUtc,
            "incomplete_tail",
            t0.AddSeconds(10))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // 2) >512 KiB rollout where anchor 7,300 AND model "gpt-5-mid-window" sit OUTSIDE
        //    both the first 256 KiB head window and the last 256 KiB tail window.
        var sidLarge = "66000000-0000-0000-0005-000000000002";
        var pathLarge = Path.Combine(sessionsDir, $"rollout-2026-12-22T09-01-00-{sidLarge}.jsonl");
        var metaLarge = MetaLine(sidLarge, t0.AddMinutes(1), "/synth/boundary/large-outside-tail");
        var tokLarge0 = TokenLine(t0.AddMinutes(1).AddSeconds(1), total: 1_000, last: 1_000);
        var midModelLine = TurnContextLine(t0.AddMinutes(1).AddSeconds(2), "gpt-5-mid-window");
        var tokLarge1 = TokenLine(t0.AddMinutes(1).AddSeconds(3), total: 7_300, last: 6_300);

        var largeLines = new List<string> { metaLarge, tokLarge0 };
        var largeBytes = Encoding.UTF8.GetByteCount(metaLarge) + 1 + Encoding.UTF8.GetByteCount(tokLarge0) + 1;
        var largePadIdx = 0;
        while (largeBytes < 300 * 1024)
        {
            largeLines.Add(FixedBytePaddingLine(t0.AddMinutes(1).AddMilliseconds(++largePadIdx), 1_024));
            largeBytes += 1_024;
        }
        largeLines.Add(midModelLine);
        largeBytes += Encoding.UTF8.GetByteCount(midModelLine) + 1;
        largeLines.Add(tokLarge1);
        largeBytes += Encoding.UTF8.GetByteCount(tokLarge1) + 1;

        // Add 270 KiB of non-token padding AFTER 7,300 so 7,300 is strictly outside the last 256 KiB.
        for (var p = 0; p < 270; p++)
        {
            largeLines.Add(FixedBytePaddingLine(t0.AddMinutes(1).AddSeconds(5).AddMilliseconds(p + 1), 1_024));
            largeBytes += 1_024;
        }
        Expect(largeBytes > oldHeadBudget + oldTailBudget + 40 * 1024,
            $"Expected >550 KiB fixture, got {largeBytes}.");

        await File.WriteAllTextAsync(pathLarge, string.Join("\n", largeLines) + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(pathLarge, metaLarge, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathLarge, tokLarge0, false, false, "live_exact", tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(pathLarge, midModelLine, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(pathLarge, tokLarge1, false, false, "live_exact", tokenOrdinal: 1);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathLarge,
            largeBytes,
            largeBytes,
            new FileInfo(pathLarge).LastWriteTimeUtc,
            null,
            t0.AddMinutes(1).AddSeconds(10))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // Evict both files, append new token lines, and verify exact deltas (+550 and +600) + restored mid-file model.
        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(ingestor) == 2 && GetResidentStateCount(ingestor) == 0,
            "Expected both large/512KiB-64B boundary states to evict.");

        var tAfter = clock.GetUtcNow();
        var tok512_2 = TokenLine(tAfter.AddSeconds(1), total: 4_750, last: 550);
        await File.AppendAllTextAsync(path512, tok512_2 + "\n", new UTF8Encoding(false));
        var res512 = await ingestor.IngestCodexLineAsync(path512, tok512_2, false, false, "live_exact", tokenOrdinal: 2);
        Expect(res512.Error is null && res512.Persisted, $"512KiB-64B resurrected append failed: {res512}.");
        var rows512 = await ReadTokenSampleRowsAsync(dbPath, sid512);
        Expect(
            rows512.Count == 3 && rows512[2].Contains("|4750|550|0|550|0|", StringComparison.Ordinal),
            $"512KiB-64B resurrection dropped straddling 4,200 line (expected +550, NOT +3,750): {string.Join(" ; ", rows512)}");

        var tokLarge2 = TokenLine(tAfter.AddSeconds(2), total: 7_900, last: 600);
        await File.AppendAllTextAsync(pathLarge, tokLarge2 + "\n", new UTF8Encoding(false));
        var resLarge = await ingestor.IngestCodexLineAsync(pathLarge, tokLarge2, false, false, "live_exact", tokenOrdinal: 2);
        Expect(resLarge.Error is null && resLarge.Persisted, $">512KiB out-of-tail-window resurrected append failed: {resLarge}.");
        var rowsLarge = await ReadTokenSampleRowsAsync(dbPath, sidLarge);
        Expect(
            rowsLarge.Count == 3 && rowsLarge[2].Contains("|7900|600|0|600|0|", StringComparison.Ordinal),
            $">512KiB anchor outside 256KiB tail window produced wrong delta (expected +600, NOT +6,900): {string.Join(" ; ", rowsLarge)}");
        var sessionLarge = await ReadSessionSummaryAsync(dbPath, sidLarge);
        Expect(
            sessionLarge.Contains("|/synth/boundary/large-outside-tail|gpt-5-mid-window|", StringComparison.Ordinal),
            $"Mid-file model or project was lost during >512KiB streaming reconstruction: {sessionLarge}");

        // Also verify the exact 512 KiB - 64 B counterexample end-to-end through CodexCollector's
        // incomplete_tail production path (matching PRE-REVIEW §1 online entry).
        var col512Dir = Path.Combine(root, "boundary-512-collector");
        Directory.CreateDirectory(col512Dir);
        var col512Db = Path.Combine(root, "boundary-512-collector.db");
        var col512Repo = new TelemetryRepository(col512Db);
        await col512Repo.InitializeAsync();
        var col512Clock = new MutableTimeProvider(t0);
        var col512Ingestor = CreateConfigurableIngestor(
            new CodexEventParser(), col512Repo, col512Clock,
            TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), 128);
        var col512Sid = "66000000-0000-0000-0005-000000000055";
        var col512Path = Path.Combine(col512Dir, $"rollout-2026-12-22T09-00-00-{col512Sid}.jsonl");
        var col512Tok2 = TokenLine(t0.AddMinutes(32), total: 4_750, last: 550);
        var col512Prefix = string.Join("\n", lines512.Select((l, i) => i == 0 ? MetaLine(col512Sid, t0, "/synth/boundary/col-512") : l)) + "\n";
        // Adjust padding line 1 so total confirmed prefix before partial tail stays exact 524,224 bytes if meta length differed.
        var metaDelta = Encoding.UTF8.GetByteCount(col512Prefix) - targetTotal512Minus64;
        if (metaDelta != 0)
        {
            var colLines = lines512.ToList();
            colLines[0] = MetaLine(col512Sid, t0, "/synth/boundary/col-512");
            colLines[2] = FixedBytePaddingLine(t0.AddMilliseconds(1), 1_024 - metaDelta);
            col512Prefix = string.Join("\n", colLines) + "\n";
        }
        Expect(Encoding.UTF8.GetByteCount(col512Prefix) == targetTotal512Minus64,
            $"Expected collector 512KiB-64B prefix of 524,224 bytes, got {Encoding.UTF8.GetByteCount(col512Prefix)}.");
        await File.WriteAllTextAsync(col512Path, col512Prefix + col512Tok2[..18], new UTF8Encoding(false));

        await using (var col512 = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = col512Dir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            col512Ingestor,
            col512Repo))
        {
            await col512.StartAsync();
            await col512.ColdIndexCompletion;
            var col512Cp = await col512Repo.GetCheckpointAsync(col512Path);
            Expect(
                col512Cp is not null
                && col512Cp.ByteOffset == targetTotal512Minus64
                && col512Cp.PendingReason == "incomplete_tail",
                $"Expected incomplete_tail checkpoint at 524,224, got {col512Cp}.");

            col512Clock.Advance(TimeSpan.FromMinutes(31));
            Expect(InvokeEvictColdStates(col512Ingestor) == 1, "Expected collector 512KiB-64B state to evict.");

            await File.AppendAllTextAsync(col512Path, col512Tok2[18..] + "\n", new UTF8Encoding(false));
            await col512.ReconcileAsync();
        }
        var col512Rows = await ReadTokenSampleRowsAsync(col512Db, col512Sid);
        Expect(
            col512Rows.Any(static r => r.Contains("|4750|550|0|550|0|", StringComparison.Ordinal)),
            $"CodexCollector 512KiB-64B incomplete_tail completion produced wrong delta (expected +550, NOT +3,750): {string.Join(" ; ", col512Rows)}");

        // 3) Micro-boundary checks on ReadCompleteLinesBeforeOffsetAsync:
        //    confirmedOffset == 0, unterminated trailing JSON without LF, CRLF across 64 KiB chunk boundary,
        //    and REAL file truncation (FileStream.SetLength shorter than confirmedOffset).
        var microPath = Path.Combine(sessionsDir, "micro-streaming-boundary.jsonl");
        const string noLfTailContent = "{\"id\":0}\r\n{\"id\":1}\n{\"id\":2}";
        await File.WriteAllTextAsync(microPath, noLfTailContent, new UTF8Encoding(false));

        var zeroBoundary = await InvokeReadCompleteLinesBeforeOffsetAsync(microPath, endOffset: 0, strictBoundary: true);
        Expect(zeroBoundary.Count == 0,
            $"endOffset == 0 must replay 0 lines rather than reading EOF, got {zeroBoundary.Count}.");

        var noLfResult = await InvokeReadCompleteLinesBeforeOffsetAsync(
            microPath,
            endOffset: Encoding.UTF8.GetByteCount(noLfTailContent),
            strictBoundary: true);
        Expect(
            noLfResult.SequenceEqual(["{\"id\":0}", "{\"id\":1}"]),
            $"Unterminated trailing line without LF was wrongly submitted: [{string.Join(", ", noLfResult)}]");

        // CRLF split right across the 64 KiB (65,536 B) chunk boundary: '\r' at byte 65,535, '\n' at byte 65,536.
        var crlfChunkPath = Path.Combine(sessionsDir, "crlf-64k-split.jsonl");
        var crlfPrefix = "{\"pad\":\"" + new string('a', 65_535 - "{\"pad\":\"".Length - "\"}".Length) + "\"}";
        Expect(Encoding.UTF8.GetByteCount(crlfPrefix) == 65_535,
            $"Expected 65,535-byte CRLF prefix, got {Encoding.UTF8.GetByteCount(crlfPrefix)}.");
        var crlfBody = crlfPrefix + "\r\n{\"after\":true}\n";
        var crlfBytes = Encoding.UTF8.GetBytes(crlfBody);
        Expect(crlfBytes[65_535] == (byte)'\r' && crlfBytes[65_536] == (byte)'\n',
            $"Expected CR@65535 and LF@65536, got {crlfBytes[65_535]} and {crlfBytes[65_536]}.");
        await File.WriteAllBytesAsync(crlfChunkPath, crlfBytes);
        var crlfLines = await InvokeReadCompleteLinesBeforeOffsetAsync(crlfChunkPath, crlfBytes.Length, strictBoundary: true);
        Expect(
            crlfLines.Count == 2 && crlfLines[0] == crlfPrefix && crlfLines[1] == "{\"after\":true}",
            "CRLF split across 64 KiB chunk boundary was corrupted.");

        // Real file truncation via FileStream.SetLength shorter than confirmed checkpoint offset.
        // Use an independent repository/ingestor fixture so path512/pathLarge still resident in
        // the earlier ingestor cannot inflate the eviction count above 1.
        var truncDbPath = Path.Combine(root, "boundary-trunc.db");
        var truncRepo = new TelemetryRepository(truncDbPath);
        await truncRepo.InitializeAsync();
        var truncClock = new MutableTimeProvider(t0.AddMinutes(20));
        var truncIngestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            truncRepo,
            truncClock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        var truncSid = "66000000-0000-0000-0005-000000000003";
        var truncPath = Path.Combine(sessionsDir, $"rollout-2026-12-22T09-02-00-{truncSid}.jsonl");
        var truncMeta = MetaLine(truncSid, t0.AddMinutes(2), "/synth/boundary/truncated");
        var truncTok0 = TokenLine(t0.AddMinutes(2).AddSeconds(1), total: 1_000, last: 1_000);
        await File.WriteAllTextAsync(truncPath, truncMeta + "\n" + truncTok0 + "\n", new UTF8Encoding(false));
        await truncIngestor.IngestCodexLineAsync(truncPath, truncMeta, false, false, "live_exact");
        await truncIngestor.IngestCodexLineAsync(truncPath, truncTok0, false, false, "live_exact", tokenOrdinal: 0);
        var originalTruncLength = new FileInfo(truncPath).Length;
        await truncRepo.UpsertCheckpointAsync(new CollectorCheckpoint(
            truncPath,
            originalTruncLength,
            originalTruncLength,
            new FileInfo(truncPath).LastWriteTimeUtc,
            null,
            t0.AddMinutes(2).AddSeconds(2))
        {
            NextTokenOrdinal = 1,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        truncClock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(truncIngestor) == 1
               && GetResidentStateCount(truncIngestor) == 0,
            "Expected truncation fixture state to evict.");

        // Actually truncate the file on disk to 30 bytes (shorter than originalTruncLength).
        using (var fs = new FileStream(truncPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            fs.SetLength(30);
        }

        var helperThrewOnTrunc = false;
        try
        {
            _ = await InvokeReadCompleteLinesBeforeOffsetAsync(truncPath, originalTruncLength, strictBoundary: true);
        }
        catch (IOException)
        {
            helperThrewOnTrunc = true;
        }
        Expect(helperThrewOnTrunc, "ReadCompleteLinesBeforeOffsetAsync did not fail closed on a truncated file.");

        var ingestThrewOnTrunc = false;
        try
        {
            await truncIngestor.IngestCodexLineAsync(
                truncPath,
                TokenLine(truncClock.GetUtcNow().AddSeconds(1), total: 1_200, last: 200),
                false,
                false,
                "live_exact",
                tokenOrdinal: 1);
        }
        catch (IOException)
        {
            ingestThrewOnTrunc = true;
        }
        Expect(ingestThrewOnTrunc && !truncIngestor.HasTokenAnchor(truncPath),
            "Reconstruction did not abandon recovery on a real truncated file.");

        Console.WriteLine(
            "  [R46-P6 Test5] streaming prefix boundary checks passed (512KiB-64B, >512KiB outside tail, 0-offset, no-LF tail, 64KiB CRLF split, real truncation)");
    }

    private static async Task VerifyOutOfOrderIdenticalAndNonTokenFirstLineEquivalenceAsync(string root)
    {
        // 1) Completed checkpoint (PendingReason == null) with out-of-order 100@10 / 200@12 / 150@11:
        //    Verify BOTH same-process eviction AND brand-new restarted collector match never-evicted control (+20, NOT +70!).
        var oooEvictDir = Path.Combine(root, "ooo-evict");
        var oooCtrlDir = Path.Combine(root, "ooo-ctrl");
        Directory.CreateDirectory(oooEvictDir);
        Directory.CreateDirectory(oooCtrlDir);
        var oooEvictDb = Path.Combine(root, "ooo-evict.db");
        var oooCtrlDb = Path.Combine(root, "ooo-ctrl.db");
        var oooEvictRepo = new TelemetryRepository(oooEvictDb);
        var oooCtrlRepo = new TelemetryRepository(oooCtrlDb);
        await oooEvictRepo.InitializeAsync();
        await oooCtrlRepo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        var tBase = clock.GetUtcNow();
        const string sidOoo = "66000000-0000-0000-0008-000000000001";
        var fileOoo = $"rollout-2026-12-22T10-00-00-{sidOoo}.jsonl";
        var pathOooEvict = Path.Combine(oooEvictDir, fileOoo);
        var pathOooCtrl = Path.Combine(oooCtrlDir, fileOoo);
        var oooInitial = MetaLine(sidOoo, tBase, "/synth/ooo") + "\n"
            + TokenLine(tBase.AddSeconds(10), total: 100, last: 100) + "\n"
            + TokenLine(tBase.AddSeconds(12), total: 200, last: 100) + "\n"
            + TokenLine(tBase.AddSeconds(11), total: 150, last: 50) + "\n";
        await File.WriteAllTextAsync(pathOooEvict, oooInitial, new UTF8Encoding(false));
        await File.WriteAllTextAsync(pathOooCtrl, oooInitial, new UTF8Encoding(false));

        var evictIngestor = CreateConfigurableIngestor(
            new CodexEventParser(), oooEvictRepo, clock,
            TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), 128);
        var ctrlIngestor = new TelemetryIngestor(new CodexEventParser(), oooCtrlRepo);

        await using (var evictCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = oooEvictDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            evictIngestor,
            oooEvictRepo))
        await using (var ctrlCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = oooCtrlDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            ctrlIngestor,
            oooCtrlRepo))
        {
            await evictCollector.StartAsync();
            await evictCollector.ColdIndexCompletion;
            await ctrlCollector.StartAsync();
            await ctrlCollector.ColdIndexCompletion;

            // Evict the completed checkpoint on evictCollector ONLY.
            clock.Advance(TimeSpan.FromMinutes(31));
            Expect(InvokeEvictColdStates(evictIngestor) == 1, "Expected completed out-of-order source to evict.");

            var append220 = TokenLine(tBase.AddSeconds(13), total: 220, last: 20) + "\n";
            await File.AppendAllTextAsync(pathOooEvict, append220, new UTF8Encoding(false));
            await File.AppendAllTextAsync(pathOooCtrl, append220, new UTF8Encoding(false));
            await evictCollector.ReconcileAsync();
            await ctrlCollector.ReconcileAsync();
        }

        var oooEvictRows = await ReadTokenSampleRowsAsync(oooEvictDb, sidOoo);
        var oooCtrlRows = await ReadTokenSampleRowsAsync(oooCtrlDb, sidOoo);
        Expect(
            oooEvictRows.SequenceEqual(oooCtrlRows)
            && oooEvictRows.Any(static r => r.Contains("|220|20|0|20|0|", StringComparison.Ordinal)),
            $"Out-of-order 100@10/200@12/150@11 + 220@13 diverged after eviction (expected +20, NOT +70):\n  evict={string.Join(" ; ", oooEvictRows)}\n  ctrl={string.Join(" ; ", oooCtrlRows)}");

        // Also verify a brand-new restarted collector (IsPendingResurrection == false) on 100@10/200@12/150@11 + 220@13.
        var restartDir = Path.Combine(root, "ooo-restart");
        Directory.CreateDirectory(restartDir);
        var restartDb = Path.Combine(root, "ooo-restart.db");
        var restartRepo = new TelemetryRepository(restartDb);
        await restartRepo.InitializeAsync();
        var restartPath = Path.Combine(restartDir, fileOoo);
        await File.WriteAllTextAsync(restartPath, oooInitial, new UTF8Encoding(false));
        await using (var initial = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = restartDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            new TelemetryIngestor(new CodexEventParser(), restartRepo),
            restartRepo))
        {
            await initial.StartAsync();
            await initial.ColdIndexCompletion;
        }
        await using (var restarted = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = restartDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => false
            },
            new TelemetryIngestor(new CodexEventParser(), restartRepo),
            restartRepo))
        {
            await restarted.StartAsync();
            await File.AppendAllTextAsync(restartPath, TokenLine(tBase.AddSeconds(13), total: 220, last: 20) + "\n", new UTF8Encoding(false));
            await restarted.ReconcileAsync();
        }
        var restartRows = await ReadTokenSampleRowsAsync(restartDb, sidOoo);
        Expect(
            restartRows.SequenceEqual(oooCtrlRows),
            $"Restarted collector cold-start seeding diverged on out-of-order 100@10/200@12/150@11:\n  restart={string.Join(" ; ", restartRows)}\n  ctrl={string.Join(" ; ", oooCtrlRows)}");

        // 2) Evicted 100@10, 200@12 -> late arrival 150@11 -> then 220@13:
        //    150@11 must be baseline and MUST NOT lower anchor from 200@12; 220@13 must bill +20.
        var lateDir = Path.Combine(root, "late-sessions");
        Directory.CreateDirectory(lateDir);
        var lateDb = Path.Combine(root, "late.db");
        var lateRepo = new TelemetryRepository(lateDb);
        await lateRepo.InitializeAsync();
        var lateIngestor = CreateConfigurableIngestor(
            new CodexEventParser(), lateRepo, clock,
            TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), 128);
        const string sidLate = "66000000-0000-0000-0008-000000000002";
        var pathLate = Path.Combine(lateDir, $"rollout-2026-12-22T10-05-00-{sidLate}.jsonl");
        var metaLate = MetaLine(sidLate, tBase, "/synth/late");
        var tokLate100 = TokenLine(tBase.AddSeconds(10), total: 100, last: 100);
        var tokLate200 = TokenLine(tBase.AddSeconds(12), total: 200, last: 100);
        await File.WriteAllTextAsync(pathLate, metaLate + "\n" + tokLate100 + "\n" + tokLate200 + "\n", new UTF8Encoding(false));
        await lateIngestor.IngestCodexLineAsync(pathLate, metaLate, false, false, "live_exact");
        await lateIngestor.IngestCodexLineAsync(pathLate, tokLate100, false, false, "live_exact", tokenOrdinal: 0);
        await lateIngestor.IngestCodexLineAsync(pathLate, tokLate200, false, false, "live_exact", tokenOrdinal: 1);
        await lateRepo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathLate, new FileInfo(pathLate).Length, new FileInfo(pathLate).Length,
            new FileInfo(pathLate).LastWriteTimeUtc, null, tBase.AddSeconds(13))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(lateIngestor) == 1, "Expected late-event fixture to evict.");

        var tokLate150 = TokenLine(tBase.AddSeconds(11), total: 150, last: 50);
        var tokLate220 = TokenLine(tBase.AddSeconds(13), total: 220, last: 20);
        await File.AppendAllTextAsync(pathLate, tokLate150 + "\n" + tokLate220 + "\n", new UTF8Encoding(false));
        await lateIngestor.IngestCodexLineAsync(pathLate, tokLate150, false, false, "live_exact", tokenOrdinal: 2);
        await lateIngestor.IngestCodexLineAsync(pathLate, tokLate220, false, false, "live_exact", tokenOrdinal: 3);
        var lateRows = await ReadTokenSampleRowsAsync(lateDb, sidLate);
        Expect(
            lateRows.Count == 4
            && lateRows.Any(static r => r.Contains("|150|-1|-1|-1|1|", StringComparison.Ordinal))
            && lateRows.Any(static r => r.Contains("|220|20|0|20|0|", StringComparison.Ordinal)),
            $"Late 150@11 lowered anchor or billed bogus +50 after eviction: {string.Join(" ; ", lateRows)}");

        // 3) Identical-text historical line before confirmedOffset must NOT stop reconstruction early.
        const string sidSame = "66000000-0000-0000-0008-000000000003";
        var pathSame = Path.Combine(lateDir, $"rollout-2026-12-22T10-06-00-{sidSame}.jsonl");
        var metaSame = MetaLine(sidSame, tBase, "/synth/same-line");
        var repeatedLine = TurnContextLine(tBase.AddSeconds(1), "gpt-5-same");
        var tokSame0 = TokenLine(tBase.AddSeconds(2), total: 1_000, last: 1_000);
        var tokSame1 = TokenLine(tBase.AddSeconds(3), total: 4_200, last: 3_200);
        await File.WriteAllTextAsync(
            pathSame,
            metaSame + "\n" + repeatedLine + "\n" + tokSame0 + "\n" + tokSame1 + "\n",
            new UTF8Encoding(false));
        await lateIngestor.IngestCodexLineAsync(pathSame, metaSame, false, false, "live_exact");
        await lateIngestor.IngestCodexLineAsync(pathSame, repeatedLine, false, false, "live_exact");
        await lateIngestor.IngestCodexLineAsync(pathSame, tokSame0, false, false, "live_exact", tokenOrdinal: 0);
        await lateIngestor.IngestCodexLineAsync(pathSame, tokSame1, false, false, "live_exact", tokenOrdinal: 1);
        await lateRepo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathSame, new FileInfo(pathSame).Length, new FileInfo(pathSame).Length,
            new FileInfo(pathSame).LastWriteTimeUtc, "incomplete_tail", tBase.AddSeconds(4))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        clock.Advance(TimeSpan.FromMinutes(31));
        _ = InvokeEvictColdStates(lateIngestor);

        var tokSame2 = TokenLine(tBase.AddSeconds(5), total: 4_750, last: 550);
        await File.AppendAllTextAsync(pathSame, repeatedLine + "\n" + tokSame2 + "\n", new UTF8Encoding(false));
        // Incoming line has EXACT same text as line 2 of the confirmed prefix.
        await lateIngestor.IngestCodexLineAsync(pathSame, repeatedLine, false, false, "live_exact");
        await lateIngestor.IngestCodexLineAsync(pathSame, tokSame2, false, false, "live_exact", tokenOrdinal: 2);
        var sameRows = await ReadTokenSampleRowsAsync(lateDb, sidSame);
        Expect(
            sameRows.Count == 3 && sameRows[2].Contains("|4750|550|0|550|0|", StringComparison.Ordinal),
            $"Identical-text historical line truncated prefix reconstruction early: {string.Join(" ; ", sameRows)}");

        // 4) First incoming line after eviction on incomplete_tail is quota-only (info:null) OR session_meta:
        //    Must NOT consume/skip the unrecovered token anchor; following 120 must bill +20 (via CodexCollector!).
        await VerifyNonTokenFirstLineAfterEvictionAsync(root, firstLineKind: "quota_only");
        await VerifyNonTokenFirstLineAfterEvictionAsync(root, firstLineKind: "session_meta");

        // 5) Cold restart with a 300 KiB non-token gap between 200@12 and 150@11:
        //    within the existing 8 MiB tail budget every token candidate must be replayed
        //    in file order so 200@12 stays the anchor and 220@13 bills exactly +20 (not +70).
        var oooGapDir = Path.Combine(root, "ooo-gap-restart");
        Directory.CreateDirectory(oooGapDir);
        var oooGapDb = Path.Combine(root, "ooo-gap-restart.db");
        var oooGapRepo = new TelemetryRepository(oooGapDb);
        await oooGapRepo.InitializeAsync();
        var gapPath = Path.Combine(oooGapDir, fileOoo);
        var gapBuilder = new StringBuilder();
        gapBuilder.Append(MetaLine(sidOoo, tBase, "/synth/ooo-gap")).Append('\n');
        gapBuilder.Append(TokenLine(tBase.AddSeconds(10), total: 100, last: 100)).Append('\n');
        gapBuilder.Append(TokenLine(tBase.AddSeconds(12), total: 200, last: 100)).Append('\n');
        for (var p = 0; p < 300; p++)
        {
            gapBuilder.Append(FixedBytePaddingLine(
                tBase.AddSeconds(12).AddMilliseconds(p + 1), 1_024)).Append('\n');
        }
        gapBuilder.Append(TokenLine(tBase.AddSeconds(11), total: 150, last: 50)).Append('\n');
        await File.WriteAllTextAsync(gapPath, gapBuilder.ToString(), new UTF8Encoding(false));
        await using (var gapInitial = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = oooGapDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            new TelemetryIngestor(new CodexEventParser(), oooGapRepo),
            oooGapRepo))
        {
            await gapInitial.StartAsync();
            await gapInitial.ColdIndexCompletion;
        }
        await using (var gapRestarted = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = oooGapDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => false
            },
            new TelemetryIngestor(new CodexEventParser(), oooGapRepo),
            oooGapRepo))
        {
            await gapRestarted.StartAsync();
            await File.AppendAllTextAsync(
                gapPath,
                TokenLine(tBase.AddSeconds(13), total: 220, last: 20) + "\n",
                new UTF8Encoding(false));
            await gapRestarted.ReconcileAsync();
        }
        var gapRows = await ReadTokenSampleRowsAsync(oooGapDb, sidOoo);
        Expect(
            gapRows.SequenceEqual(oooCtrlRows)
            && gapRows.Any(static r => r.Contains("|220|20|0|20|0|", StringComparison.Ordinal)),
            $"Cold restart across 300 KiB out-of-order gap diverged (expected +20, NOT +70):\n  gap={string.Join(" ; ", gapRows)}\n  ctrl={string.Join(" ; ", oooCtrlRows)}");

        Console.WriteLine(
            "  [R46-P6 Test5] out-of-order (100@10/200@12/150@11), 300KiB gap cold restart, identical-text line, quota-only & session_meta first-line equivalence passed");
    }

    private static async Task VerifyNonTokenFirstLineAfterEvictionAsync(string root, string firstLineKind)
    {
        var evictDir = Path.Combine(root, $"firstline-{firstLineKind}-evict");
        var ctrlDir = Path.Combine(root, $"firstline-{firstLineKind}-ctrl");
        Directory.CreateDirectory(evictDir);
        Directory.CreateDirectory(ctrlDir);
        var evictDb = Path.Combine(root, $"firstline-{firstLineKind}-evict.db");
        var ctrlDb = Path.Combine(root, $"firstline-{firstLineKind}-ctrl.db");
        var evictRepo = new TelemetryRepository(evictDb);
        var ctrlRepo = new TelemetryRepository(ctrlDb);
        await evictRepo.InitializeAsync();
        await ctrlRepo.InitializeAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.Zero));
        var t0 = clock.GetUtcNow();
        var sid = firstLineKind == "quota_only"
            ? "66000000-0000-0000-0008-000000000010"
            : "66000000-0000-0000-0008-000000000011";
        var name = $"rollout-2026-12-22T11-00-00-{sid}.jsonl";
        var evictPath = Path.Combine(evictDir, name);
        var ctrlPath = Path.Combine(ctrlDir, name);

        var firstAppendedLine = firstLineKind == "quota_only"
            ? QuotaOnlyTokenLine(t0.AddSeconds(5))
            : MetaLine(sid, t0.AddSeconds(5), $"/synth/firstline/{firstLineKind}");
        var initialBody = MetaLine(sid, t0, $"/synth/firstline/{firstLineKind}") + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n"
            + firstAppendedLine[..18];
        await File.WriteAllTextAsync(evictPath, initialBody, new UTF8Encoding(false));
        await File.WriteAllTextAsync(ctrlPath, initialBody, new UTF8Encoding(false));

        var evictIngestor = CreateConfigurableIngestor(
            new CodexEventParser(), evictRepo, clock,
            TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), 128);
        var ctrlIngestor = new TelemetryIngestor(new CodexEventParser(), ctrlRepo);

        await using var evictCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = evictDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            evictIngestor,
            evictRepo);
        await using var ctrlCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = ctrlDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            ctrlIngestor,
            ctrlRepo);

        await evictCollector.StartAsync();
        await evictCollector.ColdIndexCompletion;
        await ctrlCollector.StartAsync();
        await ctrlCollector.ColdIndexCompletion;

        Expect((await evictRepo.GetCheckpointAsync(evictPath))?.PendingReason == "incomplete_tail",
            $"Expected incomplete_tail checkpoint for {firstLineKind} test.");

        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(evictIngestor) == 1,
            $"Expected incomplete_tail source for {firstLineKind} test to evict.");

        var completion = firstAppendedLine[18..] + "\n"
            + TokenLine(t0.AddSeconds(10), total: 120, last: 20) + "\n";
        await File.AppendAllTextAsync(evictPath, completion, new UTF8Encoding(false));
        await File.AppendAllTextAsync(ctrlPath, completion, new UTF8Encoding(false));

        await evictCollector.ReconcileAsync();
        await ctrlCollector.ReconcileAsync();

        var evictRows = await ReadTokenSampleRowsAsync(evictDb, sid);
        var ctrlRows = await ReadTokenSampleRowsAsync(ctrlDb, sid);
        Expect(
            evictRows.SequenceEqual(ctrlRows)
            && evictRows.Count == 2
            && evictRows[1].Contains("|120|20|0|20|0|", StringComparison.Ordinal),
            $"First line '{firstLineKind}' consumed/skipped unrecovered token anchor (expected +20):\n  evict={string.Join(" ; ", evictRows)}\n  ctrl={string.Join(" ; ", ctrlRows)}");
    }

    private static async Task VerifyFailedRetryUnfinishedForkNotPromotedAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "fork-retry-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "fork-retry.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        var t0 = clock.GetUtcNow();
        const string parentId = "66000000-0000-0000-0009-000000000001";
        const string childId = "66000000-0000-0000-0009-000000000002";
        var parentPath = Path.Combine(sessionsDir, $"rollout-2026-12-22T12-00-00-{parentId}.jsonl");
        var childPath = Path.Combine(sessionsDir, $"rollout-2026-12-22T12-01-00-{childId}.jsonl");
        await File.WriteAllTextAsync(
            parentPath,
            MetaLine(parentId, t0, "/synth/fork-retry/parent") + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n"
            + TokenLine(t0.AddSeconds(2), total: 200, last: 100) + "\n",
            new UTF8Encoding(false));

        var failOnce = 0;
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true,
                AfterReadBeforeContinuityProofAsync = (source, _, _, _) =>
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(source, childPath)
                        && Interlocked.Exchange(ref failOnce, 0) == 1)
                    {
                        throw new IOException("transient unfinished fork publish failure");
                    }

                    return Task.CompletedTask;
                }
            },
            ingestor,
            repo);

        await collector.StartAsync();
        await collector.ColdIndexCompletion;
        var childMeta = ForkMetaLine(childId, parentId, t0.AddSeconds(10), "/synth/fork-retry/parent");
        var copied100 = TokenLine(t0.AddSeconds(11), total: 100, last: 100);
        var copied200 = TokenLine(t0.AddSeconds(12), total: 200, last: 100);
        await File.WriteAllTextAsync(
            childPath,
            childMeta + "\n" + copied100 + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();
        var childCpBefore = await repo.GetCheckpointAsync(childPath);
        Expect(
            childCpBefore is not null
            && childCpBefore.PendingReason is null
            && childCpBefore.ByteOffset == new FileInfo(childPath).Length,
            $"Expected completed quiet-EOF unfinished fork checkpoint before append, got {childCpBefore}.");
        Expect(
            (await ReadTokenSampleRowsAsync(dbPath, childId)).Count == 0,
            "Quiet-EOF unfinished fork unexpectedly emitted copied baseline tokens.");

        await File.AppendAllTextAsync(childPath, copied200 + "\n", new UTF8Encoding(false));
        Volatile.Write(ref failOnce, 1);
        await collector.ReconcileAsync();
        Expect(Volatile.Read(ref failOnce) == 0, "Expected transient unfinished fork hook to fire.");
        Expect(
            await repo.GetCheckpointAsync(childPath) == childCpBefore,
            "Transient unfinished fork failure unexpectedly advanced its durable checkpoint.");
        Expect(
            (await ReadTokenSampleRowsAsync(dbPath, childId)).Count == 0,
            "Failed unfinished fork attempt leaked copied token rows before retry.");

        await collector.ReconcileAsync();
        var childCpAfter = await repo.GetCheckpointAsync(childPath);
        Expect(
            childCpAfter is not null
            && childCpAfter.PendingReason is null
            && childCpAfter.ByteOffset == new FileInfo(childPath).Length,
            $"Retry did not advance the child fork checkpoint to copied parent 200, got {childCpAfter}.");
        var rowsAfterCopied200 = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            rowsAfterCopied200.Count == 0,
            $"Retry promoted an unfinished fork and billed copied parent 200 (+100): {string.Join(" ; ", rowsAfterCopied200)}");

        await File.AppendAllTextAsync(
            childPath,
            TokenLine(t0.AddSeconds(13), total: 260, last: 60) + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();
        var rowsAfterTurn = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            rowsAfterTurn.Count == 1
            && rowsAfterTurn[0].Contains("|260|60|0|60|0|", StringComparison.Ordinal),
            $"After unfinished fork retry, child-local 260 did not bill exact +60: {string.Join(" ; ", rowsAfterTurn)}");
    }

    private static async Task VerifyLateCanonicalForkMetadataTransientRetryAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "late-fork-meta-retry-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "late-fork-meta-retry.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 40, 0, TimeSpan.Zero));
        var t0 = clock.GetUtcNow();
        const string parentId = "66000000-0000-0000-000d-000000000001";
        const string childId = "66000000-0000-0000-000d-000000000002";
        const string cwd = "/synth/fork-late-retry";
        var parentPath = Path.Combine(sessionsDir, $"rollout-2026-12-22T12-40-00-{parentId}.jsonl");
        var childPath = Path.Combine(sessionsDir, $"rollout-2026-12-22T12-41-00-{childId}.jsonl");
        await File.WriteAllTextAsync(
            parentPath,
            MetaLine(parentId, t0, cwd) + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n"
            + TokenLine(t0.AddSeconds(2), total: 150, last: 50) + "\n"
            + TokenLine(t0.AddSeconds(3), total: 200, last: 50) + "\n",
            new UTF8Encoding(false));
        var failOnce = 0;
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true,
                AfterReadBeforeContinuityProofAsync = (source, _, _, _) =>
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(source, childPath)
                        && Interlocked.Exchange(ref failOnce, 0) == 1)
                    {
                        throw new IOException("transient late canonical fork publish failure");
                    }

                    return Task.CompletedTask;
                }
            },
            ingestor,
            repo);
        await collector.StartAsync();
        await collector.ColdIndexCompletion;
        var parentCheckpoint = await repo.GetCheckpointAsync(parentPath);
        Expect(
            parentCheckpoint is not null && parentCheckpoint.PendingReason is null,
            $"Parent fixture was not indexed before the late child metadata case: {parentCheckpoint}.");

        await File.WriteAllTextAsync(childPath, string.Empty, new UTF8Encoding(false));
        await collector.ReconcileAsync();
        var copiedParentMeta = MetaLine(parentId, t0.AddSeconds(4), cwd);
        var copied100 = TokenLine(t0.AddSeconds(5), total: 100, last: 100);
        var copied150 = TokenLine(t0.AddSeconds(6), total: 150, last: 50);
        await File.AppendAllTextAsync(
            childPath,
            copiedParentMeta + "\n" + copied100 + "\n" + copied150 + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();
        Expect(
            (await ReadTokenSampleRowsAsync(dbPath, childId)).Count == 0,
            "Pre-canonical copied prefix leaked child token rows.");

        var childMeta = ForkMetaLine(childId, parentId, t0.AddSeconds(10), cwd);
        await File.AppendAllTextAsync(childPath, childMeta + "\n", new UTF8Encoding(false));
        await collector.ReconcileAsync();
        var childCheckpointBefore200 = await repo.GetCheckpointAsync(childPath);
        Expect(
            childCheckpointBefore200 is not null
            && childCheckpointBefore200.PendingReason is null
            && childCheckpointBefore200.ByteOffset == new FileInfo(childPath).Length
            && (await ReadTokenSampleRowsAsync(dbPath, childId)).Count == 0,
            $"Late canonical child metadata did not commit provisionally: {childCheckpointBefore200}.");

        var copied200 = TokenLine(t0.AddSeconds(11), total: 200, last: 50);
        await File.AppendAllTextAsync(childPath, copied200 + "\n", new UTF8Encoding(false));
        Volatile.Write(ref failOnce, 1);
        await collector.ReconcileAsync();
        Expect(
            Volatile.Read(ref failOnce) == 0,
            "Expected transient late-fork metadata hook to fire.");
        Expect(
            await repo.GetCheckpointAsync(childPath) == childCheckpointBefore200,
            "Transient late-fork metadata failure unexpectedly advanced its checkpoint.");
        Expect(
            (await ReadTokenSampleRowsAsync(dbPath, childId)).Count == 0,
            "Failed late-fork metadata attempt leaked copied 200 before retry.");

        await collector.ReconcileAsync();
        var childCheckpointAfter200 = await repo.GetCheckpointAsync(childPath);
        Expect(
            childCheckpointAfter200 is not null
            && childCheckpointAfter200.PendingReason is null
            && childCheckpointAfter200.ByteOffset == new FileInfo(childPath).Length,
            $"Retry did not advance past copied 200: {childCheckpointAfter200}.");
        var childRowsAfter200 = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            childRowsAfter200.Count == 0,
            $"Retry promoted an unfinished fork and billed copied 200: {string.Join(" ; ", childRowsAfter200)}");

        await File.AppendAllTextAsync(
            childPath,
            TokenLine(t0.AddSeconds(15), total: 300, last: 100) + "\n",
            new UTF8Encoding(false));
        await collector.ReconcileAsync();
        var childRowsAfter300 = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            childRowsAfter300.Count == 1
            && childRowsAfter300[0].Contains("|300|100|0|100|0|", StringComparison.Ordinal),
            $"Late canonical fork 300 did not bill exact +100: {string.Join(" ; ", childRowsAfter300)}");
    }

    private static async Task VerifyCompletedForkEvictedIncompleteTailTransientRetryAsync(string root)
    {
        // Schema v4 child rollout with NO parent file on disk:
        // bill 300 (+100) -> append half-line 400 -> reconcile incomplete_tail ->
        // evict completed fork -> complete 400 -> inject transient IOException before commit ->
        // retry must keep the committed fork-prefix completion fact and bill 400 ONCE (+100).
        var sessionsDir = Path.Combine(root, "completed-fork-evict-retry-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "completed-fork-evict-retry.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 50, 0, TimeSpan.Zero));
        var t0 = clock.GetUtcNow();
        const string parentId = "66000000-0000-0000-000e-000000000001";
        const string childId = "66000000-0000-0000-000e-000000000002";
        const string cwd = "/synth/fork-completed-evict-retry";
        var childPath = Path.GetFullPath(
            Path.Combine(sessionsDir, $"rollout-2026-12-22T12-50-00-{childId}.jsonl"));
        var initialContent =
            MetaLine(parentId, t0, cwd) + "\n"
            + TokenLine(t0.AddSeconds(1), total: 100, last: 100) + "\n"
            + TokenLine(t0.AddSeconds(2), total: 200, last: 100) + "\n"
            + ForkMetaLine(childId, parentId, t0.AddSeconds(3), cwd) + "\n"
            + TokenLine(t0.AddSeconds(4), total: 300, last: 100) + "\n";
        await File.WriteAllTextAsync(childPath, initialContent, new UTF8Encoding(false));
        var initialInfo = new FileInfo(childPath);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            childPath,
            0,
            initialInfo.Length,
            initialInfo.LastWriteTimeUtc,
            "schema_v4_replay",
            t0.AddSeconds(5)));

        var failOnce = 0;
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true,
                AfterReadBeforeContinuityProofAsync = (source, _, _, _) =>
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(source, childPath)
                        && Interlocked.Exchange(ref failOnce, 0) == 1)
                    {
                        throw new IOException("transient completed fork incomplete_tail publish failure");
                    }

                    return Task.CompletedTask;
                }
            },
            ingestor,
            repo);

        await collector.StartAsync();
        await collector.ColdIndexCompletion;
        var lengthAfter300 = new FileInfo(childPath).Length;
        var cpAfter300 = await repo.GetCheckpointAsync(childPath);
        Expect(
            cpAfter300 is not null
            && cpAfter300.PendingReason is null
            && cpAfter300.ByteOffset == lengthAfter300,
            $"Schema v4 replay did not commit completed fork checkpoint at 300: {cpAfter300}.");
        var rowsAfter300 = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            rowsAfter300.Count == 1
            && rowsAfter300[0].Contains("|300|100|0|100|0|", StringComparison.Ordinal),
            $"Schema v4 completed fork did not bill initial 300 as +100: {string.Join(" ; ", rowsAfter300)}");
        var summaryAfter300 = await ReadSessionSummaryAsync(dbPath, childId);
        Expect(
            !summaryAfter300.EndsWith("|fork_partial", StringComparison.Ordinal),
            $"Schema v4 completed fork was unexpectedly marked fork_partial: {summaryAfter300}");

        var tok400 = TokenLine(t0.AddSeconds(10), total: 400, last: 100);
        await File.AppendAllTextAsync(childPath, tok400[..20], new UTF8Encoding(false));
        await collector.ReconcileAsync();
        var cpIncompleteTail = await repo.GetCheckpointAsync(childPath);
        Expect(
            cpIncompleteTail is not null
            && cpIncompleteTail.PendingReason == "incomplete_tail"
            && cpIncompleteTail.ByteOffset == lengthAfter300,
            $"Expected incomplete_tail checkpoint at {lengthAfter300} for partial 400, got {cpIncompleteTail}.");

        clock.Advance(TimeSpan.FromMinutes(31));
        var evicted = InvokeEvictColdStates(ingestor);
        Expect(
            evicted == 1
            && GetResidentStateCount(ingestor) == 0
            && InvokeIsPendingResurrection(ingestor, childPath),
            $"Expected completed fork with incomplete_tail to evict (evicted={evicted}, resident={GetResidentStateCount(ingestor)}).");

        await File.AppendAllTextAsync(childPath, tok400[20..] + "\n", new UTF8Encoding(false));
        Volatile.Write(ref failOnce, 1);
        await collector.ReconcileAsync();
        Expect(
            Volatile.Read(ref failOnce) == 0,
            "Expected transient completed-fork publish fault hook to fire.");
        Expect(
            await repo.GetCheckpointAsync(childPath) == cpIncompleteTail,
            "Transient completed-fork publish failure unexpectedly advanced the durable checkpoint.");
        Expect(
            (await ReadTokenSampleRowsAsync(dbPath, childId)).Count == 1,
            "Transient completed-fork failure leaked 400 before retry.");
        Expect(
            InvokeIsPendingResurrection(ingestor, childPath),
            "Rollback cleared pending resurrection for the evicted completed fork.");

        await collector.ReconcileAsync();
        var cpAfter400 = await repo.GetCheckpointAsync(childPath);
        Expect(
            cpAfter400 is not null
            && cpAfter400.PendingReason is null
            && cpAfter400.ByteOffset == new FileInfo(childPath).Length,
            $"Completed-fork retry did not advance checkpoint to EOF after 400: {cpAfter400}.");
        var rowsAfter400 = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            rowsAfter400.Count == 2
            && rowsAfter400[0].Contains("|300|100|0|100|0|", StringComparison.Ordinal)
            && rowsAfter400[1].Contains("|400|100|0|100|0|", StringComparison.Ordinal),
            $"Completed-fork retry suppressed or misbilled 400 (+100 expected once): {string.Join(" ; ", rowsAfter400)}");
        var summaryAfter400 = await ReadSessionSummaryAsync(dbPath, childId);
        Expect(
            !summaryAfter400.EndsWith("|fork_partial", StringComparison.Ordinal),
            $"Completed-fork retry degraded coverage to fork_partial: {summaryAfter400}");

        await collector.ReconcileAsync();
        var rowsAfterIdempotentReconcile = await ReadTokenSampleRowsAsync(dbPath, childId);
        Expect(
            rowsAfterIdempotentReconcile.Count == 2,
            $"Idempotent reconcile duplicated 400 (+100): {string.Join(" ; ", rowsAfterIdempotentReconcile)}");
    }

    private static async Task VerifyFiveMiBLineAndOversizedLineBoundariesAsync(string root)
    {
        var sessionsDir = Path.Combine(root, "five-mib-sessions");
        Directory.CreateDirectory(sessionsDir);
        var dbPath = Path.Combine(root, "five-mib.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 13, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        var t0 = clock.GetUtcNow();

        var sidPadded = "66000000-0000-0000-000a-000000000001";
        var pathPadded = Path.Combine(sessionsDir, $"rollout-2026-12-22T13-00-00-{sidPadded}.jsonl");
        var metaPadded = MetaLine(sidPadded, t0, "/synth/five-mib/padded");
        var tokPadded100 = TokenLine(t0.AddSeconds(1), total: 100, last: 100);
        var tokPadded200 = TokenLine(t0.AddSeconds(2), total: 200, last: 100)
            + new string(' ', 5 * 1024 * 1024);
        await File.WriteAllTextAsync(
            pathPadded,
            metaPadded + "\n" + tokPadded100 + "\n" + tokPadded200 + "\n",
            new UTF8Encoding(false));
        var padMetaResult = await ingestor.IngestCodexLineAsync(pathPadded, metaPadded, false, false, "live_exact");
        var pad100Result = await ingestor.IngestCodexLineAsync(pathPadded, tokPadded100, false, false, "live_exact", tokenOrdinal: 0);
        var pad200Result = await ingestor.IngestCodexLineAsync(pathPadded, tokPadded200, false, false, "live_exact", tokenOrdinal: 1);
        Expect(
            padMetaResult.Error is null && pad100Result.Error is null && pad200Result.Error is null,
            "5 MiB whitespace-padded token_count line was rejected during live ingestion.");
        var paddedInfo = new FileInfo(pathPadded);
        Expect(
            paddedInfo.Length > 5 * 1024 * 1024,
            "Expected fixture line to exceed 5 MiB.");
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathPadded,
            paddedInfo.Length,
            paddedInfo.Length,
            paddedInfo.LastWriteTimeUtc,
            null,
            t0.AddSeconds(3))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(ingestor) == 1, "Expected 5 MiB padded token source to evict.");
        var tokPadded220 = TokenLine(t0.AddSeconds(4), total: 220, last: 20);
        await File.AppendAllTextAsync(pathPadded, tokPadded220 + "\n", new UTF8Encoding(false));
        var paddedRes = await ingestor.IngestCodexLineAsync(pathPadded, tokPadded220, false, false, "live_exact", tokenOrdinal: 2);
        var paddedRows = await ReadTokenSampleRowsAsync(dbPath, sidPadded);
        Expect(
            paddedRes.Error is null && paddedRes.Persisted
            && paddedRows.Any(static row => row.Contains("|220|20|0|20|0|", StringComparison.Ordinal)),
            $"5 MiB valid padded token_count line cleared anchor and lost +20: {string.Join(" ; ", paddedRows)}");

        var oversizedDir = Path.Combine(root, "oversized-line-sessions");
        Directory.CreateDirectory(oversizedDir);
        var oversizedDb = Path.Combine(root, "oversized-line.db");
        var oversizedRepo = new TelemetryRepository(oversizedDb);
        await oversizedRepo.InitializeAsync();
        var oversizedClock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 13, 10, 0, TimeSpan.Zero));
        var oversizedIngestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            oversizedRepo,
            oversizedClock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        var ot0 = oversizedClock.GetUtcNow();
        var sidOversized = "66000000-0000-0000-000a-000000000002";
        var pathOversized = Path.Combine(oversizedDir, $"rollout-2026-12-22T13-10-00-{sidOversized}.jsonl");
        var metaOversized = MetaLine(sidOversized, ot0, "/synth/five-mib/oversized");
        var tokOversized100 = TokenLine(ot0.AddSeconds(1), total: 100, last: 100);
        var tokOversized = TokenLine(ot0.AddSeconds(2), total: 200, last: 100)
            + new string(' ', 16 * 1024 * 1024 + 1024);
        await File.WriteAllTextAsync(
            pathOversized,
            metaOversized + "\n" + tokOversized100 + "\n" + tokOversized + "\n",
            new UTF8Encoding(false));
        var overMetaResult = await oversizedIngestor.IngestCodexLineAsync(pathOversized, metaOversized, false, false, "live_exact");
        var over100Result = await oversizedIngestor.IngestCodexLineAsync(pathOversized, tokOversized100, false, false, "live_exact", tokenOrdinal: 0);
        var overLineResult = await oversizedIngestor.IngestCodexLineAsync(pathOversized, tokOversized, false, false, "live_exact", tokenOrdinal: 1);
        Expect(
            overMetaResult.Error is null && over100Result.Error is null && overLineResult.Error is null,
            "Oversized token fixture failed live ingestion.");
        var oversizedInfo = new FileInfo(pathOversized);
        await oversizedRepo.UpsertCheckpointAsync(new CollectorCheckpoint(
            pathOversized,
            oversizedInfo.Length,
            oversizedInfo.Length,
            oversizedInfo.LastWriteTimeUtc,
            null,
            ot0.AddSeconds(3))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        oversizedClock.Advance(TimeSpan.FromMinutes(31));
        Expect(InvokeEvictColdStates(oversizedIngestor) == 1, "Expected oversized token source to evict.");
        var tokOversized220 = TokenLine(ot0.AddSeconds(4), total: 220, last: 20);
        await File.AppendAllTextAsync(pathOversized, tokOversized220 + "\n", new UTF8Encoding(false));
        var oversizedRes = await oversizedIngestor.IngestCodexLineAsync(
            pathOversized,
            tokOversized220,
            false,
            false,
            "live_exact",
            tokenOrdinal: 2);
        var oversizedRows = await ReadTokenSampleRowsAsync(oversizedDb, sidOversized);
        Expect(
            oversizedRes.Error is null && oversizedRes.Persisted
            && oversizedRows.Any(static row => row.Contains("|220|-1|-1|-1|1|", StringComparison.Ordinal))
            && !oversizedRows.Any(static row => row.Contains("|220|20|0|20|0|", StringComparison.Ordinal)),
            $"Truly over-16 MiB token line did not clear the anchor as baseline: {string.Join(" ; ", oversizedRows)}");
    }

    private static async Task VerifyQuarantinedConflictNotEvictedAsync(string root)
    {
        var conflictRoot = Path.Combine(root, "conflict-evict");
        var winnerDir = Path.Combine(conflictRoot, "winner");
        var contestedDir = Path.Combine(conflictRoot, "contested");
        Directory.CreateDirectory(winnerDir);
        Directory.CreateDirectory(contestedDir);
        var dbPath = Path.Combine(root, "conflict-evict.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var winnerIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.Zero));
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);
        const string sessionId = "66000000-0000-0000-000b-000000000001";
        var winnerPath = Path.Combine(winnerDir, $"rollout-2026-12-22T14-00-00-{sessionId}.jsonl");
        var contestedPath = Path.Combine(contestedDir, $"rollout-2026-12-22T14-00-00-{sessionId}.jsonl");
        var t0 = clock.GetUtcNow();
        var meta = MetaLine(sessionId, t0, "/synth/conflict");
        var winnerToken = TokenLine(t0.AddSeconds(2), total: 150, last: 50);
        await File.WriteAllTextAsync(winnerPath, meta + "\n" + winnerToken + "\n", new UTF8Encoding(false));
        await winnerIngestor.IngestCodexLineAsync(winnerPath, meta, false, false, "live_exact");
        await winnerIngestor.IngestCodexLineAsync(winnerPath, winnerToken, false, true, "live_exact", tokenOrdinal: 1);

        var accepted100 = TokenLine(t0.AddSeconds(1), total: 100, last: 100);
        var conflict125 = TokenLine(t0.AddSeconds(3), total: 125, last: 25);
        await File.WriteAllTextAsync(
            contestedPath,
            meta + "\n" + accepted100 + "\n" + conflict125 + "\n",
            new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(contestedPath, meta, false, false, "live_exact");
        await ingestor.IngestCodexLineAsync(contestedPath, accepted100, false, false, "live_exact", tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(contestedPath, conflict125, false, false, "live_exact", tokenOrdinal: 1);
        var contestedInfo = new FileInfo(contestedPath);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            contestedPath,
            contestedInfo.Length,
            contestedInfo.Length,
            contestedInfo.LastWriteTimeUtc,
            null,
            t0.AddSeconds(4))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        clock.Advance(TimeSpan.FromMinutes(31));
        Expect(
            InvokeEvictColdStates(ingestor) == 0 && GetResidentStateCount(ingestor) == 1,
            "A source with a quarantined same-ordinal semantic conflict was evicted and lost its protected anchor.");
        var suffix130 = TokenLine(t0.AddSeconds(5), total: 130, last: 5);
        await File.AppendAllTextAsync(contestedPath, suffix130 + "\n", new UTF8Encoding(false));
        await ingestor.IngestCodexLineAsync(contestedPath, suffix130, false, false, "live_exact", tokenOrdinal: 2);
        var rows = await ReadTokenSampleRowsAsync(dbPath, sessionId);
        Expect(
            rows.Any(static row => row.Contains("|130|30|0|30|0|", StringComparison.Ordinal))
            && !rows.Any(static row => row.Contains("|130|5|0|5|0|", StringComparison.Ordinal)),
            $"Quarantined conflict replacement changed suffix from +30 to +5: {string.Join(" ; ", rows)}");

        // Cold restart double insurance: DB conflict evidence must also skip the
        // quarantined line while rebuilding the confirmed prefix from disk.
        var coldRoot = Path.Combine(root, "conflict-cold");
        var coldWinnerDir = Path.Combine(coldRoot, "winner");
        var coldSessionsDir = Path.Combine(coldRoot, "sessions");
        Directory.CreateDirectory(coldWinnerDir);
        Directory.CreateDirectory(coldSessionsDir);
        const string coldSessionId = "66000000-0000-0000-000b-000000000002";
        var coldWinnerPath = Path.Combine(coldWinnerDir, $"rollout-2026-12-22T14-10-00-{coldSessionId}.jsonl");
        var coldContestedPath = Path.Combine(coldSessionsDir, $"rollout-2026-12-22T14-10-00-{coldSessionId}.jsonl");
        var coldT0 = clock.GetUtcNow();
        var coldMeta = MetaLine(coldSessionId, coldT0, "/synth/conflict-cold");
        var coldWinnerToken = TokenLine(coldT0.AddSeconds(2), total: 150, last: 50);
        await File.WriteAllTextAsync(coldWinnerPath, coldMeta + "\n" + coldWinnerToken + "\n", new UTF8Encoding(false));
        await winnerIngestor.IngestCodexLineAsync(coldWinnerPath, coldMeta, false, false, "live_exact");
        await winnerIngestor.IngestCodexLineAsync(coldWinnerPath, coldWinnerToken, false, true, "live_exact", tokenOrdinal: 1);
        var coldAccepted100 = TokenLine(coldT0.AddSeconds(1), total: 100, last: 100);
        var coldConflict125 = TokenLine(coldT0.AddSeconds(3), total: 125, last: 25);
        await File.WriteAllTextAsync(
            coldContestedPath,
            coldMeta + "\n" + coldAccepted100 + "\n",
            new UTF8Encoding(false));
        var coldConflictCountBefore = await CountLogicalTokenConflictsAsync(dbPath);
        await using (var coldInitialCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = coldSessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            new TelemetryIngestor(new CodexEventParser(), repo),
            repo))
        {
            await coldInitialCollector.StartAsync();
            await coldInitialCollector.ColdIndexCompletion;
            var initialColdCheckpoint = await repo.GetCheckpointAsync(coldContestedPath);
            Expect(
                initialColdCheckpoint is not null
                && initialColdCheckpoint.PendingReason is null
                && initialColdCheckpoint.NextTokenOrdinal == 1,
                $"Initial cold conflict collector did not finish indexing meta+100: {initialColdCheckpoint}.");

            await File.AppendAllTextAsync(
                coldContestedPath,
                coldConflict125 + "\n",
                new UTF8Encoding(false));
            await coldInitialCollector.ReconcileAsync();
            var coldCheckpointAfterConflict = await repo.GetCheckpointAsync(coldContestedPath);
            var coldContestedInfo = new FileInfo(coldContestedPath);
            Expect(
                coldCheckpointAfterConflict is not null
                && coldCheckpointAfterConflict.PendingReason is null
                && coldCheckpointAfterConflict.ByteOffset == coldContestedInfo.Length
                && coldCheckpointAfterConflict.FileLength == coldContestedInfo.Length
                && coldCheckpointAfterConflict.NextTokenOrdinal == 2,
                $"Quarantined cold conflict did not commit the advanced checkpoint: {coldCheckpointAfterConflict}.");
            Expect(
                await CountLogicalTokenConflictsAsync(dbPath) == coldConflictCountBefore + 1,
                "Quarantined cold conflict did not persist its conflict evidence.");
            var coldRowsBeforeRestart = await ReadTokenSampleRowsAsync(dbPath, coldSessionId);
            Expect(
                !coldRowsBeforeRestart.Any(static row => row.Contains("|125|", StringComparison.Ordinal)),
                $"Quarantined cold conflict persisted a token sample: {string.Join(" ; ", coldRowsBeforeRestart)}");
        }
        var coldIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        await using (var coldCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = coldSessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => false
            },
            coldIngestor,
            repo))
        {
            await coldCollector.StartAsync();
            await File.AppendAllTextAsync(
                coldContestedPath,
                TokenLine(coldT0.AddSeconds(5), total: 130, last: 5) + "\n",
                new UTF8Encoding(false));
            await coldCollector.ReconcileAsync();
        }
        var coldRows = await ReadTokenSampleRowsAsync(dbPath, coldSessionId);
        Expect(
            coldRows.Any(static row => row.Contains("|130|30|0|30|0|", StringComparison.Ordinal))
            && !coldRows.Any(static row => row.Contains("|130|5|0|5|0|", StringComparison.Ordinal)),
            $"Cold rebuild accepted a recorded quarantined line and billed +5: {string.Join(" ; ", coldRows)}");
    }

    private static async Task VerifySameTextDifferentOrdinalConflictReplayAsync(string root)
    {
        var caseRoot = Path.Combine(root, "conflict-same-text-ordinal");
        var sessionsDir = Path.Combine(caseRoot, "sessions");
        var winnerDir = Path.Combine(caseRoot, "winner");
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(winnerDir);
        var dbPath = Path.Combine(caseRoot, "conflict-same-text.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero));
        var t0 = clock.GetUtcNow();
        const string sessionId = "66000000-0000-0000-000c-000000000001";
        const string cwd = "/synth/conflict-ordinal";
        var meta = MetaLine(sessionId, t0, cwd);
        var winnerPath = Path.Combine(winnerDir, $"rollout-2026-12-22T15-00-00-{sessionId}.jsonl");
        var contestedPath = Path.Combine(sessionsDir, $"rollout-2026-12-22T15-00-00-{sessionId}.jsonl");
        var winnerToken = TokenLine(t0.AddSeconds(2), total: 150, last: 50);
        await File.WriteAllTextAsync(winnerPath, meta + "\n" + winnerToken + "\n", new UTF8Encoding(false));
        var winnerIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        await winnerIngestor.IngestCodexLineAsync(winnerPath, meta, false, false, "live_exact");
        await winnerIngestor.IngestCodexLineAsync(winnerPath, winnerToken, false, true, "live_exact", tokenOrdinal: 1);
        var accepted100 = TokenLine(t0.AddSeconds(1), total: 100, last: 100);
        var conflict125 = TokenLine(t0.AddSeconds(3), total: 125, last: 25);
        await File.WriteAllTextAsync(
            contestedPath,
            meta + "\n" + accepted100 + "\n",
            new UTF8Encoding(false));
        await using (var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            new TelemetryIngestor(new CodexEventParser(), repo),
            repo))
        {
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(contestedPath, conflict125 + "\n", new UTF8Encoding(false));
            await collector.ReconcileAsync();
            var afterConflict = await repo.GetCheckpointAsync(contestedPath);
            Expect(
                afterConflict is not null
                && afterConflict.PendingReason is null
                && afterConflict.NextTokenOrdinal == 2,
                $"Same-text fixture did not quarantine ordinal 1: {afterConflict}.");

            await File.AppendAllTextAsync(contestedPath, conflict125 + "\n", new UTF8Encoding(false));
            await collector.ReconcileAsync();
            var afterSecond = await repo.GetCheckpointAsync(contestedPath);
            Expect(
                afterSecond is not null
                && afterSecond.PendingReason is null
                && afterSecond.NextTokenOrdinal == 3,
                $"Same-text ordinal 2 append did not commit: {afterSecond}.");
            var ordinal2LogicalKey = EventKeyFactory.CreateLogicalToken("codex", sessionId, 2);
            var rowsAfterSecond = await ReadTokenSampleRowsAsync(dbPath, sessionId);
            Expect(
                rowsAfterSecond.Any(
                    row => row.Contains("|125|25|0|25|0|", StringComparison.Ordinal)
                           && row.EndsWith($"|{ordinal2LogicalKey}|2", StringComparison.Ordinal)),
                $"Legitimate same-text ordinal 2 was not billed +25 at token_ordinal 2: {string.Join(" ; ", rowsAfterSecond)}");
        }

        var restartIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        await using (var restartCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => false
            },
            restartIngestor,
            repo))
        {
            await restartCollector.StartAsync();
            await File.AppendAllTextAsync(
                contestedPath,
                TokenLine(t0.AddSeconds(5), total: 130, last: 5) + "\n",
                new UTF8Encoding(false));
            await restartCollector.ReconcileAsync();
        }
        var rowsAfterRestart = await ReadTokenSampleRowsAsync(dbPath, sessionId);
        Expect(
            rowsAfterRestart.Any(
                static row => row.Contains("|130|5|0|5|0|", StringComparison.Ordinal))
            && !rowsAfterRestart.Any(
                static row => row.Contains("|130|30|0|30|0|", StringComparison.Ordinal)),
            $"Replay skipped the legitimate ordinal-2 same-text token and rebilled +30: {string.Join(" ; ", rowsAfterRestart)}");
    }

    private static async Task VerifyCrossPathConflictRawKeyOverwriteReplayAsync(string root)
    {
        var caseRoot = Path.Combine(root, "conflict-cross-path");
        var sessionsDir = Path.Combine(caseRoot, "sessions-a");
        var winnerDir = Path.Combine(caseRoot, "winner");
        var otherDir = Path.Combine(caseRoot, "sessions-b");
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(winnerDir);
        Directory.CreateDirectory(otherDir);
        var dbPath = Path.Combine(caseRoot, "conflict-cross-path.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 15, 10, 0, TimeSpan.Zero));
        var t0 = clock.GetUtcNow();
        const string sessionId = "66000000-0000-0000-000c-000000000002";
        const string cwd = "/synth/conflict-cross";
        var meta = MetaLine(sessionId, t0, cwd);
        var fileName = $"rollout-2026-12-22T15-10-00-{sessionId}.jsonl";
        var winnerPath = Path.Combine(winnerDir, fileName);
        var primaryPath = Path.Combine(sessionsDir, fileName);
        var otherPath = Path.Combine(otherDir, fileName);
        var winnerToken = TokenLine(t0.AddSeconds(2), total: 150, last: 50);
        await File.WriteAllTextAsync(winnerPath, meta + "\n" + winnerToken + "\n", new UTF8Encoding(false));
        var winnerIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        await winnerIngestor.IngestCodexLineAsync(winnerPath, meta, false, false, "live_exact");
        await winnerIngestor.IngestCodexLineAsync(winnerPath, winnerToken, false, true, "live_exact", tokenOrdinal: 1);
        var accepted100 = TokenLine(t0.AddSeconds(1), total: 100, last: 100);
        var conflict125 = TokenLine(t0.AddSeconds(3), total: 125, last: 25);
        await File.WriteAllTextAsync(
            primaryPath,
            meta + "\n" + accepted100 + "\n",
            new UTF8Encoding(false));
        await using (var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => true
            },
            new TelemetryIngestor(new CodexEventParser(), repo),
            repo))
        {
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(primaryPath, conflict125 + "\n", new UTF8Encoding(false));
            await collector.ReconcileAsync();
            var primaryCheckpoint = await repo.GetCheckpointAsync(primaryPath);
            Expect(
                primaryCheckpoint is not null
                && primaryCheckpoint.PendingReason is null
                && primaryCheckpoint.NextTokenOrdinal == 2,
                $"Cross-path fixture did not quarantine the primary conflict: {primaryCheckpoint}.");
        }

        var primaryRawKey = EventKeyFactory.Create(Path.GetFullPath(primaryPath), conflict125);
        var conflictRowsBeforeOverwrite = await ReadLogicalTokenConflictRowsAsync(dbPath);
        Expect(
            conflictRowsBeforeOverwrite.Count == 1
            && string.Equals(
                conflictRowsBeforeOverwrite[0].IncomingRawEventKey,
                primaryRawKey,
                StringComparison.Ordinal),
            $"Primary conflict row did not belong to path A before overwrite: {string.Join(" ; ", conflictRowsBeforeOverwrite)}");

        await File.WriteAllTextAsync(
            otherPath,
            meta + "\n" + accepted100 + "\n" + conflict125 + "\n",
            new UTF8Encoding(false));
        var otherIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        await otherIngestor.IngestCodexLineAsync(otherPath, meta, false, false, "live_exact");
        var otherConflict = await otherIngestor.IngestCodexLineAsync(
            otherPath,
            conflict125,
            false,
            false,
            "live_exact",
            tokenOrdinal: 1);
        Expect(otherConflict.Error is null, $"Other source conflict ingest failed: {otherConflict.Error}");
        var otherRawKey = EventKeyFactory.Create(otherPath, conflict125);
        Expect(
            !string.Equals(primaryRawKey, otherRawKey, StringComparison.Ordinal),
            "Primary and other conflict raw event keys must differ for the cross-path overwrite check.");
        var conflictRows = await ReadLogicalTokenConflictRowsAsync(dbPath);
        Expect(
            conflictRows.Count == 1
            && string.Equals(conflictRows[0].IncomingRawEventKey, otherRawKey, StringComparison.Ordinal),
            $"Trigger did not overwrite the conflict raw event key with the other path: {string.Join(" ; ", conflictRows)}");

        var restartIngestor = new TelemetryIngestor(new CodexEventParser(), repo);
        await using (var restartCollector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsDir,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0,
                ColdIndexDelayMilliseconds = 0,
                ReconciliationTimeBudgetMilliseconds = 30_000,
                CanRunColdIndex = static () => false
            },
            restartIngestor,
            repo))
        {
            await restartCollector.StartAsync();
            await File.AppendAllTextAsync(
                primaryPath,
                TokenLine(t0.AddSeconds(5), total: 130, last: 5) + "\n",
                new UTF8Encoding(false));
            await restartCollector.ReconcileAsync();
        }
        var rows = await ReadTokenSampleRowsAsync(dbPath, sessionId);
        Expect(
            rows.Any(static row => row.Contains("|130|30|0|30|0|", StringComparison.Ordinal))
            && !rows.Any(static row => row.Contains("|130|5|0|5|0|", StringComparison.Ordinal)),
            $"Cross-path raw key overwrite made primary replay accept its conflict line: {string.Join(" ; ", rows)}");
    }

    private static async Task VerifyCompressedArchiveUnterminatedFinalLineVsMidLineTruncationAsync(string root)
    {
        var archiveDir = Path.Combine(root, "zst-unterminated-eof");
        Directory.CreateDirectory(archiveDir);
        var dbPath = Path.Combine(root, "zst-unterminated-eof.db");
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 15, 30, 0, TimeSpan.Zero));
        var t0 = clock.GetUtcNow();
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repo,
            clock,
            idleEvictionThreshold: TimeSpan.FromMinutes(30),
            archivedIdleThreshold: TimeSpan.FromSeconds(5),
            evictionSweepInterval: TimeSpan.FromSeconds(30),
            maxResidentStates: 128);

        // Case 1: Real .jsonl.zst archive with 100 + unterminated 125 (no trailing LF) at true decoded EOF.
        const string eofSid = "66000000-0000-0000-000f-000000000001";
        var eofZstPath = Path.Combine(archiveDir, $"rollout-2026-12-22T15-30-00-{eofSid}.jsonl.zst");
        var eofMeta = MetaLine(eofSid, t0, "/synth/zst/unterminated-eof");
        var eofTok100 = TokenLine(t0.AddSeconds(1), total: 100, last: 100);
        var eofTok125 = TokenLine(t0.AddSeconds(2), total: 125, last: 25);
        var eofPlainText = eofMeta + "\n" + eofTok100 + "\n" + eofTok125;
        var eofDecodedBytes = Encoding.UTF8.GetBytes(eofPlainText);
        await File.WriteAllBytesAsync(eofZstPath, CompressZstd(eofDecodedBytes));

        // Simulate archive cold indexing through RolloutLineReader (returns final unterminated line at EOF).
        var indexedLines = new List<string>();
        long indexedOffset;
        await using (var reader = RolloutLineReader.Open(eofZstPath))
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                indexedLines.Add(line.Text);
            }

            indexedOffset = reader.Offset;
        }
        Expect(
            indexedLines.SequenceEqual([eofMeta, eofTok100, eofTok125])
            && indexedOffset == eofDecodedBytes.Length,
            $"RolloutLineReader did not read the unterminated .jsonl.zst final line to decoded EOF ({indexedLines.Count} lines, offset={indexedOffset}/{eofDecodedBytes.Length}).");

        var rMeta = await ingestor.IngestCodexLineAsync(eofZstPath, eofMeta, false, false, "full_history");
        var r100 = await ingestor.IngestCodexLineAsync(eofZstPath, eofTok100, false, false, "full_history", tokenOrdinal: 0);
        var r125 = await ingestor.IngestCodexLineAsync(eofZstPath, eofTok125, false, false, "full_history", tokenOrdinal: 1);
        Expect(
            rMeta.Error is null && r100.Error is null && r125.Error is null,
            "Initial .jsonl.zst archive ingestion failed.");
        var eofFileInfo = new FileInfo(eofZstPath);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            eofZstPath,
            indexedOffset,
            eofFileInfo.Length,
            eofFileInfo.LastWriteTimeUtc,
            null,
            t0.AddSeconds(3))
        {
            NextTokenOrdinal = 2,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });

        // Evict archived state after 5s archived idle threshold.
        clock.Advance(TimeSpan.FromSeconds(10));
        var evictedEof = InvokeEvictColdStates(ingestor);
        Expect(
            evictedEof == 1
            && GetResidentStateCount(ingestor) == 0
            && InvokeIsPendingResurrection(ingestor, eofZstPath),
            $"Expected .jsonl.zst archive state to evict (evicted={evictedEof}, resident={GetResidentStateCount(ingestor)}).");

        // Strict reconstruction at true decoded EOF must retain the unterminated 125 line.
        var strictEofLines = await InvokeReadCompleteLinesBeforeOffsetAsync(
            eofZstPath,
            indexedOffset,
            strictBoundary: true);
        Expect(
            strictEofLines.SequenceEqual([eofMeta, eofTok100, eofTok125]),
            $"Strict .jsonl.zst read at true decoded EOF dropped final no-LF line: count={strictEofLines.Count}.");

        // Ingesting 130 after eviction must reconstruct anchor 125 and bill exact +5 (NEVER +30).
        var eofTok130 = TokenLine(t0.AddSeconds(5), total: 130, last: 5);
        var r130 = await ingestor.IngestCodexLineAsync(
            eofZstPath,
            eofTok130,
            false,
            false,
            "full_history",
            tokenOrdinal: 2);
        Expect(r130.Error is null && r130.Persisted, $"Resurrected .jsonl.zst 130 ingest failed: {r130}.");
        var eofRows = await ReadTokenSampleRowsAsync(dbPath, eofSid);
        Expect(
            eofRows.Count == 3
            && eofRows[2].Contains("|130|5|0|5|0|", StringComparison.Ordinal)
            && !eofRows.Any(static row => row.Contains("|130|30|0|30|0|", StringComparison.Ordinal)),
            $"Evicted .jsonl.zst archive dropped no-LF final line 125 and misbilled 130 (expected +5, NOT +30): {string.Join(" ; ", eofRows)}");

        // Case 2: Mid-line truncation on .jsonl.zst (more decoded bytes remain after confirmedOffset)
        // must be safely ignored without corrupting the 100 anchor.
        var midLineOffset = Encoding.UTF8.GetByteCount(eofMeta + "\n" + eofTok100 + "\n") + 25;
        Expect(midLineOffset < indexedOffset, "Mid-line offset must lie strictly before true decoded EOF.");
        var midLineResult = await InvokeReadCompleteLinesBeforeOffsetAsync(
            eofZstPath,
            midLineOffset,
            strictBoundary: true);
        Expect(
            midLineResult.SequenceEqual([eofMeta, eofTok100]),
            $"Mid-line truncated .jsonl.zst boundary wrongly emitted partial trailing bytes: count={midLineResult.Count}.");

        // Also check an LF-terminated .jsonl.zst where confirmedOffset stops 1 byte before the final LF:
        // that is still mid-line (the LF byte follows), so it must NOT emit the unterminated slice.
        var lfZstPath = Path.Combine(archiveDir, $"rollout-2026-12-22T15-31-00-{eofSid}.jsonl.zst");
        var lfDecodedBytes = Encoding.UTF8.GetBytes(eofPlainText + "\n");
        await File.WriteAllBytesAsync(lfZstPath, CompressZstd(lfDecodedBytes));
        var beforeFinalLfLines = await InvokeReadCompleteLinesBeforeOffsetAsync(
            lfZstPath,
            lfDecodedBytes.Length - 1,
            strictBoundary: true);
        Expect(
            beforeFinalLfLines.SequenceEqual([eofMeta, eofTok100]),
            $"A .jsonl.zst slice stopping 1 byte before trailing LF wrongly emitted an incomplete line: count={beforeFinalLfLines.Count}.");
        var fullLfLines = await InvokeReadCompleteLinesBeforeOffsetAsync(
            lfZstPath,
            lfDecodedBytes.Length,
            strictBoundary: true);
        Expect(
            fullLfLines.SequenceEqual([eofMeta, eofTok100, eofTok125]),
            $"Full LF-terminated .jsonl.zst did not return all 3 lines: count={fullLfLines.Count}.");

        // End-to-end eviction + strict mid-line reconstruction: anchor stays at 100 (not dropped to baseline, not advanced to 125).
        const string midSid = "66000000-0000-0000-000f-000000000002";
        var midZstPath = Path.Combine(archiveDir, $"rollout-2026-12-22T15-32-00-{midSid}.jsonl.zst");
        var midMeta = MetaLine(midSid, t0.AddMinutes(1), "/synth/zst/mid-line");
        var midTok100 = TokenLine(t0.AddMinutes(1).AddSeconds(1), total: 100, last: 100);
        var midTok125 = TokenLine(t0.AddMinutes(1).AddSeconds(2), total: 125, last: 25);
        var midDecodedBytes = Encoding.UTF8.GetBytes(midMeta + "\n" + midTok100 + "\n" + midTok125);
        await File.WriteAllBytesAsync(midZstPath, CompressZstd(midDecodedBytes));
        var midConfirmedOffset = Encoding.UTF8.GetByteCount(midMeta + "\n" + midTok100 + "\n") + 25;

        await ingestor.IngestCodexLineAsync(midZstPath, midMeta, false, false, "full_history");
        await ingestor.IngestCodexLineAsync(midZstPath, midTok100, false, false, "full_history", tokenOrdinal: 0);
        var midInfo = new FileInfo(midZstPath);
        await repo.UpsertCheckpointAsync(new CollectorCheckpoint(
            midZstPath,
            midConfirmedOffset,
            midInfo.Length,
            midInfo.LastWriteTimeUtc,
            "incomplete_tail",
            t0.AddMinutes(1).AddSeconds(3))
        {
            NextTokenOrdinal = 1,
            TokenOrdinalContract = CodexTokenEnvelopeClassifier.CurrentOrdinalContract
        });
        clock.Advance(TimeSpan.FromSeconds(10));
        Expect(InvokeEvictColdStates(ingestor) >= 1 && InvokeIsPendingResurrection(ingestor, midZstPath),
            "Expected mid-line .jsonl.zst archive state to evict.");

        var midTok130 = TokenLine(t0.AddMinutes(1).AddSeconds(5), total: 130, last: 30);
        var midRes = await ingestor.IngestCodexLineAsync(
            midZstPath,
            midTok130,
            false,
            false,
            "full_history",
            tokenOrdinal: 1);
        Expect(midRes.Error is null && midRes.Persisted, $"Mid-line resurrected .jsonl.zst 130 failed: {midRes}.");
        var midRows = await ReadTokenSampleRowsAsync(dbPath, midSid);
        Expect(
            midRows.Count == 2
            && midRows[1].Contains("|130|30|0|30|0|", StringComparison.Ordinal)
            && !midRows.Any(static row => row.Contains("|130|5|0|5|0|", StringComparison.Ordinal)),
            $"Mid-line truncated .jsonl.zst either parsed partial 125 or cleared 100 anchor: {string.Join(" ; ", midRows)}");

        // Case 3: Shortened .jsonl.zst archive (confirmedOffset past actual decoded EOF) must fail closed.
        var threwPastEof = false;
        try
        {
            _ = await InvokeReadCompleteLinesBeforeOffsetAsync(
                eofZstPath,
                indexedOffset + 10,
                strictBoundary: true);
        }
        catch (IOException)
        {
            threwPastEof = true;
        }
        Expect(threwPastEof, "Strict .jsonl.zst read past actual decoded EOF did not throw IOException.");
    }

    private static TelemetryIngestor CreateConfigurableIngestor(
        CodexEventParser parser,
        TelemetryRepository repo,
        TimeProvider clock,
        TimeSpan idleEvictionThreshold,
        TimeSpan archivedIdleThreshold,
        TimeSpan evictionSweepInterval,
        int maxResidentStates)
    {
        var ctor = typeof(TelemetryIngestor).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types:
            [
                typeof(CodexEventParser),
                typeof(TelemetryRepository),
                typeof(FixtureSources),
                typeof(TimeProvider),
                typeof(TimeSpan?),
                typeof(TimeSpan?),
                typeof(TimeSpan?),
                typeof(int?)
            ],
            modifiers: null);
        Expect(ctor is not null,
            "TelemetryIngestor does not expose the exact 8-parameter configurable eviction/reconstruction constructor.");
        return (TelemetryIngestor)ctor!.Invoke(
            [
                parser,
                repo,
                null,
                clock,
                idleEvictionThreshold,
                archivedIdleThreshold,
                evictionSweepInterval,
                maxResidentStates
            ]);
    }

    private static IDictionary GetStatesDictionary(TelemetryIngestor ingestor)
    {
        var statesField = typeof(TelemetryIngestor).GetField(
            "_states",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Expect(statesField is not null, "TelemetryIngestor._states field was not found.");
        return (IDictionary)statesField!.GetValue(ingestor)!;
    }

    private static long GetRequiredInt64Property(TelemetryIngestor ingestor, string propertyName)
    {
        var prop = typeof(TelemetryIngestor).GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Expect(prop is not null, $"TelemetryIngestor.{propertyName} property was not found.");
        return (long)prop!.GetValue(ingestor)!;
    }

    private static int InvokeEvictColdStates(TelemetryIngestor ingestor)
    {
        var method = typeof(TelemetryIngestor).GetMethod(
            "EvictColdStates",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string)],
            modifiers: null);
        Expect(method is not null, "TelemetryIngestor.EvictColdStates helper was not found.");
        return (int)method!.Invoke(ingestor, [null])!;
    }

    private static bool InvokeIsPendingResurrection(TelemetryIngestor ingestor, string sourcePath)
    {
        var method = typeof(TelemetryIngestor).GetMethod(
            "IsPendingResurrection",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string)],
            modifiers: null);
        Expect(method is not null, "TelemetryIngestor.IsPendingResurrection helper was not found.");
        return (bool)method!.Invoke(ingestor, [sourcePath])!;
    }

    private static byte[] CompressZstd(byte[] data)
    {
        using var compressor = new Compressor(3);
        return compressor.Wrap(data).ToArray();
    }

    private static int GetResidentStateCount(TelemetryIngestor ingestor)
    {
        var prop = typeof(TelemetryIngestor).GetProperty(
            "ResidentStateCount",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Expect(prop is not null, "TelemetryIngestor.ResidentStateCount property was not found.");
        return (int)prop!.GetValue(ingestor)!;
    }

    private static void SetBeforeReconstructHook(
        TelemetryIngestor ingestor,
        Func<string, CancellationToken, Task>? hook)
    {
        var prop = typeof(TelemetryIngestor).GetProperty(
            "BeforeReconstructAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Expect(prop is not null, "TelemetryIngestor.BeforeReconstructAsync hook property was not found.");
        prop!.SetValue(ingestor, hook);
    }

    private static void SetAfterReconstructChunkReadHook(
        TelemetryIngestor ingestor,
        Func<string, long, CancellationToken, Task>? hook)
    {
        var prop = typeof(TelemetryIngestor).GetProperty(
            "AfterReconstructChunkReadAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Expect(prop is not null, "TelemetryIngestor.AfterReconstructChunkReadAsync hook property was not found.");
        prop!.SetValue(ingestor, hook);
    }

    private static Task<IReadOnlyList<string>> InvokeReadCompleteLinesBeforeOffsetAsync(
        string path,
        long endOffset,
        bool strictBoundary = true,
        CancellationToken cancellationToken = default)
    {
        var method = typeof(TelemetryIngestor).GetMethod(
            "ReadCompleteLinesBeforeOffsetAsync",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string), typeof(long), typeof(bool), typeof(CancellationToken)],
            modifiers: null);
        Expect(method is not null, "TelemetryIngestor.ReadCompleteLinesBeforeOffsetAsync helper was not found.");
        return (Task<IReadOnlyList<string>>)method!.Invoke(
            null,
            [path, endOffset, strictBoundary, cancellationToken])!;
    }

    private static async Task ExecuteRawSqlAsync(string dbPath, string sql)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static string FixedBytePaddingLine(DateTimeOffset timestamp, int exactLineBytesWithNewline)
    {
        var prefix = $"{{\"timestamp\":\"{timestamp:O}\",\"type\":\"response_item\",\"payload\":{{\"type\":\"note\",\"text\":\"";
        const string suffix = "\"}}";
        var fixedBytes = Encoding.UTF8.GetByteCount(prefix) + Encoding.UTF8.GetByteCount(suffix) + 1;
        Expect(
            exactLineBytesWithNewline >= fixedBytes,
            $"Target padding byte length {exactLineBytesWithNewline} is smaller than minimum overhead {fixedBytes}.");
        return prefix + new string('x', exactLineBytesWithNewline - fixedBytes) + suffix;
    }

    private static async Task IngestInitialLinesAsync(
        TelemetryIngestor ingestor,
        string path,
        string metaLine,
        string turnLine,
        string tok0,
        string tok1)
    {
        var rMeta = await ingestor.IngestCodexLineAsync(path, metaLine, false, false, "live_exact");
        var rTurn = await ingestor.IngestCodexLineAsync(path, turnLine, false, false, "live_exact");
        var rTok0 = await ingestor.IngestCodexLineAsync(path, tok0, false, false, "live_exact", tokenOrdinal: 0);
        var rTok1 = await ingestor.IngestCodexLineAsync(path, tok1, false, false, "live_exact", tokenOrdinal: 1);
        Expect(
            rMeta.Error is null && rTurn.Error is null && rTok0.Error is null && rTok1.Error is null,
            $"Initial ingest failed for {Path.GetFileName(path)}.");
    }

    private static async Task<List<string>> ReadTokenSampleRowsAsync(string dbPath, string sessionId)
    {
        var rows = new List<string>();
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, observed_at,
                   input_tokens, cached_input_tokens, cache_write_input_tokens,
                   output_tokens, reasoning_output_tokens, total_tokens,
                   COALESCE(delta_input_tokens, -1), COALESCE(delta_output_tokens, -1), COALESCE(delta_total_tokens, -1),
                   is_baseline, COALESCE(logical_event_key, ''), COALESCE(token_ordinal, -1)
            FROM token_samples
            WHERE provider = 'codex' AND session_id = $sid
            ORDER BY observed_at ASC, COALESCE(token_ordinal, -1) ASC, event_key ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join("|",
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.GetInt64(11),
                reader.GetString(12),
                reader.GetInt64(13)));
        }
        return rows;
    }

    private static async Task<List<(string LogicalEventKey, string IncomingFingerprint, string IncomingRawEventKey)>>
        ReadLogicalTokenConflictRowsAsync(string dbPath)
    {
        var rows = new List<(string LogicalEventKey, string IncomingFingerprint, string IncomingRawEventKey)>();
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT logical_event_key, incoming_fingerprint,
                   COALESCE(incoming_raw_event_key, '')
            FROM logical_token_conflicts
            WHERE quality_epoch = 1 AND provider = 'codex'
            ORDER BY logical_event_key, incoming_fingerprint;
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return rows;
    }

    private static async Task<long> CountLogicalTokenConflictsAsync(string dbPath)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM logical_token_conflicts WHERE quality_epoch = 1 AND provider = 'codex';";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountToolObservationsAsync(string dbPath, string sessionId)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM tool_events WHERE provider = 'codex' AND session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadSessionSummaryAsync(string dbPath, string sessionId)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, COALESCE(project_path, ''), COALESCE(model, ''),
                   COALESCE(session_kind, ''), total_tokens, COALESCE(last_total_tokens, -1),
                   COALESCE(coverage, '')
            FROM sessions
            WHERE provider = 'codex' AND session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Expect(await reader.ReadAsync(), $"Session {sessionId} missing from sessions table.");
        return string.Join("|",
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetString(6));
    }

    private static string MetaLine(string sessionId, DateTimeOffset timestamp, string cwd) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "session_meta",
            payload = new { id = sessionId, cwd, cli_version = "1.2.3-synth" }
        });

    private static string ForkMetaLine(string sessionId, string parentSessionId, DateTimeOffset timestamp, string cwd) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                session_id = parentSessionId,
                forked_from_id = parentSessionId,
                parent_thread_id = parentSessionId,
                cwd,
                cli_version = "1.2.3-synth"
            }
        });

    private static string TurnContextLine(DateTimeOffset timestamp, string model) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "turn_context",
            payload = new { model }
        });

    private static string TokenLine(DateTimeOffset timestamp, long total, long last) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = new
                    {
                        input_tokens = last,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = last
                    },
                    total_token_usage = new
                    {
                        input_tokens = total,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = total
                    },
                    model_context_window = 128_000
                },
                rate_limits = new
                {
                    plan_type = "pro",
                    primary = new { used_percent = 12, window_minutes = 300 }
                }
            }
        });

    private static string QuotaOnlyTokenLine(DateTimeOffset timestamp) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = (object?)null,
                rate_limits = new
                {
                    plan_type = "pro",
                    primary = new { used_percent = 18, window_minutes = 300 }
                }
            }
        });

    private static string SchemaDriftTokenEnvelopeLine(DateTimeOffset timestamp) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new
                    {
                        input_tokens = 110,
                        output_tokens = 0
                    }
                }
            }
        });

    private static string ToolCallLine(DateTimeOffset timestamp, int index) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "response_item",
            payload = new
            {
                type = "function_call",
                name = "exec_command",
                @namespace = "functions",
                call_id = $"p6-fork-tool-{index}",
                arguments = "not-retained"
            }
        });

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
