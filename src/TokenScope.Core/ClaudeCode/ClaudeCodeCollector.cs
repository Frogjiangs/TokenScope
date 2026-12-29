using System.Diagnostics;
using TokenScope.Core.IO;
using TokenScope.Core.Configuration;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeCodeCollectorStatus(
    string State,
    IReadOnlyList<string> ProjectRoots,
    int FilesTracked,
    DateTimeOffset? LastScanAt,
    DateTimeOffset? LastDataAt,
    long RecordsIngested,
    string? LastError)
{
    /// <summary>Every followed root with why it is followed and what was found there.</summary>
    public IReadOnlyList<ClaudeRootStatus> Roots { get; init; } = [];

    /// <summary>The T3 Code homes inspected for Claude provider instances.</summary>
    public IReadOnlyList<ClaudeT3HomeStatus> T3Homes { get; init; } = [];

    public IReadOnlyList<string> DiscoveryIssues { get; init; } = [];

    public ClaudeAttributionRuntime? Attribution { get; init; }

    /// <summary>The first pass or a budget-limited transcript replay has not caught up yet.</summary>
    public bool TranscriptScanPending { get; init; }

    /// <summary>
    /// Every log that could be found was read to its end. Otherwise a count is only a part, wherever it is shown.
    /// Nothing is missing from a folder that does not exist.
    /// </summary>
    internal bool LogsRead => this is { LastError: null, TranscriptScanPending: false, LastScanAt: not null, State: "watching" or "ready" }
        && DiscoveryIssues.Count == 0
        && Roots.All(static root => root.State is "ok" or "missing" && root.DeepDirectoriesSkipped == 0);
}

/// <summary>
/// One transcript root as diagnostics show it. <see cref="State"/> is
/// "ok", "missing" (the folder does not exist; nothing stored from it is
/// removed) or "unreadable".
/// </summary>
public sealed record ClaudeRootStatus(
    string Key,
    string ConfigDirectory,
    string ProjectsPath,
    IReadOnlyList<ClaudeRootSource> Sources,
    bool IsT3InstanceDirectory,
    string State,
    int FilesFound,
    long FilesTracked,
    long Messages,
    long SharedMessages,
    long OwnerRecords,
    int DeepDirectoriesSkipped,
    string? Issue)
{
    /// <summary>For a T3 instance directory: the account it maps to, if its identity is unambiguous.</summary>
    public ClaudeInstanceMapping? InstanceMapping { get; init; }
}

public sealed record ClaudeAttributionRuntime(
    string Rules,
    bool InstanceDirectory,
    long Pending,
    DateTimeOffset? LastRefreshAt,
    int LastProcessed);

public sealed class ClaudeCodeCollectorOptions
{
    /// <summary>Finds the roots to follow; called again every <see cref="DiscoveryInterval"/>.</summary>
    public Func<ClaudeRootDiscovery>? Discover { get; init; }
    public FixtureSources? Fixture { get; init; }

    /// <summary>The attribution rules in force; read on every scan.</summary>
    public Func<ClaudeAttributionOptions>? Attribution { get; init; }

    public TimeSpan DiscoveryInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Most responses whose attribution is re-evaluated per scan.</summary>
    public int AttributionBatch { get; init; } = 20_000;
}

/// <summary>
/// Follows Claude Code transcripts under every Claude root on this machine:
/// <c>~/.claude/projects</c>, the config directory of every T3 Code Claude
/// provider instance, directories listed in settings and an inherited
/// CLAUDE_CONFIG_DIR, which only ever adds a root. Transcripts are
/// append-only, so a stored byte offset per file is enough to resume after
/// any downtime: the first scan after a restart reads everything written
/// while TokenScope was not running, and nothing is estimated or
/// interpolated. A response seen in several roots is stored once.
/// </summary>
public sealed partial class ClaudeCodeCollector : IAsyncDisposable
{
    private const int ReadChunkBytes = 32 * 1024 * 1024;
    private const int MaximumLineBytes = 16 * 1024 * 1024;
    private const long ScanByteBudget = 256L * 1024 * 1024;

    /// <summary>
    /// Folder levels below a projects root that are searched. The deepest
    /// layout Claude Code writes today is five
    /// (project/session/subagents/workflows/wf_*); anything deeper than this
    /// limit is counted in <see cref="ClaudeRootStatus.DeepDirectoriesSkipped"/>.
    /// </summary>
    private const int MaximumDirectoryDepth = 12;

