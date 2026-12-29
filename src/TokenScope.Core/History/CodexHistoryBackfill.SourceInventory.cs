using TokenScope.Core.Domain;
using TokenScope.Core.IO;

namespace TokenScope.Core.History;

/// <summary>
/// Where a history source went after TokenScope first checkpointed it.
/// State is one of <c>compressed_in_place</c> (a sibling .jsonl.zst exists),
/// <c>moved_to_archive</c> (the same file now lives under archived_sessions),
/// <c>moved_and_compressed</c> (archived as .jsonl.zst) or
/// <c>missing</c> (no replacement found for that session).
/// </summary>
public sealed record HistorySourceRelocation(
    string SessionId,
    string FormerPath,
    string State,
    string? CurrentPath,
    bool FormerCheckpointComplete);

/// <summary>A fork child whose exact replay is waiting on its parent.</summary>
public sealed record HistoryDeferredForkSource(
    string SourcePath,
    string? ParentSessionId,
    string ParentAvailability,
    DateTimeOffset DeferredAt);

public sealed record HistorySourceInventorySnapshot(
    DateTimeOffset ObservedAt,
    int JsonlSources,
    int CompressedSources,
    long CompressedBytes,
    int CheckpointedSourcesMissing,
    int CompressedInPlace,
    int MovedToArchive,
    int MovedAndCompressed,
    int MissingWithoutReplacement,
    int DecodedCopies,
    int DeferredForkSources,
    int DeferredWaitingOnCompressedParent,
    int DeferredWaitingOnMissingParent,
    int DeferredWaitingOnParentReplay,
    int DeferredOther,
    IReadOnlyList<HistorySourceRelocation> Relocations,
    IReadOnlyList<HistoryDeferredForkSource> DeferredForks)
{
    /// <summary>Displaced original paths whose replay had finished before compression.</summary>
    public int CompletedBeforeCompression { get; init; }

    /// <summary>Displaced paths without a completed replay at the former or replacement path.</summary>
    public int UnfinishedRelocations { get; init; }

    public int UnfinishedWithoutReplacement { get; init; }

    /// <summary>
    /// "decode_blocking_sources": .jsonl.zst files are decoded (byte-exact,
    /// ZstdSharp) only when they block replay; others are counted, not read.
    /// "counted_not_read" when no decoded-sources directory is configured.
    /// </summary>
    public string CompressedSourcePolicy { get; init; } = "counted_not_read";
}

public sealed partial class CodexHistoryBackfill
{
    private static readonly TimeSpan ForkDeferralRecheckInterval = TimeSpan.FromMinutes(30);
    private const int InventoryListLimit = 200;
    private readonly Dictionary<string, ForkDeferralMemo> _forkDeferrals =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _lastDeclaredParentSessionId;
    private HistorySourceInventorySnapshot? _sourceInventory;

    private sealed record ForkDeferralMemo(
        long Length,
        DateTime LastWriteUtc,
        string? ParentSessionId,
        string ParentSignature,
        DateTimeOffset DeferredAt);

    /// <summary>Latest per-session inventory of moved and compressed sources.</summary>
    public HistorySourceInventorySnapshot? SourceInventory => Volatile.Read(ref _sourceInventory);

    /// <summary>
    /// A fork child deferred because its parent was not replayable is skipped
    /// without reading it again while neither the child nor its parent
    /// sources changed (re-checked at least every 30 minutes). Re-reading the
    /// child heads every batch kept the backfill "in progress" forever and
    /// re-read about 150 MB per batch on this machine.
    /// </summary>
    private bool IsForkDeferralCurrent(
        FileInfo file,
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        DateTimeOffset now)
    {
        if (!_forkDeferrals.TryGetValue(file.FullName, out var memo))
        {
            return false;
        }

        if (now - memo.DeferredAt >= ForkDeferralRecheckInterval
            || file.Length != memo.Length
            || file.LastWriteTimeUtc != memo.LastWriteUtc
            || !string.Equals(
                memo.ParentSignature,
                ParentSignature(memo.ParentSessionId, canonicalSources, checkpoints),
                StringComparison.Ordinal))
        {
            _forkDeferrals.Remove(file.FullName);
            return false;
        }

        return true;
    }

