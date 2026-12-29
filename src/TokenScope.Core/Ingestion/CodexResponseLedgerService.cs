using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Ingestion;

public sealed record CodexResponseLedgerSweepResult(
    int FilesExamined,
    int FilesRead,
    long BytesRead,
    int ResponsesInserted,
    int ResponsesAlreadyPresent,
    int CompactionsInserted,
    bool MoreWorkPending)
{
    public int ResponseConflicts { get; init; }

    public int FilesFailed { get; init; }

    internal int ArchiveListingsReused { get; init; }
}

/// <summary>
/// Keeps the per-response ledger in step with the Codex rollouts. Live
/// tailing and historical backfill are the same operation: every rollout
/// (<c>.jsonl</c> and <c>.jsonl.zst</c>) under the session roots is streamed
/// from its checkpoint through the shared <see cref="RolloutLineReader"/> and
/// the same <see cref="CodexResponseLedgerTracker"/>. A file with new bytes
/// and no in-memory tracker (after a restart, or a replaced file) is read
/// again from the start to rebuild its per-file state; the ledger's primary
/// key makes that idempotent. Compressed rollouts are finished archives and
/// are read once from the start.
/// </summary>
public sealed partial class CodexResponseLedgerService
{
    private const int FlushEveryLines = 4096;
    // Enough for every session that is still being written; an evicted tracker costs a re-read from byte zero.
    private const int MaximumTrackedFiles = 2048;
    private const long FullSweepIntervalMilliseconds = 10_000;
    // If a hard link or an open handle leaves directory metadata stale, each
    // cold archive still has a direct check every three successful full passes.
    private const int ArchiveProbeGroups = 3;
    private static readonly TimeSpan PeriodicSweep = TimeSpan.FromSeconds(30);
    // Each sweep that finds new responses commits once per file; three seconds of appends share one commit.
    private static readonly TimeSpan MinimumSignalInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HotWriteWindow = TimeSpan.FromMinutes(10);

    private readonly TelemetryRepository _repository;
    private readonly Action? _notifyDataChanged;
    private readonly IReadOnlyList<string> _roots;
    private readonly bool _localArchiveListings;
    private uint _archiveProbeGroup;
    private readonly long _maximumBytesPerSweep;
    private readonly FixtureSources? _fixture;
    private readonly SafeSourceTreeScanner? _fixtureScanner;
    private readonly Dictionary<string, CodexResponseLedgerTracker> _trackers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _trackerOrder = new();
    private readonly SemaphoreSlim _sweepGate = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly object _statusGate = new();
    private readonly Dictionary<string, string> _failedSources = new(StringComparer.OrdinalIgnoreCase);
    // Tiering state is only touched by sweeps, which are serialized by _sweepGate.
    private readonly SourceFileTiering _tiering = new(
        TimeSpan.FromMilliseconds(FullSweepIntervalMilliseconds), HotWriteWindow);
    // Owned by the serialized sweeps (single writer). Loaded once and refreshed on read failure.
    private Dictionary<string, CodexResponseLedgerCheckpoint> _checkpointSnapshot = new(StringComparer.OrdinalIgnoreCase);
    private bool _checkpointsLoaded;
    private bool _previousMoreWorkPending;
    private string _state = "not_started";
    private DateTimeOffset? _lastSweepCompletedAt;
    private int _filesSeen;
    private int _filesFullyScanned;
    private int _filesPending;
    private int _filesBlank;
    private int _compressedFilesSeen;
    private int _compressedFilesUnread;
    private string? _lastError;

