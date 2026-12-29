using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ZstdSharp;

namespace TokenScope.Core.IO;

/// <summary>One complete physical line of a Codex rollout (<c>.jsonl</c> or decoded <c>.jsonl.zst</c>).</summary>
/// <param name="LineNumber">1-based physical line number in the decoded stream (empty lines count).</param>
/// <param name="ByteOffset">Offset of the first byte of the line in the decoded stream.</param>
/// <param name="ByteLength">UTF-8 length of <paramref name="Text"/> (excludes the newline and a trailing CR).</param>
public sealed record RolloutLine(long LineNumber, long ByteOffset, int ByteLength, string Text);

/// <summary>
/// A line longer than <see cref="RolloutReadOptions.MaxLineBytes"/>. It is never
/// buffered whole; it is skipped and reading continues with the next line.
/// </summary>
/// <param name="RecordType">Top-level <c>"type"</c> read from the line head when it precedes the payload (e.g. "compacted"); null when unknown.</param>
public sealed record RolloutOversizedLine(long LineNumber, long ByteOffset, long ByteLength, string? RecordType);

/// <summary>Fast byte-level line filter; lines it rejects are counted but never decoded or returned.</summary>
public delegate bool RolloutLinePrefilter(ReadOnlySpan<byte> utf8Line);

public sealed record RolloutReadOptions
{
    public const int DefaultMaxLineBytes = 16 * 1024 * 1024;

    /// <summary>Longer lines are reported through <see cref="OnOversizedLine"/> and skipped.</summary>
    public int MaxLineBytes { get; init; } = DefaultMaxLineBytes;

    /// <summary>
    /// Decoded-stream offset to start at; must be a line start (a previous
    /// <see cref="RolloutLineReader.Offset"/>). Plain files seek; compressed files
    /// decode and discard up to it.
    /// </summary>
    public long StartOffset { get; init; }

    // The priority reader snapshots the length before opening an actively
    // appended plain file. A later append belongs to the next pass.
    internal long EndOffset { get; init; } = long.MaxValue;

    /// <summary>Physical line count before <see cref="StartOffset"/>, so line numbers continue.</summary>
    public long StartLineNumber { get; init; }

    public RolloutLinePrefilter? Prefilter { get; init; }

    public Action<RolloutOversizedLine>? OnOversizedLine { get; init; }

    /// <summary>
    /// A <c>.jsonl.zst</c> is a finished archive, so a final line without a newline
    /// is still returned. A plain <c>.jsonl</c> may still be written: its
    /// unterminated tail is never returned (see <see cref="RolloutLineReader.IncompleteTailBytes"/>).
    /// </summary>
    public bool CompressedFinalLineIsComplete { get; init; } = true;

    public int BufferBytes { get; init; } = 256 * 1024;
}

/// <summary>
/// Streaming, line-by-line reader for Codex rollouts. <c>.jsonl.zst</c> files are
/// decompressed incrementally (ZstdSharp), so memory is bounded by the buffer and
/// <see cref="RolloutReadOptions.MaxLineBytes"/> regardless of the decoded size.
/// Line semantics match <see cref="SharedJsonlReader"/>: split on LF, strip one
/// trailing CR, skip empty lines, decode UTF-8. Not thread-safe.
/// </summary>
public sealed class RolloutLineReader : IAsyncDisposable, IDisposable
{
    private const int RecordHeadProbeBytes = 8 * 1024;
    private readonly Stream _stream;
    private readonly RolloutReadOptions _options;
    private readonly byte[] _chunk;
    private int _chunkStart;
    private int _chunkEnd;
    private byte[] _line;
    private int _lineLength;
    private bool _discarding;
    private string? _discardRecordType;
    private long _position;
    private long _lineStart;
    private bool _eof;
    private bool _reachedStreamEof;
    private bool _disposed;
    private bool _skipCompressedPrefix;

    private RolloutLineReader(string path, Stream stream, bool compressed, RolloutReadOptions options)
    {
        if (options.MaxLineBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxLineBytes must be positive.");
        }

        if (options.StartOffset < 0 || options.StartLineNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartOffset and StartLineNumber cannot be negative.");
        }

        Path = path;
        IsCompressed = compressed;
        _stream = stream;
        _options = options;
        _chunk = new byte[Math.Max(4096, options.BufferBytes)];
        _line = new byte[Math.Min(64 * 1024, options.MaxLineBytes)];
        _position = options.StartOffset;
        _lineStart = options.StartOffset;
        LinesRead = options.StartLineNumber;
        _skipCompressedPrefix = compressed && options.StartOffset > 0;
    }