    private static readonly TimeSpan ActivePollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RootStatsInterval = TimeSpan.FromSeconds(30);
    // The watchers name changed and new transcripts at once; the full round is the fallback for a
    // missed notification, at the same interval as the Codex readers.
    private const long FullPassIntervalMilliseconds = 30_000;
    private static readonly TimeSpan HotFileWindow = TimeSpan.FromMinutes(10);
    private readonly ClaudeCodeStore _store;
    private readonly FixtureSources? _fixture;
    private readonly Func<ClaudeRootDiscovery> _discover;
    private readonly Func<ClaudeAttributionOptions> _attribution;
    private readonly TimeSpan _discoveryInterval;
    private readonly int _attributionBatch;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _changeSignal = new(0, int.MaxValue);
    private Dictionary<string, LegacyOwnerCheck>? _legacyOwnerChecks;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _watcherGate = new();
    private ClaudeRootDiscovery _discovery;
    private long _discoveredAtTimestamp;
    private volatile bool _rediscover;
    private IReadOnlyList<ClaudeRootStatus> _rootStatuses = [];
    private IReadOnlyList<ClaudeRootStoreStats> _rootStats = [];
    private IReadOnlyList<ClaudeInstanceMapping> _instanceMappings = [];
    private long _rootStatsAtTimestamp;
    private long _identityAtTimestamp;
    private ClaudeAttributionRuntime? _attributionRuntime;
    private DateTimeOffset? _lastScanAt;
    private DateTimeOffset? _lastDataAt;
    private long _recordsIngested;
    private int _filesTracked;
    private string? _lastError;
    private string _state = "not_started";
    private bool _transcriptScanPending = true;
    private readonly SourceFileTiering _tiering = new(
        TimeSpan.FromMilliseconds(FullPassIntervalMilliseconds), HotFileWindow, unlistedNameForcesFull: true);
    private readonly ClaudeFolderListings _folders = new();
    private int _watcherError;
    private bool _lastRoundBudgetExhausted;
    private HashSet<string>? _lastFullRoots;
    private IReadOnlyDictionary<string, ClaudeFileState>? _lastFileStates;

    public ClaudeCodeCollector(ClaudeCodeStore store, IReadOnlyList<string>? projectRoots = null,
        string? desktopDataRoot = null)
        : this(
            store,
            new ClaudeCodeCollectorOptions
            {
                Discover = projectRoots is null
                    ? null
                    : () => ClaudeProjectRootDiscovery.Explicit(projectRoots)
            })
    {
        // Retain the optional desktop argument for already-published desktop hosts.
    }

    public ClaudeCodeCollector(ClaudeCodeStore store, ClaudeCodeCollectorOptions options)
    {
        _store = store;
        _fixture = options.Fixture;
        _discover = options.Discover
                    ?? (() => ClaudeProjectRootDiscovery.Discover(ClaudeRootDiscoveryOptions.FromEnvironment()));
        _attribution = options.Attribution ?? (() => new ClaudeAttributionOptions(InstanceDirectory: true));
        _discoveryInterval = options.DiscoveryInterval;
        _attributionBatch = Math.Max(1, options.AttributionBatch);
        _discovery = _discover();
        _discoveredAtTimestamp = Stopwatch.GetTimestamp();
    }

    internal Monitoring.RuntimeOperationMetrics? Metrics { get; set; }

    /// <summary>
    /// When enabled, the RunAsync loop checks only recent, unfinished or
    /// watcher-named transcripts between full passes.
    /// </summary>
    public bool ColdFileTiering { get; set; }

    /// <summary>Monotonic millisecond clock for the full-pass interval; injectable for specs.</summary>
    internal Func<long> MonotonicMilliseconds { get; set; } = static () => Environment.TickCount64;

    /// <summary>Byte budget per incremental pass; specs may lower it to exercise exhaustion.</summary>
    internal long MaximumBytesPerPass { get; set; } = ScanByteBudget;

    /// <summary>How many folders the full rounds have listed; specs tell by it that one was not listed again.</summary>
    internal long FoldersListed => _folders.Listed;

    public event EventHandler? DataChanged;

    public IReadOnlyList<string> ProjectRoots =>
        Volatile.Read(ref _discovery).Roots.Select(static root => root.ProjectsPath).ToArray();

    /// <summary>
    /// The union of roots on this machine, as the running collector finds
    /// them (kept for callers of the earlier single-root API).
    /// </summary>
    public static IReadOnlyList<string> ResolveProjectRoots() =>
        ClaudeProjectRootDiscovery.Discover(ClaudeRootDiscoveryOptions.FromEnvironment())
            .Roots.Select(static root => root.ProjectsPath).ToArray();

    /// <summary>Re-reads the root list and attribution rules on the next scan (settings changed).</summary>
    public void RequestRefresh()
    {
        _rediscover = true;
        _changeSignal.Release();
    }

    public ClaudeCodeCollectorStatus GetStatus()
    {
        var discovery = Volatile.Read(ref _discovery);
        return new ClaudeCodeCollectorStatus(
            Volatile.Read(ref _state),
            discovery.Roots.Select(static root => root.ProjectsPath).ToArray(),
            Volatile.Read(ref _filesTracked),
            _lastScanAt,
            _lastDataAt,
            Interlocked.Read(ref _recordsIngested),
            Volatile.Read(ref _lastError))
        {
            Roots = Volatile.Read(ref _rootStatuses),
            T3Homes = discovery.T3Homes,
            DiscoveryIssues = discovery.Issues,
            Attribution = Volatile.Read(ref _attributionRuntime),
            TranscriptScanPending = Volatile.Read(ref _transcriptScanPending)
        };
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var passes = new ClaudeScanPasses(_store.DatabasePath, Metrics);
        StartWatchers(Volatile.Read(ref _discovery));
        Volatile.Write(ref _state, "catching_up");
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunLoopRoundAsync(passes, cancellationToken);
                Volatile.Write(ref _state, "watching");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Keep following transcripts; the next pass retries from the
                // last committed offset, so nothing is lost or double counted.
                Volatile.Write(ref _lastError, $"{exception.GetType().Name}: {exception.Message}");
                Volatile.Write(ref _state, "degraded");
            }