    public CodexResponseLedgerService(
        TelemetryRepository repository,
        IEnumerable<string?> roots,
        long maximumBytesPerSweep = 2L * 1024 * 1024 * 1024,
        Action? notifyDataChanged = null,
        FixtureSources? fixture = null)
    {
        _repository = repository;
        _notifyDataChanged = notifyDataChanged;
        _fixture = fixture;
        if (fixture is not null)
            _fixtureScanner = new SafeSourceTreeScanner(new SourcePathStatusRegistry(), fixture.SourceTreeAccess);
        _roots = roots
            .Where(static root => !string.IsNullOrWhiteSpace(root))
            .Select(static root => Path.GetFullPath(root!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _maximumBytesPerSweep = Math.Max(64L * 1024 * 1024, maximumBytesPerSweep);
        _localArchiveListings = fixture is null && OperatingSystem.IsWindows() && _roots.All(IsLocalNtfs);
        repository.ActiveSourcePathAdvanced += OnActiveSourcePathAdvanced;
    }

    private static bool IsLocalNtfs(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            return drive.DriveType == DriveType.Fixed && drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>When enabled, only recent, unfinished or named rollouts are checked between full sweeps.</summary>
    public bool ColdFileTiering { get; set; }

    /// <summary>Monotonic millisecond clock for the full-sweep interval; injectable for specs.</summary>
    internal Func<long> MonotonicMilliseconds { get; set; } = static () => Environment.TickCount64;

    // A notification can already have been consumed while the loop waits for
    // the write burst to finish. Keep it pending until the next sweep starts.
    private volatile bool _notified;
    internal bool CaughtUp(DateTimeOffset now)
    {
        lock (_statusGate)
            return !_notified && _state == "watching" && _filesSeen > 0 && _filesPending == _filesBlank
                && _failedSources.Count == 0 && _compressedFilesUnread == 0 && _lastSweepCompletedAt is { } at
                && at <= now && now - at <= PeriodicSweep * 2;
    }

    /// <summary>Wakes the loop; cheap and safe to call from any thread.</summary>
    public void NotifySourcesChanged()
    {
        _notified = true;
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    /// <summary>Optional timing sink: one entry per sweep.</summary>
    public TokenScope.Core.Monitoring.RuntimeOperationMetrics? Metrics { get; set; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        SetState("starting");
        while (!cancellationToken.IsCancellationRequested)
        {
            CodexResponseLedgerSweepResult? result = null;
            try
            {
                using (Metrics?.Measure("response_ledger.sweep"))
                    result = (await SweepLoopStepAsync(cancellationToken)).Result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                lock (_statusGate)
                {
                    _lastError = exception.GetType().Name + ": " + exception.Message;
                    _state = "degraded";
                }
            }

            if (result is { ResponsesInserted: > 0 } or { CompactionsInserted: > 0 })
            {
                try
                {
                    _notifyDataChanged?.Invoke();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    lock (_statusGate)
                    {
                        _lastError = "data-changed notification: " + exception.GetType().Name;
                    }
                }
            }

            try
            {
                if (result is { MoreWorkPending: true })
                {
                    // Backfill continues in bounded steps so live files and the
                    // rest of the service keep their share of the disk.
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                    continue;
                }

                await _signal.WaitAsync(PeriodicSweep, cancellationToken);
                await Task.Delay(MinimumSignalInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetState("stopped");
    }

    public async Task<CodexResponseLedgerSweepResult> SweepOnceAsync(
        CancellationToken cancellationToken = default)
    {
        await _sweepGate.WaitAsync(cancellationToken);
        try
        {
            return await SweepCoreAsync(MonotonicMilliseconds(), cancellationToken);
        }
        catch
        {
            _checkpointsLoaded = false;
            throw;
        }
        finally
        {
            _sweepGate.Release();
        }
    }

    /// <summary>One iteration of the RunAsync loop: full or hot sweep per the tiering rules.</summary>
    internal async Task<(CodexResponseLedgerSweepResult Result, bool FullSweep)> SweepLoopStepAsync(
        CancellationToken cancellationToken = default)
    {
        await _sweepGate.WaitAsync(cancellationToken);
        try
        {
            if (_previousMoreWorkPending) _tiering.RequireFull();
            var startedMilliseconds = MonotonicMilliseconds();
            var round = _tiering.Begin(startedMilliseconds);
            var fullSweep = !ColdFileTiering || round.Full;
            try
            {
                // Full and hot sweeps are timed apart: only then does a slow listing show.
                using var timed = Metrics?.Measure(fullSweep ? "response_ledger.sweep.full" : "response_ledger.sweep.hot");
                var result = fullSweep
                    ? await SweepCoreAsync(startedMilliseconds, cancellationToken, round.Named)
                    : await HotSweepCoreAsync(round.Named, cancellationToken);
                _previousMoreWorkPending = result.MoreWorkPending;
                return (result, fullSweep);
            }
            catch (Exception)
            {
                _checkpointsLoaded = false;
                _tiering.Fail();
                throw;
            }
        }
        finally
        {
            _sweepGate.Release();
        }
    }

    public async Task<CodexResponseLedgerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var counts = await _repository.GetCodexResponseLedgerCountsAsync(cancellationToken);
        lock (_statusGate)
        {
            return new CodexResponseLedgerStatus(
                true,
                _state,
                _lastSweepCompletedAt,
                _filesSeen,
                _filesFullyScanned,
                _filesPending,
                _compressedFilesUnread,
                _compressedFilesSeen - _compressedFilesUnread,
                counts.Responses,
                counts.WithModel,
                counts.Compactions,
                counts.ConflictingIds,
                counts.Invalid,
                counts.Copied,
                counts.Foreign,
                counts.Oversized,
                counts.First,
                counts.Last,
                _lastError)
            {
                FailedSources = _failedSources.Count,
                CompressedFilesSeen = _compressedFilesSeen
            };
        }
    }

    /// <summary>
    /// Source coverage for live views: in-memory file counts of the last
    /// sweep plus the oversized-line total of the scanned rollouts (one cheap
    /// aggregate over the checkpoint table, no ledger scan).
    /// </summary>
    public async Task<SourceCoverage> GetCoverageAsync(CancellationToken cancellationToken = default)
    {
        var oversized = await _repository.GetCodexResponseLedgerOversizedLinesAsync(cancellationToken);
        lock (_statusGate)
        {
            var plainSeen = _filesSeen - _compressedFilesSeen;
            var plainPending = _filesPending - _compressedFilesUnread - _filesBlank;
            var sources = new List<SourceCoverageEntry>
            {
                new(
                    "codex_jsonl",
                    _lastSweepCompletedAt is null ? "partial" : plainPending > 0 ? "partial" : "ok",
                    _lastSweepCompletedAt is null
                        ? "逐响应主账尚未完成首轮扫描。"
                        : $"已读到末尾 {plainSeen - _filesBlank - plainPending}/{plainSeen} 个 .jsonl；{plainPending} 个尚有未读字节（多为正在写入的会话）。"
                          + (_filesBlank > 0 ? $"另有 {_filesBlank} 个末尾是一段空字节（多为断电时没写成），那一段没有内容可读。" : "")),
                new(
                    "codex_zst",
                    _lastSweepCompletedAt is null
                        ? "partial"
                        : _compressedFilesUnread == 0 ? "ok" : _failedSources.Count > 0 ? "unreadable" : "partial",
                    _lastSweepCompletedAt is null
                        ? "逐响应主账尚未完成首轮扫描。"
                        : $"已读 {_compressedFilesSeen - _compressedFilesUnread}/{_compressedFilesSeen} 个 .jsonl.zst；"
                          + $"{_compressedFilesUnread} 个未读（含读取失败 {_failedSources.Count} 个，下轮重试）。")
            };
            return new SourceCoverage(
                new SourceCoverageUnreadFiles(_compressedFilesUnread, oversized),
                sources);
        }
    }

    internal static IEnumerable<FileInfo> EnumerateRollouts(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        // Preserve the input to the later time sort, including ties at the byte budget.
        // Keep both groups in enumeration order, plain before archive within each root.
        var archives = new List<FileInfo>();
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            if (file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                yield return file;
            else if (RolloutLineReader.IsCompressedRollout(file.Name))
                archives.Add(file);
        }
        foreach (var archive in archives) yield return archive;
    }

    private async Task<CodexResponseLedgerSweepResult> SweepCoreAsync(
        long startedMilliseconds,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? namedPaths = null)
    {
        SetState("scanning");
        var rollouts = new List<FileInfo>();
        using (Metrics?.Measure("response_ledger.list_files"))
        {
            foreach (var root in _roots)
            {
                if (_fixtureScanner is not null)
                {
                    if (Directory.Exists(root))
                        rollouts.AddRange(_fixtureScanner.Scan(root, "*.jsonl*", "response-ledger",
                            cancellationToken, path => path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                                || RolloutLineReader.IsCompressedRollout(path)).Files);
                    continue;
                }
                if (!Directory.Exists(root))
                {
                    continue;
                }

                rollouts.AddRange(EnumerateRollouts(root));
            }
        }

        Dictionary<string, CodexResponseLedgerCheckpoint> checkpoints;
        if (_checkpointsLoaded)
        {
            checkpoints = _checkpointSnapshot;
        }
        else
        {
            await _repository.RereadOversizedResponseSourcesOnceAsync(cancellationToken);
            using (Metrics?.Measure("response_ledger.checkpoints"))
                checkpoints = await _repository.GetCodexResponseLedgerCheckpointsAsync(cancellationToken);
            _checkpointSnapshot = checkpoints;
            _checkpointsLoaded = true;
        }
        var pending = new List<FileInfo>();
        HashSet<FileInfo>? retired = null;
        int reusedArchives = 0;
        var allowListings = ColdFileTiering && _localArchiveListings && namedPaths is not null;
        var named = namedPaths is { Count: > 0 } ? namedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var coldBefore = DateTime.UtcNow - HotWriteWindow;
        using (Metrics?.Measure("response_ledger.compare_files"))
        {
            foreach (var file in rollouts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = file.FullName;
                checkpoints.TryGetValue(path, out var checkpoint);
                // Directory entries can lag an open writer. Restrict reuse to
                // unchanged, previously listed, finished compressed archives.
                if (allowListings && checkpoint is { Completed: true } &&
                    RolloutLineReader.IsCompressedRollout(path) &&
                    (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path) % ArchiveProbeGroups != _archiveProbeGroup &&
                    _tiering.TryGetListed(path, out _) && !_tiering.HotFiles.ContainsKey(path) &&
                    !_failedSources.ContainsKey(path) && named?.Contains(path) != true &&
                    file.Exists && file.CreationTimeUtc < coldBefore && file.LastWriteTimeUtc < coldBefore &&
                    checkpoint.FileLength == file.Length && checkpoint.LastWriteUtc == file.LastWriteTimeUtc)
                {
                    reusedArchives++;
                    continue;
                }

                if (_fixtureScanner is null) file.RefreshLive();
                if (!file.Exists && ConfirmedRemoved(path))
                {
                    (retired ??= []).Add(file);
                    continue;
                }
                if (checkpoint is { Completed: true } && file.Exists &&
                    checkpoint.FileLength == file.Length && checkpoint.LastWriteUtc == file.LastWriteTimeUtc &&
                    !_failedSources.ContainsKey(path))
                    continue;
                // Unfinished, but this generation's unterminated tail was already read in full.
                if (IsQuietTail(file, checkpoint))
                    continue;

                pending.Add(file);
            }
        }
        if (retired is not null) rollouts.RemoveAll(retired.Contains);
        KeepQuietTails(rollouts);
        // A source may be archived between listing and opening, or after a
        // previous read failure. Don't keep a dead path in every hot round.
        if (_failedSources.Count != 0)
        {
            foreach (var path in _failedSources.Keys.ToArray())
            {
                if (rollouts.Any(f => f.FullName.Equals(path, StringComparison.OrdinalIgnoreCase))
                    || !ConfirmedRemoved(path)) continue;
                lock (_statusGate) _failedSources.Remove(path);
            }
        }

        // Live files first, then the backlog newest first.
        pending.Sort(static (left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));
        var filesRead = 0;
        var filesFailed = 0;
        long bytesRead = 0, tailBytes = 0;
        int inserted = 0, present = 0, compactions = 0, conflicts = 0;
        var morePending = false;
        foreach (var file in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytesRead >= _maximumBytesPerSweep)
            {
                morePending = true;
                break;
            }

            checkpoints.TryGetValue(file.FullName, out var checkpoint);
            try
            {
                using var read = Metrics?.Measure("response_ledger.full_file");
                var outcome = await ReadFileAsync(file, checkpoint, cancellationToken);
                if (outcome.Checkpoint is { } saved) checkpoints[saved.SourcePath] = saved;
                filesRead++;
                bytesRead += outcome.BytesRead;
                // Counted, but not against the budget: without a reliable generation an
                // unchanged tail is read every round, and it must not hold back other files.
                tailBytes += outcome.TailBytes;
                inserted += outcome.Inserted;
                present += outcome.Present;
                compactions += outcome.Compactions;
                conflicts += outcome.Conflicts;
                lock (_statusGate)
                {
                    _failedSources.Remove(file.FullName);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A moved, locked, truncated or corrupt source fails alone and
                // is retried on the next sweep; its tracker is rebuilt.
                filesFailed++;
                ForgetTracker(file.FullName);
                lock (_statusGate)
                {
                    _failedSources[file.FullName] = exception.GetType().Name;
                    _lastError = exception.GetType().Name + " reading " + file.Name;
                }
            }
        }

        // Successful reads returned the cursor committed with their batch.
        // A failed file may have committed earlier chunks before the failure.
        if (filesFailed > 0)
        {
            using var refresh = Metrics?.Measure("response_ledger.checkpoints");
            checkpoints = await _repository.GetCodexResponseLedgerCheckpointsAsync(cancellationToken);
            _checkpointSnapshot = checkpoints;
            _checkpointsLoaded = true;
        }
        bool IsComplete(FileInfo file) =>
            !_failedSources.ContainsKey(file.FullName) && checkpoints.TryGetValue(file.FullName, out var checkpoint)
            && checkpoint.Completed && file.Exists && checkpoint.FileLength == file.Length
            && checkpoint.LastWriteUtc == file.LastWriteTimeUtc;
        var fully = rollouts.Count(IsComplete);
        var compressedSeen = rollouts.Count(static file => RolloutLineReader.IsCompressedRollout(file.FullName));
        var compressedUnread = rollouts.Count(file =>
            RolloutLineReader.IsCompressedRollout(file.FullName)
            && !IsComplete(file));
        var blank = rollouts.Count(file => _blankTails.Contains(file.FullName) && !IsComplete(file));
        var completedAt = DateTimeOffset.UtcNow;
        lock (_statusGate)
        {
            _filesSeen = rollouts.Count;
            _filesFullyScanned = fully;
            _filesPending = rollouts.Count - fully;
            _filesBlank = blank;
            _compressedFilesSeen = compressedSeen;
            _compressedFilesUnread = compressedUnread;
            _lastSweepCompletedAt = completedAt;
            _state = morePending ? "backfilling" : filesFailed > 0 ? "degraded" : "watching";
        }
        if (ColdFileTiering)
        {
            _checkpointSnapshot = checkpoints;
            _tiering.CompleteFull(startedMilliseconds, completedAt.UtcDateTime,
                rollouts.Select(file => new SourceFileSeen(
                    file.FullName,
                    file.LastWriteTimeUtc,
                    !IsComplete(file))),
                completedMilliseconds: MonotonicMilliseconds());
            _archiveProbeGroup = (_archiveProbeGroup + 1) % ArchiveProbeGroups;
        }

        return new CodexResponseLedgerSweepResult(
            rollouts.Count,
            filesRead,
            bytesRead + tailBytes,
            inserted,
            present,
            compactions,
            morePending)
        {
            ResponseConflicts = conflicts,
            FilesFailed = filesFailed,
            ArchiveListingsReused = reusedArchives
        };
    }

    private async Task<CodexResponseLedgerSweepResult> HotSweepCoreAsync(
        IReadOnlyList<string> namedPaths,
        CancellationToken cancellationToken)
    {
        SetState("scanning");
        var listed = _tiering.ListedFiles;
        var listedCount = _tiering.ListedCount;
        string[] failedPaths;
        lock (_statusGate)
        {
            failedPaths = _failedSources.Keys.ToArray();
        }
        // A failed source is retried every round, exactly as a full sweep retries it.
        var candidates = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _tiering.HotFiles.Keys.Concat(failedPaths).Concat(namedPaths))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidates.ContainsKey(path)) continue;
            // A known source keeps the spelling its checkpoint was stored under, whatever the caller's.
            var file = new FileInfo(_checkpointSnapshot.TryGetValue(path, out var known) ? known.SourcePath : path);
            file.Refresh();
            if (file.Exists)
                candidates[file.FullName] = file;
        }

        // A named path the last full listing did not have is a new file: the snapshot holds no
        // checkpoint for it until this service writes one.
        var pending = new List<(FileInfo File, CodexResponseLedgerCheckpoint? Checkpoint)>();
        foreach (var file in candidates.Values)
        {
            _checkpointSnapshot.TryGetValue(file.FullName, out var checkpoint);
            if (checkpoint is { Completed: true }
                && checkpoint.FileLength == file.Length
                && checkpoint.LastWriteUtc == file.LastWriteTimeUtc
                && !_failedSources.ContainsKey(file.FullName))
            {
                continue;
            }
            if (IsQuietTail(file, checkpoint))
            {
                continue;
            }
            pending.Add((file, checkpoint));
        }

        // Live files first, then the backlog newest first.
        pending.Sort(static (left, right) => right.File.LastWriteTimeUtc.CompareTo(left.File.LastWriteTimeUtc));
        var filesRead = 0;
        var filesFailed = 0;
        long bytesRead = 0, tailBytes = 0;
        int inserted = 0, present = 0, compactions = 0, conflicts = 0;
        var morePending = false;
        var refreshed = false;
        foreach (var (file, checkpoint) in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytesRead >= _maximumBytesPerSweep)
            {
                morePending = true;
                break;
            }

            try
            {
                var outcome = await ReadFileAsync(file, checkpoint, cancellationToken);
                if (outcome.Checkpoint is { } saved)
                {
                    _checkpointSnapshot[saved.SourcePath] = saved;
                    refreshed = true;
                }
                filesRead++;
                bytesRead += outcome.BytesRead;
                tailBytes += outcome.TailBytes;
                inserted += outcome.Inserted;
                present += outcome.Present;
                compactions += outcome.Compactions;
                conflicts += outcome.Conflicts;
                lock (_statusGate)
                {
                    _failedSources.Remove(file.FullName);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                filesFailed++;
                ForgetTracker(file.FullName);
                lock (_statusGate)
                {
                    _failedSources[file.FullName] = exception.GetType().Name;
                    _lastError = exception.GetType().Name + " reading " + file.Name;
                }
            }
        }

        if (filesFailed > 0)
        {
            using var refresh = Metrics?.Measure("response_ledger.checkpoints");
            _checkpointSnapshot = await _repository.GetCodexResponseLedgerCheckpointsAsync(cancellationToken);
            refreshed = true;
        }
        int fully = 0, compressedUnread = 0, blank = 0;
        if (refreshed)
        {
            bool IsComplete(SourceFileSeen file) => !_failedSources.ContainsKey(file.Path) &&
                _checkpointSnapshot.TryGetValue(file.Path, out var checkpoint) && checkpoint.Completed;
            fully = listed.Values.Count(IsComplete);
            compressedUnread = listed.Values.Count(file =>
                RolloutLineReader.IsCompressedRollout(file.Path) && !IsComplete(file));
            blank = listed.Values.Count(file => _blankTails.Contains(file.Path) && !IsComplete(file));
        }
        lock (_statusGate)
        {
            if (refreshed)
            {
                _filesFullyScanned = fully;
                _filesPending = listedCount - fully;
                _filesBlank = blank;
                _compressedFilesUnread = compressedUnread;
            }
            _lastSweepCompletedAt = DateTimeOffset.UtcNow;
            _state = morePending ? "backfilling" : filesFailed > 0 ? "degraded" : "watching";
        }

        return new CodexResponseLedgerSweepResult(
            listedCount,
            filesRead,
            bytesRead + tailBytes,
            inserted,
            present,
            compactions,
            morePending)
        {
            ResponseConflicts = conflicts,
            FilesFailed = filesFailed
        };
    }

    private bool ConfirmedRemoved(string path)
    {
        if (_fixture is not null && !_fixture.AllowsSourcePath(path)) return false;
        // FileInfo.Exists also returns false for access errors and offline
        // volumes. Only retire a missing file under a reachable directory.
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException)
        {
            return Directory.Exists(Path.GetDirectoryName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void OnActiveSourcePathAdvanced(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException
            or PathTooLongException or System.Security.SecurityException)
        {
            return;
        }
        if (!IsUnderSourceRoot(fullPath)) return;
        if (_fixture is not null && !_fixture.AllowsSourcePath(fullPath)) return;
        _tiering.Name(fullPath);
    }

    private bool IsUnderSourceRoot(string fullPath)
    {
        foreach (var root in _roots)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(root);
            if (!fullPath.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)) continue;
            if (fullPath.Length == trimmed.Length) return true;
            if (trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar))
                return true;
            var next = fullPath[trimmed.Length];
            if (next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar) return true;
        }
        return false;
    }

    // BytesRead is the cursor's advance; TailBytes the unterminated bytes read after it.
    private async Task<(long BytesRead, long TailBytes, int Inserted, int Present, int Compactions, int Conflicts,
        CodexResponseLedgerCheckpoint? Checkpoint)> ReadFileAsync(
        FileInfo file,
        CodexResponseLedgerCheckpoint? checkpoint,
        CancellationToken cancellationToken)
    {
        // Every read decides afresh whether the file is quiet.
        _quietTails.Remove(file.FullName);
        _blankTails.Remove(file.FullName);
        file.Refresh();
        var physicalLength = file.Length;
        var lastWrite = file.LastWriteTimeUtc;
        var compressed = RolloutLineReader.IsCompressedRollout(file.FullName);
        if (!_trackers.TryGetValue(file.FullName, out var tracker)
            || checkpoint is null
            || compressed
            || tracker.ProcessedOffset != checkpoint.ByteOffset
            || tracker.ProcessedOffset > physicalLength)
        {
            // No live per-file state for this offset: rebuild it from byte 0.
            ForgetTracker(file.FullName);
            tracker = new CodexResponseLedgerTracker(file.FullName);
        }

        RememberTracker(file.FullName, tracker);
        var startOffset = tracker.ProcessedOffset;
        // Events the prefilter or the oversized-line callback reported while
        // the reader was looking for the next returned line; they precede it.
        var precedingEvents = new List<string>();
        var options = new RolloutReadOptions
        {
            StartOffset = startOffset,
            Prefilter = line => CodexResponseLedgerTracker.IsCandidateLine(
                line,
                () => precedingEvents.Add(CompactedMarkerEvent)),
            OnOversizedLine = oversized => precedingEvents.Add(OversizedEventPrefix + oversized.RecordType)
        };
        int inserted = 0, present = 0, compactions = 0, conflicts = 0;
        var batch = new CodexResponseLedgerBatch();
        var linesSinceFlush = 0;
        bool completed;
        long tailBytes;
        SourceGeneration? quiet = null;
        await using (var reader = RolloutLineReader.Open(_fixture?.RequireSourcePath(file.FullName) ?? file.FullName, options))
        {
            // Taken on the handle the bytes come from, before the first of them.
            var before = reader.TryReadGeneration();
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                ApplyPrecedingEvents(tracker, precedingEvents, batch);
                tracker.ProcessLine(line.Text, line.ByteOffset, batch);
                tracker.ProcessedOffset = reader.Offset;
                if (++linesSinceFlush >= FlushEveryLines)
                {
                    var partial = await _repository.ApplyCodexResponseLedgerBatchAsync(
                        tracker, batch, physicalLength, lastWrite, completed: false, cancellationToken);
                    Accumulate(partial);
                    batch = new CodexResponseLedgerBatch();
                    linesSinceFlush = 0;
                }
            }

            ApplyPrecedingEvents(tracker, precedingEvents, batch);
            tracker.ProcessedOffset = reader.Offset;
            completed = reader.EndOfStream && reader.IncompleteTailBytes == 0;
            // Read to the end but holding no newline yet: counted, never committed.
            tailBytes = reader.IncompleteTailBytes;
            if (!compressed && reader.EndOfStream && reader.IncompleteTailIsBlank) _blankTails.Add(file.FullName);
            // The read reached the end of one generation that stayed put while it was read, and
            // what follows the cursor holds no newline: reading it again finds the same tail.
            // Without a reliable generation the file is read again every pass, as before
            // (even a same-size rewrite can add a newline).
            if (reader.EndOfStream && tailBytes > 0 && before is { } seen
                && seen.Length == physicalLength && seen.LastWriteTime == lastWrite.ToFileTimeUtc()
                && seen.Length == reader.Offset + tailBytes && reader.TryReadGeneration() == seen)
            {
                quiet = seen;
            }
            // An open writer may leave a fragment for hours. No complete line consumed means
            // no new batch or cursor to commit.
            if (!compressed && reader.EndOfStream && reader.IncompleteTailBytes > 0 &&
                reader.LinesRead == 0 && reader.IncompleteTailBytes == physicalLength - startOffset &&
                checkpoint is { Completed: false } && checkpoint.ByteOffset == startOffset &&
                checkpoint.FileLength == physicalLength && checkpoint.LastWriteUtc == lastWrite &&
                checkpoint.RecordsSeen == tracker.Stats.RecordsSeen)
            {
                // The durable checkpoint already describes this read: keep it, unwritten.
                if (quiet is { } same) _quietTails[file.FullName] = new QuietTail(same, checkpoint);
                return (0, tailBytes, 0, 0, 0, 0, null);
            }
        }

        var written = await _repository.ApplyCodexResponseLedgerBatchAsync(
            tracker, batch, physicalLength, lastWrite, completed, cancellationToken);
        Accumulate(written);
        // Remembered only once the unfinished checkpoint this read leaves is committed.
        if (quiet is { } generation && written.Checkpoint is { Completed: false } saved)
            _quietTails[file.FullName] = new QuietTail(generation, saved);
        return (Math.Max(0, tracker.ProcessedOffset - startOffset), tailBytes, inserted, present, compactions, conflicts,
            written.Checkpoint);

        void Accumulate(CodexResponseLedgerWriteResult result)
        {
            inserted += result.ResponsesInserted;
            present += result.ResponsesAlreadyPresent;
            compactions += result.CompactionsInserted;
            conflicts += result.ResponseConflicts;
        }
    }

