using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TokenScope.Core.Domain;

namespace TokenScope.Core.OpenTelemetry;

internal sealed class CodexOtelLoopbackServer : IAsyncDisposable
{
    private const int Backlog = 8;
    private const int MaximumConcurrentConnections = 4;
    private const int MaximumHeaderBytes = 8 * 1024;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ResponseDeadline = TimeSpan.FromSeconds(2);

    private readonly int _port;
    private readonly CodexOtelReceiverOptions _options;
    private readonly Func<string?, bool> _authorize;
    private readonly Action<string> _recordRejection;
    private readonly Func<
        OtelSignalKind,
        Stream,
        long?,
        string?,
        string?,
        CancellationToken,
        Task<CodexOtelIngestResult>> _receive;
    private readonly SemaphoreSlim _connectionSlots =
        new(MaximumConcurrentConnections, MaximumConcurrentConnections);
    private readonly object _lifecycleGate = new();
    private readonly object _connectionGate = new();
    private readonly HashSet<TcpClient> _activeClients = [];
    private readonly HashSet<Task> _activeTasks = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _cancellation;
    private Task? _acceptTask;
    private Task? _stopTask;
    private Task? _disposeTask;

    public CodexOtelLoopbackServer(
        int port,
        int maximumBodyBytes,
        Func<string?, bool> authorize,
        Action<bool> recordAuthenticationRejection,
        Func<
            Stream,
            long?,
            string?,
            string?,
            CancellationToken,
            Task<CodexOtelIngestResult>> receive)
        : this(port, new CodexOtelReceiverOptions { MaximumRequestBodyBytes = maximumBodyBytes },
            authorize, code => recordAuthenticationRejection(code == "authorization_missing"),
            (_, stream, length, type, encoding, token) => receive(stream, length, type, encoding, token))
    {
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(recordAuthenticationRejection);
    }

