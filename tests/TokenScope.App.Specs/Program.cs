using System.IO;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

(string Name, Func<Task> Run)[] specs =
[
    ("startup launch starts dashboard host without opening a view", () =>
    {
        StartupLaunchStartsDashboardHostWithoutOpeningAView();
        return Task.CompletedTask;
    }),
    ("existing lazy primary starts dashboard host without opening a view", ExistingLazyPrimaryStartsDashboardHostWithoutOpeningAViewAsync),
    ("manual app backfill rechecks a quiet archived tail once", ManualBackfillRechecksArchivedTailAsync),
    ("automatic backfill rechecks idle after the shared gate wait", AutomaticBackfillRechecksIdleAfterGateWaitAsync),
    ("exit cleanup bounds an unresponsive background task", ExitCleanupBoundsAnUnresponsiveBackgroundTaskAsync),
    ("locked diagnostic writes are counted while heartbeat and worker supervision continue", LockedDiagnosticWritesDoNotBlockWorkerAsync),
    .. NativeWindowSpecs.IpcExit,
    .. NativeWindowSpecs.All,
    .. NativeFrameSpecs.All,
];
if (args.Length > 0)
{
    specs = specs.Where(spec => args.Any(part => spec.Name.Contains(part, StringComparison.OrdinalIgnoreCase))).ToArray();
}
var failed = 0;
foreach (var spec in specs)
{
    try
    {
        await spec.Run();
        Console.WriteLine("PASS " + spec.Name);
    }
    catch (Exception exception)
    {
        failed++;
        Console.WriteLine("FAIL " + spec.Name);
        Console.WriteLine(exception);
    }
}
Console.WriteLine($"RESULT total={specs.Length} passed={specs.Length - failed} failed={failed}");
return failed == 0 ? 0 : 1;

