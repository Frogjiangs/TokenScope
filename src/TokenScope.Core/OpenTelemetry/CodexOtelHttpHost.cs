using System.Security.Cryptography;
using System.Net.Sockets;
using System.Text;
using TokenScope.Core.Domain;

namespace TokenScope.Core.OpenTelemetry;

public sealed class CodexOtelHttpHost : IAsyncDisposable
{
    public const int DefaultPort = 4318;

    private readonly CodexOtelReceiver _receiver;
    private readonly int _port;
    private readonly byte[] _bearerSecretBytes;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private CodexOtelLoopbackServer? _server;
    private DateTimeOffset? _startedAt;
    private string _state = "stopped";
    private string? _errorCode;
    private AuthenticationRejectionAudit? _lastRejectedRequest;
    private int _disposeStarted;
    private bool _disposed;

    public CodexOtelHttpHost(
        CodexOtelReceiver receiver,
        int port,
        string bearerSecret,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        if (string.IsNullOrWhiteSpace(bearerSecret)
            || bearerSecret.Length is < 16 or > 512
            || bearerSecret.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The OTLP bearer secret must contain 16-512 non-control characters.",
                nameof(bearerSecret));
        }

        _receiver = receiver;
        _port = port;
        _bearerSecretBytes = Encoding.UTF8.GetBytes(bearerSecret);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Uri? BaseUri { get; private set; }
    public Uri? Endpoint => BaseUri is null ? null : new Uri(BaseUri, "v1/logs");

    public CodexOtelHttpHostStatus Status
    {
        get
        {
            var rejection = Volatile.Read(ref _lastRejectedRequest);
            return new CodexOtelHttpHostStatus(
                _state,
                _port,
                Endpoint,
                _startedAt,
                _errorCode,
                _receiver.LastResult,
                rejection?.AtUtc,
                rejection?.Code,
                rejection?.Count ?? 0);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposeStarted) != 0 || _disposed,
                this);
            if (_server is not null)
            {
                return;
            }

            _state = "starting";
            _errorCode = null;
            var server = new CodexOtelLoopbackServer(
                _port,
                _receiver.MaximumRequestBodyBytes,
                IsAuthorized,
                RecordAuthenticationRejection,
                _receiver.ReceiveJsonAsync);

            try
            {
                server.Start(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _state = "stopped";
                _errorCode = null;
                await server.DisposeAsync();
                throw;
            }
            catch (Exception exception)
            {
                _state = "failed";
                _errorCode = IsAddressInUse(exception)
                    ? "port_unavailable"
                    : "receiver_start_failed";
                await server.DisposeAsync();
                throw;
            }

            _server = server;
            BaseUri = new Uri($"http://127.0.0.1:{_port}/");
            _startedAt = _timeProvider.GetUtcNow();
            _state = "running";
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            var server = _server;
            _server = null;
            BaseUri = null;
            _startedAt = null;
            if (server is not null)
            {
                try
                {
                    await server.StopAsync(cancellationToken);
                }
                finally
                {
                    await server.DisposeAsync();
                    if (!_disposed)
                    {
                        _state = "stopped";
                        _errorCode = null;
                    }
                }
            }

            if (!_disposed)
            {
                _state = "stopped";
                _errorCode = null;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        await StopAsync();
        await _lifecycleGate.WaitAsync();
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                _state = "disposed";
                CryptographicOperations.ZeroMemory(_bearerSecretBytes);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        _lifecycleGate.Dispose();
    }

    private bool IsAuthorized(string? header)
    {
        const string prefix = "Bearer ";
        if (header is null
            || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suppliedBytes = Encoding.UTF8.GetBytes(header[prefix.Length..]);
        var comparisonBytes = new byte[_bearerSecretBytes.Length];
        try
        {
            var sameLength = suppliedBytes.Length == _bearerSecretBytes.Length;
            suppliedBytes.AsSpan(0, Math.Min(suppliedBytes.Length, comparisonBytes.Length))
                .CopyTo(comparisonBytes);
            var equal = CryptographicOperations.FixedTimeEquals(
                comparisonBytes,
                _bearerSecretBytes);
            return sameLength & equal;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(suppliedBytes);
            CryptographicOperations.ZeroMemory(comparisonBytes);
        }
    }

    private void RecordAuthenticationRejection(bool missing)
    {
        var code = missing
            ? "authorization_missing"
            : "authorization_invalid";
        AuthenticationRejectionAudit? before;
        AuthenticationRejectionAudit after;
        do
        {
            before = Volatile.Read(ref _lastRejectedRequest);
            after = new AuthenticationRejectionAudit(
                _timeProvider.GetUtcNow(),
                code,
                (before?.Count ?? 0) + 1);
        }
        while (!ReferenceEquals(
            Interlocked.CompareExchange(ref _lastRejectedRequest, after, before),
            before));
    }

    private static bool IsAddressInUse(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException
                {
                    SocketErrorCode: SocketError.AddressAlreadyInUse
                })
            {
                return true;
            }
        }

        return false;
    }

    private sealed record AuthenticationRejectionAudit(
        DateTimeOffset AtUtc,
        string Code,
        long Count);
}