    public string Path { get; }

    public bool IsCompressed { get; }

    /// <summary>Physical lines consumed so far, including empty, filtered and oversized ones.</summary>
    public long LinesRead { get; private set; }

    /// <summary>Decoded offset just after the last consumed complete line: the resume point.</summary>
    public long Offset => _lineStart;

    public int OversizedLines { get; private set; }

    public long FilteredLines { get; private set; }

    public bool EndOfStream => _eof && _chunkStart >= _chunkEnd;

    /// <summary>Plain .jsonl only: decoded bytes after <see cref="Offset"/> that have no newline yet.</summary>
    public long IncompleteTailBytes { get; private set; }

    /// <summary>
    /// The unterminated tail holds only zero bytes: a write the PC lost power in. Windows had given the file its length,
    /// but its text never reached the disk, so there is nothing to read.
    /// </summary>
    internal bool IncompleteTailIsBlank =>
        IncompleteTailBytes > 0 && !_discarding && _line.AsSpan(0, _lineLength).IndexOfAnyExcept((byte)0) < 0;

    internal bool HasIncompleteOversizedTail => _discarding;

    internal string? IncompleteOversizedRecordType => _discardRecordType;

    /// <summary>
    /// Plain .jsonl only: the on-disk generation of the file, taken from the handle this reader
    /// reads its bytes through. Null for a compressed rollout or when there is no reliable answer.
    /// Lines, offsets and the resume point are unaffected.
    /// </summary>
    internal SourceGeneration? TryReadGeneration()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return !IsCompressed && _stream is FileStream file ? SourceGeneration.TryRead(file.SafeFileHandle) : null;
    }

    public static bool IsCompressedRollout(string path) =>
        path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);

    /// <summary>The rollout path without a trailing <c>.zst</c> (the path the file had as plain JSONL).</summary>
    public static string GetLogicalJsonlPath(string path) =>
        path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;

    public static RolloutLineReader Open(string path, RolloutReadOptions? options = null)
    {
        options ??= new RolloutReadOptions();
        var compressed = IsCompressedRollout(path);
        var file = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            Stream stream = compressed ? new DecompressionStream(file, 0, true, false) : file;
            if (!compressed && options.StartOffset > 0)
            {
                if (options.StartOffset > file.Length)
                {
                    throw new IOException(
                        $"Rollout offset {options.StartOffset} is beyond the current length {file.Length}.");
                }

                file.Position = options.StartOffset;
            }

            return new RolloutLineReader(path, stream, compressed, options);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static async IAsyncEnumerable<RolloutLine> ReadLinesAsync(
        string path,
        RolloutReadOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var reader = Open(path, options);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            yield return line;
        }
    }

    /// <summary>The next accepted line, or null at the end of the available data.</summary>
    public async ValueTask<RolloutLine?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_skipCompressedPrefix)
        {
            _skipCompressedPrefix = false;
            await SkipCompressedPrefixAsync(cancellationToken);
        }

        while (true)
        {
            if (TryTakeLine(out var line))
            {
                if (line is not null)
                {
                    return line;
                }

                continue;
            }

            if (_eof)
            {
                return FinishAtEnd();
            }

            _chunkStart = 0;
            var available = _options.EndOffset - _position;
            if (available <= 0)
            {
                _chunkEnd = 0;
                _eof = true;
                if (IsCompressed
                    && _options.CompressedFinalLineIsComplete
                    && (_lineLength > 0 || _discarding))
                {
                    _reachedStreamEof = await _stream.ReadAsync(
                        _chunk.AsMemory(0, 1),
                        cancellationToken) == 0;
                }
            }
            else
            {
                _chunkEnd = await _stream.ReadAsync(
                    _chunk.AsMemory(0, (int)Math.Min(_chunk.Length, available)),
                    cancellationToken);
                if (_chunkEnd == 0)
                {
                    _eof = true;
                    _reachedStreamEof = true;
                }
            }
        }
    }

    private async Task SkipCompressedPrefixAsync(CancellationToken cancellationToken)
    {
        var remaining = _options.StartOffset;
        var discard = new byte[Math.Min(_chunk.Length, 1024 * 1024)];
        while (remaining > 0)
        {
            var read = await _stream.ReadAsync(
                discard.AsMemory(0, (int)Math.Min(discard.Length, remaining)),
                cancellationToken);
            if (read == 0)
            {
                throw new IOException(
                    $"Compressed rollout ended before the resume offset {_options.StartOffset}.");
            }

            remaining -= read;
        }
    }

    /// <summary>
    /// Consumes buffered bytes. Returns true when a physical line ended (with the
    /// accepted line, or null when it was empty/filtered/oversized); false when
    /// the buffer is exhausted.
    /// </summary>
    private bool TryTakeLine(out RolloutLine? line)
    {
        line = null;
        if (_chunkStart >= _chunkEnd)
        {
            return false;
        }

        var span = _chunk.AsSpan(_chunkStart, _chunkEnd - _chunkStart);
        var newline = span.IndexOf((byte)'\n');
        if (newline < 0)
        {
            Append(span);
            _position += span.Length;
            _chunkStart = _chunkEnd;
            return false;
        }

        Append(span[..newline]);
        _position += newline + 1;
        _chunkStart += newline + 1;
        line = CompleteLine(_position, terminated: true);
        return true;
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || _discarding)
        {
            return;
        }

        if ((long)_lineLength + bytes.Length > _options.MaxLineBytes)
        {
            var headLength = Math.Min(_lineLength, RecordHeadProbeBytes);
            if (headLength < RecordHeadProbeBytes)
            {
                // Include the start of this chunk so a short head is still probed.
                var probe = new byte[Math.Min(RecordHeadProbeBytes, _lineLength + bytes.Length)];
                _line.AsSpan(0, _lineLength).CopyTo(probe);
                bytes[..(probe.Length - _lineLength)].CopyTo(probe.AsSpan(_lineLength));
                _discardRecordType = ReadRecordType(probe);
            }
            else
            {
                _discardRecordType = ReadRecordType(_line.AsSpan(0, headLength));
            }

            _discarding = true;
            _lineLength = 0;
            if (_line.Length > 64 * 1024)
            {
                _line = new byte[64 * 1024];
            }

            return;
        }

        if (_lineLength + bytes.Length > _line.Length)
        {
            var size = _line.Length;
            while (size < _lineLength + bytes.Length)
            {
                size = (int)Math.Min(_options.MaxLineBytes, (long)size * 2);
            }

            Array.Resize(ref _line, size);
        }

        bytes.CopyTo(_line.AsSpan(_lineLength));
        _lineLength += bytes.Length;
    }

    /// <summary>Ends the physical line that finished at decoded offset <paramref name="end"/> (just after its LF, or at EOF).</summary>
    private RolloutLine? CompleteLine(long end, bool terminated)
    {
        var start = _lineStart;
        LinesRead++;
        _lineStart = end;
        if (_discarding)
        {
            var length = end - start - (terminated ? 1 : 0);
            _discarding = false;
            OversizedLines++;
            _options.OnOversizedLine?.Invoke(new RolloutOversizedLine(LinesRead, start, length, _discardRecordType));
            _discardRecordType = null;
            return null;
        }

        var lengthWithoutCr = _lineLength > 0 && _line[_lineLength - 1] == (byte)'\r'
            ? _lineLength - 1
            : _lineLength;
        _lineLength = 0;
        if (lengthWithoutCr == 0)
        {
            return null;
        }

        if (_options.Prefilter is { } prefilter && !prefilter(_line.AsSpan(0, lengthWithoutCr)))
        {
            FilteredLines++;
            return null;
        }

        return new RolloutLine(
            LinesRead,
            start,
            lengthWithoutCr,
            Encoding.UTF8.GetString(_line, 0, lengthWithoutCr));
    }

    private RolloutLine? FinishAtEnd()
    {
        if (_lineLength == 0 && !_discarding)
        {
            IncompleteTailBytes = 0;
            return null;
        }

        if (IsCompressed && _options.CompressedFinalLineIsComplete && _reachedStreamEof)
        {
            var line = CompleteLine(_position, terminated: false);
            if (line is not null)
            {
                return line;
            }

            IncompleteTailBytes = 0;
            return null;
        }

        // A plain rollout or a mid-line EndOffset slice may end without LF:
        // keep the resume point at the line start.
        IncompleteTailBytes = _position - _lineStart;
        return null;
    }

    private static string? ReadRecordType(ReadOnlySpan<byte> head)
    {
        try
        {
            var reader = new Utf8JsonReader(head, isFinalBlock: false, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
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
                    return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _stream.DisposeAsync();
    }
}
