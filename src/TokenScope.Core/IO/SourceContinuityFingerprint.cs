using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using TokenScope.Core.History;

namespace TokenScope.Core.IO;

public enum SourceContinuityVerificationStatus
{
    Match,
    LegacyMatch,
    Mismatch,
    Invalid
}

public sealed record SourceContinuityVerification(
    SourceContinuityVerificationStatus Status,
    long BytesRead,
    int BlocksVerified)
{
    public bool IsMatch =>
        Status is SourceContinuityVerificationStatus.Match
            or SourceContinuityVerificationStatus.LegacyMatch;
}

public sealed record SourceContinuityUpdate(
    string Fingerprint,
    long BytesRead,
    bool ReusedPrefix);

public static class SourceContinuityFingerprint
{
    public const int Version2BlockBytes = 1024 * 1024;
    internal const int TailWitnessBytes = 64 * 1024;
    private const int LegacySentinelBytes = 4096;
    private const int HashBytes = 32;
    private const int ReadBufferBytes = 64 * 1024;
    // Reuse at most two buffers per size across all lanes. A verified
    // partial block is always smaller than one MiB and can be read at once.
    private static readonly ArrayPool<byte> PrefixBuffers =
        ArrayPool<byte>.Create(Version2BlockBytes, maxArraysPerBucket: 2);
    private const string Version2Prefix = "v2:";

    /// <summary>
    /// Reports whether a legacy v1 head/tail marker left an unobserved middle.
    /// Version 2 markers do not have this limitation.
    /// </summary>
    public static bool HasUnobservedInterior(long offset)
    {
        return offset > LegacySentinelBytes * 2L;
    }

    public static bool IsVersion2(string? fingerprint)
    {
        return fingerprint?.StartsWith(
            Version2Prefix,
            StringComparison.Ordinal) == true;
    }

    public static bool IsLegacyVersion1(string? fingerprint)
    {
        return fingerprint is { Length: HashBytes * 2 }
            && fingerprint.All(Uri.IsHexDigit);
    }

    internal static bool RequiresFullPostReadVerification(
        long readStartOffset,
        string? previousFingerprint)
    {
        return readStartOffset <= 0 || !IsVersion2(previousFingerprint);
    }

    internal static string EmptyVersion2Fingerprint =>
        EncodeVersion2(0, Array.Empty<byte[]>());

