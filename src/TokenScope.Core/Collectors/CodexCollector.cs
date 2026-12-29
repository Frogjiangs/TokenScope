using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Collectors;

public sealed class CodexCollector : IAsyncDisposable
{
    // Codex compaction records can legitimately exceed the shared reader's
    // conservative 4 MiB default. Keep the collector aligned with the bounded
    // history reader so a non-token compaction record does not invalidate every
    // later logical token ordinal in an otherwise append-only source.
    internal const int MaximumJsonlLineBytes = 16 * 1024 * 1024;

    private readonly record struct ChangedFileResult(
        bool Degraded,
        bool DurableActivityAdvanced,
        bool Changed = true,
        bool WaitForTurn = false)
    {
        internal static ChangedFileResult Deferred => new(false, false, false, true);
    }

    private enum TailResult { Unchanged, Advanced, Deferred }

    private sealed record VerifiedTail(
        CollectorCheckpoint Checkpoint,
        SourceContinuityMarker Marker,
        long Length,
        DateTime LastWriteUtc,
        PreparedLiveAppend? Prepared = null);

    private sealed class PreparedLiveAppend(
        FileStream stream,
        SourceContinuityFingerprint.Capture capture,
        string identity,
        SourceGeneration? generationBefore,
        TimeSpan? fullProofAt,
        long observedLength,
        DateTime observedLastWriteUtc) : IAsyncDisposable
    {
        private int _disposed;

        public FileStream Stream { get; } = stream;
        public SourceContinuityFingerprint.Capture Capture { get; } = capture;
        public string Identity { get; } = identity;
        public SourceGeneration? GenerationBefore { get; } = generationBefore;
        public TimeSpan? FullProofAt { get; } = fullProofAt;
        public long ObservedLength { get; } = observedLength;
        public DateTime ObservedLastWriteUtc { get; } = observedLastWriteUtc;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Capture.Dispose();
            await Stream.DisposeAsync();
        }
    }

    private sealed record PostReadContinuityProof(
        string Identity,
        SourceGeneration? GenerationBefore,
        byte[] TailWitness,
        byte[]? AppendedWitness,
        TimeSpan? FullProofAt);

    private enum CheckpointAnchorSeedResult
    {
        Failed,
        BoundaryProvenWithoutAnchor,
        AnchorSeeded
    }

    private const string ContinuityScope = "collector";
    private const string HistoryContinuityScope = "history";
    private const string OversizedNonTokenLineReason =
        SharedJsonlReader.OversizedNonTokenLineReason;
    private const string SchemaV4ReplayReason = "schema_v4_replay";
    private const string SchemaV4MetadataReplayReason = "schema_v4_metadata_replay";
    private const string DeferredColdReplayReason = "startup_cold_replay_deferred";
    private const int SchemaV4MetadataHeadBytes = 1024 * 1024;
    private const int MaximumReconciliationPassesPerRunner = 2;
    private const int PathGateStripeCount = 64;
    private const int ForegroundCandidateCapacity = 64;
    private const int MaximumForegroundProbePaths = 32;
    private readonly CodexCollectorOptions _options;
    private readonly TelemetryIngestor _ingestor;
    private readonly TelemetryRepository _repository;
    private readonly SourcePathStatusRegistry _sourcePathStatuses;
    private readonly SafeSourceTreeScanner _sourceTreeScanner;
    private readonly RuntimeOperationMetrics _runtimeMetrics;
    private readonly BackgroundMaintenanceCoordinator? _maintenanceCoordinator;
    private readonly Channel<string> _changes;
    private readonly ConcurrentDictionary<string, PathChangeTracker> _pathChanges =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim[] _pathGates = Enumerable
        .Range(0, PathGateStripeCount)
        .Select(static _ => new SemaphoreSlim(1, 1))
        .ToArray();
    private readonly ConcurrentDictionary<long, Task> _pathRetryTasks = new();
    private readonly ConcurrentDictionary<string, long> _firstObservedBoundaries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _indexedPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly VerifiedPrefixCache _verifiedPrefixes = new(TimeSpan.FromMinutes(60));
    private readonly object _foregroundCandidateGate = new();
    private readonly LinkedList<string> _foregroundCandidates = new();
    private readonly Dictionary<string, LinkedListNode<string>>
        _foregroundCandidateNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reconciliationGate = new(1, 1);
    private readonly SemaphoreSlim _sourceLifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _diagnosticGate = new(1, 1);
    private readonly TaskCompletionSource _warmIndexCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _watcherGate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private TaskCompletionSource _flushWake = NewPathSignal();
    private FileSystemWatcher? _watcher;
    private Task? _worker;
    private Task? _coldIndexer;
    private Task? _reconciliationRunner;
    private Task? _reconciliationRetryTask;
    private Task? _watcherRecoveryTask;
    private int _reconciliationRequested;
    private int _reconciliationRunning;
    private int _reconciliationRetryScheduled;
    private int _watcherRecoveryRunning;
    private long _lastReconciliationCompletedTimestamp;
    private long _lastLiveTailDiagnosticTimestamp;
    private bool _lastDiagnosticWasLiveTailHealthy;
    private long _nextPathRetryId;
    private string? _reconciliationCursor;
    private long _parsedEvents;
    private long _parseErrors;
    private long _skippedOversizedLines;
    private long _degradingCompatibilityAnomalies;
    private long _nonDegradingCompatibilityAnomalies;
    private int _indexedFiles;
    private int _totalFiles;
    private int _startState;
    private long _lastEligibleGhostSessions = -1;
    private int _foregroundProbeCursor;
    private volatile bool _captureMessageContent;
    private readonly CodexRateLimitObservationCollector? _rateLimitObservations;
    private Task? _rateLimitObservationTask;

    public CodexCollector(
        CodexCollectorOptions options,
        TelemetryIngestor ingestor,
        TelemetryRepository repository,
        SourcePathStatusRegistry? sourcePathStatuses = null,
        ISourceTreeAccess? sourceTreeAccess = null)
    {
        _options = options;
        _stopping = _stop.Token;
        _ingestor = ingestor;
        _repository = repository;
        _sourcePathStatuses = sourcePathStatuses ?? new SourcePathStatusRegistry();
        _sourceTreeScanner = new SafeSourceTreeScanner(
            _sourcePathStatuses,
            options.Fixture?.SourceTreeAccess ?? sourceTreeAccess);
        _runtimeMetrics = options.RuntimeMetrics ?? new RuntimeOperationMetrics();
        _maintenanceCoordinator = options.MaintenanceCoordinator;
        _captureMessageContent = options.CaptureMessageContent;
        _changes = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
        if (options.EnableRateLimitObservations)
        {
            // Independent reader of every token_count.rate_limits reading
            // (all limit ids, exact credit balance); it shares no state with the
            // token/quota ingestion path and writes only its own tables.
            _rateLimitObservations = new CodexRateLimitObservationCollector(
                repository,
                new CodexRateLimitObservationCollectorOptions
                {
                    Roots = options.RateLimitObservationRoots
                            ?? CodexRateLimitObservationCollector.DefaultRoots(options.SessionsRoot),
                    StartupDelay = options.RateLimitObservationStartupDelay,
                    Fixture = options.Fixture,
                    MaintenanceCoordinator = options.MaintenanceCoordinator,
                    ColdFileTiering = true
                });
            DataChanged += (_, _) => _rateLimitObservations.RequestScan();
        }
    }

    /// <summary>Codex rate-limit observation scanner (null when disabled by options).</summary>
    public CodexRateLimitObservationCollector? RateLimitObservations => _rateLimitObservations;

    private string CheckedSource(string path) => _options.Fixture?.RequireSourcePath(path) ?? path;

    public event EventHandler? DataChanged;

    /// <summary>
    /// Reports whether a durable Codex JSONL advance was accepted recently.
    /// External refresh notifications and history replay do not affect this
    /// signal, so maintenance scheduling cannot block itself.
    /// </summary>
    public bool HasRecentSourceActivity(TimeSpan window)
    {
        if (window < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        var lastObservedAt = _runtimeMetrics
            .GetCodexActivitySignal()
            .LastObservedAt;
        return lastObservedAt is not null
            && lastObservedAt.Value >= DateTimeOffset.UtcNow - window;
    }

    public void NotifyExternalDataChanged()
    {
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>True while a change the watcher reported is waiting for its pause or being committed.</summary>
    internal bool HasPendingChanges
    {
        get
        {
            foreach (var (_, tracker) in _pathChanges)
                lock (tracker.Sync)
                    if (tracker.HasPendingChange || tracker.IsProcessing) return true;
            return false;
        }
    }

    /// <summary>
    /// Advances only file changes that the watcher had already observed when
    /// this call began. The regular quiet/max debounce remains unchanged; this
    /// is an explicit foreground catch-up path and is a no-op when no path is
    /// pending or currently committing.
    /// </summary>
    public async Task<int> FlushPendingChangesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _stopping.ThrowIfCancellationRequested();
        var targets = new List<(string Path, PathChangeTracker Tracker, long Version)>();
        var pendingCount = 0;
        foreach (var entry in _pathChanges)
        {
            var tracker = entry.Value;
            long targetVersion;
            var requestImmediateProcessing = false;
            lock (tracker.Sync)
            {
                if (tracker.HasPendingChange)
                {
                    targetVersion = tracker.Version;
                    tracker.FlushRequested = true;
                    requestImmediateProcessing = true;
                    pendingCount++;
                }
                else if (tracker.IsProcessing)
                {
                    // This starts no extra work. It only prevents the fresh
                    // snapshot from racing a path the regular worker already claimed.
                    targetVersion = tracker.ProcessingVersion;
                }
                else
                {
                    continue;
                }
            }

            if (requestImmediateProcessing)
            {
                SchedulePath(entry.Key, tracker);
            }

            targets.Add((entry.Key, tracker, targetVersion));
        }

        if (targets.Count == 0) return 0;
        if (pendingCount != 0)
            Interlocked.Exchange(ref _flushWake, NewPathSignal()).TrySetResult();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
        foreach (var target in targets)
        {
            await WaitForPathCommitAsync(
                target.Path,
                target.Tracker,
                target.Version,
                waiting.Token);
        }

        return pendingCount;
    }

    /// <summary>
    /// Rechecks only the bounded set of recently active source paths before
    /// flushing. This catches an append whose watcher notification was missed
    /// without enumerating the session tree or loading every checkpoint.
    /// </summary>
    public async Task<int> FlushForegroundChangesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = SnapshotForegroundCandidates();
        if (candidates.Length > 0)
        {
            var checkpoints = await _repository.GetCollectorCheckpointsAsync(
                candidates,
                cancellationToken);
            foreach (var path in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileInfo(path);
                    file.Refresh();
                    if (!file.Exists)
                    {
                        continue;
                    }

                    checkpoints.TryGetValue(path, out var checkpoint);
                    var metadataChanged = checkpoint is null
                                          || checkpoint.ByteOffset < file.Length
                                          || checkpoint.FileLength != file.Length
                                          || checkpoint.LastWriteAt.UtcDateTime
                                             != file.LastWriteTimeUtc;
                    if (!metadataChanged)
                    {
                        continue;
                    }

                    if (checkpoint is null)
                    {
                        _firstObservedBoundaries.TryAdd(path, file.Length);
                    }

                    QueueChange(path);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    // A single unavailable candidate must not block the fresh
                    // snapshot or expand this bounded foreground path into a
                    // reconciliation pass. Regular retry/reconciliation owns it.
                }
            }
        }

        return await FlushPendingChangesAsync(cancellationToken);
    }

    public SourcePathStatusRegistry SourcePathStatuses => _sourcePathStatuses;

    /// <summary>
    /// Completes when the first warm-index attempt has left its read/write phase,
    /// including cancellation or a degraded failure. Background housekeeping may
    /// await this signal without coupling itself to the collector start result.
    /// </summary>
    public Task WarmIndexCompletion => _warmIndexCompletion.Task;

    public void SetCaptureMessageContent(bool enabled)
    {
        _captureMessageContent = enabled;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _startState, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "A CodexCollector instance can only be started once.");
        }

        try
        {
            if (_options.EnableFileSystemWatcher)
            {
                if (!TryStartWatcher())
                {
                    ScheduleWatcherRecovery(
                        "The Codex session watcher is unavailable; bounded scans will "
                        + "continue while watcher recovery retries in the background.");
                }
            }

            _worker = Task.Run(() => ProcessChangesAsync(_stop.Token), _stop.Token);
            if (_rateLimitObservations is not null)
            {
                _rateLimitObservationTask = Task.Run(
                    () => _rateLimitObservations.RunAsync(_stop.Token),
                    _stop.Token);
            }

            try
            {
                await IndexExistingSessionsAsync(cancellationToken);
            }
            catch (Exception exception) when (IsTransientCollectorException(exception))
            {
                _sourcePathStatuses.RecordFailure(
                    ContinuityScope,
                    _options.SessionsRoot,
                    "startup_index",
                    exception);
                await WriteDiagnosticSafelyAsync(
                    "degraded",
                    "Startup indexing was interrupted by a transient source or database "
                    + $"failure ({exception.GetType().Name}); bounded reconciliation "
                    + "will retry without terminating collection.");
                ScheduleReconciliationRetry();
            }
        }
        finally
        {
            // Retention must not compete with the first warm index, but a
            // canceled or failed start must not leave housekeeping blocked.
            _warmIndexCompletion.TrySetResult();
        }
    }

    public Task ColdIndexCompletion =>
        Volatile.Read(ref _coldIndexer) ?? Task.CompletedTask;

    public async Task StopAsync()
    {
        lock (_watcherGate)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
        _changes.Writer.TryComplete();
        _stop.Cancel();
        var backgroundTasks = new[]
            {
                _worker,
                _coldIndexer,
                _reconciliationRunner,
                _reconciliationRetryTask,
                _watcherRecoveryTask,
                _rateLimitObservationTask
            }
            .Where(static task => task is not null)
            .Cast<Task>()
            .ToArray();
        foreach (var task in backgroundTasks)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                await WriteDiagnosticSafelyAsync(
                    "degraded",
                    "A collector background task stopped during shutdown: "
                    + exception.Message);
            }
        }

        var pathRetryTasks = _pathRetryTasks.Values.ToArray();
        foreach (var task in pathRetryTasks)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                await WriteDiagnosticSafelyAsync(
                    "degraded",
                    "A source retry task stopped during shutdown: "
                    + exception.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        foreach (var gate in _pathGates)
        {
            gate.Dispose();
        }

        _reconciliationGate.Dispose();
        _sourceLifecycleGate.Dispose();
        _diagnosticGate.Dispose();
        _stop.Dispose();
    }

    private bool TryStartWatcher()
    {
        if (!_options.EnableFileSystemWatcher || _stop.IsCancellationRequested)
        {
            return false;
        }

        lock (_watcherGate)
        {
            if (_watcher is not null)
            {
                return true;
            }

            FileSystemWatcher? candidate = null;
            try
            {
                if (!Directory.Exists(_options.SessionsRoot))
                {
                    throw new DirectoryNotFoundException(_options.SessionsRoot);
                }

                candidate = new FileSystemWatcher(CheckedSource(_options.SessionsRoot), "*.jsonl")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter =
                        NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024
                };
                candidate.Changed += OnFileChanged;
                candidate.Created += OnFileCreated;
                candidate.Renamed += OnFileRenamed;
                candidate.Deleted += OnFileDeleted;
                candidate.Error += OnWatcherError;
                candidate.EnableRaisingEvents = true;
                _watcher = candidate;
                _sourcePathStatuses.RecordSuccess(
                    ContinuityScope,
                    _options.SessionsRoot,
                    "watch");
                return true;
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                candidate?.Dispose();
                _sourcePathStatuses.RecordFailure(
                    ContinuityScope,
                    _options.SessionsRoot,
                    "watch",
                    exception);
                return false;
            }
        }
    }

    private bool HasActiveWatcher()
    {
        lock (_watcherGate)
        {
            return _watcher is not null;
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs args)
    {
        RecordFirstObservedBoundary(args.FullPath);
        QueueChange(args.FullPath);
    }

    private void OnFileCreated(object sender, FileSystemEventArgs args)
    {
        RecordFirstObservedBoundary(args.FullPath);
        QueueChange(args.FullPath);
    }

    private void OnFileDeleted(object sender, FileSystemEventArgs args)
    {
        if (_rateLimitObservations is null) return;
        lock (_foregroundCandidateGate)
        {
            if (!_foregroundCandidateNodes.ContainsKey(args.FullPath)) return;
        }
        _rateLimitObservations.RequestArchivedPage(args.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs args)
    {
        RecordFirstObservedBoundary(args.FullPath);
        QueueChange(args.FullPath);
    }

    private void QueueChange(string path)
    {
        if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var normalizedPath = NormalizePath(path);
        RememberForegroundCandidate(normalizedPath);
        var tracker = _pathChanges.GetOrAdd(normalizedPath, static _ => new PathChangeTracker());
        MarkPathChanged(tracker);
        SchedulePath(normalizedPath, tracker);
    }

    private void RememberForegroundCandidate(
        string normalizedPath,
        bool promote = true)
    {
        lock (_foregroundCandidateGate)
        {
            if (_foregroundCandidateNodes.TryGetValue(
                    normalizedPath,
                    out var existing))
            {
                if (!promote || ReferenceEquals(existing, _foregroundCandidates.First))
                {
                    return;
                }

                _foregroundCandidates.Remove(existing);
                _foregroundCandidates.AddFirst(existing);
                return;
            }

            var added = promote
                ? _foregroundCandidates.AddFirst(normalizedPath)
                : _foregroundCandidates.AddLast(normalizedPath);
            _foregroundCandidateNodes[normalizedPath] = added;
            if (_foregroundCandidates.Count <= ForegroundCandidateCapacity)
            {
                return;
            }

            var removed = _foregroundCandidates.Last!;
            _foregroundCandidates.RemoveLast();
            _foregroundCandidateNodes.Remove(removed.Value);
            _foregroundProbeCursor %= _foregroundCandidates.Count;
        }
    }

    private string[] SnapshotForegroundCandidates()
    {
        lock (_foregroundCandidateGate)
        {
            if (_foregroundCandidates.Count == 0)
            {
                _foregroundProbeCursor = 0;
                return Array.Empty<string>();
            }

            var available = _foregroundCandidates.ToArray();
            var count = Math.Min(MaximumForegroundProbePaths, available.Length);
            var start = _foregroundProbeCursor % available.Length;
            var snapshot = new string[count];
            for (var index = 0; index < count; index++)
            {
                snapshot[index] = available[(start + index) % available.Length];
            }

            _foregroundProbeCursor = (start + count) % available.Length;
            return snapshot;
        }
    }

    private async Task IndexExistingSessionsAsync(CancellationToken cancellationToken)
    {
        var diagnosticsBeforeIndex =
            await _repository.GetDiagnosticsAsync(cancellationToken);
        var historicalCompatibilityParseErrors = diagnosticsBeforeIndex
            .FirstOrDefault(
                static item => item.SourceId == "codex-schema-compatibility")
            ?.ParseErrors ?? 0;
        Interlocked.Exchange(ref _degradingCompatibilityAnomalies, 0);
        Interlocked.Exchange(ref _nonDegradingCompatibilityAnomalies, 0);
        var sourceScan = _sourceTreeScanner.Scan(
            _options.SessionsRoot,
            "*.jsonl",
            ContinuityScope,
            cancellationToken);
        var discoveredFiles = sourceScan.Files.ToArray();
        var discoveredPaths = discoveredFiles
            .Select(static file => NormalizePath(file.FullName))
            .ToArray();
        var sourceScanComplete = sourceScan.Failures == 0;
        // Load the startup checkpoint set once. The previous implementation
        // opened SQLite once per file for each pending-replay count and again
        // before cold indexing, which turned a large history into tens of
        // thousands of point reads before the dashboard could settle.
        var checkpointSnapshot =
            await _repository.GetCollectorCheckpointsAsync(cancellationToken);
        var continuitySnapshot =
            (await _repository.GetSourceContinuityMarkersAsync(
                ContinuityScope,
                cancellationToken))
            .ToDictionary(
                static marker => NormalizePath(marker.SourcePath),
                StringComparer.OrdinalIgnoreCase);
        var currentSessionSources =
            await _repository.GetCurrentSessionSourcePathsAsync(
                "codex",
                cancellationToken);
        // The first file of a paginated conversation need not have a page
        // suffix. Only a page present both on disk and in the startup ledger
        // can stand in for its older files during the cold pass.
        var currentPages = discoveredPaths
            .Where(path => currentSessionSources.Contains(path) && CanonicalSessionIdentity.GetPageId(path) is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!_options.DeferSourceLifecycleUntilColdIndex)
        {
            await RefreshSessionSourceLifecycleAsync(
                discoveredPaths,
                sourceScanComplete,
                cancellationToken);
        }
        var schemaV4ReplayCount = CountPendingCheckpoints(
            discoveredFiles,
            checkpointSnapshot,
            SchemaV4ReplayReason);
        var schemaV4MetadataReplayCount = CountPendingCheckpoints(
            discoveredFiles,
            checkpointSnapshot,
            SchemaV4MetadataReplayReason);
        var schemaV4Maintenance =
            schemaV4ReplayCount > 0 || schemaV4MetadataReplayCount > 0;
        var files = schemaV4Maintenance
            ? discoveredFiles
                .OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : discoveredFiles
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        _totalFiles = files.Length;

        var warmCount = Math.Min(_options.WarmSessionLimit, files.Length);
        var warmFailures = sourceScan.Failures;
        var trustedResumeWarmFiles = new List<FileInfo>();
        var deferredWarmFiles = new List<FileInfo>();
        for (var index = 0; index < warmCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var normalizedPath = NormalizePath(files[index].FullName);
                checkpointSnapshot.TryGetValue(
                    normalizedPath,
                    out var completedCheckpoint);
                continuitySnapshot.TryGetValue(
                    normalizedPath,
                    out var continuityMarker);
                var replayMaintenance = completedCheckpoint?.PendingReason
                    is SchemaV4ReplayReason or SchemaV4MetadataReplayReason;
                var reusedCompletedCheckpoint = !replayMaintenance
                    && await TryMarkCompletedCheckpointIndexedAsync(
                        files[index],
                        completedCheckpoint,
                        continuityMarker,
                        currentSessionSources.Contains(normalizedPath),
                        cancellationToken);
                if (reusedCompletedCheckpoint)
                {
                    // The main commit can be the very last operation before exit.
                    // Offer only warm files. The independent reader compares its
                    // own cursor and skips caught-up pages without reading content.
                    _rateLimitObservations?.RequestCurrentPage(normalizedPath, files[index].LastWriteTimeUtc);
                }
                else
                {
                    var resumableInBackground = !replayMaintenance
                        && await HasTrustedBackgroundResumeCandidateAsync(
                            files[index],
                            completedCheckpoint,
                            continuityMarker,
                            currentSessionSources.Contains(normalizedPath),
                            cancellationToken);
                    if (resumableInBackground)
                    {
                        trustedResumeWarmFiles.Add(files[index]);
                        // A writer can retain the old mtime across a restart. The
                        // main resume waits for maintenance, but the independent
                        // scanner can verify its own short tail and byte budget now.
                        if (completedCheckpoint is { PendingReason: null, ByteOffset: > 0 }
                            && files[index].Length > completedCheckpoint.ByteOffset)
                            _rateLimitObservations?.RequestCurrentPage(normalizedPath, files[index].LastWriteTimeUtc);
                        _sourcePathStatuses.RecordSuccess(
                            ContinuityScope,
                            files[index].FullName,
                            "read_content");
                        RememberForegroundCandidate(normalizedPath, promote: false);
                        continue;
                    }

                    var deferFullReplay = !replayMaintenance
                        && files[index].Length
                            > Math.Max(0, _options.ForegroundFullScanMaximumBytes);
                    await IndexSnapshotAsync(
                        files[index].FullName,
                        cancellationToken,
                        lightweightColdIndex: deferFullReplay,
                        deferFullReplay: deferFullReplay);
                    if (deferFullReplay)
                    {
                        var afterWarmIndex = await _repository.GetCheckpointAsync(
                            normalizedPath,
                            cancellationToken);
                        if (string.Equals(
                                afterWarmIndex?.PendingReason,
                                DeferredColdReplayReason,
                                StringComparison.Ordinal))
                        {
                            deferredWarmFiles.Add(files[index]);
                        }
                    }
                }
                _sourcePathStatuses.RecordSuccess(
                    ContinuityScope,
                    files[index].FullName,
                    "read_content");
                RememberForegroundCandidate(normalizedPath, promote: false);
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException)
            {
                warmFailures++;
                Interlocked.Increment(ref _parseErrors);
                _sourcePathStatuses.RecordFailure(
                    ContinuityScope,
                    files[index].FullName,
                    "read_content",
                    exception);
                await WriteDiagnosticAsync(
                    "degraded",
                    $"Warm index could not read {files[index].Name}: "
                    + $"{exception.GetType().Name}. The source remains pending.");
            }
        }

        DataChanged?.Invoke(this, EventArgs.Empty);

        var startupDiagnostics =
            await _repository.GetDiagnosticsAsync(cancellationToken);
        var localDiagnostic = startupDiagnostics
            .FirstOrDefault(
                static item => item.SourceId == "codex-local-jsonl");
        var compatibilityDiagnostic = startupDiagnostics
            .FirstOrDefault(
                static item => item.SourceId == "codex-schema-compatibility");
        var lineageDiagnostic = startupDiagnostics
            .FirstOrDefault(
                static item => item.SourceId == "codex-fork-lineage");
        var legacyLineageDegradation =
            IsLegacyForkLineageCompatibilityDiagnostic(compatibilityDiagnostic);
        var warmDegradingCompatibilityAnomalies =
            Interlocked.Read(ref _degradingCompatibilityAnomalies);
        PreserveHistoricalParseErrors(historicalCompatibilityParseErrors);

        var coldIndexWork = Task.Run(
            async () =>
            {
                var coldFailures = 0;
                var coldFiles = trustedResumeWarmFiles
                    .Concat(deferredWarmFiles)
                    .Concat(files.Skip(warmCount))
                    .ToArray();
                foreach (var coldFile in coldFiles)
                {
                    if (_stop.IsCancellationRequested)
                    {
                        break;
                    }

                    var normalizedPath = NormalizePath(coldFile.FullName);
                    checkpointSnapshot.TryGetValue(
                        normalizedPath,
                        out var completedCheckpoint);
                    var replayMaintenance = completedCheckpoint?.PendingReason
                        is SchemaV4ReplayReason or SchemaV4MetadataReplayReason;
                    var reusedCompletedCheckpoint = false;
                    try
                    {
                        if (!replayMaintenance)
                        {
                            continuitySnapshot.TryGetValue(
                                normalizedPath,
                                out var continuityMarker);
                            reusedCompletedCheckpoint =
                                TryMarkStableCompletedCheckpointIndexed(
                                    coldFile,
                                    completedCheckpoint,
                                    continuityMarker,
                                    currentSessionSources.Contains(normalizedPath));
                        }

                        if (!replayMaintenance && !reusedCompletedCheckpoint)
                        {
                            await using var resumeLease =
                                _maintenanceCoordinator is null
                                    ? null
                                    : await _maintenanceCoordinator.AcquireAsync(
                                        "collector.trusted_tail_resume",
                                        _stop.Token);
                            reusedCompletedCheckpoint =
                                await TryResumeTrustedBackgroundTailAsync(
                                    coldFile.FullName,
                                    _stop.Token);
                            if (reusedCompletedCheckpoint)
                            {
                                _sourcePathStatuses.RecordSuccess(
                                    ContinuityScope,
                                    coldFile.FullName,
                                    "read_content");
                                DataChanged?.Invoke(this, EventArgs.Empty);
                            }
                        }

                        if (!replayMaintenance && !reusedCompletedCheckpoint)
                        {
                            await WaitForColdIndexPermissionAsync(_stop.Token);
                        }

                        if (!reusedCompletedCheckpoint)
                        {
                            await using var maintenanceLease =
                                _maintenanceCoordinator is null
                                    ? null
                                    : await _maintenanceCoordinator.AcquireAsync(
                                        "collector.cold_index",
                                        _stop.Token);
                            await _runtimeMetrics.MeasureAsync(
                                "collector.cold_index.file",
                                async () => await IndexSnapshotAsync(
                                    coldFile.FullName,
                                    _stop.Token,
                                    lightweightColdIndex: true, currentPages: currentPages));
                            _sourcePathStatuses.RecordSuccess(
                                ContinuityScope,
                                coldFile.FullName,
                                "read_content");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception exception)
                    {
                        coldFailures++;
                        Interlocked.Increment(ref _parseErrors);
                        if (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
                        {
                            _sourcePathStatuses.RecordFailure(
                                ContinuityScope,
                                coldFile.FullName,
                                "read_content",
                                exception);
                        }
                        await WriteDiagnosticAsync("degraded", "Cold index: " + exception.Message);
                    }

                    if (!replayMaintenance && !reusedCompletedCheckpoint)
                    {
                        await Task.Delay(_options.ColdIndexDelayMilliseconds, _stop.Token);
                    }
                }

                DataChanged?.Invoke(this, EventArgs.Empty);
                if (!_stop.IsCancellationRequested && !schemaV4Maintenance)
                {
                    var indexFailures = warmFailures + coldFailures;
                    var startupComplete = _indexedPaths.Count == files.Length;
                    var watcherUnavailable =
                        _options.EnableFileSystemWatcher && !HasActiveWatcher();
                    var startupHealthy =
                        indexFailures == 0 && startupComplete && !watcherUnavailable;
                    await WriteDiagnosticAsync(
                        startupHealthy ? "healthy" : "degraded",
                        startupHealthy
                            ? $"Startup index completed: {_indexedPaths.Count}/{files.Length} "
                              + "sessions verified; unchanged completed checkpoints were "
                              + "reused without replaying their JSONL snapshots."
                            : watcherUnavailable
                            ? $"Startup index completed {_indexedPaths.Count}/{files.Length}, "
                              + "but the file watcher remains unavailable; bounded "
                              + "reconciliation and watcher recovery remain active."
                            : indexFailures == 0
                            ? $"Startup index remains incomplete: "
                              + $"{_indexedPaths.Count}/{files.Length} sessions verified; "
                              + "unverified sources remain pending."
                            : $"Startup index completed with {warmFailures} warm and "
                              + $"{coldFailures} cold source failure(s); unreadable sources "
                              + "remain pending for reconciliation.");
                }

                if (schemaV4ReplayCount > 0 && !_stop.IsCancellationRequested)
                {
                    var latestCheckpoints =
                        await _repository.GetCollectorCheckpointsAsync(_stop.Token);
                    var remaining = CountPendingCheckpoints(
                        files,
                        latestCheckpoints,
                        SchemaV4ReplayReason);
                    if (coldFailures == 0
                        && remaining == 0
                        && _indexedPaths.Count == files.Length)
                    {
                        await WriteDiagnosticAsync(
                            "healthy",
                            $"Schema v4 replay completed: {files.Length}/{files.Length} "
                            + "sessions indexed in rollout creation order; migration idle "
                            + "gating and inter-file delay were bypassed only for pending "
                            + "replay files.");
                    }
                    else
                    {
                        await WriteDiagnosticAsync(
                            "degraded",
                            $"Schema v4 replay incomplete: {remaining} pending checkpoint(s), "
                            + $"{coldFailures} cold-index failure(s), "
                            + $"{_indexedPaths.Count}/{files.Length} sessions indexed.");
                    }
                }

                if (schemaV4MetadataReplayCount > 0 && !_stop.IsCancellationRequested)
                {
                    var latestCheckpoints =
                        await _repository.GetCollectorCheckpointsAsync(_stop.Token);
                    var remaining = CountPendingCheckpoints(
                        files,
                        latestCheckpoints,
                        SchemaV4MetadataReplayReason);
                    var completed = schemaV4MetadataReplayCount - remaining;
                    await WriteMetadataReplayDiagnosticAsync(
                        coldFailures == 0 && remaining == 0 ? "healthy" : "degraded",
                        remaining == 0
                            ? $"Schema v4 metadata repair completed: "
                              + $"{completed}/{schemaV4MetadataReplayCount} checkpoint(s); "
                              + $"each source used a bounded physical head of at most "
                              + $"{SchemaV4MetadataHeadBytes} bytes while preserving its "
                              + "collector offset and continuity marker."
                            : $"Schema v4 metadata repair incomplete: "
                              + $"{completed}/{schemaV4MetadataReplayCount} checkpoint(s) "
                              + $"completed, {remaining} remain pending, "
                              + $"{coldFailures} cold-index failure(s).",
                        completed,
                        schemaV4MetadataReplayCount);
                    await WriteDiagnosticAsync(
                        coldFailures == 0 && remaining == 0 ? "healthy" : "degraded",
                        remaining == 0
                            ? "Schema v4 metadata repair completed without moving exact-token checkpoints."
                            : $"Schema v4 metadata repair remains pending for {remaining} source(s).");
                }

                if (!_stop.IsCancellationRequested)
                {
                    if (_options.DeferSourceLifecycleUntilColdIndex)
                    {
                        await WaitForColdIndexPermissionAsync(_stop.Token);
                    }

                    var confirmationScan = _sourceTreeScanner.Scan(
                        _options.SessionsRoot,
                        "*.jsonl",
                        ContinuityScope,
                        _stop.Token);
                    var confirmationPaths = confirmationScan.Files
                        .Select(static file => NormalizePath(file.FullName))
                        .ToArray();
                    await RefreshSessionSourceLifecycleAsync(
                        confirmationPaths,
                        confirmationScan.Failures == 0,
                        _stop.Token);
                    if (confirmationScan.Failures > 0)
                    {
                        ScheduleReconciliationRetry();
                    }
                }

                _repository.ClearIdleConnectionPool();
            },
            _stop.Token);
        _coldIndexer = ObserveColdIndexerAsync(coldIndexWork);

        var warmMetadataRemaining = schemaV4MetadataReplayCount > 0
            ? CountPendingCheckpoints(
                files,
                await _repository.GetCollectorCheckpointsAsync(cancellationToken),
                SchemaV4MetadataReplayReason)
            : 0;
        var warmMetadataFailed =
            schemaV4MetadataReplayCount > 0
            && warmCount == files.Length
            && warmMetadataRemaining > 0;
        var warmIndexDegraded =
            warmFailures > 0
            || warmMetadataFailed
            || (_options.EnableFileSystemWatcher && !HasActiveWatcher());
        await TryWriteStartupDiagnosticAsync(
            localDiagnostic,
            warmIndexDegraded ? "degraded" : "healthy",
            warmFailures > 0
                ? $"Warm index isolated {warmFailures} unreadable source(s); "
                  + "other sources remained available and reconciliation will retry."
                : _options.EnableFileSystemWatcher && !HasActiveWatcher()
                ? $"Warm index completed {warmCount}/{files.Length}, but the file "
                  + "watcher is unavailable; bounded reconciliation and watcher "
                  + "recovery remain active."
                : warmMetadataFailed
                ? $"Schema v4 metadata repair remains pending for "
                  + $"{warmMetadataRemaining} warm source(s)."
                : schemaV4ReplayCount > 0
                ? $"Schema v4 replay warm index completed in rollout creation order: "
                  + $"{warmCount}/{files.Length} sessions."
                : schemaV4MetadataReplayCount > 0
                    ? $"Schema v4 metadata repair warm index completed in rollout "
                      + $"creation order: {warmCount}/{files.Length} sessions."
                : $"Warm index completed: {warmCount}/{files.Length} sessions.",
            cancellationToken);
        if (legacyLineageDegradation)
        {
            await TryWriteStartupForkLineageDiagnosticAsync(
                lineageDiagnostic,
                "partial",
                "Historical sub-agent sessions contain incomplete parent lineage; "
                + "their usage remains conservatively marked as partial.",
                cancellationToken);
        }
        else if (lineageDiagnostic is null)
        {
            await TryWriteStartupForkLineageDiagnosticAsync(
                null,
                "healthy",
                "Observed fork and sub-agent sessions have no known lineage gap.",
                cancellationToken);
        }

        if (warmDegradingCompatibilityAnomalies == 0)
        {
            var handledNotices =
                Interlocked.Read(ref _nonDegradingCompatibilityAnomalies);
            await TryWriteStartupCompatibilityDiagnosticAsync(
                compatibilityDiagnostic,
                "healthy",
                handledNotices == 0
                    ? $"Known Codex JSONL schema accepted during warm index ({warmCount} sessions)."
                    : $"Known Codex JSONL schema accepted; safely handled {handledNotices} "
                      + "fork identity notice(s).",
                cancellationToken);
        }
        else
        {
            await TryWriteStartupCompatibilityDiagnosticAsync(
                compatibilityDiagnostic,
                "degraded",
                $"Warm index observed {warmDegradingCompatibilityAnomalies} "
                + "unsupported compatibility shape(s); last trusted token samples "
                + "were retained.",
                cancellationToken);
        }

        if (sourceScan.Failures > 0)
        {
            ScheduleReconciliationRetry();
        }
    }

    private async Task ObserveColdIndexerAsync(Task coldIndexWork)
    {
        try
        {
            await coldIndexWork;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await WriteDiagnosticSafelyAsync(
                "degraded",
                "Cold indexing paused after a background failure: "
                + exception.Message);
            if (IsTransientCollectorException(exception))
            {
                ScheduleReconciliationRetry();
            }
        }
    }

    private static int CountPendingCheckpoints(
        IReadOnlyList<FileInfo> files,
        IReadOnlyDictionary<string, CollectorCheckpoint> checkpoints,
        string pendingReason)
    {
        var count = 0;
        foreach (var file in files)
        {
            if (checkpoints.TryGetValue(
                    NormalizePath(file.FullName),
                    out var checkpoint)
                && string.Equals(
                    checkpoint.PendingReason,
                    pendingReason,
                    StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    private async Task<bool> RepairSchemaV4MetadataAsync(
        string path,
        CollectorCheckpoint expectedCheckpoint,
        CancellationToken cancellationToken)
    {
        path = NormalizePath(path);

        async Task<bool> FailAsync(string message, bool countParseError = false)
        {
            if (countParseError)
            {
                Interlocked.Increment(ref _parseErrors);
            }

            _ingestor.DiscardUncommittedSourceState(path);
            await WriteMetadataReplayDiagnosticAsync("degraded", message, 0, 1);
            await WriteDiagnosticAsync("degraded", message);
            return false;
        }

        if (!File.Exists(path))
        {
            return await FailAsync(
                $"Schema v4 metadata repair source disappeared: {Path.GetFileName(path)}.");
        }

        var currentCheckpoint = await _repository.GetCheckpointAsync(path, cancellationToken);
        if (currentCheckpoint != expectedCheckpoint
            || !string.Equals(
                currentCheckpoint?.PendingReason,
                SchemaV4MetadataReplayReason,
                StringComparison.Ordinal))
        {
            return await FailAsync(
                $"Schema v4 metadata repair checkpoint changed before scan: "
                + $"{Path.GetFileName(path)}.");
        }

        var continuityBefore = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        if (continuityBefore is null
            || continuityBefore.ByteOffset != expectedCheckpoint.ByteOffset)
        {
            return await FailAsync(
                $"Schema v4 metadata repair lacks the preserved continuity proof for "
                + $"{Path.GetFileName(path)}.");
        }

        var sourceBefore = new FileInfo(path);
        sourceBefore.Refresh();
        if (await HasSourceContinuityBreakAsync(
                sourceBefore,
                expectedCheckpoint,
                cancellationToken))
        {
            return await FailAsync(
                $"Schema v4 metadata repair rejected a changed source generation: "
                + $"{Path.GetFileName(path)}.");
        }

        var headBytes = checked(
            (int)Math.Min(sourceBefore.Length, SchemaV4MetadataHeadBytes));
        if (headBytes == 0)
        {
            return await FailAsync(
                $"Schema v4 metadata repair found an empty source: "
                + $"{Path.GetFileName(path)}.");
        }

        var head = await SharedJsonlReader.ReadCompleteLinesAsync(
            CheckedSource(path),
            0,
            headBytes,
            cancellationToken: cancellationToken);
        Interlocked.Add(ref _skippedOversizedLines, head.SkippedOversizedLines);
        if (head.SkippedOversizedLines > 0
            || head.OversizedLineBoundaries.Count > 0
            || head.Lines.Count == 0
            || !TryValidateCanonicalSessionMetadata(
                path,
                head.Lines[0]))
        {
            return await FailAsync(
                $"Schema v4 metadata repair could not prove canonical session metadata "
                + $"at physical source start: {Path.GetFileName(path)}.",
                countParseError: true);
        }

        var checkpointTail = (await ReadTailRecordsForTokenAnchorAsync(
                path,
                expectedCheckpoint.ByteOffset,
                _options.MaximumTailBytes,
                cancellationToken))
            .Select(static record => record.Line)
            .ToArray();

        var continuityAfterRead = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var sourceAfterRead = new FileInfo(path);
        sourceAfterRead.Refresh();
        if (continuityAfterRead != continuityBefore
            || await HasSourceContinuityBreakAsync(
                sourceAfterRead,
                expectedCheckpoint,
                cancellationToken))
        {
            return await FailAsync(
                $"Schema v4 metadata repair source changed while its bounded metadata "
                + $"was being read: {Path.GetFileName(path)}.");
        }

        _ingestor.ResetSourceState(path);
        var canonical = await IngestAsync(
            path,
            head.Lines[0],
            treatAsBaseline: true,
            "canonical_metadata",
            cancellationToken,
            captureMessageContent: false,
            persistTokenObservations: false,
            persistActivityObservations: false);
        var canonicalSnapshot = _ingestor.GetSessionSnapshot(path);
        if (canonical.Error is not null
            || !string.Equals(canonical.Kind, "session_meta", StringComparison.Ordinal)
            || canonicalSnapshot?.StartedAt is null)
        {
            return await FailAsync(
                $"Schema v4 metadata repair rejected the canonical session record for "
                + $"{Path.GetFileName(path)}.",
                countParseError: canonical.Error is null);
        }

        var isRoot = string.Equals(
            canonicalSnapshot.SessionKind,
            "root",
            StringComparison.Ordinal);
        var titleAttempted = false;
        if (isRoot)
        {
            for (var index = 1; index < head.Lines.Count; index++)
            {
                var line = head.Lines[index];
                if (!IsValidJsonLine(line))
                {
                    Interlocked.Increment(ref _parseErrors);
                    break;
                }

                var result = await IngestAsync(
                    path,
                    line,
                    treatAsBaseline: true,
                    "canonical_metadata",
                    cancellationToken,
                    captureMessageContent: _captureMessageContent,
                    persistTokenObservations: false,
                    persistActivityObservations: false);
                if (!titleAttempted
                    && result.Error is null
                    && string.Equals(result.Kind, "message", StringComparison.Ordinal)
                    && IsUserMessageLine(line))
                {
                    titleAttempted = true;
                    await IngestAsync(
                        path,
                        line,
                        treatAsBaseline: true,
                        "canonical_metadata",
                        cancellationToken,
                        captureMessageContent: true,
                        persistTokenObservations: false,
                        persistActivityObservations: true);
                }
            }
        }

        // Head parsing may have observed an early cumulative token snapshot. It is
        // never a safe restart anchor: replay all bounded token lines before the old
        // durable checkpoint in file order so out-of-order late events cannot replace
        // a newer accepted anchor.
        _ingestor.ResetTokenAnchor(path);
        foreach (var tailTokenLine in checkpointTail)
        {
            if (!IsTokenCountLine(tailTokenLine))
            {
                continue;
            }

            var seeded = await IngestAsync(
                path,
                tailTokenLine,
                treatAsBaseline: true,
                "canonical_metadata",
                cancellationToken,
                captureMessageContent: false,
                persistTokenObservations: false,
                persistActivityObservations: false,
                persistSessionObservation: false);
            if (seeded.Error is not null
                || !string.Equals(seeded.Kind, "token_count", StringComparison.Ordinal))
            {
                _ingestor.ResetTokenAnchor(path);
            }
        }
        _ingestor.MarkTrustedAppendBoundary(path);

        var continuityBeforePublish = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var sourceBeforePublish = new FileInfo(path);
        sourceBeforePublish.Refresh();
        if (continuityBeforePublish != continuityBefore
            || await HasSourceContinuityBreakAsync(
                sourceBeforePublish,
                expectedCheckpoint,
                cancellationToken))
        {
            return await FailAsync(
                $"Schema v4 metadata repair source changed before checkpoint publish: "
                + $"{Path.GetFileName(path)}.");
        }

        if (!await _repository.CompleteSchemaV4MetadataReplayAsync(
                expectedCheckpoint,
                cancellationToken))
        {
            return await FailAsync(
                $"Schema v4 metadata repair lost its checkpoint compare-and-swap for "
                + $"{Path.GetFileName(path)}.");
        }

        return true;
    }

    private static bool TryValidateCanonicalSessionMetadata(
        string path,
        string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type)
                || !string.Equals(
                    type.GetString(),
                    "session_meta",
                    StringComparison.Ordinal)
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("id", out var idElement))
            {
                return false;
            }

            var identity = ResolveCanonicalSessionIdentity(
                path,
                idElement.GetString());
            return identity.FileNameSessionId is not null
                   && identity.MetadataSessionId is not null
                   && identity.MetadataMatchesCanonical
                   && !identity.MetadataMismatch;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static CanonicalSessionIdentityDecision ResolveCanonicalSessionIdentity(
        string path,
        string? metadataSessionId)
    {
        return CanonicalSessionIdentity.Resolve(path, metadataSessionId);
    }

    private static bool IsTokenCountLine(string line)
    {
        return CodexTokenEnvelopeClassifier.Classify(line)
            == CodexTokenEnvelopeClassification.Token;
    }

    private static bool IsUserMessageLine(string line)
    {
        return line.Contains("\"user_message\"", StringComparison.Ordinal);
    }

    private void MarkIndexed(string path)
    {
        if (_indexedPaths.TryAdd(path, 0))
        {
            Interlocked.Increment(ref _indexedFiles);
            _totalFiles = Math.Max(_totalFiles, _indexedPaths.Count);
        }
    }

    private async Task<bool> TryMarkCompletedCheckpointIndexedAsync(
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        SourceContinuityMarker? marker,
        bool hasCurrentSession,
        CancellationToken cancellationToken)
    {
        var path = NormalizePath(file.FullName);
        var current = new FileInfo(path);
        current.Refresh();
        var reusable = await CanReuseCompletedCheckpointAsync(
            path,
            current,
            checkpoint,
            marker,
            hasCurrentSession,
            cancellationToken);
        if (!reusable
            && !CanDeferUntrustedCompletedCheckpoint(
                current,
                checkpoint,
                marker,
                hasCurrentSession))
        {
            return false;
        }

        _firstObservedBoundaries.TryRemove(path, out _);
        MarkIndexed(path);
        return true;
    }

    private bool TryMarkStableCompletedCheckpointIndexed(
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        SourceContinuityMarker? marker,
        bool hasCurrentSession)
    {
        var path = NormalizePath(file.FullName);
        var current = new FileInfo(path);
        current.Refresh();
        if (!(hasCurrentSession && HasStableCompletedCheckpoint(current, checkpoint, marker))
            && !CanDeferUntrustedCompletedCheckpoint(
                current,
                checkpoint,
                marker,
                hasCurrentSession))
        {
            return false;
        }

        _firstObservedBoundaries.TryRemove(path, out _);
        MarkIndexed(path);
        return true;
    }

    private static bool HasStableCompletedCheckpoint(
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        SourceContinuityMarker? marker)
    {
        return checkpoint is not null
            && checkpoint.PendingReason is null
            && checkpoint.ByteOffset == file.Length
            && checkpoint.FileLength == file.Length
            && checkpoint.LastWriteAt.UtcDateTime == file.LastWriteTimeUtc
            && checkpoint.NextTokenOrdinal.HasValue
            && checkpoint.NextTokenOrdinal.Value >= 0
            && string.Equals(
                checkpoint.TokenOrdinalContract,
                CodexSemanticContract.TokenOrdinalContractId,
                StringComparison.Ordinal)
            && marker is not null
            && marker.ByteOffset == checkpoint.ByteOffset
            && (SourceContinuityFingerprint.IsVersion2(marker.Fingerprint)
                || SourceContinuityFingerprint.IsLegacyVersion1(
                    marker.Fingerprint));
    }

    private static bool CanDeferUntrustedCompletedCheckpoint(
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        SourceContinuityMarker? marker,
        bool hasCurrentSession)
    {
        if (checkpoint is null
            || checkpoint.PendingReason is not null
            || checkpoint.ByteOffset != file.Length
            || checkpoint.FileLength != file.Length
            || checkpoint.LastWriteAt.UtcDateTime != file.LastWriteTimeUtc
            || !hasCurrentSession
            || marker is null
            || marker.ByteOffset != checkpoint.ByteOffset
            || !(SourceContinuityFingerprint.IsVersion2(marker.Fingerprint)
                || SourceContinuityFingerprint.IsLegacyVersion1(marker.Fingerprint)))
        {
            return false;
        }

        return checkpoint.NextTokenOrdinal is null
            && string.Equals(
                checkpoint.TokenOrdinalContract,
                CodexSemanticContract.UntrustedTokenOrdinalContractId,
                StringComparison.Ordinal);
    }

    private async Task<bool> HasTrustedBackgroundResumeCandidateAsync(
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        SourceContinuityMarker? marker,
        bool hasCurrentSession,
        CancellationToken cancellationToken)
    {
        if (checkpoint is null
            || marker is null
            || !hasCurrentSession
            || marker.ByteOffset != checkpoint.ByteOffset
            || checkpoint.ByteOffset > file.Length)
        {
            return false;
        }

        if (checkpoint.PendingReason is null
            && checkpoint.NextTokenOrdinal is >= 0
            && string.Equals(
                checkpoint.TokenOrdinalContract,
                CodexSemanticContract.TokenOrdinalContractId,
                StringComparison.Ordinal)
            && SourceContinuityFingerprint.IsVersion2(marker.Fingerprint))
        {
            var verification = await SourceContinuityFingerprint.VerifyAsync(
                CheckedSource(file.FullName),
                checkpoint.ByteOffset,
                marker.Fingerprint,
                verifyAllBlocks: false,
                cancellationToken);
            return verification.IsMatch;
        }

        if (!string.Equals(
                checkpoint.PendingReason,
                DeferredColdReplayReason,
                StringComparison.Ordinal)
            || checkpoint.NextTokenOrdinal is not null
            || !string.Equals(
                checkpoint.TokenOrdinalContract,
                CodexSemanticContract.UntrustedTokenOrdinalContractId,
                StringComparison.Ordinal))
        {
            return false;
        }

        var history = await _repository.GetHistoryBackfillCheckpointAsync(
            file.FullName,
            cancellationToken);
        var historyMarker = await _repository.GetSourceContinuityMarkerAsync(
            HistoryContinuityScope,
            file.FullName,
            cancellationToken);
        return history is not null
            && historyMarker is not null
            && history.ByteOffset > 0
            && history.ByteOffset <= file.Length
            && historyMarker.ByteOffset == history.ByteOffset
            && history.SequenceTrusted
            && history.PreviousTotal is not null
            && history.ParseErrors == 0
            && history.SkippedOversizedLines == 0
            && history.NextTokenOrdinal == history.TokenEvents
            && history.ExactSamples == history.TokenEvents
            && string.Equals(
                history.TokenOrdinalContract,
                CodexSemanticContract.TokenOrdinalContractId,
                StringComparison.Ordinal)
            && SourceContinuityFingerprint.IsVersion2(historyMarker.Fingerprint);
    }

    private async Task<bool> TryResumeTrustedBackgroundTailAsync(
        string path,
        CancellationToken cancellationToken)
    {
        path = NormalizePath(path);
        var gate = GetPathGate(path);
        await gate.WaitAsync(cancellationToken);
        var sourcePin = _ingestor.PinSource(path);
        try
        {
            try
            {
                var checkpoint = await _repository.GetCheckpointAsync(
                    path,
                    cancellationToken);
                if (checkpoint is null)
                {
                    return false;
                }

                if (checkpoint.PendingReason is null
                    && checkpoint.NextTokenOrdinal is >= 0
                    && string.Equals(
                        checkpoint.TokenOrdinalContract,
                        CodexSemanticContract.TokenOrdinalContractId,
                        StringComparison.Ordinal))
                {
                    var file = new FileInfo(path);
                    file.Refresh();
                    if (checkpoint.ByteOffset >= file.Length
                        || await HasSourceContinuityBreakAsync(
                            file,
                            checkpoint,
                            cancellationToken))
                    {
                        return false;
                    }

                    var seed = await TrySeedTokenAnchorAtCheckpointAsync(
                        path,
                        checkpoint,
                        cancellationToken);
                    if (seed == CheckpointAnchorSeedResult.Failed)
                    {
                        return false;
                    }

                    await TailFromCheckpointCoreAsync(path, cancellationToken);
                    MarkIndexed(path);
                    return true;
                }

                if (!await TryResumeDeferredRootFromHistoryAsync(
                        path,
                        checkpoint,
                        cancellationToken))
                {
                    return false;
                }

                await TailFromCheckpointCoreAsync(path, cancellationToken);
                MarkIndexed(path);
                return true;
            }
            catch
            {
                _ingestor.DiscardUncommittedSourceState(path);
                throw;
            }
        }
        finally
        {
            sourcePin.Dispose();
            gate.Release();
        }
    }

    // A session has a single current path. An older page with a completed
    // checkpoint would otherwise be parsed from byte zero on every restart.
    // Check the entire old content before reusing its exact token boundary.
    private async Task<bool> VerifyEarlierPageAsync(
        FileInfo file, CollectorCheckpoint checkpoint, SourceContinuityMarker marker,
        IReadOnlySet<string> currentPages, CancellationToken token)
    {
        var path = file.FullName;
        if (!file.Name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase)
            || CanonicalSessionIdentity.ExtractFromPath(path) is not { } id) return false;
        if (SourceGeneration.TryRead(CheckedSource(path)) is not { } generation) return false;
        var head = await SharedJsonlReader.ReadCompleteLinesAsync(
            CheckedSource(path), 0, _options.HeadBytes, cancellationToken: token);
        if (head.SkippedOversizedLines != 0 || head.Lines.Count == 0) return false;

        // Use the same typed metadata as ingestion. A malformed header or a
        // different parent/agent can require a real projection even when the
        // offset has not moved. Leave it to the normal recovery path.
        ParsedTelemetryEvent? metadata;
        try
        {
            metadata = new CodexEventParser().Parse(path, head.Lines[0], includeContent: false);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
        if (metadata is not { Kind: "session_meta", ForkAncestryAmbiguous: false }
            || !string.Equals(metadata.SessionId, id, StringComparison.OrdinalIgnoreCase)
            || metadata.Timestamp > checkpoint.LastWriteAt) return false;
        var newer = await _repository.GetNewerCodexPageSourceAsync(id, metadata, checkpoint.LastWriteAt, token);
        if (newer is null || !currentPages.Contains(newer) || !File.Exists(CheckedSource(newer))
            || CanonicalSessionIdentity.ExtractFromPath(newer) != id
            || CanonicalSessionIdentity.GetPageId(path) == CanonicalSessionIdentity.GetPageId(newer))
            return false;

        var proof = await SourceContinuityFingerprint.VerifyAsync(
            CheckedSource(path), checkpoint.ByteOffset, marker.Fingerprint, verifyAllBlocks: true, token);
        if (!proof.IsMatch || !File.Exists(CheckedSource(newer))
            || newer != await _repository.GetNewerCodexPageSourceAsync(id, metadata, checkpoint.LastWriteAt, token))
            return false;
        file.Refresh();
        return file.Exists && file.Length == checkpoint.ByteOffset && file.LastWriteTimeUtc == checkpoint.LastWriteAt.UtcDateTime
            && SourceGeneration.TryRead(CheckedSource(path)) == generation;
    }

    private async Task<bool> CanReuseCompletedCheckpointAsync(
        string path,
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? currentPages)
    {
        var marker = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var hasCurrentSession = await _repository.HasCurrentSessionForSourceAsync(
            "codex",
            path,
            cancellationToken);
        if (!hasCurrentSession && currentPages is { Count: > 0 } && !_options.CaptureColdMessageContent
            && checkpoint is not null && marker is not null && SourceContinuityFingerprint.IsVersion2(marker.Fingerprint)
            && HasStableCompletedCheckpoint(file, checkpoint, marker))
        {
            return await VerifyEarlierPageAsync(file, checkpoint, marker, currentPages, cancellationToken);
        }

        return await CanReuseCompletedCheckpointAsync(
            path,
            file,
            checkpoint,
            marker,
            hasCurrentSession,
            cancellationToken);
    }

    private async Task<bool> CanReuseCompletedCheckpointAsync(
        string path,
        FileInfo file,
        CollectorCheckpoint? checkpoint,
        SourceContinuityMarker? marker,
        bool hasCurrentSession,
        CancellationToken cancellationToken)
    {
        if (checkpoint is null
            || checkpoint.PendingReason is not null
            || checkpoint.ByteOffset != file.Length
            || !checkpoint.NextTokenOrdinal.HasValue
            || checkpoint.NextTokenOrdinal.Value < 0
            || !string.Equals(
                checkpoint.TokenOrdinalContract,
                CodexSemanticContract.TokenOrdinalContractId,
                StringComparison.Ordinal)
            || !hasCurrentSession
            || marker is null
            || marker.ByteOffset != checkpoint.ByteOffset
            || !(SourceContinuityFingerprint.IsVersion2(marker.Fingerprint)
                || SourceContinuityFingerprint.IsLegacyVersion1(marker.Fingerprint)))
        {
            return false;
        }

        if (checkpoint.FileLength == file.Length
            && checkpoint.LastWriteAt.UtcDateTime == file.LastWriteTimeUtc)
        {
            return true;
        }

        if (await HasSourceContinuityBreakAsync(
                file,
                checkpoint,
                cancellationToken))
        {
            return false;
        }

        return true;
    }

    private async Task<CheckpointAnchorSeedResult> TrySeedTokenAnchorAtCheckpointAsync(
        string path,
        CollectorCheckpoint expectedCheckpoint,
        CancellationToken cancellationToken)
    {
        CheckpointAnchorSeedResult Fail()
        {
            _ingestor.DiscardUncommittedSourceState(path);
            return CheckpointAnchorSeedResult.Failed;
        }

        var currentCheckpoint = await _repository.GetCheckpointAsync(
            path,
            cancellationToken);
        var continuityBefore = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var sourceBefore = new FileInfo(path);
        sourceBefore.Refresh();
        if (currentCheckpoint != expectedCheckpoint
            || expectedCheckpoint.PendingReason is not null
            || expectedCheckpoint.ByteOffset <= 0
            || continuityBefore is null
            || continuityBefore.ByteOffset != expectedCheckpoint.ByteOffset
            || await HasSourceContinuityBreakAsync(
                sourceBefore,
                expectedCheckpoint,
                cancellationToken))
        {
            return Fail();
        }

        var pendingResurrection = _ingestor.IsPendingResurrection(path);
        var anchorSeeded = false;
        if (pendingResurrection)
        {
            // A completed fork can begin with copied parent session_meta. Replay
            // the confirmed prefix first and validate the final canonical identity
            // and source continuity instead of rejecting the first physical line.
            var reconstructed = await _ingestor.TryReconstructFromConfirmedPrefixAsync(
                path,
                expectedCheckpoint.ByteOffset,
                markTrustedAppendBoundary:
                    _ingestor.PendingResurrectionWasForkPrefixComplete(path),
                cancellationToken: cancellationToken);
            if (!reconstructed
                || !_ingestor.HasProvenCanonicalSessionIdentity(path))
            {
                return Fail();
            }

            anchorSeeded = _ingestor.HasTokenAnchor(path);
        }
        else
        {
            var headBytes = checked(
                (int)Math.Min(expectedCheckpoint.ByteOffset, SchemaV4MetadataHeadBytes));
            var head = await SharedJsonlReader.ReadCompleteLinesAsync(
                CheckedSource(path),
                0,
                headBytes,
                cancellationToken: cancellationToken);
            Interlocked.Add(ref _skippedOversizedLines, head.SkippedOversizedLines);
            if (head.SkippedOversizedLines > 0
                || head.OversizedLineBoundaries.Count > 0
                || head.Lines.Count == 0
                || !TryValidateCanonicalSessionMetadata(path, head.Lines[0]))
            {
                return Fail();
            }

            var checkpointTail = await ReadCheckpointTokenAnchorLinesAsync(
                path,
                expectedCheckpoint.ByteOffset,
                cancellationToken);

            var continuityAfterRead = await _repository.GetSourceContinuityMarkerAsync(
                ContinuityScope,
                path,
                cancellationToken);
            var sourceAfterRead = new FileInfo(path);
            sourceAfterRead.Refresh();
            if (continuityAfterRead != continuityBefore
                || sourceAfterRead.Length != sourceBefore.Length
                || sourceAfterRead.LastWriteTimeUtc != sourceBefore.LastWriteTimeUtc
                || await HasSourceContinuityBreakAsync(
                    sourceAfterRead,
                    expectedCheckpoint,
                    cancellationToken))
            {
                return Fail();
            }

            _ingestor.ResetSourceState(path);
            var canonical = await IngestAsync(
                path,
                head.Lines[0],
                treatAsBaseline: true,
                "tail_snapshot",
                cancellationToken,
                captureMessageContent: false,
                persistTokenObservations: false,
                persistActivityObservations: false,
                persistSessionObservation: false);
            _ingestor.ResetTokenAnchor(path);
            if (canonical.Error is not null
                || !string.Equals(canonical.Kind, "session_meta", StringComparison.Ordinal))
            {
                return Fail();
            }

            var quarantinedConflicts =
                await _repository.GetQuarantinedSemanticConflictKeysAsync(
                    "codex",
                    cancellationToken);
            var tailOrdinalBase =
                expectedCheckpoint.NextTokenOrdinal.HasValue
                && expectedCheckpoint.NextTokenOrdinal.Value >= checkpointTail.Count
                && string.Equals(
                    expectedCheckpoint.TokenOrdinalContract,
                    CodexSemanticContract.TokenOrdinalContractId,
                    StringComparison.Ordinal)
                    ? expectedCheckpoint.NextTokenOrdinal.Value
                      - checkpointTail.Count
                    : (long?)null;
            for (var tailIndex = 0; tailIndex < checkpointTail.Count; tailIndex++)
            {
                var tailTokenLine = checkpointTail[tailIndex];
                var tailTokenOrdinal = tailOrdinalBase.HasValue
                    ? tailOrdinalBase.Value + tailIndex
                    : (long?)null;
                if (_ingestor.IsRecordedSemanticConflictLine(
                        path,
                        tailTokenLine,
                        tailTokenOrdinal,
                        quarantinedConflicts))
                {
                    continue;
                }

                var token = await IngestAsync(
                    path,
                    tailTokenLine,
                    treatAsBaseline: true,
                    "tail_snapshot",
                    cancellationToken,
                    captureMessageContent: false,
                    persistTokenObservations: false,
                    persistActivityObservations: false,
                    persistSessionObservation: false);
                if (token.Error is not null
                    || !string.Equals(token.Kind, "token_count", StringComparison.Ordinal))
                {
                    _ingestor.ResetTokenAnchor(path);
                }
            }

            anchorSeeded = _ingestor.HasTokenAnchor(path);
            _ingestor.MarkTrustedAppendBoundary(path);
        }

        var checkpointBeforeTail = await _repository.GetCheckpointAsync(
            path,
            cancellationToken);
        var continuityBeforeTail = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var sourceBeforeTail = new FileInfo(path);
        sourceBeforeTail.Refresh();
        if (checkpointBeforeTail != expectedCheckpoint
            || continuityBeforeTail != continuityBefore
            || sourceBeforeTail.Length != sourceBefore.Length
            || sourceBeforeTail.LastWriteTimeUtc != sourceBefore.LastWriteTimeUtc
            || await HasSourceContinuityBreakAsync(
                sourceBeforeTail,
                expectedCheckpoint,
                cancellationToken))
        {
            return Fail();
        }

        return anchorSeeded
            ? CheckpointAnchorSeedResult.AnchorSeeded
            : CheckpointAnchorSeedResult.BoundaryProvenWithoutAnchor;
    }

    private async Task<bool> TryResumeDeferredRootFromHistoryAsync(
        string path,
        CollectorCheckpoint expectedCollectorCheckpoint,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                expectedCollectorCheckpoint.PendingReason,
                DeferredColdReplayReason,
                StringComparison.Ordinal)
            || expectedCollectorCheckpoint.NextTokenOrdinal is not null
            || !string.Equals(
                expectedCollectorCheckpoint.TokenOrdinalContract,
                CodexSemanticContract.UntrustedTokenOrdinalContractId,
                StringComparison.Ordinal))
        {
            return false;
        }

        var history = await _repository.GetHistoryBackfillCheckpointAsync(
            path,
            cancellationToken);
        if (history is null
            || history.ByteOffset <= 0
            || !history.SequenceTrusted
            || history.PreviousTotal is null
            || history.ParseErrors != 0
            || history.SkippedOversizedLines != 0
            || history.NextTokenOrdinal is null
            || history.NextTokenOrdinal.Value < 0
            || history.NextTokenOrdinal.Value != history.TokenEvents
            || history.ExactSamples != history.TokenEvents
            || !await _repository.HasCanonicalRootSessionAsync(
                path,
                history.SessionId,
                cancellationToken)
            || !string.Equals(
                history.TokenOrdinalContract,
                CodexSemanticContract.TokenOrdinalContractId,
                StringComparison.Ordinal)
            || !string.Equals(
                history.State,
                "complete",
                StringComparison.Ordinal)
               && !string.Equals(
                   history.PendingReason,
                   "source_grew_after_complete",
                   StringComparison.Ordinal))
        {
            return false;
        }

        var file = new FileInfo(path);
        file.Refresh();
        if (!file.Exists || history.ByteOffset > file.Length)
        {
            return false;
        }

        var historyMarker = await _repository.GetSourceContinuityMarkerAsync(
            HistoryContinuityScope,
            path,
            cancellationToken);
        if (historyMarker is null
            || historyMarker.ByteOffset != history.ByteOffset
            || !SourceContinuityFingerprint.IsVersion2(historyMarker.Fingerprint))
        {
            return false;
        }

        var verification = await SourceContinuityFingerprint.VerifyAsync(
            CheckedSource(path),
            history.ByteOffset,
            historyMarker.Fingerprint,
            verifyAllBlocks: true,
            cancellationToken);
        if (!verification.IsMatch)
        {
            return false;
        }

        var fingerprints = await _repository.GetHistoryTokenFingerprintsAsync(
            path,
            cancellationToken);
        if (fingerprints.Count != history.TokenEvents
            || fingerprints.Count == 0
            || fingerprints[0].TokenOrdinal != 0
            || fingerprints[^1].TokenOrdinal != history.TokenEvents - 1
            || fingerprints.Where(
                    (fingerprint, index) => fingerprint.TokenOrdinal != index)
                .Any())
        {
            return false;
        }

        var lastFingerprint = fingerprints[^1];
        if (lastFingerprint.Total != history.PreviousTotal)
        {
            return false;
        }

        var head = await SharedJsonlReader.ReadCompleteLinesAsync(
            CheckedSource(path),
            0,
            checked((int)Math.Min(history.ByteOffset, MaximumJsonlLineBytes + 1L)),
            maxLineBytes: MaximumJsonlLineBytes,
            cancellationToken: cancellationToken);
        if (head.SkippedOversizedLines > 0
            || head.OversizedLineBoundaries.Count > 0
            || head.Lines.Count == 0
            || !TryValidateCanonicalSessionMetadata(path, head.Lines[0]))
        {
            return false;
        }

        _ingestor.ResetSourceState(path);
        var metadata = await IngestAsync(
            path,
            head.Lines[0],
            treatAsBaseline: true,
            "full_history",
            cancellationToken,
            captureMessageContent: false,
            persistTokenObservations: false,
            persistActivityObservations: false,
            persistSessionObservation: false);
        if (metadata.Error is not null
            || !string.Equals(metadata.Kind, "session_meta", StringComparison.Ordinal)
            || !string.Equals(metadata.SessionId, history.SessionId, StringComparison.OrdinalIgnoreCase)
            || !_ingestor.TrySeedTrustedRootTokenAnchor(
                path,
                history.SessionId,
                history.PreviousTotal,
                lastFingerprint.Last,
                lastFingerprint.ContextWindow))
        {
            _ingestor.DiscardUncommittedSourceState(path);
            return false;
        }

        var currentCollectorCheckpoint = await _repository.GetCheckpointAsync(
            path,
            cancellationToken);
        var currentCollectorMarker = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var currentHistory = await _repository.GetHistoryBackfillCheckpointAsync(
            path,
            cancellationToken);
        var currentHistoryMarker = await _repository.GetSourceContinuityMarkerAsync(
            HistoryContinuityScope,
            path,
            cancellationToken);
        file.Refresh();
        var finalVerification = await SourceContinuityFingerprint.VerifyAsync(
            CheckedSource(path),
            history.ByteOffset,
            historyMarker.Fingerprint,
            verifyAllBlocks: false,
            cancellationToken);
        if (currentCollectorCheckpoint != expectedCollectorCheckpoint
            || currentHistory != history
            || currentHistoryMarker != historyMarker
            || !finalVerification.IsMatch
            || history.ByteOffset > file.Length)
        {
            _ingestor.DiscardUncommittedSourceState(path);
            return false;
        }

        var resumedMarker = new SourceContinuityMarker(
            ContinuityScope,
            path,
            history.ByteOffset,
            historyMarker.Fingerprint,
            DateTimeOffset.UtcNow);
        var resumedCheckpoint = new CollectorCheckpoint(
            path,
            history.ByteOffset,
            file.Length,
            file.LastWriteTimeUtc,
            null,
            DateTimeOffset.UtcNow)
        {
            NextTokenOrdinal = history.NextTokenOrdinal,
            TokenOrdinalContract = CodexSemanticContract.TokenOrdinalContractId
        };
        await PublishCollectorStateAsync(
            expectedCollectorCheckpoint,
            currentCollectorMarker,
            resumedCheckpoint,
            resumedMarker,
            _ingestor.GetSessionSnapshot(path),
            cancellationToken);
        return true;
    }

    private async Task IndexSnapshotAsync(string path, CancellationToken cancellationToken)
    {
        await IndexSnapshotAsync(path, cancellationToken, lightweightColdIndex: false);
    }

    private async Task IndexSnapshotAsync(
        string path,
        CancellationToken cancellationToken,
        bool lightweightColdIndex,
        bool deferFullReplay = false,
        IReadOnlySet<string>? currentPages = null)
    {
        path = NormalizePath(path);
        var gate = GetPathGate(path);
        await gate.WaitAsync(cancellationToken);
        var sourcePin = _ingestor.PinSource(path);
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var file = new FileInfo(path);
            var checkpoint = await _repository.GetCheckpointAsync(path, cancellationToken);
            if (checkpoint is not null
                && string.Equals(
                    checkpoint.PendingReason,
                    SchemaV4MetadataReplayReason,
                    StringComparison.Ordinal))
            {
                var repaired = await RepairSchemaV4MetadataAsync(
                    path,
                    checkpoint,
                    cancellationToken);
                if (repaired)
                {
                    var current = new FileInfo(path);
                    current.Refresh();
                    if (current.Length > checkpoint.ByteOffset)
                    {
                        await TailFromCheckpointCoreAsync(path, cancellationToken);
                    }

                    MarkIndexed(path);
                }

                return;
            }

            if (checkpoint is not null
                && string.Equals(
                    checkpoint.PendingReason,
                    SchemaV4ReplayReason,
                    StringComparison.Ordinal)
                && checkpoint.ByteOffset == 0)
            {
                // The migration checkpoint itself is the proof request. Do not run
                // the bounded head/tail snapshot first: it reorders metadata and
                // destroys the child-local inherited-prefix boundary.
                _ingestor.ResetSourceState(path);
                await TailFromCheckpointCoreAsync(path, cancellationToken);
                MarkIndexed(path);

                return;
            }

            if (await CanReuseCompletedCheckpointAsync(
                    path, file, checkpoint, cancellationToken, currentPages))
            {
                _firstObservedBoundaries.TryRemove(path, out _);
                MarkIndexed(path);
                return;
            }

            long requestedBoundary;
            var continuityBreak = checkpoint is not null
                                  && await HasSourceContinuityBreakAsync(
                                      file,
                                      checkpoint,
                                      cancellationToken);
            if (checkpoint is not null
                && checkpoint.ByteOffset <= file.Length
                && !continuityBreak)
            {
                // On restart, seed in-memory cumulative state only from bytes that were
                // already checkpointed. Anything after this stable boundary stays exact.
                requestedBoundary = checkpoint.ByteOffset;
                _firstObservedBoundaries.TryRemove(path, out _);
            }
            else
            {
                if (checkpoint is not null)
                {
                    // A truncated/replaced file starts a new in-memory sequence.
                    _ingestor.ResetSourceState(path);
                    if (continuityBreak)
                    {
                        await WriteContinuityDiagnosticAsync();
                    }
                }

                requestedBoundary = _firstObservedBoundaries.TryRemove(path, out var observedBoundary)
                    ? Math.Min(observedBoundary, file.Length)
                    : file.Length;
            }

            await IndexSnapshotCoreAsync(
                path,
                requestedBoundary,
                cancellationToken,
                maximumTailBytes: lightweightColdIndex
                    ? _options.ColdMaximumTailBytes
                    : _options.MaximumTailBytes,
                captureMessageContent: !lightweightColdIndex || _options.CaptureColdMessageContent,
                trustTokenOrdinals: checkpoint is null
                    || (checkpoint.ByteOffset <= file.Length && !continuityBreak),
                deferFullReplay: deferFullReplay);
            if (!deferFullReplay)
            {
                await TailFromCheckpointCoreAsync(path, cancellationToken);
            }
        }
        catch
        {
            _ingestor.DiscardUncommittedSourceState(path);
            throw;
        }
        finally
        {
            sourcePin.Dispose();
            gate.Release();
        }
    }

    private async Task IndexSnapshotCoreAsync(
        string path,
        long requestedBoundary,
        CancellationToken cancellationToken,
        int? maximumTailBytes = null,
        bool captureMessageContent = true,
        bool trustTokenOrdinals = true,
        bool deferFullReplay = false)
    {
        var expectedCheckpoint = await _repository.GetCheckpointAsync(
            path,
            cancellationToken);
        var expectedMarker = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var boundedMaximumTailBytes = Math.Max(
            _options.InitialTailBytes,
            maximumTailBytes ?? _options.MaximumTailBytes);
        var boundary = await GetSnapshotBoundaryAsync(path, requestedBoundary, cancellationToken);
        var headBytes = checked((int)Math.Min(boundary.Offset, _options.HeadBytes));
        var headResult = headBytes == 0
            ? null
            : await SharedJsonlReader.ReadCompleteLinesAsync(
                CheckedSource(path),
                0,
                headBytes,
                cancellationToken: cancellationToken);
        var headRecords = headResult is null
            ? Array.Empty<PositionedJsonlLine>()
            : headResult.Lines
                .Select(
                    (line, index) => new PositionedJsonlLine(
                        line,
                        headResult.LineEndOffsets[index]))
                .ToArray();
        var tailRecords = await ReadTailRecordsForTokenAnchorAsync(
            path,
            boundary.Offset,
            boundedMaximumTailBytes,
            cancellationToken);

        var snapshotRecords = headRecords
            .Concat(tailRecords)
            .GroupBy(static record => record.EndOffset)
            .Select(static group => group.First())
            .OrderBy(static record => record.EndOffset)
            .ToArray();
        var ordinalScan = deferFullReplay
            ? new TokenOrdinalScan(
                Trusted: false,
                NextTokenOrdinal: 0,
                OrdinalsByEndOffset: new Dictionary<long, long>(),
                ContinuityFingerprint:
                    await SourceContinuityFingerprint
                        .ComputeLegacyVersion1ForCompatibilityAsync(
                            path,
                            boundary.Offset,
                            cancellationToken))
            : await ScanTokenOrdinalsAsync(
                path,
                boundary.Offset,
                snapshotRecords
                    .ToDictionary(
                        static record => record.EndOffset,
                        static record => record.Line),
                cancellationToken);
        var logicalOrdinalsTrusted =
            trustTokenOrdinals && ordinalScan.Trusted;
        var supplementalReceipt = false;
        var pendingTokenSamples = new List<TokenSample>();
        var pendingQuotaSamples = new List<QuotaSampleWrite>();
        var pendingToolObservations = new List<ToolObservation>();
        var pendingMessageObservations = new List<MessageObservation>();
        _ingestor.ResetSourceState(path);
        foreach (var record in snapshotRecords.Where(
                     static record => IsSessionMetadataLine(record.Line)))
        {
            await IngestAsync(
                path,
                record.Line,
                treatAsBaseline: true,
                "tail_snapshot",
                cancellationToken,
                captureMessageContent,
                persistSessionObservation: false);
        }

        foreach (var record in snapshotRecords)
        {
            var tokenOrdinal =
                logicalOrdinalsTrusted
                && IsTokenCountLine(record.Line)
                && ordinalScan.OrdinalsByEndOffset.TryGetValue(
                    record.EndOffset,
                    out var ordinal)
                    ? ordinal
                    : (long?)null;
            var ingestResult = await IngestAsync(
                path,
                record.Line,
                treatAsBaseline: true,
                "tail_snapshot",
                cancellationToken,
                captureMessageContent,
                persistSessionObservation: false,
                tokenOrdinal: tokenOrdinal,
                deferTokenPersistence: true);
            if (ingestResult.PendingTokenSample is not null)
            {
                pendingTokenSamples.Add(ingestResult.PendingTokenSample);
            }
            pendingQuotaSamples.AddRange(ingestResult.PendingQuotaSamples);
            supplementalReceipt |= ingestResult.HasSupplementalRateLimit;
            pendingToolObservations.AddRange(
                ingestResult.PendingToolObservations);
            pendingMessageObservations.AddRange(
                ingestResult.PendingMessageObservations);
        }

        var marker = await BuildVerifiedContinuityMarkerAsync(
            path,
            0,
            boundary.Offset,
            ordinalScan.ContinuityFingerprint,
            verifyAllBlocks: !deferFullReplay,
            cancellationToken);
        var file = new FileInfo(path);
        file.Refresh();
        var session = _ingestor.GetSessionSnapshot(path);
        await PublishCollectorStateAsync(
            expectedCheckpoint,
            expectedMarker,
            new CollectorCheckpoint(
                path,
                boundary.Offset,
                file.Length,
                file.LastWriteTimeUtc,
                deferFullReplay
                    ? DeferredColdReplayReason
                    : boundary.PendingReason,
                DateTimeOffset.UtcNow)
            {
                NextTokenOrdinal = logicalOrdinalsTrusted
                    ? ordinalScan.NextTokenOrdinal
                    : null,
                TokenOrdinalContract = logicalOrdinalsTrusted
                    ? CodexSemanticContract.TokenOrdinalContractId
                    : CodexSemanticContract.UntrustedTokenOrdinalContractId
            },
            marker,
            session,
            cancellationToken,
            pendingTokenSamples,
            pendingQuotaSamples,
            pendingToolObservations,
            pendingMessageObservations,
            supplementalReceipt);
        if (_indexedPaths.TryAdd(path, 0))
        {
            Interlocked.Increment(ref _indexedFiles);
            _totalFiles = Math.Max(_totalFiles, _indexedPaths.Count);
        }
    }

    private async Task WaitForColdIndexPermissionAsync(CancellationToken cancellationToken)
    {
        while (_options.CanRunColdIndex is not null
               && !_options.CanRunColdIndex())
        {
            await Task.Delay(
                Math.Max(100, _options.ColdIndexGatePollMilliseconds),
                cancellationToken);
        }
    }

    private async Task ProcessChangesAsync(CancellationToken cancellationToken)
    {
        var pending = new List<(string Path, PathChangeTracker Tracker)>();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count != 0 || await _changes.Reader.WaitToReadAsync(cancellationToken))
        {
            var (index, observedVersion) =
                await ClaimReadyChangeAsync(pending, roots, cancellationToken);
            var (path, tracker) = pending[index];
            var committed = false;
            var deferred = false;
            Exception? processingFailure = null;
            try
            {
                var result = await _runtimeMetrics.MeasureAsync(
                    "collector.changed_file",
                    () => ProcessChangedFileAsync(path, cancellationToken, appendOnly: index != 0));
                if (result.WaitForTurn)
                {
                    deferred = true;
                    continue;
                }
                committed = true;
                if (result.Degraded)
                {
                    await WriteDiagnosticAsync(
                        "degraded",
                        $"Live tail for {Path.GetFileName(path)} completed with a "
                        + "conservative rebase or missing durable token anchor.");
                }
                _sourcePathStatuses.RecordSuccess(
                    ContinuityScope,
                    path,
                    "read_content");
                var recovered = ResetPathRetry(tracker);
                if (result.DurableActivityAdvanced)
                {
                    _runtimeMetrics.MarkCodexActivity();
                    _repository.NotifyActiveSource(path);
                }
                if (result.Changed || recovered) DataChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException exception)
            {
                processingFailure = exception;
                throw;
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or Microsoft.Data.Sqlite.SqliteException)
            {
                processingFailure = exception;
                Interlocked.Increment(ref _parseErrors);
                _sourcePathStatuses.RecordFailure(
                    ContinuityScope,
                    path,
                    "read_content",
                    exception);
                SchedulePathRetry(path, tracker);
                await WriteDiagnosticSafelyAsync(
                    "degraded",
                    $"Live tail could not read {Path.GetFileName(path)}: "
                    + $"{exception.GetType().Name}. The source remains queued with "
                    + "bounded backoff.");
            }
            catch (Exception exception)
            {
                processingFailure = exception;
                Interlocked.Increment(ref _parseErrors);
                _sourcePathStatuses.RecordFailure(
                    ContinuityScope,
                    path,
                    "read_content",
                    exception);
                SchedulePathRetry(path, tracker);
                await WriteDiagnosticSafelyAsync(
                    "degraded",
                    "Live tail will retry after an unexpected failure: "
                    + exception.Message);
            }
            finally
            {
                if (deferred)
                {
                    // Nothing was published. Keep this exact place and all
                    // waiters, including any changes received during the check.
                    lock (tracker.Sync)
                    {
                        tracker.IsProcessing = false;
                        tracker.ProcessingVersion = 0;
                        tracker.HasPendingChange = true;
                        tracker.WaitForTurn = true;
                    }
                }
                else
                {
                    pending.RemoveAt(index);
                    CompletePathAttempt(tracker, observedVersion, committed, processingFailure);
                    Interlocked.Exchange(ref tracker.Scheduled, 0);
                    if (Volatile.Read(ref tracker.Version) != observedVersion)
                        SchedulePath(path, tracker);
                }
            }
        }
    }

    // Only the reader owns this small window. A path keeps Scheduled set from
    // its first notification to the end of its attempt, including time here.
    private async ValueTask<(int Index, long Version)> ClaimReadyChangeAsync(
        List<(string Path, PathChangeTracker Tracker)> pending,
        HashSet<string> roots,
        CancellationToken cancellationToken)
    {
        // Bound the work per wake even during a large directory move.
        const int lookAhead = 16;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            roots.Clear();
            var now = Environment.TickCount64;
            var delay = long.MaxValue;
            var flush = Volatile.Read(ref _flushWake).Task;
            for (var i = 0; i < lookAhead; i++)
            {
                if (i == pending.Count)
                {
                    if (!_changes.Reader.TryRead(out var queued)) break;
                    pending.Add((queued, _pathChanges.GetOrAdd(queued, static _ => new PathChangeTracker())));
                }

                var (path, tracker) = pending[i];
                // A new file might be a fork of an earlier one. Never cross an
                // unknown lineage or change the order of pages of one session.
                if (i > 0 && ((i == 1 && !IndependentRoot(pending[0].Path)) || !IndependentRoot(path)))
                    break;

                lock (tracker.Sync)
                {
                    if (i > 0 && tracker.WaitForTurn) break;
                    var remaining = tracker.FlushRequested || !tracker.HasPendingChange
                        ? 0
                        : CalculatePathDebounceDelayMilliseconds(
                            tracker.FirstChangeMilliseconds,
                            tracker.LastChangeMilliseconds,
                            now,
                            _options.ChangeDebounceMilliseconds,
                            _options.MaximumChangeDebounceMilliseconds);
                    if (remaining <= 0)
                    {
                        if (i > 0 && !tracker.FlushRequested && GetPathGate(path).CurrentCount == 0)
                            continue;
                        tracker.HasPendingChange = false;
                        tracker.FlushRequested = false;
                        tracker.WaitForTurn = false;
                        tracker.IsProcessing = true;
                        tracker.ProcessingVersion = tracker.Version;
                        return (i, tracker.Version);
                    }
                    delay = Math.Min(delay, remaining);
                }
            }

            // A foreground flush can target a later path while the head is
            // rescheduled. Capture the shared signal before checking readiness.
            await Task.WhenAny(Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken), flush);
        }

        bool IndependentRoot(string path) =>
            _indexedPaths.ContainsKey(path) &&
            _ingestor.EstablishedRootId(path) is { } id && roots.Add(id);
    }

    private static async Task WaitForPathCommitAsync(
        string path,
        PathChangeTracker tracker,
        long targetVersion,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            Task progressSignal;
            Exception? failure;
            lock (tracker.Sync)
            {
                if (tracker.CompletedVersion >= targetVersion)
                {
                    return;
                }

                failure = tracker.FailedVersion >= targetVersion
                    ? tracker.LastFailure
                    : null;
                if (failure is null)
                {
                    progressSignal = tracker.ProgressSignal.Task;
                }
                else
                {
                    progressSignal = Task.CompletedTask;
                }
            }

            if (failure is not null)
            {
                throw new IOException(
                    $"Foreground catch-up could not commit {Path.GetFileName(path)}.",
                    failure);
            }

            await progressSignal.WaitAsync(cancellationToken);
        }
    }

    private static void CompletePathAttempt(
        PathChangeTracker tracker,
        long observedVersion,
        bool committed,
        Exception? failure)
    {
        TaskCompletionSource progressSignal;
        lock (tracker.Sync)
        {
            tracker.IsProcessing = false;
            tracker.ProcessingVersion = 0;
            if (committed)
            {
                tracker.CompletedVersion = Math.Max(
                    tracker.CompletedVersion,
                    observedVersion);
                if (tracker.CompletedVersion >= tracker.FailedVersion)
                {
                    tracker.FailedVersion = 0;
                    tracker.LastFailure = null;
                }
            }
            else if (observedVersion > 0)
            {
                tracker.FailedVersion = Math.Max(
                    tracker.FailedVersion,
                    observedVersion);
                tracker.LastFailure = failure;
            }

            progressSignal = tracker.ProgressSignal;
            tracker.ProgressSignal = NewPathSignal();
        }

        progressSignal.TrySetResult();
    }

    private static TaskCompletionSource NewPathSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static long CalculatePathDebounceDelayMilliseconds(
        long firstChangeMilliseconds,
        long lastChangeMilliseconds,
        long nowMilliseconds,
        int quietMilliseconds,
        int maximumMilliseconds)
    {
        var quietDue =
            lastChangeMilliseconds + Math.Max(0, quietMilliseconds);
        var maximumDue =
            firstChangeMilliseconds + Math.Max(0, maximumMilliseconds);
        return Math.Min(quietDue, maximumDue) - nowMilliseconds;
    }

    private async Task<ChangedFileResult> ProcessChangedFileAsync(
        string path,
        CancellationToken cancellationToken,
        bool appendOnly = false)
    {
        path = NormalizePath(path);
        var gate = GetPathGate(path);
        if (appendOnly)
        {
            if (!gate.Wait(0)) return ChangedFileResult.Deferred;
        }
        else await gate.WaitAsync(cancellationToken);
        var sourcePin = _ingestor.PinSource(path);
        try
        {
            var degraded = false;
            string? degradationMessage = null;
            if (!File.Exists(path))
            {
                return new ChangedFileResult(false, false);
            }

            var checkpoint = await _repository.GetCheckpointAsync(path, cancellationToken);
            // A familiar filename can now contain a child of a queued parent.
            // Only a verified append may bypass an earlier notification.
            if (appendOnly && (checkpoint is not { ByteOffset: > 0, PendingReason: null or "incomplete_tail" }
                || _ingestor.EstablishedRootId(path) is null))
                return ChangedFileResult.Deferred;

            var wasUncheckpointed = checkpoint is null;
            VerifiedTail? verifiedTail = null;
            PreparedLiveAppend? preparedLiveAppend = null;
            try
            {
            if (checkpoint is not null
                && string.Equals(
                    checkpoint.PendingReason,
                    SchemaV4MetadataReplayReason,
                    StringComparison.Ordinal))
            {
                var repaired = await RepairSchemaV4MetadataAsync(
                    path,
                    checkpoint,
                    cancellationToken);
                if (repaired)
                {
                    var current = new FileInfo(path);
                    current.Refresh();
                    if (current.Length > checkpoint.ByteOffset)
                    {
                        var activityAdvanced = await TailFromCheckpointCoreAsync(
                            path,
                            cancellationToken);
                        MarkIndexed(path);
                        return new ChangedFileResult(false, activityAdvanced == TailResult.Advanced);
                    }

                    MarkIndexed(path);
                }

                return new ChangedFileResult(!repaired, false);
            }

            if (checkpoint is null)
            {
                var file = new FileInfo(path);
                var requestedBoundary = _firstObservedBoundaries.TryRemove(path, out var observedBoundary)
                    ? Math.Min(observedBoundary, file.Length)
                    : file.Length;
                await IndexSnapshotCoreAsync(path, requestedBoundary, cancellationToken);
            }
            else
            {
                var marker = await _repository.GetSourceContinuityMarkerAsync(ContinuityScope, path, cancellationToken);
                var file = new FileInfo(path);
                var continuityBroken = SourceShrank(file.Length, checkpoint);
                PreparedLiveAppend? candidatePrepared = null;
                if (!continuityBroken)
                {
                    if (CanUseLiveAppendFastPath(checkpoint, marker, file))
                    {
                        (continuityBroken, candidatePrepared) = await TryPrepareLiveAppendAsync(
                            path, checkpoint, marker!, cancellationToken);
                    }
                    else
                    {
                        continuityBroken = await HasSourceContinuityBreakAsync(
                            file, checkpoint, cancellationToken, marker);
                    }
                }

                if (continuityBroken)
                {
                    if (candidatePrepared is not null) await candidatePrepared.DisposeAsync();
                    _verifiedPrefixes.Forget(path);
                    if (appendOnly) return ChangedFileResult.Deferred;
                    var requestedBoundary = _firstObservedBoundaries.TryRemove(
                        path,
                        out var observedBoundary)
                        ? Math.Min(observedBoundary, file.Length)
                        : file.Length;
                    _ingestor.ResetSourceState(path);
                    await WriteContinuityDiagnosticAsync();
                    await IndexSnapshotCoreAsync(
                        path,
                        requestedBoundary,
                        cancellationToken,
                        trustTokenOrdinals: false);
                    degraded = true;
                    degradationMessage =
                        $"Source continuity changed for {Path.GetFileName(path)}; "
                        + "the current generation was conservatively rebased.";
                }
                else
                {
                    if (checkpoint.PendingReason is null
                        && checkpoint.ByteOffset > 0
                        && file.Length > checkpoint.ByteOffset
                        && _ingestor.GetSessionSnapshot(path) is null)
                    {
                        if (candidatePrepared is not null)
                        {
                            await candidatePrepared.DisposeAsync();
                            candidatePrepared = null;
                        }

                        if (appendOnly) return ChangedFileResult.Deferred;
                        // Completed, unchanged sources are reused on startup without
                        // allocating their head/tail snapshots. Seed the prior token
                        // anchor only when that source first appends, then continue
                        // exact accounting from the durable checkpoint boundary.
                        var seedResult = await TrySeedTokenAnchorAtCheckpointAsync(
                            path,
                            checkpoint,
                            cancellationToken);
                        if (seedResult == CheckpointAnchorSeedResult.Failed)
                        {
                            _ingestor.ResetSourceState(path);
                            var rebaseBoundary = new FileInfo(path).Length;
                            await IndexSnapshotCoreAsync(
                                path,
                                rebaseBoundary,
                                cancellationToken,
                                captureMessageContent: _captureMessageContent);
                            // Do not retain an in-memory anchor from a rebase whose
                            // old checkpoint tail could not be proven. The next append
                            // must seed again from the newly durable boundary.
                            _ingestor.ResetSourceState(path);
                            await WriteDiagnosticAsync(
                                "degraded",
                                $"The durable token anchor for {Path.GetFileName(path)} "
                                + "could not be re-proven within the bounded checkpoint "
                                + "tail; the current suffix was conservatively rebased.");
                            return new ChangedFileResult(true, false);
                        }

                        if (seedResult
                            == CheckpointAnchorSeedResult.BoundaryProvenWithoutAnchor)
                        {
                            degraded = true;
                            degradationMessage =
                                $"The checkpoint boundary for {Path.GetFileName(path)} "
                                + "was verified, but its durable token anchor could not "
                                + "be re-proven within the bounded tail; the first new "
                                + "token was treated as a baseline and later tokens "
                                + "remain exact.";
                        }
                    }
                    else if (marker is not null && checkpoint.PendingReason is null or "incomplete_tail")
                    {
                        // No replay, anchor seeding or other asynchronous work
                        // separates this check from the following tail read.
                        preparedLiveAppend = candidatePrepared;
                        verifiedTail = new(
                            checkpoint,
                            marker,
                            candidatePrepared?.ObservedLength ?? file.Length,
                            candidatePrepared?.ObservedLastWriteUtc ?? file.LastWriteTimeUtc,
                            candidatePrepared);
                    }
                    else if (candidatePrepared is not null)
                    {
                        await candidatePrepared.DisposeAsync();
                    }

                    if (!appendOnly) _firstObservedBoundaries.TryRemove(path, out _);
                }
            }

            var tail = await TailFromCheckpointCoreAsync(path, cancellationToken, verifiedTail, appendOnly);
            if (tail == TailResult.Deferred) return ChangedFileResult.Deferred;
            var durableActivityAdvanced = tail == TailResult.Advanced;
            var indexedCheckpoint = await _repository.GetCheckpointAsync(
                path,
                cancellationToken);
            if (indexedCheckpoint is not null
                && indexedCheckpoint.PendingReason is not (
                    SchemaV4ReplayReason or SchemaV4MetadataReplayReason))
            {
                MarkIndexed(path);
            }

            if (wasUncheckpointed
                && indexedCheckpoint?.ByteOffset > 0
                && _ingestor.GetSessionSnapshot(path) is not null)
            {
                durableActivityAdvanced = true;
            }

            if (degradationMessage is not null)
            {
                await WriteDiagnosticAsync("degraded", degradationMessage);
            }

            return new ChangedFileResult(degraded, durableActivityAdvanced,
                Changed: verifiedTail is null || degraded || durableActivityAdvanced || checkpoint != indexedCheckpoint);
            }
            finally
            {
                if (preparedLiveAppend is not null)
                {
                    await preparedLiveAppend.DisposeAsync();
                }
            }
        }
        catch
        {
            _ingestor.DiscardUncommittedSourceState(path);
            throw;
        }
        finally
        {
            sourcePin.Dispose();
            gate.Release();
        }
    }

    private async Task<TailResult> TailFromCheckpointCoreAsync(
        string path,
        CancellationToken cancellationToken,
        VerifiedTail? verified = null,
        bool appendOnly = false)
    {
        var sourceAtTailStart = new FileInfo(path);
        sourceAtTailStart.Refresh();
        if (verified is not null && (sourceAtTailStart.Length != verified.Length
            || sourceAtTailStart.LastWriteTimeUtc != verified.LastWriteUtc))
        {
            if (verified.Prepared is not null)
            {
                await verified.Prepared.DisposeAsync();
            }

            verified = null;
        }
        if (appendOnly && verified is null) return TailResult.Deferred;
        if (appendOnly) _firstObservedBoundaries.TryRemove(path, out _);
        var checkpoint = verified?.Checkpoint ?? await _repository.GetCheckpointAsync(path, cancellationToken);
        if (checkpoint is null)
        {
            return TailResult.Unchanged;
        }

        var durableCheckpoint = checkpoint;
        var durableMarker = verified?.Marker ?? await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var capturedContinuityFingerprint = durableMarker?.Fingerprint;
        var deferredColdReplay = string.Equals(
            checkpoint.PendingReason,
            DeferredColdReplayReason,
            StringComparison.Ordinal);
        if (string.Equals(
                checkpoint.PendingReason,
                SchemaV4MetadataReplayReason,
                StringComparison.Ordinal))
        {
            await WriteMetadataReplayDiagnosticAsync(
                "degraded",
                $"Schema v4 metadata repair is still pending for {Path.GetFileName(path)}; "
                + "live tail was withheld to preserve the existing exact-token boundary.",
                0,
                1);
            return TailResult.Unchanged;
        }

        PreparedLiveAppend? localPrepared = null;
        try
        {
        if (verified is null) sourceAtTailStart.Refresh();
        var tailContinuityBroken = SourceShrank(sourceAtTailStart.Length, checkpoint);
        if (!tailContinuityBroken && verified is null)
        {
            if (!deferredColdReplay && CanUseLiveAppendFastPath(checkpoint, durableMarker, sourceAtTailStart))
            {
                (tailContinuityBroken, localPrepared) = await TryPrepareLiveAppendAsync(
                    path, checkpoint, durableMarker!, cancellationToken);
            }
            else
            {
                tailContinuityBroken = await HasSourceContinuityBreakAsync(
                    sourceAtTailStart, checkpoint, cancellationToken, durableMarker);
            }
        }

        if (tailContinuityBroken)
        {
            if (localPrepared is not null)
            {
                await localPrepared.DisposeAsync();
                localPrepared = null;
            }

            _verifiedPrefixes.Forget(path);
            _ingestor.ResetSourceState(path);
            await WriteContinuityDiagnosticAsync();
            await IndexSnapshotCoreAsync(
                path,
                sourceAtTailStart.Length,
                cancellationToken,
                trustTokenOrdinals: false);
            return TailResult.Unchanged;
        }

        var schemaV4ReplayFromStart =
            checkpoint.ByteOffset == 0
            && string.Equals(
                checkpoint.PendingReason,
                SchemaV4ReplayReason,
                StringComparison.Ordinal);
        if (schemaV4ReplayFromStart)
        {
            // A previous attempt may have been interrupted after populating only
            // part of the in-memory state. Rebuild the proof from byte zero.
            _ingestor.ResetSourceState(path);
        }

        var offset = checkpoint.ByteOffset;
        var sequentialReplayProof = schemaV4ReplayFromStart;
        long? nextTokenOrdinal = schemaV4ReplayFromStart
            ? 0
            : checkpoint.NextTokenOrdinal;
        var leadingOversizedLineIsNonToken = string.Equals(
            checkpoint.PendingReason,
            OversizedNonTokenLineReason,
            StringComparison.Ordinal);
        var discardLeadingOversizedLine =
            leadingOversizedLineIsNonToken
            || string.Equals(checkpoint.PendingReason, "oversized_line", StringComparison.Ordinal);
        var replayPendingTokenSamples = schemaV4ReplayFromStart
            ? new List<TokenSample>()
            : null;
        var replayPendingQuotaSamples = schemaV4ReplayFromStart
            ? new List<QuotaSampleWrite>()
            : null;
        var replayPendingToolObservations = schemaV4ReplayFromStart
            ? new List<ToolObservation>()
            : null;
        var replayPendingMessageObservations = schemaV4ReplayFromStart
            ? new List<MessageObservation>()
            : null;
        var forkBootstrapBecamePartial = false;
        var forceNextTokenBaseline = false;
        var durableActivityAdvanced = false;
        var supplementalReceipt = false;
        while (true)
        {
            var previousOffset = offset;
            var verifyAllContinuityBlocks =
                !deferredColdReplay
                && (schemaV4ReplayFromStart
                    || SourceContinuityFingerprint.RequiresFullPostReadVerification(
                        previousOffset,
                        capturedContinuityFingerprint));
            var batchSessionStateChanged = false;
            var activePrepared = verified?.Prepared ?? localPrepared;
            if (verified?.Prepared is not null)
            {
                verified = verified with { Prepared = null };
            }
            localPrepared = null;

            JsonlReadResult result;
            PostReadContinuityProof? postReadProof = null;
            if (activePrepared is not null
                && !deferredColdReplay
                && !schemaV4ReplayFromStart
                && previousOffset == durableCheckpoint.ByteOffset)
            {
                try
                {
                    result = await SharedJsonlReader.ReadCompleteLinesAsync(
                        activePrepared.Stream,
                        offset,
                        _options.IncrementalReadBytes,
                        maxLineBytes: MaximumJsonlLineBytes,
                        discardLeadingOversizedLine: discardLeadingOversizedLine,
                        cancellationToken: cancellationToken,
                        captureContinuityProof: true,
                        previousContinuityFingerprint: capturedContinuityFingerprint,
                        leadingOversizedLineIsNonToken: leadingOversizedLineIsNonToken,
                        existingCapture: activePrepared.Capture,
                        trackPostReadWitness: true);
                    if (result.TailWitness is not null)
                    {
                        postReadProof = new PostReadContinuityProof(
                            activePrepared.Identity,
                            activePrepared.GenerationBefore,
                            result.TailWitness,
                            result.AppendedWitness,
                            activePrepared.FullProofAt);
                    }
                }
                finally
                {
                    // Close the handle before ingestion, test hooks or SQLite publication.
                    await activePrepared.DisposeAsync();
                }
            }
            else
            {
                if (activePrepared is not null)
                {
                    await activePrepared.DisposeAsync();
                }

                if (!deferredColdReplay
                    && !schemaV4ReplayFromStart
                    && previousOffset > 0
                    && SourceContinuityFingerprint.IsVersion2(capturedContinuityFingerprint))
                {
                    await using var readStream = SharedJsonlReader.OpenShared(CheckedSource(path));
                    var readHandle = readStream.SafeFileHandle;
                    var readIdentity = ActivePrefixRead.ReadIdentity(readHandle);
                    result = await SharedJsonlReader.ReadCompleteLinesAsync(
                        readStream,
                        offset,
                        _options.IncrementalReadBytes,
                        maxLineBytes: MaximumJsonlLineBytes,
                        discardLeadingOversizedLine: discardLeadingOversizedLine,
                        cancellationToken: cancellationToken,
                        captureContinuityProof: true,
                        previousContinuityFingerprint: capturedContinuityFingerprint,
                        leadingOversizedLineIsNonToken: leadingOversizedLineIsNonToken,
                        trackPostReadWitness: true);
                    if (result.TailWitness is not null)
                    {
                        postReadProof = new PostReadContinuityProof(
                            readIdentity,
                            // No prepared first-block check for this batch. Require it at publication.
                            GenerationBefore: null,
                            result.TailWitness,
                            result.AppendedWitness,
                            FullProofAt: null);
                    }
                }
                else
                {
                    result = await SharedJsonlReader.ReadCompleteLinesAsync(
                        CheckedSource(path),
                        offset,
                        _options.IncrementalReadBytes,
                        maxLineBytes: MaximumJsonlLineBytes,
                        discardLeadingOversizedLine: discardLeadingOversizedLine,
                        cancellationToken: cancellationToken,
                        captureContinuityProof: !deferredColdReplay,
                        previousContinuityFingerprint: deferredColdReplay
                            ? null
                            : capturedContinuityFingerprint,
                        leadingOversizedLineIsNonToken: leadingOversizedLineIsNonToken);
                }
            }
            // A skipped compaction record cannot carry token usage, so only a
            // possibly token-bearing oversized record breaks the ordinal chain.
            var discardingTokenAmbiguousLine =
                result.IsDiscardingOversizedLine
                && !result.IsDiscardingNonTokenOversizedLine;
            capturedContinuityFingerprint = deferredColdReplay
                ? await SourceContinuityFingerprint
                    .ComputeLegacyVersion1ForCompatibilityAsync(
                        path,
                        result.NextOffset,
                        cancellationToken)
                : result.ContinuityFingerprint
                    ?? throw new IOException(
                        "The live JSONL read did not produce a continuity proof.");
            Interlocked.Add(ref _skippedOversizedLines, result.SkippedOversizedLines);
            var pendingTokenSamples =
                replayPendingTokenSamples ?? new List<TokenSample>();
            var pendingQuotaSamples =
                replayPendingQuotaSamples ?? new List<QuotaSampleWrite>();
            var pendingToolObservations =
                replayPendingToolObservations ?? new List<ToolObservation>();
            var pendingMessageObservations =
                replayPendingMessageObservations ?? new List<MessageObservation>();

            if (!schemaV4ReplayFromStart)
            {
                foreach (var line in result.Lines.Where(IsSessionMetadataLine))
                {
                    var metadataResult = await IngestAsync(
                        path,
                        line,
                        treatAsBaseline: true,
                        "tail_snapshot",
                        cancellationToken,
                        persistSessionObservation: false);
                    batchSessionStateChanged |=
                        metadataResult.Relevant && metadataResult.Error is null;
                }
            }

            for (var lineIndex = 0; lineIndex < result.Lines.Count; lineIndex++)
            {
                var tokenEnvelope = CodexTokenEnvelopeClassifier.Classify(
                    result.Lines[lineIndex]);
                if (schemaV4ReplayFromStart
                    && result.OversizedLineBoundaries.Contains(lineIndex))
                {
                    sequentialReplayProof = false;
                }
                if (result.OversizedLineBoundaries.Contains(lineIndex))
                {
                    nextTokenOrdinal = null;
                }

                if (tokenEnvelope
                    == CodexTokenEnvelopeClassification.Unclassifiable)
                {
                    nextTokenOrdinal = null;
                    if (schemaV4ReplayFromStart && sequentialReplayProof)
                    {
                        sequentialReplayProof = false;
                        Interlocked.Increment(ref _parseErrors);
                    }
                }

                long? tokenOrdinal = null;
                if (tokenEnvelope == CodexTokenEnvelopeClassification.Token
                    && nextTokenOrdinal.HasValue)
                {
                    tokenOrdinal = nextTokenOrdinal.Value;
                    nextTokenOrdinal++;
                }

                var ingestResult = await IngestAsync(
                    path,
                    result.Lines[lineIndex],
                    treatAsBaseline:
                        tokenOrdinal is null || forceNextTokenBaseline,
                    "live_exact",
                    cancellationToken,
                    fullSequentialReplayFromStart: sequentialReplayProof,
                    persistSessionObservation: false,
                    tokenOrdinal: tokenOrdinal,
                    deferTokenPersistence: true);
                if (ingestResult.PendingTokenSample is not null)
                {
                    pendingTokenSamples.Add(ingestResult.PendingTokenSample);
                }
                pendingQuotaSamples.AddRange(ingestResult.PendingQuotaSamples);
                supplementalReceipt |= ingestResult.HasSupplementalRateLimit;
                pendingToolObservations.AddRange(
                    ingestResult.PendingToolObservations);
                pendingMessageObservations.AddRange(
                    ingestResult.PendingMessageObservations);
                if (tokenEnvelope == CodexTokenEnvelopeClassification.Token)
                {
                    forceNextTokenBaseline =
                        ingestResult.Error is not null
                        || !string.Equals(
                            ingestResult.Kind,
                            "token_count",
                            StringComparison.Ordinal);
                    if (forceNextTokenBaseline)
                    {
                        // A recognized token envelope whose accounting payload
                        // cannot be validated is a durable gap in the cumulative
                        // sequence. Forget the prior anchor so the next valid token
                        // remains a baseline even when it arrives in a later batch.
                        _ingestor.ResetTokenAnchor(path);
                    }
                }
                batchSessionStateChanged |=
                    !schemaV4ReplayFromStart
                    && ingestResult.Relevant
                    && ingestResult.Error is null;
                if (schemaV4ReplayFromStart && ingestResult.Error is not null)
                {
                    sequentialReplayProof = false;
                }
            }

            if (schemaV4ReplayFromStart
                && (discardingTokenAmbiguousLine
                    || result.OversizedLineBoundaries.Contains(result.Lines.Count)))
            {
                sequentialReplayProof = false;
            }
            if (discardingTokenAmbiguousLine
                || result.OversizedLineBoundaries.Contains(result.Lines.Count))
            {
                nextTokenOrdinal = null;
            }

            offset = result.NextOffset;
            discardLeadingOversizedLine = result.IsDiscardingOversizedLine;
            leadingOversizedLineIsNonToken =
                result.IsDiscardingNonTokenOversizedLine;
            var replayCompleted = schemaV4ReplayFromStart
                                  && offset >= result.FileLength
                                  && !result.HasIncompleteTail
                                  && !result.IsDiscardingOversizedLine;
            if (schemaV4ReplayFromStart && !replayCompleted)
            {
                // A replay is evidence only after every byte through a complete EOF
                // has been processed in order. Keep all derived observations in
                // memory and leave every durable observation and source boundary
                // intact.
                if (offset >= result.FileLength || offset <= previousOffset)
                {
                    return TailResult.Unchanged;
                }

                continue;
            }

            var persistedOffset = schemaV4ReplayFromStart && !replayCompleted
                ? 0
                : offset;
            var persistedNextTokenOrdinal =
                schemaV4ReplayFromStart && !replayCompleted
                    ? 0
                    : nextTokenOrdinal;
            var pendingReason = schemaV4ReplayFromStart && !replayCompleted
                ? SchemaV4ReplayReason
                : result.IsDiscardingOversizedLine
                    ? result.IsDiscardingNonTokenOversizedLine
                        ? OversizedNonTokenLineReason
                        : "oversized_line"
                    : result.HasIncompleteTail
                        ? "incomplete_tail"
                        : string.Equals(
                            durableCheckpoint.PendingReason,
                            DeferredColdReplayReason,
                            StringComparison.Ordinal)
                            ? DeferredColdReplayReason
                            : null;
            var finishesCurrentFile =
                offset >= result.FileLength || offset <= previousOffset;
            if (finishesCurrentFile
                && await _ingestor.CompleteForkBootstrapAsync(
                    path,
                    cancellationToken,
                    persistSessionObservation: false))
            {
                forkBootstrapBecamePartial = true;
                batchSessionStateChanged = true;
            }

            var marker = await BuildVerifiedContinuityMarkerAsync(
                path,
                previousOffset,
                persistedOffset,
                capturedContinuityFingerprint,
                verifyAllContinuityBlocks,
                cancellationToken,
                postReadProof);
            var info = new FileInfo(path);
            info.Refresh();
            var session = batchSessionStateChanged || schemaV4ReplayFromStart
                ? _ingestor.GetSessionSnapshot(path)
                : null;
            var nextCheckpoint = new CollectorCheckpoint(
                path,
                persistedOffset,
                result.FileLength,
                info.LastWriteTimeUtc,
                pendingReason,
                DateTimeOffset.UtcNow)
            {
                NextTokenOrdinal = persistedNextTokenOrdinal,
                TokenOrdinalContract = persistedNextTokenOrdinal.HasValue
                    ? CodexSemanticContract.TokenOrdinalContractId
                    : CodexSemanticContract.UntrustedTokenOrdinalContractId
            };
            // Only an unchanged, empty retry can skip publication. A changed
            // checkpoint, fork settlement or receipt always goes through CAS.
            bool unchanged = finishesCurrentFile && offset == previousOffset && !schemaV4ReplayFromStart
                && !supplementalReceipt && session is null
                && pendingTokenSamples.Count == 0 && pendingQuotaSamples.Count == 0
                && pendingToolObservations.Count == 0 && pendingMessageObservations.Count == 0
                && durableMarker is not null
                && (nextCheckpoint with { UpdatedAt = durableCheckpoint.UpdatedAt }) == durableCheckpoint
                && (marker with { UpdatedAt = durableMarker.UpdatedAt }) == durableMarker;
            if (unchanged)
            {
                using var skip = _runtimeMetrics.Measure("collector.tail.unchanged");
                break;
            }
            await PublishCollectorStateAsync(
                durableCheckpoint,
                durableMarker,
                nextCheckpoint,
                marker,
                session,
                cancellationToken,
                pendingTokenSamples,
                pendingQuotaSamples,
                pendingToolObservations,
                pendingMessageObservations,
                supplementalReceipt);
            supplementalReceipt = false;
            if (!schemaV4ReplayFromStart
                && batchSessionStateChanged
                && persistedOffset > previousOffset)
            {
                durableActivityAdvanced = true;
            }
            durableCheckpoint = nextCheckpoint;
            durableMarker = marker;

            if (finishesCurrentFile)
            {
                break;
            }
        }

        if (forkBootstrapBecamePartial)
        {
            await WriteForkLineageDiagnosticAsync(
                "partial",
                "A fork bootstrap could not be matched to a trusted parent anchor; "
                + "the stable initial tail was rebased as partial baseline data.");
        }

        await WriteLiveTailDiagnosticIfDueAsync();
        return durableActivityAdvanced ? TailResult.Advanced : TailResult.Unchanged;
        }
        finally
        {
            if (localPrepared is not null)
            {
                await localPrepared.DisposeAsync();
            }
        }
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _reconciliationGate.WaitAsync(cancellationToken);
        try
        {
            var stopwatch = new Stopwatch();
            var scanned = 0;
            var reconciled = 0;
            var slices = 0;
            var sourceScan = _sourceTreeScanner.Scan(
                _options.SessionsRoot,
                "*.jsonl",
                ContinuityScope,
                cancellationToken);
            var sourceFailures = sourceScan.Failures;
            var conservativeSources = 0;

            var paths = sourceScan.Files
                .Select(static file => NormalizePath(file.FullName))
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await RefreshSessionSourceLifecycleAsync(
                paths,
                sourceScan.Failures == 0,
                cancellationToken);
            var checkpoints = await _repository.GetCollectorCheckpointsAsync(
                cancellationToken);
            var startIndex = 0;
            if (_reconciliationCursor is not null)
            {
                var cursorIndex = Array.FindIndex(
                    paths,
                    path => string.Equals(path, _reconciliationCursor, StringComparison.OrdinalIgnoreCase));
                if (cursorIndex >= 0)
                {
                    startIndex = (cursorIndex + 1) % Math.Max(1, paths.Length);
                }
            }

            while (scanned < paths.Length)
            {
                slices++;
                var sliceScanned = 0;
                stopwatch.Restart();
                while (scanned < paths.Length
                       && sliceScanned < Math.Max(1, _options.ReconciliationFileLimit))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (sliceScanned > 0
                        && stopwatch.ElapsedMilliseconds
                        >= Math.Max(1, _options.ReconciliationTimeBudgetMilliseconds))
                    {
                        break;
                    }

                    var normalizedPath = paths[(startIndex + scanned) % paths.Length];
                    scanned++;
                    sliceScanned++;
                    try
                    {
                        var info = new FileInfo(normalizedPath);
                        info.Refresh();
                        checkpoints.TryGetValue(
                            normalizedPath,
                            out var checkpoint);
                        var changed = checkpoint is null
                                      || checkpoint.ByteOffset < info.Length
                                      || checkpoint.FileLength != info.Length
                                      || checkpoint.LastWriteAt.UtcDateTime
                                         != info.LastWriteTimeUtc;
                        if (!changed)
                        {
                            continue;
                        }

                        RememberForegroundCandidate(normalizedPath);

                        if (checkpoint is null)
                        {
                            _firstObservedBoundaries.TryAdd(normalizedPath, info.Length);
                        }

                        var result = await _runtimeMetrics.MeasureAsync(
                            "collector.reconciled_file",
                            () => ProcessChangedFileAsync(
                                normalizedPath,
                                cancellationToken));
                        if (result.Degraded)
                        {
                            conservativeSources++;
                        }

                        _sourcePathStatuses.RecordSuccess(
                            ContinuityScope,
                            normalizedPath,
                            "read_content");
                        if (checkpoint is null)
                        {
                            info.Refresh();
                        }
                        if (result.DurableActivityAdvanced
                            && (checkpoint is not null
                                || IsRecentReconciledSource(info)))
                        {
                            _runtimeMetrics.MarkCodexActivity();
                            _repository.NotifyActiveSource(normalizedPath);
                        }
                        reconciled++;
                    }
                    catch (Exception exception) when (
                        exception is IOException or UnauthorizedAccessException)
                    {
                        sourceFailures++;
                        Interlocked.Increment(ref _parseErrors);
                        _sourcePathStatuses.RecordFailure(
                            ContinuityScope,
                            normalizedPath,
                            "read_content",
                            exception);
                    }
                    finally
                    {
                        _reconciliationCursor = normalizedPath;
                    }
                }

                if (scanned < paths.Length)
                {
                    await Task.Delay(
                        Math.Max(50, _options.ChangeDebounceMilliseconds),
                        cancellationToken);
                }
            }

            var currentPaths = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var indexedPath in _indexedPaths.Keys)
            {
                if (!currentPaths.Contains(indexedPath))
                {
                    ReleaseDeletedSourceState(indexedPath);
                }
            }

            Interlocked.Exchange(ref _indexedFiles, _indexedPaths.Count);
            Interlocked.Exchange(ref _totalFiles, paths.Length);
            var watcherUnavailable =
                _options.EnableFileSystemWatcher && !HasActiveWatcher();
            var degraded =
                sourceFailures > 0 || conservativeSources > 0 || watcherUnavailable;
            await WriteDiagnosticAsync(
                degraded ? "degraded" : "healthy",
                degraded
                    ? $"Watcher reconciliation completed with {sourceFailures} "
                      + "unreadable source(s) and "
                      + $"{conservativeSources} conservative rebase(s) where a "
                      + "durable token anchor could not be re-proven: "
                      + $"{reconciled}/{scanned} changed/scanned files."
                      + (watcherUnavailable
                          ? " The file watcher remains unavailable; bounded polling "
                            + "and recovery retries remain active."
                          : string.Empty)
                    : $"Watcher reconciliation completed in {slices} bounded slice(s): "
                      + $"{reconciled}/{scanned} changed/scanned files.");
            DataChanged?.Invoke(this, EventArgs.Empty);
            if (sourceFailures > 0)
            {
                ScheduleReconciliationRetry();
            }
        }
        finally
        {
            _reconciliationGate.Release();
        }
    }

    private async Task<IngestResult> IngestAsync(
        string path,
        string line,
        bool treatAsBaseline,
        string coverage,
        CancellationToken cancellationToken,
        bool captureMessageContent = true,
        bool fullSequentialReplayFromStart = false,
        bool persistTokenObservations = true,
        bool persistActivityObservations = true,
        bool persistSessionObservation = true,
        long? tokenOrdinal = null,
        bool deferTokenPersistence = false)
    {
        var result = await _ingestor.IngestCodexLineAsync(
            path,
            line,
            captureMessageContent && _captureMessageContent,
            treatAsBaseline,
            coverage,
            cancellationToken,
            fullSequentialReplayFromStart,
            persistTokenObservations,
            persistActivityObservations,
            persistSessionObservation,
            tokenOrdinal,
            deferTokenPersistence);
        if (result.Relevant)
        {
            Interlocked.Increment(ref _parsedEvents);
        }

        if (result.Error is not null)
        {
            Interlocked.Increment(ref _parseErrors);
            if (string.Equals(result.ErrorCode, "codex_schema_drift", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _degradingCompatibilityAnomalies);
                await WriteCompatibilityDiagnosticAsync(
                    "degraded",
                    $"Unsupported token_count shape at {result.ErrorFieldPath ?? "unknown field"}; "
                    + "the last trusted sample was retained.");
            }
        }

        var lineageWarnings = result.CompatibilityWarnings
            .Where(IsForkLineageWarning)
            .ToArray();
        if (lineageWarnings.Length > 0)
        {
            await WriteForkLineageDiagnosticAsync(
                "partial",
                $"Conservatively retained partial usage for {lineageWarnings.Length} "
                + "fork lineage notice(s); no parent relationship was guessed.");
        }

        var degradingWarnings = result.CompatibilityWarnings
            .Where(static item => item.DegradesCompatibility)
            .ToArray();
        Interlocked.Add(
            ref _degradingCompatibilityAnomalies,
            degradingWarnings.Length);
        Interlocked.Add(
            ref _nonDegradingCompatibilityAnomalies,
            result.CompatibilityWarnings.Count - degradingWarnings.Length);
        if (degradingWarnings.Length > 0)
        {
            var first = degradingWarnings[0];
            await WriteCompatibilityDiagnosticAsync(
                "degraded",
                $"Accepted supported event data while ignoring {degradingWarnings.Length} "
                + $"compatibility field(s); first: {first.FieldPath}.");
        }

        return result;
    }

    private static bool IsForkLineageWarning(SchemaCompatibilityWarning warning)
    {
        return !warning.DegradesCompatibility
               && string.Equals(
                   warning.EventType,
                   "session_meta",
                   StringComparison.Ordinal)
               && string.Equals(
                   warning.FieldPath,
                   "payload.forked_from_id",
                   StringComparison.Ordinal);
    }

    private static bool IsLegacyForkLineageCompatibilityDiagnostic(
        SourceDiagnostic? diagnostic)
    {
        if (diagnostic is null
            || diagnostic.ParseErrors != 0
            || !string.Equals(
                diagnostic.State,
                "degraded",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return diagnostic.Message.StartsWith(
                   "A fork bootstrap could not be matched to a trusted parent anchor;",
                   StringComparison.Ordinal)
               || (diagnostic.Message.StartsWith(
                       "Accepted supported event data while ignoring ",
                       StringComparison.Ordinal)
                   && diagnostic.Message.EndsWith(
                       "first: payload.forked_from_id.",
                       StringComparison.Ordinal));
    }

    private async Task RefreshSessionSourceLifecycleAsync(
        IReadOnlyCollection<string> discoveredPaths,
        bool scanComplete,
        CancellationToken cancellationToken)
    {
        await _sourceLifecycleGate.WaitAsync(cancellationToken);
        try
        {
            var result = await _repository.RefreshSourceLifecycleAsync(
                "codex",
                discoveredPaths,
                scanComplete,
                DateTimeOffset.UtcNow,
                cancellationToken);
            var previousEligible = Interlocked.Exchange(
                ref _lastEligibleGhostSessions,
                result.EligibleGhostSessions);
            var eligibilityChanged =
                previousEligible >= 0
                    ? previousEligible != result.EligibleGhostSessions
                    : result.EligibleGhostSessions > 0;
            var totalSources =
                result.PresentSources
                + result.MissingSources
                + result.UnknownSources;
            var coverage = scanComplete
                ? 100
                : totalSources == 0
                    ? 0
                    : Math.Clamp(
                        (result.PresentSources + result.MissingSources)
                        * 100.0
                        / totalSources,
                        0,
                        100);
            await _repository.UpsertSourceDiagnosticAsync(
                new SourceDiagnostic(
                    "codex-session-lifecycle",
                    "codex",
                    scanComplete ? "healthy" : "partial",
                    scanComplete
                        ? $"Source lifecycle scan complete: {result.PresentSources} present, "
                          + $"{result.MissingSources} missing, "
                          + $"{result.EligibleGhostSessions} eligible historical "
                          + "ghost session(s)."
                        : $"Source lifecycle scan incomplete: {result.PresentSources} present, "
                          + $"{result.MissingSources} previously confirmed missing, "
                          + $"{result.UnknownSources} unknown. Absence was not confirmed "
                          + "and no session was hidden.",
                    DateTimeOffset.UtcNow,
                    ParsedEvents: totalSources,
                    ParseErrors: 0,
                    SkippedOversizedLines: 0,
                    CoveragePercent: coverage),
                cancellationToken);
            if (eligibilityChanged)
            {
                DataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _sourceLifecycleGate.Release();
        }
    }

    private async Task WriteDiagnosticAsync(string state, string message)
    {
        await _diagnosticGate.WaitAsync();
        try
        {
            await WriteDiagnosticCoreAsync(state, message);
            _lastDiagnosticWasLiveTailHealthy = false;
            Volatile.Write(ref _lastLiveTailDiagnosticTimestamp, 0);
        }
        finally
        {
            _diagnosticGate.Release();
        }
    }

    private async Task WriteLiveTailDiagnosticIfDueAsync()
    {
        await _diagnosticGate.WaitAsync();
        try
        {
            var interval = TimeSpan.FromMilliseconds(
                Math.Max(0, _options.LiveTailDiagnosticIntervalMilliseconds));
            var previous = Volatile.Read(ref _lastLiveTailDiagnosticTimestamp);
            if (_lastDiagnosticWasLiveTailHealthy
                && previous != 0
                && Stopwatch.GetElapsedTime(previous) < interval)
            {
                return;
            }

            await WriteDiagnosticCoreAsync("healthy", "Live tail is current.");
            _lastDiagnosticWasLiveTailHealthy = true;
            Volatile.Write(
                ref _lastLiveTailDiagnosticTimestamp,
                Stopwatch.GetTimestamp());
        }
        finally
        {
            _diagnosticGate.Release();
        }
    }

    private Task WriteDiagnosticCoreAsync(string state, string message)
    {
        var coverage =
            _totalFiles == 0
                ? 0
                : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
        return _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-local-jsonl",
                "codex",
                state,
                message,
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                Interlocked.Read(ref _parseErrors),
                Interlocked.Read(ref _skippedOversizedLines),
                coverage));
    }

    private async Task<bool> TryWriteStartupDiagnosticAsync(
        SourceDiagnostic? expected,
        string state,
        string message,
        CancellationToken cancellationToken)
    {
        await _diagnosticGate.WaitAsync(cancellationToken);
        try
        {
            var coverage =
                _totalFiles == 0
                    ? 0
                    : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
            var replaced = await _repository.TryReplaceSourceDiagnosticAsync(
                expected,
                new SourceDiagnostic(
                    "codex-local-jsonl",
                    "codex",
                    state,
                    message,
                    DateTimeOffset.UtcNow,
                    Interlocked.Read(ref _parsedEvents),
                    Interlocked.Read(ref _parseErrors),
                    Interlocked.Read(ref _skippedOversizedLines),
                    coverage),
                cancellationToken);
            if (replaced)
            {
                _lastDiagnosticWasLiveTailHealthy = false;
                Volatile.Write(ref _lastLiveTailDiagnosticTimestamp, 0);
            }

            return replaced;
        }
        finally
        {
            _diagnosticGate.Release();
        }
    }

    private async Task WriteForkLineageDiagnosticAsync(string state, string message)
    {
        var coverage = _totalFiles == 0 ? 0 : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
        await _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-fork-lineage",
                "codex",
                state,
                message,
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                ParseErrors: 0,
                SkippedOversizedLines: 0,
                coverage));
    }

    private Task<bool> TryWriteStartupForkLineageDiagnosticAsync(
        SourceDiagnostic? expected,
        string state,
        string message,
        CancellationToken cancellationToken)
    {
        var coverage =
            _totalFiles == 0
                ? 0
                : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
        return _repository.TryReplaceSourceDiagnosticAsync(
            expected,
            new SourceDiagnostic(
                "codex-fork-lineage",
                "codex",
                state,
                message,
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                ParseErrors: 0,
                SkippedOversizedLines: 0,
                coverage),
            cancellationToken);
    }

    private async Task WriteCompatibilityDiagnosticAsync(string state, string message)
    {
        var coverage = _totalFiles == 0 ? 0 : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
        await _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-schema-compatibility",
                "codex",
                state,
                message,
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                Interlocked.Read(ref _parseErrors),
                Interlocked.Read(ref _skippedOversizedLines),
                coverage));
    }

    private void PreserveHistoricalParseErrors(long historicalParseErrors)
    {
        if (historicalParseErrors <= 0)
        {
            return;
        }

        while (true)
        {
            var current = Interlocked.Read(ref _parseErrors);
            var combined = historicalParseErrors > long.MaxValue - current
                ? long.MaxValue
                : historicalParseErrors + current;
            if (Interlocked.CompareExchange(
                    ref _parseErrors,
                    combined,
                    current) == current)
            {
                return;
            }
        }
    }

    private Task<bool> TryWriteStartupCompatibilityDiagnosticAsync(
        SourceDiagnostic? expected,
        string state,
        string message,
        CancellationToken cancellationToken)
    {
        var coverage =
            _totalFiles == 0
                ? 0
                : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
        return _repository.TryReplaceSourceDiagnosticAsync(
            expected,
            new SourceDiagnostic(
                "codex-schema-compatibility",
                "codex",
                state,
                message,
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                Interlocked.Read(ref _parseErrors),
                Interlocked.Read(ref _skippedOversizedLines),
                coverage),
            cancellationToken);
    }

    private async Task WriteMetadataReplayDiagnosticAsync(
        string state,
        string message,
        int completed,
        int total)
    {
        var coverage = total <= 0
            ? 0
            : Math.Clamp(completed * 100.0 / total, 0, 100);
        await _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-schema-v4-metadata-replay",
                "codex",
                state,
                message,
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                Interlocked.Read(ref _parseErrors),
                Interlocked.Read(ref _skippedOversizedLines),
                coverage));
    }

    private async Task WriteContinuityDiagnosticAsync()
    {
        var coverage = _totalFiles == 0 ? 0 : Math.Min(100, _indexedFiles * 100.0 / _totalFiles);
        await _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-source-continuity",
                "codex",
                "partial",
                "A JSONL source became shorter or changed without append continuity; "
                + "the new generation was rebased and the uncertain interval was not counted as exact.",
                DateTimeOffset.UtcNow,
                Interlocked.Read(ref _parsedEvents),
                Interlocked.Read(ref _parseErrors),
                Interlocked.Read(ref _skippedOversizedLines),
                coverage));
    }

    private void OnWatcherError(object sender, ErrorEventArgs args)
    {
        if (_options.EnableFileSystemWatcher)
        {
            var exception = args.GetException()
                ?? new IOException("The file watcher reported an unknown error.");
            lock (_watcherGate)
            {
                _watcher?.Dispose();
                _watcher = null;
            }

            _sourcePathStatuses.RecordFailure(
                ContinuityScope,
                _options.SessionsRoot,
                "watch",
                exception);
            ScheduleWatcherRecovery(
                "The Codex session watcher reported an overflow or I/O failure; "
                + "bounded scans remain active while the watcher is rebuilt.");
        }

        Interlocked.Exchange(ref _reconciliationRequested, 1);
        StartReconciliationRunner();
    }

    private void ScheduleWatcherRecovery(string startMessage)
    {
        if (!_options.EnableFileSystemWatcher
            || _stop.IsCancellationRequested
            || HasActiveWatcher()
            || Interlocked.CompareExchange(ref _watcherRecoveryRunning, 1, 0) != 0)
        {
            return;
        }

        _watcherRecoveryTask = Task.Run(
            async () =>
            {
                try
                {
                    await WriteDiagnosticSafelyAsync("degraded", startMessage);
                    while (!_stop.IsCancellationRequested && !HasActiveWatcher())
                    {
                        Interlocked.Exchange(ref _reconciliationRequested, 1);
                        StartReconciliationRunner(
                            "The file watcher is unavailable; a bounded polling "
                            + "reconciliation started.");

                        var active =
                            _options.CanRunColdIndex is not null
                            && !_options.CanRunColdIndex();
                        var maximumMilliseconds = active
                            ? _options.WatcherRecoveryActiveMaximumMilliseconds
                            : _options.WatcherRecoveryIdleMaximumMilliseconds;
                        var delay = _sourcePathStatuses.GetRetryDelay(
                            ContinuityScope,
                            fallback: TimeSpan.FromMilliseconds(
                                Math.Max(250, _options.WatcherRecoveryBaseMilliseconds)),
                            maximum: TimeSpan.FromMilliseconds(
                                Math.Max(250, maximumMilliseconds)));
                        await Task.Delay(delay, _stop.Token);

                        if (TryStartWatcher())
                        {
                            await WriteDiagnosticSafelyAsync(
                                "degraded",
                                "The file watcher was rebuilt; one bounded "
                                + "reconciliation must complete before the source "
                                + "returns to healthy.");
                            Interlocked.Exchange(ref _reconciliationRequested, 1);
                            StartReconciliationRunner(
                                "The rebuilt file watcher is active; final bounded "
                                + "reconciliation started.");
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    await WriteDiagnosticSafelyAsync(
                        "degraded",
                        "Watcher recovery paused after an unexpected failure: "
                        + exception.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _watcherRecoveryRunning, 0);
                    if (!_stop.IsCancellationRequested && !HasActiveWatcher())
                    {
                        ScheduleWatcherRecovery(
                            "The file watcher is still unavailable; bounded recovery "
                            + "will continue.");
                    }
                }
            },
            _stop.Token);
    }

    private void ScheduleReconciliationRetry()
    {
        if (_stop.IsCancellationRequested
            || Interlocked.CompareExchange(
                ref _reconciliationRetryScheduled,
                1,
                0) != 0)
        {
            return;
        }

        var active =
            _options.CanRunColdIndex is not null
            && !_options.CanRunColdIndex();
        var maximumMilliseconds = active
            ? _options.WatcherRecoveryActiveMaximumMilliseconds
            : _options.WatcherRecoveryIdleMaximumMilliseconds;
        var delay = _sourcePathStatuses.GetRetryDelay(
            ContinuityScope,
            fallback: TimeSpan.FromSeconds(5),
            maximum: TimeSpan.FromMilliseconds(
                Math.Max(250, maximumMilliseconds)));
        _reconciliationRetryTask = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(delay, _stop.Token);
                    Interlocked.Exchange(ref _reconciliationRetryScheduled, 0);
                    Interlocked.Exchange(ref _reconciliationRequested, 1);
                    StartReconciliationRunner(
                        "A previously unreadable source path reached its retry window; "
                        + "bounded reconciliation started.");
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _reconciliationRetryScheduled, 0);
                }
            },
            _stop.Token);
    }

    private void StartReconciliationRunner(
        string startMessage =
            "File watcher reported an overflow or I/O error; bounded reconciliation started.")
    {
        if (_stop.IsCancellationRequested
            || Interlocked.CompareExchange(ref _reconciliationRunning, 1, 0) != 0)
        {
            return;
        }

        _reconciliationRunner = Task.Run(
            async () =>
            {
                try
                {
                    await WriteDiagnosticSafelyAsync(
                        "degraded",
                        startMessage);
                    // A burst gets one primary pass and one coalesced trailing
                    // pass. Errors arriving during the trailing pass remain
                    // requested; the finally block starts another runner, whose
                    // first pass is still held behind the completion cooldown.
                    for (var pass = 0;
                         pass < MaximumReconciliationPassesPerRunner
                         && !_stop.IsCancellationRequested;
                         pass++)
                    {
                        await WaitForReconciliationCooldownAsync(_stop.Token);
                        Interlocked.Exchange(ref _reconciliationRequested, 0);
                        try
                        {
                            await _runtimeMetrics.MeasureAsync(
                                "collector.reconciliation",
                                async () => await ReconcileAsync(_stop.Token));
                        }
                        finally
                        {
                            Interlocked.Exchange(
                                ref _lastReconciliationCompletedTimestamp,
                                Stopwatch.GetTimestamp());
                        }

                        if (Volatile.Read(ref _reconciliationRequested) == 0)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    await WriteDiagnosticSafelyAsync(
                        "degraded",
                        "Watcher reconciliation failed: " + exception.Message);
                    if (IsTransientCollectorException(exception))
                    {
                        ScheduleReconciliationRetry();
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _reconciliationRunning, 0);
                    if (Volatile.Read(ref _reconciliationRequested) != 0
                        && !_stop.IsCancellationRequested)
                    {
                        StartReconciliationRunner();
                    }
                }
            },
            _stop.Token);
    }

    private async Task WaitForReconciliationCooldownAsync(
        CancellationToken cancellationToken)
    {
        var lastCompleted = Interlocked.Read(
            ref _lastReconciliationCompletedTimestamp);
        if (lastCompleted == 0)
        {
            return;
        }

        var cooldown = TimeSpan.FromMilliseconds(
            Math.Max(
                100,
                _options.WatcherReconciliationCooldownMilliseconds));
        var remaining = cooldown - Stopwatch.GetElapsedTime(lastCompleted);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, cancellationToken);
        }
    }

    private async Task WriteDiagnosticSafelyAsync(string state, string message)
    {
        try
        {
            await WriteDiagnosticAsync(state, message);
        }
        catch
        {
            // Diagnostics must never terminate collection or watcher recovery.
        }
    }

    private static bool IsTransientCollectorException(Exception exception)
    {
        return SourcePathStatusRegistry.IsRecoverableSourceException(exception)
            || exception is Microsoft.Data.Sqlite.SqliteException sqlite
            && sqlite.SqliteErrorCode is 5 or 6;
    }

    private static bool IsRecentReconciledSource(FileInfo info)
    {
        var now = DateTimeOffset.UtcNow;
        var lastWriteAt = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        return info.Length > 0
            && lastWriteAt >= now - TimeSpan.FromMinutes(2)
            && lastWriteAt <= now + TimeSpan.FromMinutes(1);
    }

    private void RecordFirstObservedBoundary(string path)
    {
        if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var normalizedPath = NormalizePath(path);
            var length = File.Exists(normalizedPath) ? new FileInfo(normalizedPath).Length : 0;
            _firstObservedBoundaries.TryAdd(normalizedPath, length);
        }
        catch (IOException)
        {
            _firstObservedBoundaries.TryAdd(NormalizePath(path), 0);
        }
    }

    private void SchedulePath(string path, PathChangeTracker tracker)
    {
        if (Interlocked.CompareExchange(ref tracker.Scheduled, 1, 0) != 0)
        {
            return;
        }

        if (!_changes.Writer.TryWrite(path))
        {
            Interlocked.Exchange(ref tracker.Scheduled, 0);
        }
    }

    private void SchedulePathRetry(string path, PathChangeTracker tracker)
    {
        CancellationTokenSource retryCancellation;
        int failureCount;
        lock (tracker.Sync)
        {
            tracker.ConsecutiveFailures = Math.Min(
                tracker.ConsecutiveFailures + 1,
                31);
            failureCount = tracker.ConsecutiveFailures;
            if (tracker.RetryCancellation is not null)
            {
                return;
            }

            retryCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            tracker.RetryCancellation = retryCancellation;
        }

        var exponent = Math.Min(5, Math.Max(0, failureCount - 1));
        var baseDelayMilliseconds = Math.Max(
            100,
            _options.PathRetryBaseMilliseconds);
        var maximumDelayMilliseconds = Math.Max(
            baseDelayMilliseconds,
            _options.PathRetryMaximumMilliseconds);
        var delayMilliseconds = Math.Min(
            maximumDelayMilliseconds,
            (long)baseDelayMilliseconds * (1 << exponent));
        var retryId = Interlocked.Increment(ref _nextPathRetryId);
        var retryTask = RetryPathAfterDelayAsync(
            retryId,
            path,
            tracker,
            retryCancellation,
            TimeSpan.FromMilliseconds(delayMilliseconds));
        _pathRetryTasks[retryId] = retryTask;
        _ = retryTask.ContinueWith(
            completedTask => _pathRetryTasks.TryRemove(retryId, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RetryPathAfterDelayAsync(
        long retryId,
        string path,
        PathChangeTracker tracker,
        CancellationTokenSource retryCancellation,
        TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, retryCancellation.Token);
            lock (tracker.Sync)
            {
                if (!ReferenceEquals(
                        tracker.RetryCancellation,
                        retryCancellation))
                {
                    return;
                }

                tracker.RetryCancellation = null;
            }

            MarkPathChanged(tracker);
            SchedulePath(path, tracker);
        }
        catch (OperationCanceledException) when (
            retryCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            lock (tracker.Sync)
            {
                if (ReferenceEquals(
                        tracker.RetryCancellation,
                        retryCancellation))
                {
                    tracker.RetryCancellation = null;
                }
            }

            retryCancellation.Dispose();
            _pathRetryTasks.TryRemove(retryId, out _);
        }
    }

    private static bool ResetPathRetry(PathChangeTracker tracker)
    {
        lock (tracker.Sync)
        {
            var recovered = tracker.ConsecutiveFailures > 0;
            tracker.ConsecutiveFailures = 0;
            tracker.RetryCancellation?.Cancel();
            tracker.RetryCancellation = null;
            return recovered;
        }
    }

    private static void MarkPathChanged(PathChangeTracker tracker)
    {
        lock (tracker.Sync)
        {
            var now = Environment.TickCount64;
            tracker.Version++;
            if (!tracker.HasPendingChange)
            {
                tracker.FirstChangeMilliseconds = now;
                tracker.HasPendingChange = true;
            }

            tracker.LastChangeMilliseconds = now;
        }
    }

    private SemaphoreSlim GetPathGate(string path)
    {
        var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(path) & int.MaxValue;
        return _pathGates[hash % _pathGates.Length];
    }

    private void ReleaseDeletedSourceState(string path)
    {
        if (_pathChanges.TryGetValue(path, out var tracker))
        {
            lock (tracker.Sync)
            {
                if (tracker.Scheduled != 0
                    || tracker.HasPendingChange
                    || tracker.RetryCancellation is not null)
                {
                    return;
                }

                _pathChanges.TryRemove(path, out _);
            }
        }

        _indexedPaths.TryRemove(path, out _);
        _firstObservedBoundaries.TryRemove(path, out _);
        ForgetForegroundCandidate(path);
        _ingestor.ResetSourceState(path);
        _sourcePathStatuses.RemovePath(ContinuityScope, path);
    }

    private static string NormalizePath(string path)
    {
        return Path.GetFullPath(path);
    }

    private void ForgetForegroundCandidate(string path)
    {
        lock (_foregroundCandidateGate)
        {
            if (!_foregroundCandidateNodes.Remove(path, out var node))
            {
                return;
            }

            _foregroundCandidates.Remove(node);
            _foregroundProbeCursor = _foregroundCandidates.Count == 0
                ? 0
                : _foregroundProbeCursor % _foregroundCandidates.Count;
        }
    }

    private static bool IsSessionMetadataLine(string line)
    {
        return line.Contains("\"type\":\"session_meta\"", StringComparison.Ordinal);
    }

    private static bool IsValidJsonLine(string line)
    {
        try
        {
            using var _ = JsonDocument.Parse(line);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SourceShrank(long length, CollectorCheckpoint checkpoint) =>
        length < checkpoint.FileLength || length < checkpoint.ByteOffset;

    private async Task<bool> HasSourceContinuityBreakAsync(
        FileInfo file,
        CollectorCheckpoint checkpoint,
        CancellationToken cancellationToken,
        SourceContinuityMarker? loadedMarker = null)
    {
        if (SourceShrank(file.Length, checkpoint))
        {
            return true;
        }

        var marker = loadedMarker ?? await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            file.FullName,
            cancellationToken);
        if (checkpoint.ByteOffset == 0 && marker is null)
        {
            return false;
        }

        if (marker is null || marker.ByteOffset != checkpoint.ByteOffset)
        {
            return true;
        }

        var sameLengthMetadataDrift =
            file.Length == checkpoint.FileLength
            && file.LastWriteTimeUtc != checkpoint.LastWriteAt.UtcDateTime;
        if (sameLengthMetadataDrift
            && SourceContinuityFingerprint.IsLegacyVersion1(marker.Fingerprint)
            && SourceContinuityFingerprint.HasUnobservedInterior(checkpoint.ByteOffset))
        {
            // A v1 marker cannot prove an unchanged large middle. Do not
            // manufacture v2 trust after metadata drift.
            return true;
        }

        var verification = await SourceContinuityFingerprint.VerifyAsync(
            CheckedSource(file.FullName),
            checkpoint.ByteOffset,
            marker.Fingerprint,
            verifyAllBlocks: sameLengthMetadataDrift,
            cancellationToken);
        if (!verification.IsMatch)
        {
            return true;
        }

        return false;
    }

    private static bool CanUseLiveAppendFastPath(
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker? marker,
        FileInfo file)
    {
        return checkpoint.ByteOffset > 0
            && file.Length > checkpoint.ByteOffset
            && marker is not null
            && marker.ByteOffset == checkpoint.ByteOffset
            && SourceContinuityFingerprint.IsVersion2(marker.Fingerprint)
            && !string.Equals(
                checkpoint.PendingReason,
                DeferredColdReplayReason,
                StringComparison.Ordinal);
    }

    private async Task<(bool ContinuityBroken, PreparedLiveAppend? Prepared)> TryPrepareLiveAppendAsync(
        string path,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken)
    {
        var stream = SharedJsonlReader.OpenShared(CheckedSource(path));
        try
        {
            var currentLength = stream.Length;
            if (SourceShrank(currentLength, checkpoint))
            {
                await stream.DisposeAsync();
                return (true, null);
            }

            var handle = stream.SafeFileHandle;
            var lastWriteUtc = File.GetLastWriteTimeUtc(handle);
            var identity = ActivePrefixRead.ReadIdentity(handle);
            var generationBefore = SourceGeneration.TryRead(handle);
            var sameLengthMetadataDrift =
                currentLength == checkpoint.FileLength
                && lastWriteUtc != checkpoint.LastWriteAt.UtcDateTime;

            var verified = await SourceContinuityFingerprint.VerifyAndCreateCaptureAsync(
                stream,
                checkpoint.ByteOffset,
                marker.Fingerprint,
                verifyAllBlocks: sameLengthMetadataDrift,
                _verifiedPrefixes,
                path,
                identity,
                currentLength,
                lastWriteUtc.Ticks,
                generationBefore?.ChangeTime,
                cancellationToken);
            if (verified is null)
            {
                await stream.DisposeAsync();
                return (true, null);
            }

            return (false, new PreparedLiveAppend(
                stream,
                verified.Capture,
                identity,
                generationBefore,
                verified.FullProofAt,
                currentLength,
                lastWriteUtc));
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private async Task<SourceContinuityMarker> BuildVerifiedContinuityMarkerAsync(
        string path,
        long readStartOffset,
        long offset,
        string capturedFingerprint,
        bool verifyAllBlocks,
        CancellationToken cancellationToken,
        PostReadContinuityProof? postReadProof = null)
    {
        if (_options.AfterReadBeforeContinuityProofAsync is not null)
        {
            await _options.AfterReadBeforeContinuityProofAsync(
                path,
                readStartOffset,
                offset,
                cancellationToken);
        }

        if (!verifyAllBlocks
            && postReadProof is not null
            && offset > 0
            && SourceContinuityFingerprint.IsVersion2(capturedFingerprint))
        {
            using var handle = File.OpenHandle(
                CheckedSource(path),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var currentLength = RandomAccess.GetLength(handle);
            if (currentLength < offset
                || !string.Equals(
                    ActivePrefixRead.ReadIdentity(handle),
                    postReadProof.Identity,
                    StringComparison.Ordinal))
            {
                _verifiedPrefixes.Forget(path);
                throw new IOException(
                    "The source generation changed after its collector batch was read.");
            }

            var generationNow = SourceGeneration.TryRead(handle);
            var generationUnchanged = postReadProof.GenerationBefore is { } genBefore
                && generationNow == genBefore;
            if (!generationUnchanged)
            {
                var blockBytes = SourceContinuityFingerprint.Version2BlockBytes;
                var lastBlockLength = offset % blockBytes == 0
                    ? blockBytes
                    : (int)(offset % blockBytes);
                var hasMultipleBlocks = offset > blockBytes;
                // A short source's block 0 is its whole trailing block. Otherwise
                // the complete trailing block hash subsumes the final 64 KiB.
                if (!SourceContinuityFingerprint.FirstBlockMatches(handle, offset, capturedFingerprint)
                    || hasMultipleBlocks
                        && !SourceContinuityFingerprint.TrailingBlockMatches(handle, offset, capturedFingerprint))
                {
                    _verifiedPrefixes.Forget(path);
                    throw new IOException(
                        "The source generation changed after its collector batch was read.");
                }

                // A short trailing block leaves the 64 KiB witness crossing into
                // the previous complete block; verify that suffix separately.
                if (hasMultipleBlocks
                    && lastBlockLength < SourceContinuityFingerprint.TailWitnessBytes)
                {
                    var tailStart = offset - SourceContinuityFingerprint.TailWitnessBytes;
                    var currentTail = SourceContinuityFingerprint.ComputeRangeWitness(
                        handle,
                        tailStart,
                        SourceContinuityFingerprint.TailWitnessBytes);
                    if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                            currentTail,
                            postReadProof.TailWitness))
                    {
                        _verifiedPrefixes.Forget(path);
                        throw new IOException(
                            "The source generation changed after its collector batch was read.");
                    }
                }

                var appendedLength = offset - readStartOffset;
                if (appendedLength > SourceContinuityFingerprint.TailWitnessBytes
                    && postReadProof.AppendedWitness is not null)
                {
                    var currentAppended = SourceContinuityFingerprint.ComputeStreamRangeWitness(
                        handle,
                        readStartOffset,
                        appendedLength);
                    if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                            currentAppended,
                            postReadProof.AppendedWitness))
                    {
                        _verifiedPrefixes.Forget(path);
                        throw new IOException(
                            "The source generation changed after its collector batch was read.");
                    }
                }
            }

            _verifiedPrefixes.Record(
                path,
                postReadProof.Identity,
                offset,
                capturedFingerprint,
                postReadProof.TailWitness,
                postReadProof.FullProofAt,
                currentLength,
                File.GetLastWriteTimeUtc(handle).Ticks,
                generationNow?.ChangeTime);

            return new SourceContinuityMarker(
                ContinuityScope,
                path,
                offset,
                capturedFingerprint,
                DateTimeOffset.UtcNow);
        }

        var verification = await SourceContinuityFingerprint.VerifyAsync(
            CheckedSource(path),
            offset,
            capturedFingerprint,
            verifyAllBlocks,
            cancellationToken);
        if (!verification.IsMatch)
        {
            _verifiedPrefixes.Forget(path);
            throw new IOException(
                "The source generation changed after its collector batch was read.");
        }

        if (offset > 0 && SourceContinuityFingerprint.IsVersion2(capturedFingerprint))
        {
            await SourceContinuityFingerprint.RecordVerifiedPrefixAsync(
                CheckedSource(path),
                offset,
                capturedFingerprint,
                _verifiedPrefixes,
                path,
                null,
                cancellationToken);
        }

        return new SourceContinuityMarker(
            ContinuityScope,
            path,
            offset,
            capturedFingerprint,
            DateTimeOffset.UtcNow);
    }

    private async Task PublishCollectorStateAsync(
        CollectorCheckpoint? expectedCheckpoint,
        SourceContinuityMarker? expectedMarker,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        SessionSnapshot? session,
        CancellationToken cancellationToken,
        IReadOnlyList<TokenSample>? tokenSamples = null,
        IReadOnlyList<QuotaSampleWrite>? quotaSamples = null,
        IReadOnlyList<ToolObservation>? toolObservations = null,
        IReadOnlyList<MessageObservation>? messageObservations = null,
        bool supplementalReceipt = false)
    {
        bool quotaChanged;
        try
        {
            var commit = await _repository.CommitCollectorBatchAsync(
                tokenSamples ?? Array.Empty<TokenSample>(),
                quotaSamples ?? Array.Empty<QuotaSampleWrite>(),
                toolObservations ?? Array.Empty<ToolObservation>(),
                messageObservations ?? Array.Empty<MessageObservation>(),
                session,
                expectedCheckpoint,
                expectedMarker,
                checkpoint,
                marker,
                cancellationToken);
            if (!commit.Published)
            {
                throw new InvalidOperationException(
                    "A concurrent logical token conflict was quarantined; "
                    + "the unchanged collector boundary will be retried.");
            }
            quotaChanged = commit.QuotaChanged;
        }
        catch
        {
            // The token batch and collector boundary roll back together. Rebuild
            // the in-memory anchor from the last committed checkpoint before retry.
            _verifiedPrefixes.Forget(checkpoint.SourcePath);
            _ingestor.DiscardUncommittedSourceState(checkpoint.SourcePath);
            throw;
        }
        _ingestor.MarkSourceCommitted(checkpoint.SourcePath);
        // Backfill can commit the same primary sample first. The independent
        // account receipt still needs to see a genuine, newly advanced tail.
        var advanced = checkpoint.ByteOffset > (expectedCheckpoint?.ByteOffset ?? 0);
        if (quotaChanged || advanced && (supplementalReceipt ||
            expectedCheckpoint is not null && quotaSamples is { Count: > 0 }))
            _rateLimitObservations?.RequestCurrentPage(checkpoint.SourcePath, checkpoint.LastWriteAt);
    }

    private async Task<TokenOrdinalScan> ScanTokenOrdinalsAsync(
        string path,
        long boundary,
        IReadOnlyDictionary<long, string> selectedRecordsByEndOffset,
        CancellationToken cancellationToken)
    {
        var ordinals = new Dictionary<long, long>();
        var matchedRecords = new HashSet<long>();
        var offset = 0L;
        var nextTokenOrdinal = 0L;
        var trusted = true;
        var discardLeadingOversizedLine = false;
        var capturedFingerprint =
            SourceContinuityFingerprint.EmptyVersion2Fingerprint;
        while (offset < boundary)
        {
            var bytesToRead = checked(
                (int)Math.Min(
                    MaximumJsonlLineBytes + 1L,
                    boundary - offset));
            var result = await SharedJsonlReader.ReadCompleteLinesAsync(
                CheckedSource(path),
                offset,
                bytesToRead,
                maxLineBytes: MaximumJsonlLineBytes,
                discardLeadingOversizedLine:
                    discardLeadingOversizedLine,
                cancellationToken: cancellationToken,
                captureContinuityProof: true,
                previousContinuityFingerprint:
                    capturedFingerprint);
            capturedFingerprint =
                result.ContinuityFingerprint
                ?? throw new IOException(
                    "The snapshot ordinal scan did not produce a continuity proof.");
            if (result.NextOffset <= offset)
            {
                throw new IOException(
                    "The snapshot ordinal scan could not advance its continuity proof.");
            }
            if (result.SkippedOversizedLines > 0
                || result.IsDiscardingOversizedLine)
            {
                trusted = false;
            }

            for (var index = 0; index < result.Lines.Count; index++)
            {
                var endOffset = result.LineEndOffsets[index];
                if (selectedRecordsByEndOffset.TryGetValue(
                        endOffset,
                        out var selectedLine))
                {
                    if (!string.Equals(
                            selectedLine,
                            result.Lines[index],
                            StringComparison.Ordinal))
                    {
                        throw new IOException(
                            "The snapshot source generation changed between its selected-record read and ordinal scan.");
                    }
                    else
                    {
                        matchedRecords.Add(endOffset);
                    }
                }

                var classification = CodexTokenEnvelopeClassifier.Classify(
                    result.Lines[index]);
                if (classification
                    == CodexTokenEnvelopeClassification.Unclassifiable)
                {
                    trusted = false;
                    continue;
                }

                if (classification != CodexTokenEnvelopeClassification.Token)
                {
                    continue;
                }

                if (selectedRecordsByEndOffset.ContainsKey(endOffset))
                {
                    ordinals[endOffset] = nextTokenOrdinal;
                }

                nextTokenOrdinal++;
            }

            offset = result.NextOffset;
            discardLeadingOversizedLine =
                result.IsDiscardingOversizedLine;
        }

        if (matchedRecords.Count != selectedRecordsByEndOffset.Count)
        {
            throw new IOException(
                "The snapshot source generation no longer contains every selected record at its original byte boundary.");
        }

        return new TokenOrdinalScan(
            trusted
            && offset == boundary,
            nextTokenOrdinal,
            ordinals,
            capturedFingerprint);
    }

    private async Task<SnapshotBoundary> GetSnapshotBoundaryAsync(
        string path,
        long requestedBoundary,
        CancellationToken cancellationToken)
    {
        await using var stream = SharedJsonlReader.OpenShared(CheckedSource(path));
        requestedBoundary = Math.Clamp(requestedBoundary, 0, stream.Length);
        if (requestedBoundary == 0)
        {
            return new SnapshotBoundary(0, stream.Length > 0 ? "incomplete_tail" : null);
        }

        stream.Position = requestedBoundary - 1;
        var last = new byte[1];
        await stream.ReadExactlyAsync(last, cancellationToken);
        if (last[0] == (byte)'\n')
        {
            return new SnapshotBoundary(requestedBoundary, null);
        }

        var searchBytes = (int)Math.Min(
            requestedBoundary,
            MaximumJsonlLineBytes + 1L);
        var buffer = new byte[searchBytes];
        stream.Position = requestedBoundary - searchBytes;
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        for (var index = buffer.Length - 1; index >= 0; index--)
        {
            if (buffer[index] == (byte)'\n')
            {
                return new SnapshotBoundary(
                    requestedBoundary - searchBytes + index + 1,
                    "incomplete_tail");
            }
        }

        return requestedBoundary > MaximumJsonlLineBytes
            ? new SnapshotBoundary(requestedBoundary, "oversized_line")
            : new SnapshotBoundary(0, "incomplete_tail");
    }

    private async Task<IReadOnlyList<string>> ReadCheckpointTokenAnchorLinesAsync(
        string path,
        long boundary,
        CancellationToken cancellationToken)
    {
        var maximumTailBytes = Math.Max(1, _options.MaximumTailBytes);
        var normalRecords = await ReadTailRecordsForTokenAnchorAsync(
            path,
            boundary,
            maximumTailBytes,
            cancellationToken);
        var normalTokens = normalRecords
            .Where(static record => IsTokenCountLine(record.Line))
            .Select(static record => record.Line)
            .ToArray();
        if (normalTokens.Length == 0)
        {
            return Array.Empty<string>();
        }

        var budgetBytes = (int)Math.Min(boundary, (long)maximumTailBytes);
        if (budgetBytes <= Math.Max(1, _options.InitialTailBytes))
        {
            return normalTokens;
        }

        // Cold restart must replay every token candidate inside the existing
        // MaximumTailBytes budget in file order, not only the tail up to the
        // first token hit: an out-of-order older token must not hide a newer one.
        var budgetRecords = await ReadTailRecordsAtBoundaryAsync(
            path,
            boundary,
            budgetBytes,
            cancellationToken);
        var budgetTokens = budgetRecords
            .Where(static record => IsTokenCountLine(record.Line))
            .Select(static record => record.Line)
            .ToArray();
        return budgetTokens.Length > 0 ? budgetTokens : normalTokens;
    }

    private async Task<IReadOnlyList<PositionedJsonlLine>>
        ReadTailRecordsForTokenAnchorAsync(
            string path,
            long boundary,
            int configuredMaximumTailBytes,
            CancellationToken cancellationToken)
    {
        var initialTailBytes = Math.Max(1, _options.InitialTailBytes);
        var maximumTailBytes = Math.Max(
            initialTailBytes,
            configuredMaximumTailBytes);
        var tailBytes = initialTailBytes;
        IReadOnlyList<PositionedJsonlLine> records;
        while (true)
        {
            records = await ReadTailRecordsAtBoundaryAsync(
                path,
                boundary,
                tailBytes,
                cancellationToken);
            if (records.Any(
                    static record => IsTokenCountLine(record.Line))
                || tailBytes >= maximumTailBytes
                || tailBytes >= boundary)
            {
                break;
            }

            tailBytes = checked((int)Math.Min(
                (long)tailBytes * 2,
                maximumTailBytes));
        }

        if (!records.Any(static record => IsTokenCountLine(record.Line))
            && tailBytes >= maximumTailBytes
            && tailBytes < boundary)
        {
            // A valid 8-16 MiB compaction record at EOF can hide the preceding
            // token anchor from the normal bounded tail. Pay for one targeted
            // expansion only after that normal budget is exhausted. The extra
            // InitialTailBytes leaves room for the anchor before a maximum-size
            // line; records larger than MaximumJsonlLineBytes remain excluded.
            var expandedTailBytes = checked((int)Math.Min(
                int.MaxValue,
                (long)MaximumJsonlLineBytes + initialTailBytes));
            if (expandedTailBytes > tailBytes)
            {
                var expandedRecords = await ReadTailRecordsAtBoundaryAsync(
                    path,
                    boundary,
                    expandedTailBytes,
                    cancellationToken,
                    anchorProofOnly: true);
                if (TryFindAnchorBehindTrailingCompaction(
                        expandedRecords,
                        boundary,
                        maximumTailBytes,
                        out var expandedAnchor))
                {
                    // Preserve the normal tail projection and add only the one
                    // anchor record found by the exceptional read. Do not turn
                    // this recovery into wider message/tool persistence.
                    records = records
                        .Append(expandedAnchor)
                        .OrderBy(static record => record.EndOffset)
                        .ToArray();
                }
            }
        }

        return records;
    }

    private static bool TryFindAnchorBehindTrailingCompaction(
        IReadOnlyList<PositionedJsonlLine> records,
        long boundary,
        int configuredMaximumTailBytes,
        out PositionedJsonlLine anchor)
    {
        anchor = null!;
        if (records.Count < 2)
        {
            return false;
        }

        var compaction = records[^1];
        var candidate = records[^2];
        var compactionBytes = Encoding.UTF8.GetByteCount(compaction.Line);
        if (compaction.EndOffset != boundary
            || candidate.EndOffset != compaction.StartOffset
            || compactionBytes <= configuredMaximumTailBytes
            || compactionBytes > MaximumJsonlLineBytes
            || !IsTokenCountLine(candidate.Line)
            || !IsValidNonTokenCompactionLine(compaction.Line))
        {
            return false;
        }

        anchor = candidate;
        return true;
    }

    private static bool IsValidNonTokenCompactionLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(
                       "type",
                       out var type)
                   && string.Equals(
                       type.GetString(),
                       "compacted",
                       StringComparison.Ordinal)
                   && CodexTokenEnvelopeClassifier.Classify(line)
                   == CodexTokenEnvelopeClassification.NonToken;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<PositionedJsonlLine>> ReadTailRecordsAtBoundaryAsync(
        string path,
        long boundary,
        int tailBytes,
        CancellationToken cancellationToken,
        bool anchorProofOnly = false)
    {
        if (boundary <= 0 || tailBytes <= 0)
        {
            return Array.Empty<PositionedJsonlLine>();
        }

        await using var stream = SharedJsonlReader.OpenShared(CheckedSource(path));
        var end = Math.Min(boundary, stream.Length);
        var start = Math.Max(0, end - tailBytes);
        var length = checked((int)(end - start));
        if (length == 0)
        {
            return Array.Empty<PositionedJsonlLine>();
        }

        var startsAtLineBoundary = start == 0;
        if (start > 0)
        {
            stream.Position = start - 1;
            var previous = new byte[1];
            await stream.ReadExactlyAsync(previous, cancellationToken);
            startsAtLineBoundary = previous[0] == (byte)'\n';
        }

        var bytes = new byte[length];
        stream.Position = start;
        await stream.ReadExactlyAsync(bytes, cancellationToken);

        var result = new List<PositionedJsonlLine>();
        var lineStart = 0;
        if (!startsAtLineBoundary)
        {
            while (lineStart < bytes.Length && bytes[lineStart] != (byte)'\n')
            {
                lineStart++;
            }

            lineStart++;
        }

        for (var index = lineStart; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n')
            {
                continue;
            }

            var lengthWithoutNewline = index - lineStart;
            if (lengthWithoutNewline > 0 && bytes[index - 1] == (byte)'\r')
            {
                lengthWithoutNewline--;
            }

            if (lengthWithoutNewline > 0
                && lengthWithoutNewline <= MaximumJsonlLineBytes
                && (!anchorProofOnly
                    || IsAnchorProofCandidate(
                        bytes.AsSpan(lineStart, lengthWithoutNewline))))
            {
                result.Add(
                    new PositionedJsonlLine(
                        Encoding.UTF8.GetString(
                            bytes,
                            lineStart,
                            lengthWithoutNewline),
                        start + index + 1,
                        start + lineStart));
            }
            else if (lengthWithoutNewline > MaximumJsonlLineBytes)
            {
                // Nothing before an unreadable record is a valid "last token"
                // anchor for later appends. A valid token after the gap may seed
                // a new cumulative boundary, but a trailing oversized record
                // keeps the source conservative.
                result.Clear();
            }

            lineStart = index + 1;
        }

        return result;
    }

    private static bool IsAnchorProofCandidate(ReadOnlySpan<byte> line)
    {
        return line.IndexOf("\"type\":\"token_count\""u8) >= 0
               || line.IndexOf("\"compacted\""u8) >= 0;
    }

    private sealed class PathChangeTracker
    {
        public readonly object Sync = new();
        public long Version;
        public int Scheduled;
        public bool HasPendingChange;
        public bool FlushRequested;
        public bool IsProcessing;
        public long ProcessingVersion;
        public long CompletedVersion;
        public long FailedVersion;
        public Exception? LastFailure;
        public bool WaitForTurn;
        public TaskCompletionSource ProgressSignal = NewPathSignal();
        public long FirstChangeMilliseconds;
        public long LastChangeMilliseconds;
        public int ConsecutiveFailures;
        public CancellationTokenSource? RetryCancellation;
    }

    private sealed record SnapshotBoundary(long Offset, string? PendingReason);

    private sealed record PositionedJsonlLine(
        string Line,
        long EndOffset,
        long StartOffset = -1);

    private sealed record TokenOrdinalScan(
        bool Trusted,
        long NextTokenOrdinal,
        IReadOnlyDictionary<long, long> OrdinalsByEndOffset,
        string ContinuityFingerprint);

}
