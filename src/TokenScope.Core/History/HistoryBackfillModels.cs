using System.Collections.ObjectModel;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.History;

public sealed record HistoryBackfillOptions
{
    public required string SessionsRoot { get; init; }
    public IReadOnlyList<string> AdditionalSessionsRoots { get; init; } =
        Array.Empty<string>();
    /// <summary>
    /// TokenScope-owned directory for byte-exact decoded copies of
    /// .jsonl.zst sources that block history replay (an incomplete checkpoint
    /// whose file Codex compressed, or the compressed parent of a deferred
    /// fork child). Only the token replay sweeps it; null disables decoding.
    /// </summary>
    public string? DecodedSourcesRoot { get; init; }
    public bool Enabled { get; init; }
    public bool ActiveLane { get; init; }
    public bool ScheduledSweep { get; init; }
    public bool RecheckQuietTails { get; init; }
    public bool OnlyWhenIdle { get; init; } = true;
    public int MaxFilesPerBatch { get; init; } = 2;
    public int MaxBytesPerBatch { get; init; } = 64 * 1024 * 1024;
    public int ReadChunkBytes { get; init; } = 8 * 1024 * 1024;
    public int MaxLineBytes { get; init; } = 16 * 1024 * 1024;
    public int DelayBetweenChunksMilliseconds { get; init; } = 100;
    public TimeSpan MinimumFileAge { get; init; } = TimeSpan.FromMinutes(2);
    public IReadOnlyDictionary<string, HistoryIndependentRootProof>
        ProvenIndependentCreateThreads
    { get; init; } =
            EmptyIndependentCreateThreadProofs;

    private static IReadOnlyDictionary<string, HistoryIndependentRootProof>
        EmptyIndependentCreateThreadProofs
    { get; } =
            new ReadOnlyDictionary<string, HistoryIndependentRootProof>(
                new Dictionary<string, HistoryIndependentRootProof>(
                    StringComparer.OrdinalIgnoreCase));

