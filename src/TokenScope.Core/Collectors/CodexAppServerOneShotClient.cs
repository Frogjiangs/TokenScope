using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Collectors;

public static class CodexAppServerProtocolContract
{
    public const int ProtocolVersion = 2;
    public const bool ExperimentalApiEnabled = false;
    public const string Transport = "stdio";
    public const string Lifetime = "one_shot";
}

internal sealed record CodexAppServerRpcResult(
    string? ResultJson,
    string? FailureCode,
    DateTimeOffset FetchedAt,
    string? CliVersion);

internal sealed record CodexAppServerRpcRequest(
    string Method,
    string RequestId,
    string RequestFailurePrefix,
    object? Parameters = null);

/// <summary>
/// Executes one initialized app-server request and always tears the child
/// process down afterwards. This keeps optional account evidence isolated and
/// degradable instead of turning app-server availability into a collector
/// dependency.
/// </summary>
internal sealed class CodexAppServerOneShotClient
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private static readonly SemaphoreSlim ExecutionGate = new(1, 1);

    private readonly CodexCliExecutableResolver _resolver;
    private readonly CodexAppServerQuotaClientOptions _options;
    private readonly TimeProvider _timeProvider;

    public CodexAppServerOneShotClient(
        CodexCliExecutableResolver resolver,
        CodexAppServerQuotaClientOptions options,
        TimeProvider timeProvider)
    {
        _resolver = resolver;
        _options = options;
        _timeProvider = timeProvider;
    }

    public async Task<CodexAppServerRpcResult> ExecuteAsync(
        string method,
        string requestId,
        string requestFailurePrefix,
        CancellationToken cancellationToken)
    {
        var results = await ExecuteBatchAsync(
            [new CodexAppServerRpcRequest(
                method,
                requestId,
                requestFailurePrefix)],
            cancellationToken);
        return results[0];
    }

    public async Task<IReadOnlyList<CodexAppServerRpcResult>> ExecuteBatchAsync(
        IReadOnlyList<CodexAppServerRpcRequest> requests,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new ArgumentException(
                "At least one app-server request is required.",
                nameof(requests));
        }

        foreach (var request in requests)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Method);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestId);
            ArgumentException.ThrowIfNullOrWhiteSpace(
                request.RequestFailurePrefix);
        }

        if (requests.Select(static request => request.RequestId)
            .Distinct(StringComparer.Ordinal)
            .Count() != requests.Count)
        {
            throw new ArgumentException(
                "App-server request ids must be unique within a batch.",
                nameof(requests));
        }

        var fetchedAt = _timeProvider.GetUtcNow();
        using var timeout = new CancellationTokenSource(_options.RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var gateAcquired = false;
        string? cliVersion = null;
        var results = new List<CodexAppServerRpcResult>(requests.Count);
        try
        {
            await ExecutionGate.WaitAsync(linked.Token);
            gateAcquired = true;

            var resolution = await _resolver.ResolveAsync(linked.Token);
            cliVersion = resolution.Version;
            if (!string.Equals(resolution.State, "ready", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(resolution.ExecutablePath))
            {
                var accessDenied = resolution.FailureCodes.Any(
                    static code => code is "candidate_access_denied"
                        or "probe_access_denied"
                        or "windowsapps_candidate_skipped");
                return Failed(
                    accessDenied ? "cli_access_denied" : "cli_unavailable",
                    fetchedAt,
                    cliVersion,
                    requests.Count);
            }

            Process? process = null;
            Task<string>? standardError = null;
            var terminated = false;
            try
            {
                var startInfo = new ProcessStartInfo(resolution.ExecutablePath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = Utf8WithoutBom,
                    StandardOutputEncoding = Utf8WithoutBom,
                    StandardErrorEncoding = Utf8WithoutBom
                };
                startInfo.ArgumentList.Add("app-server");
                startInfo.ArgumentList.Add("--stdio");
                startInfo.Environment["RUST_LOG"] = "error";
                startInfo.Environment["LOG_FORMAT"] = "json";

                process = new Process { StartInfo = startInfo };
                if (!process.Start())
                {
                    return Failed(
                        "app_server_start_failed",
                        fetchedAt,
                        cliVersion,
                        requests.Count);
                }

                process.StandardInput.NewLine = "\n";
                standardError = DrainBoundedAsync(
                    process.StandardError,
                    maximumCharacters: 4096,
                    linked.Token);

                const string initializeId = "tokenscope-init";
                await WriteJsonLineAsync(
                    process.StandardInput,
                    new
                    {
                        id = initializeId,
                        method = "initialize",
                        @params = new
                        {
                            clientInfo = new
                            {
                                name = "tokenscope_local",
                                title = "TokenScope",
                                version = "1.0"
                            },
                            capabilities = new
                            {
                                experimentalApi =
                                    CodexAppServerProtocolContract.ExperimentalApiEnabled
                            }
                        }
                    },
                    linked.Token);
                var initialize = await ReadResponseAsync(
                    process.StandardOutput,
                    initializeId,
                    linked.Token);
                if (initialize.FailureCode is not null)
                {
                    return Failed(
                        "initialize_" + initialize.FailureCode,
                        fetchedAt,
                        cliVersion,
                        requests.Count);
                }

                await WriteJsonLineAsync(
                    process.StandardInput,
                    new { method = "initialized" },
                    linked.Token);
                foreach (var request in requests)
                {
                    if (request.Parameters is null)
                    {
                        await WriteJsonLineAsync(
                            process.StandardInput,
                            new { id = request.RequestId, method = request.Method },
                            linked.Token);
                    }
                    else
                    {
                        await WriteJsonLineAsync(
                            process.StandardInput,
                            new
                            {
                                id = request.RequestId,
                                method = request.Method,
                                @params = request.Parameters
                            },
                            linked.Token);
                    }

                    var response = await ReadResponseAsync(
                        process.StandardOutput,
                        request.RequestId,
                        linked.Token);
                    results.Add(
                        response.FailureCode is null
                            ? new CodexAppServerRpcResult(
                                response.ResultJson,
                                null,
                                fetchedAt,
                                cliVersion)
                            : FailedOne(
                                request.RequestFailurePrefix
                                + "_"
                                + response.FailureCode,
                                fetchedAt,
                                cliVersion));
                }

                return results;
            }
            finally
            {
                try
                {
                    terminated = TerminateAndWait(process);
                    if (!terminated)
                    {
                        throw new AppServerTerminationException();
                    }
                }
                finally
                {
                    process?.Dispose();
                    ObserveReadFailure(standardError);
                    _resolver.ReportAppServerResult(resolution,
                        terminated && results.Count == requests.Count && results.All(r => r.FailureCode is null));
                }
            }
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            return CompleteWithFailures(
                results,
                "app_server_timeout",
                fetchedAt,
                cliVersion,
                requests.Count);
        }
        catch (UnauthorizedAccessException)
        {
            return CompleteWithFailures(
                results,
                "app_server_access_denied",
                fetchedAt,
                cliVersion,
                requests.Count);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 5)
        {
            return CompleteWithFailures(
                results,
                "app_server_access_denied",
                fetchedAt,
                cliVersion,
                requests.Count);
        }
        catch (AppServerTerminationException)
        {
            return Failed(
                "app_server_exit_failed",
                fetchedAt,
                cliVersion,
                requests.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return CompleteWithFailures(
                results,
                "app_server_failed",
                fetchedAt,
                cliVersion,
                requests.Count);
        }
        finally
        {
            if (gateAcquired)
            {
                ExecutionGate.Release();
            }
        }
    }

    private async Task<RpcResponse> ReadResponseAsync(
        StreamReader reader,
        string expectedId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                return new RpcResponse(null, "connection_closed");
            }

            if (line.Length > _options.MaximumResponseLineCharacters)
            {
                return new RpcResponse(null, "response_too_large");
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("id", out var id)
                    || !string.Equals(
                        ReadRequestId(id),
                        expectedId,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                if (root.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object)
                {
                    var code = error.TryGetProperty("code", out var codeElement)
                               && codeElement.TryGetInt32(out var parsedCode)
                        ? parsedCode.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)
                        : "unknown";
                    return new RpcResponse(null, "rpc_" + code);
                }

                if (!root.TryGetProperty("result", out var result))
                {
                    return new RpcResponse(null, "result_missing");
                }

                return new RpcResponse(result.GetRawText(), null);
            }
            catch (JsonException)
            {
                return new RpcResponse(null, "invalid_response_json");
            }
        }
    }

    private static async Task WriteJsonLineAsync(
        StreamWriter writer,
        object value,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(value);
        await writer.WriteLineAsync(json.AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);
    }

    private static string? ReadRequestId(JsonElement id)
    {
        return id.ValueKind switch
        {
            JsonValueKind.String => id.GetString(),
            JsonValueKind.Number => id.GetRawText(),
            _ => null
        };
    }

    private static async Task<string> DrainBoundedAsync(
        StreamReader reader,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var retained = new StringBuilder(maximumCharacters);
        var buffer = new char[512];
        while (true)
        {
            var read = await reader.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return retained.ToString();
            }

            var remaining = maximumCharacters - retained.Length;
            if (remaining > 0)
            {
                retained.Append(buffer, 0, Math.Min(remaining, read));
            }
        }
    }

    private static IReadOnlyList<CodexAppServerRpcResult> Failed(
        string failureCode,
        DateTimeOffset fetchedAt,
        string? cliVersion,
        int resultCount)
    {
        var failure = FailedOne(failureCode, fetchedAt, cliVersion);
        return Enumerable.Repeat(failure, resultCount).ToArray();
    }

    private static IReadOnlyList<CodexAppServerRpcResult> CompleteWithFailures(
        List<CodexAppServerRpcResult> completed,
        string failureCode,
        DateTimeOffset fetchedAt,
        string? cliVersion,
        int resultCount)
    {
        while (completed.Count < resultCount)
        {
            completed.Add(FailedOne(failureCode, fetchedAt, cliVersion));
        }

        return completed.ToArray();
    }

    private static CodexAppServerRpcResult FailedOne(
        string failureCode,
        DateTimeOffset fetchedAt,
        string? cliVersion)
    {
        return new CodexAppServerRpcResult(
            null,
            failureCode,
            fetchedAt,
            cliVersion);
    }

    private static bool TerminateAndWait(Process? process)
    {
        if (process is null)
        {
            return true;
        }

        try
        {
            process.StandardInput.Close();
        }
        catch
        {
            // The child may already have closed its redirected input.
        }

        try
        {
            if (process.HasExited)
            {
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            // No process was associated (Start failed) or it exited between
            // observations; neither case leaves a child to reap.
            return true;
        }
        catch
        {
            return false;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited after the prior HasExited observation.
            return true;
        }
        catch
        {
            return false;
        }

        try
        {
            return process.WaitForExit(milliseconds: 2_000)
                || process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void ObserveReadFailure(Task<string>? readTask)
    {
        if (readTask is null)
        {
            return;
        }

        _ = readTask.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously
            | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private sealed record RpcResponse(string? ResultJson, string? FailureCode);

    private sealed class AppServerTerminationException : Exception;
}
