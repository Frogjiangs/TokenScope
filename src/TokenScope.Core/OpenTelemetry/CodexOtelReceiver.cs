using System.Net.Http.Headers;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.OpenTelemetry;

public sealed class CodexOtelReceiver
{
    private readonly TelemetryRepository _repository;
    private readonly CodexOtlpJsonNormalizer _normalizer;
    private readonly CodexOtelReceiverOptions _options;
    private readonly TimeProvider _timeProvider;
    private CodexOtelIngestResult? _lastResult;

    public CodexOtelReceiver(
        TelemetryRepository repository,
        CodexOtelReceiverOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _repository = repository;
        _options = options ?? new CodexOtelReceiverOptions();
        _options.Validate();
        _normalizer = new CodexOtlpJsonNormalizer(_options);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public CodexOtelIngestResult? LastResult => Volatile.Read(ref _lastResult);
    public int MaximumRequestBodyBytes => _options.MaximumRequestBodyBytes;

    public async Task<CodexOtelIngestResult> ReceiveJsonAsync(
        Stream body,
        long? contentLength,
        string? contentType,
        string? contentEncoding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!body.CanRead)
        {
            return PublishRejected("unreadable_body", 0);
        }

        if (!IsSupportedContentType(contentType))
        {
            return PublishRejected("unsupported_content_type", 0);
        }

        if (!string.IsNullOrWhiteSpace(contentEncoding)
            && !string.Equals(contentEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return PublishRejected("unsupported_content_encoding", 0);
        }

        if (contentLength is < 0)
        {
            return PublishRejected("invalid_content_length", 0);
        }

        if (contentLength > _options.MaximumRequestBodyBytes)
        {
            return PublishRejected("body_limit_exceeded", contentLength.Value);
        }

        var capacity = contentLength is > 0
            ? checked((int)contentLength.Value)
            : Math.Min(64 * 1024, _options.MaximumRequestBodyBytes);
        using var buffer = new MemoryStream(capacity);
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > _options.MaximumRequestBodyBytes)
            {
                return PublishRejected("body_limit_exceeded", buffer.Length + read);
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        var payloadBytes = buffer.Length;
        var normalized = _normalizer.Normalize(buffer.ToArray());
        if (normalized.Rejected)
        {
            return Publish(
                new CodexOtelIngestResult(
                    false,
                    normalized.State,
                    normalized.ErrorCode,
                    payloadBytes,
                    normalized.TotalRecords,
                    0,
                    0,
                    0,
                    normalized.UnknownRecords,
                    normalized.MalformedRecords));
        }

        try
        {
            var inserted = await _repository.InsertCodexOtelEventsAsync(
                normalized.Events,
                cancellationToken);
            var state = normalized.State;
            if (inserted < normalized.Events.Count
                && string.Equals(state, "accepted", StringComparison.Ordinal))
            {
                state = "accepted_with_duplicates";
            }

            return Publish(
                new CodexOtelIngestResult(
                    true,
                    state,
                    null,
                    payloadBytes,
                    normalized.TotalRecords,
                    normalized.Events.Count,
                    inserted,
                    normalized.Events.Count - inserted,
                    normalized.UnknownRecords,
                    normalized.MalformedRecords));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Publish(
                new CodexOtelIngestResult(
                    false,
                    "storage_error",
                    "storage_unavailable",
                    payloadBytes,
                    normalized.TotalRecords,
                    normalized.Events.Count,
                    0,
                    0,
                    normalized.UnknownRecords,
                    normalized.MalformedRecords));
        }
    }

    private static bool IsSupportedContentType(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsed)
            || !string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(parsed.CharSet)
            || string.Equals(parsed.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase);
    }

    private CodexOtelIngestResult PublishRejected(string errorCode, long payloadBytes)
    {
        return Publish(
            new CodexOtelIngestResult(
                false,
                "rejected",
                errorCode,
                payloadBytes,
                0,
                0,
                0,
                0,
                0,
                0));
    }

    private CodexOtelIngestResult Publish(CodexOtelIngestResult result)
    {
        result = result with { ReceivedAtUtc = _timeProvider.GetUtcNow() };
        Volatile.Write(ref _lastResult, result);
        return result;
    }
}
