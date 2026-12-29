using System.Buffers;
using System.Text;
using System.Text.Json;

namespace TokenScope.Core.IO;

public sealed record JsonlNonTokenOversizedBoundary(int LineIndex, string? RecordType);

public sealed record JsonlReadResult(
    IReadOnlyList<string> Lines,
    IReadOnlyList<long> LineEndOffsets,
    long NextOffset,
    long FileLength,
    int SkippedOversizedLines,
    bool HasIncompleteTail,
    bool IsDiscardingOversizedLine,
    IReadOnlyList<int> OversizedLineBoundaries)
{
    internal int CompleteLines { get; init; }

    public string? ContinuityFingerprint { get; init; }

    public long ContinuityPrefixBytesRead { get; init; }

    internal byte[]? TailWitness { get; init; }

    internal byte[]? AppendedWitness { get; init; }

    /// <summary>
    /// Oversized records whose head proves a non-token record type (for
    /// example a Codex <c>compacted</c> history replacement). They are skipped
    /// like any oversized line but are not token-chain boundaries, so they are
    /// neither counted in <see cref="SkippedOversizedLines"/> nor listed in
    /// <see cref="OversizedLineBoundaries"/>.
    /// </summary>
    public int SkippedNonTokenOversizedLines { get; init; }

    /// <summary>
    /// True when <see cref="IsDiscardingOversizedLine"/> is set for a record
    /// already proven to be non-token; the next read continues discarding it
    /// without breaking the token chain.
    /// </summary>
    public bool IsDiscardingNonTokenOversizedLine { get; init; }

    /// <summary>
    /// Position and proven top-level type of skipped non-token records. This
    /// is additive: the existing token-chain boundary/count contract is unchanged.
    /// RecordType is null when a read resumes a discarded line without its head.
    /// </summary>
    public IReadOnlyList<JsonlNonTokenOversizedBoundary> NonTokenOversizedLineBoundaries { get; init; } = [];

    public string? DiscardingNonTokenRecordType { get; init; }
}

public static class SharedJsonlReader
{
    public const int DefaultChunkBytes = 256 * 1024;
    public const int DefaultMaxLineBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Checkpoint pending reason for a read that stopped inside an oversized
    /// record already proven to be non-token.
    /// </summary>
    public const string OversizedNonTokenLineReason = "oversized_non_token_line";
    private const int RecordHeadProbeBytes = 8 * 1024;
    private static readonly byte[] Newline = [(byte)'\n'];

    // Codex rollout records carry their kind in a top-level "type" written
    // before "payload". Token usage only ever arrives inside "event_msg".
    private static readonly HashSet<string> NonTokenRecordTypes =
        new(StringComparer.Ordinal)
        {
            "compacted",
            "response_item",
            "turn_context"
        };

    public static async Task<JsonlReadResult> ReadCompleteLinesAsync(
        string path,
        long offset,
        int maxBytesToRead = 16 * 1024 * 1024,
        int maxLineBytes = DefaultMaxLineBytes,
        bool discardLeadingOversizedLine = false,
        CancellationToken cancellationToken = default,
        bool captureContinuityProof = false,
        string? previousContinuityFingerprint = null,
        bool leadingOversizedLineIsNonToken = false)
    {
        await using var stream = OpenShared(path);
        return await ReadCompleteLinesAsync(stream, offset, maxBytesToRead, maxLineBytes,
            discardLeadingOversizedLine, cancellationToken, captureContinuityProof,
            previousContinuityFingerprint, leadingOversizedLineIsNonToken);
    }

    internal static async Task<JsonlReadResult> ReadCompleteLinesAsync(
        FileStream stream, long offset, int maxBytesToRead, int maxLineBytes,
        bool discardLeadingOversizedLine, CancellationToken cancellationToken,
        bool captureContinuityProof, string? previousContinuityFingerprint,
        bool leadingOversizedLineIsNonToken = false,
        SourceContinuityFingerprint.Capture? existingCapture = null,
        bool trackPostReadWitness = false)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (offset > stream.Length)
        {
            throw new IOException(
                $"JSONL offset {offset} is beyond the current source length {stream.Length}.");
        }

