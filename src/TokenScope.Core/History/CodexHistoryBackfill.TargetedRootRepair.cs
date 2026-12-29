using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.History;

internal sealed record HistoryTargetedRootRepairResult(
    bool Applied,
    string Reason,
    int TokenEvents = 0,
    int ExactSamplesChanged = 0);

public sealed partial class CodexHistoryBackfill
{
    private const int TargetedRootMaximumSourceBytes = 512 * 1024 * 1024;
    private const int TargetedRootMaximumLineBytes = 16 * 1024 * 1024;
    private const int TargetedRootReadChunkBytes =
        TargetedRootMaximumLineBytes + 256 * 1024;
    private const int TargetedRootMaximumTokenEvents = 100_000;

    internal static bool IsWithinTargetedSourceByteBudget(long sourceBytes) =>
        sourceBytes <= TargetedRootMaximumSourceBytes;

    internal static bool IsWithinTargetedTokenEventBudget(long tokenEvents) =>
        tokenEvents <= TargetedRootMaximumTokenEvents;

    internal async Task<HistoryTargetedRootRepairResult>
        RepairNoHistoryParentlessRootAsync(
            string sourcePath,
            IReadOnlyList<string> allowedRoots,
            TimeSpan minimumAge,
            CancellationToken cancellationToken = default)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        if (allowedRoots.Count == 0
            || !allowedRoots.Any(root => IsPathWithin(sourcePath, root))
            || HasExistingReparsePoint(sourcePath, allowedRoots))
        {
            return new(false, "source_outside_allowed_roots");
        }