    internal CodexOtelLoopbackServer(
        int port,
        CodexOtelReceiverOptions options,
        Func<string?, bool> authorize,
        Action<string> recordRejection,
        Func<OtelSignalKind, Stream, long?, string?, string?, CancellationToken,
            Task<CodexOtelIngestResult>> receive)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        options.Validate();
        _port = port;
        _options = options;
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _recordRejection = recordRejection ?? throw new ArgumentNullException(nameof(recordRejection));
        _receive = receive ?? throw new ArgumentNullException(nameof(receive));
    }

    public void Start(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
            if (_stopTask is not null)
            {
                throw new InvalidOperationException(
                    "A stopped OTel loopback server cannot be restarted.");
            }

            if (_listener is not null)
            {
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, _port);
            listener.Server.ExclusiveAddressUse = true;
            var cancellation = new CancellationTokenSource();
            try
            {
                listener.Start(Backlog);
                cancellationToken.ThrowIfCancellationRequested();
                _listener = listener;
                _cancellation = cancellation;
                _acceptTask = AcceptLoopAsync(listener, cancellation.Token);
            }
            catch
            {
                cancellation.Cancel();
                listener.Stop();
                cancellation.Dispose();
                throw;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;
        lock (_lifecycleGate)
        {
            stopTask = _stopTask ??= CreateStopTask();
        }

        await stopTask.WaitAsync(cancellationToken);
    }

    private Task CreateStopTask()
    {
        var listener = _listener;
        var cancellation = _cancellation;
        var acceptTask = _acceptTask;
        _listener = null;
        _cancellation = null;
        _acceptTask = null;
        return listener is null
            ? Task.CompletedTask
            : StopCoreAsync(listener, cancellation!, acceptTask!);
    }

    private async Task StopCoreAsync(
        TcpListener listener,
        CancellationTokenSource cancellation,
        Task acceptTask)
    {
        cancellation.Cancel();
        listener.Stop();
        await ObserveShutdownAsync(acceptTask);

        TcpClient[] clients;
        Task[] tasks;
        lock (_connectionGate)
        {
            clients = [.. _activeClients];
            tasks = [.. _activeTasks];
        }

        foreach (var client in clients)
        {
            client.Dispose();
        }

        if (tasks.Length > 0)
        {
            await ObserveShutdownAsync(Task.WhenAll(tasks));
        }

        cancellation.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_lifecycleGate)
        {
            disposeTask = _disposeTask ??= DisposeCoreAsync(
                _stopTask ??= CreateStopTask());
        }

        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync(Task stopTask)
    {
        await stopTask;
        _connectionSlots.Dispose();
    }

    /*
     * StopCoreAsync owns the listener, cancellation source, accepted clients,
     * and handler tasks after the public wait begins. A canceled StopAsync
     * therefore cancels only that caller's wait; DisposeAsync can still drain
     * the same task before any synchronization primitive is released.
     */

    private async Task AcceptLoopAsync(
        TcpListener listener,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var slotAcquired = false;
            try
            {
                await _connectionSlots.WaitAsync(cancellationToken);
                slotAcquired = true;
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                TrackClient(client);
                var task = HandleConnectionSafelyAsync(client, cancellationToken);
                TrackTask(task);
                slotAcquired = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (slotAcquired)
                {
                    _connectionSlots.Release();
                }

                return;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                if (slotAcquired)
                {
                    _connectionSlots.Release();
                }

                return;
            }
            catch
            {
                if (slotAcquired)
                {
                    _connectionSlots.Release();
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }
    }

    private async Task HandleConnectionSafelyAsync(
        TcpClient client,
        CancellationToken serverCancellation)
    {
        try
        {
            client.NoDelay = true;
            using var requestCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(serverCancellation);
            requestCancellation.CancelAfter(RequestDeadline);
            await HandleConnectionAsync(client, requestCancellation.Token);
        }
        catch (OperationCanceledException) when (!serverCancellation.IsCancellationRequested)
        {
            await TryWriteResponseAsync(client, 408, null, null, serverCancellation);
        }
        catch (ProtocolException exception)
        {
            await TryWriteResponseAsync(
                client,
                exception.StatusCode,
                exception.WwwAuthenticate,
                null,
                serverCancellation,
                rejectedBodyDrainBytes: exception.StatusCode is 413 or 415
                    ? Math.Max(_options.MaximumRequestBodyBytes, _options.WireLimit("gzip")) + 1L : 0);
        }
        catch (Exception exception) when (
            exception is IOException
                or SocketException
                or ObjectDisposedException
                or EndOfStreamException)
        {
            if (!serverCancellation.IsCancellationRequested)
            {
                await TryWriteResponseAsync(client, 400, null, null, serverCancellation);
            }
        }
        catch
        {
            if (!serverCancellation.IsCancellationRequested)
            {
                await TryWriteResponseAsync(client, 500, null, null, serverCancellation);
            }
        }
        finally
        {
            lock (_connectionGate)
            {
                _activeClients.Remove(client);
            }

            client.Dispose();
            _connectionSlots.Release();
        }
    }

    private async Task HandleConnectionAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        var rented = ArrayPool<byte>.Shared.Rent(MaximumHeaderBytes + 1024);
        try
        {
            var header = await ReadHeaderAsync(stream, rented, cancellationToken);
            var request = ParseRequest(
                rented.AsSpan(0, header.HeaderLength),
                _port,
                _options);

            if (request.AuthorizationCount == 0)
            {
                _recordRejection("authorization_missing");
                throw new ProtocolException(401, "Bearer");
            }

            if (request.AuthorizationCount != 1 || !_authorize(request.Authorization))
            {
                _recordRejection("authorization_invalid");
                throw new ProtocolException(401, "Bearer");
            }

            if (request.ExpectContinue)
            {
                await WriteBytesAsync(
                    stream,
                    "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(),
                    cancellationToken);
            }

            await using var body = new RequestBodyReadStream(
                rented.AsMemory(header.BodyOffset, header.BufferedBodyLength),
                rented,
                stream,
                request.ContentLength,
                _options.WireLimit(request.ContentEncoding));
            var result = await _receive(
                request.Signal,
                body,
                request.ContentLength,
                request.ContentType,
                request.ContentEncoding,
                cancellationToken);
            if (result.ErrorCode == "protobuf_requires_http_json")
            {
                _recordRejection(result.ErrorCode);
            }

            var statusCode = result.Accepted
                ? 200
                : result.ErrorCode switch
                {
                    "body_limit_exceeded" => 413,
                    "unsupported_content_type" or "unsupported_content_encoding"
                        or "protobuf_requires_http_json" => 415,
                    "storage_unavailable" => 503,
                    _ => 400
                };
            var responseBody = result.Accepted ? "{}"u8.ToArray() : null;
            if (statusCode == 415 && body.HasUnreadInput)
            {
                throw new ProtocolException(415);
            }
            await WriteResponseAsync(
                stream,
                statusCode,
                null,
                responseBody,
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rented.AsSpan(0, rented.Length));
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task<HeaderReadResult> ReadHeaderAsync(
        NetworkStream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var count = 0;
        var scanFrom = 0;
        while (count <= MaximumHeaderBytes)
        {
            var writable = Math.Min(1024, buffer.Length - count);
            if (writable <= 0)
            {
                break;
            }

            var read = await stream.ReadAsync(
                buffer.AsMemory(count, writable),
                cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("HTTP headers ended before CRLFCRLF.");
            }

            var previousCount = count;
            count += read;
            var delimiter = FindHeaderDelimiter(
                buffer.AsSpan(Math.Max(0, scanFrom - 3), count - Math.Max(0, scanFrom - 3)),
                Math.Max(0, scanFrom - 3));
            if (delimiter >= 0)
            {
                var bodyOffset = delimiter + 4;
                if (bodyOffset > MaximumHeaderBytes)
                {
                    throw new ProtocolException(431);
                }

                return new HeaderReadResult(
                    delimiter,
                    bodyOffset,
                    count - bodyOffset);
            }

            if (count > MaximumHeaderBytes)
            {
                break;
            }

            scanFrom = previousCount;
        }

        throw new ProtocolException(431);
    }

    private static int FindHeaderDelimiter(ReadOnlySpan<byte> span, int offset)
    {
        for (var index = 0; index <= span.Length - 4; index++)
        {
            if (span[index] == (byte)'\r'
                && span[index + 1] == (byte)'\n'
                && span[index + 2] == (byte)'\r'
                && span[index + 3] == (byte)'\n')
            {
                return offset + index;
            }
        }

        return -1;
    }

    private static ParsedRequest ParseRequest(
        ReadOnlySpan<byte> headerBytes,
        int port,
        CodexOtelReceiverOptions options)
    {
        ValidateHeaderBytes(headerBytes);
        var text = Encoding.ASCII.GetString(headerBytes);
        var lines = text.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            throw new ProtocolException(400);
        }

        var requestParts = lines[0].Split(' ', StringSplitOptions.None);
        if (requestParts is not [var method, var target, "HTTP/1.1"]
            || method.Length == 0
            || target.Length == 0)
        {
            throw new ProtocolException(400);
        }

        var headers = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0
                || line[0] is ' ' or '\t')
            {
                throw new ProtocolException(400);
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                throw new ProtocolException(400);
            }

            var name = line[..colon];
            if (!name.All(IsHeaderNameCharacter))
            {
                throw new ProtocolException(400);
            }

            var value = line[(colon + 1)..].Trim(' ', '\t');
            if (!headers.TryGetValue(name, out var values))
            {
                values = [];
                headers.Add(name, values);
            }

            values.Add(value);
        }

        var host = GetExactlyOne(headers, "Host", required: true);
        if (!string.Equals(host, $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(host, $"localhost:{port}", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProtocolException(400);
        }

        var transfer = GetExactlyOne(headers, "Transfer-Encoding", required: false);
        if (transfer is not null && (headers.ContainsKey("Content-Length")
            || !transfer.Equals("chunked", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ProtocolException(400);
        }

        var signal = (method, target) switch
        {
            ("POST", "/v1/logs") => OtelSignalKind.Logs,
            ("POST", "/v1/traces") => OtelSignalKind.Traces,
            ("POST", "/v1/metrics") => OtelSignalKind.Metrics,
            _ => throw new ProtocolException(404)
        };

        var authorizationValues = GetValues(headers, "Authorization");
        var tokens = GetValues(headers, "X-TokenScope-Token");
        var authorization = tokens.Count == 1 ? "Bearer " + tokens[0] : authorizationValues.FirstOrDefault();
        var contentType = GetExactlyOne(headers, "Content-Type", required: false);
        var contentEncoding = GetExactlyOne(headers, "Content-Encoding", required: false);
        int? contentLength = null;
        if (transfer is null)
        {
            var length = GetExactlyOne(headers, "Content-Length", required: true)!;
            if (!length.All(char.IsAsciiDigit)
                || !long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                throw new ProtocolException(400);
            }

            if (size > options.WireLimit(contentEncoding))
            {
                throw new ProtocolException(413);
            }
            contentLength = (int)size;
        }
        var expect = GetExactlyOne(headers, "Expect", required: false);
        var expectContinue = expect is not null;
        if (expectContinue
            && !string.Equals(expect, "100-continue", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProtocolException(417);
        }

        return new ParsedRequest(
            signal,
            authorization,
            authorizationValues.Count + tokens.Count,
            contentLength,
            contentType,
            contentEncoding,
            expectContinue);
    }

    private static void ValidateHeaderBytes(ReadOnlySpan<byte> bytes)
    {
        for (var index = 0; index < bytes.Length; index++)
        {
            var value = bytes[index];
            if (value == 0
                || value > 0x7e
                || value < 0x20 && value is not (byte)'\r' and not (byte)'\n' and not (byte)'\t')
            {
                throw new ProtocolException(400);
            }

            if (value == (byte)'\n'
                && (index == 0 || bytes[index - 1] != (byte)'\r')
                || value == (byte)'\r'
                && (index + 1 >= bytes.Length || bytes[index + 1] != (byte)'\n'))
            {
                throw new ProtocolException(400);
            }
        }
    }

    private static bool IsHeaderNameCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value)
        || value is '!' or '#' or '$' or '%' or '&' or '\'' or '*'
            or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private static IReadOnlyList<string> GetValues(
        IReadOnlyDictionary<string, List<string>> headers,
        string name) =>
        headers.TryGetValue(name, out var values) ? values : [];

    private static string? GetExactlyOne(
        IReadOnlyDictionary<string, List<string>> headers,
        string name,
        bool required)
    {
        var values = GetValues(headers, name);
        if (values.Count == 0)
        {
            if (required)
            {
                throw new ProtocolException(400);
            }

            return null;
        }

        if (values.Count != 1)
        {
            throw new ProtocolException(400);
        }

        return values[0];
    }

    private static async Task TryWriteResponseAsync(
        TcpClient client,
        int statusCode,
        string? wwwAuthenticate,
        byte[]? body,
        CancellationToken serverCancellation,
        long rejectedBodyDrainBytes = 0)
    {
        try
        {
            using var responseCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(serverCancellation);
            responseCancellation.CancelAfter(ResponseDeadline);
            var stream = client.GetStream();
            await WriteResponseAsync(
                stream,
                statusCode,
                wwwAuthenticate,
                body,
                responseCancellation.Token);
            if (rejectedBodyDrainBytes > 0)
            {
                // An eager HTTP client can still be writing the request body.
                // A full close with unread input can reset the connection and
                // erase the rejection. Send FIN, then discard input without parsing
                // it, within the same response deadline and a bounded budget.
                client.Client.Shutdown(SocketShutdown.Send);
                await DiscardRejectedBodyAsync(
                    stream, rejectedBodyDrainBytes, responseCancellation.Token);
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or SocketException
                or ObjectDisposedException
                or OperationCanceledException
                or InvalidOperationException)
        {
        }
    }

    private static async Task DiscardRejectedBodyAsync(
        NetworkStream stream,
        long remaining,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaximumHeaderBytes);
        try
        {
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)),
                    cancellationToken);
                if (read == 0)
                {
                    return;
                }

                remaining -= read;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string? wwwAuthenticate,
        byte[]? body,
        CancellationToken cancellationToken)
    {
        body ??= [];
        var contentType = body.Length > 0
            ? "Content-Type: application/json\r\n"
            : string.Empty;
        var authenticate = wwwAuthenticate is null
            ? string.Empty
            : $"WWW-Authenticate: {wwwAuthenticate}\r\n";
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {GetReasonPhrase(statusCode)}\r\n"
            + $"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n"
            + contentType
            + authenticate
            + "Connection: close\r\n"
            + "Cache-Control: no-store\r\n"
            + "X-Content-Type-Options: nosniff\r\n\r\n");
        await WriteBytesAsync(stream, header, cancellationToken);
        if (body.Length > 0)
        {
            await WriteBytesAsync(stream, body, cancellationToken);
        }
    }

    private static async Task WriteBytesAsync(
        NetworkStream stream,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static string GetReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        408 => "Request Timeout",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        417 => "Expectation Failed",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Error"
    };

    private void TrackClient(TcpClient client)
    {
        lock (_connectionGate)
        {
            _activeClients.Add(client);
        }
    }

    private void TrackTask(Task task)
    {
        lock (_connectionGate)
        {
            _activeTasks.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                lock (_connectionGate)
                {
                    _activeTasks.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task ObserveShutdownAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception) when (
            exception is OperationCanceledException
                or SocketException
                or ObjectDisposedException)
        {
        }
    }

    private sealed record ParsedRequest(
        OtelSignalKind Signal,
        string? Authorization,
        int AuthorizationCount,
        int? ContentLength,
        string? ContentType,
        string? ContentEncoding,
        bool ExpectContinue);

    private readonly record struct HeaderReadResult(
        int HeaderLength,
        int BodyOffset,
        int BufferedBodyLength);

    private sealed class ProtocolException(
        int statusCode,
        string? wwwAuthenticate = null) : Exception
    {
        public int StatusCode { get; } = statusCode;
        public string? WwwAuthenticate { get; } = wwwAuthenticate;
    }

    private sealed class RequestBodyReadStream : Stream
    {
        private ReadOnlyMemory<byte> _prefix;
        private readonly Memory<byte> _scratch;
        private readonly Stream _inner;
        private int _remaining;
        private int _budget;
        private int _framingBudget = 64 * 1024;
        private bool _chunked;
        private bool _afterChunk;

        public RequestBodyReadStream(
            ReadOnlyMemory<byte> prefix,
            Memory<byte> scratch,
            Stream inner,
            int? contentLength,
            int budget)
        {
            if (contentLength is < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(contentLength));
            }

            if (budget < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(budget));
            }

            _prefix = prefix;
            _scratch = scratch;
            _inner = inner;
            _remaining = contentLength ?? 0;
            _chunked = contentLength is null;
            _budget = budget;
        }

        public bool HasUnreadInput => _remaining > 0 || _chunked;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_chunked && _remaining == 0 && buffer.Length > 0)
            {
                await BeginChunkAsync(cancellationToken);
            }
            if (_remaining <= 0 || buffer.Length == 0)
            {
                return 0;
            }

            var requested = Math.Min(buffer.Length, _remaining);
            if (!_prefix.IsEmpty)
            {
                var copied = Math.Min(requested, _prefix.Length);
                _prefix.Span[..copied].CopyTo(buffer.Span);
                _prefix = _prefix[copied..];
                _remaining -= copied;
                return copied;
            }

            var read = await _inner.ReadAsync(buffer[..requested], cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("Truncated HTTP request body.");
            }

            _remaining -= read;
            return read;
        }

        // Accept bare chunk sizes only. No extensions, trailers or second request.
        private async ValueTask BeginChunkAsync(CancellationToken token)
        {
            if (_afterChunk)
            {
                await RequireCrlfAsync(token);
            }

            ulong size = 0;
            var digits = 0;
            while (true)
            {
                var next = await ReadFramingByteAsync(token);
                if (next == '\r' && digits > 0 && await ReadFramingByteAsync(token) == '\n')
                {
                    break;
                }
                if (!Uri.IsHexDigit(next) || ++digits > 16)
                {
                    throw new ProtocolException(400);
                }

                if (size > (ulong.MaxValue >> 4))
                {
                    throw new ProtocolException(413);
                }

                size = (size << 4) | (uint)Uri.FromHex(next);
                if (_budget < 0 || size > (ulong)int.MaxValue || size > (ulong)_budget)
                {
                    throw new ProtocolException(413);
                }
            }

            if (size == 0)
            {
                await RequireCrlfAsync(token);
                _chunked = false;
            }
            _afterChunk = true;
            _remaining = (int)size;
            _budget -= (int)size;
        }

        private async ValueTask RequireCrlfAsync(CancellationToken token)
        {
            if (await ReadFramingByteAsync(token) != '\r' || await ReadFramingByteAsync(token) != '\n')
            {
                throw new ProtocolException(400);
            }
        }

        private async ValueTask<char> ReadFramingByteAsync(CancellationToken token)
        {
            if (--_framingBudget < 0)
            {
                throw new ProtocolException(413);
            }
            if (_prefix.IsEmpty)
            {
                // The original header and all previously buffered bytes have been consumed.
                var read = await _inner.ReadAsync(_scratch, token);
                if (read == 0)
                {
                    throw new EndOfStreamException("Truncated HTTP chunk framing.");
                }
                _prefix = _scratch[..read];
            }
            var value = _prefix.Span[0];
            _prefix = _prefix[1..];
            return (char)value;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