        var ownsCapture = existingCapture is null && captureContinuityProof;
        var continuityCapture = existingCapture ?? (captureContinuityProof
            ? await SourceContinuityFingerprint.CreateCaptureAsync(
                stream,
                offset,
                previousContinuityFingerprint,
                cancellationToken,
                trackTailWitness: trackPostReadWitness,
                trackAppendedFromOffset: trackPostReadWitness ? offset : -1)
            : null);
        stream.Position = offset;
        var lines = new List<string>();
        var lineEndOffsets = new List<long>();
        var chunk = ArrayPool<byte>.Shared.Rent(DefaultChunkBytes);
        var lineBuffer = ArrayPool<byte>.Shared.Rent(
            Math.Min(DefaultChunkBytes, Math.Max(1, maxLineBytes)));
        var lineLength = 0;
        var bytesReadTotal = 0;
        var skippedOversized = 0;
        var skippedNonTokenOversized = 0;
        var oversizedBoundaries = new List<int>();
        var nonTokenOversizedBoundaries = new List<JsonlNonTokenOversizedBoundary>();
        var discardingOversized = discardLeadingOversizedLine;
        var discardingNonToken =
            discardLeadingOversizedLine && leadingOversizedLineIsNonToken;
        string? discardingNonTokenRecordType = null;
        var completeLines = 0;
        var lastCompletedOffset = offset;

        try
        {
            while (bytesReadTotal < maxBytesToRead)
            {
                var remaining = Math.Min(DefaultChunkBytes, maxBytesToRead - bytesReadTotal);
                var read = await stream.ReadAsync(
                    chunk.AsMemory(0, remaining),
                    cancellationToken);
                if (read == 0)
                {
                    break;
                }

                bytesReadTotal += read;
                for (var index = 0; index < read; index++)
                {
                    var value = chunk[index];
                    if (value == (byte)'\n')
                    {
                        if (!discardingOversized)
                        {
                            continuityCapture?.Append(
                                lineBuffer.AsSpan(0, lineLength));
                        }
                        continuityCapture?.Append(Newline);
                        var completedOffset =
                            offset + bytesReadTotal - read + index + 1;
                        if (discardingOversized)
                        {
                            if (discardingNonToken)
                            {
                                skippedNonTokenOversized++;
                                nonTokenOversizedBoundaries.Add(new(lines.Count, discardingNonTokenRecordType));
                            }
                            else
                            {
                                skippedOversized++;
                                oversizedBoundaries.Add(lines.Count);
                            }

                            discardingOversized = false;
                            discardingNonToken = false;
                            discardingNonTokenRecordType = null;
                        }
                        else
                        {
                            var length = lineLength > 0
                                         && lineBuffer[lineLength - 1] == (byte)'\r'
                                ? lineLength - 1
                                : lineLength;
                            if (length > 0)
                            {
                                lines.Add(Encoding.UTF8.GetString(lineBuffer, 0, length));
                                lineEndOffsets.Add(completedOffset);
                            }
                        }

                        lineLength = 0;
                        completeLines++;
                        lastCompletedOffset = completedOffset;
                        continue;
                    }

                    if (discardingOversized)
                    {
                        // Feed an oversized span in one call. The newline still
                        // goes through the normal boundary and accounting path.
                        var newline = Array.IndexOf(chunk, (byte)'\n', index, read - index);
                        var end = newline < 0 ? read : newline;
                        continuityCapture?.Append(chunk.AsSpan(index, end - index));
                        index = end - 1;
                        continue;
                    }

                    if (lineLength >= maxLineBytes)
                    {
                        continuityCapture?.Append(
                            lineBuffer.AsSpan(0, lineLength));
                        continuityCapture?.Append(
                            chunk.AsSpan(index, 1));
                        discardingNonTokenRecordType = NonTokenRecordTypeFromHead(
                            lineBuffer.AsSpan(
                                0,
                                Math.Min(lineLength, RecordHeadProbeBytes)));
                        discardingNonToken = discardingNonTokenRecordType is not null;
                        lineLength = 0;
                        discardingOversized = true;
                        continue;
                    }

                    if (lineLength == lineBuffer.Length)
                    {
                        var expanded = ArrayPool<byte>.Shared.Rent(
                            Math.Min(maxLineBytes, checked(lineBuffer.Length * 2)));
                        lineBuffer.AsSpan(0, lineLength).CopyTo(expanded);
                        ArrayPool<byte>.Shared.Return(lineBuffer);
                        lineBuffer = expanded;
                    }

                    lineBuffer[lineLength++] = value;
                }
            }

            var incompleteTail = lineLength > 0 || discardingOversized;
            var nextOffset = discardingOversized ? stream.Position : lastCompletedOffset;
            if (continuityCapture is not null
                && continuityCapture.Offset != nextOffset)
            {
                throw new IOException(
                    "The JSONL reader continuity proof did not end at its publish boundary.");
            }
            return new JsonlReadResult(
                lines,
                lineEndOffsets,
                nextOffset,
                stream.Length,
                skippedOversized,
                incompleteTail,
                discardingOversized,
                oversizedBoundaries)
            {
                CompleteLines = completeLines,
                ContinuityFingerprint =
                    continuityCapture?.CreateFingerprint(),
                ContinuityPrefixBytesRead =
                    continuityCapture?.PrefixBytesRead ?? 0,
                TailWitness = continuityCapture?.CreateTailWitness(),
                AppendedWitness = continuityCapture?.CreateAppendedWitness(),
                SkippedNonTokenOversizedLines = skippedNonTokenOversized,
                IsDiscardingNonTokenOversizedLine =
                    discardingOversized && discardingNonToken,
                NonTokenOversizedLineBoundaries = nonTokenOversizedBoundaries,
                DiscardingNonTokenRecordType = discardingOversized && discardingNonToken
                    ? discardingNonTokenRecordType : null
            };
        }
        finally
        {
            if (ownsCapture)
            {
                continuityCapture?.Dispose();
            }

            ArrayPool<byte>.Shared.Return(chunk);
            ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    /// <summary>
    /// Reads only the head of a record that is too large to buffer and proves
    /// whether its top-level <c>type</c> is a known non-token kind. Anything
    /// that cannot be proven (no type before the payload, unknown type,
    /// <c>event_msg</c>, malformed head) is treated as possibly token-bearing.
    /// </summary>
    internal static bool IsNonTokenRecordHead(ReadOnlySpan<byte> head)
        => NonTokenRecordTypeFromHead(head) is not null;

    private static string? NonTokenRecordTypeFromHead(ReadOnlySpan<byte> head)
    {
        try
        {
            var reader = new Utf8JsonReader(
                head,
                isFinalBlock: false,
                state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject
                    || reader.TokenType != JsonTokenType.PropertyName)
                {
                    return null;
                }

                var isType = reader.ValueTextEquals("type"u8);
                if (reader.ValueTextEquals("payload"u8) || !reader.Read())
                {
                    return null;
                }

                if (isType)
                {
                    var type = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    if (type is not null && NonTokenRecordTypes.Contains(type))
                    {
                        return type;
                    }

                    // A token observation is only ever an event_msg whose
                    // payload type is token_count. An oversized event_msg whose
                    // head proves another payload type (for example a huge
                    // user_message) cannot carry token totals, so skipping it
                    // must not break the exact-delta chain either.
                    return string.Equals(type, "event_msg", StringComparison.Ordinal)
                           && EventPayloadTypeFromHead(ref reader) is { } payloadType
                           && !string.Equals(payloadType, "token_count", StringComparison.Ordinal)
                        ? "event_msg:" + payloadType
                        : null;
                }

                if (reader.TokenType is JsonTokenType.StartObject
                    or JsonTokenType.StartArray)
                {
                    // Only scalar envelope fields precede the record kind.
                    return null;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// After the top-level type, scans the remaining scalar envelope fields to
    /// the payload object and returns its first property when that property is
    /// a string "type". Anything else (no payload in the head, payload type not
    /// first, malformed head) returns null and the line stays token-capable.
    /// </summary>
    private static string? EventPayloadTypeFromHead(ref Utf8JsonReader reader)
    {
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return null;
            }

            var isPayload = reader.ValueTextEquals("payload"u8);
            if (!reader.Read())
            {
                return null;
            }

            if (!isPayload)
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    return null;
                }

                continue;
            }

            if (reader.TokenType != JsonTokenType.StartObject
                || !reader.Read()
                || reader.TokenType != JsonTokenType.PropertyName
                || !reader.ValueTextEquals("type"u8)
                || !reader.Read()
                || reader.TokenType != JsonTokenType.String)
            {
                return null;
            }

            return reader.GetString();
        }

        return null;
    }

