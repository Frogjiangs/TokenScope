using System.Reflection;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class RuntimeInfrastructureSpecs
{
    public static async Task RuntimeMetricsAreBoundedAsync()
    {
        var metrics = new RuntimeOperationMetrics(
            recentEventCapacity: 3,
            maximumOperationNames: 2);

        await metrics.MeasureAsync("alpha", () => Task.CompletedTask);
        try
        {
            await metrics.MeasureAsync(
                "beta",
                static () => Task.FromException(new InvalidOperationException("fixture")));
        }
        catch (InvalidOperationException)
        {
        }

        await metrics.MeasureAsync("gamma", () => Task.CompletedTask);
        await metrics.MeasureAsync("delta", () => Task.CompletedTask);

        var snapshot = metrics.Snapshot();
        Expect(snapshot.RecentEvents.Count == 3, "The runtime event ring exceeded its capacity.");
        Expect(
            snapshot.Operations.Count == 3
            && snapshot.Operations.Any(static item => item.Operation == "runtime.other"),
            "Overflow operation names were not collapsed into the bounded bucket.");
        Expect(
            snapshot.Operations.Single(static item => item.Operation == "beta")
                .FailureCount == 1,
            "A failed operation was not accounted separately.");
        Expect(
            snapshot.DroppedOperationNames == 2,
            "Dropped operation-name accounting did not remain explicit.");
    }

    public static async Task MaintenanceLeaseSerializesAsync()
    {
        var metrics = new RuntimeOperationMetrics();
        using var coordinator = new BackgroundMaintenanceCoordinator(metrics);
        await using var first = await coordinator.AcquireAsync("first");
        var secondTask = coordinator.AcquireAsync("second").AsTask();
        await Task.Delay(40);
        Expect(!secondTask.IsCompleted, "Concurrent heavyweight maintenance was not serialized.");

        await first.DisposeAsync();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
        var snapshot = metrics.Snapshot();
        Expect(
            snapshot.Operations.Any(
                static item => item.Operation == "maintenance.second.wait"
                    && item.Count == 1),
            "Maintenance wait time was not recorded.");
    }

    public static Task SourcePathStatusesCanBeReleasedAsync()
    {
        var registry = new SourcePathStatusRegistry();
        var path = Path.Combine(Path.GetTempPath(), "tokenscope-deleted-source.jsonl");
        registry.RecordFailure("collector", path, "read", new IOException("fixture"));
        registry.RecordFailure("history", path, "read", new IOException("fixture"));

        var removed = registry.RemovePath("collector", path);
        Expect(removed == 1, "Collector source status was not released.");
        Expect(
            registry.Snapshot().Count == 1
            && registry.Snapshot()[0].Scope == "history",
            "Path cleanup removed an unrelated maintenance scope.");
        return Task.CompletedTask;
    }

    public static async Task DashboardConstructorFailureDoesNotSubscribeAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-runtime-infrastructure-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root, "host.db"));
            await repository.InitializeAsync();
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = Path.Combine(root, "sessions"),
                    EnableFileSystemWatcher = false
                },
                new TelemetryIngestor(new CodexEventParser(), repository),
                repository);
            var settings = new SettingsStore(Path.Combine(root, "settings.json"));
            var dataChangedField = typeof(CodexCollector).GetField(
                "DataChanged",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Expect(dataChangedField is not null, "The collector event field was not found.");
            var subscriptionsBefore = CountSubscriptions(
                dataChangedField!.GetValue(collector));

            try
            {
                _ = new LocalDashboardHost(
                    repository,
                    collector,
                    settings,
                    new CodexProcessMonitor(),
                    Path.Combine(root, "wwwroot"),
                    dashboardIdleResourceReleaseDelay: TimeSpan.Zero);
                throw new InvalidOperationException(
                    "The dashboard accepted an invalid idle-release delay.");
            }
            catch (ArgumentOutOfRangeException)
            {
            }

            var subscriptionsAfter = CountSubscriptions(
                dataChangedField.GetValue(collector));
            Expect(
                subscriptionsAfter == subscriptionsBefore,
                "A failed dashboard construction leaked a collector subscription.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
        }
    }

    private static int CountSubscriptions(object? value) =>
        value is MulticastDelegate callback
            ? callback.GetInvocationList().Length
            : 0;

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