static async Task LockedDiagnosticWritesDoNotBlockWorkerAsync()
{
    var root = Path.Combine(Path.GetTempPath(), $"tokenscope-worker-busy-{Guid.NewGuid():N}");
    var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
    var database = Path.Combine(root, "tokenscope.db");
    var repository = new TelemetryRepository(database);
    await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
    var journal = new RuntimeJournal(Path.Combine(root, "runtime-journal.db"));
    await journal.StartRunAsync("concurrent-diagnostics", Environment.ProcessId, "spec", "isolated");
    var settings = new SettingsStore(Path.Combine(root, "settings.json"));
    var collector = new CodexCollector(
        new CodexCollectorOptions { SessionsRoot = sessions, EnableFileSystemWatcher = false },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);
    var host = new LocalDashboardHost(repository, collector, settings, new CodexProcessMonitor(),
        Path.Combine(AppContext.BaseDirectory, "wwwroot"));
    host.AttachReliability(journal, root, DateTimeOffset.UtcNow, null, sessions, null);
    var app = (TokenScope.App.App)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
        typeof(TokenScope.App.App));
    SetPrivateField(app, "_appDataPath", root);
    SetPrivateField(app, "_repository", repository);
    SetPrivateField(app, "_dashboardHost", host);
    SetPrivateField(app, "_runtimeJournal", journal);
    SetPrivateField(app, "_logGate", new SemaphoreSlim(1, 1));

    using var stop = new CancellationTokenSource();
    Task? loop = null;
    try
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        await using var writer = new SqliteConnection(options.ToString());
        await writer.OpenAsync();
        await using var writeLease = writer.BeginTransaction(deferred: false);

        var run = typeof(TokenScope.App.App).GetMethod("RunRuntimeJournalAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Runtime journal loop was not found.");
        loop = (Task)run.Invoke(app, [stop.Token, TimeSpan.FromMilliseconds(60)])!;

        static async Task WaitForAsync(Func<Task<bool>> test, string message)
        {
            var end = DateTimeOffset.UtcNow.AddSeconds(8);
            do
            {
                if (await test())
                {
                    return;
                }
                await Task.Delay(30);
            } while (DateTimeOffset.UtcNow < end);
            throw new TimeoutException(message);
        }

        const string worker = "claude-attribution-worker";
        static RuntimeDiagnosticWriteCounter? FindWorker(RuntimeDiagnosticWriteReport? receipt) =>
            receipt?.Sources.SingleOrDefault(item => item.SourceId == worker);
        var initialWorker = GetPrivateField<ClaudeAttributionWorkerStatus?>(host, "_claudeAttributionWorker");
        var initialHeartbeat = (await journal.GetRecentRunsAsync(1)).Single().LastHeartbeatAt;
        await WaitForAsync(async () =>
            !ReferenceEquals(initialWorker, GetPrivateField<ClaudeAttributionWorkerStatus?>(host, "_claudeAttributionWorker"))
            && (await journal.GetRecentRunsAsync(1)).Single().LastHeartbeatAt > initialHeartbeat,
            "Locked diagnostics blocked the worker supervisor or journal heartbeat.");
        Expect(RuntimeDiagnosticPublisher.Read(root).State == "not_observed",
            "The proof of an independent heartbeat must occur while a write is still waiting on the lock.");

        RuntimeDiagnosticWriteCounter? busy = null;
        await WaitForAsync(() =>
        {
            busy = FindWorker(RuntimeDiagnosticPublisher.Read(root));
            return Task.FromResult(busy is { LastResult: "failed", LastFailureCode: "sqlite_busy" });
        }, "A held SQLite write lock did not produce a separately classified BUSY receipt.");
        Expect(busy is { Attempts: 1, Failures: 1, BusyFailures: 1 } && !loop.IsCompleted,
            "BUSY was not counted once or it stopped the worker supervisor.");
        Expect(RuntimeDiagnosticPublisher.Read(root).Sources.Single(item => item.SourceId == "tokenscope-startup")
               is { Failures: 1, BusyFailures: 1, LastFailureCode: "sqlite_busy" },
            "The startup diagnostic BUSY failure was not counted independently.");
        var workerWait = busy!.LastFailureAt - busy.LastAttemptAt;
        Expect(workerWait is { TotalSeconds: >= 0 and < 3 },
            "The diagnostic write did not respect the bounded SQLite wait.");
        await writeLease.RollbackAsync();

        await WaitForAsync(() => Task.FromResult(
            FindWorker(RuntimeDiagnosticPublisher.Read(root)) is { LastResult: "published", BusyFailures: 1 }),
            "The worker diagnostic did not publish on the next pass after the lock cleared.");
        stop.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
        var status = new ReadOnlyStatusService();
        var metadata = await status.InspectAsync(database, ReadOnlyInspectionLevel.Metadata);
        var doctor = await status.InspectAsync(database, ReadOnlyInspectionLevel.Quick);
        Expect(new[] { metadata, doctor }.All(item =>
                   FindWorker(item.DiagnosticWrites) is { LastResult: "published", BusyFailures: 1, LastFailureCode: "sqlite_busy" }),
            "Read-only status and doctor did not retain the BUSY count and recovery result.");
        var sources = await new SourceDoctorService(repository, collector.SourcePathStatuses).InspectAsync();
        Expect(FindWorker(sources.DiagnosticWrites) is { BusyFailures: 1, LastResult: "published" }
               && sources.Sources.Any(item => item.SourceId == worker),
            "Source Doctor did not expose the write receipt and the recovered diagnostic.");
        Console.WriteLine($"INFO diagnostic BUSY wait={workerWait!.Value.TotalSeconds:F2}s, heartbeat and supervisor advanced during the lock, busy=1 retained after recovery");
    }
    finally
    {
        stop.Cancel();
        if (loop is not null)
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await host.DisposeAsync();
        await collector.DisposeAsync();
        SqliteConnection.ClearAllPools();
        await DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task ExitCleanupBoundsAnUnresponsiveBackgroundTaskAsync()
{
    var app = (TokenScope.App.App)
        System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(TokenScope.App.App));
    SetPrivateField(app, "_logGate", new SemaphoreSlim(1, 1));
    var cleanupMethod = typeof(TokenScope.App.App).GetMethod(
                            "RunCleanupStepAsync",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException(
                            "The bounded exit cleanup method was not found.");
    var neverCompletes = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var startedAt = DateTimeOffset.UtcNow;
    var invocation = cleanupMethod.Invoke(
                         app,
                         new object?[]
                         {
                             "Expected timeout",
                             (Func<Task>)(() => neverCompletes.Task),
                             TimeSpan.FromMilliseconds(100)
                         }) as Task<bool>
                     ?? throw new InvalidOperationException(
                         "The bounded exit cleanup method did not return a Task.");
    var succeeded = await invocation.WaitAsync(TimeSpan.FromSeconds(2));
    var elapsed = DateTimeOffset.UtcNow - startedAt;
    Expect(!succeeded, "An unresponsive exit cleanup step was reported as successful.");
    Expect(
        elapsed < TimeSpan.FromSeconds(1),
        "An unresponsive exit cleanup step ignored its hard timeout.");
}

static async Task ExistingLazyPrimaryStartsDashboardHostWithoutOpeningAViewAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-startup-ipc-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessionsRoot);
    var repository = new TelemetryRepository(Path.Combine(root, "startup.db"));
    await repository.InitializeAsync();
    var settings = new SettingsStore(Path.Combine(root, "settings.json"));
    var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = sessionsRoot,
            EnableFileSystemWatcher = false,
            WarmSessionLimit = 0
        },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);
    var host = new TokenScope.Core.Hosting.LocalDashboardHost(
        repository,
        collector,
        settings,
        new CodexProcessMonitor(),
        Path.Combine(AppContext.BaseDirectory, "wwwroot"));
    var app = (TokenScope.App.App)
        System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(TokenScope.App.App));
    var lifetime = new CancellationTokenSource();
    SetPrivateField(app, "_lifetime", lifetime);
    SetPrivateField(app, "_logGate", new SemaphoreSlim(1, 1));
    SetPrivateField(app, "_dashboardStartGate", new SemaphoreSlim(1, 1));
    SetPrivateField(app, "_dashboardHost", host);
    SetPrivateField(app, "_desktopReady", true);

    try
    {
        var dispatch = typeof(TokenScope.App.App).GetMethod(
                           "DispatchSingleInstanceCommand",
                           System.Reflection.BindingFlags.Instance
                           | System.Reflection.BindingFlags.NonPublic)
                       ?? throw new InvalidOperationException(
                           "The single-instance dispatch method was not found.");
        dispatch.Invoke(app, [SingleInstanceCommand.StartupNoop]);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (host.BaseUri is null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Expect(
            host.BaseUri is not null,
            "An existing lazy primary ignored the startup IPC command.");
        Expect(
            GetPrivateField<object?>(app, "_mainWindow") is null
            && GetPrivateField<object?>(app, "_compactWindow") is null
            && GetPrivateField<object?>(app, "_overlayWindow") is null,
            "The startup IPC command opened a desktop window.");
    }
    finally
    {
        lifetime.Cancel();
        await host.DisposeAsync();
        await collector.DisposeAsync();
        SqliteConnection.ClearAllPools();
        await DeleteDirectoryWithRetryAsync(root);
    }
}

