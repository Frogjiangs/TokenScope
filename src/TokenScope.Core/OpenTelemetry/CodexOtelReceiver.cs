using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Headers;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.OpenTelemetry;

public sealed class CodexOtelReceiver
{
    private readonly TelemetryRepository _repository;
    private readonly IOtlpPayloadDecoder _decoder;
    private readonly TimeProvider _timeProvider;
    private CodexOtelIngestResult? _lastResult;
    private CodexOtelIngestResult? _lastCodexResult;

    public CodexOtelReceiver(
        TelemetryRepository repository,
        CodexOtelReceiverOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _repository = repository;
        Options = options ?? new CodexOtelReceiverOptions();
        Options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _decoder = new UniversalOtlpNormalizer(Options);
    }

    internal CodexOtelReceiverOptions Options { get; }
    public int MaximumRequestBodyBytes => Options.MaximumRequestBodyBytes;
    public CodexOtelIngestResult? LastResult => Volatile.Read(ref _lastResult);
    internal CodexOtelIngestResult? LastCodexResult => Volatile.Read(ref _lastCodexResult);

    public Task<CodexOtelIngestResult> ReceiveJsonAsync(
        Stream body,
        long? contentLength,
        string? contentType,
        string? contentEncoding,
        CancellationToken cancellationToken = default) =>
        ReceiveSignalAsync(OtelSignalKind.Logs, body, contentLength, contentType, contentEncoding, cancellationToken);

    internal async Task<CodexOtelIngestResult> ReceiveSignalAsync(
        OtelSignalKind signal,
        Stream body,
        long? contentLength,
        string? contentType,
        string? contentEncoding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var codex = signal == OtelSignalKind.Logs;
        CodexOtelIngestResult Reject(string error, long bytes = 0) =>
            Publish(new(false, "rejected", error, bytes, 0, 0, 0, 0, 0, 0), codex);

        if (!body.CanRead)
        {
            return Reject("unreadable_body");
        }
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media))
        {
            return Reject("unsupported_content_type");
        }
        if (string.Equals(media.MediaType, "application/x-protobuf", StringComparison.OrdinalIgnoreCase))
        {
            codex = false;
            return Reject("protobuf_requires_http_json");
        }
        if (!string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(media.CharSet)
                && !string.Equals(media.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return Reject("unsupported_content_type");
        }

        var gzip = string.Equals(contentEncoding?.Trim(), "gzip", StringComparison.OrdinalIgnoreCase);
        if (!gzip && !string.IsNullOrWhiteSpace(contentEncoding)
            && !string.Equals(contentEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return Reject("unsupported_content_encoding");
        }

        var limit = Options.WireLimit(contentEncoding);
        if (contentLength is < 0)
        {
            return Reject("invalid_content_length");
        }
        if (contentLength > limit)
        {
            return Reject("body_limit_exceeded", contentLength.Value);
        }

        var capacity = contentLength is > 0 ? (int)contentLength.Value : Math.Min(64 * 1024, limit);
        UniversalOtlpBatch batch;
        long bytes;
        using (var wire = new MemoryStream(capacity))
        {
            var scratch = new byte[16 * 1024];
            if (!await ReadBoundedAsync(body, wire, scratch, limit, cancellationToken))
            {
                return Reject("body_limit_exceeded", limit + 1L);
            }
            bytes = wire.Length;
            if (contentLength.HasValue && bytes != contentLength.Value)
            {
                return Reject("invalid_content_length", bytes);
            }

            using var decoded = gzip ? new MemoryStream() : null;
            if (decoded is not null)
            {
                wire.Position = 0;
                try
                {
                    using var inflater = new GZipStream(wire, CompressionMode.Decompress, leaveOpen: true);
                    if (!await ReadBoundedAsync(inflater, decoded, scratch,
                        CodexOtelReceiverOptions.MaximumDecompressedBodyBytes, cancellationToken))
                    {
                        return Reject("body_limit_exceeded", bytes);
                    }
                }
                catch (InvalidDataException)
                {
                    return Reject("unsupported_content_encoding", bytes);
                }

                // GZipStream can reach EOF before a complete footer. Require a single
                // member with a matching ISIZE, never using the advertised size to allocate.
                if (bytes < 18 || BinaryPrimitives.ReadUInt32LittleEndian(
                    wire.GetBuffer().AsSpan((int)bytes - 4, 4)) != decoded.Length)
                {
                    return Reject("unsupported_content_encoding", bytes);
                }
            }

            var json = decoded ?? wire;
            batch = _decoder.Normalize(signal, json.GetBuffer().AsMemory(0, (int)json.Length));
        }

        if (batch.ErrorCode is { } error)
        {
            return Reject(error, bytes);
        }

        codex = codex && (batch.CodexRecords > 0 || !batch.HasOtherHarness);
        (int Inserted, int CodexInserted) written;
        try
        {
            written = await _repository.InsertUniversalOtelEventsAsync(batch.Events, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Publish(new(false, "storage_error", "storage_unavailable", bytes, batch.TotalRecords,
                batch.Events.Count, 0, 0, batch.UnknownRecords, batch.MalformedRecords), codex);
        }

        var result = Accepted(bytes, batch.TotalRecords, batch.Events.Count, written.Inserted,
            batch.UnknownRecords, batch.MalformedRecords);
        // Keep official-live evidence isolated even within a mixed resourceLogs export.
        var official = codex && batch.HasOtherHarness
            ? Accepted(bytes, batch.CodexRecords, batch.Events.Count(e => e.IsCodex),
                written.CodexInserted, batch.CodexUnknown, batch.CodexMalformed)
            : null;
        return Publish(result, codex, official);
    }

    private static CodexOtelIngestResult Accepted(
        long bytes, int records, int count, int inserted, int unknown, int malformed)
    {
        var state = malformed > 0 ? "degraded"
            : unknown > 0 ? "accepted_with_unknown_events"
            : inserted < count ? "accepted_with_duplicates" : "accepted";
        return new(true, state, null, bytes, records, count, inserted, count - inserted, unknown, malformed);
    }

    private static async Task<bool> ReadBoundedAsync(
        Stream source, MemoryStream target, byte[] scratch, int limit, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = limit - (int)target.Length;
            var read = await source.ReadAsync(scratch.AsMemory(0, Math.Min(scratch.Length, remaining + 1)),
                cancellationToken);
            if (read == 0)
            {
                return true;
            }
            if (read > remaining)
            {
                return false;
            }
            target.Write(scratch, 0, read);
        }
    }

    private CodexOtelIngestResult Publish(
        CodexOtelIngestResult result, bool codex, CodexOtelIngestResult? official = null)
    {
        result = result with { ReceivedAtUtc = _timeProvider.GetUtcNow() };
        Volatile.Write(ref _lastResult, result);
        if (codex)
        {
            Volatile.Write(ref _lastCodexResult, official is null
                ? result : official with { ReceivedAtUtc = result.ReceivedAtUtc });
        }
        return result;
    }
}
