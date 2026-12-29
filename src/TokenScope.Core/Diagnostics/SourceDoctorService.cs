using System.Security;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Diagnostics;

public sealed class SourceDoctorService
{
    private const string DiagnosticsQuerySourceId = "tokenscope-diagnostics-query";
    private readonly TelemetryRepository _repository;
    private readonly SourcePathStatusRegistry _pathStatuses;
    private readonly SettingsStore? _settings;
    private readonly Func<
        CancellationToken,
        Task<IReadOnlyList<SourceDiagnostic>>> _diagnosticsLoader;
    private readonly BackgroundMaintenanceCoordinator? _maintenanceCoordinator;
    private readonly object _inspectionSync = new();
    private readonly Dictionary<bool, InspectionFlight> _activeInspections = [];

    public SourceDoctorService(
        TelemetryRepository repository,
        SourcePathStatusRegistry pathStatuses,
        SettingsStore? settings = null,
        Func<
            CancellationToken,
            Task<IReadOnlyList<SourceDiagnostic>>>? diagnosticsLoader = null,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator = null)
    {
        _repository = repository;
        _pathStatuses = pathStatuses;
        _settings = settings;
        _diagnosticsLoader =
            diagnosticsLoader ?? repository.GetDiagnosticsAsync;
        _maintenanceCoordinator = maintenanceCoordinator;
    }

