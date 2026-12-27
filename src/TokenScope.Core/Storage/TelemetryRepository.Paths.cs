namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    internal Task StartupReadAhead { get; private set; } = Task.CompletedTask;

    // Touch only the main files, never interpret a WAL outside SQLite.
    // The launcher's readiness, live writers and HTTP pool do not await this task.
    public Task PreloadDashboardFilesAsync(Monitoring.RuntimeOperationMetrics metrics, CancellationToken token)
    {
        // Run on a separate worker but do not demote this *sequential* pass
        // behind random index probes. Only cold derived readers join the gate.
        var task = Task.Run(async () =>
        {
            var buffer = new byte[1024 * 1024];
            foreach (var (file, operation) in new[]
            {
                (_databasePath, "startup.sequential.codex"),
                (Path.Combine(DatabaseDirectory, "claude-code.db"), "startup.sequential.claude")
            })
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    await metrics.MeasureAsync(operation, () =>
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                        var through = stream.Length;
                        while (stream.Position < through && !token.IsCancellationRequested &&
                            stream.Read(buffer, 0, (int)Math.Min(through - stream.Position, buffer.Length)) != 0) { }
                        return Task.CompletedTask;
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Failure is counted by runtime metrics; the canonical reader still owns availability.
                }
            }
        }, token);
        StartupReadAhead = Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30), token));
        return task;
    }

    internal string DatabaseDirectory => Path.GetDirectoryName(_databasePath)!;
}