    public static async Task<IReadOnlyList<string>> ReadHeadLinesAsync(
        string path,
        int maxBytes = 256 * 1024,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadCompleteLinesAsync(path, 0, maxBytes, cancellationToken: cancellationToken);
        return result.Lines;
    }

    public static async Task<IReadOnlyList<string>> ReadTailLinesAsync(
        string path,
        int tailBytes,
        CancellationToken cancellationToken = default)
    {
        await using var stream = OpenShared(path);
        var start = Math.Max(0, stream.Length - tailBytes);
        stream.Position = start;
        var bytes = new byte[checked((int)(stream.Length - start))];
        var readTotal = 0;
        while (readTotal < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(readTotal), cancellationToken);
            if (read == 0)
            {
                break;
            }

            readTotal += read;
        }

        var text = Encoding.UTF8.GetString(bytes, 0, readTotal);
        var lines = text.Split('\n');
        var firstIndex = start == 0 ? 0 : 1;
        var lastExclusive = text.EndsWith('\n') ? lines.Length - 1 : lines.Length - 1;
        var result = new List<string>(Math.Max(0, lastExclusive - firstIndex));
        for (var index = firstIndex; index < lastExclusive; index++)
        {
            var line = lines[index].TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(line))
            {
                result.Add(line);
            }
        }

        return result;
    }

    public static FileStream OpenShared(string path)
    {
        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            DefaultChunkBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }
}
