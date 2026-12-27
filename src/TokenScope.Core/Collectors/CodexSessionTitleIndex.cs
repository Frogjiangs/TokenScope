using System.Globalization;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Collectors;

public sealed class CodexSessionTitleIndex
{
    public const string OfficialSource = "codex_session_index";
    private const int MaximumReadBytesPerRefresh = 4 * 1024 * 1024;
    private const int FingerprintSampleBytes = 256;
    private const ulong FingerprintOffsetBasis = 14_695_981_039_346_656_037;
    private const ulong FingerprintPrime = 1_099_511_628_211;
    private readonly TelemetryRepository _repository;
    private readonly string _indexPath;
    private readonly Func<string, Stream> _openRead;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, SessionTitleMetadata> _rebuildCandidates =
        new(StringComparer.OrdinalIgnoreCase);
    private long _byteOffset;
    private long _nextLineOrdinal;
    private int _retainedParseErrors;
    private bool _initialized;
    private bool _needsSnapshotReplace = true;
    private SourceObservation? _lastSourceObservation;

    public CodexSessionTitleIndex(
        TelemetryRepository repository,
        string indexPath,
        Func<string, Stream>? openRead = null)
    {
        _repository = repository;
        _indexPath = Path.GetFullPath(indexPath);
        _openRead = openRead ?? OpenSharedRead;
    }

    public static string GetDefaultIndexPath()
    {
        return CodexPathResolver.GetSessionIndexPath();
    }

    public async Task<SessionTitleIndexRefreshResult> RefreshAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await RefreshCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SessionTitleIndexRefreshResult> RefreshCoreAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = _openRead(_indexPath);
            if (!stream.CanRead || !stream.CanSeek)
            {
                return Result("unreadable", 0, 0, false, false);
            }

            var length = stream.Length;
            if (!_initialized || length < _byteOffset)
            {
                BeginFullRebuild();
            }
            else if (CommittedPrefixChanged(stream))
            {
                // session_index.jsonl is normally append-only, but Codex can
                // replace or rewrite it atomically. Validate the already
                // committed prefix before treating any longer file as an
                // append; length alone cannot distinguish the two cases.
                BeginFullRebuild();
            }

            _initialized = true;
            if (length == _byteOffset)
            {
                var snapshotChanged = false;
                if (_needsSnapshotReplace && length == 0)
                {
                    await _repository.UpsertOfficialSessionTitlesAsync(
                        Array.Empty<SessionTitleMetadata>(),
                        OfficialSource,
                        replaceSourceSnapshot: true,
                        cancellationToken);
                    _needsSnapshotReplace = false;
                    snapshotChanged = true;
                }

                RememberSourceObservation(stream, _byteOffset);

                return Result(
                    _retainedParseErrors == 0 ? "healthy" : "degraded",
                    0,
                    _retainedParseErrors,
                    false,
                    true,
                    snapshotChanged);
            }

            stream.Position = _byteOffset;
            var requested = checked(
                (int)Math.Min(
                    length - _byteOffset,
                    MaximumReadBytesPerRefresh));
            var bytes = new byte[requested];
            var bytesRead = 0;
            while (bytesRead < requested)
            {
                var read = await stream.ReadAsync(
                    bytes.AsMemory(bytesRead, requested - bytesRead),
                    cancellationToken);
                if (read == 0)
                {
                    break;
                }

                bytesRead += read;
            }

            var lastNewline = LastIndexOfNewline(bytes.AsSpan(0, bytesRead));
            if (lastNewline < 0)
            {
                return Result(
                    "healthy",
                    0,
                    0,
                    pendingPartialLine: bytesRead > 0,
                    reachedCurrentEnd: false);
            }

