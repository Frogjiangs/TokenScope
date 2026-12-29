using System.IO.Pipes;
using System.Reflection;
using System.Text;
using TokenScope.App.Desktop;
using TokenScope.Core.Configuration;

/// <summary>
/// Cross-platform verification that SingleInstanceIpc detaches completely from
/// any single-threaded UI SynchronizationContext so synchronous disposal in
/// direct WPF OnExit / WM_QUERYENDSESSION cannot deadlock.
/// </summary>
internal static class SingleInstanceIpcSpecs
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private sealed class NonPumpingUiSyncContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private int _posts;

        public int PostCount => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            lock (_queue)
            {
                _queue.Enqueue((d, state));
            }
        }

        public void DrainAll()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_queue)
                {
                    if (_queue.Count == 0) return;
                    item = _queue.Dequeue();
                }

                item.Callback(item.State);
            }
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Task? GetServerTask(SingleInstanceIpc ipc) =>
        (Task?)typeof(SingleInstanceIpc).GetField("_serverTask", Any)!.GetValue(ipc);

    private static async Task WaitForServerActiveAsync(SingleInstanceIpc ipc)
    {
        var server = GetServerTask(ipc);
        Expect(server is not null, "Start() did not initialize _serverTask.");
        // Give the thread-pool listener a moment to open the named pipe and enter WaitForConnectionAsync.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (server!.IsCompleted)
            {
                throw new InvalidOperationException($"IPC listener ended prematurely with status {server.Status}.");
            }

            await Task.Delay(25).ConfigureAwait(false);
            if (!server.IsCompleted) break;
        }
    }

    public static async Task DisposeUnderBlockedSyncContextDoesNotDeadlockAsync()
    {
        var pipeName = $"ts-ipc-{Guid.NewGuid():N}";
        var uiContext = new NonPumpingUiSyncContext();
        var previous = SynchronizationContext.Current;
        SingleInstanceIpc? ipc = null;
        Task? disposeTask = null;
        try
        {
            SynchronizationContext.SetSynchronizationContext(uiContext);
            ipc = new SingleInstanceIpc(pipeName, static _ => { });
            ipc.Start();
            SynchronizationContext.SetSynchronizationContext(previous);

            // Wait briefly so the listener is parked inside WaitForConnectionAsync.
            await WaitForServerActiveAsync(ipc).ConfigureAwait(false);

            // Re-establish the blocked UI SynchronizationContext before calling DisposeAsync().AsTask().Wait(...),
            // matching App.OnExit() blocking the WPF UI thread synchronously without pumping the dispatcher.
            SynchronizationContext.SetSynchronizationContext(uiContext);
            disposeTask = ipc.DisposeAsync().AsTask();
            var finished = disposeTask.Wait(TimeSpan.FromSeconds(2));
            SynchronizationContext.SetSynchronizationContext(previous);
            if (!finished)
            {
                throw new InvalidOperationException(
                    $"SingleInstanceIpc.DisposeAsync deadlocked under a non-pumping UI SynchronizationContext " +
                    $"(postedCallbacks={uiContext.PostCount}, serverStatus={GetServerTask(ipc)?.Status}).");
            }

            disposeTask.GetAwaiter().GetResult();
            Expect(uiContext.PostCount == 0,
                $"SingleInstanceIpc posted {uiContext.PostCount} continuation(s) back to the UI SynchronizationContext.");
            Expect(GetServerTask(ipc)?.IsCompletedSuccessfully == true,
                $"Expected IPC listener task to complete cleanly, got {GetServerTask(ipc)?.Status}.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            if (disposeTask is { IsCompleted: false })
            {
                // Drain queued continuations so a red baseline run exits cleanly instead of hanging.
                var drainDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
                while (!disposeTask.IsCompleted && DateTimeOffset.UtcNow < drainDeadline)
                {
                    uiContext.DrainAll();
                    Thread.Sleep(10);
                }
            }
        }
    }

    public static async Task CommandDeliveryAndPartialLineCancelOffUiSyncContextAsync()
    {
        var pipeName = $"ts-ipc-cmd-{Guid.NewGuid():N}";
        var uiContext = new NonPumpingUiSyncContext();
        var previous = SynchronizationContext.Current;
        var received = new TaskCompletionSource<SingleInstanceCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listenerThreadSyncContextWasNull = false;
        Task? disposeTask = null;
        NamedPipeClientStream? partialClient = null;
        try
        {
            SynchronizationContext.SetSynchronizationContext(uiContext);
            var ipc = new SingleInstanceIpc(pipeName, command =>
            {
                listenerThreadSyncContextWasNull = SynchronizationContext.Current is null;
                received.TrySetResult(command);
            });
            ipc.Start();
            SynchronizationContext.SetSynchronizationContext(previous);

            // Send a full command from a background task and verify it arrives cleanly off the UI sync context.
            var delivered = await Task.Run(() =>
                SingleInstanceIpc.TrySendAsync(pipeName, SingleInstanceCommand.ShowCompact, TimeSpan.FromSeconds(3)))
                .ConfigureAwait(false);
            Expect(delivered, "SingleInstanceIpc.TrySendAsync failed to deliver ShowCompact.");
            var command = await received.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            Expect(command == SingleInstanceCommand.ShowCompact, $"Expected ShowCompact, got {command}.");
            Expect(listenerThreadSyncContextWasNull,
                "IPC dispatch callback ran under a captured SynchronizationContext instead of a thread-pool thread.");

            // Connect a second client that writes a half-written line (no newline) and stays open,
            // then synchronously dispose under the blocked UI SynchronizationContext.
            partialClient = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await partialClient.ConnectAsync(3_000).ConfigureAwait(false);
            var partialBytes = Encoding.UTF8.GetBytes("show-co");
            await partialClient.WriteAsync(partialBytes).ConfigureAwait(false);
            await partialClient.FlushAsync().ConfigureAwait(false);
            await Task.Delay(50).ConfigureAwait(false);

            SynchronizationContext.SetSynchronizationContext(uiContext);
            disposeTask = ipc.DisposeAsync().AsTask();
            var finished = disposeTask.Wait(TimeSpan.FromSeconds(2));
            SynchronizationContext.SetSynchronizationContext(previous);
            if (!finished)
            {
                throw new InvalidOperationException(
                    $"SingleInstanceIpc.DisposeAsync deadlocked while cancelling a half-written client line " +
                    $"(postedCallbacks={uiContext.PostCount}, serverStatus={GetServerTask(ipc)?.Status}).");
            }

            disposeTask.GetAwaiter().GetResult();
            Expect(uiContext.PostCount == 0,
                $"SingleInstanceIpc posted {uiContext.PostCount} continuation(s) to the UI SynchronizationContext during command/partial-line shutdown.");

            // Second disposal must be idempotent without ObjectDisposedException.
            await ipc.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            partialClient?.Dispose();
            if (disposeTask is { IsCompleted: false })
            {
                var drainDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
                while (!disposeTask.IsCompleted && DateTimeOffset.UtcNow < drainDeadline)
                {
                    uiContext.DrainAll();
                    Thread.Sleep(10);
                }
            }
        }
    }
}