        await _runGate.WaitAsync(cancellationToken);
        try
        {
            var candidate = await _repository.GetHistoryByteZeroRootCandidateAsync(
                sourcePath,
                cancellationToken);
            if (candidate is null)
            {
                return new(false, "not_eligible");
            }

            return await RepairNoHistoryParentlessRootExclusiveAsync(
                candidate,
                allowedRoots,
                minimumAge,
                cancellationToken);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<HistoryTargetedRootRepairResult>
        RepairNoHistoryParentlessRootExclusiveAsync(
            HistoryByteZeroRootCandidate candidate,
            IReadOnlyList<string> allowedRoots,
            TimeSpan minimumAge,
            CancellationToken cancellationToken)
    {
        var sourcePath = Path.GetFullPath(candidate.SourcePath);
        if (allowedRoots.Count == 0
            || !allowedRoots.Any(root => IsPathWithin(sourcePath, root))
            || HasExistingReparsePoint(sourcePath, allowedRoots))
        {
            return new(false, "source_outside_allowed_roots");
        }

        if (DateTimeOffset.UtcNow - candidate.LastWriteAt < minimumAge)
        {
            return new(false, "source_too_young");
        }

        FileStream? sourceLease = null;
        try
        {
            sourceLease = new FileStream(
                HistoryReadPath(sourcePath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
        }
        catch (IOException)
        {
            if (sourceLease is not null)
            {
                await sourceLease.DisposeAsync();
            }

            return new(false, "source_busy");
        }

        var heldSourceLease = sourceLease;
        await using var sourceLeaseScope = heldSourceLease;

        var file = new FileInfo(sourcePath);
        file.Refresh();
        if (!file.Exists
            || file.Length != candidate.SealedLength
            || file.LastWriteTimeUtc != candidate.LastWriteAt.UtcDateTime)
        {
            return new(false, "source_metadata_changed");
        }

        if (!IsWithinTargetedSourceByteBudget(file.Length))
        {
            return new(false, "source_exceeds_512_mib");
        }

        var collectorContinuity = await SourceContinuityFingerprint.VerifyAsync(
            HistoryReadPath(sourcePath),
            candidate.SealedLength,
            candidate.CollectorContinuityFingerprint,
            verifyAllBlocks: true,
            cancellationToken);
        if (!collectorContinuity.IsMatch)
        {
            return new(false, "collector_continuity_mismatch");
        }

        heldSourceLease.Position = 0;
        using var sealedCapture = await SourceContinuityFingerprint.CreateCaptureAsync(
            heldSourceLease,
            candidate.SealedLength,
            previousFingerprint: null,
            cancellationToken);
        var sealedFingerprint = sealedCapture.CreateFingerprint();

        var head = await SharedJsonlReader.ReadCompleteLinesAsync(
            HistoryReadPath(sourcePath),
            0,
            SharedJsonlReader.DefaultChunkBytes,
            TargetedRootMaximumLineBytes,
            cancellationToken: cancellationToken);
        if (head.Lines.Count == 0)
        {
            return new(false, "canonical_identity_unreadable");
        }

        ParsedTelemetryEvent? metadata;
        try
        {
            metadata = _parser.Parse(
                sourcePath,
                head.Lines[0],
                includeContent: false);
        }
        catch (Exception exception) when (
            exception is System.Text.Json.JsonException or FormatException)
        {
            return new(false, "canonical_identity_unreadable");
        }

        if (metadata?.Kind != "session_meta"
            || !string.Equals(
                metadata.SessionId,
                candidate.SessionId,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                ExtractCanonicalSessionIdFromPath(sourcePath),
                candidate.SessionId,
                StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "canonical_identity_mismatch");
        }

        var declaration = await ReadForkDeclarationAsync(
            file,
            new HistoryBackfillOptions
            {
                SessionsRoot = file.DirectoryName!,
                Enabled = true,
                ReadChunkBytes = TargetedRootReadChunkBytes,
                MaxLineBytes = TargetedRootMaximumLineBytes
            }.Normalize(),
            cancellationToken);
        if (!declaration.Readable
            || declaration.Ambiguous
            || declaration.ParentSessionId is not null
            || declaration.IndependentZeroPrefix)
        {
            return new(false, "fork_or_ambiguous_identity");
        }

        var samples = new List<TokenSampleBatchItem>();
        var fingerprints = new List<HistoryTokenFingerprint>();
        var serviceTiers = new List<CodexServiceTierEvent>();
        TokenUsage? previous = null;
        ParsedTelemetryEvent? lastToken = null;
        long ordinal = 0;
        long readOffset = 0;
        // An oversized record whose head proves it is not a token observation
        // (a compaction history, a response item, a non-token event) is
        // skipped like the ordinary replay does; it cannot break the exact
        // delta chain. Only a possibly token-bearing oversized record keeps
        // the root fail-closed, and that case is reported by its own reason.
        var discardingNonToken = false;
        var skippedNonTokenOversized = 0;
        while (readOffset < candidate.SealedLength)
        {
            var remaining = candidate.SealedLength - readOffset;
            var read = await SharedJsonlReader.ReadCompleteLinesAsync(
                HistoryReadPath(sourcePath),
                readOffset,
                checked((int)Math.Min(remaining, TargetedRootReadChunkBytes)),
                TargetedRootMaximumLineBytes,
                discardLeadingOversizedLine: discardingNonToken,
                cancellationToken: cancellationToken,
                leadingOversizedLineIsNonToken: discardingNonToken);
            if (read.SkippedOversizedLines != 0
                || read.OversizedLineBoundaries.Count != 0
                || (read.IsDiscardingOversizedLine
                    && !read.IsDiscardingNonTokenOversizedLine))
            {
                return new(false, "oversized_token_capable_line");
            }

            if (read.NextOffset <= readOffset
                || read.NextOffset > candidate.SealedLength
                || read.FileLength != candidate.SealedLength
                || (read.HasIncompleteTail
                    && !read.IsDiscardingOversizedLine
                    && read.NextOffset == candidate.SealedLength)
                || (read.Lines.Count == 0 && !read.IsDiscardingNonTokenOversizedLine
                    && read.SkippedNonTokenOversizedLines == 0))
            {
                return new(false, "source_not_complete_jsonl");
            }

            skippedNonTokenOversized += read.SkippedNonTokenOversizedLines;
            discardingNonToken = read.IsDiscardingNonTokenOversizedLine;

            foreach (var line in read.Lines)
            {
                var envelope = CodexTokenEnvelopeClassifier.Classify(line);
                if (envelope == CodexTokenEnvelopeClassification.NonToken)
                {
                    try
                    {
                        using var _ = System.Text.Json.JsonDocument.Parse(line);
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        return new(false, "source_not_complete_jsonl");
                    }

                    if (CodexServiceTierRecord.IsCandidate(line)
                        && CodexServiceTierRecord.TryParseContext(
                            line,
                            out var tierObservedAt,
                            out var serviceTier,
                            out var contextModel,
                            CodexServiceTierRecord.ReadHistoryStartOrdinal(head.Lines[0])))
                    {
                        serviceTiers.Add(
                            new CodexServiceTierEvent(
                                candidate.SessionId,
                                tierObservedAt,
                                serviceTier,
                                tierObservedAt >= metadata.Timestamp ? contextModel : null));
                    }

                    continue;
                }

                if (envelope == CodexTokenEnvelopeClassification.Unclassifiable
                    || !IsWithinTargetedTokenEventBudget(ordinal + 1))
                {
                    return new(false, !IsWithinTargetedTokenEventBudget(ordinal + 1)
                            ? "token_event_budget_exceeded"
                            : "token_ordinal_untrusted");
                }

                ParsedTelemetryEvent? parsed;
                try
                {
                    parsed = _parser.Parse(sourcePath, line, includeContent: false);
                }
                catch (Exception exception) when (
                    exception is System.Text.Json.JsonException or FormatException)
                {
                    return new(false, "token_parse_error");
                }

                if (parsed?.Kind != "token_count"
                    || parsed.TotalTokenUsage is not { } total
                    || !IsValid(total)
                    || previous is not null && !total.IsMonotonicFrom(previous))
                {
                    return new(false, "token_sequence_untrusted");
                }

                var delta = previous is null
                    ? CanonicalSessionIdentity.GetPageId(sourcePath) is not null
                        ? GetRecoverableLastUsage(parsed, total)
                        : total.DeltaFrom(TokenUsage.Empty)
                    : total.DeltaFrom(previous);
                var fingerprint = new HistoryTokenFingerprint(
                    sourcePath,
                    ordinal,
                    total,
                    parsed.LastTokenUsage,
                    parsed.ContextWindow);
                fingerprints.Add(fingerprint);
                samples.Add(
                    new TokenSampleBatchItem(
                        new TokenSample(
                            parsed.EventKey,
                            "codex",
                            candidate.SessionId,
                            parsed.Timestamp,
                            total,
                            delta,
                            delta is null,
                            ProvenanceGrade.LocalExact)
                        {
                            LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                                "codex", candidate.SessionId, CanonicalSessionIdentity.LedgerOrdinal(sourcePath, ordinal)),
                            TokenOrdinal = CanonicalSessionIdentity.LedgerOrdinal(sourcePath, ordinal),
                            SemanticFingerprint =
                                EventKeyFactory.CreateTokenSemanticFingerprint(
                                    parsed.Timestamp,
                                    total,
                                    parsed.LastTokenUsage,
                                    parsed.ContextWindow)
                        },
                        Persist: delta is null || !IsZero(delta)));
                ordinal++;
                previous = total;
                lastToken = parsed;
            }

            readOffset = read.NextOffset;
        }

        if (readOffset != candidate.SealedLength
            || discardingNonToken
            || ordinal == 0
            || previous is null
            || lastToken is null)
        {
            return new(false, "no_token_evidence");
        }

        if (skippedNonTokenOversized > 0)
        {
            await _repository.RecordHistoryBackfillIssueAsync(
                new HistoryBackfillIssue(
                    sourcePath,
                    0,
                    "oversized_non_token_line",
                    $"{skippedNonTokenOversized} oversized non-token record(s) (such as a compaction history) were skipped during the strict root replay; the exact-delta chain is unaffected.",
                    DateTimeOffset.UtcNow),
                cancellationToken);
        }

        // Acquire the mandatory prefix lock only after all path-based preflight
        // reads have finished. Holding it through publication keeps the proven
        // prefix immutable without rejecting Codex's already-open append handle.
        // A later append begins at SealedLength and is reconciled as a suffix.
        if (!OperatingSystem.IsWindows())
        {
            return new(false, "source_lock_unsupported");
        }

        try
        {
            heldSourceLease.Lock(0, candidate.SealedLength);
        }
        catch (IOException)
        {
            return new(false, "source_busy");
        }

        file.Refresh();
        heldSourceLease.Position = 0;
        using var finalCapture = await SourceContinuityFingerprint.CreateCaptureAsync(
            heldSourceLease,
            candidate.SealedLength,
            previousFingerprint: null,
            cancellationToken);
        var finalFingerprint = finalCapture.CreateFingerprint();
        if (!file.Exists
            || file.Length != candidate.SealedLength
            || file.LastWriteTimeUtc != candidate.LastWriteAt.UtcDateTime
            || !string.Equals(
                sealedFingerprint,
                finalFingerprint,
                StringComparison.Ordinal))
        {
            return new(false, "source_changed_during_preflight");
        }

        var now = DateTimeOffset.UtcNow;
        var checkpoint = new HistoryBackfillCheckpoint(
            sourcePath,
            candidate.SealedLength,
            candidate.SealedLength,
            candidate.LastWriteAt,
            "complete",
            null,
            candidate.SessionId,
            previous,
            true,
            ordinal,
            ordinal,
            0,
            0,
            now,
            now,
            ordinal,
            CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
        var session = CreateHistorySessionUsage(
            sourcePath, candidate.SessionId, lastToken, ordinalTrusted: true);
        var historyMarker = new SourceContinuityMarker(
            ContinuityScope,
            sourcePath,
            candidate.SealedLength,
            sealedFingerprint,
            now);
        TokenSampleBatchWriteResult write;
        try
        {
            write = await _repository.PublishHistoryChunkAsync(
                samples,
                fingerprints,
                session,
                checkpoint,
                historyMarker,
                candidate,
                cancellationToken);
        }
        catch (HistoryCandidateChangedException)
        {
            return new(false, "candidate_changed_before_publish");
        }
        if (write.SemanticConflict is not null)
        {
            await RecordForkIssueAsync(
                sourcePath,
                "semantic_token_conflict",
                "The targeted byte-zero root replay conflicted with existing exact evidence and was rolled back.",
                cancellationToken);
            return new(false, "semantic_token_conflict");
        }

        await _repository.RecordCodexServiceTiersAsync(
            sourcePath,
            0,
            candidate.SealedLength,
            serviceTiers,
            cancellationToken);
        return new(true, "complete", checked((int)ordinal), write.ExactSamplesChanged);
    }

    private static bool HasExistingReparsePoint(
        string sourcePath,
        IReadOnlyList<string> allowedRoots,
        HashSet<string>? checkedDirectories = null)
    {
        try
        {
            foreach (var rootValue in allowedRoots)
            {
                var root = Path.GetFullPath(rootValue);
                if (!IsPathWithin(sourcePath, root))
                {
                    continue;
                }

                // Only inventory checks supply a batch-local set. Open, repair and
                // commit checks still walk the entire path without a memo.
                if (checkedDirectories?.Contains(root) != true)
                {
                    if (SourceFileStat.TryPlainAttributes(root, out var attributes))
                    {
                        if ((attributes & FileAttributes.Directory) != 0) checkedDirectories?.Add(root);
                    }
                    else
                    {
                        var directory = new DirectoryInfo(root);
                        if (directory.Exists)
                        {
                            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return true;
                            checkedDirectories?.Add(root);
                        }
                    }
                }

                var current = root;
                var components = Path.GetRelativePath(root, sourcePath).Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < components.Length; i++)
                {
                    current = Path.Combine(current, components[i]);
                    var ancestor = i < components.Length - 1;
                    if (ancestor && checkedDirectories?.Contains(current) == true) continue;
                    // Both modes stop at a missing or unobservable component.
                    // A traversable child can still exist under a restricted parent.
                    if (!SourceFileStat.TryPlainAttributes(current, out var attributes))
                    {
                        if (!File.Exists(current) && !Directory.Exists(current)) break;
                        attributes = File.GetAttributes(current);
                    }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                    if (ancestor && (attributes & FileAttributes.Directory) != 0)
                        checkedDirectories?.Add(current);
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
            return true;
        }

        return false;
    }
}

// The handle follows the original file across renames; check the path again at commit.
// Writers retain read/write access; a later append is outside this batch.
internal sealed class ActivePrefixRead : IAsyncDisposable
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [System.Runtime.InteropServices.FieldOffset(28)] public uint Volume;
        [System.Runtime.InteropServices.FieldOffset(44)] public uint IndexHigh;
        [System.Runtime.InteropServices.FieldOffset(48)] public uint IndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, out FileInformation info);

    private const int LinuxAtEmptyPath = 0x1000;
    private const uint LinuxStatxIno = 0x00000100u;
    private const uint LinuxStatxBtime = 0x00000800u;
    private const int LinuxEnosys = 38;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [System.Runtime.InteropServices.FieldOffset(0x00)] public uint Mask;
        [System.Runtime.InteropServices.FieldOffset(0x20)] public ulong Inode;
        [System.Runtime.InteropServices.FieldOffset(0x50)] public long BirthSec;
        [System.Runtime.InteropServices.FieldOffset(0x58)] public uint BirthNsec;
        [System.Runtime.InteropServices.FieldOffset(0x88)] public uint DevMajor;
        [System.Runtime.InteropServices.FieldOffset(0x8c)] public uint DevMinor;
    }

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(
        System.Runtime.InteropServices.CallingConvention.Cdecl,
        SetLastError = true)]
    private delegate int LinuxStatxDelegate(
        int dirfd,
        [System.Runtime.InteropServices.MarshalAs(
            System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)]
        string pathname,
        int flags,
        uint mask,
        out LinuxStatx statxbuf);