    public Task<SourceDoctorSnapshot> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        return InspectAsync(fullIntegrityCheck: false, cancellationToken);
    }

    /// <summary>
    /// The default check is intentionally light: it runs SQLite quick_check and
    /// source health. Full integrity_check is reserved for an explicit user or
    /// maintenance request because it can be expensive on large histories.
    /// </summary>
    public Task<SourceDoctorSnapshot> InspectFullAsync(
        CancellationToken cancellationToken = default)
    {
        return InspectAsync(fullIntegrityCheck: true, cancellationToken);
    }

    public Task<SourceDoctorSnapshot> InspectAsync(
        bool fullIntegrityCheck,
        CancellationToken cancellationToken = default)
    {
        InspectionFlight flight;
        lock (_inspectionSync)
        {
            if (!_activeInspections.TryGetValue(fullIntegrityCheck, out flight!)
                || flight.Cancellation.IsCancellationRequested)
            {
                flight = new InspectionFlight();
                _activeInspections[fullIntegrityCheck] = flight;
                flight.Completion = RunInspectionCycleAsync(fullIntegrityCheck, flight);
            }

            flight.WaiterCount++;
        }

        return WaitForInspectionAsync(flight, cancellationToken);
    }

    private async Task<SourceDoctorSnapshot> RunInspectionCycleAsync(
        bool fullIntegrityCheck,
        InspectionFlight flight)
    {
        // Guarantee that the flight is registered before even a synchronously
        // completing or failing inspection reaches the cleanup path.
        await Task.Yield();
        try
        {
            var cancellationToken = flight.Cancellation.Token;
            cancellationToken.ThrowIfCancellationRequested();
            await using var maintenanceLease =
                _maintenanceCoordinator is null
                    ? null
                    : await _maintenanceCoordinator.AcquireAsync(
                        fullIntegrityCheck
                            ? "doctor.inspect.full"
                            : "doctor.inspect.quick",
                        cancellationToken);
            return await InspectCoreAsync(fullIntegrityCheck, cancellationToken);
        }
        finally
        {
            lock (_inspectionSync)
            {
                if (_activeInspections.TryGetValue(
                        fullIntegrityCheck,
                        out var activeFlight)
                    && ReferenceEquals(activeFlight, flight))
                {
                    _activeInspections.Remove(fullIntegrityCheck);
                }
            }

            flight.Cancellation.Dispose();
        }
    }

    private async Task<SourceDoctorSnapshot> WaitForInspectionAsync(
        InspectionFlight flight,
        CancellationToken cancellationToken)
    {
        try
        {
            var inspection = flight.Completion
                ?? throw new InvalidOperationException(
                    "The Source Doctor inspection flight was not initialized.");
            return cancellationToken.CanBeCanceled
                ? await inspection.WaitAsync(cancellationToken)
                : await inspection;
        }
        finally
        {
            ReleaseInspectionWaiter(flight);
        }
    }

    private void ReleaseInspectionWaiter(InspectionFlight flight)
    {
        var cancelProducer = false;
        lock (_inspectionSync)
        {
            if (flight.WaiterCount <= 0)
            {
                return;
            }

            flight.WaiterCount--;
            cancelProducer = flight.WaiterCount == 0
                && flight.Completion is { IsCompleted: false };
        }

        if (!cancelProducer)
        {
            return;
        }

        try
        {
            flight.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The producer reached its completion cleanup between the lock and
            // this cancellation attempt. It no longer needs cancellation.
        }
    }

    private async Task<SourceDoctorSnapshot> InspectCoreAsync(
        bool fullIntegrityCheck,
        CancellationToken cancellationToken)
    {
        var database = await _repository.InspectDatabaseIntegrityAsync(
            fullIntegrityCheck,
            cancellationToken);
        IReadOnlyList<SourceDiagnostic> sourceDiagnostics;
        try
        {
            sourceDiagnostics = await _diagnosticsLoader(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var errorCode = ClassifyDiagnosticsQueryError(exception);
            sourceDiagnostics =
            [
                new SourceDiagnostic(
                    DiagnosticsQuerySourceId,
                    "tokenscope",
                    "degraded",
                    $"Diagnostics query unavailable: {errorCode} "
                    + $"({exception.GetType().Name}).",
                    DateTimeOffset.UtcNow,
                    ParsedEvents: 0,
                    ParseErrors: 0,
                    SkippedOversizedLines: 0,
                    CoveragePercent: 0)
            ];
        }

        var paths = _pathStatuses.Snapshot();
        var settingsLoadIssue = _settings?.LastLoadIssue;
        var recommendations = BuildRecommendations(
            database,
            paths,
            settingsLoadIssue,
            sourceDiagnostics);
        var coreState = ClassifyCoreState(
            database,
            paths,
            settingsLoadIssue,
            sourceDiagnostics);
        var optionalState = ClassifyOptionalState(sourceDiagnostics);
        return new SourceDoctorSnapshot(
            DateTimeOffset.UtcNow,
            string.Equals(coreState, "healthy", StringComparison.Ordinal)
                ? "healthy"
                : "degraded",
            database,
            paths,
            sourceDiagnostics,
            settingsLoadIssue,
            recommendations)
        {
            CoreState = coreState,
            OptionalState = optionalState,
            InspectionLevel = fullIntegrityCheck ? "full" : "quick",
            DiagnosticWrites = RuntimeDiagnosticPublisher.Read(Path.GetDirectoryName(_repository.DatabasePath)!)
        };
    }

    public Task<DatabaseRepairResult> RepairAsync(
        DatabaseRepairRequest request,
        CancellationToken cancellationToken = default)
    {
        return _repository.PrepareDatabaseRepairAsync(request, cancellationToken);
    }

    private static IReadOnlyList<string> BuildRecommendations(
        DatabaseIntegritySnapshot database,
        IReadOnlyList<SourcePathStatus> paths,
        string? settingsLoadIssue,
        IReadOnlyList<SourceDiagnostic> sourceDiagnostics)
    {
        var result = new List<string>();
        if (!string.Equals(database.State, "healthy", StringComparison.Ordinal))
        {
            result.Add(
                "Run a dry-run database repair first. A real rebuild always creates "
                + "a backup and is applied only during restart.");
        }

        var denied = paths.Count(
            static status =>
                status.State == "degraded"
                && status.ErrorCode == "access_denied");
        if (denied > 0)
        {
            result.Add(
                $"{denied} path operation(s) are access-denied. TokenScope will retry "
                + "without changing ACLs; fix ownership or permissions manually only "
                + "after confirming the exact path.");
        }

        var otherPathFailures = paths.Count(
            static status =>
                status.State == "degraded"
                && status.ErrorCode != "access_denied");
        if (otherPathFailures > 0)
        {
            result.Add(
                $"{otherPathFailures} other path operation(s) are degraded. Sibling "
                + "sources remain active and later scans will record recovery.");
        }

        if (!string.IsNullOrWhiteSpace(settingsLoadIssue))
        {
            result.Add(
                "Settings were loaded with a recovery issue. Inspect SettingsStore's "
                + "backup before replacing the current configuration.");
        }

        if (sourceDiagnostics.Any(
                static diagnostic =>
                    string.Equals(
                        diagnostic.SourceId,
                        DiagnosticsQuerySourceId,
                        StringComparison.Ordinal)))
        {
            result.Add(
                "Source diagnostics could not be queried. Retry Source Doctor; "
                + "if it remains degraded, inspect database access and lock state.");
        }

        if (result.Count == 0)
        {
            result.Add("No repair action is currently recommended.");
        }

        return result;
    }

    private static string ClassifyDiagnosticsQueryError(Exception exception)
    {
        return exception switch
        {
            UnauthorizedAccessException or SecurityException => "access_denied",
            FileNotFoundException or DirectoryNotFoundException => "not_found",
            PathTooLongException => "path_too_long",
            IOException => "io_error",
            _ => "diagnostics_query_failed"
        };
    }

    private static string ClassifyCoreState(
        DatabaseIntegritySnapshot database,
        IReadOnlyList<SourcePathStatus> paths,
        string? settingsLoadIssue,
        IReadOnlyList<SourceDiagnostic> sourceDiagnostics)
    {
        if (!string.Equals(
                database.State,
                "healthy",
                StringComparison.OrdinalIgnoreCase)
            || paths.Any(static status => IsBlockingState(status.State))
            || !string.IsNullOrWhiteSpace(settingsLoadIssue)
            || sourceDiagnostics.Any(
                static diagnostic =>
                    IsCoreSource(diagnostic.SourceId)
                    && IsBlockingState(diagnostic.State)))
        {
            return "degraded";
        }

        return sourceDiagnostics.Any(
            static diagnostic =>
                IsCoreSource(diagnostic.SourceId)
                && IsPartialState(diagnostic.State))
            ? "partial"
            : "healthy";
    }

    private static string ClassifyOptionalState(
        IReadOnlyList<SourceDiagnostic> sourceDiagnostics)
    {
        var optionalSources = sourceDiagnostics
            .Where(
                static diagnostic =>
                    !IsCoreSource(diagnostic.SourceId))
            .ToArray();
        if (optionalSources.Length == 0)
        {
            return "neutral";
        }

        if (optionalSources.Any(
                static diagnostic =>
                    IsBlockingState(diagnostic.State)))
        {
            return "degraded";
        }

        if (optionalSources.Any(
                static diagnostic =>
                    IsPartialState(diagnostic.State)))
        {
            return "partial";
        }

        return optionalSources.All(IsNeutralOptionalState)
            ? "neutral"
            : "healthy";
    }

    private static bool IsCoreSource(string sourceId)
    {
        return sourceId switch
        {
            "codex-local-jsonl"
                or "codex-accounting-quality"
                or "codex-schema-compatibility"
                or "codex-session-lifecycle"
                or DiagnosticsQuerySourceId => true,
            _ when sourceId.StartsWith(
                "codex-schema-",
                StringComparison.OrdinalIgnoreCase) => true,
            "codex-official-otel"
                or "codex-fork-lineage"
                or "codex-session-title-index"
                or "codex-session-title-coverage"
                or "codex-history-backfill" => false,
            _ when IsHarnessSource(sourceId) => false,
            // Preserve the conservative behavior for unknown diagnostics while
            // explicitly exempting the known optional sources above.
            _ => true
        };
    }

    private static bool IsBlockingState(string state)
    {
        return state.ToLowerInvariant() switch
        {
            "degraded"
                or "error"
                or "failed"
                or "unavailable"
                or "stale"
                or "unhealthy"
                or "critical"
                or "corrupt" => true,
            _ => false
        };
    }

    private static bool IsPartialState(string state)
    {
        return string.Equals(
            state,
            "partial",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHarnessSource(string sourceId) =>
        sourceId.StartsWith("harness:", StringComparison.OrdinalIgnoreCase)
        || sourceId.StartsWith("otel:", StringComparison.OrdinalIgnoreCase);

    private static bool IsNeutralOptionalState(SourceDiagnostic diagnostic)
    {
        return diagnostic.State.ToLowerInvariant() switch
        {
            "disabled" or "listening" or "waiting" => true,
            "not_installed" or "installed_idle" => IsHarnessSource(diagnostic.SourceId),
            _ => false
        };
    }

    private sealed class InspectionFlight
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public Task<SourceDoctorSnapshot>? Completion { get; set; }

        public int WaiterCount { get; set; }
    }
}