    private void RememberForkDeferral(
        FileInfo file,
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        DateTimeOffset now)
    {
        try
        {
            file.Refresh();
            _forkDeferrals[file.FullName] = new ForkDeferralMemo(
                file.Length,
                file.LastWriteTimeUtc,
                _lastDeclaredParentSessionId,
                ParentSignature(_lastDeclaredParentSessionId, canonicalSources, checkpoints),
                now);
        }
        catch (Exception exception) when (
            SourcePathStatusRegistry.IsRecoverableSourceException(exception))
        {
            _forkDeferrals.Remove(file.FullName);
        }
    }

    private void ForgetForkDeferral(string path) => _forkDeferrals.Remove(path);

    private static string ParentSignature(
        string? parentSessionId,
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints)
    {
        if (parentSessionId is null)
        {
            return "no-parent";
        }

        if (!canonicalSources.TryGetValue(parentSessionId, out var parents) || parents.Length == 0)
        {
            return "absent";
        }

        return string.Join(
            "|",
            parents
                .OrderBy(static parent => parent.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(parent =>
                {
                    checkpoints.TryGetValue(parent.FullName, out var checkpoint);
                    return $"{parent.FullName}:{parent.Length}:{parent.LastWriteTimeUtc.Ticks}:"
                           + $"{checkpoint?.State}:{checkpoint?.ByteOffset}:{checkpoint?.TokenEvents}";
                }));
    }

    /// <summary>
    /// Classifies checkpointed sources that disappeared and fork children
    /// still waiting on a parent, per session (directory listings only).
    /// Blocking compressed sources are then decoded by
    /// <see cref="MaterializeBlockedCompressedSourcesAsync"/>.
    /// </summary>
    private void RefreshSourceInventory(
        IReadOnlyList<string> roots,
        IReadOnlyList<FileInfo> files,
        HistorySweepManifest manifest,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        DateTimeOffset now,
        string? decodedRoot = null)
    {
        if (manifest.BatchesSinceDiscovery > 0 && _inventoryBase is not null)
        {
            PublishSourceInventory(canonicalSources, checkpoints, now);
            return;
        }

        var compressed = manifest.CompressedFiles
            .Where(file => decodedRoot is null || !IsPathWithin(file.FullName, decodedRoot))
            .ToArray();

        var compressedByPath = compressed
            .GroupBy(static file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var compressedByName = compressed
            .GroupBy(static file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var jsonlByPath = files.ToDictionary(static file => file.FullName, StringComparer.OrdinalIgnoreCase);
        var jsonlByName = files
            .GroupBy(static file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);

        var relocations = new List<HistorySourceRelocation>();
        foreach (var (path, checkpoint) in checkpoints)
        {
            if (jsonlByPath.ContainsKey(path) || IsFixtureHistorySource(path) && SourceFileStat.Exists(path))
            {
                continue;
            }

            var name = Path.GetFileName(path);
            var sessionId = ExtractCanonicalSessionIdFromPath(path) ?? checkpoint.SessionId;
            string state;
            string? current = null;
            if (jsonlByName.TryGetValue(name, out var decoded)
                && decodedRoot is not null
                && IsPathWithin(decoded.FullName, decodedRoot))
            {
                state = "decoded_copy";
                current = decoded.FullName;
            }
            else if (compressedByPath.TryGetValue(path + ".zst", out var inPlace))
            {
                state = "compressed_in_place";
                current = inPlace.FullName;
            }
            else if (jsonlByName.TryGetValue(name, out var moved))
            {
                state = "moved_to_archive";
                current = moved.FullName;
            }
            else if (compressedByName.TryGetValue(name + ".zst", out var movedCompressed))
            {
                state = "moved_and_compressed";
                current = movedCompressed.FullName;
            }
            else
            {
                state = "missing";
            }

            relocations.Add(new HistorySourceRelocation(
                sessionId,
                path,
                state,
                current,
                string.Equals(checkpoint.State, "complete", StringComparison.Ordinal)));
        }

        Volatile.Write(ref _compressedSessionIds, compressed
            .Select(file => ExtractCanonicalSessionIdFromPath(
                file.FullName[..^".zst".Length]))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        _compressedBySession = compressed
            .Select(file => (Session: ExtractCanonicalSessionIdFromPath(file.FullName[..^".zst".Length]), File: file))
            .Where(static item => item.Session is not null)
            .GroupBy(static item => item.Session!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static item => item.File).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        _compressedRoots = roots.ToArray();
        _decodedRootConfigured = decodedRoot is not null;
        _inventoryBase = (
            files.Count,
            compressed.Length,
            compressed.Sum(static file => file.Length),
            relocations);
        PublishSourceInventory(canonicalSources, checkpoints, now);
    }

    private HashSet<string> _compressedSessionIds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, FileInfo[]> _compressedBySession = new(StringComparer.OrdinalIgnoreCase);
    private string[] _compressedRoots = [];
    private bool _decodedRootConfigured;
    private long _decodedBytesThisProcess;
    private int _decodedSourcesThisProcess;
    private readonly HashSet<string> _decodeFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Path, long Length, DateTime Modified)> _fixtureDecodedSources =
        new(StringComparer.OrdinalIgnoreCase);

    private bool IsFixtureHistorySource(string path)
    {
        if (_fixture is null) return true;
        if (!_fixture.AllowsSourcePath(path)) return false;
        if (_fixtureDecodedRoot is null || !IsPathWithin(path, _fixtureDecodedRoot))
            return !IsPathWithin(path, _fixture.DecodedHistoryRoot);
        if (!_fixtureDecodedSources.TryGetValue(path, out var origin)
            || !_fixture.AllowsSourcePath(origin.Path))
            return false;

        var source = new FileInfo(origin.Path);
        return source.Exists && source.Length == origin.Length && source.LastWriteTimeUtc == origin.Modified;
    }

    private string HistoryReadPath(string path) =>
        IsFixtureHistorySource(path) ? path : throw new UnauthorizedAccessException("Fixture history source is not allowed.");
    private const long DecodeBudgetPerBatchBytes = 256L * 1024 * 1024;
    private const long DecodeBudgetPerProcessBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Decodes, byte for byte, only the .jsonl.zst sources that block
    /// replay: an unfinished checkpoint whose file Codex compressed, and the
    /// compressed pages of a parent session that a deferred fork child waits
    /// on. The copy keeps the original file name under the TokenScope-owned
    /// decoded root, so replay treats it like a moved rollout: token rows are
    /// keyed by session and per-file ordinal (file name, never directory),
    /// so already stored events merge instead of counting twice.
    /// </summary>
    private async Task<long> MaterializeBlockedCompressedSourcesAsync(
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        var decodedRoot = options.DecodedSourcesRoot;
        if (decodedRoot is null || _inventoryBase is not { } inventory)
        {
            return 0;
        }

        var requests = new List<FileInfo>();
        foreach (var relocation in inventory.Relocations)
        {
            if (!relocation.FormerCheckpointComplete
                && relocation.State is "compressed_in_place" or "moved_and_compressed"
                && relocation.CurrentPath is { } compressedPath)
            {
                requests.Add(new FileInfo(compressedPath));
            }
        }

        var compressedSessions = Volatile.Read(ref _compressedSessionIds);
        foreach (var parent in _forkDeferrals.Values
                     .Select(static memo => memo.ParentSessionId)
                     .OfType<string>()
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (compressedSessions.Contains(parent)
                && !(_activeSweepManifest?.Files.Any(file =>
                    string.Equals(ExtractCanonicalSessionIdFromPath(file.FullName), parent, StringComparison.OrdinalIgnoreCase)) ?? false)
                && _compressedBySession.TryGetValue(parent, out var pages))
            {
                requests.AddRange(pages);
            }
        }

        long decoded = 0;
        var changed = false;
        foreach (var source in requests
                     .DistinctBy(static file => file.FullName, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(static file => file.LastWriteTimeUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded >= DecodeBudgetPerBatchBytes
                || _decodedBytesThisProcess >= DecodeBudgetPerProcessBytes
                || _decodeFailures.Contains(source.FullName))
            {
                continue;
            }

            var target = DecodedTargetPath(source, decodedRoot);
            if (target is null)
            {
                continue;
            }

            try
            {
                _fixture?.RequireSourcePath(source.FullName);
                _fixture?.RequireSourcePath(target);
                source.Refresh();
                var target_ = new FileInfo(target);
                if (target_.Exists && target_.LastWriteTimeUtc == source.LastWriteTimeUtc
                    && (_fixture is not null
                        ? IsFixtureHistorySource(target)
                        : File.Exists(target + ".zst-source")
                          && string.Equals(
                              await File.ReadAllTextAsync(target + ".zst-source", cancellationToken),
                              DecodedSourceStamp(source),
                              StringComparison.Ordinal)))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".partial";
                long written;
                await using (var input = new FileStream(
                                 _fixture?.RequireSourcePath(source.FullName) ?? source.FullName,
                                 FileMode.Open,
                                 FileAccess.Read,
                                 FileShare.ReadWrite | FileShare.Delete,
                                 256 * 1024,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var decoder = new ZstdSharp.DecompressionStream(input, 0, true, false))
                await using (var output = new FileStream(
                                 _fixture?.RequireSourcePath(temporary) ?? temporary,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 256 * 1024,
                                 FileOptions.Asynchronous))
                {
                    await decoder.CopyToAsync(output, 256 * 1024, cancellationToken);
                    written = output.Length;
                }

                _fixture?.RequireSourcePath(temporary);
                _fixture?.RequireSourcePath(target);
                File.Move(temporary, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, source.LastWriteTimeUtc);
                if (_fixture is null)
                    await File.WriteAllTextAsync(target + ".zst-source", DecodedSourceStamp(source), cancellationToken);
                else
                    _fixtureDecodedSources[target] = (source.FullName, source.Length, source.LastWriteTimeUtc);
                decoded += written;
                _decodedBytesThisProcess += written;
                _decodedSourcesThisProcess++;
                changed = true;
                await _repository.RecordHistoryBackfillIssueAsync(
                    new HistoryBackfillIssue(
                        target,
                        0,
                        "compressed_source_decoded",
                        $"Decoded {written} bytes from a .jsonl.zst source that blocked exact replay; the copy keeps the original file name, so stored events merge by session and ordinal.",
                        DateTimeOffset.UtcNow),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidDataException
                || exception.GetType().Namespace == "ZstdSharp")
            {
                // A truncated or unreadable archive is reported once per
                // process and never replayed partially.
                _decodeFailures.Add(source.FullName);
                await _repository.RecordHistoryBackfillIssueAsync(
                    new HistoryBackfillIssue(
                        source.FullName,
                        0,
                        "compressed_source_unreadable",
                        $"{exception.GetType().Name}; the compressed source was not decoded and stays deferred.",
                        DateTimeOffset.UtcNow),
                    cancellationToken);
            }
        }

        if (changed)
        {
            // New decoded copies must be discovered by the next sweep.
            _activeSweepManifest = null;
        }

        return decoded;
    }

    private string? DecodedTargetPath(FileInfo source, string decodedRoot)
    {
        var root = _compressedRoots.FirstOrDefault(item => IsPathWithin(source.FullName, item));
        if (root is null)
        {
            return null;
        }

        var relative = Path.GetRelativePath(root, source.FullName);
        var rootName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var logical = relative[..^".zst".Length];
        return Path.Combine(decodedRoot, rootName, logical);
    }

    private static string DecodedSourceStamp(FileInfo source) =>
        $"{source.FullName}|{source.Length}|{source.LastWriteTimeUtc.Ticks}";

    /// <summary>Decoded copies made by this process (diagnostics).</summary>
    public (int Sources, long Bytes) DecodedCompressedSources =>
        (_decodedSourcesThisProcess, _decodedBytesThisProcess);
    private (int Jsonl, int Compressed, long CompressedBytes, List<HistorySourceRelocation> Relocations)? _inventoryBase;

    private void PublishSourceInventory(
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        DateTimeOffset now)
    {
        if (_inventoryBase is not { } inventory)
        {
            return;
        }

        var compressedSessions = Volatile.Read(ref _compressedSessionIds);
        var deferred = _forkDeferrals
            .Select(pair => new HistoryDeferredForkSource(
                pair.Key,
                pair.Value.ParentSessionId,
                pair.Value.ParentSessionId is null
                    ? "not_a_parent_wait"
                    : canonicalSources.ContainsKey(pair.Value.ParentSessionId)
                        ? "parent_jsonl_present_replay_pending"
                        : compressedSessions.Contains(pair.Value.ParentSessionId)
                            ? "parent_only_compressed"
                            : "parent_missing",
                pair.Value.DeferredAt))
            .OrderBy(static item => item.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var relocations = inventory.Relocations;
        var completedBeforeCompression = 0;
        var unfinished = 0;
        var unfinishedWithoutReplacement = 0;
        foreach (var relocation in relocations)
        {
            if (relocation.FormerCheckpointComplete)
            {
                if (relocation.State is "compressed_in_place" or "moved_and_compressed" or "decoded_copy")
                {
                    completedBeforeCompression++;
                }
            }
            else if (relocation.CurrentPath is not { } path
                     || !checkpoints.TryGetValue(path, out var replacement)
                     || replacement.State != "complete"
                     || replacement.ByteOffset != replacement.FileLength)
            {
                unfinished++;
                if (relocation.State == "missing")
                {
                    unfinishedWithoutReplacement++;
                }
            }
        }

        var policy = _compressedRoots.Length > 0 && _decodedRootConfigured
            ? "decode_blocking_sources"
            : "counted_not_read";
        Volatile.Write(
            ref _sourceInventory,
            new HistorySourceInventorySnapshot(
                now,
                inventory.Jsonl,
                inventory.Compressed,
                inventory.CompressedBytes,
                relocations.Count,
                relocations.Count(static item => item.State == "compressed_in_place"),
                relocations.Count(static item => item.State == "moved_to_archive"),
                relocations.Count(static item => item.State == "moved_and_compressed"),
                relocations.Count(static item => item.State == "missing"),
                relocations.Count(static item => item.State == "decoded_copy"),
                deferred.Length,
                deferred.Count(static item => item.ParentAvailability == "parent_only_compressed"),
                deferred.Count(static item => item.ParentAvailability == "parent_missing"),
                deferred.Count(static item => item.ParentAvailability == "parent_jsonl_present_replay_pending"),
                deferred.Count(static item => item.ParentAvailability == "not_a_parent_wait"),
                relocations.Take(InventoryListLimit).ToArray(),
                deferred.Take(InventoryListLimit).ToArray())
            {
                CompressedSourcePolicy = policy,
                CompletedBeforeCompression = completedBeforeCompression,
                UnfinishedRelocations = unfinished,
                UnfinishedWithoutReplacement = unfinishedWithoutReplacement
            });
    }
}