    private static readonly LinuxStatxDelegate? LinuxStatxCall = ResolveLinuxStatx();

    private static LinuxStatxDelegate? ResolveLinuxStatx()
    {
        if (!OperatingSystem.IsLinux()) return null;
        string[] candidates = ["libc.so.6", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1", "libc"];
        foreach (var libraryName in candidates)
        {
            if (!System.Runtime.InteropServices.NativeLibrary.TryLoad(libraryName, out var library))
                continue;
            if (System.Runtime.InteropServices.NativeLibrary.TryGetExport(library, "statx", out var symbol))
                return System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<LinuxStatxDelegate>(symbol);
            System.Runtime.InteropServices.NativeLibrary.Free(library);
        }

        var mainProgram = System.Runtime.InteropServices.NativeLibrary.GetMainProgramHandle();
        return mainProgram != IntPtr.Zero
            && System.Runtime.InteropServices.NativeLibrary.TryGetExport(mainProgram, "statx", out var mainSymbol)
            ? System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<LinuxStatxDelegate>(mainSymbol)
            : null;
    }

    private static bool TryReadLinuxIdentity(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        out string identity)
    {
        identity = string.Empty;
        if (LinuxStatxCall is not { } statx) return false;
        if (handle.IsInvalid)
            throw new IOException("Cannot verify the open history file identity.");

        var addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            var fd = handle.DangerousGetHandle().ToInt32();
            if (statx(fd, string.Empty, LinuxAtEmptyPath, LinuxStatxIno | LinuxStatxBtime, out var info) != 0)
            {
                if (System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == LinuxEnosys)
                    return false;
                throw new IOException("Cannot verify the open history file identity.");
            }

            if ((info.Mask & LinuxStatxIno) == 0)
                return false;

            // Include birth time only when the filesystem reports an immutable STATX_BTIME.
            // Without it (for example on tmpfs), File.GetCreationTimeUtc falls back to
            // min(ctime, mtime), which advances on every append and breaks handle identity.
            identity = (info.Mask & LinuxStatxBtime) != 0
                ? $"linux:{info.DevMajor:x8}:{info.DevMinor:x8}:{info.Inode:x16}:{info.BirthSec:x16}:{info.BirthNsec:x8}"
                : $"linux:{info.DevMajor:x8}:{info.DevMinor:x8}:{info.Inode:x16}";
            return true;
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }

    internal static string ReadIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (OperatingSystem.IsWindows())
        {
            var created = File.GetCreationTimeUtc(handle).Ticks;
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("Cannot verify the open history file identity.");
            return $"{info.Volume:x8}:{info.IndexHigh:x8}{info.IndexLow:x8}:{created:x16}";
        }

        if (OperatingSystem.IsLinux() && TryReadLinuxIdentity(handle, out var linuxIdentity))
            return linuxIdentity;

        return File.GetCreationTimeUtc(handle).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private readonly FileStream _stream;
    private readonly string _path;
    private readonly long _length;
    private readonly long _lastWriteTicks;
    private readonly long? _changeTimeTicks;
    private readonly VerifiedPrefixCache? _verified;
    private readonly string _verifiedKey;
    private LastReadProof? _lastRead;
    internal string Identity { get; }
    internal long Length => _length;
    internal long End => _stream.Position;
    internal long CurrentLength => _stream.Length;

    private sealed record LastReadProof(
        long Start,
        string? PreviousFingerprint,
        long End,
        string Proof,
        byte[]? TailWitness,
        byte[]? AppendedWitness,
        SourceGeneration? Generation);

    public ActivePrefixRead(string path, VerifiedPrefixCache? verified = null, string lane = "")
    {
        _path = path;
        _verified = verified;
        // Share verified prefixes between the active history and quota-history lanes for the same physical file.
        var normalizedPath = Path.GetFullPath(path);
        _verifiedKey = string.IsNullOrEmpty(lane)
            || string.Equals(lane, "history", StringComparison.OrdinalIgnoreCase)
            || string.Equals(lane, CodexQuotaHistoryBackfill.ContinuityScope, StringComparison.OrdinalIgnoreCase)
            ? normalizedPath
            : lane + "\u001f" + normalizedPath;
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            _length = _stream.Length;
            Identity = ReadIdentity(_stream.SafeFileHandle);
            _lastWriteTicks = File.GetLastWriteTimeUtc(_stream.SafeFileHandle).Ticks;
            _changeTimeTicks = SourceGeneration.TryRead(_stream.SafeFileHandle)?.ChangeTime;
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    internal bool EndsWithLf(long boundary)
    {
        Span<byte> single = stackalloc byte[1];
        return boundary > 0 && boundary <= _stream.Length
            && RandomAccess.Read(_stream.SafeFileHandle, single, boundary - 1) == 1
            && single[0] == (byte)'\n';
    }

    internal async Task<JsonlReadResult> ReadAsync(long start, long limit,
        HistoryBackfillOptions options, SourceContinuityMarker? previous,
        bool discard, bool nonToken, CancellationToken token)
    {
        if (start < 0 || start > limit || limit > _length
            || previous is not null && previous.ByteOffset != start
            || start > 0 && (previous is null || !discard && !EndsWithLf(start)))
            throw new InvalidDataException("invalidated");
        if (start > 0 && !SourceContinuityFingerprint.IsVersion2(previous!.Fingerprint))
            throw new InvalidDataException("invalidated");
        var count = checked((int)Math.Min(limit - start, Math.Min(options.ReadChunkBytes, options.MaxBytesPerBatch)));
        JsonlReadResult result;
        try
        {
            result = await SharedJsonlReader.ReadCompleteLinesAsync(_stream, start, count,
                options.MaxLineBytes, discard, token, captureContinuityProof: true,
                previousContinuityFingerprint: previous?.Fingerprint,
                leadingOversizedLineIsNonToken: nonToken,
                trackPostReadWitness: true);
        }
        catch (IOException) when (previous is not null)
        {
            // Separate a changed generation from a transient read failure.
            await VerifyAsync(start, previous.Fingerprint, discard, token, forceFull: true);
            throw;
        }
        if (End != start + count || _stream.Length < _length)
            throw new InvalidDataException("invalidated");
        if (previous is not null && result.ContinuityFingerprint is not null)
        {
            _lastRead = new LastReadProof(
                start,
                previous.Fingerprint,
                result.NextOffset,
                result.ContinuityFingerprint,
                result.TailWitness,
                result.AppendedWitness,
                SourceGeneration.TryRead(_stream.SafeFileHandle));
        }
        return result;
    }

    // Capture a bounded witness before proving the entire prefix. Only the returned
    // path/identity/length/LF/tail check runs under SQLite's immediate write lock.
    internal async Task<Func<long>> VerifyAsync(long boundary, string proof, bool discard,
        CancellationToken token, bool forceFull = false)
    {
        // A short append leaves the two 64 KiB witnesses overlapping. Read
        // their union once, but compare each digest at its own exact boundary.
        // The check under the write lock still opens the path again.
        VerifiedPrefix prior = default;
        var canExtend = !forceFull && _verified is not null && SourceContinuityFingerprint.IsVersion2(proof)
            && _verified.TryGet(_verifiedKey, Identity, _length, _lastWriteTicks, _changeTimeTicks, out prior)
            && prior.Witness is not null && prior.Offset >= 0 && prior.Offset <= boundary;
        var together = canExtend && boundary - prior.Offset < TailBytes;
        var (tail, previousTail) = ReadTails(boundary, discard, together ? prior.Offset : null);
        TimeSpan? extends = null;
        if (canExtend)
        {
            previousTail ??= ReadTails(prior.Offset, discard: true).Current;
            if (previousTail.AsSpan().SequenceEqual(prior.Witness))
            {
                if (_lastRead is { } read
                    && read.Start == prior.Offset
                    && string.Equals(read.PreviousFingerprint, prior.Fingerprint, StringComparison.Ordinal)
                    && read.End == boundary
                    && string.Equals(read.Proof, proof, StringComparison.Ordinal)
                    && read.TailWitness is not null
                    && tail.AsSpan().SequenceEqual(read.TailWitness))
                {
                    if (boundary - prior.Offset <= TailBytes)
                    {
                        extends = prior.FullProofAt;
                    }
                    else if (read.Generation is { } gen && gen == SourceGeneration.TryRead(_stream.SafeFileHandle))
                    {
                        extends = prior.FullProofAt;
                    }
                    else if (read.AppendedWitness is not null)
                    {
                        var currentAppended = SourceContinuityFingerprint.ComputeStreamRangeWitness(
                            _stream.SafeFileHandle, prior.Offset, boundary - prior.Offset);
                        if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                                currentAppended, read.AppendedWitness))
                        {
                            extends = prior.FullProofAt;
                        }
                    }
                }

                extends ??= await ExtendsVerifiedPrefixAsync(boundary, proof, prior, token);
            }
        }

        if (extends is null)
        {
            using var capture = await SourceContinuityFingerprint.CreateCaptureAsync(
                _stream, boundary, previousFingerprint: null, token);
            if (capture.CreateFingerprint() != proof)
            {
                _verified?.Forget(_verifiedKey);
                throw new InvalidDataException("invalidated");
            }
        }
        if (SourceContinuityFingerprint.IsVersion2(proof))
            _verified?.Record(
                _verifiedKey,
                Identity,
                boundary,
                proof,
                tail,
                extends,
                observedLength: _length,
                lastWriteTicks: _lastWriteTicks,
                changeTimeTicks: _changeTimeTicks);
        return () =>
        {
            if (!ReadTails(boundary, discard).Current.AsSpan().SequenceEqual(tail))
                throw new InvalidDataException("invalidated");
            return CurrentLength;
        };
    }