    public HistoryBackfillOptions Normalize()
    {
        var maxLineBytes = Math.Clamp(MaxLineBytes, 64 * 1024, 16 * 1024 * 1024);
        var readChunkBytes = Math.Clamp(
            ReadChunkBytes,
            maxLineBytes + 256 * 1024,
            64 * 1024 * 1024);
        return this with
        {
            SessionsRoot = Path.GetFullPath(SessionsRoot),
            DecodedSourcesRoot = string.IsNullOrWhiteSpace(DecodedSourcesRoot)
                ? null
                : Path.GetFullPath(DecodedSourcesRoot),
            AdditionalSessionsRoots = AdditionalSessionsRoots
                .Where(static root => !string.IsNullOrWhiteSpace(root))
                .Select(Path.GetFullPath)
                .Where(
                    root => !string.Equals(
                        root,
                        Path.GetFullPath(SessionsRoot),
                        StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            MaxFilesPerBatch = Math.Clamp(MaxFilesPerBatch, 1, 256),
            MaxBytesPerBatch = Math.Clamp(
                MaxBytesPerBatch,
                readChunkBytes,
                1024 * 1024 * 1024),
            ReadChunkBytes = readChunkBytes,
            MaxLineBytes = maxLineBytes,
            DelayBetweenChunksMilliseconds = Math.Clamp(DelayBetweenChunksMilliseconds, 0, 10_000),
            MinimumFileAge = TimeSpan.FromSeconds(
                Math.Clamp(MinimumFileAge.TotalSeconds, 0, TimeSpan.FromDays(7).TotalSeconds)),
            ProvenIndependentCreateThreads =
                FreezeIndependentCreateThreadProofs(
                    ProvenIndependentCreateThreads)
        };
    }

    private static IReadOnlyDictionary<string, HistoryIndependentRootProof>
        FreezeIndependentCreateThreadProofs(
            IReadOnlyDictionary<string, HistoryIndependentRootProof>? source)
    {
        var copy = new Dictionary<string, HistoryIndependentRootProof>(
            StringComparer.OrdinalIgnoreCase);
        if (source is not null)
        {
            foreach (var (sessionId, proof) in source)
            {
                if (!Guid.TryParse(sessionId, out var parsed)
                    || !string.Equals(
                        parsed.ToString("D"),
                        proof.ChildSessionId,
                        StringComparison.OrdinalIgnoreCase)
                    || !copy.TryAdd(parsed.ToString("D"), proof))
                {
                    throw new InvalidDataException(
                        "An independent create-thread proof has an invalid or duplicate child session identity.");
                }
            }
        }

        return new ReadOnlyDictionary<string, HistoryIndependentRootProof>(
            copy);
    }

    public static HistoryBackfillOptions FromSettings(
        string sessionsRoot,
        TokenScopeSettings settings)
    {
        var normalized = settings.Normalize();
        return new HistoryBackfillOptions
        {
            SessionsRoot = sessionsRoot,
            Enabled = normalized.HistoryBackfillEnabled,
            OnlyWhenIdle = normalized.HistoryBackfillOnlyWhenIdle,
            MaxFilesPerBatch = normalized.HistoryBackfillMaxFilesPerBatch,
            MaxBytesPerBatch = normalized.HistoryBackfillMaxMiBPerBatch * 1024 * 1024,
            ReadChunkBytes = normalized.HistoryBackfillChunkMiB * 1024 * 1024,
            DelayBetweenChunksMilliseconds = normalized.HistoryBackfillDelayMilliseconds,
            MinimumFileAge = TimeSpan.FromSeconds(normalized.HistoryBackfillMinimumFileAgeSeconds)
        }.Normalize();
    }
}

public sealed record HistoryIndependentRootProof(
    string ChildSessionId,
    string ParentSessionId,
    string ChildSourcePath,
    string ParentSourcePath,
    int ChildSourceManifestIndex,
    int ParentSourceManifestIndex,
    long ChildSealedLength,
    long ParentSealedLength,
    string ChildContinuityFingerprint,
    string ParentContinuityFingerprint,
    string CreationKind,
    string CreationCallIdSha256,
    long CreationCallLine,
    long CreationOutputLine,
    DateTimeOffset CreationCallAt,
    DateTimeOffset CreationOutputAt,
    DateTimeOffset ChildStartedAt,
    string? PromptSha256,
    string? TaskPayloadSha256,
    bool PromptEnvelopeVerified,
    int ForkPrefixBoundary,
    bool ThreadIdExactMatch,
    bool NoExplicitAncestry,
    bool FirstTotalEqualsLast,
    bool FirstTotalPositive,
    bool SequenceMonotonic,
    bool ParentFingerprintOverlapAbsent,
    bool SealedSourcesVerified);

public sealed record HistoryBackfillCheckpoint(
    string SourcePath,
    long ByteOffset,
    long FileLength,
    DateTimeOffset LastWriteAt,
    string State,
    string? PendingReason,
    string SessionId,
    TokenUsage? PreviousTotal,
    bool SequenceTrusted,
    long TokenEvents,
    long ExactSamples,
    long ParseErrors,
    long SkippedOversizedLines,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    long? NextTokenOrdinal = null,
    string TokenOrdinalContract =
        CodexTokenEnvelopeClassifier.CurrentOrdinalContract);

public sealed record HistoryBackfillIssue(
    string SourcePath,
    long ByteOffset,
    string Kind,
    string Message,
    DateTimeOffset ObservedAt);

public sealed record HistoryTokenFingerprint(
    string SourcePath,
    long TokenOrdinal,
    TokenUsage Total,
    TokenUsage? Last,
    long? ContextWindow);

internal sealed record HistoryByteZeroRootCandidate(
    string SourcePath,
    string SessionId,
    long SealedLength,
    DateTimeOffset LastWriteAt,
    string CollectorContinuityFingerprint);

internal enum HistoryByteZeroRootAssessmentKind
{
    NotApplicable,
    Eligible,
    Rejected
}

internal sealed record HistoryByteZeroRootAssessment(
    HistoryByteZeroRootAssessmentKind Kind,
    HistoryByteZeroRootCandidate? Candidate,
    string SourcePath,
    string? SessionId,
    string Reason,
    string EvidenceKey);

public enum HistoryBackfillBatchStatus
{
    Disabled,
    WaitingForIdle,
    NoEligibleFiles,
    Progress,
    Complete
}

public sealed record HistoryBackfillSchedulerStatus(
    string State,
    DateTimeOffset? LastAttemptAt = null,
    DateTimeOffset? NextAttemptAt = null,
    string? LastResult = null);

public sealed record HistoryBackfillBatchResult(
    HistoryBackfillBatchStatus Status,
    long BytesInspected,
    int FilesTouched,
    int FilesCompleted,
    long TokenEvents,
    long ExactSamplesWritten,
    long ParseErrors,
    long SkippedOversizedLines,
    double CoveragePercent,
    string? NextSourcePath,
    int AssessmentAttempts = 0,
    int AttemptedFiles = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long CommittedCompleteLines { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanContinue { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ActiveLane { get; init; }
}

internal sealed record ActiveFileProgress(long Length, long Offset, string? Reason,
    long Tail = 0, bool Complete = false)
{
    internal bool Invalidated => Reason is "invalidated" or "source_truncated" or "source_rewritten";
    internal bool Blocked => Invalidated || Reason is "conflict" or "fork_wait" or "root_budget"
        or "collector_not_at_eof" or "source_unavailable";
    internal bool CanContinue => !Complete && !Blocked
        && Reason is not ("incomplete_tail" or "collector_pending" or "waiting");
}

internal sealed record ActiveHistoryTrack(string State, string? Reason, long? FileCount,
    long? TotalBytes, long? DurableBytes, double? ScannedPercent, long? EligibleBytes,
    long? IncompleteTailBytes, long? BlockedRootBytes, long? ForkWaitBytes, long? InvalidatedBytes,
    long? OtherPendingBytes, DateTimeOffset? LastDurableAdvanceAt, DateTimeOffset? NextAttemptAt)
{
    internal static ActiveHistoryTrack Unknown { get; } = new("waiting", "not_discovered",
        null, null, null, null, null, null, null, null, null, null, null, null);
}

internal sealed record ActiveHistoryManifest(DateTimeOffset? ManifestAt, ActiveHistoryTrack Token,
    ActiveHistoryTrack Quota, bool PendingBaseline, bool Overflow = false, long ScopeEpoch = 0)
{
    internal static ActiveHistoryManifest Empty { get; } = new(null, ActiveHistoryTrack.Unknown,
        ActiveHistoryTrack.Unknown, false);
}

// One writer per lane under its existing run gate. Collector callbacks only enqueue paths.
internal sealed class ActiveHistoryLane
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _signals =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _ready = new();
    private readonly HashSet<string> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActiveFileProgress> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, long Write, string Identity, SourceContinuityMarker? Marker, long? Collector)> _parked =
        new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastAdvance;
    internal bool Restored { get; set; }
    internal bool Discovered { get; private set; }
    // Queued because the collector signalled new content, and not taken yet. A file whose last
    // read was complete says nothing about content that arrived since.
    private readonly HashSet<string> _signalled = new(StringComparer.OrdinalIgnoreCase);
    internal bool HasWork => _queued.Count != 0 || !_signals.IsEmpty;
    internal bool CanContinue => !_signals.IsEmpty || _signalled.Count != 0 || _queued.Any(path =>
        !_files.TryGetValue(path, out var file) || file.CanContinue);

    internal void Notify(string path) => _signals.TryAdd(path, 0);

    internal void Queue(string path)
    {
        if (_queued.Add(path)) _ready.Enqueue(path);
    }

    internal string? Take()
    {
        foreach (var path in _signals.Keys)
            if (_signals.TryRemove(path, out _))
            {
                Queue(path);
                _signalled.Add(path);
            }
        // The idle timer is also a metadata-only fallback for a missed wakeup.
        if (_queued.Count == 0)
            foreach (var path in _parked.Keys)
                QueueIfChanged(new FileInfo(path));
        while (_ready.TryDequeue(out var next))
            if (_queued.Remove(next))
            {
                _signalled.Remove(next);
                return next;
            }
        return null;
    }

    internal void QueueIfChanged(FileInfo file)
    {
        if (!_parked.TryGetValue(file.FullName, out var last) || !file.Exists
            || file.Length != last.Length || file.LastWriteTimeUtc.Ticks != last.Write)
            Queue(file.FullName);
    }

    internal void Forget(string path)
    {
        _files.Remove(path);
        _parked.Remove(path);
        _queued.Remove(path);
        _signalled.Remove(path);
    }

    internal bool Owns(string path, HistoryBackfillOptions options, HashSet<string>? checkedDirectories = null) =>
        HasOwnerState(path) && IsPresentActiveFile(path, options, checkedDirectories);

    // Only inventory walks pass the set of ordinary directories checked in
    // this batch. Probe every leaf anew, even when two discoveries share a
    // manifest. One attributes call checks existence, kind and reparse state.
    internal static bool IsPresentActiveFile(string path, HistoryBackfillOptions options,
        HashSet<string>? checkedDirectories)
    {
        if (checkedDirectories is null || Path.GetDirectoryName(path) is not { } parent
            || !checkedDirectories.Contains(parent))
            return CodexHistoryBackfill.IsActivePath(path, options, checkedDirectories: checkedDirectories)
                && File.Exists(path);
        if (!CodexHistoryBackfill.IsActivePath(path, options, checkReparse: false)) return false;
        try
        {
            if (!SourceFileStat.TryPlainAttributes(path, out var attributes)) attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private bool HasOwnerState(string path)
    {
        // Discovery or a collector signal alone is not proof of an adoptable root.
        return _files.TryGetValue(path, out var file)
            && !(file.Offset == 0 && file.Reason is ("fork_wait" or "collector_not_at_eof" or "waiting"))
            && (file.Blocked || _parked.ContainsKey(path) || _queued.Contains(path) || _signals.ContainsKey(path));
    }

    internal void Discover(IEnumerable<(string Path, ActiveFileProgress Progress)> inventory,
        HistoryBackfillOptions options, HashSet<string>? checkedDirectories = null)
    {
        Discovered = true;
        var prior = new HashSet<string>(_files.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, file) in inventory)
        {
            if (!IsPresentActiveFile(path, options, checkedDirectories)) continue;
            prior.Remove(path);
            if (!_files.TryGetValue(path, out var old)
                || !(checkedDirectories is null ? Owns(path, options) : HasOwnerState(path)))
            {
                _files[path] = file;
                if (file.Complete || file.Offset != old?.Offset) _parked.Remove(path);
            }
            else if (old.Length != file.Length && !old.Blocked)
            {
                _files[path] = file with { Reason = "budget_paused", Complete = false };
                Queue(path);
            }
        }
        // A cached sweep can predate a new active file. Drop only actual departures.
        foreach (var path in prior)
            if (!CodexHistoryBackfill.IsActivePath(path, options) || !File.Exists(path)) Forget(path);
    }

    internal bool IsParked(string path) => _parked.ContainsKey(path);

    internal bool Unchanged(FileInfo file, string identity, SourceContinuityMarker? marker, long? collector = null) =>
        _parked.TryGetValue(file.FullName, out var last)
        && last == (file.Length, file.LastWriteTimeUtc.Ticks, identity, marker, collector);

    internal void Record(FileInfo file, ActiveFileProgress progress, long committedLines = 0,
        SourceContinuityMarker? marker = null, string? identity = null, long? collector = null)
    {
        Discovered = true;
        if (progress.Reason == "source_unavailable" && !File.Exists(file.FullName))
        {
            Forget(file.FullName);
            return;
        }
        _files[file.FullName] = progress;
        if (identity is not null && progress.Reason is ("incomplete_tail" or "collector_pending" or "collector_not_at_eof"))
            _parked[file.FullName] = (progress.Length, file.LastWriteTimeUtc.Ticks, identity, marker, collector);
        else _parked.Remove(file.FullName);
        if (committedLines > 0) _lastAdvance = DateTimeOffset.UtcNow;
        if (progress.CanContinue || progress.Reason == "fork_wait" && progress.Offset > 0) Queue(file.FullName);
    }

    internal ActiveHistoryTrack Snapshot(DateTimeOffset? next)
    {
        if (!Discovered) return ActiveHistoryTrack.Unknown;
        long length = 0, durable = 0, eligible = 0, tail = 0, root = 0, fork = 0, invalid = 0, other = 0;
        ActiveFileProgress? blocked = null, pending = null;
        foreach (var file in _files.Values)
        {
            length = checked(length + file.Length);
            if (length > 9_007_199_254_740_991) throw new OverflowException();
            var covered = file.Invalidated ? 0 : Math.Clamp(file.Offset, 0, file.Length);
            durable += covered;
            var remaining = file.Length - covered;
            if (file.Complete && remaining == 0) continue;
            if (file.Blocked) blocked ??= file;
            else if (pending is null || !pending.CanContinue && file.CanContinue) pending = file;
            if (file.Invalidated) invalid += remaining;
            else if (file.Reason == "fork_wait") fork += remaining;
            else if (file.Blocked) root += remaining;
            else if (file.CanContinue) eligible += remaining;
            else
            {
                var proved = Math.Clamp(file.Tail, 0, remaining);
                tail += proved;
                other += remaining - proved;
            }
        }
        var cause = pending?.CanContinue == true ? pending : blocked ?? pending;
        var state = cause is null ? "complete" : cause.Blocked ? "blocked"
            : cause.Reason == "waiting" ? "waiting" : "paused";
        return new(state, cause?.Reason == "waiting" ? null : cause?.Reason,
            _files.Count, length, durable, length == 0 ? 100 : 100d * durable / length,
            eligible, tail, root, fork, invalid, other, _lastAdvance, cause is null ? null : next);
    }
}
