using System.Diagnostics;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using ZstdSharp;

namespace TokenScope.Core.Collectors;

public sealed record CodexRateLimitObservationCollectorOptions
{
    /// <summary>Rollout roots, e.g. ~\.codex\sessions and ~\.codex\archived_sessions.</summary>
    public required IReadOnlyList<string> Roots { get; init; }

    internal FixtureSources? Fixture { get; init; }
    internal int ReceiptBatchBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Delay discovery of all roots. Live receipts have their own bounded path.</summary>
    public TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Idle re-scan interval; collector data changes request an earlier pass.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan MinimumPassSpacing { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan FailureBackoff { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Observations per committed chunk (the resume point advances with each commit).</summary>
    public int ObservationsPerCommit { get; init; } = 2000;

    public int MaxLineBytes { get; init; } = RolloutReadOptions.DefaultMaxLineBytes;

    public BackgroundMaintenanceCoordinator? MaintenanceCoordinator { get; init; }

    /// <summary>Between periodic full scans, check only recently written, unfinished or named rollouts.</summary>
    public bool ColdFileTiering { get; init; }
}

public sealed record CodexRateLimitScanPassResult(
    int Files,
    int FilesRead,
    int FilesCaughtUp,
    int FilesFailed,
    long DecodedBytesRead,
    int ObservationsSeen,
    int ObservationsInserted,
    int TransientFailures);

/// <summary>
/// Process-wide counters for observations written from app-server quota polls
/// (the poller and the dashboard are wired separately).
/// </summary>
public static class CodexRateLimitObservationTelemetry
{
    private static long _appServerInserted;
    private static long _appServerLinks;
    private static long _appServerFailures;
    private static string? _appServerLastError;

    public static void RecordAppServerInserted(int observations, int links)
    {
        Interlocked.Add(ref _appServerInserted, observations);
        Interlocked.Add(ref _appServerLinks, links);
    }

    public static void RecordAppServerFailure(Exception exception)
    {
        Interlocked.Increment(ref _appServerFailures);
        Volatile.Write(ref _appServerLastError, exception.GetType().Name);
    }

    public static (long Inserted, long Links, long Failures, string? LastError) Snapshot() =>
        (Interlocked.Read(ref _appServerInserted),
            Interlocked.Read(ref _appServerLinks),
            Interlocked.Read(ref _appServerFailures),
            Volatile.Read(ref _appServerLastError));
}

/// <summary>
/// Reads every complete rollout line under the configured roots once — plain
/// <c>.jsonl</c> and ZstdSharp-decoded <c>.jsonl.zst</c> — resumably and in the
/// background, then follows appends. Each <c>token_count.rate_limits</c> reading
/// becomes a row of <c>codex_rate_limit_observations</c> and each file's hashed
/// creator account an append-only thread link; both via INSERT OR IGNORE.
/// It never touches the token or quota ledgers.
/// </summary>
public sealed class CodexRateLimitObservationCollector
{
    private const string ScanScope = "rate-limit-observations";
    private static readonly TimeSpan FullPassInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HotFileWindow = TimeSpan.FromMinutes(10);
    private readonly TelemetryRepository _repository;
    private readonly CodexRateLimitObservationCollectorOptions _options;
    private readonly TimeProvider _time;
    private readonly SourcePathStatusRegistry _statuses = new();
    private readonly SafeSourceTreeScanner _scanner;
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _statusGate = new();
    // Plain files whose only unread bytes are an incomplete final line: skipped
    // until their length or write time changes again.
    private readonly Dictionary<string, (long Length, DateTimeOffset LastWrite)> _incompleteTails =
        new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, CodexRateLimitScanCheckpoint>? _checkpoints;
    private CodexRateLimitObservationCollectorStatus _status;
    private long _firstPassStartedTimestamp;
    private readonly (string Prefix, string RootKind)[] _namedPathRoots;
    private readonly SourceFileTiering _tiering = new(FullPassInterval, HotFileWindow);
    private readonly VerifiedPrefixCache _verifiedPrefixes = new(TimeSpan.FromMinutes(60));
    private int _lastFullPassFileCount;
    private int _lastRoundTransient;

    public CodexRateLimitObservationCollector(
        TelemetryRepository repository,
        CodexRateLimitObservationCollectorOptions options,
        TimeProvider? timeProvider = null)
    {
        if (options.Roots.Count == 0)
        {
            throw new ArgumentException("At least one rollout root is required.", nameof(options));
        }

        _repository = repository;
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
        _scanner = new SafeSourceTreeScanner(_statuses, options.Fixture?.SourceTreeAccess);
        _status = new CodexRateLimitObservationCollectorStatus
        {
            State = "not_started",
            Roots = options.Roots.ToArray()
        };
        _namedPathRoots = options.Roots.Select(static root =>
        {
            var fullRoot = Path.GetFullPath(root);
            var prefix = Path.EndsInDirectorySeparator(fullRoot)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return (prefix, Path.GetFileName(Path.TrimEndingDirectorySeparator(root)));
        }).ToArray();
        _repository.ActiveSourcePathAdvanced += OnActiveSourcePathAdvanced;
    }

    /// <summary>
    /// The live sessions root, plus ~\.codex\archived_sessions when the sessions
    /// root is the default one (a test or sandbox override stays isolated).
    /// </summary>
    private string CheckedSource(string path) => _options.Fixture?.RequireSourcePath(path) ?? path;

    public static IReadOnlyList<string> DefaultRoots(string sessionsRoot)
    {
        var roots = new List<string> { Path.GetFullPath(sessionsRoot) };
        try
        {
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionsRoot)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(CodexPathResolver.GetSessionsRoot())),
                    StringComparison.OrdinalIgnoreCase))
            {
                roots.Add(Path.GetFullPath(CodexPathResolver.GetArchiveRoot()));
            }
        }
        catch (InvalidOperationException)
        {
            // No resolvable user profile: keep the explicit root only.
        }

        return roots;
    }

    public CodexRateLimitObservationCollectorStatus GetStatus()
    {
        CodexRateLimitObservationCollectorStatus status;
        lock (_statusGate)
        {
            status = _status;
        }

        var appServer = CodexRateLimitObservationTelemetry.Snapshot();
        return status with
        {
            AppServerObservationsInserted = appServer.Inserted,
            AppServerAccountLinksInserted = appServer.Links,
            AppServerWriteFailures = appServer.Failures,
            AppServerLastError = appServer.LastError
        };
    }

    private const int MaxPriorityFiles = 8;
    private readonly Dictionary<string, DateTimeOffset> _currentPages = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A rollout can leave sessions between a committed reading and its
    // independent observation. Hint only the matching configured archive,
    // never copy a checkpoint or bypass the maintenance lease.
    internal void RequestArchivedPage(string originalPath)
    {
        if (!_options.ColdFileTiering || !Path.IsPathFullyQualified(originalPath)) return;
        var name = Path.GetFileName(originalPath);
        if (!name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return;

        foreach (var (prefix, kind) in _namedPathRoots)
        {
            if (!kind.Equals("archived_sessions", StringComparison.OrdinalIgnoreCase)) continue;
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(prefix));
            if (parent is null) continue;
            var sessions = Path.Combine(parent, "sessions") + Path.DirectorySeparatorChar;
            if (!originalPath.StartsWith(sessions, StringComparison.OrdinalIgnoreCase) ||
                !_namedPathRoots.Any(r => r.Prefix.Equals(sessions, StringComparison.OrdinalIgnoreCase))) continue;

            var archived = Path.Combine(prefix, name);
            // Leave large archives on their usual discovery schedule. A
            // bounded archive can retry on a normal pass if the gate is busy.
            QueueReceipt(archived, DateTimeOffset.MinValue);
            RequestScan();
            return;
        }
    }

    internal void RequestCurrentPage(string path, DateTimeOffset lastWriteAt = default)
    {
        if (!_options.ColdFileTiering || string.IsNullOrWhiteSpace(path) ||
            !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return;
        try { path = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        if (RootKindFor(path).Length == 0) return;
        // A skipped backlog, rotation or overflow is still due on the normal pass.
        _tiering.Name(path);
        QueueReceipt(path, lastWriteAt);
        RequestScan();
    }

    private void QueueReceipt(string path, DateTimeOffset lastWriteAt)
    {
        lock (_currentPages)
        {
            if (!_currentPages.TryGetValue(path, out var prior) || prior < lastWriteAt)
                _currentPages[path] = lastWriteAt;
            _pageReady.TrySetResult();
        }
    }

    private static readonly TimeSpan ReceiptCoalesce = TimeSpan.FromMilliseconds(400);

    // Caller owns _passGate. This is the only way to drain live receipts,
    // including while this same worker is queued for a maintenance turn.
    private async Task ReadCurrentPagesAsync(CancellationToken token)
    {
        string[] paths;
        lock (_currentPages)
        {
            if (_currentPages.Count == 0) return;
            paths = _currentPages.OrderByDescending(item => item.Value).Take(MaxPriorityFiles)
                .Select(item => item.Key).ToArray();
            foreach (var path in paths) _currentPages.Remove(path);
            if (_currentPages.Count == 0)
                _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        using var duration = _repository.CollectorMetrics?.Measure("collector.quota.live_pages");
        await _repository.EnsureCodexRateLimitObservationSchemaAsync(token);
        _checkpoints ??= await _repository.GetCodexRateLimitScanCheckpointsAsync(token);
        var files = paths.Select(path => (new FileInfo(path), RootKindFor(path))).ToArray();
        var transient = await ProcessFilesAsync(files, new PassCounters(), fullPassStates: null,
            publishCoverage: false, token, currentPagesOnly: true);
        if (transient > 0) _tiering.RequireFull();
    }

    private async ValueTask<BackgroundMaintenanceLease?> EnterFileAsync(
        bool currentPagesOnly, string? pendingAppend, CancellationToken token)
    {
        // Only bounded live appends can bypass routine maintenance.
        // Discovery, replay, large reads and archives always wait their turn.
        if (currentPagesOnly || _options.MaintenanceCoordinator is not { } gate) return null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        var acquire = gate.AcquireAsync("rate_limit_observations.scan", wait.Token);
        if (!_options.ColdFileTiering || acquire.IsCompleted) return await acquire;
        var queued = acquire.AsTask();
        try
        {
            // An already committed quota sample may not generate a second
            // notification. Offer a known small tail once; it shares the same
            // byte cap, continuity proof and coalescing as explicit receipts.
            // Retain our place in the queue. Do not start a parallel scanner or
            // poll for activity while a long historical sweep owns the gate.
            while (!queued.IsCompleted)
            {
                if (pendingAppend is null)
                {
                    Task signal;
                    lock (_currentPages) signal = _pageReady.Task;
                    if (await Task.WhenAny(queued, signal) == queued) break;
                }
                if (await Task.WhenAny(queued, Task.Delay(ReceiptCoalesce, _time, token)) == queued) break;
                token.ThrowIfCancellationRequested();
                if (pendingAppend is not null)
                {
                    QueueReceipt(pendingAppend, default);
                    pendingAppend = null;
                }
                using var timing = _repository.CollectorMetrics?.Measure("collector.quota.while_queued");
                await ReadCurrentPagesAsync(token);
            }
        }
        catch
        {
            // A failed interactive read must not wait for the entire sweep to
            // finish. Cancel our place and release any grant that raced it.
            await wait.CancelAsync();
            try { using var abandoned = await queued; }
            catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
            throw;
        }
        return await queued;
    }

    // Spend only the existing idle delay on the pages that just published
    // quota readings. Never replace a full pass or claim coverage of other files.
    private async Task PauseForReceiptsAsync(TimeSpan delay, CancellationToken token)
    {
        if (!_options.ColdFileTiering || delay <= TimeSpan.Zero)
        {
            await Task.Delay(delay, _time, token);
            return;
        }
        var started = _time.GetTimestamp();
        var coalesce = ReceiptCoalesce;
        while (true)
        {
            var remaining = delay - _time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return;
            Task signal;
            lock (_currentPages) signal = _pageReady.Task;
            try { await signal.WaitAsync(remaining, _time, token); }
            catch (TimeoutException) { return; }
            remaining = delay - _time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return;
            await Task.Delay(remaining < coalesce ? remaining : coalesce, _time, token);
            if (remaining <= coalesce) return;
            var failed = false;
            await _passGate.WaitAsync(token);
            try
            {
                await ReadCurrentPagesAsync(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _tiering.RequireFull();
                UpdateStatus(s => s with { LastError = "Current page: " + ex.GetType().Name });
                failed = true;
            }
            finally { _passGate.Release(); }
            if (failed)
            {
                remaining = delay - _time.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, _time, token);
                return;
            }
        }
    }

    /// <summary>Asks for an earlier incremental pass (coalesced).</summary>
    public void RequestScan()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        UpdateStatus(status => status with
        {
            State = "waiting_startup_delay",
            StartedAt = _time.GetUtcNow()
        });
        try
        {
            await PauseForReceiptsAsync(_options.StartupDelay, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var delay = _options.PollInterval;
                try
                {
                    await RunScheduledPassAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    delay = _options.FailureBackoff;
                    UpdateStatus(status => status with
                    {
                        State = "failed_retrying",
                        Detail = "The last scan pass failed; it is retried and resumes from the committed boundary.",
                        LastError = exception.GetType().Name + ": " + exception.Message
                    });
                }

                await WaitForNextPassAsync(delay, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            UpdateStatus(status => status with { State = "stopped" });
        }
    }

    private async Task WaitForNextPassAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var spacing = _options.MinimumPassSpacing < delay ? _options.MinimumPassSpacing : delay;
        await PauseForReceiptsAsync(spacing, cancellationToken);
        var remaining = delay - spacing;
        if (remaining > TimeSpan.Zero)
        {
            await _wake.WaitAsync(remaining, cancellationToken);
        }
    }

    /// <summary>One complete pass over all roots; exclusive. Safe to call repeatedly.</summary>
    public async Task<CodexRateLimitScanPassResult> RunPassAsync(CancellationToken cancellationToken = default)
    {
        await _passGate.WaitAsync(cancellationToken);
        try
        {
            if (!_options.ColdFileTiering)
            {
                return await RunExclusivePassAsync(fullRoundStartedMilliseconds: null, cancellationToken);
            }

            try
            {
                // A one-shot pass is always a full round; the names it takes are covered by it.
                var startedMilliseconds = MonotonicMilliseconds();
                _tiering.Begin(startedMilliseconds);
                return await RunExclusivePassAsync(startedMilliseconds, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _tiering.Fail();
                throw;
            }
        }
        finally
        {
            _passGate.Release();
        }
    }

    /// <summary>
    /// One pass chosen by the RunAsync loop's rule; returns the pass result and
    /// whether it was a full pass.
    /// </summary>
    internal async Task<(CodexRateLimitScanPassResult Result, bool FullPass)> RunScheduledPassAsync(
        CancellationToken cancellationToken = default)
    {
        await _passGate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                if (!_options.ColdFileTiering)
                {
                    return (await RunExclusivePassAsync(fullRoundStartedMilliseconds: null, cancellationToken), true);
                }

                if (_lastRoundTransient > 0) _tiering.RequireFull();
                var startedMilliseconds = MonotonicMilliseconds();
                var round = _tiering.Begin(startedMilliseconds);
                if (round.Full)
                {
                    var fullResult = await RunExclusivePassAsync(startedMilliseconds, cancellationToken);
                    _lastRoundTransient = fullResult.TransientFailures;
                    return (fullResult, true);
                }

                var hotResult = await RunHotPassExclusiveAsync(round.Named, cancellationToken);
                _lastRoundTransient = hotResult.TransientFailures;
                return (hotResult, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _tiering.Fail();
                throw;
            }
        }
        finally
        {
            _passGate.Release();
        }
    }

    private long MonotonicMilliseconds()
    {
        var timestamp = _time.GetTimestamp();
        var frequency = _time.TimestampFrequency;
        return timestamp / frequency * 1000 + timestamp % frequency * 1000 / frequency;
    }

    private void OnActiveSourcePathAdvanced(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        var name = Path.GetFileName(fullPath);
        if (!name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_options.ColdFileTiering && _namedPathRoots.Any(pair =>
                fullPath.StartsWith(pair.Prefix, StringComparison.OrdinalIgnoreCase)))
        {
            _tiering.Name(fullPath);
        }
    }

    private string RootKindFor(string fullPath)
    {
        foreach (var (prefix, rootKind) in _namedPathRoots)
        {
            if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return rootKind;
            }
        }

        return string.Empty;
    }

    // Chronological by rollout file name (same order for .jsonl and its .zst).
    private static (FileInfo File, string RootKind)[] OrderFiles(
        IEnumerable<(FileInfo File, string RootKind)> files) =>
        files
            .DistinctBy(static item => item.File.FullName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static item => RolloutLineReader.GetLogicalJsonlPath(item.File.Name), StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.File.FullName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private async Task<CodexRateLimitScanPassResult> RunExclusivePassAsync(
        long? fullRoundStartedMilliseconds,
        CancellationToken cancellationToken)
    {
        if (_firstPassStartedTimestamp == 0)
        {
            _firstPassStartedTimestamp = Stopwatch.GetTimestamp();
        }

        UpdateStatus(status => status with
        {
            State = status.InitialBackfillCompletedAt is null ? "initial_backfill" : "following",
            LastPassStartedAt = _time.GetUtcNow()
        });
        await _repository.EnsureCodexRateLimitObservationSchemaAsync(cancellationToken);
        _checkpoints ??= await _repository.GetCodexRateLimitScanCheckpointsAsync(cancellationToken);

        var files = new List<(FileInfo File, string RootKind)>();
        var transient = 0;
        foreach (var root in _options.Roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            var rootKind = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            var scan = _scanner.Scan(root, "*.jsonl*", ScanScope, cancellationToken);
            transient += scan.Failures;
            files.AddRange(scan.Files
                .Where(static file => file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                                      || file.Name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
                .Select(file => (file, rootKind)));
        }

        var ordered = OrderFiles(files);
        UpdateStatus(status => status with
        {
            JsonlFiles = ordered.Count(static item => !RolloutLineReader.IsCompressedRollout(item.File.Name)),
            ZstFiles = ordered.Count(static item => RolloutLineReader.IsCompressedRollout(item.File.Name))
        });

        var counters = new PassCounters();
        var states = new List<FullPassFileState>(ordered.Length);
        transient += await ProcessFilesAsync(ordered, counters, states, publishCoverage: true, cancellationToken);

        var completedAt = _time.GetUtcNow();
        // Undecodable archives are final for this pass (counted and reported),
        // so they do not keep the initial backfill open forever.
        var allCaughtUp = counters.CaughtUp + counters.FailedFiles == ordered.Length && transient == 0;
        PublishCoverage(ordered);
        UpdateStatus(status => status with
        {
            Passes = status.Passes + 1,
            LastPassCompletedAt = completedAt,
            InitialBackfillCompletedAt = status.InitialBackfillCompletedAt ?? (allCaughtUp ? completedAt : null),
            InitialBackfillSeconds = status.InitialBackfillSeconds
                                     ?? (allCaughtUp ? Math.Round(Stopwatch.GetElapsedTime(_firstPassStartedTimestamp).TotalSeconds, 1) : null),
            State = status.InitialBackfillCompletedAt is not null || allCaughtUp ? "following" : "initial_backfill",
            Detail = counters.FailedFiles > 0
                ? $"{counters.FailedFiles} rollout(s) could not be decoded; they are listed as failed and retried when they change."
                : null
        });
        if (_options.ColdFileTiering)
        {
            _tiering.CompleteFull(
                fullRoundStartedMilliseconds ?? MonotonicMilliseconds(),
                completedAt.UtcDateTime,
                states.Select(static state => new SourceFileSeen(
                    state.FullPath,
                    state.LastWrite?.UtcDateTime ?? default,
                    !state.UnchangedTerminal,
                    state.RootKind)),
                completedMilliseconds: MonotonicMilliseconds());
        }
        _lastFullPassFileCount = ordered.Length;
        return new CodexRateLimitScanPassResult(
            ordered.Length,
            counters.FilesRead,
            counters.CaughtUp,
            counters.FailedFiles,
            counters.Bytes,
            counters.Seen,
            counters.Inserted,
            transient);
    }

    private async Task<CodexRateLimitScanPassResult> RunHotPassExclusiveAsync(
        IReadOnlyList<string> namedPaths,
        CancellationToken cancellationToken)
    {
        UpdateStatus(status => status with
        {
            State = status.InitialBackfillCompletedAt is null ? "initial_backfill" : "following",
            LastPassStartedAt = _time.GetUtcNow()
        });
        await _repository.EnsureCodexRateLimitObservationSchemaAsync(cancellationToken);
        _checkpoints ??= await _repository.GetCodexRateLimitScanCheckpointsAsync(cancellationToken);

        var candidates = new Dictionary<string, (FileInfo File, string RootKind)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, rootKind) in _tiering.HotFiles)
        {
            candidates[path] = (new FileInfo(path), rootKind ?? RootKindFor(path));
        }

        foreach (var path in namedPaths)
        {
            candidates[path] = (new FileInfo(path), RootKindFor(path));
        }

        var ordered = OrderFiles(candidates.Values);
        var counters = new PassCounters();
        var transient = await ProcessFilesAsync(ordered, counters, fullPassStates: null, publishCoverage: false, cancellationToken);

        var completedAt = _time.GetUtcNow();
        // Only a full pass knows every file, so backfill completion and the failed-file detail
        // stay untouched here.
        UpdateStatus(status => status with
        {
            Passes = status.Passes + 1,
            LastPassCompletedAt = completedAt,
            State = status.InitialBackfillCompletedAt is not null ? "following" : "initial_backfill"
        });
        return new CodexRateLimitScanPassResult(
            _lastFullPassFileCount,
            counters.FilesRead,
            counters.CaughtUp,
            counters.FailedFiles,
            counters.Bytes,
            counters.Seen,
            counters.Inserted,
            transient);
    }

    private sealed class PassCounters
    {
        public int FilesRead;
        public int CaughtUp;
        public int FailedFiles;
        public long Bytes;
        public int Seen;
        public int Inserted;
    }

    private readonly record struct FullPassFileState(
        string FullPath, string RootKind, DateTimeOffset? LastWrite, bool UnchangedTerminal);

    private async Task<int> ProcessFilesAsync(
        IReadOnlyList<(FileInfo File, string RootKind)> ordered,
        PassCounters counters,
        List<FullPassFileState>? fullPassStates,
        bool publishCoverage,
        CancellationToken cancellationToken,
        bool currentPagesOnly = false)
    {
        var transient = 0;
        long remainingBytes = _options.ReceiptBatchBytes;
        long? lastInterleave = null;
        foreach (var (file, rootKind) in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!currentPagesOnly && _options.ColdFileTiering && Volatile.Read(ref _pageReady).Task.IsCompleted &&
                (lastInterleave is null || _time.GetElapsedTime(lastInterleave.Value) >= ReceiptCoalesce))
            {
                // One bounded live batch, then always advance the ordinary pass.
                // Files covered here hit the regular unchanged checkpoint below.
                await ReadCurrentPagesAsync(cancellationToken);
                lastInterleave = _time.GetTimestamp();
            }
            DateTimeOffset? observedLastWrite = null;
            var unchangedTerminal = false;
            try
            {
                file.RefreshLive();
                if (!file.Exists)
                {
                    continue; // moved or compressed since the scan; the next pass sees its new path
                }

                var length = file.Length;
                var lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
                observedLastWrite = lastWrite;
                var compressed = RolloutLineReader.IsCompressedRollout(file.Name);
                _checkpoints!.TryGetValue(file.FullName, out var checkpoint);
                // One byte allowance for the whole burst, including newly discovered files.
                // Rotations, same-length edits and backlogs stay on the regular lane.
                if (currentPagesOnly)
                {
                    var added = length - (checkpoint?.DecodedOffset ?? 0);
                    if (compressed || added <= 0 || added > remainingBytes) continue;
                }
                var unchanged = checkpoint is not null
                                && checkpoint.FileLength == length
                                && checkpoint.LastWriteUtc == lastWrite;
                if (unchanged && checkpoint!.State == "failed")
                {
                    counters.FailedFiles++;
                    unchangedTerminal = true;
                    continue; // a bad archive is retried only when the file changes
                }

                if (unchanged && checkpoint!.State == "complete")
                {
                    counters.CaughtUp++;
                    unchangedTerminal = true;
                    continue;
                }

                if (!compressed
                    && checkpoint is not null
                    && _incompleteTails.TryGetValue(file.FullName, out var tail)
                    && tail.Length == length
                    && tail.LastWrite == lastWrite)
                {
                    counters.CaughtUp++;
                    continue;
                }

                var pendingAppend = !currentPagesOnly && !compressed &&
                    checkpoint is { State: "complete", DecodedOffset: > 0 } &&
                    length > checkpoint.FileLength && length - checkpoint.DecodedOffset <= _options.ReceiptBatchBytes &&
                    lastWrite >= _time.GetUtcNow() - HotFileWindow &&
                    !string.Equals(rootKind, "archived_sessions", StringComparison.OrdinalIgnoreCase);
                // An archive must not take a live append's exemption from
                // maintenance. Never wait here: this may itself be a nested
                // drain while an ordinary scan is queued for the same gate.
                var earlyArchive = currentPagesOnly &&
                    string.Equals(rootKind, "archived_sessions", StringComparison.OrdinalIgnoreCase);
                await using var lease = earlyArchive
                    ? _options.MaintenanceCoordinator?.TryAcquire("rate_limit_observations.scan")
                    : await EnterFileAsync(currentPagesOnly, pendingAppend ? file.FullName : null, cancellationToken);
                if (earlyArchive && _options.MaintenanceCoordinator is not null && lease is null)
                {
                    _tiering.Name(file.FullName);
                    RequestScan();
                    continue;
                }
                // Only debit a file we will actually read. Include pending
                // bytes after the last complete line in this batch's budget.
                if (currentPagesOnly)
                    remainingBytes -= length - (checkpoint?.DecodedOffset ?? 0);
                if (!currentPagesOnly && _checkpoints.TryGetValue(file.FullName, out var advanced)
                    && !ReferenceEquals(checkpoint, advanced))
                {
                    // The awaited source itself may have advanced. Never reopen
                    // it at the older offset captured before entering the queue.
                    checkpoint = advanced;
                    file.Refresh();
                    if (!file.Exists) continue;
                    length = file.Length;
                    lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
                    observedLastWrite = lastWrite;
                    if (advanced.FileLength == length && advanced.LastWriteUtc == lastWrite &&
                        advanced.State == "complete")
                    {
                        counters.CaughtUp++;
                        unchangedTerminal = true;
                        continue;
                    }
                }
                var outcome = await ReadFileAsync(file.FullName, rootKind, compressed, length, lastWrite,
                    checkpoint, cancellationToken, currentPagesOnly);
                counters.FilesRead++;
                counters.Bytes += outcome.DecodedBytes;
                counters.Seen += outcome.Seen;
                counters.Inserted += outcome.Inserted;
                if (outcome.Failed)
                {
                    counters.FailedFiles++;
                }
                else
                {
                    counters.CaughtUp++;
                }

                if (!compressed && outcome.IncompleteTail)
                {
                    _incompleteTails[file.FullName] = (length, lastWrite);
                }
                else
                {
                    _incompleteTails.Remove(file.FullName);
                }

                _statuses.RecordSuccess(ScanScope, file.FullName, "read_content");
                await Task.Yield(); // stay a background citizen between files
            }
            catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                transient++;
                _statuses.RecordFailure(ScanScope, file.FullName, "read_content", exception);
                UpdateStatus(status => status with
                {
                    TransientSourceFailures = status.TransientSourceFailures + 1,
                    LastError = exception.GetType().Name + ": " + exception.Message
                });
            }
            finally
            {
                fullPassStates?.Add(new FullPassFileState(
                    file.FullName, rootKind, observedLastWrite, unchangedTerminal));
            }

            if (publishCoverage && counters.FilesRead > 0 && counters.FilesRead % 32 == 0)
            {
                PublishCoverage(ordered);
            }
        }

        return transient;
    }

    private readonly record struct FileOutcome(long DecodedBytes, int Seen, int Inserted, bool Failed, bool IncompleteTail);

    private async Task<FileOutcome> ReadFileAsync(
        string path,
        string rootKind,
        bool compressed,
        long length,
        DateTimeOffset lastWrite,
        CodexRateLimitScanCheckpoint? checkpoint,
        CancellationToken cancellationToken,
        bool currentPagesOnly)
    {
        var restarts = checkpoint?.Restarts ?? 0;
        var resume = checkpoint is not null && checkpoint.State != "failed";
        using var verified = resume && !compressed && checkpoint!.DecodedOffset > 0
            && checkpoint.DecodedOffset < length
            ? new SourceContinuityFingerprint.VerifiedAppend() : null;
        if (resume && compressed)
        {
            // An archive is immutable once written; a changed archive is re-read in full.
            resume = checkpoint!.FileLength == length && checkpoint.LastWriteUtc == lastWrite;
        }
        else if (resume && checkpoint!.DecodedOffset > 0)
        {
            if (checkpoint.DecodedOffset > length)
            {
                _verifiedPrefixes.Forget(path);
                resume = false;
            }
            else if (checkpoint.DecodedOffset < length
                     && SourceContinuityFingerprint.IsVersion2(checkpoint.ContinuityFingerprint))
            {
                resume = (await SourceContinuityFingerprint.VerifyIncrementalAppendAsync(
                    CheckedSource(path),
                    checkpoint.DecodedOffset,
                    checkpoint.ContinuityFingerprint!,
                    _verifiedPrefixes,
                    path,
                    verified!,
                    cancellationToken)).IsMatch;
            }
            else
            {
                _verifiedPrefixes.Forget(path);
                resume = (await SourceContinuityFingerprint.VerifyBeforeReadAsync(
                    CheckedSource(path),
                    checkpoint.DecodedOffset,
                    checkpoint.ContinuityFingerprint,
                    verifyAllBlocks: checkpoint.DecodedOffset == length,
                    verified,
                    cancellationToken)).IsMatch;
            }
        }

        if (currentPagesOnly && !resume && checkpoint is { DecodedOffset: > 0 })
        {
            _tiering.RequireFull();
            return new FileOutcome(0, 0, 0, Failed: false, IncompleteTail: false);
        }
        if (checkpoint is not null && !resume && checkpoint.DecodedOffset > 0)
        {
            // Changed behind the committed boundary: re-read. Source keys are
            // content-derived, so readings already stored are ignored.
            _verifiedPrefixes.Forget(path);
            restarts++;
            UpdateStatus(status => status with { ContinuityRestarts = status.ContinuityRestarts + 1 });
        }

        var current = resume
            ? checkpoint! with { FileLength = length, LastWriteUtc = lastWrite, RootKind = rootKind }
            : new CodexRateLimitScanCheckpoint
            {
                FileId = checkpoint?.FileId ?? 0,
                SourcePath = path,
                RootKind = rootKind,
                Format = compressed ? "zst" : "jsonl",
                FileLength = length,
                LastWriteUtc = lastWrite,
                InsertedObservations = checkpoint?.InsertedObservations ?? 0,
                Restarts = restarts,
                State = "partial",
                UpdatedAt = _time.GetUtcNow()
            };
        if (current.FileId == 0)
        {
            current = await _repository.SaveCodexRateLimitScanFileAsync(current, cancellationToken);
            _checkpoints![path] = current;
        }

        var context = ContextFrom(current);
        var observations = new List<CodexRateLimitObservation>();
        var links = new List<CodexRateLimitAccountLink>();
        long tokenEvents = 0, nullRateLimits = 0, parseErrors = 0;
        var seen = 0;
        var inserted = 0;
        var startOffset = current.DecodedOffset;
        var oversized = 0;
        try
        {
            await using var reader = RolloutLineReader.Open(CheckedSource(path), new RolloutReadOptions
            {
                StartOffset = current.DecodedOffset,
                EndOffset = currentPagesOnly ? length : long.MaxValue,
                StartLineNumber = current.LinesConsumed,
                MaxLineBytes = _options.MaxLineBytes,
                Prefilter = static line => line.IndexOf("\"token_count\""u8) >= 0 || line.IndexOf("\"session_meta\""u8) >= 0,
                OnOversizedLine = _ => oversized++
            });
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (context is null || current.ThreadId is null)
                {
                    if (CodexRateLimitObservationExtractor.TryReadSessionMeta(line.Text) is { } meta)
                    {
                        current = WithIdentity(current, path, meta);
                        context = ContextFrom(current);
                        if (meta.CreatorAccountScopeHash is { } creatorHash)
                        {
                            links.Add(CodexRateLimitObservationExtractor.CreateAccountLink(
                                CodexRateLimitAccountEvidence.ScopeThreadPage,
                                current.ThreadId + "|" + current.PageId,
                                effectiveFromOrdinal: null,
                                creatorHash,
                                CodexRateLimitAccountEvidence.RolloutCreatorAccountHash,
                                evidenceRef: $"file:{current.FileId}@line:{line.LineNumber}",
                                evidenceObservedAt: meta.Timestamp,
                                recordedAt: _time.GetUtcNow()));
                        }

                        continue;
                    }

                    if (CodexRateLimitObservationExtractor.MightContainTokenCount(line.Text))
                    {
                        // A token line before any session_meta: fall back to the file name identity.
                        current = WithIdentity(current, path, null);
                        context = ContextFrom(current);
                    }
                }

                if (context is null || !CodexRateLimitObservationExtractor.MightContainTokenCount(line.Text))
                {
                    continue;
                }

                var result = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(
                    context, line.Text, line.LineNumber, line.ByteOffset, _time.GetUtcNow());
                switch (result.Kind)
                {
                    case CodexRateLimitLineKind.Observation:
                        tokenEvents++;
                        observations.Add(result.Observation!);
                        break;
                    case CodexRateLimitLineKind.RateLimitsNull:
                        tokenEvents++;
                        nullRateLimits++;
                        break;
                    case CodexRateLimitLineKind.RateLimitsAbsent:
                        tokenEvents++;
                        break;
                    case CodexRateLimitLineKind.InvalidTimestamp:
                    case CodexRateLimitLineKind.RateLimitsNotObject:
                        tokenEvents++;
                        parseErrors++;
                        break;
                    case CodexRateLimitLineKind.Malformed:
                        parseErrors++;
                        break;
                }

                if (observations.Count >= _options.ObservationsPerCommit)
                {
                    (current, var chunk) = await PublishAsync(
                        path, compressed, reader, current, verified, observations, links,
                        tokenEvents, nullRateLimits, parseErrors, oversized, "partial", cancellationToken);
                    seen += observations.Count;
                    inserted += chunk;
                    observations.Clear();
                    links.Clear();
                    tokenEvents = nullRateLimits = parseErrors = 0;
                    oversized = 0;
                }
            }

            var incompleteTail = !compressed && reader.IncompleteTailBytes > 0;
            var state = incompleteTail ? "partial" : "complete";
            var decoded = reader.Offset - startOffset;
            (current, var last) = await PublishAsync(
                path, compressed, reader, current, verified, observations, links,
                tokenEvents, nullRateLimits, parseErrors, oversized, state, cancellationToken);
            seen += observations.Count;
            inserted += last;
            return new FileOutcome(decoded, seen, inserted, Failed: false, IncompleteTail: incompleteTail);
        }
        catch (Exception exception) when (compressed && IsDecodeFailure(exception))
        {
            // Only this archive fails; it is counted and retried when it changes.
            var failed = current with
            {
                State = "failed",
                LastError = exception.GetType().Name,
                UpdatedAt = _time.GetUtcNow()
            };
            // Readings decoded before the bad frame are real and kept (earlier
            // chunks are already committed); the failure is visible through
            // state/last_error and the failed-file count.
            var published = await _repository.PublishCodexRateLimitScanChunkAsync(
                observations, links, failed, cancellationToken);
            inserted += published.InsertedObservations;
            seen += observations.Count;
            _checkpoints![path] = published.Checkpoint;
            UpdateStatus(status => status with { LastError = $"{Path.GetFileName(path)}: {exception.GetType().Name}" });
            return new FileOutcome(0, seen, inserted, Failed: true, IncompleteTail: false);
        }
    }

    private async Task<(CodexRateLimitScanCheckpoint Checkpoint, int Inserted)> PublishAsync(
        string path,
        bool compressed,
        RolloutLineReader reader,
        CodexRateLimitScanCheckpoint current,
        SourceContinuityFingerprint.VerifiedAppend? verified,
        List<CodexRateLimitObservation> observations,
        List<CodexRateLimitAccountLink> links,
        long tokenEvents,
        long nullRateLimits,
        long parseErrors,
        int oversized,
        string state,
        CancellationToken cancellationToken)
    {
        var fingerprint = current.ContinuityFingerprint;
        if (!compressed && reader.Offset != current.DecodedOffset)
        {
            fingerprint = (await SourceContinuityFingerprint.UpdateAfterReadAsync(
                CheckedSource(path),
                current.DecodedOffset,
                current.ContinuityFingerprint,
                reader.Offset,
                verified,
                verified?.Generation is not null ? reader.TryReadGeneration() : null,
                cancellationToken)).Fingerprint;
            if (reader.Offset > 0 && SourceContinuityFingerprint.IsVersion2(fingerprint))
            {
                await SourceContinuityFingerprint.RecordVerifiedPrefixAsync(
                    CheckedSource(path),
                    reader.Offset,
                    fingerprint!,
                    _verifiedPrefixes,
                    path,
                    verified?.FullProofAt,
                    cancellationToken);
            }
        }

        var next = current with
        {
            DecodedOffset = reader.Offset,
            LinesConsumed = reader.LinesRead,
            ContinuityFingerprint = compressed ? null : fingerprint,
            TokenCountEvents = current.TokenCountEvents + tokenEvents,
            RateLimitObservations = current.RateLimitObservations + observations.Count,
            NullRateLimits = current.NullRateLimits + nullRateLimits,
            ParseErrors = current.ParseErrors + parseErrors,
            OversizedLines = current.OversizedLines + oversized,
            State = state,
            LastError = null,
            UpdatedAt = _time.GetUtcNow()
        };
        var published = await _repository.PublishCodexRateLimitScanChunkAsync(observations, links, next, cancellationToken);
        _checkpoints![path] = published.Checkpoint;
        var decodedDelta = reader.Offset - current.DecodedOffset;
        UpdateStatus(status => status with
        {
            DecodedBytesRead = status.DecodedBytesRead + decodedDelta,
            LinesScanned = status.LinesScanned + (reader.LinesRead - current.LinesConsumed),
            TokenCountEvents = status.TokenCountEvents + tokenEvents,
            RateLimitObservationsSeen = status.RateLimitObservationsSeen + observations.Count,
            NullRateLimits = status.NullRateLimits + nullRateLimits,
            ObservationsInserted = status.ObservationsInserted + published.InsertedObservations,
            DuplicateObservationsIgnored = status.DuplicateObservationsIgnored + (observations.Count - published.InsertedObservations),
            AccountLinksInserted = status.AccountLinksInserted + published.InsertedLinks,
            ParseErrors = status.ParseErrors + parseErrors,
            OversizedLines = status.OversizedLines + oversized
        });
        return (published.Checkpoint, published.InsertedObservations);
    }

    private static CodexRateLimitScanCheckpoint WithIdentity(
        CodexRateLimitScanCheckpoint current,
        string path,
        CodexRolloutSessionMeta? meta)
    {
        var logical = RolloutLineReader.GetLogicalJsonlPath(path);
        string? warning = null;
        var thread = meta?.ThreadId;
        if (string.IsNullOrWhiteSpace(thread))
        {
            thread = CanonicalSessionIdentity.ExtractFromPath(logical);
            warning = "thread_id_from_file_name";
            if (thread is null)
            {
                thread = "file:" + Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(logical).ToLowerInvariant())))[..16];
                warning = "thread_id_unknown";
            }
        }

        return current with
        {
            ThreadId = thread,
            PageId = CanonicalSessionIdentity.GetPageId(logical),
            ForkedFromThreadId = meta?.ForkedFromThreadId,
            ForkedFromOrdinalExclusive = meta?.ForkedFromOrdinalExclusive,
            IdentityWarning = warning
        };
    }

    private static CodexRolloutContext? ContextFrom(CodexRateLimitScanCheckpoint checkpoint) =>
        checkpoint.ThreadId is null
            ? null
            : new CodexRolloutContext
            {
                LogicalJsonlPath = RolloutLineReader.GetLogicalJsonlPath(checkpoint.SourcePath),
                ThreadId = checkpoint.ThreadId,
                PageId = checkpoint.PageId,
                ForkedFromThreadId = checkpoint.ForkedFromThreadId,
                ForkedFromOrdinalExclusive = checkpoint.ForkedFromOrdinalExclusive,
                ScanFileId = checkpoint.FileId,
                IdentityWarning = checkpoint.IdentityWarning
            };

    private static bool IsDecodeFailure(Exception exception) =>
        exception is ZstdException or EndOfStreamException or InvalidDataException
        || (exception is IOException io && io.Message.Contains("resume offset", StringComparison.Ordinal));

    private void PublishCoverage(IReadOnlyList<(FileInfo File, string RootKind)> files)
    {
        long total = 0;
        var complete = 0;
        var failed = 0;
        foreach (var (file, _) in files)
        {
            try
            {
                total += file.Length;
            }
            catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                continue;
            }

            if (_checkpoints is not null && _checkpoints.TryGetValue(file.FullName, out var checkpoint))
            {
                if (checkpoint.State == "complete")
                {
                    complete++;
                }
                else if (checkpoint.State == "failed")
                {
                    failed++;
                }
            }
        }

        UpdateStatus(status => status with
        {
            FilesComplete = complete,
            FilesFailed = failed,
            FilesPending = files.Count - complete - failed,
            DiskBytesTotal = total,
            CoveragePercent = files.Count == 0 ? 100 : Math.Round(complete * 100d / files.Count, 2)
        });
    }

    private void UpdateStatus(Func<CodexRateLimitObservationCollectorStatus, CodexRateLimitObservationCollectorStatus> update)
    {
        lock (_statusGate)
        {
            _status = update(_status);
        }
    }
}
