using TokenScope.Core.Contracts;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Collectors;

public sealed class SessionTitleMaintenanceService : IAsyncDisposable
{
    public const string IndexDiagnosticSourceId =
        "codex-session-title-index";
    public const string CoverageDiagnosticSourceId =
        "codex-session-title-coverage";
    private const int MaximumRefreshPasses = 4;
    private static readonly TimeSpan DefaultRefreshInterval =
        TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiagnosticRefreshInterval =
        TimeSpan.FromMinutes(1);
    private readonly TelemetryRepository _repository;
    private readonly CodexSessionTitleIndex _sessionTitleIndex;
    private readonly TimeSpan _refreshInterval;
    private readonly BackgroundMaintenanceCoordinator? _maintenanceCoordinator;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private CancellationTokenSource? _lifetimeCancellation;
    private Task? _loopTask;
    private SessionTitleIndexRefreshResult? _latestResult;
    private long _parsedLines;
    private long _parseErrors;
    private string? _lastIndexDiagnosticKey;
    private DateTimeOffset? _lastIndexDiagnosticAt;
    private DateTimeOffset? _lastCoverageDiagnosticAt;

    public SessionTitleMaintenanceService(
        TelemetryRepository repository,
        CodexSessionTitleIndex sessionTitleIndex,
        TimeSpan? refreshInterval = null,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator = null)
    {
        _repository = repository;
        _sessionTitleIndex = sessionTitleIndex;
        _refreshInterval = refreshInterval ?? DefaultRefreshInterval;
        _maintenanceCoordinator = maintenanceCoordinator;
        if (_refreshInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(refreshInterval),
                "The session-title refresh interval must be positive.");
        }
    }

    public event EventHandler? TitlesChanged;

    public SessionTitleIndexRefreshResult? LatestResult =>
        Volatile.Read(ref _latestResult);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenSource? previousCancellation = null;
        lock (_lifecycleGate)
        {
            if (_loopTask is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }

            previousCancellation = _lifetimeCancellation;
            _lifetimeCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
            var lifetimeToken = _lifetimeCancellation.Token;
            _loopTask = Task.Run(
                () => RunLoopAsync(lifetimeToken),
                CancellationToken.None);
        }

        previousCancellation?.Dispose();
        return Task.CompletedTask;
    }

    public async Task<SessionTitleIndexRefreshResult?> RefreshNowAsync(
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            await using var maintenanceLease =
                _maintenanceCoordinator is null
                    ? null
                    : await _maintenanceCoordinator.AcquireAsync(
                        "session_titles.refresh",
                        cancellationToken);
            SessionTitleIndexRefreshResult? latest = null;
            var previousOffset = -1L;
            for (var pass = 0; pass < MaximumRefreshPasses; pass++)
            {
                latest = await RefreshOnceAsync(cancellationToken);
                if (latest is null
                    || latest.ReachedCurrentEnd
                    || latest.State is not ("healthy" or "degraded")
                    || latest.ByteOffset <= previousOffset)
                {
                    break;
                }

                previousOffset = latest.ByteOffset;
                await Task.Yield();
            }

            return latest;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_refreshInterval, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RefreshNowAsync(cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(_refreshInterval, cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task<SessionTitleIndexRefreshResult?> RefreshOnceAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var result =
                await _sessionTitleIndex.RefreshAsync(cancellationToken);
            Volatile.Write(ref _latestResult, result);
            var parsedLines = Interlocked.Add(
                ref _parsedLines,
                result.ParsedLines);
            var parseErrors = Interlocked.Exchange(
                ref _parseErrors,
                result.ParseErrors);
            var diagnosticState = result.State switch
            {
                "healthy" when result.ReachedCurrentEnd
                               && !result.PendingPartialLine => "healthy",
                "healthy" or "missing" or "locked" => "partial",
                _ => "degraded"
            };
            var message = result.State switch
            {
                "missing" =>
                    "Codex official session-title index is missing; "
                    + "explicit pending-title and child metadata fallbacks remain active.",
                "locked" =>
                    "Codex official session-title index is temporarily locked; "
                    + "explicit pending-title and child metadata fallbacks remain active.",
                "access_denied" =>
                    "Codex official session-title index access denied; "
                    + "explicit pending-title and child metadata fallbacks remain active.",
                "unreadable" =>
                    "Codex official session-title index is unreadable; "
                    + "explicit pending-title and child metadata fallbacks remain active.",
                _ =>
                    "Codex official session-title index; "
                    + $"status={result.State}; "
                    + $"checkpoint_bytes={result.ByteOffset}; "
                    + $"reached_current_end={result.ReachedCurrentEnd.ToString().ToLowerInvariant()}; "
                    + $"pending_partial_line={result.PendingPartialLine.ToString().ToLowerInvariant()}."
            };
            message =
                $"Title contract {CodexSemanticContract.SessionTitleContractId}; "
                + message;
            var now = DateTimeOffset.UtcNow;
            var diagnosticKey =
                $"{result.State}|{result.ByteOffset}|{result.ParseErrors}|"
                + $"{result.PendingPartialLine}|{result.ReachedCurrentEnd}";
            if (!string.Equals(
                    diagnosticKey,
                    _lastIndexDiagnosticKey,
                    StringComparison.Ordinal)
                || _lastIndexDiagnosticAt is null
                || now - _lastIndexDiagnosticAt
                >= DiagnosticRefreshInterval)
            {
                await _repository.UpsertSourceDiagnosticAsync(
                    new SourceDiagnostic(
                        IndexDiagnosticSourceId,
                        "codex",
                        diagnosticState,
                        message,
                        now,
                        parsedLines,
                        parseErrors,
                        0,
                        result.ReachedCurrentEnd && !result.PendingPartialLine
                            ? 100
                            : 0),
                    cancellationToken);
                _lastIndexDiagnosticKey = diagnosticKey;
                _lastIndexDiagnosticAt = now;
            }

            if (result.ReachedCurrentEnd
                && !result.PendingPartialLine
                && result.State is "healthy" or "degraded"
                && (result.SnapshotChanged
                    || _lastCoverageDiagnosticAt is null
                    || now - _lastCoverageDiagnosticAt
                    >= DiagnosticRefreshInterval))
            {
                await RefreshCoverageDiagnosticAsync(cancellationToken);
                _lastCoverageDiagnosticAt = now;
            }

            if (result.SnapshotChanged)
            {
                TitlesChanged?.Invoke(this, EventArgs.Empty);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            try
            {
                await _repository.UpsertSourceDiagnosticAsync(
                    new SourceDiagnostic(
                        IndexDiagnosticSourceId,
                        "codex",
                        "degraded",
                        $"Title contract {CodexSemanticContract.SessionTitleContractId}; "
                        + "Codex official session-title index refresh failed; "
                        + $"code={exception.GetType().Name}; "
                        + "explicit pending-title and child metadata fallbacks remain active.",
                        DateTimeOffset.UtcNow,
                        Interlocked.Read(ref _parsedLines),
                        Interlocked.Read(ref _parseErrors),
                        0,
                        0),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Session-title metadata remains non-critical when the
                // independent diagnostic write fails for the same reason.
            }

            return null;
        }
    }

    private async Task RefreshCoverageDiagnosticAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var coverage =
                await _repository.GetOfficialSessionTitleCoverageAsync(
                    "codex",
                    CodexSessionTitleIndex.OfficialSource,
                    cancellationToken);
            var state = coverage.EligibleRootSessions == 0
                ? "waiting"
                : coverage.PendingRootSessions == 0
                    ? "healthy"
                    : "partial";
            await _repository.UpsertSourceDiagnosticAsync(
                new SourceDiagnostic(
                    CoverageDiagnosticSourceId,
                    "codex",
                    state,
                    $"Title contract {CodexSemanticContract.SessionTitleContractId}; "
                    + "official-title coverage is independent from index EOF; "
                    + $"eligible_user_tasks={coverage.EligibleRootSessions}; "
                    + $"official_title_tasks={coverage.OfficialTitleSessions}; "
                    + $"pending_user_tasks={coverage.PendingRootSessions}.",
                    DateTimeOffset.UtcNow,
                    coverage.OfficialTitleSessions,
                    0,
                    0,
                    coverage.CoveragePercent),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            try
            {
                await _repository.UpsertSourceDiagnosticAsync(
                    new SourceDiagnostic(
                        CoverageDiagnosticSourceId,
                        "codex",
                        "degraded",
                        $"Title contract {CodexSemanticContract.SessionTitleContractId}; "
                        + "official-title coverage query failed; "
                        + $"code={exception.GetType().Name}.",
                        DateTimeOffset.UtcNow,
                        0,
                        0,
                        0,
                        0),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Keep the successful index diagnostic authoritative.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cancellation;
        Task? loopTask;
        lock (_lifecycleGate)
        {
            cancellation = _lifetimeCancellation;
            loopTask = _loopTask;
            _lifetimeCancellation = null;
            _loopTask = null;
        }

        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync();
        if (loopTask is not null)
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        cancellation.Dispose();
    }
}
