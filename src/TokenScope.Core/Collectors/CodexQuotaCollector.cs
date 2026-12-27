using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Collectors;

public sealed record CodexQuotaCollectorOptions
{
    public TimeSpan ActiveInterval { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan IdleInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Baseline sampling interval while no Codex process runs and no page is
    /// open. Sampling no longer depends on the page being visible; this keeps
    /// a slow, explainable official timeline even when nobody is watching.
    /// </summary>
    public TimeSpan NoProcessInterval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Delay before the first scheduled baseline sample after start.</summary>
    public TimeSpan InitialBaselineDelay { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan DormantInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan DemandObservationInterval { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan InitialFailureBackoff { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaximumFailureBackoff { get; init; } = TimeSpan.FromMinutes(15);

    public TimeSpan EnvironmentFailureProbeInterval { get; init; } =
        TimeSpan.FromMinutes(30);

    public TimeSpan MinimumActivityWakeCooldown { get; init; } =
        TimeSpan.FromSeconds(30);

    public double RetryJitterRatio { get; init; } = 0.2;
}

public sealed record CodexQuotaDemandState(
    bool IsCodexActive,
    bool IsQuotaDemanded,
    bool ShouldFetch,
    string Reason)
{
    public long ActivityRevision { get; init; }

    public bool HasNewActivity { get; init; }

    public bool IsProcessActivation { get; init; }

    public bool IsRetryProbe { get; init; }

    /// <summary>True when only the baseline schedule (not demand) is due.</summary>
    public bool IsScheduledBaseline { get; init; }
}

internal enum CodexQuotaFailureDisposition
{
    None,
    Transient,
    Environment
}

internal sealed record CodexQuotaPollAttempt(
    CodexQuotaFetchResult? Result,
    CodexQuotaFailureDisposition FailureDisposition);

/// <summary>
/// Polls account quota independently from local session collection. Failures
/// only update a source diagnostic; previously stored values remain available
/// as explicitly stale last-good samples.
/// </summary>
public sealed class CodexQuotaCollector
{
    private const string DiagnosticSourceId = "codex-app-server-quota";

    private readonly TelemetryRepository _repository;
    private readonly Func<CancellationToken, Task<CodexQuotaFetchResult>> _fetch;
    private readonly Func<bool> _isCodexActive;
    private readonly Func<bool> _isQuotaDemanded;
    private readonly Action? _notifyDataChanged;
    private readonly CodexQuotaCollectorOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly RuntimeOperationMetrics _runtimeMetrics;
    private readonly Func<double> _jitterSample;
    private readonly Func<QuotaPollAttemptRecord, CancellationToken, Task>? _recordAttempt;
    private readonly DateTimeOffset _constructedAt;
    private long _lastAttemptUtcTicks;
    private long _parsedWindows;
    private long _fetchErrors;
    private long _acknowledgedActivityRevision;
    private int _hasObservedProcessState;
    private int _lastProcessActive;
    private int _retryProbePending;

    public CodexQuotaCollector(
        TelemetryRepository repository,
        Func<CancellationToken, Task<CodexQuotaFetchResult>> fetch,
        Func<bool>? isCodexActive = null,
        Action? notifyDataChanged = null,
        CodexQuotaCollectorOptions? options = null,
        TimeProvider? timeProvider = null,
        RuntimeOperationMetrics? runtimeMetrics = null,
        Func<bool>? isQuotaDemanded = null,
        Func<double>? jitterSample = null,
        Func<QuotaPollAttemptRecord, CancellationToken, Task>? recordAttempt = null)
    {
        _repository = repository;
        _fetch = fetch;
        _isCodexActive = isCodexActive ?? (() => true);
        _isQuotaDemanded = isQuotaDemanded ?? (() => false);
        _notifyDataChanged = notifyDataChanged;
        _options = options ?? new CodexQuotaCollectorOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _runtimeMetrics = runtimeMetrics ?? new RuntimeOperationMetrics();
        _jitterSample = jitterSample ?? Random.Shared.NextDouble;
        _recordAttempt = recordAttempt;
        _constructedAt = _timeProvider.GetUtcNow();
        _acknowledgedActivityRevision =
            _runtimeMetrics.GetCodexActivitySignal().Revision;
        ValidateInterval(_options.ActiveInterval, nameof(options));
        ValidateInterval(_options.IdleInterval, nameof(options));
        ValidateInterval(_options.NoProcessInterval, nameof(options));
        ValidateInterval(_options.InitialBaselineDelay, nameof(options));
        ValidateInterval(_options.DormantInterval, nameof(options));
        ValidateInterval(_options.DemandObservationInterval, nameof(options));
        ValidateInterval(_options.InitialFailureBackoff, nameof(options));
        ValidateInterval(_options.MaximumFailureBackoff, nameof(options));
        ValidateInterval(_options.EnvironmentFailureProbeInterval, nameof(options));
        ValidateInterval(_options.MinimumActivityWakeCooldown, nameof(options));
        if (_options.InitialFailureBackoff > _options.MaximumFailureBackoff)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }
        if (!double.IsFinite(_options.RetryJitterRatio)
            || _options.RetryJitterRatio is < 0 or > 0.5)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var demand = GetDemandState();
            if (!demand.ShouldFetch)
            {
                ObserveProcessState(demand.IsCodexActive);
                await WaitForDemandChangeOrDelayAsync(
                    _options.DormantInterval,
                    demand,
                    allowActivityWake: true,
                    cancellationToken: cancellationToken);
                continue;
            }

            var attemptedAt = _timeProvider.GetUtcNow();
            var attempt = await ExecuteAttemptAsync(cancellationToken);
            var result = attempt.Result;

            if (result?.Windows.Count > 0)
            {
                consecutiveFailures = 0;
                RecordAttempt(demand, retryPending: false);
                var (successDelay, cadenceKind) = SelectSuccessDelay(demand, _options);
                await JournalAttemptAsync(
                    demand,
                    attemptedAt,
                    result,
                    succeeded: true,
                    successDelay,
                    cadenceKind,
                    cancellationToken);
                // Activity accumulates during the one-minute active spacing and
                // is coalesced into one next fetch at that boundary. A longer
                // idle/no-process interval may then be cut short by activity.
                var guarded = successDelay < _options.ActiveInterval
                    ? successDelay
                    : _options.ActiveInterval;
                var guardElapsed = await WaitForDemandChangeOrDelayAsync(
                    guarded,
                    demand,
                    allowActivityWake: false,
                    cancellationToken);
                if (guardElapsed && successDelay > guarded)
                {
                    await WaitForDemandChangeOrDelayAsync(
                        successDelay - guarded,
                        demand,
                        allowActivityWake: true,
                        cancellationToken);
                }

                continue;
            }

            var disposition = attempt.FailureDisposition;
            if (disposition == CodexQuotaFailureDisposition.Transient)
            {
                consecutiveFailures++;
            }
            else
            {
                consecutiveFailures = 0;
            }

            RecordAttempt(demand, retryPending: true);
            var failureDelay = CalculateFailureDelay(
                disposition,
                consecutiveFailures,
                _options,
                ReadJitterSample(_jitterSample));
            await JournalAttemptAsync(
                demand,
                attemptedAt,
                result,
                succeeded: false,
                failureDelay,
                disposition == CodexQuotaFailureDisposition.Transient
                    ? "failure_backoff"
                    : "environment_probe",
                cancellationToken);
            if (disposition != CodexQuotaFailureDisposition.Transient)
            {
                await WaitForDemandChangeOrDelayAsync(
                    failureDelay,
                    demand,
                    allowActivityWake: false,
                    cancellationToken);
                continue;
            }

            var minimumCooldown = failureDelay < _options.MinimumActivityWakeCooldown
                ? failureDelay
                : _options.MinimumActivityWakeCooldown;
            var cooldownElapsed = await WaitForDemandChangeOrDelayAsync(
                minimumCooldown,
                demand,
                allowActivityWake: false,
                cancellationToken);
            if (!cooldownElapsed)
            {
                // A positive dashboard/process demand edge is explicit enough
                // to retry immediately; activity alone cannot take this path.
                continue;
            }

            var remainingDelay = failureDelay - minimumCooldown;
            if (remainingDelay > TimeSpan.Zero)
            {
                await WaitForDemandChangeOrDelayAsync(
                    remainingDelay,
                    demand,
                    allowActivityWake: true,
                    cancellationToken);
            }
        }
    }

    internal async Task<CodexQuotaPollAttempt> ExecuteAttemptAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await CollectOnceAsync(cancellationToken);
            return new CodexQuotaPollAttempt(result, ClassifyFailure(result));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // Preserve the storage category. Busy/locked is retryable, while a
            // read-only, full, inaccessible, or otherwise unavailable store must
            // use the slow environment probe instead of a one-minute hot loop.
            return new CodexQuotaPollAttempt(
                null,
                ClassifyStorageFailure(exception));
        }
    }

