using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.History;
using TokenScope.Core.IO;

namespace TokenScope.Core.T3Code;

/// <summary>
/// One Antigravity LLM call, as its own transcript records it. T3 reports a turn's input as fresh
/// plus cached input, so the three counters add up to the call's whole token count.
/// </summary>
internal readonly record struct AntigravityStepUsage(
    string ConversationId,
    DateTimeOffset At,
    string? Model,
    long FreshInput,
    long CachedInput,
    long OutputTokens)
{
    public long TotalTokens => FreshInput + CachedInput + OutputTokens;
}

/// <summary>
/// One immutable read of every Antigravity transcript, ordered by call time. For the same files the
/// fingerprint is the same in every process; it moves whenever a transcript is appended to or
/// rewritten, a conversation appears or goes away, or coverage changes.
/// </summary>
internal sealed record AntigravityLedgerSnapshot(
    OverviewLedger Ledger,
    AntigravityStepUsage[] Steps,
    long Fingerprint)
{
    public static readonly AntigravityLedgerSnapshot Empty = new(OverviewLedger.Missing, [], 0);
}

/// <summary>
/// Reads the token counters Antigravity appends to
/// <c>brain\&lt;conversation&gt;\.system_generated\logs\transcript.jsonl</c> within seconds of every
/// LLM call. T3 records a turn only once it completes, loses some completed turns as unavailable and
/// never sees subagent conversations; this ledger counts the calls themselves.
/// <para>
/// A line is decoded directly from pooled UTF-8 byte buffers for five top-level fields only:
/// created_at, model, input_tokens, cache_read_tokens and output_tokens. Message text, thinking,
/// tool calls and every other field are skipped without allocating giant strings or byte arrays,
/// and nothing but the counters outlives a read. Pure appends resume incrementally from the last
/// verified line offset after validating file identity and prefix/boundary witnesses; truncation,
/// replacement, or in-place rewrites safely fall back to a full read from offset 0.
/// transcript_full.jsonl and logs\chunks repeat calls that transcript.jsonl already holds, so they
/// are not read.
/// </para>
/// </summary>
internal sealed class AntigravityTranscriptLedger
{
    private const int ReadBufferBytes = 64 * 1024;
    private const int WitnessBytes = 4 * 1024;
    private const int PrefixBlockBytes = 1024 * 1024;
    private const int MaximumLineChars = 16 * 1024 * 1024;
    private const int MaximumJsonDepth = 4096;
    private const long FingerprintSeed = 0x5A17_A3C1_0D9E_4B27;
    // A step in a transcript that was cold at the last listing is counted within this interval.
    private static readonly TimeSpan FullRoundInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HotFileWindow = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, CachedFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileInfo> _asked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _models = new(StringComparer.Ordinal);
    private readonly List<(byte[] Utf8, string Value)> _modelBytes = [];
    private readonly string[]? _explicitRoots;
    private readonly bool _disabled;
    private readonly SourceFileTiering _tiering = new(FullRoundInterval, HotFileWindow, unlistedNameForcesFull: false);
    private AntigravityStepUsage[] _ordered = [];
    private bool _orderedStale = true;
    private AntigravityLedgerSnapshot? _published;
    private bool _lastComplete;

    public AntigravityTranscriptLedger(IReadOnlyList<string>? explicitBrainRoots = null, bool disabled = false)
    {
        _explicitRoots = explicitBrainRoots?.ToArray();
        _disabled = disabled;
    }

    /// <summary>When enabled, only transcripts in the hot set are checked between full listings of the roots.</summary>
    public bool ColdFileTiering { get; set; }

    /// <summary>Monotonic millisecond clock for the full-round interval; injectable for specs.</summary>
    internal Func<long> MonotonicMilliseconds { get; set; } = static () => Environment.TickCount64;

    /// <summary>Total raw bytes read from transcript files; exposed for incremental I/O regression specs.</summary>
    internal long TotalBytesRead { get; private set; }

    /// <summary>Bytes read purely for cryptographic prefix verification before tail parsing.</summary>
    internal long TotalPrefixVerifyBytes { get; private set; }

    /// <summary>Bytes actually scanned/parsed as transcript lines (tail-only on verified appends).</summary>
    internal long TotalJsonBytesParsed { get; private set; }

    /// <summary>Count of incremental tail reads vs full-file reads; exposed for specs.</summary>
    internal long IncrementalReadCount { get; private set; }
    internal long FullReadCount { get; private set; }
    internal long FullRoundCount { get; private set; }
    internal long HotRoundCount { get; private set; }

    /// <summary>
    /// The next read lists every transcript. The T3 turns are this ledger's naming source: when they
    /// change, a conversation that was cold may have gained steps, and the ledger must never be older
    /// than the turns it deduplicates.
    /// </summary>
    public void RequireFullRound() => _tiering.RequireFull();

    /// <summary>
    /// Requests a full directory scan only when at least one named conversation is not already tracked
    /// in the active hot set, avoiding unnecessary directory walks on steady hot appends.
    /// </summary>
    internal void RequireFullRoundIfUnlisted(IEnumerable<string> conversationIds)
    {
        lock (_gate)
        {
            if (!ColdFileTiering) return;
            foreach (var conversationId in conversationIds)
            {
                if (string.IsNullOrWhiteSpace(conversationId)) continue;
                var inHot = false;
                foreach (var hotPath in _tiering.HotFiles.Keys)
                {
                    if (_files.TryGetValue(hotPath, out var cached)
                        && string.Equals(cached.ConversationId, conversationId, StringComparison.Ordinal))
                    {
                        inHot = true;
                        break;
                    }
                }
                if (!inHot)
                {
                    _tiering.RequireFull();
                    return;
                }
            }
        }
    }

    private sealed record CachedFile(
        long Length,
        long LastWriteTicksUtc,
        string ConversationId,
        string? FileIdentity,
        long ConfirmedOffset,
        int HeadWitnessLength,
        byte[]? HeadHash,
        int TailWitnessLength,
        byte[]? TailHash,
        byte[][] BlockHashes,
        int PartialBlockLength,
        byte[]? PartialBlockHash,
        AntigravityStepUsage[] ConfirmedSteps,
        bool ConfirmedLossy,
        bool ConfirmedUnfinished,
        AntigravityStepUsage[] Steps,
        long Tokens,
        bool Lossy);

    private enum ReadOutcome { Parsed, Missing, Failed }

    private enum LineKind { Other, Step, Unparsable, Unplaceable }

    private enum TargetProp { None, CreatedAt, Model, InputTokens, CacheReadTokens, OutputTokens }

    private enum StringSkipResult { Continue, Closed, Invalid }

    public AntigravityLedgerSnapshot ReadSnapshot(DateTimeOffset at)
    {
        if (_disabled) return AntigravityLedgerSnapshot.Empty;
        lock (_gate)
        {
            if (!ColdFileTiering) return ReadFullRound(at, startedMilliseconds: null);
            var startedMilliseconds = MonotonicMilliseconds();
            var round = _tiering.Begin(startedMilliseconds);
            return round.Full ? ReadFullRound(at, startedMilliseconds) : ReadHotRound(at);
        }
    }

    private AntigravityLedgerSnapshot ReadFullRound(DateTimeOffset at, long? startedMilliseconds)
    {
        FullRoundCount++;
        var faulted = false;
        var unlisted = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foundRoot = false;
        foreach (var root in ResolveRoots(unlisted, ref faulted))
        {
            if (!Directory.Exists(root)) continue;
            foundRoot = true;
            if (!ScanRoot(root, seen, unlisted)) faulted = true;
        }

        // A deleted transcript stops counting. One under a directory that could not be listed keeps
        // its last parse, and the snapshot is not claimed complete.
        foreach (var path in _files.Keys.ToArray())
        {
            if (seen.Contains(path) || unlisted.Exists(directory => IsUnder(path, directory))) continue;
            _files.Remove(path);
            _asked.Remove(path);
            _orderedStale = true;
        }

        var complete = foundRoot && !faulted && !_files.Values.Any(file => file.Lossy);
        if (startedMilliseconds is { } started)
        {
            _lastComplete = complete;
            _tiering.CompleteFull(started, DateTimeOffset.UtcNow.UtcDateTime,
                _files.Select(pair => new SourceFileSeen(pair.Key,
                    new DateTime(pair.Value.LastWriteTicksUtc, DateTimeKind.Utc), Unfinished: false)),
                completedMilliseconds: MonotonicMilliseconds());
            // Only an actual listing/read fault forces an immediate retry on the next tick. A missing
            // brain root (Antigravity not yet installed) or a permanently lossy line waits for the
            // scheduled full-round interval instead of scanning every 2-5 seconds.
            if (faulted) _tiering.RequireFull();
        }
        return Publish(at, complete);
    }

