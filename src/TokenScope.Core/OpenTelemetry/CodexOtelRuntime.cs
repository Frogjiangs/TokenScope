using System.Runtime.ExceptionServices;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.OpenTelemetry;

public sealed record CodexOtelRuntimeSnapshot(
    bool Enabled,
    string State,
    string ListenerState,
    string FreshnessState,
    double? LastBatchAgeSeconds,
    int Port,
    Uri Endpoint,
    DateTimeOffset? StartedAt,
    string? ErrorCode,
    string? CompatibilityWarningCode,
    CodexOtelIngestResult? LastBatch,
    DateTimeOffset? LastReceivedAtUtc,
    DateTimeOffset? LastRejectedRequestAtUtc,
    string? LastRejectedRequestCode,
    long RejectedRequestCount,
    CodexOtelSummary Summary)
{
    public DateTimeOffset? LastAcceptedCleanBatchAtUtc =>
        string.Equals(State, "running", StringComparison.Ordinal)
        && LastBatch is
        {
            Accepted: true,
            MalformedRecords: 0
        }
            ? LastReceivedAtUtc
            : null;
}

/// <summary>
/// Owns the optional loopback OTLP receiver without making dashboard startup
/// depend on receiver availability. OTLP data is intentionally kept separate
/// from JSONL-derived usage so the two sources cannot be double-counted.
/// </summary>
public sealed class CodexOtelRuntime : IAsyncDisposable
{
    private const string DiagnosticSourceId = "codex-official-otel";

    private readonly TelemetryRepository _repository;
    private readonly string _secretPath;
    private readonly bool _enabled;
    private readonly int _port;
    private readonly CodexOtelRuntimeOptions _options;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _summaryGate = new(1, 1);
    private readonly SemaphoreSlim _diagnosticGate = new(1, 1);
    private CodexOtelHttpHost? _host;
    private CancellationTokenSource? _maintenanceCancellation;
    private Task? _maintenanceTask;
    private CancellationTokenSource? _supervisorCancellation;
    private Task? _supervisorTask;
    private string? _secret;
    private string _state;
    private string? _errorCode;
    private CachedSummary? _cachedSummary;
    private DiagnosticFingerprint? _lastDiagnostic;
    private int _disposeStarted;

    public CodexOtelRuntime(
        TelemetryRepository repository,
        string dataDirectory,
        bool enabled,
        int port,
        CodexOtelRuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        _options = options ?? new CodexOtelRuntimeOptions();
        _options.Validate();
        _repository = repository;
        _secretPath = Path.Combine(Path.GetFullPath(dataDirectory), "otel-receiver.secret");
        _enabled = enabled;
        _port = port;
        _state = enabled ? "stopped" : "disabled";
    }

    public bool Enabled => _enabled;
    public int Port => _port;

    public Task StartAsync(CancellationToken cancellationToken = default) =>
        StartAsync(cancellationToken, loadHistoricalSummary: true);

    public async Task StartAsync(
        CancellationToken cancellationToken,
        bool loadHistoricalSummary)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
            EnsureMaintenanceStarted();
            if (!_enabled)
            {
                _state = "disabled";
                _errorCode = null;
                if (!loadHistoricalSummary)
                {
                    return;
                }

                var disabledSummary =
                    await GetDefaultSummaryAsync(cancellationToken);
                await SyncDiagnosticSafelyAsync(
                    new RuntimeHealth(
                        "disabled",
                        "disabled",
                        "unavailable",
                        null,
                        null,
                        null,
                        "Official Codex OpenTelemetry receiver is disabled."),
                    null,
                    disabledSummary,
                    cancellationToken);
                return;
            }

            if (_host is null)
            {
                await TryStartReceiverCoreAsync(cancellationToken);
            }

            EnsureSupervisorStarted();

            var status = _host?.CodexStatus;
            var health = EvaluateHealth(status);
            _state = health.State;
            _errorCode = health.ErrorCode;
            if (!loadHistoricalSummary)
            {
                return;
            }

            var summary = await GetDefaultSummaryAsync(cancellationToken);
            await SyncDiagnosticSafelyAsync(
                health,
                status?.LastBatch,
                summary,
                cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<CodexOtelRuntimeSnapshot> GetSnapshotAsync(
        DateTimeOffset? since = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposeStarted) != 0,
            this);
        var summary = since is null
            ? await GetDefaultSummaryAsync(cancellationToken)
            : await _repository.GetCodexOtelSummaryAsync(since, cancellationToken);

