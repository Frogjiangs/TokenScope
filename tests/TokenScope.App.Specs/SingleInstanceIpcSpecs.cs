using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using TokenScope.App.Desktop;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

internal static partial class NativeWindowSpecs
{
    internal static readonly (string Name, Func<Task> Run)[] IpcExit =
    [
        ("single-instance IPC stops in direct OnExit without a dispatcher pump and leaves stopped_at null", () => IpcExitAsync(disposeFirst: false, withPartialClient: false)),
        ("single-instance IPC stops in direct OnExit with a half-written client line", () => IpcExitAsync(disposeFirst: false, withPartialClient: true)),
        ("single-instance IPC stops asynchronously before normal OnExit", () => IpcExitAsync(disposeFirst: true, withPartialClient: false)),
        ("background dashboard preload leaves StartupReadAhead completed", BackgroundDashboardPreloadDoesNotGateStartupReadAheadAsync),
    ];

    private static Task IpcExitAsync(bool disposeFirst, bool withPartialClient) => OnPrivateDesktop(root =>
    {
        Expect(SynchronizationContext.Current is DispatcherSynchronizationContext,
            "Start must run under the WPF dispatcher context.");

        var journal = new RuntimeJournal(Path.Combine(root, "runtime-journal.db"));
        journal.StartRunAsync("direct-exit-spec", Environment.ProcessId, "spec", "isolated")
            .GetAwaiter()
            .GetResult();

        // Supply just the fields OnExit touches. Never construct or run an Application.
        var app = RuntimeHelpers.GetUninitializedObject(typeof(TokenScope.App.App));
        Set(app, "_lifetime", new CancellationTokenSource());
        Set(app, "_logGate", new SemaphoreSlim(1, 1));
        Set(app, "_dashboardStartGate", new SemaphoreSlim(1, 1));
        Set(app, "_historyBackfillSchedulingGate", new SemaphoreSlim(1, 1));
        Set(app, "_runtimeJournal", journal);
        var exit = app.GetType().GetMethod("OnExit", Any)!.CreateDelegate<Action<ExitEventArgs>>(app);
        var args = (ExitEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(ExitEventArgs));

        var pipeName = $"TokenScope.Specs.Ipc.{Guid.NewGuid():N}";
        var dispatched = 0;
        var ipc = new SingleInstanceIpc(pipeName, _ => Interlocked.Increment(ref dispatched));
        ipc.Start();
        var server = (Task)Get(ipc, "_serverTask")!;
        Expect(!server.IsCompleted, $"Expected a pending IPC listener, got {server.Status}.");

        NamedPipeClientStream? partialClient = null;
        try
        {
            if (withPartialClient)
            {
                partialClient = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.Out,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                var connect = partialClient.ConnectAsync(3_000);
                Expect(Pump(() => connect.IsCompleted, 4_000), "Partial IPC client did not connect.");
                connect.GetAwaiter().GetResult();
                var write = partialClient.WriteAsync(Encoding.UTF8.GetBytes("show-co")).AsTask();
                Expect(Pump(() => write.IsCompleted, 2_000), "Partial IPC write did not complete.");
                write.GetAwaiter().GetResult();
                partialClient.Flush();
                Pump(() => false, 40);
            }

            if (disposeFirst)
            {
                // ExitApplicationAsync awaits disposal and leaves the IPC field null for OnExit.
                var stop = ipc.DisposeAsync().AsTask();
                Expect(Pump(() => stop.IsCompleted, 5_000), "Asynchronous IPC disposal timed out.");
                stop.GetAwaiter().GetResult();
            }
            else
            {
                Set(app, "_singleInstanceIpc", ipc);
            }

            var dispatcher = Dispatcher.CurrentDispatcher;
            DispatcherOperation? firstPost = null;
            dispatcher.Hooks.OperationPosted += (_, e) => Interlocked.CompareExchange(ref firstPost, e.Operation, null);

            // OnExit catches errors from wait, including an interrupt. Check the deadline
            // independently, and interrupt only this spec's private STA if it blocks.
            var clock = Stopwatch.StartNew();
            using var deadline = new CancellationTokenSource(5_000);
            using (deadline.Token.Register(Thread.CurrentThread.Interrupt))
            {
                exit(args);
            }
            clock.Stop();
            var timedOut = deadline.IsCancellationRequested || clock.ElapsedMilliseconds > 5_000;
            if (timedOut || !server.IsCompleted)
            {
                var post = Volatile.Read(ref firstPost);
                var before = $"server={server.Status}, dispatcher={post?.Status}";
                // Drain the queued cancellation only after recording the failure.
                var drain = dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                Expect(Pump(() => server.IsCompleted && drain.Task.IsCompleted, 2_000),
                    $"IPC did not drain within 2 s after OnExit ({before}).");
                throw new InvalidOperationException(
                    $"OnExit took {clock.ElapsedMilliseconds} ms (timeout={timedOut}, {before}). " +
                    $"After pumping: server={server.Status}, dispatcher={post?.Status}.");
            }
            server.GetAwaiter().GetResult();
            Expect(Get(app, "_singleInstanceIpc") is null, "OnExit retained the IPC listener.");
            Expect(Volatile.Read(ref dispatched) == 0, "A partial or idle IPC listener unexpectedly dispatched a command.");

            // Direct OnExit (used by WM_QUERYENDSESSION) must NOT stamp stopped_at,
            // so SessionGuard can recover the service if the user cancels shutdown.
            var recent = journal.GetRecentRunsAsync(1).GetAwaiter().GetResult();
            Expect(recent.Count == 1 && recent[0].StoppedAt is null,
                "Direct OnExit unexpectedly wrote stopped_at to RuntimeJournal.");
        }
        finally
        {
            partialClient?.Dispose();
        }
    }).WaitAsync(TimeSpan.FromSeconds(15));

    private static async Task BackgroundDashboardPreloadDoesNotGateStartupReadAheadAsync()
    {
        var root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"tokenscope-preload-{Guid.NewGuid():N}")).FullName;
        try
        {
            var dbPath = Path.Combine(root, "tokenscope.db");
            var claudePath = Path.Combine(root, "claude-code.db");
            var repository = new TelemetryRepository(dbPath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            await File.WriteAllBytesAsync(claudePath, new byte[64 * 1024]);

            var metrics = new RuntimeOperationMetrics();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var preload = TokenScope.App.App.StartBackgroundDashboardPreload(
                dbPath,
                metrics,
                stop.Token,
                initialDelay: TimeSpan.Zero);

            // StartupReadAhead must stay completed so first-screen queries never await the sequential scan.
            var readAhead = (Task)typeof(TelemetryRepository)
                .GetProperty("StartupReadAhead", Any)!
                .GetValue(repository)!;
            Expect(readAhead.IsCompletedSuccessfully,
                "Background dashboard preload unexpectedly gated TelemetryRepository.StartupReadAhead.");

            await preload.WaitAsync(TimeSpan.FromSeconds(5));
            var ops = metrics.Snapshot().Operations.Select(static o => o.Operation).ToHashSet(StringComparer.Ordinal);
            Expect(ops.Contains("startup.sequential.codex") && ops.Contains("startup.sequential.claude"),
                $"Background preload did not record expected sequential warm-up operations: {string.Join(", ", ops)}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; attempt < 5 && Directory.Exists(root); attempt++)
            {
                try { Directory.Delete(root, recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(200);
                }
            }
        }
    }
}