    // Between full rounds only the hot set is stat-ed: a changed transcript is tail-read incrementally,
    // while a missing or unreadable one stays cached. A transient lock on a known hot file drops
    // completeness for this tick without forcing an unnecessary full directory scan (the next hot
    // round retries the same file directly).
    private AntigravityLedgerSnapshot ReadHotRound(DateTimeOffset at)
    {
        HotRoundCount++;
        var intact = true;
        foreach (var path in _tiering.HotFiles.Keys)
        {
            long length;
            long ticks;
            try
            {
                if (SourceFileStat.IsDrivePath(path) && _asked.TryGetValue(path, out var info)) info.RefreshLive();
                else info = new FileInfo(path);
                length = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                _tiering.RequireFull();
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                intact = false;
                continue;
            }

            if (!_files.TryGetValue(path, out var cached))
            {
                _tiering.RequireFull();
                continue;
            }
            if (cached.Length == length && cached.LastWriteTicksUtc == ticks) continue;
            switch (Parse(path, cached.ConversationId, cached, out var updated, out var appendedSteps))
            {
                case ReadOutcome.Parsed:
                    _files[path] = updated;
                    ApplyStepUpdate(cached, updated, appendedSteps);
                    _tiering.MarkRead(path);
                    break;
                case ReadOutcome.Missing:
                    _tiering.RequireFull();
                    break;
                default:
                    intact = false;
                    break;
            }
        }
        return Publish(at, _lastComplete && intact && !_files.Values.Any(file => file.Lossy));
    }

    // Explicit roots are used exactly as given. Otherwise every Antigravity provider instance under the
    // T3 homes (T3CODE_HOME alone when set, else the default and per-install homes), plus Antigravity's
    // own brain directory.
    private List<string> ResolveRoots(List<string> unlisted, ref bool faulted)
    {
        var candidates = new List<string>();
        if (_explicitRoots is not null)
        {
            candidates.AddRange(_explicitRoots);
        }
        else
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var configured = Environment.GetEnvironmentVariable("T3CODE_HOME");
            var homes = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                homes.Add(configured.Trim());
            }
            else
            {
                if (profile.Length > 0) homes.Add(Path.Combine(profile, ".t3"));
                if (local.Length > 0) homes.Add(Path.Combine(local, "T3-School", "t3"));
            }

            foreach (var home in homes)
            {
                var fullHome = Normalize(home);
                if (fullHome is null)
                {
                    faulted = true;
                    continue;
                }

                var providers = Path.Combine(fullHome, "userdata", "providers", "antigravity");
                if (!Directory.Exists(providers)) continue;
                try
                {
                    foreach (var instance in Directory.GetDirectories(providers))
                    {
                        var brain = Path.Combine(instance, "antigravity-acp", "brain");
                        if (Directory.Exists(brain)) candidates.Add(brain);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    unlisted.Add(providers);
                    faulted = true;
                }
            }

            if (profile.Length > 0)
            {
                var gemini = Path.Combine(profile, ".gemini", "antigravity", "brain");
                if (Directory.Exists(gemini)) candidates.Add(gemini);
            }
        }