    // True when the proof equals the remembered proof extended by the bytes appended since: the
    // remembered trailing block is read again and must still match, and only the new bytes are
    // hashed. Any doubt is left to the whole-prefix proof, which alone declares a source invalid.
    // Returns the time of the whole-prefix proof being extended, or null when this proof must be one.
    private async Task<TimeSpan?> ExtendsVerifiedPrefixAsync(
        long boundary, string proof, VerifiedPrefix prior, CancellationToken token)
    {
        var offset = prior.Offset;
        var fingerprint = prior.Fingerprint;
        SourceContinuityFingerprint.Capture capture;
        try
        {
            capture = await SourceContinuityFingerprint.CreateCaptureAsync(_stream, offset, fingerprint, token);
        }
        catch (IOException)
        {
            return null;
        }

        using var verifiedCapture = capture;
        if (offset == boundary)
            return string.Equals(fingerprint, proof, StringComparison.Ordinal) ? prior.FullProofAt : null;

        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            _stream.Position = offset;
            var remaining = boundary - offset;
            while (remaining > 0)
            {
                var read = await _stream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token);
                if (read == 0) return null;
                capture.Append(buffer.AsSpan(0, read));
                remaining -= read;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        return string.Equals(capture.CreateFingerprint(), proof, StringComparison.Ordinal) ? prior.FullProofAt : null;
    }