    private const string CompactedMarkerEvent = "compacted-marker";
    private const string OversizedEventPrefix = "oversized:";

    private static void ApplyPrecedingEvents(
        CodexResponseLedgerTracker tracker,
        List<string> events,
        CodexResponseLedgerBatch batch)
    {
        foreach (var item in events)
        {
            if (item == CompactedMarkerEvent)
            {
                tracker.ProcessCompactedMarker(batch);
            }
            else
            {
                var recordType = item[OversizedEventPrefix.Length..];
                tracker.ProcessSkippedOversizedLine(recordType.Length == 0 ? null : recordType, batch);
            }
        }

        events.Clear();
    }

    private void RememberTracker(string path, CodexResponseLedgerTracker tracker)
    {
        if (_trackers.ContainsKey(path))
        {
            _trackerOrder.Remove(path);
        }

        _trackers[path] = tracker;
        _trackerOrder.AddFirst(path);
        while (_trackerOrder.Count > MaximumTrackedFiles)
        {
            var oldest = _trackerOrder.Last!.Value;
            _trackerOrder.RemoveLast();
            _trackers.Remove(oldest);
        }
    }

    private void ForgetTracker(string path)
    {
        if (_trackers.Remove(path))
        {
            _trackerOrder.Remove(path);
        }
    }

    private void SetState(string state)
    {
        lock (_statusGate)
        {
            _state = state;
            if (state == "scanning") _notified = false;
        }
    }
}
