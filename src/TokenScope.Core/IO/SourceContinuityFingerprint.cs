using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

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
        CancellationToken cancellationToken = default)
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
        var capture = new Capture(first, complete, legacy, remaining);
        var buffer = PrefixBuffers.Rent(resumed ? (int)remaining : ReadBufferBytes);
        try
        {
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
            if (trailingBytes > 0 && added <= Version2BlockBytes - trailingBytes &&
                verified?.Generation is { } generation && generation == readerGeneration &&
                verified.Fingerprint == previousFingerprint &&
                generation == SourceGeneration.TryRead(stream.SafeFileHandle))
            {
                verified.Generation = null;
                stream.Position = previousOffset;
                var extended = await HashBlockAsync(stream, (int)added, buffer, cancellationToken, verified.Hash);
                if (generation == SourceGeneration.TryRead(stream.SafeFileHandle))
                {
                    hashes.Add(extended);
                    return new SourceContinuityUpdate(EncodeVersion2(newOffset, hashes), added, ReusedPrefix: true);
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
        private int _partialLength;
        private int _legacyHeadLength;
        private int _legacyTailLength;
        private int _legacyTailWriteIndex;

        internal Capture(
            long offset,
            List<byte[]> completeHashes,
            bool trackLegacy,
            long prefixBytesRead)
        {
            Offset = offset;
            _completeHashes = completeHashes;
            if (trackLegacy)
            {
                _legacyHead = new byte[LegacySentinelBytes];
                _legacyTail = new byte[LegacySentinelBytes];
            }

            PrefixBytesRead = prefixBytesRead;
        }

        internal long Offset { get; private set; }

        internal long PrefixBytesRead { get; }

        public void Dispose() => _partial.Dispose();

        internal bool MatchesPartial(byte[] expected) =>
            CryptographicOperations.FixedTimeEquals(_partial.GetCurrentHash(), expected);

        internal void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            TrackLegacy(data);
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