    private const int TailBytes = 64 * 1024;

    private (byte[] Current, byte[]? Previous) ReadTails(long boundary, bool discard, long? previous = null)
    {
        using var handle = File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (Identity != ReadIdentity(handle) || RandomAccess.GetLength(handle) < Math.Max(_length, boundary))
            throw new InvalidDataException("invalidated");
        var first = Math.Max(0, (previous ?? boundary) - TailBytes);
        var count = checked((int)(boundary - first));
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(count);
        try
        {
            var bytes = buffer.AsSpan(0, count);
            if (RandomAccess.Read(handle, bytes, first) != count
                || count > 0 && !discard && bytes[^1] != (byte)'\n')
                throw new InvalidDataException("invalidated");
            var current = System.Security.Cryptography.SHA256.HashData(bytes[^Math.Min(count, TailBytes)..]);
            if (previous is not { } offset) return (current, null);
            var prior = offset == boundary
                ? current
                : System.Security.Cryptography.SHA256.HashData(bytes[..checked((int)(offset - first))]);
            return (current, prior);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static ActiveFileProgress Progress(JsonlReadResult read, long end, long frozen, long current)
    {
        var complete = read.NextOffset == current && !read.HasIncompleteTail && !read.IsDiscardingOversizedLine;
        var reason = complete ? null : end < frozen ? "budget_paused"
            : read.HasIncompleteTail ? "incomplete_tail" : "budget_paused";
        return new(current, read.NextOffset, reason,
            reason == "incomplete_tail" ? Math.Max(0, frozen - read.NextOffset) : 0, complete);
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}
