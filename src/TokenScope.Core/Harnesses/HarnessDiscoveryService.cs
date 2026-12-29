using System.Collections.Frozen;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace TokenScope.Core.Harnesses;

/// <summary>
/// Configuration and injectable clocks/delayers for <see cref="HarnessDiscoveryService"/>.
/// </summary>
public sealed class HarnessDiscoveryOptions
{
    public bool Enabled { get; init; } = true;
    public bool WslDiscoveryEnabled { get; init; } = false;
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan UninstalledReprobeInterval { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan ActivePollInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan IdlePollInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan UnavailableRetryInterval { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan DisposeTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public string? UserProfileDirectory { get; init; }
    public string? LocalAppDataDirectory { get; init; }
    public string? RoamingAppDataDirectory { get; init; }
    public IReadOnlyList<string> KnownProjectRoots { get; init; } = [];
    public IReadOnlySet<string> DisabledHarnesses { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;
    public Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } = static (delay, ct) => Task.Delay(delay, ct);
}

/// <summary>
/// Bounded summary returned by a single <see cref="HarnessDiscoveryService.RefreshAsync"/> cycle.
/// </summary>
public sealed record HarnessDiscoveryCycleResult(
    int ProbedCount,
    int CollectedCount,
    int InstalledSlotCount,
    int ActiveSlotCount,
    int EventsRead,
    int EventsInserted,
    int CheckpointsFlushed,
    int RegistryWrites);

/// <summary>
/// Probe-first background coordinator for local and WSL2 agent harness collectors.
/// <para>
/// Absent and disabled harnesses only write when retiring a previously visible registration.
/// Provides zero diagnostics and zero collection work for these harnesses,
/// deferred startup (default 3s initial delay), adaptive 30s/5m/10m scheduling, and bounded 2s disposal.
/// </para>
/// </summary>
public sealed class HarnessDiscoveryService : IAsyncDisposable
{
    private static readonly TimeSpan MinimumLoopDelay = TimeSpan.FromMilliseconds(50);
    private static readonly HarnessDiscoveryCycleResult EmptyCycleResult = new(0, 0, 0, 0, 0, 0, 0, 0);

    private readonly IHarnessUsageStore _store;
    private readonly HarnessDiscoveryOptions _options;
    private readonly HashSet<string> _disabledHarnesses;
    private readonly CollectorSlotState[] _slots;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;
    private int _collectorsDisposalCompleted;
    private bool _registryRestored;
    private long _lastCycleMonotonicMs;
    private long _lastCycleCompletedUtcTicks;

    private DiscoveredHarnessStatus[] _currentStatuses = Array.Empty<DiscoveredHarnessStatus>();
    private HarnessProbeResult[] _currentProbes = Array.Empty<HarnessProbeResult>();
    // A manual refresh can complete discovery before the background loop starts.
    // Each RunAsync owns a new snapshot so a late refresh cannot revive a stopped run.
    private DiscoveryRun? _run = new(CancellationToken.None);

    public HarnessDiscoveryService(
        IHarnessUsageStore store,
        IEnumerable<IHarnessCollector> collectors,
        HarnessDiscoveryOptions? options = null,
        WslLocalHomeResolver? wslResolver = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(collectors);

        _store = store;
        _options = options ?? new HarnessDiscoveryOptions();
        WslResolver = wslResolver
            ?? (_options.WslDiscoveryEnabled
                ? new WslLocalHomeResolver()
                : new WslLocalHomeResolver(registrySource: EmptyWslRegistrySource.Instance));

        _disabledHarnesses = new HashSet<string>(StringComparer.Ordinal);
        if (_options.DisabledHarnesses is not null)
        {
            foreach (var rawId in _options.DisabledHarnesses)
            {
                var normalized = HarnessIds.Normalize(rawId);
                if (!string.Equals(normalized, HarnessIds.Unknown, StringComparison.Ordinal))
                {
                    _disabledHarnesses.Add(normalized);
                }
            }
        }

        _slots = collectors
            .Where(static collector => collector is not null)
            .Select(static collector => new CollectorSlotState(collector, HarnessIds.Normalize(collector.HarnessId)))
            .ToArray();
    }

    public WslLocalHomeResolver WslResolver { get; }

    public IReadOnlyList<DiscoveredHarnessStatus> CurrentStatuses => Volatile.Read(ref _currentStatuses);

    public IReadOnlyList<HarnessProbeResult> CurrentProbes => Volatile.Read(ref _currentProbes);

    public bool HasCompletedInitialDiscovery => Interlocked.Read(ref _lastCycleCompletedUtcTicks) != 0;

    public DateTimeOffset? LastProbeAtUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastCycleCompletedUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    internal long LastCycleMonotonicMilliseconds => Volatile.Read(ref _lastCycleMonotonicMs);

    internal HarnessDedupContext CurrentDedupContext
    {
        get
        {
            var run = Volatile.Read(ref _run);
            if (!_options.Enabled || Volatile.Read(ref _disposed) != 0 || !HasCompletedInitialDiscovery
                || run is null || run.Token.IsCancellationRequested)
                return HarnessDedupContext.Empty;

            var coverage = Volatile.Read(ref run.Coverage);
            if (coverage.Length == 0) return HarnessDedupContext.Empty;
            var now = _options.UtcNow();
            HashSet<(string HarnessId, string PlatformEnv)>? activePlatforms = null;
            HashSet<(string HarnessId, string SessionId)>? activeSessions = null;
            HashSet<(string HarnessId, string ResponseFingerprint)>? activeResponses = null;
            foreach (var item in coverage)
            {
                if (now >= item.Until) continue;
                var harnessId = item.Slot.NormalizedHarnessId;
                activePlatforms ??= [];
                activePlatforms.Add((harnessId, item.PlatformEnv));
                foreach (var session in item.Sessions)
                {
                    if (now < session.Until)
                    {
                        activeSessions ??= [];
                        activeSessions.Add((harnessId, session.Value));
                    }
                }
                foreach (var response in item.Responses)
                {
                    if (now < response.Until)
                    {
                        activeResponses ??= [];
                        activeResponses.Add((harnessId, response.Value));
                    }
                }
            }
            if (activePlatforms is null) return HarnessDedupContext.Empty;
            return new HarnessDedupContext
            {
                ActiveTier1ByPlatform = activePlatforms.ToFrozenSet(),
                ActiveTier1LoopbackSessions = activeSessions?.ToFrozenSet()
                    ?? FrozenSet<(string HarnessId, string SessionId)>.Empty,
                ActiveTier1LoopbackResponses = activeResponses?.ToFrozenSet()
                    ?? FrozenSet<(string HarnessId, string ResponseFingerprint)>.Empty
            };
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        using (linkedCts)
        {
            var token = linkedCts.Token;
            var run = new DiscoveryRun(token);
            Volatile.Write(ref _run, run);
            try
            {
                if (_options.InitialDelay > TimeSpan.Zero)
                {
                    await _options.DelayAsync(_options.InitialDelay, token).ConfigureAwait(false);
                }

                while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    TimeSpan? retryDelay = null;
                    try
                    {
                        await RefreshAsync(forceProbe: false, cancellationToken: token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is SqliteException { SqliteErrorCode: 5 or 6 }
                        or IOException or TimeoutException)
                    {
                        token.ThrowIfCancellationRequested();
                        // PersistedEntries only advances after commit. The next pass will retry
                        // the latest outstanding registrations, even for slots not due to poll.
                        Trace.TraceWarning("Harness registry refresh will retry after {0}.",
                            ex is SqliteException sql ? $"SQLite {sql.SqliteErrorCode}" : ex.GetType().Name);
                        retryDelay = _options.UnavailableRetryInterval > MinimumLoopDelay
                            ? _options.UnavailableRetryInterval : MinimumLoopDelay;
                    }
                    if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    {
                        break;
                    }

                    var delay = retryDelay ?? ComputeNextWakeDelay(_options.UtcNow().ToUniversalTime());
                    await _options.DelayAsync(delay, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Graceful background cancellation without unhandled exceptions.
            }
            finally
            {
                Interlocked.CompareExchange(ref _run, null, run);
            }
        }
    }

    public async Task<HarnessDiscoveryCycleResult> RefreshAsync(
        bool forceProbe = false,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return EmptyCycleResult;
        }

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return EmptyCycleResult;
        }

        var gateAcquired = false;
        try
        {
            var effectiveToken = linkedCts.Token;
            await _gate.WaitAsync(effectiveToken).ConfigureAwait(false);
            gateAcquired = true;
            if (Volatile.Read(ref _disposed) != 0)
            {
                return EmptyCycleResult;
            }

            var run = Volatile.Read(ref _run);
            // Only publish again once the entire pass (including registration) succeeds.
            var previousCoverage = run is null ? Array.Empty<Tier1Coverage>() : Interlocked.Exchange(ref run.Coverage, []);
            var coverage = new List<Tier1Coverage>();
            var nowUtc = _options.UtcNow().ToUniversalTime();
            IReadOnlyList<WslDistroHome> wslHomes = Array.Empty<WslDistroHome>();
            if (_options.WslDiscoveryEnabled)
            {
                await WslResolver.RefreshAsync(nowUtc, effectiveToken).ConfigureAwait(false);
                wslHomes = WslResolver.ReachableHomes;
            }

            var discoveryContext = new HarnessDiscoveryContext(
                NowUtc: nowUtc,
                UserProfileDirectory: _options.UserProfileDirectory,
                LocalAppDataDirectory: _options.LocalAppDataDirectory,
                RoamingAppDataDirectory: _options.RoamingAppDataDirectory,
                WslHomes: wslHomes,
                KnownProjectRoots: _options.KnownProjectRoots ?? Array.Empty<string>(),
                DisabledHarnesses: _disabledHarnesses);

            var probedCount = 0;
            var collectedCount = 0;
            var eventsRead = 0;
            var eventsInserted = 0;
            var checkpointsFlushed = 0;
            if (!_registryRestored)
            {
                _registryRestored = await TryRestoreRegistryAsync(effectiveToken).ConfigureAwait(false);
            }

            foreach (var slot in _slots)
            {
                effectiveToken.ThrowIfCancellationRequested();

                if (_disabledHarnesses.Contains(slot.NormalizedHarnessId))
                {
                    slot.LastProbe = FallbackProbe(slot, HarnessInstallState.Disabled, nowUtc, errorCode: null);
                    slot.LastEntry = BuildRegistryEntry(
                        slot,
                        slot.LastProbe,
                        HarnessInstallState.Disabled,
                        slot.LastProbe.LastActivityAtUtc,
                        errorCode: null);
                    slot.NextProbeAtUtc = DateTimeOffset.MaxValue;
                    slot.NextCollectAtUtc = DateTimeOffset.MaxValue;
                    continue;
                }

                var shouldProbe = forceProbe
                    || slot.LastProbe is null
                    || nowUtc >= slot.NextProbeAtUtc;

                var shouldCollectWhenProbeSkipped = !shouldProbe
                    && slot.LastProbe is { InstallState: HarnessInstallState.InstalledIdle or HarnessInstallState.Active }
                    && slot.LastEntry is not { InstallState: HarnessInstallState.Unavailable }
                    && (slot.NeedsFullScan || !slot.HasCollectedSinceInstall || nowUtc >= slot.NextCollectAtUtc);

                if (!shouldProbe && !shouldCollectWhenProbeSkipped)
                {
                    foreach (var item in previousCoverage)
                        if (item.Slot == slot && nowUtc < item.Until)
                            coverage.Add(item);
                    continue;
                }

                HarnessProbeResult probe;
                if (shouldProbe)
                {
                    probedCount++;
                    probe = await ProbeSafelyAsync(slot, discoveryContext, nowUtc, effectiveToken)
                        .ConfigureAwait(false);
                    if (slot.LastProbe?.InstanceSlot != probe.InstanceSlot)
                    {
                        slot.LastActivityAtUtc = slot.PersistedEntries.GetValueOrDefault(probe.InstanceSlot)?.LastActivityAt;
                        slot.NeedsFullScan = true;
                    }
                    slot.LastProbe = probe;
                }
                else
                {
                    probe = slot.LastProbe!;
                }

                if (probe.InstallState == HarnessInstallState.NotInstalled)
                {
                    slot.HasCollectedSinceInstall = false;
                    slot.NeedsFullScan = true;
                    slot.NextProbeAtUtc = nowUtc + _options.UninstalledReprobeInterval;
                    slot.NextCollectAtUtc = DateTimeOffset.MaxValue;

                    slot.LastEntry = BuildRegistryEntry(
                        slot,
                        probe,
                        HarnessInstallState.NotInstalled,
                        lastActivityAtUtc: null,
                        errorCode: null);

                    continue;
                }

                if (probe.InstallState == HarnessInstallState.Disabled)
                {
                    slot.NextProbeAtUtc = DateTimeOffset.MaxValue;
                    slot.NextCollectAtUtc = DateTimeOffset.MaxValue;
                    slot.LastEntry = BuildRegistryEntry(
                        slot,
                        probe,
                        HarnessInstallState.Disabled,
                        slot.LastActivityAtUtc,
                        errorCode: null);
                    continue;
                }

                if (probe.InstallState == HarnessInstallState.Unavailable)
                {
                    slot.NeedsFullScan = true;
                    slot.NextProbeAtUtc = nowUtc + _options.UnavailableRetryInterval;
                    slot.NextCollectAtUtc = nowUtc + _options.UnavailableRetryInterval;

                    var unavailableActivity = MaxTimestamp(slot.LastActivityAtUtc, probe.LastActivityAtUtc);
                    slot.LastActivityAtUtc = unavailableActivity;
                    slot.LastEntry = BuildRegistryEntry(
                        slot,
                        probe,
                        HarnessInstallState.Unavailable,
                        unavailableActivity,
                        probe.ErrorCode);

                    continue;
                }

                // InstalledIdle or Active
                var shouldCollect = slot.NeedsFullScan
                    || !slot.HasCollectedSinceInstall
                    || forceProbe
                    || nowUtc >= slot.NextCollectAtUtc;

                HarnessCollectResult? collectResult = null;
                Tier1CoverageStore? evidence = null;
                if (shouldCollect)
                {
                    collectedCount++;
                    var fullScan = slot.NeedsFullScan || !slot.HasCollectedSinceInstall;
                    if (slot.Collector.SourceTier == HarnessSourceTier.NativeResponseLedger)
                        evidence = new Tier1CoverageStore(_store, slot.Collector, nowUtc);
                    var collectContext = new HarnessCollectContext(
                        NowUtc: nowUtc,
                        Store: evidence ?? _store,
                        Discovery: discoveryContext,
                        Probe: probe,
                        FullScan: fullScan);
                    collectResult = await CollectSafelyAsync(slot, collectContext, effectiveToken)
                        .ConfigureAwait(false);
                    eventsRead += collectResult.EventsRead;
                    eventsInserted += collectResult.EventsInserted;
                    checkpointsFlushed += collectResult.CheckpointsUpdated;
                }

                var effectiveErrorCode = collectResult?.ErrorCode ?? probe.ErrorCode;
                var effectiveInstallState = IsUnavailableCollectError(collectResult?.ErrorCode)
                    || (evidence is not null && !string.IsNullOrWhiteSpace(effectiveErrorCode))
                    ? HarnessInstallState.Unavailable
                    : probe.InstallState;
                if (evidence is not null && effectiveInstallState != HarnessInstallState.Unavailable
                    && collectResult is { EventsRead: > 0 } && collectResult.InstanceSlot == probe.InstanceSlot
                    && collectResult.HarnessId == slot.NormalizedHarnessId && probe.HarnessId == slot.NormalizedHarnessId)
                {
                    foreach (var item in evidence.Coverage())
                    {
                        // Even an idle directory can contain a freshly updated response.
                        effectiveInstallState = HarnessInstallState.Active;
                        var nextPoll = nowUtc + _options.ActivePollInterval;
                        static DateTimeOffset Cap(DateTimeOffset value, DateTimeOffset limit) => value < limit ? value : limit;
                        var sessions = item.Sessions.Select(s => new TimedEvidence(s.SessionId, Cap(s.Until, nextPoll))).ToArray();
                        var responses = item.Responses.Select(r => new TimedEvidence(r.ResponseFingerprint, Cap(r.Until, nextPoll))).ToArray();
                        coverage.Add(new(slot, item.Platform, Cap(item.Until, nextPoll), sessions, responses));
                    }
                }
                var mergedActivity = MaxTimestamp(
                    MaxTimestamp(slot.LastActivityAtUtc, probe.LastActivityAtUtc),
                    collectResult?.LatestObservedAtUtc);
                slot.LastActivityAtUtc = mergedActivity;

                if (shouldCollect)
                {
                    if (effectiveInstallState == HarnessInstallState.Unavailable)
                    {
                        slot.NeedsFullScan = true;
                        slot.NextProbeAtUtc = nowUtc + _options.UnavailableRetryInterval;
                        slot.NextCollectAtUtc = nowUtc + _options.UnavailableRetryInterval;
                    }
                    else
                    {
                        slot.HasCollectedSinceInstall = true;
                        slot.NeedsFullScan = false;
                        var nextInterval = effectiveInstallState == HarnessInstallState.Active
                            ? _options.ActivePollInterval
                            : _options.IdlePollInterval;
                        slot.NextProbeAtUtc = nowUtc + nextInterval;
                        slot.NextCollectAtUtc = nowUtc + nextInterval;
                    }
                }
                else if (shouldProbe)
                {
                    var nextInterval = effectiveInstallState == HarnessInstallState.Active
                        ? _options.ActivePollInterval
                        : _options.IdlePollInterval;
                    slot.NextProbeAtUtc = nowUtc + nextInterval;
                }

                slot.LastEntry = BuildRegistryEntry(
                    slot,
                    probe,
                    effectiveInstallState,
                    mergedActivity,
                    effectiveErrorCode);
            }

            effectiveToken.ThrowIfCancellationRequested();
            var registryWriteCount = await PersistRegistryChangesAsync(effectiveToken).ConfigureAwait(false);
            effectiveToken.ThrowIfCancellationRequested();
            PublishSnapshots(out var installedSlotCount, out var activeSlotCount);
            Interlocked.Exchange(ref _lastCycleCompletedUtcTicks, nowUtc.UtcTicks);
            Volatile.Write(ref _lastCycleMonotonicMs, _options.MonotonicMilliseconds());
            if (run is not null && _registryRestored)
                Volatile.Write(ref run.Coverage, coverage.ToArray());

            return new HarnessDiscoveryCycleResult(
                ProbedCount: probedCount,
                CollectedCount: collectedCount,
                InstalledSlotCount: installedSlotCount,
                ActiveSlotCount: activeSlotCount,
                EventsRead: eventsRead,
                EventsInserted: eventsInserted,
                CheckpointsFlushed: checkpointsFlushed,
                RegistryWrites: registryWriteCount);
        }
        catch (OperationCanceledException) when (
            Volatile.Read(ref _disposed) != 0
            && !cancellationToken.IsCancellationRequested)
        {
            return EmptyCycleResult;
        }
        finally
        {
            linkedCts.Dispose();
            if (gateAcquired)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    await DisposeCollectorsUnderGateAsync().ConfigureAwait(false);
                }

                _gate.Release();

                // Close the narrow race where DisposeAsync timed out just before _gate.Release()
                // after this finally checked _disposed == 0.
                if (Volatile.Read(ref _disposed) != 0
                    && Volatile.Read(ref _collectorsDisposalCompleted) == 0
                    && _gate.Wait(0))
                {
                    try
                    {
                        await DisposeCollectorsUnderGateAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
            }
        }
    }

    private async Task<bool> TryRestoreRegistryAsync(CancellationToken cancellationToken)
    {
        // GetRegistryEntriesAsync ensures the sidecar schema. Check for local history
        // read-only first so a fresh install never creates the database or its tables.
        if (_slots.Length == 0 || _store is not HarnessUsageStore store || !File.Exists(store.DatabasePath))
            return true;

        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = store.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString()))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='harness_registry';";
                if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null) return true;
                command.CommandText = """
                    SELECT 1 FROM harness_registry
                    WHERE install_state <> 'not_installed' AND source_tier BETWEEN 10 AND 40
                      AND discovery_kind IN ('local_probe','wsl_probe')
                    LIMIT 1;
                    """;
                if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null) return true;
            }

            var entries = await store.GetRegistryEntriesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (entry.DiscoveryKind is not (HarnessDiscoveryKind.LocalProbe or HarnessDiscoveryKind.WslProbe))
                    continue;
                var slot = Array.Find(_slots, s => s.NormalizedHarnessId == entry.HarnessId);
                if (slot is not null) slot.PersistedEntries[entry.InstanceSlot] = entry;
            }
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            // A busy or locked database can be retried on the next discovery cycle.
            return false;
        }
    }

    private async Task<int> PersistRegistryChangesAsync(CancellationToken cancellationToken)
    {
        var writes = new List<(CollectorSlotState Slot, HarnessRegistryEntry Entry)>();
        foreach (var slot in _slots)
        {
            if (slot.LastEntry is not { } entry) continue;
            if (!slot.WasPersistedAsVisible
                && entry.InstallState is HarnessInstallState.NotInstalled or HarnessInstallState.Disabled)
                continue;

            // A miss normally reports "windows", even when the previous key was wsl:<distro>.
            // Retire old keys in the same transaction as any replacement registration.
            foreach (var previous in slot.PersistedEntries.Values)
            {
                if (entry.InstallState != HarnessInstallState.NotInstalled && previous.InstanceSlot == entry.InstanceSlot)
                    continue;
                writes.Add((slot, previous with
                {
                    InstallState = HarnessInstallState.NotInstalled,
                    LastProbeAt = entry.LastProbeAt,
                    LastErrorCode = null
                }));
            }

            if (entry.InstallState != HarnessInstallState.NotInstalled
                && HasRegistryEntryChanged(slot.PersistedEntries.GetValueOrDefault(entry.InstanceSlot), entry))
                writes.Add((slot, entry));
        }

        if (writes.Count == 0) return 0;
        await _store.UpsertRegistryEntriesAsync(writes.Select(static item => item.Entry).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        foreach (var (slot, entry) in writes)
        {
            if (entry.InstallState == HarnessInstallState.NotInstalled)
                slot.PersistedEntries.Remove(entry.InstanceSlot);
            else
                slot.PersistedEntries[entry.InstanceSlot] = entry;
        }
        return writes.Count;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // DisposeAsync exclusively owns _disposeCts cancellation and disposal so RefreshAsync's
        // finally block can never dispose _disposeCts before Cancel() delivers the stop signal to RunAsync().
        var timeout = _options.DisposeTimeout > TimeSpan.Zero
            ? _options.DisposeTimeout
            : TimeSpan.FromSeconds(2);
        var started = Stopwatch.GetTimestamp();

        var acquired = false;
        try
        {
            _disposeCts.Cancel();

            acquired = await _gate.WaitAsync(timeout).ConfigureAwait(false);
            if (!acquired)
            {
                // An active RefreshAsync is still unwinding past the bounded disposal deadline.
                // Never dispose collectors concurrently with an active collection cycle; RefreshAsync's
                // finally block will dispose each collector once after exiting while holding _gate.
                return;
            }

            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            var collectorBudget = remaining > TimeSpan.FromMilliseconds(50)
                ? remaining
                : TimeSpan.FromMilliseconds(50);
            await DisposeCollectorsUnderGateAsync(collectorBudget).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Bounded best-effort disposal must never throw.
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }

            try
            {
                _disposeCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task DisposeCollectorsUnderGateAsync(TimeSpan? budgetOverride = null)
    {
        var timeout = budgetOverride
            ?? (_options.DisposeTimeout > TimeSpan.Zero
                ? _options.DisposeTimeout
                : TimeSpan.FromSeconds(2));

        try
        {
            if (_slots.Length > 0)
            {
                var disposeTasks = _slots
                    .Select(static slot => DisposeCollectorOnceSafelyAsync(slot))
                    .ToArray();
                await Task.WhenAll(disposeTasks).WaitAsync(timeout).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Bounded best-effort disposal must never throw.
        }
        finally
        {
            Volatile.Write(ref _collectorsDisposalCompleted, 1);
        }
    }

    private static async Task DisposeCollectorOnceSafelyAsync(CollectorSlotState slot)
    {
        if (Interlocked.Exchange(ref slot.Disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await slot.Collector.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Swallow per-collector disposal errors so sibling collectors still flush.
        }
    }

    private static async Task<HarnessProbeResult> ProbeSafelyAsync(
        CollectorSlotState slot,
        HarnessDiscoveryContext context,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            var probe = await slot.Collector.ProbeAsync(context, cancellationToken).ConfigureAwait(false);
            return probe with
            {
                HarnessId = HarnessIds.Normalize(string.IsNullOrWhiteSpace(probe.HarnessId) ? slot.NormalizedHarnessId : probe.HarnessId),
                InstanceSlot = string.IsNullOrWhiteSpace(probe.InstanceSlot) ? "default" : probe.InstanceSlot.Trim(),
                PlatformEnv = HarnessPlatformEnvs.Normalize(probe.PlatformEnv),
                ProbedAtUtc = probe.ProbedAtUtc == default ? nowUtc : probe.ProbedAtUtc.ToUniversalTime()
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return FallbackProbe(slot, HarnessInstallState.Unavailable, nowUtc, "probe_failed");
        }
    }

    private static HarnessProbeResult FallbackProbe(
        CollectorSlotState slot, HarnessInstallState state, DateTimeOffset nowUtc, string? errorCode)
    {
        var prior = slot.LastPersistedEntry;
        return new HarnessProbeResult(
            HarnessId: slot.NormalizedHarnessId,
            InstanceSlot: prior?.InstanceSlot ?? slot.LastProbe?.InstanceSlot ?? "default",
            InstallState: state,
            DiscoveryKind: prior?.DiscoveryKind ?? slot.LastProbe?.DiscoveryKind ?? HarnessDiscoveryKind.LocalProbe,
            PlatformEnv: prior?.PlatformEnv ?? slot.LastProbe?.PlatformEnv ?? HarnessPlatformEnvs.Windows,
            WslDistro: prior?.WslDistro ?? slot.LastProbe?.WslDistro,
            RootLocatorHash: prior?.RootLocatorHash ?? slot.LastProbe?.RootLocatorHash,
            ProbedAtUtc: nowUtc,
            LastActivityAtUtc: slot.LastActivityAtUtc ?? prior?.LastActivityAt,
            ErrorCode: errorCode,
            MetadataJson: prior?.MetadataJson ?? slot.LastProbe?.MetadataJson);
    }

    private static async Task<HarnessCollectResult> CollectSafelyAsync(
        CollectorSlotState slot,
        HarnessCollectContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await slot.Collector.CollectOnceAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new HarnessCollectResult(
                HarnessId: slot.NormalizedHarnessId,
                InstanceSlot: context.Probe.InstanceSlot,
                EventsRead: 0,
                EventsInserted: 0,
                EventsSuperseded: 0,
                EventsCorroborationOnly: 0,
                EventsDuplicate: 0,
                CheckpointsUpdated: 0,
                LatestObservedAtUtc: null,
                ErrorCode: "collect_failed");
        }
    }

    private static HarnessRegistryEntry BuildRegistryEntry(
        CollectorSlotState slot,
        HarnessProbeResult probe,
        HarnessInstallState effectiveInstallState,
        DateTimeOffset? lastActivityAtUtc,
        string? errorCode)
    {
        var displayName = string.IsNullOrWhiteSpace(slot.Collector.DisplayName)
            ? HarnessRegistryDefaults.ResolveDisplayName(slot.NormalizedHarnessId)
            : slot.Collector.DisplayName.Trim();

        return new HarnessRegistryEntry(
            HarnessId: slot.NormalizedHarnessId,
            InstanceSlot: string.IsNullOrWhiteSpace(probe.InstanceSlot) ? "default" : probe.InstanceSlot.Trim(),
            DisplayName: displayName,
            SourceTier: slot.Collector.SourceTier,
            DiscoveryKind: probe.DiscoveryKind,
            InstallState: effectiveInstallState,
            PlatformEnv: HarnessPlatformEnvs.Normalize(probe.PlatformEnv),
            WslDistro: string.IsNullOrWhiteSpace(probe.WslDistro) ? null : probe.WslDistro.Trim(),
            RootLocatorHash: string.IsNullOrWhiteSpace(probe.RootLocatorHash) ? null : probe.RootLocatorHash.Trim(),
            LastProbeAt: probe.ProbedAtUtc,
            LastActivityAt: lastActivityAtUtc,
            LastErrorCode: string.IsNullOrWhiteSpace(errorCode) ? null : errorCode.Trim(),
            MetadataJson: string.IsNullOrWhiteSpace(probe.MetadataJson) ? null : probe.MetadataJson);
    }

    private static bool IsUnavailableCollectError(string? errorCode) =>
        string.Equals(errorCode, "unsupported_schema", StringComparison.OrdinalIgnoreCase)
        || string.Equals(errorCode, "access_denied", StringComparison.OrdinalIgnoreCase)
        || string.Equals(errorCode, "collect_failed", StringComparison.OrdinalIgnoreCase);

    private static bool HasRegistryEntryChanged(HarnessRegistryEntry? previous, HarnessRegistryEntry current)
    {
        if (previous is null)
        {
            return true;
        }

        return !string.Equals(previous.HarnessId, current.HarnessId, StringComparison.Ordinal)
            || !string.Equals(previous.InstanceSlot, current.InstanceSlot, StringComparison.Ordinal)
            || !string.Equals(previous.DisplayName, current.DisplayName, StringComparison.Ordinal)
            || previous.SourceTier != current.SourceTier
            || previous.DiscoveryKind != current.DiscoveryKind
            || previous.InstallState != current.InstallState
            || !string.Equals(previous.PlatformEnv, current.PlatformEnv, StringComparison.Ordinal)
            || !string.Equals(previous.WslDistro, current.WslDistro, StringComparison.Ordinal)
            || !string.Equals(previous.RootLocatorHash, current.RootLocatorHash, StringComparison.Ordinal)
            || previous.LastActivityAt != current.LastActivityAt
            || !string.Equals(previous.LastErrorCode, current.LastErrorCode, StringComparison.Ordinal)
            || !string.Equals(previous.MetadataJson, current.MetadataJson, StringComparison.Ordinal);
    }

    private static DateTimeOffset? MaxTimestamp(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (!left.HasValue)
        {
            return right?.ToUniversalTime();
        }

        if (!right.HasValue)
        {
            return left.Value.ToUniversalTime();
        }

        var leftUtc = left.Value.ToUniversalTime();
        var rightUtc = right.Value.ToUniversalTime();
        return leftUtc >= rightUtc ? leftUtc : rightUtc;
    }

    private void PublishSnapshots(out int installedSlotCount, out int activeSlotCount)
    {
        var probes = new List<HarnessProbeResult>(_slots.Length);
        var statuses = new List<DiscoveredHarnessStatus>(_slots.Length);
        installedSlotCount = 0;
        activeSlotCount = 0;

        foreach (var slot in _slots)
        {
            if (slot.LastProbe is not null)
            {
                probes.Add(slot.LastProbe);
            }

            if (slot.LastEntry is { } entry && entry.InstallState != HarnessInstallState.NotInstalled)
            {
                statuses.Add(HarnessRegistryDefaults.ToDiscoveredStatus(entry, isCorroboratingActiveTier1: false));
                if (entry.InstallState is HarnessInstallState.InstalledIdle or HarnessInstallState.Active)
                {
                    installedSlotCount++;
                }

                if (entry.InstallState == HarnessInstallState.Active)
                {
                    activeSlotCount++;
                }
            }
        }

        statuses.Sort(static (a, b) =>
        {
            var tierCompare = a.SourceTier.CompareTo(b.SourceTier);
            if (tierCompare != 0)
            {
                return tierCompare;
            }

            var idCompare = string.CompareOrdinal(a.HarnessId, b.HarnessId);
            if (idCompare != 0)
            {
                return idCompare;
            }

            return string.CompareOrdinal(a.InstanceSlot, b.InstanceSlot);
        });

        Volatile.Write(ref _currentProbes, probes.ToArray());
        Volatile.Write(ref _currentStatuses, statuses.ToArray());
    }

    private TimeSpan ComputeNextWakeDelay(DateTimeOffset nowUtc)
    {
        var earliestDue = DateTimeOffset.MaxValue;
        foreach (var slot in _slots)
        {
            if (_disabledHarnesses.Contains(slot.NormalizedHarnessId))
            {
                continue;
            }

            if (slot.NextProbeAtUtc < earliestDue)
            {
                earliestDue = slot.NextProbeAtUtc;
            }

            if (slot.NextCollectAtUtc < earliestDue)
            {
                earliestDue = slot.NextCollectAtUtc;
            }
        }

        if (earliestDue == DateTimeOffset.MaxValue)
        {
            return _options.UninstalledReprobeInterval > TimeSpan.Zero
                ? _options.UninstalledReprobeInterval
                : TimeSpan.FromMinutes(10);
        }

        var remaining = earliestDue - nowUtc;
        return remaining > MinimumLoopDelay ? remaining : MinimumLoopDelay;
    }

    private readonly record struct TimedEvidence(string Value, DateTimeOffset Until);

    private sealed record Tier1Coverage(
        CollectorSlotState Slot,
        string PlatformEnv,
        DateTimeOffset Until,
        IReadOnlyList<TimedEvidence> Sessions,
        IReadOnlyList<TimedEvidence> Responses);

    private sealed class DiscoveryRun(CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
        public Tier1Coverage[] Coverage = [];
    }

    private sealed class CollectorSlotState(IHarnessCollector collector, string normalizedHarnessId)
    {
        public IHarnessCollector Collector { get; } = collector;
        public string NormalizedHarnessId { get; } = normalizedHarnessId;
        public HarnessProbeResult? LastProbe { get; set; }
        public HarnessRegistryEntry? LastEntry { get; set; }
        // Earlier versions could leave more than one local registration visible.
        public Dictionary<string, HarnessRegistryEntry> PersistedEntries { get; } = new(StringComparer.Ordinal);
        public HarnessRegistryEntry? LastPersistedEntry => PersistedEntries.Values.MaxBy(static e => e.LastProbeAt);
        public DateTimeOffset? LastActivityAtUtc { get; set; }
        public DateTimeOffset NextProbeAtUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset NextCollectAtUtc { get; set; } = DateTimeOffset.MinValue;
        public bool WasPersistedAsVisible => PersistedEntries.Count != 0;
        public bool HasCollectedSinceInstall { get; set; }
        public bool NeedsFullScan { get; set; } = true;
        public int Disposed;
    }
}