        // Read host status after the potentially cached summary so LastBatch is
        // never held behind the aggregate query/cache duration.
        var status = _host?.CodexStatus;
        var health = EvaluateHealth(status);
        _state = health.State;
        _errorCode = health.ErrorCode;
        await SyncDiagnosticSafelyAsync(
            health,
            status?.LastBatch,
            summary,
            cancellationToken);
        return new CodexOtelRuntimeSnapshot(
            _enabled,
            health.State,
            health.ListenerState,
            health.FreshnessState,
            health.LastBatchAgeSeconds,
            _port,
            new Uri($"http://127.0.0.1:{_port}/v1/logs"),
            status?.StartedAt,
            health.ErrorCode,
            health.CompatibilityWarningCode,
            status?.LastBatch,
            status?.LastBatch?.ReceivedAtUtc,
            status?.LastRejectedRequestAtUtc,
            status?.LastRejectedRequestCode,
            status?.RejectedRequestCount ?? 0,
            summary);
    }

    public async Task<string> CreateConfigurationSnippetAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            throw new InvalidOperationException(
                "Enable the official Codex OpenTelemetry receiver before creating its configuration.");
        }

        var secret = _secret;
        if (secret is null)
        {
            secret = await _options.SecretLoaderAsync(
                _secretPath,
                cancellationToken);
            _secret = secret;
        }

        return CodexOtelConfigSnippet.Create(_port, secret);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
            if (Volatile.Read(ref _disposeStarted) == 0)
            {
                _state = _enabled ? "stopped" : "disabled";
                _errorCode = null;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        await _lifecycleGate.WaitAsync();
        try
        {
            await StopCoreAsync();
            _secret = null;
            _state = "disposed";
            _errorCode = null;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        _lifecycleGate.Dispose();
        _summaryGate.Dispose();
        _diagnosticGate.Dispose();
    }

    private async Task<CodexOtelSummary> GetDefaultSummaryAsync(
        CancellationToken cancellationToken)
    {
        var now = _options.TimeProvider.GetUtcNow();
        var cached = Volatile.Read(ref _cachedSummary);
        if (cached is not null && cached.ExpiresAt > now)
        {
            return cached.Summary;
        }

        await _summaryGate.WaitAsync(cancellationToken);
        try
        {
            now = _options.TimeProvider.GetUtcNow();
            cached = _cachedSummary;
            if (cached is not null && cached.ExpiresAt > now)
            {
                return cached.Summary;
            }

            var since = now - _options.SummaryWindow;
            var summary = await _repository.GetCodexOtelSummaryAsync(
                since,
                cancellationToken);
            Volatile.Write(
                ref _cachedSummary,
                new CachedSummary(
                    summary,
                    now + _options.SummaryCacheDuration));
            return summary;
        }
        finally
        {
            _summaryGate.Release();
        }
    }

    private RuntimeHealth EvaluateHealth(CodexOtelHttpHostStatus? status)
    {
        if (status is null)
        {
            return _state switch
            {
                "disabled" => new RuntimeHealth(
                    "disabled",
                    "disabled",
                    "unavailable",
                    null,
                    null,
                    null,
                    "Official Codex OpenTelemetry receiver is disabled."),
                "degraded" => new RuntimeHealth(
                    "degraded",
                    "degraded",
                    "unavailable",
                    null,
                    _errorCode ?? "receiver_start_failed",
                    null,
                    _errorCode == "port_unavailable"
                        ? $"Official Codex OpenTelemetry port {_port} is unavailable; JSONL collection remains active."
                        : "Official Codex OpenTelemetry receiver could not start; JSONL collection remains active."),
                "disposed" => new RuntimeHealth(
                    "disposed",
                    "disposed",
                    "unavailable",
                    null,
                    null,
                    null,
                    "Official Codex OpenTelemetry receiver is disposed."),
                _ => new RuntimeHealth(
                    _state,
                    _state,
                    "unavailable",
                    null,
                    _errorCode,
                    null,
                    "Official Codex OpenTelemetry receiver is not listening.")
            };
        }

        if (!string.Equals(status.State, "running", StringComparison.Ordinal))
        {
            return new RuntimeHealth(
                status.State,
                status.State,
                "unavailable",
                null,
                status.ErrorCode,
                null,
                "Official Codex OpenTelemetry receiver is not running.");
        }

        var batch = status.LastBatch;
        if (batch is null)
        {
            return new RuntimeHealth(
                "listening",
                "running",
                "no_data",
                null,
                null,
                null,
                $"Official Codex OpenTelemetry receiver is listening on 127.0.0.1:{_port}; no batch has arrived yet.");
        }

        var age = Math.Max(
            0d,
            (_options.TimeProvider.GetUtcNow() - batch.ReceivedAtUtc).TotalSeconds);
        var freshnessState = age > _options.TelemetryStaleAfter.TotalSeconds
            ? "stale"
            : "fresh";
        var compatibilityWarning = batch.UnknownRecords > 0
            ? "unknown_optional_records"
            : null;

        if (!batch.Accepted)
        {
            var error = batch.ErrorCode ?? "last_batch_rejected";
            return new RuntimeHealth(
                "degraded",
                "running",
                freshnessState,
                age,
                error,
                compatibilityWarning,
                $"Official Codex OpenTelemetry receiver rejected its last batch ({error}); JSONL collection remains active.");
        }

        if (batch.MalformedRecords > 0)
        {
            return new RuntimeHealth(
                "degraded",
                "running",
                freshnessState,
                age,
                "last_batch_malformed_records",
                compatibilityWarning,
                $"Official Codex OpenTelemetry last batch contained {batch.MalformedRecords} malformed and {batch.UnknownRecords} unknown records.");
        }

        if (string.Equals(freshnessState, "stale", StringComparison.Ordinal))
        {
            return new RuntimeHealth(
                "stale",
                "running",
                freshnessState,
                age,
                "telemetry_stale",
                compatibilityWarning,
                $"Official Codex OpenTelemetry receiver is listening, but its last batch is {age:F0} seconds old.");
        }

        return new RuntimeHealth(
            "running",
            "running",
            freshnessState,
            age,
            null,
            compatibilityWarning,
            compatibilityWarning is null
                ? $"Official Codex OpenTelemetry receiver accepted a clean batch on 127.0.0.1:{_port}."
                : $"Official Codex OpenTelemetry receiver accepted known records and ignored {batch.UnknownRecords} optional unknown records.");
    }

    private async Task TryStartReceiverCoreAsync(CancellationToken cancellationToken)
    {
        _state = "starting";
        _errorCode = null;
        CodexOtelHttpHost? candidate = null;
        var secretLoaded = false;
        try
        {
            _secret = await _options.SecretLoaderAsync(_secretPath, cancellationToken);
            secretLoaded = true;
            candidate = new CodexOtelHttpHost(
                new CodexOtelReceiver(
                    _repository,
                    timeProvider: _options.TimeProvider),
                _port,
                _secret,
                _options.TimeProvider);
            await candidate.StartAsync(cancellationToken);
            _host = candidate;
            _state = "running";
        }
        catch (OperationCanceledException)
        {
            if (candidate is not null)
            {
                await candidate.DisposeAsync();
            }

            _state = "stopped";
            _errorCode = null;
            throw;
        }
        catch (Exception exception)
        {
            _state = "degraded";
            _errorCode = ClassifyStartFailure(exception, candidate, secretLoaded);
            if (_errorCode is "secret_access_denied" or "secret_invalid")
            {
                _secret = null;
            }

            if (candidate is not null)
            {
                await candidate.DisposeAsync();
            }
        }
    }

    private static string ClassifyStartFailure(
        Exception exception,
        CodexOtelHttpHost? candidate,
        bool secretLoaded)
    {
        if (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "secret_access_denied";
        }

        if (exception is InvalidDataException
            || (secretLoaded && candidate is null && exception is ArgumentException))
        {
            return "secret_invalid";
        }

        return candidate?.Status.ErrorCode switch
        {
            "port_unavailable" => "port_unavailable",
            _ => "receiver_start_failed"
        };
    }

    private void EnsureMaintenanceStarted()
    {
        if (_maintenanceTask is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _maintenanceCancellation = cancellation;
        _maintenanceTask = RunRetentionLoopAsync(cancellation.Token);
    }

    private void EnsureSupervisorStarted()
    {
        if (!_enabled || _supervisorTask is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _supervisorCancellation = cancellation;
        _supervisorTask = RunReceiverSupervisorAsync(cancellation.Token);
    }

    private async Task RunReceiverSupervisorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(
                    _options.ReceiverRetryInterval,
                    _options.TimeProvider,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await _lifecycleGate.WaitAsync(cancellationToken);
                try
                {
                    if (_host is null)
                    {
                        await TryStartReceiverCoreAsync(cancellationToken);
                        var status = _host?.CodexStatus;
                        var summary = await GetDefaultSummaryAsync(cancellationToken);
                        await SyncDiagnosticSafelyAsync(
                            EvaluateHealth(status),
                            status?.LastBatch,
                            summary,
                            cancellationToken);
                    }
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // The supervisor remains alive after an unexpected attempt
                // failure. The receiver remains optional and JSONL continues.
            }
        }
    }

    private async Task RunRetentionLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(
                _options.InitialRetentionDelay,
                _options.TimeProvider,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var olderThan =
                    _options.TimeProvider.GetUtcNow() - _options.RetentionAge;
                await _repository.PruneCodexOtelEventsAsync(
                    olderThan,
                    _options.MaximumRetainedEvents,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Retention is best-effort maintenance. It must never stop the
                // loopback receiver or the authoritative JSONL collector.
            }

            try
            {
                await Task.Delay(
                    _options.RetentionInterval,
                    _options.TimeProvider,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task StopCoreAsync()
    {
        var host = _host;
        _host = null;
        var maintenanceCancellation = _maintenanceCancellation;
        var maintenanceTask = _maintenanceTask;
        var supervisorCancellation = _supervisorCancellation;
        var supervisorTask = _supervisorTask;
        _maintenanceCancellation = null;
        _maintenanceTask = null;
        _supervisorCancellation = null;
        _supervisorTask = null;

        maintenanceCancellation?.Cancel();
        supervisorCancellation?.Cancel();
        Exception? hostFailure = null;
        Exception? maintenanceFailure = null;
        Exception? supervisorFailure = null;
        try
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
        catch (Exception exception)
        {
            hostFailure = exception;
        }

        try
        {
            if (maintenanceTask is not null)
            {
                await maintenanceTask;
            }
        }
        catch (OperationCanceledException)
        {
            // The runtime owns this cancellation and waits for completion.
        }
        catch (Exception exception)
        {
            maintenanceFailure = exception;
        }
        finally
        {
            maintenanceCancellation?.Dispose();
        }

        try
        {
            if (supervisorTask is not null)
            {
                await supervisorTask;
            }
        }
        catch (OperationCanceledException)
        {
            // The runtime owns this cancellation and waits for completion.
        }
        catch (Exception exception)
        {
            supervisorFailure = exception;
        }
        finally
        {
            supervisorCancellation?.Dispose();
        }

        var failures = new[]
            {
                hostFailure,
                maintenanceFailure,
                supervisorFailure
            }
            .Where(failure => failure is not null)
            .Cast<Exception>()
            .ToArray();
        if (failures.Length > 1)
        {
            throw new AggregateException(failures);
        }

        if (failures.Length == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
    }

    private async Task SyncDiagnosticSafelyAsync(
        RuntimeHealth health,
        CodexOtelIngestResult? last,
        CodexOtelSummary summary,
        CancellationToken cancellationToken)
    {
        var diagnosticState = string.Equals(
            health.State,
            "running",
            StringComparison.Ordinal)
            ? "healthy"
            : health.State;
        var parseErrors = last?.MalformedRecords ?? 0;
        var fingerprint = new DiagnosticFingerprint(
            diagnosticState,
            health.ErrorCode,
            summary.EventCount,
            parseErrors,
            last?.TotalRecords ?? 0,
            last?.NormalizedEvents ?? 0,
            last?.InsertedEvents ?? 0,
            last?.DuplicateEvents ?? 0);

        await _diagnosticGate.WaitAsync(cancellationToken);
        try
        {
            if (fingerprint == _lastDiagnostic)
            {
                return;
            }

            try
            {
                await _repository.UpsertSourceDiagnosticAsync(
                    new SourceDiagnostic(
                        DiagnosticSourceId,
                        "codex",
                        diagnosticState,
                        health.Message,
                        _options.TimeProvider.GetUtcNow(),
                        summary.EventCount,
                        parseErrors,
                        0,
                        _enabled && diagnosticState == "healthy" ? 100d : 0d),
                    cancellationToken);
                _lastDiagnostic = fingerprint;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // An auxiliary diagnostic must not make receiver lifecycle fatal.
            }
        }
        finally
        {
            _diagnosticGate.Release();
        }
    }

    private sealed record RuntimeHealth(
        string State,
        string ListenerState,
        string FreshnessState,
        double? LastBatchAgeSeconds,
        string? ErrorCode,
        string? CompatibilityWarningCode,
        string Message);

    private sealed record CachedSummary(
        CodexOtelSummary Summary,
        DateTimeOffset ExpiresAt);

    private sealed record DiagnosticFingerprint(
        string State,
        string? ErrorCode,
        long ParsedEvents,
        long ParseErrors,
        int TotalRecords,
        int NormalizedEvents,
        int InsertedEvents,
        int DuplicateEvents);
}