static void StartupLaunchStartsDashboardHostWithoutOpeningAView()
{
    var options = AppLaunchOptions.Parse(["--startup"]);
    Expect(
        options.StartDashboardHost,
        "A startup instance would leave the stable dashboard endpoint unbound.");
    Expect(
        options.ActivationCommand == SingleInstanceCommand.StartupNoop,
        "A startup instance must not open a dashboard window or browser.");

    var normal = AppLaunchOptions.Parse([]);
    Expect(
        !normal.StartDashboardHost,
        "A normal launch should continue starting the dashboard on demand.");
}

static async Task ManualBackfillRechecksArchivedTailAsync()
{
    var root = Path.Combine(Path.GetTempPath(), $"tokenscope-recheck-{Guid.NewGuid():N}");
    var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
    var archive = Directory.CreateDirectory(Path.Combine(root, "archived_sessions")).FullName;
    using var gate = new SemaphoreSlim(1, 1);
    using var lifetime = new CancellationTokenSource();
    try
    {
        const string id = "71000000-0000-0000-0000-000000000072";
        var file = Path.Combine(archive, $"rollout-{id}.jsonl");
        var meta = System.Text.Json.JsonSerializer.Serialize(new {
            timestamp = DateTimeOffset.UtcNow.AddHours(-2), type = "session_meta",
            payload = new { id, source = "vscode", cwd = sessions }
        });
        const string tail = "{\"type\":\"event_msg\"";
        await File.WriteAllTextAsync(file, meta + "\n" + tail);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        var db = new TelemetryRepository(Path.Combine(root, "test.db"));
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await settings.SaveAsync(settings.Current with { HistoryBackfillEnabled = true, HistoryBackfillOnlyWhenIdle = false });
        var history = new CodexHistoryBackfill(new CodexEventParser(), db);
        var sweep = HistoryBackfillOptions.FromSettings(sessions, settings.Current) with
            { AdditionalSessionsRoots = [archive], ScheduledSweep = true };
        var first = await history.RunBatchAsync(sweep, true);
        var checkpoint = (await db.GetHistoryBackfillCheckpointsAsync())[file];
        var second = await history.RunBatchAsync(sweep, true);
        Expect(first.FilesTouched == 1 && checkpoint.PendingReason == "incomplete_tail"
            && second.FilesTouched == 0, "Expected the scheduled sweep to leave a quiet archived tail alone.");

        // Exercise the same coordinator as the dashboard button, including lane selection.
        var app = (TokenScope.App.App)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(TokenScope.App.App));
        SetPrivateField(app, "_appDataPath", root);
        SetPrivateField(app, "_settings", settings);
        SetPrivateField(app, "_lifetime", lifetime);
        SetPrivateField(app, "_historyBackfillSchedulingGate", gate);
        SetPrivateField(app, "_runtimeMetrics", new RuntimeOperationMetrics());
        SetPrivateField(app, "_historyBackfill", history);
        SetPrivateField(app, "_quotaHistoryBackfill", new CodexQuotaHistoryBackfill(new CodexEventParser(), db));
        var method = typeof(TokenScope.App.App).GetMethod("RunHistoryBackfillNowAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var manual = await (Task<HistoryBackfillBatchResult>)method.Invoke(app,
            [sessions, archive, CancellationToken.None])!;
        Expect(!manual.ActiveLane && manual.FilesTouched == 1 && manual.BytesInspected >= tail.Length,
            $"Manual App backfill skipped the archived tail (active={manual.ActiveLane}, touched={manual.FilesTouched}, bytes={manual.BytesInspected}).");
        var last = await history.RunBatchAsync(sweep, true);
        Expect(last.FilesTouched == 0 && (await db.GetHistoryBackfillCheckpointsAsync())[file] == checkpoint,
            "Manual recheck rewrote an unchanged checkpoint or caused repeated automatic scans.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task AutomaticBackfillRechecksIdleAfterGateWaitAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-auto-backfill-gate-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessionsRoot);
    var repository = new TelemetryRepository(Path.Combine(root, "scheduler.db"));
    await repository.InitializeAsync();
    var settings = new SettingsStore(Path.Combine(root, "settings.json"));
    await settings.SaveAsync(
        settings.Current with
        {
            HistoryBackfillEnabled = true,
            HistoryBackfillOnlyWhenIdle = true,
            HistoryBackfillMaxFilesPerBatch = 1,
            HistoryBackfillMaxMiBPerBatch = 16,
            HistoryBackfillChunkMiB = 4,
            HistoryBackfillDelayMilliseconds = 0,
            HistoryBackfillMinimumFileAgeSeconds = 0
        });

    var app = (TokenScope.App.App)
        System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(TokenScope.App.App));
    var runtimeMetrics = new RuntimeOperationMetrics();
    var processMonitor = new CodexProcessMonitor();
    var schedulingGate = new SemaphoreSlim(1, 1);
    var lifetime = new CancellationTokenSource();
    SetPrivateField(app, "_appDataPath", root);
    SetPrivateField(app, "_runtimeMetrics", runtimeMetrics);
    SetPrivateField(app, "_processMonitor", processMonitor);
    SetPrivateField(app, "_historyBackfillSchedulingGate", schedulingGate);
    SetPrivateField(app, "_lifetime", lifetime);
    SetPrivateField(app, "_logGate", new SemaphoreSlim(1, 1));
    SetPrivateField(
        processMonitor,
        "_cached",
        new ProcessOverview(
            DateTimeOffset.UtcNow.AddHours(1),
            0,
            0,
            Array.Empty<ProcessSnapshot>()));
    var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = sessionsRoot,
            EnableFileSystemWatcher = false,
            WarmSessionLimit = 0,
            RuntimeMetrics = runtimeMetrics
        },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);
    var history = new CodexHistoryBackfill(
        new CodexEventParser(),
        repository,
        collector.SourcePathStatuses);
    SetPrivateField(app, "_settings", settings);
    SetPrivateField(app, "_collector", collector);
    SetPrivateField(app, "_historyBackfill", history);
    SetPrivateField(app, "_quotaHistoryBackfill", new CodexQuotaHistoryBackfill(new CodexEventParser(), repository));

    var loopMethod = typeof(TokenScope.App.App).GetMethod(
                         "RunHistoryBackfillLoopAsync",
                         System.Reflection.BindingFlags.Instance
                         | System.Reflection.BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException(
                         "The automatic history scheduler method was not found.");
    var markActivity = typeof(RuntimeOperationMetrics).GetMethod(
                           "MarkCodexActivity",
                           System.Reflection.BindingFlags.Instance
                           | System.Reflection.BindingFlags.NonPublic)
                       ?? throw new InvalidOperationException(
                           "The durable Codex activity signal method was not found.");
    var gateHeld = false;
    Task? schedulerTask = null;
    try
    {
        await schedulingGate.WaitAsync();
        gateHeld = true;
        schedulerTask = loopMethod.Invoke(
                            app,
                            new object?[] { sessionsRoot, null }) as Task
                        ?? throw new InvalidOperationException(
                            "The automatic history scheduler did not return a Task.");

        async Task<HistoryBackfillSchedulerStatus> WaitForStateAsync(
            string expected,
            TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (DateTimeOffset.UtcNow < deadline)
            {
                var status = GetPrivateField<HistoryBackfillSchedulerStatus?>(
                    app,
                    "_historyBackfillSchedulerStatus");
                if (string.Equals(
                        status?.State,
                        expected,
                        StringComparison.Ordinal))
                {
                    return status
                           ?? throw new InvalidOperationException(
                               $"The scheduler lost state '{expected}'.");
                }

                if (schedulerTask.IsCompleted)
                {
                    await schedulerTask;
                    throw new InvalidOperationException(
                        $"The automatic history scheduler stopped before '{expected}'.");
                }

                await Task.Delay(20);
            }

            throw new TimeoutException(
                $"The automatic history scheduler did not reach '{expected}'.");
        }

        var queued = await WaitForStateAsync(
            "queued",
            TimeSpan.FromSeconds(35));
        Expect(
            queued.LastAttemptAt is null,
            "A queued automatic batch was reported as already attempted.");
        markActivity.Invoke(runtimeMetrics, null);
        Expect(
            collector.HasRecentSourceActivity(TimeSpan.FromMinutes(2)),
            "The gate-wait fixture did not establish recent source activity.");

        schedulingGate.Release();
        gateHeld = false;
        var waiting = await WaitForStateAsync(
            "waiting_for_idle",
            TimeSpan.FromSeconds(5));
        Expect(
            waiting.LastResult == "waiting_for_idle",
            "The scheduler did not report the post-gate WaitingForIdle result.");
        await settings.SaveAsync(settings.Current with { HistoryBackfillOnlyWhenIdle = false });
        var completedSweep = await WaitForStateAsync("complete", TimeSpan.FromSeconds(12));
        Expect(
            completedSweep.NextAttemptAt > DateTimeOffset.UtcNow.AddSeconds(12),
            "The completed sweep fixture was not in a backoff longer than the discovery deadline.");
        const string sessionId = "71000000-0000-0000-0000-000000000071";
        var source = Path.Combine(sessionsRoot, $"rollout-{sessionId}.jsonl");
        var at = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("O");
        await File.WriteAllLinesAsync(source, new[] {
            System.Text.Json.JsonSerializer.Serialize(new { timestamp = at, type = "session_meta", payload = new { id = sessionId, source = "vscode", cwd = sessionsRoot } }),
            System.Text.Json.JsonSerializer.Serialize(new { timestamp = at, type = "event_msg", payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = 20, output_tokens = 10, total_tokens = 30 }, last_token_usage = new { input_tokens = 20, output_tokens = 10, total_tokens = 30 } } } })
        });
        await File.AppendAllTextAsync(source, System.Text.Json.JsonSerializer.Serialize(new {
            timestamp = at, type = "event_msg", payload = new { type = "token_count", info = (object?)null,
                rate_limits = new { primary = new { used_percent = 43d, window_minutes = 10080,
                    resets_at = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds() }, plan_type = "pro" } }
        }) + "\n");
        var appendDeadline = DateTimeOffset.UtcNow.AddSeconds(12);
        var appended = false;
        var quotaPublished = false;
        // One scheduler turn commits the token batch, then the quota batch. A complete checkpoint alone can be
        // seen between the two, so wait for both under the same deadline.
        while (DateTimeOffset.UtcNow < appendDeadline)
        {
            var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
            appended = checkpoints.TryGetValue(source, out var checkpoint) && checkpoint.State == "complete";
            quotaPublished = (await repository.GetQuotaHistoryAsync(1)).Points.Any(p => p.UsedPercent == 43d);
            if (appended && quotaPublished) break;
            await Task.Delay(50);
        }
        Expect(appended, "A completed sweep did not automatically discover new usage within 12 seconds.");
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 30, "Automatic follow-up replay did not publish the new exact usage.");
        Expect(quotaPublished, "Automatic token catch-up omitted its historical percentage observations.");

    }
    finally
    {
        if (gateHeld)
        {
            try
            {
                schedulingGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (!lifetime.IsCancellationRequested)
        {
            lifetime.Cancel();
        }
        if (schedulerTask is not null)
        {
            await schedulerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await collector.DisposeAsync();
        SqliteConnection.ClearAllPools();
        await DeleteDirectoryWithRetryAsync(root);
    }
}

static T GetPrivateField<T>(object target, string name)
{
    var field = target.GetType().GetField(
                    name,
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException(
                    $"Private field '{name}' was not found on {target.GetType().Name}.");
    return (T)field.GetValue(target)!;
}

static void SetPrivateField<T>(object target, string name, T value)
{
    var field = target.GetType().GetField(
                    name,
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException(
                    $"Private field '{name}' was not found on {target.GetType().Name}.");
    field.SetValue(target, value);
}

static async Task DeleteDirectoryWithRetryAsync(string path)
{
    for (var attempt = 0; attempt < 5; attempt++)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return;
        }
        catch (IOException) when (attempt < 4)
        {
            await Task.Delay(100 * (attempt + 1));
        }
        catch (UnauthorizedAccessException) when (attempt < 4)
        {
            await Task.Delay(100 * (attempt + 1));
        }
    }
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