            var checkpointOffset = _byteOffset;
            var checkpointOrdinal = _nextLineOrdinal;
            var checkpointParseErrors = _retainedParseErrors;
            var rebuildingAtStart = _needsSnapshotReplace;
            try
            {
                var completedLength = lastNewline + 1;
                var parsed = ParseCompletedLines(
                    bytes.AsSpan(0, completedLength),
                    out var parseErrors);
                _byteOffset += completedLength;
                _retainedParseErrors += parseErrors;
                var pendingPartial = completedLength < bytesRead;
                var reachedCurrentEof =
                    _byteOffset == length
                    && completedLength == bytesRead;

                if (_needsSnapshotReplace)
                {
                    foreach (var title in parsed)
                    {
                        KeepLatest(_rebuildCandidates, title);
                    }

                    if (reachedCurrentEof)
                    {
                        await _repository.UpsertOfficialSessionTitlesAsync(
                            _rebuildCandidates.Values.ToArray(),
                            OfficialSource,
                            replaceSourceSnapshot: true,
                            cancellationToken);
                        _rebuildCandidates.Clear();
                        _needsSnapshotReplace = false;
                    }
                }
                else if (parsed.Count > 0)
                {
                    await _repository.UpsertOfficialSessionTitlesAsync(
                        parsed,
                        OfficialSource,
                        replaceSourceSnapshot: false,
                        cancellationToken);
                }

                RememberSourceObservation(stream, _byteOffset);

                return new SessionTitleIndexRefreshResult(
                    _retainedParseErrors == 0 ? "healthy" : "degraded",
                    _byteOffset,
                    parsed.Count,
                    _retainedParseErrors,
                    pendingPartial,
                    reachedCurrentEof,
                    (rebuildingAtStart && reachedCurrentEof)
                    || (!rebuildingAtStart && parsed.Count > 0));
            }
            catch
            {
                // The source checkpoint is in-memory. Never commit it ahead of
                // the database write, otherwise a transient database failure
                // would make the next refresh silently skip title records.
                if (rebuildingAtStart)
                {
                    BeginFullRebuild();
                }
                else
                {
                    _byteOffset = checkpointOffset;
                    _nextLineOrdinal = checkpointOrdinal;
                    _retainedParseErrors = checkpointParseErrors;
                }

                throw;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return Result("missing", 0, 0, false, false);
        }
        catch (DirectoryNotFoundException)
        {
            return Result("missing", 0, 0, false, false);
        }
        catch (UnauthorizedAccessException)
        {
            return Result("access_denied", 0, 0, false, false);
        }
        catch (IOException)
        {
            return Result("locked", 0, 0, false, false);
        }
    }

    private List<SessionTitleMetadata> ParseCompletedLines(
        ReadOnlySpan<byte> bytes,
        out int parseErrors)
    {
        var result = new List<SessionTitleMetadata>();
        parseErrors = 0;
        var lineStart = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n')
            {
                continue;
            }

            var line = bytes[lineStart..index];
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            var ordinal = _nextLineOrdinal++;
            lineStart = index + 1;
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                var text = Encoding.UTF8.GetString(line);
                if (ordinal == 0 && text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text[1..];
                }

                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (!TryReadNonBlankString(root, "id", out var sessionId)
                    || !TryReadNonBlankString(
                        root,
                        "thread_name",
                        out var title)
                    || !TryReadNonBlankString(
                        root,
                        "updated_at",
                        out var updatedText)
                    || !DateTimeOffset.TryParse(
                        updatedText,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal
                        | DateTimeStyles.AdjustToUniversal,
                        out var updatedAt))
                {
                    parseErrors++;
                    continue;
                }

                result.Add(
                    new SessionTitleMetadata(
                        "codex",
                        sessionId,
                        title,
                        OfficialSource,
                        updatedAt,
                        ordinal));
            }
            catch (JsonException)
            {
                parseErrors++;
            }
        }

        return result;
    }

    private static bool TryReadNonBlankString(
        JsonElement root,
        string propertyName,
        out string value)
    {
        value = string.Empty;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString()?.Trim() ?? string.Empty;
        return value.Length > 0;
    }

    private static void KeepLatest(
        IDictionary<string, SessionTitleMetadata> candidates,
        SessionTitleMetadata incoming)
    {
        if (!candidates.TryGetValue(incoming.SessionId, out var current)
            || incoming.UpdatedAt > current.UpdatedAt
            || (incoming.UpdatedAt == current.UpdatedAt
                && incoming.LineOrdinal > current.LineOrdinal))
        {
            candidates[incoming.SessionId] = incoming;
        }
    }

    private void BeginFullRebuild()
    {
        _byteOffset = 0;
        _nextLineOrdinal = 0;
        _retainedParseErrors = 0;
        _needsSnapshotReplace = true;
        _rebuildCandidates.Clear();
        _lastSourceObservation = null;
    }

    private bool CommittedPrefixChanged(Stream stream)
    {
        if (_lastSourceObservation is not { } previous
            || previous.Length != _byteOffset)
        {
            return false;
        }

        var current = CaptureSourceObservation(stream, _byteOffset);
        return previous.SampleFingerprint != current.SampleFingerprint;
    }

    private void RememberSourceObservation(Stream stream, long length)
    {
        _lastSourceObservation = CaptureSourceObservation(stream, length);
    }

    private SourceObservation CaptureSourceObservation(
        Stream stream,
        long length)
    {
        var originalPosition = stream.Position;
        try
        {
            var fingerprint = FingerprintOffsetBasis;
            MixFingerprint(ref fingerprint, unchecked((ulong)length));
            if (length > 0)
            {
                Span<long> sampleOffsets = stackalloc long[3];
                sampleOffsets[0] = 0;
                sampleOffsets[1] = Math.Max(
                    0,
                    (length - FingerprintSampleBytes) / 2);
                sampleOffsets[2] = Math.Max(
                    0,
                    length - FingerprintSampleBytes);

                Span<byte> sample = stackalloc byte[FingerprintSampleBytes];
                var previousOffset = -1L;
                foreach (var offset in sampleOffsets)
                {
                    if (offset == previousOffset)
                    {
                        continue;
                    }

                    previousOffset = offset;
                    stream.Position = offset;
                    var requested = checked(
                        (int)Math.Min(
                            FingerprintSampleBytes,
                            length - offset));
                    var bytesRead = 0;
                    while (bytesRead < requested)
                    {
                        var read = stream.Read(
                            sample[bytesRead..requested]);
                        if (read == 0)
                        {
                            break;
                        }

                        bytesRead += read;
                    }

                    MixFingerprint(
                        ref fingerprint,
                        unchecked((ulong)offset));
                    MixFingerprint(
                        ref fingerprint,
                        unchecked((ulong)bytesRead));
                    for (var index = 0; index < bytesRead; index++)
                    {
                        fingerprint ^= sample[index];
                        fingerprint *= FingerprintPrime;
                    }
                }
            }

            return new SourceObservation(
                length,
                fingerprint);
        }
        finally
        {
            stream.Position = originalPosition;
        }
    }

    private static void MixFingerprint(ref ulong fingerprint, ulong value)
    {
        for (var index = 0; index < sizeof(ulong); index++)
        {
            fingerprint ^= (byte)value;
            fingerprint *= FingerprintPrime;
            value >>= 8;
        }
    }

    private SessionTitleIndexRefreshResult Result(
        string state,
        int parsedLines,
        int parseErrors,
        bool pendingPartialLine,
        bool reachedCurrentEnd,
        bool snapshotChanged = false)
    {
        return new SessionTitleIndexRefreshResult(
            state,
            _byteOffset,
            parsedLines,
            parseErrors,
            pendingPartialLine,
            reachedCurrentEnd,
            snapshotChanged);
    }

    private static int LastIndexOfNewline(ReadOnlySpan<byte> bytes)
    {
        for (var index = bytes.Length - 1; index >= 0; index--)
        {
            if (bytes[index] == (byte)'\n')
            {
                return index;
            }
        }

        return -1;
    }

    private static Stream OpenSharedRead(string path)
    {
        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4_096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private readonly record struct SourceObservation(
        long Length,
        ulong SampleFingerprint);
}