    internal static async Task<Capture> CreateCaptureAsync(
        Stream stream,
        long offset,
        string? previousFingerprint,
        CancellationToken cancellationToken = default,
        bool trackTailWitness = false,
        long trackAppendedFromOffset = -1)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException(
                "A continuity capture requires a readable, seekable stream.",
                nameof(stream));
        }

        ValidateOffset(offset, stream.Length);
        var resumed = TryDecodeVersion2(previousFingerprint, out var state);
        if (resumed && state.Offset != offset)
        {
            throw new IOException(
                "The previous continuity marker does not describe the requested read boundary.");
        }

        if (!resumed && previousFingerprint is not null && !IsLegacyVersion1(previousFingerprint))
        {
            throw new IOException(
                "The previous continuity marker is invalid for a generation capture.");
        }

        // Completed blocks already have a digest. Feed only the trailing
        // bytes into the same streaming hash that will receive the append.
        var remaining = resumed ? offset % Version2BlockBytes : offset;
        var first = offset - remaining;
        var complete = resumed
            ? state.Hashes.Take(checked((int)(first / Version2BlockBytes))).ToList()
            : new List<byte[]>();
        var legacy = !resumed && previousFingerprint is not null;
        var capture = new Capture(
            first,
            complete,
            legacy,
            remaining,
            trackTailWitness,
            trackAppendedFromOffset);
        var bufferSize = resumed ? Math.Max(1, (int)remaining) : ReadBufferBytes;
        if (trackTailWitness && offset > 0 && remaining < TailWitnessBytes)
        {
            bufferSize = Math.Max(bufferSize, checked((int)Math.Min(first, TailWitnessBytes - remaining)));
        }

        var buffer = PrefixBuffers.Rent(bufferSize);
        try
        {
            if (trackTailWitness && offset > 0 && remaining < TailWitnessBytes && first > 0)
            {
                var seedLength = checked((int)Math.Min(first, TailWitnessBytes - remaining));
                stream.Position = first - seedLength;
                var seeded = 0;
                while (seeded < seedLength)
                {
                    var read = await stream.ReadAsync(
                        buffer.AsMemory(seeded, seedLength - seeded),
                        cancellationToken);
                    if (read == 0)
                    {
                        throw new EndOfStreamException(
                            "The source changed while its continuity tail witness was seeded.");
                    }

                    seeded += read;
                }

                capture.SeedTailWitness(buffer.AsSpan(0, seedLength));
            }

            stream.Position = first;
            while (remaining > 0)
            {
                var requested = checked((int)Math.Min(remaining, buffer.Length));
                var read = await stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
                if (read == 0)
                {
                    throw new EndOfStreamException(
                        "The source changed while its continuity prefix was captured.");
                }

                capture.Append(buffer.AsSpan(0, read));
                remaining -= read;
            }

            if (resumed && first != offset && !capture.MatchesPartial(state.Hashes[^1])
                || legacy && !string.Equals(capture.CreateLegacyFingerprint(),
                    previousFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    "The source generation changed before its appended bytes were read.");
            }

            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
        finally
        {
            PrefixBuffers.Return(buffer, clearArray: true);
        }
    }

    internal sealed record LiveAppendCapture(
        Capture Capture,
        byte[] PreReadTailWitness,
        TimeSpan? FullProofAt);

    internal static byte[] ComputeRangeWitness(SafeFileHandle handle, long start, int length)
    {
        if (length == 0)
        {
            return SHA256.HashData(ReadOnlySpan<byte>.Empty);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var span = buffer.AsSpan(0, length);
            var total = 0;
            while (total < length)
            {
                var read = RandomAccess.Read(handle, span[total..], start + total);
                if (read == 0)
                {
                    throw new EndOfStreamException(
                        "The source shrank while reading its continuity witness.");
                }

                total += read;
            }

            return SHA256.HashData(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static byte[] ComputeStreamRangeWitness(SafeFileHandle handle, long start, long length)
    {
        if (length == 0)
        {
            return SHA256.HashData(ReadOnlySpan<byte>.Empty);
        }

        if (length <= ReadBufferBytes)
        {
            return ComputeRangeWitness(handle, start, checked((int)length));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            var position = start;
            var remaining = length;
            while (remaining > 0)
            {
                var requested = checked((int)Math.Min(remaining, ReadBufferBytes));
                var read = RandomAccess.Read(handle, buffer.AsSpan(0, requested), position);
                if (read == 0)
                {
                    throw new EndOfStreamException(
                        "The source shrank while reading its continuity witness.");
                }

                hash.AppendData(buffer, 0, read);
                position += read;
                remaining -= read;
            }

            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static bool FirstBlockMatches(SafeFileHandle handle, long offset, string fingerprint) =>
        TryDecodeVersion2(fingerprint, out var state) && state.Offset == offset
        && FirstBlockMatches(handle, state);

    internal static bool TrailingBlockMatches(SafeFileHandle handle, long offset, string fingerprint) =>
        TryDecodeVersion2(fingerprint, out var state) && state.Offset == offset
        && TrailingBlockMatches(handle, state);

    private static bool FirstBlockMatches(SafeFileHandle handle, Version2State state) =>
        state.Offset > 0 && CryptographicOperations.FixedTimeEquals(
            ComputeStreamRangeWitness(handle, 0, Math.Min(state.Offset, Version2BlockBytes)),
            state.Hashes[0]);

    private static bool TrailingBlockMatches(SafeFileHandle handle, Version2State state)
    {
        if (state.Offset <= 0 || state.Hashes.Count == 0)
        {
            return false;
        }

        var lastStart = (long)(state.Hashes.Count - 1) * Version2BlockBytes;
        return CryptographicOperations.FixedTimeEquals(
            ComputeStreamRangeWitness(handle, lastStart, state.Offset - lastStart),
            state.Hashes[^1]);
    }

    internal static async Task RecordVerifiedPrefixAsync(
        string path,
        long offset,
        string fingerprint,
        VerifiedPrefixCache cache,
        string cacheKey,
        TimeSpan? fullProofAt,
        CancellationToken cancellationToken)
    {
        if (offset <= 0 || !IsVersion2(fingerprint))
        {
            return;
        }

        try
        {
            await using var stream = SharedJsonlReader.OpenShared(path);
            if (offset > stream.Length)
            {
                return;
            }

            var handle = stream.SafeFileHandle;
            var identity = ActivePrefixRead.ReadIdentity(handle);
            var gen = SourceGeneration.TryRead(handle);
            var tailStart = Math.Max(0, offset - TailWitnessBytes);
            var tailLength = checked((int)(offset - tailStart));
            var tailWitness = ComputeRangeWitness(handle, tailStart, tailLength);
            cache.Record(
                cacheKey,
                identity,
                offset,
                fingerprint,
                tailWitness,
                fullProofAt,
                stream.Length,
                File.GetLastWriteTimeUtc(handle).Ticks,
                gen?.ChangeTime);
        }
        catch (Exception ex) when (SourcePathStatusRegistry.IsRecoverableSourceException(ex))
        {
            // Caching is advisory; failure leaves verification conservative.
        }
    }

    /// <summary>
    /// Verifies a live v2 append boundary on an open stream and returns a pre-verified
    /// <see cref="Capture"/> ready for <see cref="SharedJsonlReader"/>, avoiding duplicate
    /// block-0 and trailing-partial-block reads across pre-read check and line capture.
    /// Returns null when the source continuity is broken.
    /// </summary>
    internal static async Task<LiveAppendCapture?> VerifyAndCreateCaptureAsync(
        FileStream stream,
        long offset,
        string previousFingerprint,
        bool verifyAllBlocks,
        VerifiedPrefixCache? cache,
        string? cacheKey,
        string identity,
        long currentLength,
        long lastWriteTicks,
        long? changeTimeTicks,
        CancellationToken cancellationToken)
    {
        if (!TryDecodeVersion2(previousFingerprint, out var state)
            || state.Offset != offset
            || offset < 0
            || offset > stream.Length)
        {
            return null;
        }

        VerifiedPrefix? cached = null;
        if (!verifyAllBlocks && cache is not null && cacheKey is not null
            && cache.TryGet(cacheKey, identity, currentLength, lastWriteTicks, changeTimeTicks, out var prior)
            && prior.Offset == offset
            && string.Equals(prior.Fingerprint, previousFingerprint, StringComparison.Ordinal)
            && prior.Witness is not null)
        {
            cached = prior;
        }

        // Both paths verify complete boundary blocks against the durable marker.
        // CreateCaptureAsync checks the partial block, including all of a short prefix.
        var completeCount = checked((int)(offset / Version2BlockBytes));
        var hasTrailingPartial = offset % Version2BlockBytes != 0;
        if (completeCount > 0)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
            try
            {
                int[] indices = verifyAllBlocks
                    ? Enumerable.Range(0, completeCount).ToArray()
                    : !hasTrailingPartial && completeCount > 1
                        ? [0, completeCount - 1]
                        : [0];
                foreach (var index in indices)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Position = (long)index * Version2BlockBytes;
                    var current = await HashBlockAsync(
                        stream,
                        Version2BlockBytes,
                        buffer,
                        cancellationToken);

                    if (!CryptographicOperations.FixedTimeEquals(current, state.Hashes[index]))
                    {
                        if (cacheKey is not null) cache?.Forget(cacheKey);
                        return null;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        Capture capture;
        try
        {
            capture = await CreateCaptureAsync(
                stream,
                offset,
                previousFingerprint,
                cancellationToken,
                trackTailWitness: true,
                trackAppendedFromOffset: offset);
        }
        catch (IOException)
        {
            if (cacheKey is not null) cache?.Forget(cacheKey);
            return null;
        }

        var tailWitness = capture.CreateTailWitness()!;
        if (cached is { } hit && !CryptographicOperations.FixedTimeEquals(tailWitness, hit.Witness!))
        {
            capture.Dispose();
            cache!.Forget(cacheKey!);
            return null;
        }

        return new LiveAppendCapture(capture, tailWitness, cached?.FullProofAt);
    }

    internal static async Task<SourceContinuityVerification> VerifyIncrementalAppendAsync(
        string path,
        long offset,
        string fingerprint,
        VerifiedPrefixCache cache,
        string cacheKey,
        VerifiedAppend append,
        CancellationToken cancellationToken)
    {
        if (!TryDecodeVersion2(fingerprint, out var state))
        {
            return new SourceContinuityVerification(SourceContinuityVerificationStatus.Invalid, 0, 0);
        }

        if (state.Offset != offset)
        {
            return new SourceContinuityVerification(SourceContinuityVerificationStatus.Invalid, 0, 0);
        }

        await using var stream = SharedJsonlReader.OpenShared(path);
        if (offset < 0 || offset > stream.Length)
        {
            cache.Forget(cacheKey);
            return new SourceContinuityVerification(SourceContinuityVerificationStatus.Mismatch, 0, 0);
        }

        var handle = stream.SafeFileHandle;
        var identity = ActivePrefixRead.ReadIdentity(handle);
        var generation = SourceGeneration.TryRead(handle);
        var fileLength = stream.Length;
        var lastWriteTicks = File.GetLastWriteTimeUtc(handle).Ticks;
        var trailingBytes = checked((int)(offset % Version2BlockBytes));

        var cacheHit = cache.TryGet(cacheKey, identity, fileLength, lastWriteTicks, generation?.ChangeTime, out var prior)
            && prior.Offset == offset
            && string.Equals(prior.Fingerprint, fingerprint, StringComparison.Ordinal)
            && prior.Witness is not null;

        long bytesRead = 0;
        var blocksVerified = 0;
        // A cached witness can save a tail read, never the first or last block check.
        var indices = SelectBlockIndices(state.Hashes.Count, verifyAllBlocks: false);
        var buf = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            foreach (var index in indices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var blockStart = (long)index * Version2BlockBytes;
                var blockLength = checked((int)Math.Min(Version2BlockBytes, offset - blockStart));
                var retain = trailingBytes > 0 && index == state.Hashes.Count - 1 ? append.Hash : null;
                stream.Position = blockStart;
                var current = await HashBlockAsync(
                    stream, blockLength, buf, cancellationToken, retain);

                bytesRead += blockLength;
                blocksVerified++;
                if (!CryptographicOperations.FixedTimeEquals(current, state.Hashes[index]))
                {
                    cache.Forget(cacheKey);
                    return new SourceContinuityVerification(SourceContinuityVerificationStatus.Mismatch, bytesRead, blocksVerified);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf, clearArray: true);
        }

        if (cacheHit)
        {
            var tailStart = Math.Max(0, offset - TailWitnessBytes);
            var tailLength = checked((int)(offset - tailStart));
            if (trailingBytes < tailLength)
            {
                var tailWitness = ComputeRangeWitness(handle, tailStart, tailLength);
                bytesRead += tailLength;
                if (!CryptographicOperations.FixedTimeEquals(tailWitness, prior.Witness!))
                {
                    cache.Forget(cacheKey);
                    return new SourceContinuityVerification(SourceContinuityVerificationStatus.Mismatch, bytesRead, blocksVerified);
                }
            }
        }

        if (generation is not null && generation == SourceGeneration.TryRead(handle))
        {
            append.Generation = generation;
        }

        append.Identity = identity;
        append.Fingerprint = fingerprint;
        append.FullProofAt = cacheHit ? prior.FullProofAt : null;
        return new SourceContinuityVerification(SourceContinuityVerificationStatus.Match, bytesRead, blocksVerified);
    }

    public static async Task<string> ComputeAsync(
        string path,
        long offset,
        CancellationToken cancellationToken = default)
    {
        return (await ComputeWithMetricsAsync(path, offset, cancellationToken))
            .Fingerprint;
    }

    public static async Task<SourceContinuityUpdate> ComputeWithMetricsAsync(
        string path,
        long offset,
        CancellationToken cancellationToken = default)
    {
        await using var stream = SharedJsonlReader.OpenShared(path);
        ValidateOffset(offset, stream.Length);
        var hashes = new List<byte[]>();
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        long bytesRead = 0;
        try
        {
            stream.Position = 0;
            var remaining = offset;
            while (remaining > 0)
            {
                var blockLength = checked(
                    (int)Math.Min(remaining, Version2BlockBytes));
                var hash = await HashBlockAsync(
                    stream,
                    blockLength,
                    buffer,
                    cancellationToken);
                hashes.Add(hash);
                bytesRead += blockLength;
                remaining -= blockLength;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new SourceContinuityUpdate(
            EncodeVersion2(offset, hashes),
            bytesRead,
            ReusedPrefix: false);
    }

    // Scoped to a single observation read. Keep only the incremental hash
    // of a verified partial block, never the file's bytes or a cross-pass cache.
    internal sealed class VerifiedAppend : IDisposable
    {
        internal IncrementalHash Hash { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal SourceGeneration? Generation { get; set; }
        internal string? Fingerprint { get; set; }
        internal string? Identity { get; set; }
        internal TimeSpan? FullProofAt { get; set; }
        public void Dispose() => Hash.Dispose();
    }

    /// <summary>
    /// Extends a v2 marker by re-reading at most its trailing partial block plus
    /// newly appended bytes. Invalid, legacy, regressing, or mismatched state is
    /// rebuilt from byte zero.
    /// </summary>
    public static Task<SourceContinuityUpdate> UpdateAsync(
        string path,
        long previousOffset,
        string? previousFingerprint,
        long newOffset,
        CancellationToken cancellationToken = default) =>
        UpdateAfterReadAsync(path, previousOffset, previousFingerprint, newOffset, null, null, cancellationToken);

    internal static async Task<SourceContinuityUpdate> UpdateAfterReadAsync(
        string path,
        long previousOffset,
        string? previousFingerprint,
        long newOffset,
        VerifiedAppend? verified,
        SourceGeneration? readerGeneration,
        CancellationToken cancellationToken)
    {
        if (!TryDecodeVersion2(previousFingerprint, out var state)
            || state.Offset != previousOffset
            || newOffset < previousOffset)
        {
            return await ComputeWithMetricsAsync(
                path,
                newOffset,
                cancellationToken);
        }

        if (newOffset == previousOffset)
        {
            return new SourceContinuityUpdate(
                previousFingerprint!,
                0,
                ReusedPrefix: true);
        }

        await using var stream = SharedJsonlReader.OpenShared(path);
        ValidateOffset(newOffset, stream.Length);
        var hashes = state.Hashes.Select(static hash => hash.ToArray()).ToList();
        var trailingBytes = checked((int)(previousOffset % Version2BlockBytes));
        var updateStart = previousOffset;
        if (trailingBytes > 0)
        {
            if (hashes.Count == 0)
            {
                return await ComputeWithMetricsAsync(
                    path,
                    newOffset,
                    cancellationToken);
            }

            hashes.RemoveAt(hashes.Count - 1);
            updateStart -= trailingBytes;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        long bytesRead = 0;
        try
        {
            // Only continue within the block verified before decoding. The
            // verifier, rollout reader and newly opened path must all agree.
            // A second commit, replacement or concurrent append takes the
            // original reread path, including its length and offset checks.
            var added = newOffset - previousOffset;
            var generationUnchanged = false;
            if (verified is not null
                && verified.Fingerprint == previousFingerprint
                && verified.Generation is { } generation
                && generation == readerGeneration
                && generation == SourceGeneration.TryRead(stream.SafeFileHandle))
            {
                if (trailingBytes > 0 && added <= Version2BlockBytes - trailingBytes)
                {
                    verified.Generation = null;
                    stream.Position = previousOffset;
                    var extended = await HashBlockAsync(
                        stream, (int)added, buffer, cancellationToken, verified.Hash);
                    if (generation == SourceGeneration.TryRead(stream.SafeFileHandle))
                    {
                        hashes.Add(extended);
                        return new SourceContinuityUpdate(EncodeVersion2(newOffset, hashes), added, ReusedPrefix: true);
                    }
                }
                else
                {
                    // A stable Windows generation keeps the pre-read proof of
                    // block 0 and the last block valid across an aligned or
                    // block-crossing append.
                    generationUnchanged = true;
                }
            }

            if (!generationUnchanged)
            {
                // An incremental observation read without a stable generation
                // cannot carry block 0 or its trailing block into the next
                // marker on the strength of a 64 KiB tail witness alone.
                if (verified?.Identity is not null && previousOffset > 0)
                {
                    if (!FirstBlockMatches(stream.SafeFileHandle, state))
                    {
                        throw new IOException("The first source block changed during the observation read.");
                    }

                    bytesRead += Math.Min(previousOffset, Version2BlockBytes);

                    if (trailingBytes == 0)
                    {
                        if (state.Hashes.Count > 1)
                        {
                            var currentLastBlock = ComputeStreamRangeWitness(
                                stream.SafeFileHandle,
                                previousOffset - Version2BlockBytes,
                                Version2BlockBytes);
                            bytesRead += Version2BlockBytes;
                            if (!CryptographicOperations.FixedTimeEquals(currentLastBlock, state.Hashes[^1]))
                            {
                                throw new IOException(
                                    "The trailing source block changed during the observation read.");
                            }
                        }
                    }
                    else
                    {
                        stream.Position = updateStart;
                        using var tailHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var remainingBlock = trailingBytes;
                        var remainingTail = trailingBytes;
                        while (remainingTail > 0)
                        {
                            var requested = Math.Min(remainingTail, buffer.Length);
                            var read = await stream.ReadAsync(
                                buffer.AsMemory(0, requested),
                                cancellationToken);
                            if (read == 0)
                            {
                                throw new EndOfStreamException(
                                    "The source shrank while its trailing block was verified.");
                            }

                            tailHash.AppendData(buffer, 0, read);
                            remainingTail -= read;
                            bytesRead += read;
                        }

                        if (!CryptographicOperations.FixedTimeEquals(
                                tailHash.GetCurrentHash(),
                                state.Hashes[^1]))
                        {
                            throw new IOException(
                                "The trailing source block changed during the observation read.");
                        }

                        var remainingAdded = added;
                        while (remainingAdded > 0)
                        {
                            var requested = (int)Math.Min(
                                remainingAdded,
                                Math.Min(Version2BlockBytes - remainingBlock, buffer.Length));
                            var read = await stream.ReadAsync(
                                buffer.AsMemory(0, requested),
                                cancellationToken);
                            if (read == 0)
                            {
                                throw new EndOfStreamException(
                                    "The source shrank while its appended bytes were hashed.");
                            }

                            tailHash.AppendData(buffer, 0, read);
                            remainingBlock += read;
                            remainingAdded -= read;
                            bytesRead += read;
                            if (remainingBlock == Version2BlockBytes)
                            {
                                hashes.Add(tailHash.GetHashAndReset());
                                remainingBlock = 0;
                            }
                        }

                        if (remainingBlock > 0)
                        {
                            hashes.Add(tailHash.GetCurrentHash());
                        }

                        return new SourceContinuityUpdate(
                            EncodeVersion2(newOffset, hashes),
                            bytesRead,
                            ReusedPrefix: true);
                    }
                }
            }

            stream.Position = updateStart;
            var remaining = newOffset - updateStart;
            while (remaining > 0)
            {
                var blockLength = checked(
                    (int)Math.Min(remaining, Version2BlockBytes));
                var hash = await HashBlockAsync(
                    stream,
                    blockLength,
                    buffer,
                    cancellationToken);
                hashes.Add(hash);
                bytesRead += blockLength;
                remaining -= blockLength;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new SourceContinuityUpdate(
            EncodeVersion2(newOffset, hashes),
            bytesRead,
            ReusedPrefix: true);
    }

    /// <summary>
    /// Full verification detects changes in every persisted block. Boundary
    /// verification is for the trusted append path and checks the first and
    /// trailing blocks without re-reading the full committed prefix.
    /// </summary>
    public static Task<SourceContinuityVerification> VerifyAsync(
        string path,
        long offset,
        string? fingerprint,
        bool verifyAllBlocks,
        CancellationToken cancellationToken = default) =>
        VerifyBeforeReadAsync(path, offset, fingerprint, verifyAllBlocks, null, cancellationToken);

    internal static async Task<SourceContinuityVerification> VerifyBeforeReadAsync(
        string path,
        long offset,
        string? fingerprint,
        bool verifyAllBlocks,
        VerifiedAppend? append,
        CancellationToken cancellationToken)
    {
        if (TryDecodeVersion2(fingerprint, out var state))
        {
            if (state.Offset != offset)
            {
                return new SourceContinuityVerification(
                    SourceContinuityVerificationStatus.Invalid,
                    0,
                    0);
            }

            await using var stream = SharedJsonlReader.OpenShared(path);
            if (offset < 0 || offset > stream.Length)
            {
                return new SourceContinuityVerification(
                    SourceContinuityVerificationStatus.Mismatch,
                    0,
                    0);
            }

            var generation = append is not null && !verifyAllBlocks && offset % Version2BlockBytes != 0
                ? SourceGeneration.TryRead(stream.SafeFileHandle) : null;
            var indices = SelectBlockIndices(state.Hashes.Count, verifyAllBlocks);
            var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
            long bytesRead = 0;
            var blocksVerified = 0;
            try
            {
                foreach (var index in indices)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var blockStart = (long)index * Version2BlockBytes;
                    var blockLength = checked(
                        (int)Math.Min(
                            Version2BlockBytes,
                            offset - blockStart));
                    stream.Position = blockStart;
                    var current = await HashBlockAsync(
                        stream,
                        blockLength,
                        buffer,
                        cancellationToken,
                        generation is not null && index == state.Hashes.Count - 1 ? append!.Hash : null);
                    bytesRead += blockLength;
                    blocksVerified++;
                    if (!CryptographicOperations.FixedTimeEquals(
                            current,
                            state.Hashes[index]))
                    {
                        return new SourceContinuityVerification(
                            SourceContinuityVerificationStatus.Mismatch,
                            bytesRead,
                            blocksVerified);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (generation is not null && generation == SourceGeneration.TryRead(stream.SafeFileHandle))
            {
                append!.Generation = generation;
                append.Fingerprint = fingerprint;
            }
            return new SourceContinuityVerification(
                SourceContinuityVerificationStatus.Match,
                bytesRead,
                blocksVerified);
        }

        if (!IsLegacyVersion1(fingerprint))
        {
            return new SourceContinuityVerification(
                SourceContinuityVerificationStatus.Invalid,
                0,
                0);
        }

        var legacy = await ComputeLegacyVersion1Async(
            path,
            offset,
            cancellationToken);
        return new SourceContinuityVerification(
            string.Equals(fingerprint, legacy.Fingerprint, StringComparison.OrdinalIgnoreCase)
                ? SourceContinuityVerificationStatus.LegacyMatch
                : SourceContinuityVerificationStatus.Mismatch,
            legacy.BytesRead,
            legacy.BlocksVerified);
    }

    public static async Task<string> ComputeLegacyVersion1ForCompatibilityAsync(
        string path,
        long offset,
        CancellationToken cancellationToken = default)
    {
        return (await ComputeLegacyVersion1Async(path, offset, cancellationToken))
            .Fingerprint;
    }

    private static async Task<LegacyFingerprint> ComputeLegacyVersion1Async(
        string path,
        long offset,
        CancellationToken cancellationToken)
    {
        await using var stream = SharedJsonlReader.OpenShared(path);
        ValidateOffset(offset, stream.Length);

        var headLength = checked((int)Math.Min(offset, LegacySentinelBytes));
        var tailStart = Math.Max(0, offset - LegacySentinelBytes);
        var tailLength = checked((int)(offset - tailStart));
        var payload = new byte[sizeof(long) + headLength + tailLength];
        BinaryPrimitives.WriteInt64LittleEndian(
            payload.AsSpan(0, sizeof(long)),
            offset);
        if (headLength > 0)
        {
            stream.Position = 0;
            await stream.ReadExactlyAsync(
                payload.AsMemory(sizeof(long), headLength),
                cancellationToken);
        }

        if (tailLength > 0)
        {
            stream.Position = tailStart;
            await stream.ReadExactlyAsync(
                payload.AsMemory(sizeof(long) + headLength, tailLength),
                cancellationToken);
        }

        return new LegacyFingerprint(
            Convert.ToHexString(SHA256.HashData(payload)),
            headLength + tailLength,
            (headLength > 0 ? 1 : 0) + (tailLength > 0 ? 1 : 0));
    }

    private static async Task<byte[]> HashBlockAsync(
        Stream stream,
        int length,
        byte[] buffer,
        CancellationToken cancellationToken,
        IncrementalHash? retained = null)
    {
        using var owned = retained is null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var hash = retained ?? owned!;
        var remaining = length;
        while (remaining > 0)
        {
            var requested = Math.Min(remaining, buffer.Length);
            var read = await stream.ReadAsync(
                buffer.AsMemory(0, requested),
                cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException(
                    "The continuity source changed while a block was being hashed.");
            }

            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return retained is null ? hash.GetHashAndReset() : hash.GetCurrentHash();
    }

    private static IReadOnlyList<int> SelectBlockIndices(
        int count,
        bool verifyAllBlocks)
    {
        if (count == 0)
        {
            return Array.Empty<int>();
        }

        if (verifyAllBlocks)
        {
            return Enumerable.Range(0, count).ToArray();
        }

        return count == 1 ? [0] : [0, count - 1];
    }

    private static string EncodeVersion2(long offset, IReadOnlyList<byte[]> hashes)
    {
        var raw = new byte[checked(hashes.Count * HashBytes)];
        for (var index = 0; index < hashes.Count; index++)
        {
            if (hashes[index].Length != HashBytes)
            {
                throw new InvalidDataException("A continuity block digest has invalid length.");
            }

            hashes[index].CopyTo(raw, index * HashBytes);
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"v2:{Version2BlockBytes}:{offset}:{Convert.ToBase64String(raw)}");
    }

    private static bool TryDecodeVersion2(
        string? fingerprint,
        out Version2State state)
    {
        state = default!;
        if (!IsVersion2(fingerprint))
        {
            return false;
        }

        var parts = fingerprint!.Split(
            ':',
            4,
            StringSplitOptions.None);
        if (parts.Length != 4
            || parts[0] != "v2"
            || !int.TryParse(
                parts[1],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var blockBytes)
            || blockBytes != Version2BlockBytes
            || !long.TryParse(
                parts[2],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var offset)
            || offset < 0)
        {
            return false;
        }

        long expectedCountLong;
        try
        {
            expectedCountLong = offset == 0
                ? 0
                : checked((offset + Version2BlockBytes - 1) / Version2BlockBytes);
        }
        catch (OverflowException)
        {
            return false;
        }

        if (expectedCountLong > int.MaxValue / HashBytes)
        {
            return false;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        var expectedCount = checked((int)expectedCountLong);
        if (raw.Length != expectedCount * HashBytes)
        {
            return false;
        }

        var hashes = new byte[expectedCount][];
        for (var index = 0; index < expectedCount; index++)
        {
            hashes[index] = raw.AsSpan(index * HashBytes, HashBytes).ToArray();
        }

        state = new Version2State(offset, hashes);
        return true;
    }

    private static void ValidateOffset(long offset, long length)
    {
        if (offset < 0 || offset > length)
        {
            throw new IOException("The continuity offset is outside the current source.");
        }
    }

    private sealed record Version2State(long Offset, IReadOnlyList<byte[]> Hashes);

    private sealed record LegacyFingerprint(
        string Fingerprint,
        long BytesRead,
        int BlocksVerified);

    internal sealed class Capture : IDisposable
    {
        private readonly List<byte[]> _completeHashes;
        private readonly IncrementalHash _partial = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[]? _legacyHead;
        private readonly byte[]? _legacyTail;
        private byte[]? _tailBuffer;
        private int _tailLength;
        private int _tailWriteIndex;
        private readonly long _appendedStart;
        private IncrementalHash? _appendedHash;
        private long _appendedBytes;
        private int _partialLength;
        private int _legacyHeadLength;
        private int _legacyTailLength;
        private int _legacyTailWriteIndex;

        internal Capture(
            long offset,
            List<byte[]> completeHashes,
            bool trackLegacy,
            long prefixBytesRead,
            bool trackTailWitness = false,
            long trackAppendedFromOffset = -1)
        {
            Offset = offset;
            _completeHashes = completeHashes;
            if (trackLegacy)
            {
                _legacyHead = new byte[LegacySentinelBytes];
                _legacyTail = new byte[LegacySentinelBytes];
            }

            if (trackTailWitness)
            {
                _tailBuffer = ArrayPool<byte>.Shared.Rent(TailWitnessBytes);
            }

            _appendedStart = trackAppendedFromOffset;
            if (trackAppendedFromOffset >= 0)
            {
                _appendedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }

            PrefixBytesRead = prefixBytesRead;
        }

        internal long Offset { get; private set; }

        internal long PrefixBytesRead { get; }

        public void Dispose()
        {
            _partial.Dispose();
            _appendedHash?.Dispose();
            _appendedHash = null;
            if (_tailBuffer is { } tail)
            {
                _tailBuffer = null;
                ArrayPool<byte>.Shared.Return(tail, clearArray: true);
            }
        }

        internal void SeedTailWitness(ReadOnlySpan<byte> data)
        {
            TrackTailWitness(data);
        }

        internal byte[]? CreateTailWitness()
        {
            if (_tailBuffer is null)
            {
                return null;
            }

            if (_tailLength == 0)
            {
                return SHA256.HashData(ReadOnlySpan<byte>.Empty);
            }

            if (_tailLength < TailWitnessBytes || _tailWriteIndex == 0)
            {
                return SHA256.HashData(_tailBuffer.AsSpan(0, _tailLength));
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(_tailBuffer.AsSpan(_tailWriteIndex, TailWitnessBytes - _tailWriteIndex));
            hash.AppendData(_tailBuffer.AsSpan(0, _tailWriteIndex));
            return hash.GetHashAndReset();
        }

        internal byte[]? CreateAppendedWitness()
        {
            return _appendedHash is not null && _appendedBytes > 0
                ? _appendedHash.GetCurrentHash()
                : null;
        }

        internal bool MatchesPartial(byte[] expected) =>
            CryptographicOperations.FixedTimeEquals(_partial.GetCurrentHash(), expected);

        internal void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            TrackLegacy(data);
            TrackTailWitness(data);
            if (_appendedHash is not null && _appendedStart >= 0)
            {
                var startOffset = Offset;
                var endOffset = startOffset + data.Length;
                if (endOffset > _appendedStart)
                {
                    var skip = startOffset < _appendedStart ? checked((int)(_appendedStart - startOffset)) : 0;
                    var appendedSlice = data[skip..];
                    _appendedHash.AppendData(appendedSlice);
                    _appendedBytes += appendedSlice.Length;
                }
            }

            while (!data.IsEmpty)
            {
                if (_partialLength == 0
                    && data.Length >= Version2BlockBytes)
                {
                    _completeHashes.Add(
                        SHA256.HashData(data[..Version2BlockBytes]));
                    data = data[Version2BlockBytes..];
                    Offset += Version2BlockBytes;
                    continue;
                }

                var copyLength = Math.Min(
                    Version2BlockBytes - _partialLength,
                    data.Length);
                _partial.AppendData(data[..copyLength]);
                _partialLength += copyLength;
                Offset += copyLength;
                data = data[copyLength..];
                if (_partialLength == Version2BlockBytes)
                {
                    _completeHashes.Add(_partial.GetHashAndReset());
                    _partialLength = 0;
                }
            }
        }

        private void TrackTailWitness(ReadOnlySpan<byte> data)
        {
            if (_tailBuffer is null || data.IsEmpty)
            {
                return;
            }

            if (data.Length >= TailWitnessBytes)
            {
                data[^TailWitnessBytes..].CopyTo(_tailBuffer);
                _tailLength = TailWitnessBytes;
                _tailWriteIndex = 0;
                return;
            }

            var firstLength = Math.Min(data.Length, TailWitnessBytes - _tailWriteIndex);
            data[..firstLength].CopyTo(_tailBuffer.AsSpan(_tailWriteIndex, firstLength));
            var remaining = data.Length - firstLength;
            if (remaining > 0)
            {
                data[firstLength..].CopyTo(_tailBuffer.AsSpan(0, remaining));
            }

            _tailWriteIndex = (_tailWriteIndex + data.Length) % TailWitnessBytes;
            _tailLength = Math.Min(TailWitnessBytes, _tailLength + data.Length);
        }

        internal string CreateFingerprint()
        {
            if (_partialLength == 0)
            {
                return EncodeVersion2(Offset, _completeHashes);
            }

            var hashes = new List<byte[]>(_completeHashes.Count + 1);
            hashes.AddRange(_completeHashes);
            hashes.Add(_partial.GetCurrentHash());
            return EncodeVersion2(Offset, hashes);
        }

        internal string CreateLegacyFingerprint()
        {
            if (_legacyHead is null || _legacyTail is null)
            {
                throw new InvalidOperationException(
                    "Legacy verification was not requested for this capture.");
            }

            var payload = new byte[
                sizeof(long) + _legacyHeadLength + _legacyTailLength];
            BinaryPrimitives.WriteInt64LittleEndian(
                payload.AsSpan(0, sizeof(long)),
                Offset);
            _legacyHead.AsSpan(0, _legacyHeadLength).CopyTo(
                payload.AsSpan(sizeof(long), _legacyHeadLength));
            var tailDestination = payload.AsSpan(
                sizeof(long) + _legacyHeadLength,
                _legacyTailLength);
            if (_legacyTailLength < LegacySentinelBytes)
            {
                _legacyTail.AsSpan(0, _legacyTailLength).CopyTo(
                    tailDestination);
            }
            else
            {
                var firstLength =
                    LegacySentinelBytes - _legacyTailWriteIndex;
                _legacyTail.AsSpan(
                    _legacyTailWriteIndex,
                    firstLength).CopyTo(tailDestination);
                _legacyTail.AsSpan(
                    0,
                    _legacyTailWriteIndex).CopyTo(
                    tailDestination[firstLength..]);
            }

            return Convert.ToHexString(SHA256.HashData(payload));
        }

        private void TrackLegacy(ReadOnlySpan<byte> data)
        {
            if (_legacyHead is null || _legacyTail is null)
            {
                return;
            }

            if (_legacyHeadLength < LegacySentinelBytes)
            {
                var headLength = Math.Min(
                    LegacySentinelBytes - _legacyHeadLength,
                    data.Length);
                data[..headLength].CopyTo(
                    _legacyHead.AsSpan(_legacyHeadLength, headLength));
                _legacyHeadLength += headLength;
            }

            if (data.Length >= LegacySentinelBytes)
            {
                data[^LegacySentinelBytes..].CopyTo(_legacyTail);
                _legacyTailLength = LegacySentinelBytes;
                _legacyTailWriteIndex = 0;
                return;
            }

            var firstLength = Math.Min(
                data.Length,
                LegacySentinelBytes - _legacyTailWriteIndex);
            data[..firstLength].CopyTo(
                _legacyTail.AsSpan(
                    _legacyTailWriteIndex,
                    firstLength));
            var remaining = data.Length - firstLength;
            if (remaining > 0)
            {
                data[firstLength..].CopyTo(
                    _legacyTail.AsSpan(0, remaining));
            }

            _legacyTailWriteIndex =
                (_legacyTailWriteIndex + data.Length)
                % LegacySentinelBytes;
            _legacyTailLength = Math.Min(
                LegacySentinelBytes,
                _legacyTailLength + data.Length);
        }
    }
}