            var recentlyActive = _lastDataAt is { } last
                                 && DateTimeOffset.UtcNow - last < ActiveWindow;
            try
            {
                await _changeSignal.WaitAsync(
                    recentlyActive ? ActivePollInterval : IdlePollInterval,
                    cancellationToken);
                // Collapse a burst of change notifications into one scan.
                await Task.Delay(TimeSpan.FromMilliseconds(2500), cancellationToken);
                while (_changeSignal.CurrentCount > 0)
                {
                    await _changeSignal.WaitAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        Volatile.Write(ref _state, "stopped");
    }

    /// <summary>Reads every transcript forward from its stored offset.</summary>
    public async Task<long> ScanAsync(CancellationToken cancellationToken = default) =>
        (await ScanCoreAsync(fromStart: false, cancellationToken)).Records;

    /// <summary>
    /// Reads every transcript again from its first byte. Rows are keyed by
    /// message id and merged, so this only adds what an earlier pass missed
    /// and never counts anything twice.
    /// </summary>
    public async Task<ClaudeRescanResult> RescanAllAsync(CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var before = await _store.GetTotalsAsync(cancellationToken: cancellationToken, includeAllModels: true);
        var (files, bytes, records) = await ScanCoreAsync(fromStart: true, cancellationToken);
        var after = await _store.GetTotalsAsync(cancellationToken: cancellationToken, includeAllModels: true);
        static long Tokens(ClaudeTotalsRow totals) =>
            totals.InputTokens + totals.OutputTokens + totals.CacheWriteTokens + totals.CacheReadTokens;
        return new ClaudeRescanResult(
            files,
            bytes,
            records,
            after.Messages - before.Messages,
            Tokens(after) - Tokens(before),
            after.CostUsd - before.CostUsd,
            watch.Elapsed.TotalMilliseconds,
            DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// One iteration of the RunAsync loop under the cold-file tiering rules:
    /// picks a full or hot round, times it, and reports which one ran.
    /// </summary>
    internal async Task<(int Files, long Records, bool FullPass)> ScanLoopStepAsync(
        CancellationToken cancellationToken = default)
    {
        using var passes = new ClaudeScanPasses(_store.DatabasePath, Metrics);
        return await RunLoopRoundAsync(passes, cancellationToken);
    }

    /// <summary>Spec hook: records a watcher-named path or error as the live watchers would.</summary>
    internal void SimulateWatcherEvent(string? namedPath = null, bool error = false)
    {
        NameTranscript(namedPath);

        if (error)
        {
            Interlocked.Exchange(ref _watcherError, 1);
        }
    }

    private void NameTranscript(string? path)
    {
        // Only a path under a root that is read now can ever be listed: a name from anywhere else
        // would ask for a full round every time without that round finding the file.
        if (path is not null && ColdFileTiering && _fixture is null
            && path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && Volatile.Read(ref _discovery).Roots.Any(root => IsUnderProjectsRoot(path, root.ProjectsPath)))
        {
            _tiering.Name(path);
        }
    }

    private async Task<(int Files, long Records, bool FullPass)> RunLoopRoundAsync(
        ClaudeScanPasses passes,
        CancellationToken cancellationToken)
    {
        await _scanGate.WaitAsync(cancellationToken);
        try
        {
            var tiering = ColdFileTiering && _fixture is null;
            try
            {
                var watcherError = Interlocked.Exchange(ref _watcherError, 0) != 0;
                var discovery = RefreshDiscovery();
                var startedMilliseconds = 0L;
                var round = new SourceFileRound(Full: true, Named: Array.Empty<string>());
                if (tiering)
                {
                    if (watcherError || _lastRoundBudgetExhausted
                        || Volatile.Read(ref _transcriptScanPending)
                        || _legacyOwnerChecks is { Count: > 0 } checks
                           && checks.Keys.Any(path => _tiering.TryGetListed(path, out _))
                        || _lastFileStates is null || _lastFullRoots is null
                        || !_lastFullRoots.SetEquals(discovery.Roots.Select(static root => root.ProjectsPath)))
                    {
                        _tiering.RequireFull();
                    }

                    startedMilliseconds = MonotonicMilliseconds();
                    round = _tiering.Begin(startedMilliseconds);
                }

                var fullPass = round.Full;
                using (Metrics?.Measure(fullPass ? "claude.pass.full" : "claude.pass.hot"))
                {
                    var result = fullPass
                        ? await RunFullRoundAsync(discovery, fromStart: false, passes, startedMilliseconds, cancellationToken)
                        : await RunHotRoundAsync(discovery, passes, round.Named, cancellationToken);
                    return (result.Files, result.Records, fullPass);
                }
            }
            catch
            {
                if (tiering) _tiering.Fail();
                throw;
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<(int Files, long Bytes, long Records)> ScanCoreAsync(
        bool fromStart,
        CancellationToken cancellationToken,
        ClaudeScanPasses? passes = null)
    {
        await _scanGate.WaitAsync(cancellationToken);
        try
        {
            var tiering = ColdFileTiering && _fixture is null;
            try
            {
                // Every round takes the watcher signals; a one-shot scan
                // is always a full round and discards them.
                Interlocked.Exchange(ref _watcherError, 0);
                var discovery = RefreshDiscovery();
                var startedMilliseconds = 0L;
                if (tiering)
                {
                    startedMilliseconds = MonotonicMilliseconds();
                    _tiering.Begin(startedMilliseconds);
                }

                var result = await RunFullRoundAsync(discovery, fromStart, passes, startedMilliseconds, cancellationToken);
                return result;
            }
            catch
            {
                if (tiering) _tiering.Fail();
                throw;
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<(int Files, long Bytes, long Records)> RunFullRoundAsync(
        ClaudeRootDiscovery discovery,
        bool fromStart,
        ClaudeScanPasses? passes,
        long fullPassStarted,
        CancellationToken cancellationToken)
    {
        var tiering = ColdFileTiering && _fixture is null;
        await SyncIdentityRootsAsync(discovery, passes, cancellationToken);

        // The parts of a full round are timed apart, so a slow one shows where it is slow.
        var timedStates = Metrics?.Measure("claude.full.states");
        var states = await _store.GetFileStatesAsync(cancellationToken);
        if (_legacyOwnerChecks is null || fromStart)
            _legacyOwnerChecks = await _store.LegacyOwnerChecksAsync(cancellationToken);
        timedStates?.Dispose();
        var budget = fromStart ? long.MaxValue : MaximumBytesPerPass;
        long ingested = 0;
        long sideCallsAdded = 0;
        long bytes = 0;
        var files = 0;
        var readAny = false;
        var rootScans = new List<RootScan>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roundFiles = tiering ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : null;
        var observed = tiering ? new List<FullPassFile>() : null;
        var everyFolder = true;
        _folders.BeginRound();
        foreach (var root in discovery.Roots)
        {
            var scan = new RootScan(root);
            rootScans.Add(scan);
            if (!Directory.Exists(root.ProjectsPath))
            {
                scan.State = "missing";
                continue;
            }

            var timedTranscripts = Metrics?.Measure("claude.full.transcripts");
            foreach (var transcript in EnumerateTranscripts(root.ProjectsPath, scan, again: fromStart))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = transcript.FullName;
                // A root nested inside another is read once, under the
                // first root that reaches the file.
                if (!seenPaths.Add(path))
                {
                    continue;
                }

                files++;
                scan.FilesFound++;
                if (roundFiles is not null)
                {
                    roundFiles[path] = root.ProjectsPath;
                }
                var step = await ProcessTranscriptAsync(
                    root.ProjectsPath, path, states, fromStart, budget, cancellationToken, transcript);
                budget -= step.Bytes;
                bytes += step.Bytes;
                ingested += step.Records;
                readAny |= step.ContentRead;
                if (observed is not null && step.Exists)
                {
                    observed.Add(new FullPassFile(
                        root.ProjectsPath, path, step.LastWriteAt, step.ContentRead, step.Offset != step.Length));
                }

                if (step.Outcome == TranscriptStepOutcome.BudgetExhausted)
                {
                    everyFolder = false;
                    break;
                }
            }

            timedTranscripts?.Dispose();
            using (Metrics?.Measure("claude.full.sidecalls"))
                sideCallsAdded += await ScanSideCallsAsync(scan, fromStart, cancellationToken);
        }

        if (everyFolder) _folders.EndRound();
        _lastRoundBudgetExhausted = budget <= 0;
        if (tiering)
        {
            var completedAt = DateTimeOffset.UtcNow;
            var observedByPath = observed!.ToDictionary(
                static file => file.Path, StringComparer.OrdinalIgnoreCase);
            // Recent writes, files read this pass and files left with unread
            // bytes stay candidates for the next hot round.
            _tiering.CompleteFull(fullPassStarted, completedAt.UtcDateTime,
                roundFiles!.Select(pair => observedByPath.TryGetValue(pair.Key, out var file)
                    ? new SourceFileSeen(file.Path, file.LastWriteAt.UtcDateTime,
                        file.Read || file.OffsetDiffersFromLength, file.RootPath)
                    : new SourceFileSeen(pair.Key, default, Unfinished: false, pair.Value)),
                completedMilliseconds: MonotonicMilliseconds());
            _lastFullRoots = discovery.Roots.Select(static root => root.ProjectsPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _lastFileStates = readAny
                ? await _store.GetFileStatesAsync(cancellationToken)
                : states;
        }

        using (Metrics?.Measure("claude.full.finish"))
            await FinishRoundAsync(
                passes, rootScans, files, ingested, sideCallsAdded, budget <= 0, cancellationToken);
        return (files, bytes, ingested);
    }

    private async Task<(int Files, long Bytes, long Records)> RunHotRoundAsync(
        ClaudeRootDiscovery discovery,
        ClaudeScanPasses passes,
        IReadOnlyList<string> namedTranscripts,
        CancellationToken cancellationToken)
    {
        await SyncIdentityRootsAsync(discovery, passes, cancellationToken);
        var states = _lastFileStates!;
        var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, tag) in _tiering.HotFiles)
        {
            candidates[path] = tag ?? string.Empty;
        }

        foreach (var path in namedTranscripts)
        {
            // Always the spelling the listing stored, never the watcher's own.
            if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                && _tiering.TryGetListed(path, out var listed)
                && listed.Tag is { } knownRoot)
            {
                candidates[listed.Path] = knownRoot;
            }
        }

        var rootOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < discovery.Roots.Count; index++)
        {
            rootOrder.TryAdd(discovery.Roots[index].ProjectsPath, index);
        }

        var orderedCandidates = candidates
            .OrderBy(pair => rootOrder.TryGetValue(pair.Value, out var order) ? order : int.MaxValue)
            .ThenBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var budget = MaximumBytesPerPass;
        long ingested = 0;
        long bytes = 0;
        var files = 0;
        var readAny = false;
        foreach (var pair in orderedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            files++;
            var step = await ProcessTranscriptAsync(
                pair.Value, pair.Key, states, fromStart: false, budget, cancellationToken);
            budget -= step.Bytes;
            bytes += step.Bytes;
            ingested += step.Records;
            readAny |= step.ContentRead;
            if (step.Outcome == TranscriptStepOutcome.BudgetExhausted)
            {
                break;
            }
        }

        _lastRoundBudgetExhausted = budget <= 0;
        if (readAny)
        {
            _lastFileStates = await _store.GetFileStatesAsync(cancellationToken);
        }

        await FinishRoundAsync(
            passes, rootScans: null, files, ingested, sideCallsAdded: 0, budget <= 0, cancellationToken);
        return (files, bytes, ingested);
    }

    private async Task SyncIdentityRootsAsync(
        ClaudeRootDiscovery discovery,
        ClaudeScanPasses? passes,
        CancellationToken cancellationToken)
    {
        if (_identityAtTimestamp == 0
            || Stopwatch.GetElapsedTime(_identityAtTimestamp) >= _discoveryInterval
            || _discoveredAtTimestamp > _identityAtTimestamp)
        {
            await RecordInstanceRootsAsync(discovery, cancellationToken);
            var paths = discovery.Roots.Select(static root => root.ProjectsPath).ToArray();
            if (passes is null) await _store.AssignRootsByPathAsync(paths, cancellationToken);
            else await ClaudeCodeStore.AssignRootsPassAsync(passes, paths, cancellationToken);
            _identityAtTimestamp = Stopwatch.GetTimestamp();
        }
    }

    private async Task FinishRoundAsync(
        ClaudeScanPasses? passes,
        IReadOnlyList<RootScan>? rootScans,
        int files,
        long ingested,
        long sideCallsAdded,
        bool budgetExhausted,
        CancellationToken cancellationToken)
    {
        var assigned = passes is null
            ? await _store.SaveDesktopAccountOwnersAsync(cancellationToken)
            : await ClaudeCodeStore.SaveDesktopOwnersPassAsync(passes, cancellationToken);
        var attribution = _attribution();
        var refresh = passes is null
            ? await _store.RefreshAttributionAsync(attribution, _attributionBatch, cancellationToken)
            : await _store.RefreshAttributionPassAsync(passes, attribution, _attributionBatch, cancellationToken);
        if (refresh.Remaining > 0)
        {
            _changeSignal.Release();
        }

        Volatile.Write(
            ref _attributionRuntime,
            new ClaudeAttributionRuntime(
                attribution.Signature,
                attribution.InstanceDirectory,
                refresh.Remaining,
                DateTimeOffset.UtcNow,
                refresh.Processed));
        // Root statuses, tracked file count and replay state are only known
        // by a full round; a hot round keeps the last full round's values.
        var replayCompleted = false;
        if (rootScans is not null)
        {
            await PublishRootStatusesAsync(rootScans, passes, cancellationToken);
            Volatile.Write(ref _filesTracked, files);
            // A non-empty UUID table during a budget-limited replay does
            // not make the yet-unread turns T3-only.
            replayCompleted = Volatile.Read(ref _transcriptScanPending) && !budgetExhausted;
            Volatile.Write(ref _transcriptScanPending, budgetExhausted);
        }
        else if (budgetExhausted)
        {
            // Unread bytes remain; only the next full round may clear this.
            Volatile.Write(ref _transcriptScanPending, true);
        }

        _lastScanAt = DateTimeOffset.UtcNow;
        Volatile.Write(ref _lastError, null);
        if (ingested > 0)
        {
            _lastDataAt = DateTimeOffset.UtcNow;
            Interlocked.Add(ref _recordsIngested, ingested);
        }

        if (ingested > 0 || assigned > 0 || refresh.Processed > 0 || sideCallsAdded > 0 || replayCompleted)
        {
            DataChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private enum TranscriptStepOutcome
    {
        Skipped,
        Unchanged,
        Read,
        BudgetExhausted
    }

    private readonly record struct TranscriptStep(
        TranscriptStepOutcome Outcome,
        bool Exists,
        long Bytes,
        long Records,
        bool ContentRead,
        long Offset,
        long Length,
        DateTimeOffset LastWriteAt);

    private readonly record struct FullPassFile(
        string RootPath,
        string Path,
        DateTimeOffset LastWriteAt,
        bool Read,
        bool OffsetDiffersFromLength);

    /// <summary>
    /// The per-file body shared by full and hot rounds: stat, existence check,
    /// legacy-owner review, offset comparison, truncation replay and read.
    /// </summary>
    private async Task<TranscriptStep> ProcessTranscriptAsync(
        string rootPath,
        string path,
        IReadOnlyDictionary<string, ClaudeFileState> states,
        bool fromStart,
        long budget,
        CancellationToken cancellationToken,
        FileInfo? listed = null)
    {
        FileInfo info;
        try
        {
            var source = _fixture?.RequireSourcePath(path) ?? path;
            info = listed ?? new FileInfo(source);
            // The listed length and time can lag an open writer.
            listed?.RefreshLive();
            if (!info.Exists)
            {
                return new TranscriptStep(
                    TranscriptStepOutcome.Skipped, false, 0, 0, false, 0, 0, default);
            }
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
        {
            return new TranscriptStep(
                TranscriptStepOutcome.Skipped, false, 0, 0, false, 0, 0, default);
        }

        var length = info.Length;
        var lastWriteAt = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        states.TryGetValue(path, out var state);
        long consumed = 0;
        // Only re-read a disputed file found under the currently
        // configured roots. Do not follow a path from the old DB.
        if (_legacyOwnerChecks is not null && _legacyOwnerChecks.TryGetValue(path, out var check)
            && budget > 0 && state is not null && length >= state.Offset)
        {
            var inspected = await CheckLegacyOwnersAsync(
                rootPath, path, info, check, budget, cancellationToken);
            consumed += inspected;
            budget -= inspected;
        }
        var offset = fromStart ? 0 : state?.Offset ?? 0;
        if (length < offset)
        {
            // Rewritten or truncated: replay from the start. Rows
            // are keyed by message id, so nothing is counted twice.
            offset = 0;
        }

        if (length == offset && state is not null)
        {
            return new TranscriptStep(
                TranscriptStepOutcome.Unchanged, true, consumed, 0, false, offset, length, lastWriteAt);
        }

        if (budget <= 0)
        {
            // Leave the rest for the next pass so one huge backlog
            // does not starve the live session.
            _changeSignal.Release();
            return new TranscriptStep(
                TranscriptStepOutcome.BudgetExhausted, true, consumed, 0, false, offset, length, lastWriteAt);
        }

        var (records, read) = await ReadFileAsync(
            rootPath,
            path,
            info,
            offset,
            budget,
            cancellationToken);
        consumed += read;
        return new TranscriptStep(
            TranscriptStepOutcome.Read, true, consumed, records, read > 0, offset + read, length, lastWriteAt);
    }

    private static bool IsUnderProjectsRoot(string path, string projectsRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(projectsRoot);
        if (path.Length <= root.Length
            || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var next = path[root.Length];
        return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
    }

    private ClaudeRootDiscovery RefreshDiscovery()
    {
        var current = Volatile.Read(ref _discovery);
        if (!_rediscover && Stopwatch.GetElapsedTime(_discoveredAtTimestamp) < _discoveryInterval)
        {
            return current;
        }

        _rediscover = false;
        ClaudeRootDiscovery next;
        try
        {
            next = _discover();
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException)
        {
            // Keep following the roots already known.
            return current;
        }

        _discoveredAtTimestamp = Stopwatch.GetTimestamp();
        Volatile.Write(ref _discovery, next);
        StartWatchers(next);
        return next;
    }

    private async Task RecordInstanceRootsAsync(ClaudeRootDiscovery discovery, CancellationToken cancellationToken)
    {
        var observations = discovery.Roots
            .Where(static root => root.IsT3InstanceDirectory)
            .Select(root => new ClaudeInstanceRootObservation(
                root.ProjectsPath,
                root.ConfigDirectory,
                root.Sources
                    .Where(static source => source.InstanceId is not null)
                    .Select(static source => source.InstanceId!)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                ClaudeConfigIdentityReader.Read(root.ConfigDirectory, _fixture)))
            .ToArray();
        await _store.SyncInstanceRootsAsync(observations, cancellationToken);
    }

    private async Task PublishRootStatusesAsync(
        IReadOnlyList<RootScan> scans,
        ClaudeScanPasses? passes,
        CancellationToken cancellationToken)
    {
        if (_rootStatsAtTimestamp == 0 || Stopwatch.GetElapsedTime(_rootStatsAtTimestamp) >= RootStatsInterval)
        {
            if (passes is null)
            {
                _rootStats = await _store.GetRootStatsAsync(cancellationToken);
                _instanceMappings = await _store.GetInstanceMappingsAsync(cancellationToken);
            }
            else (_rootStats, _instanceMappings) = await ClaudeCodeStore.ReadRootsPassAsync(passes, cancellationToken);
            _rootStatsAtTimestamp = Stopwatch.GetTimestamp();
        }

        var stats = _rootStats.ToDictionary(static row => row.RootPath, StringComparer.OrdinalIgnoreCase);
        var mappings = _instanceMappings.ToDictionary(static row => row.RootPath, StringComparer.OrdinalIgnoreCase);
        var statuses = scans.Select(scan =>
        {
            stats.TryGetValue(scan.Root.ProjectsPath, out var row);
            mappings.TryGetValue(scan.Root.ProjectsPath, out var mapping);
            return new ClaudeRootStatus(
                scan.Root.Key,
                scan.Root.ConfigDirectory,
                scan.Root.ProjectsPath,
                scan.Root.Sources,
                scan.Root.IsT3InstanceDirectory,
                scan.State,
                scan.FilesFound,
                row?.FilesTracked ?? 0,
                row?.Messages ?? 0,
                row?.SharedMessages ?? 0,
                row?.OwnerRecords ?? 0,
                scan.DeepDirectoriesSkipped,
                scan.Issue)
            {
                InstanceMapping = mapping
            };
        }).ToArray();
        Volatile.Write(ref _rootStatuses, statuses);
    }

    private async Task<long> CheckLegacyOwnersAsync(string root, string path, FileInfo info,
        LegacyOwnerCheck check, long budget, CancellationToken token)
    {
        var session = Describe(root, path).SessionId;
        var start = check.Offset;
        var length = info.Length;
        while (check.Offset < length && check.Offset - start < budget)
        {
            var chunk = await SharedJsonlReader.ReadCompleteLinesAsync(
                _fixture?.RequireSourcePath(path) ?? path, check.Offset, ReadChunkBytes, MaximumLineBytes,
                cancellationToken: token);
            if (chunk.FileLength != length || chunk.SkippedOversizedLines > 0 ||
                chunk.IsDiscardingOversizedLine || chunk.NextOffset <= check.Offset)
            {
                // A partial replay is not evidence against an existing owner.
                _legacyOwnerChecks!.Remove(path);
                return check.Offset - start;
            }
            var rows = new List<ClaudeTranscriptRecord>();
            foreach (var line in chunk.Lines)
                if (ClaudeCodeTranscriptParser.Parse(line, session) is
                    { Kind: ClaudeTranscriptKind.SessionOwner or ClaudeTranscriptKind.Usage } row)
                    rows.Add(row);
            check.Inspect(rows, chunk.NextOffset, chunk.NextOffset == length);
        }
        if (check.Complete)
        {
            await _store.RejectReplayedOwnersAsync(path, check, token);
            _legacyOwnerChecks!.Remove(path);
        }
        else if (check.Offset < length) _changeSignal.Release();
        return check.Offset - start;
    }

    private async Task<(long Records, long BytesRead)> ReadFileAsync(
        string root,
        string path,
        FileInfo info,
        long offset,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var (projectDir, fileSessionId, isSubagent) = Describe(root, path);
        var parentPath = ParentTranscript(root, path);
        long records = 0;
        long bytesRead = 0;
        var discardOversized = false;
        Dictionary<string, double>? costTotals = null;
        while (offset < info.Length && bytesRead < maximumBytes)
        {
            var result = await SharedJsonlReader.ReadCompleteLinesAsync(
                _fixture?.RequireSourcePath(path) ?? path,
                offset,
                ReadChunkBytes,
                MaximumLineBytes,
                discardOversized,
                cancellationToken);
            var parsed = new List<ClaudeTranscriptRecord>(result.Lines.Count);
            var afterTime = 0;
            DateTimeOffset? previousTime = null;
            for (var i = 0; i < result.Lines.Count; i++)
            {
                if (ClaudeCodeTranscriptParser.Parse(result.Lines[i], fileSessionId) is not { } record) continue;
                if (record.Timestamp is { } timestamp)
                {
                    previousTime = timestamp;
                    afterTime = i + 1;
                }
                if (record is { Kind: ClaudeTranscriptKind.CostState, ReportedCostUsd: not null })
                {
                    costTotals ??= new(StringComparer.Ordinal);
                    if (record.Timestamp is null)
                    {
                        previousTime = ClaudeCodeTranscriptParser.LastTimestamp(result.Lines, afterTime, i) ?? previousTime;
                        if (previousTime is null && afterTime == 0 && offset > 0)
                            previousTime = await PreviousTimestampAsync(path, offset, cancellationToken);
                        record = record with { CostStateFallbackAt = previousTime };
                        afterTime = i + 1;
                    }
                }
                parsed.Add(record);
            }

            if (result.NextOffset <= offset && !result.IsDiscardingOversizedLine)
            {
                // Only a partial last line is left; it is read once complete.
                break;
            }

            await _store.ApplyAsync(
                path,
                fileSessionId,
                projectDir,
                isSubagent,
                parsed,
                result.NextOffset,
                result.FileLength,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                new ClaudeReadContext(root, parentPath, StartsFromBeginning: offset == 0, CostTotals: costTotals),
                cancellationToken);
            // A line cut by the chunk size continues in the next read; only a
            // partial line at the end of the file is still being written.
            var reachedEnd = offset + ReadChunkBytes >= result.FileLength;
            records += parsed.Count(static record => record.Kind != ClaudeTranscriptKind.SessionOwner);
            bytesRead += result.NextOffset - offset;
            offset = result.NextOffset;
            discardOversized = result.IsDiscardingOversizedLine;
            if (result.HasIncompleteTail && !result.IsDiscardingOversizedLine && reachedEnd)
            {
                break;
            }
        }

        return (records, bytesRead);
    }

    // A scan may resume immediately before an undated cost-state. Look only
    // behind the checkpoint, skipping the partial first line of each window.
    private async Task<DateTimeOffset?> PreviousTimestampAsync(string path, long offset, CancellationToken token)
    {
        for (var bytes = 4096; ; bytes = Math.Min(bytes * 4, ReadChunkBytes))
        {
            var start = Math.Max(0, offset - bytes);
            var prefix = await SharedJsonlReader.ReadCompleteLinesAsync(
                _fixture?.RequireSourcePath(path) ?? path, start, (int)(offset - start),
                MaximumLineBytes, start > 0, token);
            var at = ClaudeCodeTranscriptParser.LastTimestamp(prefix.Lines, 0, prefix.Lines.Count);
            if (at is not null || start == 0 || bytes == ReadChunkBytes) return at;
        }
    }

    private IEnumerable<FileInfo> EnumerateTranscripts(string root, RootScan scan, bool again)
    {
        var pending = new Stack<(string Directory, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (directory, depth) = pending.Pop();
            ClaudeFolderListings.Listing listing;
            try
            {
                _fixture?.RequireSourcePath(directory);
                listing = _folders.Read(directory, IsSideCallDirectory(directory), again, MonotonicMilliseconds());
                scan.SideCallFiles.AddRange(listing.SideCalls);
            }
            catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException)
            {
                if (depth == 0)
                {
                    scan.State = "unreadable";
                    scan.Issue = exception.GetType().Name;
                }

                continue;
            }

            // The collector still asks for each log's live values: listed lengths can
            // lag an open writer.
            foreach (var file in listing.Files)
            {
                yield return file;
            }

            if (depth >= MaximumDirectoryDepth)
            {
                scan.DeepDirectoriesSkipped += listing.Folders.Length;
                continue;
            }

            for (var index = listing.Folders.Length - 1; index >= 0; index--)
            {
                pending.Push((listing.Folders[index], depth + 1));
            }
        }
    }

    /// <summary>
    /// Layout: projects/&lt;project&gt;/&lt;session&gt;.jsonl for a conversation and
    /// projects/&lt;project&gt;/&lt;session&gt;/subagents/.../agent-&lt;id&gt;.jsonl for its
    /// sub-agents (including workflow agents one level further down).
    /// Sub-agent usage belongs to the parent session.
    /// </summary>
    internal static (string ProjectDir, string SessionId, bool IsSubagent) Describe(
        string root,
        string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var parts = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var projectDir = parts.Length > 1 ? parts[0] : string.Empty;
        var isSubagent = parts.Any(static part =>
            string.Equals(part, "subagents", StringComparison.OrdinalIgnoreCase));
        var sessionId = isSubagent && parts.Length >= 4
            ? parts[1]
            : Path.GetFileNameWithoutExtension(path);
        return (projectDir, sessionId, isSubagent);
    }

    /// <summary>The main transcript of the session a sub-agent file belongs to.</summary>
    internal static string? ParentTranscript(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var parts = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 4
               && string.Equals(parts[2], "subagents", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(root, parts[0], parts[1] + ".jsonl")
            : null;
    }

    private void StartWatchers(ClaudeRootDiscovery discovery)
    {
        lock (_watcherGate)
        {
            // A root that is no longer read keeps no watcher.
            var current = discovery.Roots.Select(static root => root.ProjectsPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var stale in _watchers.Keys.Where(path => !current.Contains(path)).ToArray())
            {
                var watcher = _watchers[stale];
                _watchers.Remove(stale);
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }

            foreach (var root in discovery.Roots)
            {
                if (_watchers.ContainsKey(root.ProjectsPath))
                {
                    continue;
                }

                try
                {
                    if (!Directory.Exists(root.ProjectsPath))
                    {
                        continue;
                    }

                    var watcher = new FileSystemWatcher(_fixture?.RequireSourcePath(root.ProjectsPath) ?? root.ProjectsPath, "*.jsonl")
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName
                                       | NotifyFilters.LastWrite
                                       | NotifyFilters.Size,
                        InternalBufferSize = 64 * 1024
                    };
                    watcher.Changed += (_, e) =>
                    {
                        NameTranscript(e.FullPath);
                        _changeSignal.Release();
                    };
                    watcher.Created += (_, e) =>
                    {
                        NameTranscript(e.FullPath);
                        _changeSignal.Release();
                    };
                    watcher.Renamed += (_, e) =>
                    {
                        NameTranscript(e.FullPath);
                        _changeSignal.Release();
                    };
                    watcher.Error += (_, _) =>
                    {
                        Interlocked.Exchange(ref _watcherError, 1);
                        _changeSignal.Release();
                    };
                    watcher.EnableRaisingEvents = true;
                    _watchers[root.ProjectsPath] = watcher;
                }
                catch (Exception exception) when (exception is IOException
                                                      or ArgumentException
                                                      or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"Claude Code watcher unavailable for {root.ProjectsPath}: {exception.Message}");
                }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_watcherGate)
        {
            foreach (var watcher in _watchers.Values)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }

            _watchers.Clear();
        }

        return ValueTask.CompletedTask;
    }

    private sealed class RootScan(ClaudeProjectRoot root)
    {
        public ClaudeProjectRoot Root { get; } = root;
        public string State { get; set; } = "ok";
        public string? Issue { get; set; }
        public int FilesFound { get; set; }
        public int DeepDirectoriesSkipped { get; set; }
        public List<FileInfo> SideCallFiles { get; } = [];
    }
}
