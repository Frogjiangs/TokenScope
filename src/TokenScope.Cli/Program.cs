using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

if (args.Any(argument => argument.Equals("--fixture-root", StringComparison.OrdinalIgnoreCase)
    || argument.StartsWith("--fixture-root=", StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine("--fixture-root is only supported by the TokenScope desktop host. "
        + "For fixture diagnostics use status or doctor with --data-dir and no --fixture-root.");
    return 2;
}

var readOnlyStatus = await ReadOnlyStatusCommand.TryRunAsync(
    args,
    Console.Out,
    Console.Error);
if (readOnlyStatus.Handled)
{
    return readOnlyStatus.ExitCode;
}

var accountingRebuild = await AccountingRebuildPlanCommand.TryRunAsync(
    args,
    Console.Out,
    Console.Error);
if (accountingRebuild.Handled)
{
    return accountingRebuild.ExitCode;
}

var fingerprintMaintenance =
    await HistoryFingerprintMaintenanceCommand.TryRunAsync(
        args,
        Console.Out,
        Console.Error);
if (fingerprintMaintenance.Handled)
{
    return fingerprintMaintenance.ExitCode;
}

var quotaReconcile = await QuotaReconcileCommand.TryRunAsync(
    args,
    Console.Out,
    Console.Error);
if (quotaReconcile.Handled)
{
    return quotaReconcile.ExitCode;
}

var options = CommandLineOptions.Parse(args);
var databasePath = Path.Combine(options.DataDirectory, "tokenscope.db");
DatabaseProcessLease writer;
try
{
    if (options.EndpointFile is { } endpointFile)
        FixtureSources.ValidateDataDirectory(Path.GetDirectoryName(Path.GetFullPath(endpointFile)), fixture: null);
    writer = DatabaseProcessLease.AcquireWriter(databasePath);
}
catch (Exception exception) when (exception is ArgumentException or InvalidDataException or JsonException)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}
using var databaseProcessLease = writer;
var settingsPath = Path.Combine(options.DataDirectory, "settings.json");
var endpointPath = options.EndpointFile;
var endpointTemporaryPath = endpointPath is null ? null : endpointPath + ".tmp";
var pendingRepair = await TelemetryRepository.ApplyPendingDatabaseRepairAsync(databasePath);
if (pendingRepair.State is not "none")
{
    Console.WriteLine(
        JsonSerializer.Serialize(
            new
            {
                eventName = "database_repair",
                pendingRepair.State,
                pendingRepair.Applied,
                pendingRepair.RolledBack,
                pendingRepair.ErrorCode
            }));
}
if (pendingRepair.UnsafeToContinue)
{
    Console.Error.WriteLine(
        JsonSerializer.Serialize(
            new
            {
                eventName = "database_repair_blocked_startup",
                pendingRepair.State,
                pendingRepair.ErrorCode,
                unsafeToContinue = true
            }));
    return 3;
}
var runtimeMetrics = new RuntimeOperationMetrics();
using var maintenanceCoordinator =
    new BackgroundMaintenanceCoordinator(runtimeMetrics);
var repository = new TelemetryRepository(
    databasePath,
    maintenanceCoordinator: maintenanceCoordinator);
await repository.InitializeAsync();
var settingsStore = new SettingsStore(settingsPath);
if (settingsStore.Current.CaptureMessageContent != options.CaptureContent)
{
    await settingsStore.SaveAsync(
        settingsStore.Current with { CaptureMessageContent = options.CaptureContent });
}

var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
await using var collector = new CodexCollector(
    new CodexCollectorOptions
    {
        SessionsRoot = options.SessionsRoot,
        CaptureMessageContent = options.CaptureContent,
        CaptureColdMessageContent = options.CaptureContent,
        WarmSessionLimit = options.WarmSessionLimit,
        ColdIndexDelayMilliseconds = options.ColdIndexDelayMilliseconds,
        RuntimeMetrics = runtimeMetrics,
        MaintenanceCoordinator = maintenanceCoordinator
    },
    ingestor,
    repository);
await using var sessionTitleMaintenance =
    new SessionTitleMaintenanceService(
        repository,
        new CodexSessionTitleIndex(
            repository,
            CodexSessionTitleIndex.GetDefaultIndexPath()),
        maintenanceCoordinator: maintenanceCoordinator);
await sessionTitleMaintenance.StartAsync();
await using var host = new LocalDashboardHost(
    repository,
    collector,
    settingsStore,
    new CodexProcessMonitor(),
    Path.Combine(AppContext.BaseDirectory, "wwwroot"),
    sessionTitleMaintenance: sessionTitleMaintenance,
    runtimeMetrics: runtimeMetrics,
    maintenanceCoordinator: maintenanceCoordinator);
await host.StartAsync();

var dashboardUri = host.GetDashboardUri();
if (endpointPath is not null)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(endpointPath))!);
    await File.WriteAllTextAsync(endpointTemporaryPath!, dashboardUri.AbsoluteUri);
    File.Move(endpointTemporaryPath!, endpointPath, overwrite: true);
}