        var roots = new List<string>();
        foreach (var candidate in candidates)
        {
            var root = Normalize(candidate);
            if (root is null) faulted = true;
            else if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
        }
        return roots;
    }

    // False when anything under the root could not be read. A transcript that cannot be read keeps its
    // last parse until it reads again.
    private bool ScanRoot(string root, HashSet<string> seen, List<string> unlisted)
    {
        string[] conversations;
        try
        {
            conversations = Directory.GetDirectories(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            unlisted.Add(root);
            return false;
        }

        var intact = true;
        foreach (var conversation in conversations)
        {
            var path = Path.Combine(conversation, ".system_generated", "logs", "transcript.jsonl");
            if (!seen.Add(path)) continue;
            long length;
            long ticks;
            try
            {
                // Asked again without opening the file. What the last round saw only tells whether that has changed.
                if (!_asked.TryGetValue(path, out var info))
                {
                    if (SourceFileStat.KnownMissing(path, conversation))
                    {
                        seen.Remove(path);
                        continue;
                    }
                    _asked[path] = info = new FileInfo(path);
                }
                else info.RefreshLive();
                length = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // No call logged yet, or the conversation is gone.
                seen.Remove(path);
                _asked.Remove(path);
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                intact = false;
                continue;
            }

            if (_files.TryGetValue(path, out var cached)
                && cached.Length == length && cached.LastWriteTicksUtc == ticks) continue;
            switch (Parse(path, Path.GetFileName(conversation), cached, out var updated, out var appendedSteps))
            {
                case ReadOutcome.Parsed:
                    _files[path] = updated;
                    ApplyStepUpdate(cached, updated, appendedSteps);
                    // Stays hot through the next full round even if the writer never moves the write time.
                    if (ColdFileTiering) _tiering.MarkRead(path);
                    break;
                case ReadOutcome.Missing:
                    seen.Remove(path);
                    break;
                default:
                    intact = false;
                    break;
            }
        }
        return intact;
    }

    private void ApplyStepUpdate(CachedFile? prior, CachedFile updated, List<AntigravityStepUsage>? appendedSteps)
    {
        if (prior is not null && !_orderedStale && appendedSteps is not null
            && ReferenceEquals(prior.Steps, prior.ConfirmedSteps)
            && ReferenceEquals(updated.Steps, updated.ConfirmedSteps))
        {
            if (appendedSteps.Count == 0)
            {
                // Length/mtime/lossy changed without altering steps; still invalidate snapshot fingerprint.
                _published = null;
                return;
            }

            if (CanAppendDirectly(appendedSteps))
            {
                var next = new AntigravityStepUsage[_ordered.Length + appendedSteps.Count];
                Array.Copy(_ordered, next, _ordered.Length);
                for (var i = 0; i < appendedSteps.Count; i++)
                    next[_ordered.Length + i] = appendedSteps[i];
                _ordered = next;
                _published = null;
                return;
            }
        }

        _orderedStale = true;
    }

    private bool CanAppendDirectly(List<AntigravityStepUsage> appended)
    {
        for (var i = 1; i < appended.Count; i++)
        {
            if (appended[i].At < appended[i - 1].At) return false;
        }
        return _ordered.Length == 0 || appended[0].At > _ordered[^1].At;
    }

    // Lossy: a call this read could not count. Only the last line can still be mid-write, so an
    // unparsable token line followed by another line is lost, as is a token line without a usable time.
    // On appends, fast-rejects on file identity and head/tail witnesses, then cryptographically verifies
    // the entire confirmed prefix via 1 MiB block SHA-256 hashes before tail-parsing only new bytes;
    // any truncation, replacement, or in-place rewrite anywhere in the prefix falls back to byte 0.
    private ReadOutcome Parse(string path, string conversationId, CachedFile? prior, out CachedFile updated,
        out List<AntigravityStepUsage>? appendedForFastPath)
    {
        updated = default!;
        appendedForFastPath = null;
        byte[]? rawBuf = null;
        byte[]? headBuf = null;
        byte[]? tailRing = null;
        long bytesRead = 0;
        long verifyBytes = 0;
        long jsonBytesParsed = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, options: FileOptions.SequentialScan);
            var length = stream.Length;
            var ticks = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
            var identity = OperatingSystem.IsWindows() ? ActivePrefixRead.ReadIdentity(stream.SafeFileHandle) : null;

            rawBuf = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
            headBuf = ArrayPool<byte>.Shared.Rent(WitnessBytes);
            tailRing = ArrayPool<byte>.Shared.Rent(WitnessBytes);

            var headLen = 0;
            var tailLen = 0;
            List<byte[]> blockHashes = [];
            var partialBlockLen = 0;
            var incremental = prior is not null && TryVerifyPrior(stream, length, identity, prior,
                rawBuf, headBuf, tailRing, hasher, ref bytesRead, ref verifyBytes,
                out headLen, out tailLen, out blockHashes, out partialBlockLen);

            long startOffset;
            bool lost;
            bool unfinished;
            AntigravityStepUsage[] baseConfirmedSteps;
            if (incremental)
            {
                IncrementalReadCount++;
                startOffset = prior!.ConfirmedOffset;
                lost = prior.ConfirmedLossy;
                unfinished = prior.ConfirmedUnfinished;
                baseConfirmedSteps = prior.ConfirmedSteps;
            }
            else
            {
                FullReadCount++;
                // Reset hasher in case TryVerifyPrior partially fed it before detecting a mismatch.
                Span<byte> discard = stackalloc byte[32];
                hasher.TryGetHashAndReset(discard, out _);
                stream.Position = 0;
                startOffset = 0;
                headLen = 0;
                tailLen = 0;
                blockHashes = [];
                partialBlockLen = 0;
                lost = false;
                unfinished = false;
                baseConfirmedSteps = [];
            }

            var newConfirmedSteps = new List<AntigravityStepUsage>();
            AntigravityStepUsage? trailingStep = null;
            var confirmedOffset = startOffset;
            var confirmedLossy = lost;
            var confirmedUnfinished = unfinished;
            var headChanged = !incremental;
            var tailChanged = !incremental;
            byte[]? restoredPartialHash = null;

            var filePos = startOffset;
            var streamPos = startOffset;
            var pos = 0;
            var end = 0;
            var eof = streamPos >= length;

            void RecordConfirmed(ReadOnlySpan<byte> chunk, long chunkOffset)
            {
                if (chunk.IsEmpty) return;
                if (chunkOffset < WitnessBytes)
                {
                    var take = (int)Math.Min(chunk.Length, WitnessBytes - chunkOffset);
                    chunk[..take].CopyTo(headBuf.AsSpan((int)chunkOffset));
                    var newHeadLen = (int)Math.Max(headLen, chunkOffset + take);
                    if (newHeadLen != headLen || !incremental)
                    {
                        headLen = newHeadLen;
                        headChanged = true;
                    }
                }

                if (chunk.Length >= WitnessBytes)
                {
                    chunk[^WitnessBytes..].CopyTo(tailRing);
                    tailLen = WitnessBytes;
                }
                else if (tailLen + chunk.Length <= WitnessBytes)
                {
                    chunk.CopyTo(tailRing.AsSpan(tailLen));
                    tailLen += chunk.Length;
                }
                else
                {
                    var overflow = tailLen + chunk.Length - WitnessBytes;
                    tailRing.AsSpan(overflow, tailLen - overflow).CopyTo(tailRing);
                    chunk.CopyTo(tailRing.AsSpan(WitnessBytes - chunk.Length));
                    tailLen = WitnessBytes;
                }
                tailChanged = true;

                // Extend 1 MiB cryptographic prefix block hashes.
                Span<byte> blockDigest = stackalloc byte[32];
                var rem = chunk;
                while (!rem.IsEmpty)
                {
                    var need = PrefixBlockBytes - partialBlockLen;
                    var take = Math.Min(rem.Length, need);
                    hasher.AppendData(rem[..take]);
                    partialBlockLen += take;
                    rem = rem[take..];
                    if (partialBlockLen == PrefixBlockBytes)
                    {
                        hasher.TryGetHashAndReset(blockDigest, out _);
                        blockHashes.Add(blockDigest.ToArray());
                        partialBlockLen = 0;
                    }
                }
            }

            void ReadMore()
            {
                if (pos > 0)
                {
                    var remaining = end - pos;
                    if (remaining > 0) rawBuf.AsSpan(pos, remaining).CopyTo(rawBuf);
                    end = remaining;
                    pos = 0;
                }
                if (eof) return;
                var space = ReadBufferBytes - end;
                var limit = length - streamPos;
                if (space <= 0 || limit <= 0)
                {
                    if (limit <= 0) eof = true;
                    return;
                }
                var toRead = (int)Math.Min(space, limit);
                var n = stream.Read(rawBuf, end, toRead);
                if (n <= 0)
                {
                    eof = true;
                    return;
                }
                end += n;
                streamPos += n;
                bytesRead += n;
                if (streamPos >= length) eof = true;
            }

            if (filePos == 0 && !eof)
            {
                while (!eof && end - pos < 3) ReadMore();
                if (end - pos >= 2 && ((rawBuf[pos] == 0xFF && rawBuf[pos + 1] == 0xFE)
                    || (rawBuf[pos] == 0xFE && rawBuf[pos + 1] == 0xFF)))
                {
                    updated = ParseWithStreamReaderFallback(stream, length, ticks, identity, conversationId,
                        ref bytesRead, ref jsonBytesParsed);
                    TotalBytesRead += bytesRead;
                    TotalPrefixVerifyBytes += verifyBytes;
                    TotalJsonBytesParsed += jsonBytesParsed;
                    return ReadOutcome.Parsed;
                }
            }

            while (true)
            {
                if (pos == end)
                {
                    if (eof) break;
                    ReadMore();
                    if (end == 0) break;
                }

                var skipBom = false;
                if (filePos == 0)
                {
                    while (!eof && end - pos < 3) ReadMore();
                    if (end - pos >= 3 && rawBuf[pos] == 0xEF && rawBuf[pos + 1] == 0xBB && rawBuf[pos + 2] == 0xBF)
                        skipBom = true;
                }

                var brk = rawBuf.AsSpan(pos, end - pos).IndexOfAny((byte)'\r', (byte)'\n');
                if (brk < 0 && !eof)
                {
                    ReadMore();
                    brk = rawBuf.AsSpan(pos, end - pos).IndexOfAny((byte)'\r', (byte)'\n');
                }

                // If '\r' landed on the very last byte of rawBuf before EOF, try to peek the next byte for '\n'.
                if (brk >= 0 && rawBuf[pos + brk] == (byte)'\r' && pos + brk + 1 == end && !eof)
                {
                    if (pos > 0 || end < ReadBufferBytes)
                    {
                        ReadMore();
                    }
                    else
                    {
                        // Full 64 KiB buffer ending in '\r' before EOF -> let ParseLongLine resolve CRLF vs bare CR.
                        brk = -1;
                    }
                }

                if (brk >= 0 || eof)
                {
                    bool terminated;
                    int rawLen;
                    int contentLen;
                    if (brk >= 0)
                    {
                        contentLen = brk;
                        if (rawBuf[pos + brk] == (byte)'\n')
                        {
                            terminated = true;
                            rawLen = brk + 1;
                        }
                        else if (pos + brk + 1 < end && rawBuf[pos + brk + 1] == (byte)'\n')
                        {
                            terminated = true;
                            rawLen = brk + 2;
                        }
                        else if (pos + brk + 1 < end)
                        {
                            terminated = true;
                            rawLen = brk + 1;
                        }
                        else
                        {
                            // Trailing '\r' at EOF: parse the line, but defer confirmation in case '\n' arrives next.
                            terminated = false;
                            rawLen = brk + 1;
                        }
                    }
                    else
                    {
                        terminated = false;
                        rawLen = end - pos;
                        contentLen = rawLen;
                    }

                    jsonBytesParsed += rawLen;
                    var bomLen = skipBom ? 3 : 0;
                    var lineSlice = contentLen >= bomLen
                        ? rawBuf.AsSpan(pos + bomLen, contentLen - bomLen)
                        : ReadOnlySpan<byte>.Empty;

                    lost |= unfinished;
                    unfinished = false;
                    if (ContainsTokenKey(lineSlice))
                    {
                        switch (ParseLineSpan(lineSlice, conversationId, out var step))
                        {
                            case LineKind.Step:
                                if (terminated) newConfirmedSteps.Add(step);
                                else trailingStep = step;
                                break;
                            case LineKind.Unparsable:
                                unfinished = true;
                                break;
                            case LineKind.Unplaceable:
                                lost = true;
                                break;
                        }
                    }

                    if (terminated)
                    {
                        RecordConfirmed(rawBuf.AsSpan(pos, rawLen), filePos);
                        confirmedOffset = filePos + rawLen;
                        confirmedLossy = lost;
                        confirmedUnfinished = unfinished;
                    }

                    pos += rawLen;
                    filePos += rawLen;
                    if (!terminated) break;
                }
                else
                {
                    // Line exceeds the 64 KiB read buffer: stream directly through Utf8JsonReader with
                    // bounded 64 KiB pooled buffers and validated large-string skipping (zero LOH spike).
                    lost |= unfinished;
                    unfinished = false;

                    var savedHeadLen = headLen;
                    var savedHeadChanged = headChanged;
                    var savedTailLen = tailLen;
                    var savedTailChanged = tailChanged;
                    var savedBlockCount = blockHashes.Count;
                    var savedPartialLen = partialBlockLen;
                    byte[]? savedPartialHash = null;
                    if (savedPartialLen > 0)
                    {
                        savedPartialHash = new byte[32];
                        hasher.TryGetCurrentHash(savedPartialHash, out _);
                    }
                    var savedTail = ArrayPool<byte>.Shared.Rent(WitnessBytes);
                    if (savedTailLen > 0) tailRing.AsSpan(0, savedTailLen).CopyTo(savedTail);
                    try
                    {
                        var outcome = ParseLongLine(stream, length, rawBuf, ref pos, ref end, ref filePos,
                            ref streamPos, ref eof, ref bytesRead, ref jsonBytesParsed, skipBom, conversationId,
                            RecordConfirmed, out var terminated, out var longStep);
                        switch (outcome)
                        {
                            case LineKind.Step:
                                if (terminated) newConfirmedSteps.Add(longStep);
                                else trailingStep = longStep;
                                break;
                            case LineKind.Unparsable:
                                unfinished = true;
                                break;
                            case LineKind.Unplaceable:
                                lost = true;
                                break;
                        }

                        if (terminated)
                        {
                            confirmedOffset = filePos;
                            confirmedLossy = lost;
                            confirmedUnfinished = unfinished;
                        }
                        else
                        {
                            // Unterminated EOF long line: restore witness/hash state to confirmedOffset and stop.
                            headLen = savedHeadLen;
                            headChanged = savedHeadChanged;
                            tailLen = savedTailLen;
                            tailChanged = savedTailChanged;
                            if (blockHashes.Count > savedBlockCount)
                                blockHashes.RemoveRange(savedBlockCount, blockHashes.Count - savedBlockCount);
                            partialBlockLen = savedPartialLen;
                            restoredPartialHash = savedPartialHash;
                            if (savedTailLen > 0) savedTail.AsSpan(0, savedTailLen).CopyTo(tailRing);
                            break;
                        }
                    }
                    finally
                    {
                        savedTail.AsSpan(0, WitnessBytes).Clear();
                        ArrayPool<byte>.Shared.Return(savedTail);
                    }
                }
            }

            AntigravityStepUsage[] confirmedSteps;
            if (baseConfirmedSteps.Length == 0)
            {
                confirmedSteps = newConfirmedSteps.Count == 0 ? [] : [.. newConfirmedSteps];
            }
            else if (newConfirmedSteps.Count == 0)
            {
                confirmedSteps = baseConfirmedSteps;
            }
            else
            {
                confirmedSteps = new AntigravityStepUsage[baseConfirmedSteps.Length + newConfirmedSteps.Count];
                Array.Copy(baseConfirmedSteps, confirmedSteps, baseConfirmedSteps.Length);
                for (var i = 0; i < newConfirmedSteps.Count; i++)
                    confirmedSteps[baseConfirmedSteps.Length + i] = newConfirmedSteps[i];
            }

            AntigravityStepUsage[] finalSteps;
            if (trailingStep is { } tailStep)
            {
                finalSteps = new AntigravityStepUsage[confirmedSteps.Length + 1];
                Array.Copy(confirmedSteps, finalSteps, confirmedSteps.Length);
                finalSteps[^1] = tailStep;
            }
            else
            {
                finalSteps = confirmedSteps;
            }

            var finalHeadHash = confirmedOffset == 0 ? null
                : headChanged ? SHA256.HashData(headBuf.AsSpan(0, headLen)) : prior!.HeadHash;
            var finalTailHash = confirmedOffset == 0 ? null
                : tailChanged ? SHA256.HashData(tailRing.AsSpan(0, tailLen)) : prior!.TailHash;
            byte[]? finalPartialHash;
            if (confirmedOffset == 0 || partialBlockLen == 0)
            {
                finalPartialHash = null;
            }
            else if (restoredPartialHash is not null)
            {
                finalPartialHash = restoredPartialHash;
            }
            else
            {
                finalPartialHash = new byte[32];
                hasher.TryGetCurrentHash(finalPartialHash, out _);
            }

            long tokens;
            if (incremental && prior is not null && ReferenceEquals(prior.Steps, prior.ConfirmedSteps)
                && trailingStep is null)
            {
                tokens = prior.Tokens;
                foreach (var step in newConfirmedSteps) tokens = unchecked(tokens + step.TotalTokens);
                appendedForFastPath = newConfirmedSteps;
            }
            else
            {
                tokens = TokenSum(finalSteps);
            }

            updated = new CachedFile(
                Length: length,
                LastWriteTicksUtc: ticks,
                ConversationId: conversationId,
                FileIdentity: identity,
                ConfirmedOffset: confirmedOffset,
                HeadWitnessLength: confirmedOffset == 0 ? 0 : headLen,
                HeadHash: finalHeadHash,
                TailWitnessLength: confirmedOffset == 0 ? 0 : tailLen,
                TailHash: finalTailHash,
                BlockHashes: confirmedOffset == 0 ? [] : [.. blockHashes],
                PartialBlockLength: confirmedOffset == 0 ? 0 : partialBlockLen,
                PartialBlockHash: finalPartialHash,
                ConfirmedSteps: confirmedSteps,
                ConfirmedLossy: confirmedLossy,
                ConfirmedUnfinished: confirmedUnfinished,
                Steps: finalSteps,
                Tokens: tokens,
                Lossy: lost);
            TotalBytesRead += bytesRead;
            TotalPrefixVerifyBytes += verifyBytes;
            TotalJsonBytesParsed += jsonBytesParsed;
            return ReadOutcome.Parsed;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            TotalBytesRead += bytesRead;
            TotalPrefixVerifyBytes += verifyBytes;
            TotalJsonBytesParsed += jsonBytesParsed;
            return ReadOutcome.Missing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TotalBytesRead += bytesRead;
            TotalPrefixVerifyBytes += verifyBytes;
            TotalJsonBytesParsed += jsonBytesParsed;
            return ReadOutcome.Failed;
        }
        finally
        {
            // Message bytes never outlive a read.
            if (rawBuf is not null)
            {
                rawBuf.AsSpan(0, ReadBufferBytes).Clear();
                ArrayPool<byte>.Shared.Return(rawBuf);
            }
            if (headBuf is not null)
            {
                headBuf.AsSpan(0, WitnessBytes).Clear();
                ArrayPool<byte>.Shared.Return(headBuf);
            }
            if (tailRing is not null)
            {
                tailRing.AsSpan(0, WitnessBytes).Clear();
                ArrayPool<byte>.Shared.Return(tailRing);
            }
        }
    }

    // Fallback for non-UTF-8 BOM files (e.g. UTF-16 LE/BE), preserving exact r45 StreamReader behavior.
    private CachedFile ParseWithStreamReaderFallback(
        FileStream stream,
        long length,
        long ticks,
        string? identity,
        string conversationId,
        ref long bytesRead,
        ref long jsonBytesParsed)
    {
        stream.Position = 0;
        var found = new List<AntigravityStepUsage>();
        var lost = false;
        var unfinished = false;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: ReadBufferBytes, leaveOpen: true);
        for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
        {
            lost |= unfinished;
            unfinished = false;
            if (!line.Contains("\"input_tokens\"", StringComparison.Ordinal)
                && !line.Contains("\"output_tokens\"", StringComparison.Ordinal)) continue;
            if (line.Length > MaximumLineChars)
            {
                unfinished = true;
                continue;
            }
            var bytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(line.Length));
            var encodedLen = 0;
            try
            {
                encodedLen = Encoding.UTF8.GetBytes(line.AsSpan(), bytes);
                switch (ParseLineSpan(bytes.AsSpan(0, encodedLen), conversationId, out var step))
                {
                    case LineKind.Step:
                        found.Add(step);
                        break;
                    case LineKind.Unparsable:
                        unfinished = true;
                        break;
                    case LineKind.Unplaceable:
                        lost = true;
                        break;
                }
            }
            finally
            {
                bytes.AsSpan(0, encodedLen).Clear();
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }
        bytesRead = Math.Max(bytesRead, length);
        jsonBytesParsed = Math.Max(jsonBytesParsed, length);
        var steps = found.Count == 0 ? Array.Empty<AntigravityStepUsage>() : [.. found];
        return new CachedFile(
            Length: length,
            LastWriteTicksUtc: ticks,
            ConversationId: conversationId,
            FileIdentity: identity,
            ConfirmedOffset: 0,
            HeadWitnessLength: 0,
            HeadHash: null,
            TailWitnessLength: 0,
            TailHash: null,
            BlockHashes: [],
            PartialBlockLength: 0,
            PartialBlockHash: null,
            ConfirmedSteps: [],
            ConfirmedLossy: false,
            ConfirmedUnfinished: false,
            Steps: steps,
            Tokens: TokenSum(steps),
            Lossy: lost);
    }

    private static bool TryVerifyPrior(
        FileStream stream,
        long length,
        string? identity,
        CachedFile prior,
        byte[] rawBuf,
        byte[] headBuf,
        byte[] tailRing,
        IncrementalHash hasher,
        ref long bytesRead,
        ref long verifyBytes,
        out int headLen,
        out int tailLen,
        out List<byte[]> blockHashes,
        out int partialBlockLen)
    {
        headLen = 0;
        tailLen = 0;
        blockHashes = [];
        partialBlockLen = 0;

        if (prior.ConfirmedOffset <= 0 || length <= prior.Length || length < prior.ConfirmedOffset
            || prior.HeadHash is null || prior.TailHash is null
            || prior.HeadWitnessLength <= 0 || prior.HeadWitnessLength > WitnessBytes
            || prior.TailWitnessLength <= 0 || prior.TailWitnessLength > WitnessBytes)
            return false;

        var expectedFullBlocks = prior.ConfirmedOffset / PrefixBlockBytes;
        var expectedPartialLen = (int)(prior.ConfirmedOffset % PrefixBlockBytes);
        if (prior.BlockHashes.Length != expectedFullBlocks
            || prior.PartialBlockLength != expectedPartialLen
            || (expectedPartialLen > 0 && prior.PartialBlockHash is null))
            return false;

        if (OperatingSystem.IsWindows()
            && (identity is null || !string.Equals(prior.FileIdentity, identity, StringComparison.Ordinal)))
            return false;

        Span<byte> digest = stackalloc byte[32];

        // 1. Fast-reject on tail witness before reading the whole prefix.
        if (prior.ConfirmedOffset > prior.HeadWitnessLength)
        {
            stream.Position = prior.ConfirmedOffset - prior.TailWitnessLength;
            if (!ReadExact(stream, tailRing.AsSpan(0, prior.TailWitnessLength), ref bytesRead, ref verifyBytes))
                return false;
            SHA256.HashData(tailRing.AsSpan(0, prior.TailWitnessLength), digest);
            if (!digest.SequenceEqual(prior.TailHash)) return false;
        }

        // 2. Fast-reject on head witness and verify the ENTIRE confirmed prefix [0..ConfirmedOffset)
        // in one sequential pass with zero per-block heap allocations.
        stream.Position = 0;
        if (!ReadExact(stream, headBuf.AsSpan(0, prior.HeadWitnessLength), ref bytesRead, ref verifyBytes))
            return false;
        SHA256.HashData(headBuf.AsSpan(0, prior.HeadWitnessLength), digest);
        if (!digest.SequenceEqual(prior.HeadHash)) return false;

        if (prior.ConfirmedOffset <= prior.HeadWitnessLength)
        {
            if (prior.ConfirmedOffset != prior.HeadWitnessLength
                || prior.TailWitnessLength != prior.HeadWitnessLength
                || prior.PartialBlockHash is null
                || !prior.HeadHash.AsSpan().SequenceEqual(prior.TailHash))
                return false;
            headBuf.AsSpan(0, prior.HeadWitnessLength).CopyTo(tailRing);
            hasher.AppendData(headBuf.AsSpan(0, prior.HeadWitnessLength));
            hasher.TryGetCurrentHash(digest, out _);
            if (!digest.SequenceEqual(prior.PartialBlockHash)) return false;
            stream.Position = prior.ConfirmedOffset;
        }
        else
        {
            hasher.AppendData(headBuf.AsSpan(0, prior.HeadWitnessLength));
            long offset = prior.HeadWitnessLength;
            var blockIdx = 0;
            var inBlock = prior.HeadWitnessLength;
            while (offset < prior.ConfirmedOffset)
            {
                var remainingPrefix = prior.ConfirmedOffset - offset;
                var remainingBlock = PrefixBlockBytes - inBlock;
                var want = (int)Math.Min(ReadBufferBytes, Math.Min(remainingPrefix, remainingBlock));
                if (!ReadExact(stream, rawBuf.AsSpan(0, want), ref bytesRead, ref verifyBytes))
                    return false;
                hasher.AppendData(rawBuf.AsSpan(0, want));
                offset += want;
                inBlock += want;
                if (inBlock == PrefixBlockBytes)
                {
                    hasher.TryGetHashAndReset(digest, out _);
                    if (!digest.SequenceEqual(prior.BlockHashes[blockIdx])) return false;
                    blockIdx++;
                    inBlock = 0;
                }
            }
            if (blockIdx != expectedFullBlocks || inBlock != expectedPartialLen) return false;
            if (inBlock > 0)
            {
                if (prior.PartialBlockHash is null) return false;
                hasher.TryGetCurrentHash(digest, out _);
                if (!digest.SequenceEqual(prior.PartialBlockHash)) return false;
            }
        }

        headLen = prior.HeadWitnessLength;
        tailLen = prior.TailWitnessLength;
        blockHashes = new List<byte[]>(prior.BlockHashes.Length + 1);
        blockHashes.AddRange(prior.BlockHashes);
        partialBlockLen = expectedPartialLen;
        return true;
    }

    private static bool ReadExact(FileStream stream, Span<byte> destination, ref long bytesRead, ref long verifyBytes)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var n = stream.Read(destination[offset..]);
            if (n <= 0) return false;
            offset += n;
            bytesRead += n;
            verifyBytes += n;
        }
        return true;
    }

    private static bool ContainsTokenKey(ReadOnlySpan<byte> span) =>
        span.IndexOf("\"input_tokens\""u8) >= 0 || span.IndexOf("\"output_tokens\""u8) >= 0;

    private LineKind ParseLineSpan(ReadOnlySpan<byte> line, string conversationId, out AntigravityStepUsage step)
    {
        step = default;
        // UTF-16 code-unit count is always <= UTF-8 byte count, so any short line (<= 64 KiB) is well under MaximumLineChars.
        if (line.Length > MaximumLineChars && CountUtf16CharsExact(line) > MaximumLineChars)
            return LineKind.Unparsable;
        try
        {
            return ReadCounters(line, conversationId, out step);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Includes a last line Antigravity is still writing.
            return LineKind.Unparsable;
        }
    }

    private static long CountUtf16CharsExact(ReadOnlySpan<byte> utf8)
    {
        if (Ascii.IsValid(utf8)) return utf8.Length;
        return Encoding.UTF8.GetCharCount(utf8);
    }

    private delegate void RecordConfirmedSpan(ReadOnlySpan<byte> chunk, long chunkOffset);

    private LineKind ParseLongLine(
        FileStream stream,
        long length,
        byte[] rawBuf,
        ref int pos,
        ref int end,
        ref long filePos,
        ref long streamPos,
        ref bool eof,
        ref long bytesRead,
        ref long jsonBytesParsed,
        bool skipBom,
        string conversationId,
        RecordConfirmedSpan recordConfirmed,
        out bool terminated,
        out AntigravityStepUsage step)
    {
        step = default;
        terminated = false;
        var jsonBuf = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        var prevTail = ArrayPool<byte>.Shared.Rent(16);
        try
        {
            var lineStartFilePos = filePos;
            var lineBomBytes = skipBom ? 3 : 0;
            var contentEndFilePos = lineStartFilePos + lineBomBytes;

            var jsonLen = 0;
            var prevTailLen = 0;
            var sawTokenKey = false;
            var pendingCr = false;
            long lineChars = 0;
            var utf8Decoder = Encoding.UTF8.GetDecoder();
            var hasPendingUtf8 = false;
            var tooLong = false;
            var fallbackToSlowPath = false;

            var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = MaximumJsonDepth });
            var depth = 0;
            var sawRootStart = false;
            var finishedRoot = false;
            var nonObjectLine = false;
            var jsonFailed = false;
            var pendingProp = TargetProp.None;
            DateTimeOffset? createdAt = null;
            string? model = null;
            long fresh = 0, cached = 0, output = 0;

            var skippingString = false;
            var inEscape = false;
            var hexRemaining = 0;

            void CountUtf16(ReadOnlySpan<byte> span, bool flush)
            {
                if (span.IsEmpty && !flush) return;
                if (!hasPendingUtf8 && !flush && Ascii.IsValid(span))
                {
                    lineChars += span.Length;
                    if (lineChars > MaximumLineChars)
                    {
                        tooLong = true;
                        jsonFailed = true;
                    }
                    return;
                }
                hasPendingUtf8 = !flush;
                Span<char> scratch = stackalloc char[512];
                var rem = span;
                while (true)
                {
                    utf8Decoder.Convert(rem, scratch, flush, out var bytesUsed, out var charsUsed, out var completed);
                    lineChars += charsUsed;
                    if (lineChars > MaximumLineChars)
                    {
                        tooLong = true;
                        jsonFailed = true;
                        return;
                    }
                    rem = rem[bytesUsed..];
                    if (completed && rem.IsEmpty) break;
                }
            }

            void ScanTokenNeedle(ReadOnlySpan<byte> span)
            {
                if (span.IsEmpty || sawTokenKey) return;
                if (ContainsTokenKey(span))
                {
                    sawTokenKey = true;
                    return;
                }
                if (prevTailLen > 0)
                {
                    Span<byte> bridge = stackalloc byte[30];
                    prevTail.AsSpan(0, prevTailLen).CopyTo(bridge);
                    var headTake = Math.Min(14, span.Length);
                    span[..headTake].CopyTo(bridge[prevTailLen..]);
                    if (ContainsTokenKey(bridge[..(prevTailLen + headTake)]))
                    {
                        sawTokenKey = true;
                        return;
                    }
                }
                if (span.Length >= 14)
                {
                    span[^14..].CopyTo(prevTail);
                    prevTailLen = 14;
                }
                else
                {
                    var total = prevTailLen + span.Length;
                    if (total <= 14)
                    {
                        span.CopyTo(prevTail.AsSpan(prevTailLen));
                        prevTailLen = total;
                    }
                    else
                    {
                        var drop = total - 14;
                        prevTail.AsSpan(drop, prevTailLen - drop).CopyTo(prevTail);
                        span.CopyTo(prevTail.AsSpan(14 - span.Length));
                        prevTailLen = 14;
                    }
                }
            }

            void PumpJson(bool isFinal)
            {
                if (jsonFailed || nonObjectLine || fallbackToSlowPath) return;
                if (jsonLen == 0 && !isFinal) return;
                try
                {
                    var reader = new Utf8JsonReader(jsonBuf.AsSpan(0, jsonLen), isFinalBlock: isFinal, state);
                    while (reader.Read())
                    {
                        if (!sawRootStart)
                        {
                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                nonObjectLine = true;
                                return;
                            }
                            sawRootStart = true;
                            depth = 1;
                            continue;
                        }
                        if (finishedRoot)
                        {
                            jsonFailed = true;
                            return;
                        }
                        if (depth == 1)
                        {
                            if (reader.TokenType == JsonTokenType.EndObject)
                            {
                                depth = 0;
                                finishedRoot = true;
                                continue;
                            }
                            if (reader.TokenType == JsonTokenType.PropertyName)
                            {
                                if (reader.ValueTextEquals("created_at"u8)) pendingProp = TargetProp.CreatedAt;
                                else if (reader.ValueTextEquals("model"u8)) pendingProp = TargetProp.Model;
                                else if (reader.ValueTextEquals("input_tokens"u8)) pendingProp = TargetProp.InputTokens;
                                else if (reader.ValueTextEquals("cache_read_tokens"u8)) pendingProp = TargetProp.CacheReadTokens;
                                else if (reader.ValueTextEquals("output_tokens"u8)) pendingProp = TargetProp.OutputTokens;
                                else pendingProp = TargetProp.None;
                                continue;
                            }

                            switch (pendingProp)
                            {
                                case TargetProp.CreatedAt:
                                    createdAt = ReadCreatedAt(ref reader);
                                    break;
                                case TargetProp.Model:
                                    model = ReadSharedModel(ref reader);
                                    break;
                                case TargetProp.InputTokens:
                                    fresh = ReadCountValue(ref reader);
                                    break;
                                case TargetProp.CacheReadTokens:
                                    cached = ReadCountValue(ref reader);
                                    break;
                                case TargetProp.OutputTokens:
                                    output = ReadCountValue(ref reader);
                                    break;
                            }
                            pendingProp = TargetProp.None;
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                depth++;
                        }
                        else
                        {
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                depth++;
                            else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                                depth--;
                        }
                    }

                    state = reader.CurrentState;
                    var consumed = (int)reader.BytesConsumed;
                    if (consumed > 0)
                    {
                        var remaining = jsonLen - consumed;
                        if (remaining > 0) jsonBuf.AsSpan(consumed, remaining).CopyTo(jsonBuf);
                        jsonLen = remaining;
                    }
                    else if (!isFinal && jsonLen == ReadBufferBytes)
                    {
                        // A single JSON token or whitespace span filled 64 KiB. Compact whitespace,
                        // skip huge non-target strings in place, or switch to the bounded slow path.
                        HandleOversizedToken(jsonBuf, ref jsonLen, depth, pendingProp,
                            ref skippingString, ref inEscape, ref hexRemaining,
                            ref jsonFailed, ref fallbackToSlowPath);
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException)
                {
                    jsonFailed = true;
                }
            }

            void FeedContent(ReadOnlySpan<byte> slice)
            {
                if (slice.IsEmpty) return;
                ScanTokenNeedle(slice);
                if (!tooLong) CountUtf16(slice, flush: false);
                if (jsonFailed || nonObjectLine || fallbackToSlowPath) return;

                var offset = 0;
                while (offset < slice.Length && !jsonFailed && !nonObjectLine && !fallbackToSlowPath)
                {
                    if (skippingString)
                    {
                        var res = AdvanceStringSkip(slice[offset..], ref inEscape, ref hexRemaining, out var closedAt);
                        if (res == StringSkipResult.Invalid)
                        {
                            jsonFailed = true;
                            return;
                        }
                        if (res == StringSkipResult.Continue) return;
                        jsonBuf[jsonLen++] = (byte)'"';
                        skippingString = false;
                        offset += closedAt + 1;
                        continue;
                    }

                    var space = ReadBufferBytes - jsonLen;
                    if (space <= 0)
                    {
                        fallbackToSlowPath = true;
                        return;
                    }
                    var take = Math.Min(space, slice.Length - offset);
                    slice.Slice(offset, take).CopyTo(jsonBuf.AsSpan(jsonLen));
                    jsonLen += take;
                    offset += take;
                    if (jsonLen == ReadBufferBytes)
                    {
                        PumpJson(isFinal: false);
                        // Strict progress guarantee: a full buffer must either enter string skipping,
                        // consume/compact space (< ReadBufferBytes), or switch to the bounded slow path.
                        if (!skippingString && !jsonFailed && !nonObjectLine && !fallbackToSlowPath
                            && jsonLen >= ReadBufferBytes)
                        {
                            fallbackToSlowPath = true;
                            return;
                        }
                    }
                }
            }

            var firstChunk = true;
            while (true)
            {
                if (pos == end)
                {
                    if (eof)
                    {
                        if (pendingCr)
                        {
                            // Trailing '\r' at EOF: line content already ended before '\r', defer confirmation.
                            filePos += 1;
                            jsonBytesParsed += 1;
                        }
                        terminated = false;
                        break;
                    }
                    pos = 0;
                    end = 0;
                    var limit = length - streamPos;
                    if (limit <= 0)
                    {
                        eof = true;
                        if (pendingCr)
                        {
                            filePos += 1;
                            jsonBytesParsed += 1;
                        }
                        terminated = false;
                        break;
                    }
                    var n = stream.Read(rawBuf, 0, (int)Math.Min(ReadBufferBytes, limit));
                    if (n <= 0)
                    {
                        eof = true;
                        if (pendingCr)
                        {
                            filePos += 1;
                            jsonBytesParsed += 1;
                        }
                        terminated = false;
                        break;
                    }
                    end = n;
                    streamPos += n;
                    bytesRead += n;
                    if (streamPos >= length) eof = true;
                }

                if (pendingCr)
                {
                    pendingCr = false;
                    if (rawBuf[pos] == (byte)'\n')
                    {
                        recordConfirmed("\r\n"u8, filePos);
                        pos += 1;
                        filePos += 2;
                        jsonBytesParsed += 2;
                    }
                    else
                    {
                        recordConfirmed("\r"u8, filePos);
                        filePos += 1;
                        jsonBytesParsed += 1;
                    }
                    terminated = true;
                    break;
                }

                var chunkStart = pos;
                var chunkAvail = end - pos;
                var brk = rawBuf.AsSpan(chunkStart, chunkAvail).IndexOfAny((byte)'\r', (byte)'\n');
                var bomBytes = firstChunk && skipBom ? 3 : 0;
                firstChunk = false;

                if (brk >= 0)
                {
                    contentEndFilePos = filePos + brk;
                    var contentLen = brk - bomBytes;
                    if (contentLen > 0)
                        FeedContent(rawBuf.AsSpan(chunkStart + bomBytes, contentLen));

                    if (rawBuf[chunkStart + brk] == (byte)'\n')
                    {
                        var rawLen = brk + 1;
                        recordConfirmed(rawBuf.AsSpan(chunkStart, rawLen), filePos);
                        pos = chunkStart + rawLen;
                        filePos += rawLen;
                        jsonBytesParsed += rawLen;
                        terminated = true;
                        break;
                    }

                    // Found '\r'. Check if followed by '\n' in this chunk, another byte, or end of chunk.
                    if (chunkStart + brk + 1 < end)
                    {
                        var rawLen = rawBuf[chunkStart + brk + 1] == (byte)'\n' ? brk + 2 : brk + 1;
                        recordConfirmed(rawBuf.AsSpan(chunkStart, rawLen), filePos);
                        pos = chunkStart + rawLen;
                        filePos += rawLen;
                        jsonBytesParsed += rawLen;
                        terminated = true;
                        break;
                    }

                    if (eof)
                    {
                        // Trailing '\r' at EOF.
                        var rawLen = brk + 1;
                        pos = chunkStart + rawLen;
                        filePos += rawLen;
                        jsonBytesParsed += rawLen;
                        terminated = false;
                        break;
                    }

                    // '\r' is the final byte of this chunk before EOF: record confirmed bytes up to '\r',
                    // then resolve CRLF vs bare CR on the first byte of the next chunk.
                    if (brk > 0)
                    {
                        recordConfirmed(rawBuf.AsSpan(chunkStart, brk), filePos);
                        filePos += brk;
                        jsonBytesParsed += brk;
                    }
                    pos = end;
                    pendingCr = true;
                    continue;
                }

                // Whole chunk belongs to this line (no '\r' or '\n' yet).
                recordConfirmed(rawBuf.AsSpan(chunkStart, chunkAvail), filePos);
                if (chunkAvail > bomBytes)
                    FeedContent(rawBuf.AsSpan(chunkStart + bomBytes, chunkAvail - bomBytes));

                pos = end;
                filePos += chunkAvail;
                jsonBytesParsed += chunkAvail;
                contentEndFilePos = filePos;
                if (eof)
                {
                    terminated = false;
                    break;
                }
            }

            if (!tooLong) CountUtf16(ReadOnlySpan<byte>.Empty, flush: true);

            // Unified token-key gate matching short lines and r45: records without input_tokens or
            // output_tokens (e.g. cache_read_tokens-only) are skipped regardless of line length.
            if (!sawTokenKey) return LineKind.Other;
            if (tooLong) return LineKind.Unparsable;

            if (fallbackToSlowPath)
            {
                var rawContentLen = contentEndFilePos - (lineStartFilePos + lineBomBytes);
                if (rawContentLen <= 0 || rawContentLen > int.MaxValue) return LineKind.Other;
                var needed = (int)rawContentLen;
                var slowBuf = ArrayPool<byte>.Shared.Rent(needed);
                var savedStreamPos = stream.Position;
                try
                {
                    stream.Position = lineStartFilePos + lineBomBytes;
                    var dummyVerify = 0L;
                    if (!ReadExact(stream, slowBuf.AsSpan(0, needed), ref bytesRead, ref dummyVerify))
                        return LineKind.Unparsable;
                    return ReadCounters(slowBuf.AsSpan(0, needed), conversationId, out step);
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException)
                {
                    return LineKind.Unparsable;
                }
                finally
                {
                    stream.Position = savedStreamPos;
                    slowBuf.AsSpan(0, needed).Clear();
                    ArrayPool<byte>.Shared.Return(slowBuf);
                }
            }

            if (skippingString) jsonFailed = true;
            if (!jsonFailed && !nonObjectLine) PumpJson(isFinal: true);

            if (nonObjectLine) return LineKind.Other;
            if (jsonFailed || !sawRootStart || !finishedRoot)
                return LineKind.Unparsable;

            var total = (decimal)fresh + cached + output;
            if (total <= 0m) return LineKind.Other;
            if (total > OverviewUsageProjector.MaxSafe || createdAt is null) return LineKind.Unplaceable;
            step = new AntigravityStepUsage(conversationId, createdAt.Value, model, fresh, cached, output);
            return LineKind.Step;
        }
        finally
        {
            jsonBuf.AsSpan(0, ReadBufferBytes).Clear();
            ArrayPool<byte>.Shared.Return(jsonBuf);
            prevTail.AsSpan(0, 16).Clear();
            ArrayPool<byte>.Shared.Return(prevTail);
        }
    }

    private static void HandleOversizedToken(
        byte[] jsonBuf,
        ref int jsonLen,
        int depth,
        TargetProp pendingProp,
        ref bool skippingString,
        ref bool inEscape,
        ref int hexRemaining,
        ref bool jsonFailed,
        ref bool fallbackToSlowPath)
    {
        var origLen = jsonLen;
        var i = 0;
        while (i < jsonLen && IsJsonWhitespace(jsonBuf[i])) i++;
        byte separator = 0;
        if (i < jsonLen && (jsonBuf[i] == (byte)':' || jsonBuf[i] == (byte)','))
        {
            separator = jsonBuf[i++];
            while (i < jsonLen && IsJsonWhitespace(jsonBuf[i])) i++;
        }

        if (i == jsonLen)
        {
            if (separator != 0)
            {
                jsonBuf[0] = separator;
                jsonLen = 1;
            }
            else
            {
                jsonLen = 0;
            }
            return;
        }

        // Compact leading whitespace (including after ':' or ',') while preserving any token that follows.
        var prefixLen = separator != 0 ? 1 : 0;
        if (i > prefixLen)
        {
            var remLen = jsonLen - i;
            if (separator != 0) jsonBuf[0] = separator;
            jsonBuf.AsSpan(i, remLen).CopyTo(jsonBuf.AsSpan(prefixLen));
            jsonLen = prefixLen + remLen;
            return;
        }

        if (jsonBuf[prefixLen] != (byte)'"')
        {
            // Oversized non-string token (for example a >64 KiB number literal) switches to bounded slow path.
            fallbackToSlowPath = true;
            return;
        }

        var bodyStart = prefixLen + 1;
        var res = AdvanceStringSkip(jsonBuf.AsSpan(bodyStart, jsonLen - bodyStart),
            ref inEscape, ref hexRemaining, out var closedAt);
        if (res == StringSkipResult.Invalid)
        {
            jsonFailed = true;
            return;
        }

        if (res == StringSkipResult.Continue)
        {
            // Unclosed string spanning > 64 KiB: safe to skip in place for non-target fields, nested values,
            // or property names > 64 KiB (all 5 target property names fit well within 128 bytes even escaped).
            if (depth > 1 || pendingProp == TargetProp.None)
            {
                var newLen = 0;
                if (separator != 0) jsonBuf[newLen++] = separator;
                jsonBuf[newLen++] = (byte)'"';
                jsonLen = newLen;
                skippingString = true;
                return;
            }

            fallbackToSlowPath = true;
            return;
        }

        // Closed string inside jsonBuf (for example a property name followed by spaces before ':'):
        // preserve the exact string bytes and strip trailing whitespace after the closing quote.
        var strEnd = bodyStart + closedAt + 1;
        var strLen = strEnd - prefixLen;
        var wsEnd = strEnd;
        while (wsEnd < jsonLen && IsJsonWhitespace(jsonBuf[wsEnd])) wsEnd++;
        if (wsEnd > strEnd)
        {
            var tailLen = jsonLen - wsEnd;
            if (tailLen > 0) jsonBuf.AsSpan(wsEnd, tailLen).CopyTo(jsonBuf.AsSpan(strEnd));
            jsonLen = strEnd + tailLen;
            if (jsonLen < origLen) return;
        }

        // No trailing whitespace to remove (the closed string itself fills the 64 KiB buffer).
        // Collapse to "" only when guaranteed not to be a target property name or target value.
        if ((depth > 1 || pendingProp == TargetProp.None) && strLen > 128)
        {
            var newLen = 0;
            if (separator != 0) jsonBuf[newLen++] = separator;
            jsonBuf[newLen++] = (byte)'"';
            jsonBuf[newLen++] = (byte)'"';
            var tailLen = jsonLen - strEnd;
            if (tailLen > 0) jsonBuf.AsSpan(strEnd, tailLen).CopyTo(jsonBuf.AsSpan(newLen));
            jsonLen = newLen + tailLen;
            if (jsonLen < origLen) return;
        }

        fallbackToSlowPath = true;
    }

    private static StringSkipResult AdvanceStringSkip(ReadOnlySpan<byte> span, ref bool inEscape,
        ref int hexRemaining, out int closedAt)
    {
        closedAt = -1;
        for (var i = 0; i < span.Length; i++)
        {
            var b = span[i];
            if (hexRemaining > 0)
            {
                if (!IsAsciiHexDigit(b)) return StringSkipResult.Invalid;
                hexRemaining--;
                continue;
            }
            if (inEscape)
            {
                inEscape = false;
                if (b is (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'b' or (byte)'f'
                    or (byte)'n' or (byte)'r' or (byte)'t')
                    continue;
                if (b == (byte)'u')
                {
                    hexRemaining = 4;
                    continue;
                }
                return StringSkipResult.Invalid;
            }
            if (b == (byte)'"')
            {
                closedAt = i;
                return StringSkipResult.Closed;
            }
            if (b == (byte)'\\')
            {
                inEscape = true;
                continue;
            }
            if (b < 0x20) return StringSkipResult.Invalid;
        }
        return StringSkipResult.Continue;
    }

    private static bool IsJsonWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r';

    private static bool IsAsciiHexDigit(byte b) =>
        (b >= (byte)'0' && b <= (byte)'9')
        || (b >= (byte)'a' && b <= (byte)'f')
        || (b >= (byte)'A' && b <= (byte)'F');

    private LineKind ReadCounters(ReadOnlySpan<byte> json, string conversationId, out AntigravityStepUsage step)
    {
        step = default;
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaximumJsonDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return LineKind.Other;
        DateTimeOffset? createdAt = null;
        string? model = null;
        long fresh = 0;
        long cached = 0;
        long output = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("created_at"u8)) createdAt = ReadCreatedAtProperty(ref reader);
            else if (reader.ValueTextEquals("model"u8)) model = ReadModelProperty(ref reader);
            else if (reader.ValueTextEquals("input_tokens"u8)) fresh = ReadCountProperty(ref reader);
            else if (reader.ValueTextEquals("cache_read_tokens"u8)) cached = ReadCountProperty(ref reader);
            else if (reader.ValueTextEquals("output_tokens"u8)) output = ReadCountProperty(ref reader);
            else reader.Skip(); // content, thinking, tool_calls and the rest stay undecoded
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return LineKind.Unparsable;

        var total = (decimal)fresh + cached + output;
        if (total <= 0m) return LineKind.Other;
        if (total > OverviewUsageProjector.MaxSafe || createdAt is null) return LineKind.Unplaceable;
        step = new AntigravityStepUsage(conversationId, createdAt.Value, model, fresh, cached, output);
        return LineKind.Step;
    }

    private static DateTimeOffset? ReadCreatedAtProperty(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType == JsonTokenType.String) return ReadCreatedAt(ref reader);
        reader.Skip();
        return null;
    }

    private static DateTimeOffset? ReadCreatedAt(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String) return null;
        if (!reader.ValueIsEscaped && reader.ValueSpan.Length <= 64)
        {
            Span<char> chars = stackalloc char[64];
            var n = Encoding.UTF8.GetChars(reader.ValueSpan, chars);
            return DateTimeOffset.TryParse(chars[..n], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stepAt)
                ? stepAt : null;
        }
        var text = reader.GetString();
        return text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed : null;
    }

    private string? ReadModelProperty(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType == JsonTokenType.String) return ReadSharedModel(ref reader);
        reader.Skip();
        return null;
    }

    private string? ReadSharedModel(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String) return null;
        if (!reader.ValueIsEscaped)
        {
            var span = reader.ValueSpan;
            for (var i = 0; i < _modelBytes.Count; i++)
            {
                if (span.SequenceEqual(_modelBytes[i].Utf8))
                    return _modelBytes[i].Value;
            }
        }
        var model = Shared(reader.GetString());
        if (model is not null && !reader.ValueIsEscaped && _modelBytes.Count < 64)
            _modelBytes.Add((reader.ValueSpan.ToArray(), model));
        return model;
    }

    // A whole non-negative count. A counter the line leaves out adds nothing, and so does a negative or
    // non-integral value.
    private static long ReadCountProperty(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType is JsonTokenType.Number or JsonTokenType.String)
            return ReadCountValue(ref reader);
        reader.Skip();
        return 0L;
    }

    private static long ReadCountValue(ref Utf8JsonReader reader)
    {
        long count;
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (!reader.TryGetInt64(out count)) count = 0L;
                break;
            case JsonTokenType.String:
                if (!reader.ValueIsEscaped && reader.ValueSpan.Length <= 32)
                {
                    Span<char> chars = stackalloc char[32];
                    var n = Encoding.UTF8.GetChars(reader.ValueSpan, chars);
                    if (!long.TryParse(chars[..n], NumberStyles.None, CultureInfo.InvariantCulture, out count))
                        count = 0L;
                }
                else if (!long.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out count))
                {
                    count = 0L;
                }
                break;
            default:
                count = 0L;
                break;
        }
        return count > 0L ? count : 0L;
    }

    // Every call repeats its model name; keep one string per name.
    private string? Shared(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        if (_models.TryGetValue(model, out var shared)) return shared;
        _models.Add(model, model);
        return model;
    }

    // Unchanged files and coverage republish the same snapshot instance.
    private AntigravityLedgerSnapshot Publish(DateTimeOffset at, bool complete)
    {
        if (_orderedStale)
        {
            _ordered = _files.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .SelectMany(pair => pair.Value.Steps)
                .OrderBy(step => step.At)
                .ThenBy(step => step.ConversationId, StringComparer.Ordinal)
                .ToArray();
            _orderedStale = false;
            _published = null;
        }

        var count = CountBefore(_ordered, at);
        if (_published is { } prior && prior.Steps.Length == count && prior.Ledger.Complete == complete)
            return prior;
        return _published = Snapshot(_ordered[..count], complete, Fingerprint(count, complete));
    }

    internal static AntigravityLedgerSnapshot Snapshot(AntigravityStepUsage[] steps, bool complete, long fingerprint)
    {
        var rows = new OverviewNativeRow[steps.Length];
        for (var i = 0; i < steps.Length; i++)
            rows[i] = new OverviewNativeRow(steps[i].At, steps[i].Model, steps[i].TotalTokens, steps[i].ConversationId);
        return new AntigravityLedgerSnapshot(new OverviewLedger(rows, [], complete), steps, fingerprint);
    }

    // Steps are ordered by time, so those before the cutoff are a prefix.
    private static int CountBefore(AntigravityStepUsage[] steps, DateTimeOffset at)
    {
        var low = 0;
        var high = steps.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (steps[middle].At < at) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    // Uses no randomized string hashing, so it is stable across processes. Every cached file contributes
    // its path, length, last write time, step count and tokens, so any appended line and any conversation
    // that appears or goes away moves the value; the included step count and coverage complete it.
    private long Fingerprint(int included, bool complete)
    {
        unchecked
        {
            long sum = 0;
            long xor = 0;
            long steps = 0;
            long tokens = 0;
            foreach (var (path, file) in _files)
            {
                var entry = Mix(Mix(Mix(Mix(Mix(PathHash(path), file.Length), file.LastWriteTicksUtc),
                    file.Steps.Length), file.Tokens), file.Lossy ? 1 : 0);
                sum += entry;
                xor ^= entry;
                steps += file.Steps.Length;
                tokens += file.Tokens;
            }
            var value = Mix(Mix(Mix(Mix(Mix(Mix(Mix(FingerprintSeed, _files.Count), steps), tokens), sum), xor),
                included), complete ? 1 : 2);
            return value == 0 ? 1 : value;
        }
    }

    private static long Mix(long hash, long value)
    {
        unchecked
        {
            var x = ((ulong)hash * 0x9E37_79B9_7F4A_7C15UL) ^ (ulong)value;
            x = (x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D0_49BB_1331_11EBUL;
            return (long)(x ^ (x >> 31));
        }
    }

    // FNV-1a over the case-folded path, matching the case-insensitive file keys.
    private static long PathHash(string path)
    {
        unchecked
        {
            var hash = 0xCBF2_9CE4_8422_2325UL;
            foreach (var c in path)
            {
                hash ^= char.ToUpperInvariant(c);
                hash *= 0x0000_0100_0000_01B3UL;
            }
            return (long)hash;
        }
    }

    private static long TokenSum(AntigravityStepUsage[] steps)
    {
        long sum = 0;
        foreach (var step in steps) sum = unchecked(sum + step.TotalTokens);
        return sum;
    }

    private static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsUnder(string path, string directory) =>
        path.Length > directory.Length
        && path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
        && (Path.EndsInDirectorySeparator(directory)
            || path[directory.Length] == Path.DirectorySeparatorChar
            || path[directory.Length] == Path.AltDirectorySeparatorChar);
}