    private async Task<bool> WaitForDemandChangeOrDelayAsync(
        TimeSpan delay,
        CodexQuotaDemandState baseline,
        bool allowActivityWake,
        CancellationToken cancellationToken)
    {
        var deadline = _timeProvider.GetUtcNow() + delay;
        var observed = baseline;
        while (true)
        {
            var current = GetDemandState();
            if (HasDemandChanged(
                    observed,
                    current,
                    allowActivityWake))
            {
                return false;
            }

            // Remember falling demand/process edges without treating them as a
            // retry trigger, so a later reopen is still a positive edge. Keep
            // the original activity revision while activity wake is suppressed;
            // accumulated revisions are intentionally coalesced.
            observed = observed with
            {
                IsCodexActive = current.IsCodexActive,
                IsQuotaDemanded = current.IsQuotaDemanded,
                ActivityRevision = allowActivityWake
                    ? current.ActivityRevision
                    : observed.ActivityRevision
            };

            var remaining = deadline - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return true;
            }

            await Task.Delay(
                remaining < _options.DemandObservationInterval
                    ? remaining
                    : _options.DemandObservationInterval,
                _timeProvider,
                cancellationToken);
        }
    }

    internal static bool HasDemandChanged(
        CodexQuotaDemandState baseline,
        CodexQuotaDemandState current,
        bool allowActivityWake = true)
    {
        return !baseline.IsCodexActive && current.IsCodexActive
            || !baseline.IsQuotaDemanded && current.IsQuotaDemanded
            || allowActivityWake
            && current.ActivityRevision > baseline.ActivityRevision;
    }

    public CodexQuotaDemandState GetDemandState()
    {
        var active = ReadDemandFlag(_isCodexActive);
        var demanded = ReadDemandFlag(_isQuotaDemanded);
        var activityRevision =
            _runtimeMetrics.GetCodexActivitySignal().Revision;
        var hasNewActivity = activityRevision
            > Volatile.Read(ref _acknowledgedActivityRevision);
        var processActivation = active
            && (Volatile.Read(ref _hasObservedProcessState) == 0
                || Volatile.Read(ref _lastProcessActive) == 0);
        var retryProbe = Volatile.Read(ref _retryProbePending) != 0;
        var scheduled = IsBaselineDue(active);
        return new CodexQuotaDemandState(
                active,
                demanded,
                demanded || hasNewActivity || processActivation || retryProbe || scheduled,
                demanded
                    ? "quota_consumer_active"
                : hasNewActivity
                    ? "codex_activity_advanced"
                : processActivation
                    ? "codex_process_activated"
                : retryProbe
                    ? "failure_probe_due"
                : scheduled
                    ? active
                        ? "scheduled_process_idle"
                        : "scheduled_no_process"
                    : "idle_without_quota_demand")
        {
            ActivityRevision = activityRevision,
            HasNewActivity = hasNewActivity,
            IsProcessActivation = processActivation,
            IsRetryProbe = retryProbe,
            IsScheduledBaseline = scheduled
                && !demanded
                && !hasNewActivity
                && !processActivation
                && !retryProbe
        };
    }

    /// <summary>
    /// The page-independent baseline: every five minutes while a Codex
    /// process is present, every fifteen minutes without one. The first
    /// baseline after start waits <see cref="CodexQuotaCollectorOptions.InitialBaselineDelay"/>.
    /// </summary>
    private bool IsBaselineDue(bool codexProcessActive)
    {
        var now = _timeProvider.GetUtcNow();
        var lastTicks = Interlocked.Read(ref _lastAttemptUtcTicks);
        if (lastTicks == 0)
        {
            return now - _constructedAt >= _options.InitialBaselineDelay;
        }

        var interval = codexProcessActive
            ? _options.IdleInterval
            : _options.NoProcessInterval;
        return now.UtcTicks - lastTicks >= interval.Ticks;
    }

    internal static (TimeSpan Delay, string CadenceKind) SelectSuccessDelay(
        CodexQuotaDemandState demand,
        CodexQuotaCollectorOptions options)
    {
        return demand.IsQuotaDemanded || demand.HasNewActivity
            ? (options.ActiveInterval, "active")
            : demand.IsCodexActive
                ? (options.IdleInterval, "process_idle")
                : (options.NoProcessInterval, "no_process");
    }

    private async Task JournalAttemptAsync(
        CodexQuotaDemandState demand,
        DateTimeOffset attemptedAt,
        CodexQuotaFetchResult? result,
        bool succeeded,
        TimeSpan nextDelay,
        string cadenceKind,
        CancellationToken cancellationToken)
    {
        if (_recordAttempt is null)
        {
            return;
        }

        try
        {
            await _recordAttempt(
                new QuotaPollAttemptRecord(
                    attemptedAt,
                    _timeProvider.GetUtcNow(),
                    demand.Reason,
                    demand.IsQuotaDemanded,
                    demand.IsCodexActive,
                    demand.HasNewActivity,
                    succeeded,
                    succeeded
                        ? null
                        : string.IsNullOrWhiteSpace(result?.FailureCode)
                            ? result is null ? "storage_unavailable" : "quota_fetch_failed"
                            : result.FailureCode.Trim(),
                    result?.Windows.Count ?? 0,
                    nextDelay,
                    cadenceKind),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The attempt journal explains gaps; it must never stop polling.
        }
    }

    internal void RecordAttempt(
        CodexQuotaDemandState demand,
        bool retryPending)
    {
        Interlocked.Exchange(
            ref _lastAttemptUtcTicks,
            _timeProvider.GetUtcNow().UtcTicks);
        Interlocked.Exchange(
            ref _acknowledgedActivityRevision,
            demand.ActivityRevision);
        ObserveProcessState(demand.IsCodexActive);
        Volatile.Write(ref _retryProbePending, retryPending ? 1 : 0);
    }

    private void ObserveProcessState(bool active)
    {
        Volatile.Write(ref _lastProcessActive, active ? 1 : 0);
        Volatile.Write(ref _hasObservedProcessState, 1);
    }

    internal static CodexQuotaFailureDisposition ClassifyFailure(
        CodexQuotaFetchResult? result)
    {
        if (result?.Windows.Count > 0)
        {
            return CodexQuotaFailureDisposition.None;
        }

        var code = string.IsNullOrWhiteSpace(result?.FailureCode)
            ? "quota_fetch_failed"
            : result.FailureCode.Trim().ToLowerInvariant();
        return code.Contains("timeout", StringComparison.Ordinal)
               || code.Contains("connection_closed", StringComparison.Ordinal)
               || code.Contains("exit_failed", StringComparison.Ordinal)
               || code.Contains("start_failed", StringComparison.Ordinal)
               || code.Contains("busy", StringComparison.Ordinal)
               || code.Contains("locked", StringComparison.Ordinal)
               || code.Contains("rpc_-32001", StringComparison.Ordinal)
               || code is "app_server_failed" or "quota_fetch_failed"
            ? CodexQuotaFailureDisposition.Transient
            : CodexQuotaFailureDisposition.Environment;
    }

    internal static CodexQuotaFailureDisposition ClassifyStorageFailure(
        Exception exception)
    {
        return exception is SqliteException sqlite
               && sqlite.SqliteErrorCode is 5 or 6
            ? CodexQuotaFailureDisposition.Transient
            : CodexQuotaFailureDisposition.Environment;
    }

    internal static TimeSpan CalculateFailureDelay(
        CodexQuotaFailureDisposition disposition,
        int consecutiveTransientFailures,
        CodexQuotaCollectorOptions options,
        double jitterSample)
    {
        var baseDelay = disposition == CodexQuotaFailureDisposition.Transient
            ? TimeSpan.FromMilliseconds(
                Math.Min(
                    options.MaximumFailureBackoff.TotalMilliseconds,
                    options.InitialFailureBackoff.TotalMilliseconds
                    * Math.Pow(
                        2,
                        Math.Min(16, Math.Max(0, consecutiveTransientFailures - 1)))))
            : options.EnvironmentFailureProbeInterval;
        var boundedSample = double.IsFinite(jitterSample)
            ? Math.Clamp(jitterSample, 0, 1)
            : 0.5;
        var jitterMultiplier = 1
            + ((boundedSample * 2) - 1) * options.RetryJitterRatio;
        var jitteredMilliseconds = Math.Max(
            1,
            baseDelay.TotalMilliseconds * jitterMultiplier);
        if (disposition == CodexQuotaFailureDisposition.Transient)
        {
            jitteredMilliseconds = Math.Min(
                jitteredMilliseconds,
                options.MaximumFailureBackoff.TotalMilliseconds);
        }

        return TimeSpan.FromMilliseconds(jitteredMilliseconds);
    }

    private static double ReadJitterSample(Func<double> read)
    {
        try
        {
            var sample = read();
            return double.IsFinite(sample)
                ? Math.Clamp(sample, 0, 1)
                : 0.5;
        }
        catch
        {
            return 0.5;
        }
    }

    private static bool ReadDemandFlag(Func<bool> read)
    {
        try
        {
            return read();
        }
        catch
        {
            // A broken activity signal must not create a process-start loop.
            return false;
        }
    }

    private static bool IsStorageFailure(Exception exception)
    {
        return exception is SqliteException sqlite
                && sqlite.SqliteErrorCode is
                    5   // SQLITE_BUSY
                    or 6   // SQLITE_LOCKED
                    or 8   // SQLITE_READONLY
                    or 10  // SQLITE_IOERR
                    or 13  // SQLITE_FULL
                    or 14  // SQLITE_CANTOPEN
                    or 23  // SQLITE_AUTH
            || exception is IOException
            or UnauthorizedAccessException;
    }

    public async Task<CodexQuotaFetchResult> CollectOnceAsync(
        CancellationToken cancellationToken = default)
    {
        CodexQuotaFetchResult result;
        try
        {
            result = await _runtimeMetrics.MeasureAsync(
                "quota.app_server.fetch",
                async () => await _fetch(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            result = new CodexQuotaFetchResult(
                "degraded",
                ClassifyThrownFetchFailure(exception),
                Array.Empty<QuotaWindow>(),
                _timeProvider.GetUtcNow(),
                null);
        }

        var writes = new List<QuotaSampleWrite>(result.Windows.Count);
        foreach (var window in result.Windows)
        {
            var eventKey = EventKeyFactory.CreateCodexQuotaPoll(
                window.Source, window.WindowName, window.ResetsAt, result.FetchedAt);
            writes.Add(
                new QuotaSampleWrite(
                    eventKey,
                    "codex",
                    null,
                    result.FetchedAt,
                    window));
        }

        var accountScope = TryCreateAccountScope(result);
        int storedSlots = 0;
        if (accountScope is not null && writes.Count > 0)
        {
            var outcomes = await _repository.StoreQuotaSamplesV12Async(
                writes
                    .Select(
                        write => TelemetryRepository.CreateQuotaEnvelopeV12(
                            write,
                            accountScope))
                    .ToArray(),
                cancellationToken);
            // All writes in one poll have the same timestamp. The repository
            // returns dispositions in timestamp, then requested-key order.
            var index = 0;
            foreach (var write in writes.OrderBy(w => w.EventKey, StringComparer.Ordinal))
                if (!outcomes[index++].Duplicate) storedSlots |= QuotaPollEvidence.Slot(write.Quota.WindowName);
        }
        else
        {
            // The legacy-compatible path remains intentionally visible when
            // account/read is unavailable. Schema v12 records the bounded
            // unscoped anomaly and admits the current sample as
            // legacy_current_v12; quota must not disappear due to an optional
            // identity failure.
            foreach (var write in writes)
            {
                if (await _repository.TryInsertQuotaSampleAsync(write, cancellationToken))
                    storedSlots |= QuotaPollEvidence.Slot(write.Quota.WindowName);
            }
        }

        await StoreRateLimitObservationsAsync(result, storedSlots, accountScope?.AccountScopeHash, cancellationToken);
        _parsedWindows += result.Windows.Count;
        if (!string.Equals(result.State, "ready", StringComparison.Ordinal))
        {
            _fetchErrors++;
        }

        var diagnosticState = result.Windows.Count > 0
            ? string.Equals(result.State, "ready", StringComparison.Ordinal)
                ? "healthy"
                : "degraded"
            : "degraded";
        var safeFailure = string.IsNullOrWhiteSpace(result.FailureCode)
            ? "none"
            : result.FailureCode;
        var windowNames = result.Windows.Count == 0
            ? "none"
            : string.Join(
                ",",
                result.Windows.Select(static item => item.WindowName));
        var previousDiagnostic = (await _repository.GetDiagnosticsAsync(cancellationToken))
            .FirstOrDefault(
                static item => item.SourceId == DiagnosticSourceId);
        var acceptedUsableBatch = result.Windows.Count > 0;
        var lastSuccessAt = acceptedUsableBatch
            ? result.FetchedAt
            : previousDiagnostic?.LastSuccessAt;
        var lastFailureCode = string.Equals(
                result.State,
                "ready",
                StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(result.FailureCode)
                ? null
                : safeFailure == "none"
                    ? result.State
                    : safeFailure;
        await _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                DiagnosticSourceId,
                "codex",
                diagnosticState,
                $"Codex app-server quota v{CodexAppServerQuotaClient.ProtocolVersion}; "
                + $"windows={windowNames}; status={result.State}; code={safeFailure}.",
                result.FetchedAt,
                _parsedWindows,
                _fetchErrors,
                0,
                result.Windows.Count > 0 ? 100 : 0,
                LastAttemptAt: result.FetchedAt,
                LastSuccessAt: lastSuccessAt,
                LastFailureCode: lastFailureCode),
            cancellationToken);
        _notifyDataChanged?.Invoke();
        return result;
    }

    /// <summary>
    /// Appends the poll's rate-limit readings to codex_rate_limit_observations
    /// (INSERT OR IGNORE). Isolated: a failure here is counted but never changes
    /// quota sample storage, diagnostics or the polling schedule.
    /// </summary>
    private async Task StoreRateLimitObservationsAsync(
        CodexQuotaFetchResult result,
        int storedSlots,
        string? admissionScope,
        CancellationToken cancellationToken)
    {
        if (result.RateLimitObservations.Count == 0)
        {
            return;
        }

        try
        {
            var observations = await _repository.InsertCodexRateLimitObservationsAsync(
                result.RateLimitObservations,
                cancellationToken);
            var evidence = result.RateLimitAccountLinks;
            if (evidence.Count != 0)
            {
                var reference = QuotaPollEvidence.Reference(QuotaPollEvidence.Fingerprint(result.FetchedAt, admissionScope), storedSlots);
                evidence = evidence.Select(link => link is
                    { ScopeKind: CodexRateLimitAccountEvidence.ScopeObservation,
                      EvidenceType: CodexRateLimitAccountEvidence.AppServerAccountHash,
                      Relation: CodexRateLimitAccountEvidence.Asserts }
                    && link.EvidenceRef?.StartsWith("batch:", StringComparison.Ordinal) == true
                    ? link with { EvidenceRef = reference } : link).ToArray();
            }
            var links = await _repository.InsertCodexRateLimitAccountLinksAsync(evidence, cancellationToken);
            CodexRateLimitObservationTelemetry.RecordAppServerInserted(observations, links);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            CodexRateLimitObservationTelemetry.RecordAppServerFailure(exception);
        }
    }

    private static QuotaAccountScopeV12? TryCreateAccountScope(
        CodexQuotaFetchResult result)
    {
        if (!string.Equals(
                result.AccountScopeProvenance,
                CodexAppServerQuotaClient.AccountScopeProvenanceAccountReadEmailV1,
                StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(result.AccountScopeHash)
            || result.AccountScopeHash.Length != 64
            || result.AccountScopeHash.Any(
                static character => !Uri.IsHexDigit(character)))
        {
            return null;
        }

        return new QuotaAccountScopeV12(
            result.AccountScopeHash.ToLowerInvariant(),
            TelemetryRepository.AccountReadEmailScopeSourceV12);
    }

    private static string ClassifyThrownFetchFailure(Exception exception) =>
        exception switch
        {
            TimeoutException or OperationCanceledException => "quota_fetch_timeout",
            UnauthorizedAccessException => "quota_fetch_access_denied",
            IOException => "quota_fetch_io_failed",
            _ => "quota_fetch_failed"
        };

    private static void ValidateInterval(TimeSpan interval, string parameterName)
    {
        if (interval <= TimeSpan.Zero || interval > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }
}
