using System.IO;
using System.IO.Pipes;
using System.Text;
using TokenScope.Core.Configuration;

namespace TokenScope.App.Desktop;

internal sealed class SingleInstanceIpc : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Action<SingleInstanceCommand> _dispatch;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _serverTask;

    public SingleInstanceIpc(
        string pipeName,
        Action<SingleInstanceCommand> dispatch)
    {
        _pipeName = pipeName;
        _dispatch = dispatch;
    }

    public void Start()
    {
        _serverTask ??= RunServerAsync(_lifetime.Token);
    }

    public static async Task<bool> TrySendAsync(
        string pipeName,
        SingleInstanceCommand command,
        TimeSpan timeout)
    {
        using var timeoutCancellation = new CancellationTokenSource(timeout);
        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutCancellation.Token);
            await using var writer = new StreamWriter(
                client,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 256,
                leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync(
                AppLaunchOptions.ToWireCommand(command)
                    .AsMemory(),
                timeoutCancellation.Token);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException
                or OperationCanceledException
                or TimeoutException
                or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        if (_serverTask is not null)
        {
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _lifetime.Dispose();
    }

    private async Task RunServerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var server = new NamedPipeServerStream(
                _pipeName,
                PipeDirection.In,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await server.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(
                    server,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 256,
                    leaveOpen: true);
                var line = await reader.ReadLineAsync(cancellationToken);
                if (AppLaunchOptions.TryParseWireCommand(line, out var command))
                {
                    _dispatch(command);
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (IOException)
            {
                // A client can disconnect before sending a complete command.
                // Keep the primary instance listening for the next request.
            }
        }
    }
}