Console.WriteLine(
    JsonSerializer.Serialize(
        new
        {
            eventName = "host_started",
            baseUrl = host.BaseUri?.AbsoluteUri,
            endpointFile = endpointPath,
            sessionsRoot = options.SessionsRoot,
            warmSessionLimit = options.WarmSessionLimit,
            captureContent = options.CaptureContent
        }));

using var lifetime = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    lifetime.Cancel();
};
var collectorTask = collector.StartAsync(lifetime.Token);
try
{
    if (options.DurationSeconds > 0)
    {
        await Task.Delay(TimeSpan.FromSeconds(options.DurationSeconds), lifetime.Token);
    }
    else
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
    }
}
catch (OperationCanceledException)
{
}
finally
{
    try
    {
        lifetime.Cancel();
        await collector.StopAsync();
        try
        {
            await collectorTask;
        }
        catch (OperationCanceledException)
        {
        }

        await host.StopAsync();

        var overview = await repository.GetOverviewAsync();
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    eventName = "host_stopped",
                    overview.Codex.IndexedSessions,
                    overview.Codex.ActiveSessionCount,
                    overview.Codex.TotalIndexedTokens,
                    overview.Codex.QuotaUsedPercent,
                    overview.Codex.IndexCoveragePercent,
                    diagnostics = overview.Diagnostics.Select(
                        item => new
                        {
                            item.SourceId,
                            item.State,
                            item.ParsedEvents,
                            item.ParseErrors,
                            item.CoveragePercent
                        })
                }));
    }
    finally
    {
        try
        {
            if (endpointPath is not null && File.Exists(endpointPath))
            {
                File.Delete(endpointPath);
            }
        }
        finally
        {
            try
            {
                if (endpointTemporaryPath is not null
                    && File.Exists(endpointTemporaryPath))
                {
                    File.Delete(endpointTemporaryPath);
                }
            }
            finally
            {
                await repository.StopDerivedReadModelRefreshAsync();
            }
        }
    }
}

return 0;

internal sealed record CommandLineOptions(
    string SessionsRoot,
    string DataDirectory,
    string? EndpointFile,
    int DurationSeconds,
    int WarmSessionLimit,
    int ColdIndexDelayMilliseconds,
    bool CaptureContent)
{
    public static CommandLineOptions Parse(string[] arguments)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var key = argument[2..];
            var value = index + 1 < arguments.Length && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal)
                ? arguments[++index]
                : "true";
            values[key] = value;
        }

        var dataDirectory = Get(values, "data-dir")
            ?? Path.Combine(Path.GetTempPath(), "tokenscope-cli");
        return new CommandLineOptions(
            Get(values, "sessions-root")
            ?? CodexPathResolver.GetSessionsRoot(),
            Path.GetFullPath(dataDirectory),
            Get(values, "endpoint-file"),
            ParseInt(values, "duration", 30, 0, 86400),
            ParseInt(values, "warm", 16, 1, 512),
            ParseInt(values, "cold-delay", 100, 0, 10000),
            ParseBool(values, "capture-content", false));
    }

    private static string? Get(IReadOnlyDictionary<string, string> values, string key)
    {
        return values.TryGetValue(key, out var value) ? value : null;
    }

    private static int ParseInt(
        IReadOnlyDictionary<string, string> values,
        string key,
        int fallback,
        int minimum,
        int maximum)
    {
        return values.TryGetValue(key, out var raw) && int.TryParse(raw, out var value)
            ? Math.Clamp(value, minimum, maximum)
            : fallback;
    }

    private static bool ParseBool(
        IReadOnlyDictionary<string, string> values,
        string key,
        bool fallback)
    {
        return values.TryGetValue(key, out var raw) && bool.TryParse(raw, out var value)
            ? value
            : fallback;
    }
}
