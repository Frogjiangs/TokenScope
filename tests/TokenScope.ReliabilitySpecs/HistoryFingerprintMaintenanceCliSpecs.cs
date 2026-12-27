using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

internal static class HistoryFingerprintMaintenanceCliSpecs
{
    public static async Task StrictArgumentsLeaseAndSharedRuntimeAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-fingerprint-cli-specs",
            Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(root, "data");
        var sessionsRoot = Path.Combine(root, "sessions");
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(sessionsRoot);
        var databasePath = Path.Combine(dataDirectory, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            var databaseHash = await ComputeSha256Async(databasePath);
            var cliPath = FindCliPath();

            var invalidArgumentSets = new[]
            {
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--unknown-option"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--max-sources", "0"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--max-sources", "not-a-number"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--drop-legacy", "true",
                    "--confirm-drop-legacy", "COMPACT_V10_VERIFIED"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--audit-only", "true", "--promote", "true"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--online-backup-to", Path.Combine(root, "conflict.db"),
                    "--vacuum", "true"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "unexpected-position"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--promote", "sometimes"
                },
                new[]
                {
                    "--fingerprint-maintenance", "--data-dir", dataDirectory,
                    "--confirm-drop-legacy", "COMPACT_V10_VERIFIED"
                }
            };
            foreach (var arguments in invalidArgumentSets)
            {
                var invalid = await RunCliAsync(cliPath, root, arguments);
                Expect(
                    invalid.ExitCode == 2 && !string.IsNullOrWhiteSpace(invalid.StandardError),
                    $"Invalid fingerprint arguments were accepted: {string.Join(' ', arguments)}");
            }

            var backupPath = Path.Combine(root, "read-only-backup.db");
            using (DatabaseProcessLease.AcquireWriter(databasePath))
            {
                var audit = await RunCliAsync(
                    cliPath,
                    root,
                    new[]
                    {
                        "--fingerprint-maintenance", "--data-dir", dataDirectory,
                        "--audit-only"
                    });
                Expect(
                    audit.ExitCode == 0
                    && audit.StandardOutput.Contains(
                        "fingerprint_read_only_audit",
                        StringComparison.Ordinal),
                    $"Read-only audit was blocked by the writer lease: {audit.StandardError}");

                var backup = await RunCliAsync(
                    cliPath,
                    root,
                    new[]
                    {
                        "--fingerprint-maintenance", "--data-dir", dataDirectory,
                        "--online-backup-to", backupPath
                    });
                Expect(
                    backup.ExitCode == 0 && File.Exists(backupPath),
                    $"Read-only online backup was blocked by the writer lease: {backup.StandardError}");

                var mutation = await RunCliAsync(
                    cliPath,
                    root,
                    new[]
                    {
                        "--fingerprint-maintenance", "--data-dir", dataDirectory
                    });
                Expect(
                    mutation.ExitCode == 1
                    && mutation.StandardError.Contains(
                        "Another TokenScope writer",
                        StringComparison.Ordinal),
                    "Fingerprint mutation did not fail closed behind the process writer lease.");
            }

            Expect(
                await ComputeSha256Async(databasePath) == databaseHash,
                "Strict validation, audit, backup, or blocked mutation changed the source database.");

            var firstSessionId = Guid.NewGuid().ToString("D");
            await WriteSessionFixtureAsync(
                Path.Combine(sessionsRoot, $"rollout-{firstSessionId}.jsonl"),
                firstSessionId,
                DateTimeOffset.UtcNow.AddMinutes(-2));
            var secondSessionId = Guid.NewGuid().ToString("D");
            await WriteSessionFixtureAsync(
                Path.Combine(sessionsRoot, $"rollout-{secondSessionId}.jsonl"),
                secondSessionId,
                DateTimeOffset.UtcNow.AddMinutes(-1));
            await VerifyCliSharesRuntimeInfrastructureAsync(
                cliPath,
                root,
                dataDirectory,
                sessionsRoot);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
        }
    }

    private static async Task VerifyCliSharesRuntimeInfrastructureAsync(
        string cliPath,
        string root,
        string dataDirectory,
        string sessionsRoot)
    {
        var endpointPath = Path.Combine(root, "endpoint.txt");
        using var process = CreateCliProcess(cliPath, root);
        foreach (var argument in new[]
                 {
                     "--data-dir", dataDirectory,
                     "--sessions-root", sessionsRoot,
                     "--endpoint-file", endpointPath,
                     "--duration", "6",
                     "--warm", "1",
                     "--cold-delay", "0"
                 })
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Expect(process.Start(), "The CLI runtime process did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await WaitForConditionAsync(
                () => File.Exists(endpointPath),
                TimeSpan.FromSeconds(5),
                "The CLI runtime did not publish its dashboard endpoint.");
            var dashboardUri = new Uri(await File.ReadAllTextAsync(endpointPath));
            var accessToken = dashboardUri.Fragment.TrimStart('#')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(static part => part.Split('=', 2))
                .Where(static pair => pair.Length == 2)
                .First(static pair => string.Equals(
                    pair[0],
                    "token",
                    StringComparison.OrdinalIgnoreCase))[1];
            var baseUri = new Uri(dashboardUri.GetLeftPart(UriPartial.Authority) + "/");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

            using (var purge = new HttpRequestMessage(
                       HttpMethod.Post,
                       new Uri(baseUri, "api/v1/content/purge")))
            {
                purge.Headers.Add("X-TokenScope-Token", accessToken);
                purge.Content = new StringContent(
                    "{\"confirmation\":\"DELETE CONTENT\"}",
                    Encoding.UTF8,
                    "application/json");
                using var purgeResponse = await client.SendAsync(purge);
                Expect(
                    purgeResponse.StatusCode == HttpStatusCode.OK,
                    "The isolated CLI maintenance probe failed.");
            }

            var observedSharedInfrastructure = false;
            for (var attempt = 0; attempt < 50 && !observedSharedInfrastructure; attempt++)
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    new Uri(baseUri, "api/v1/runtime/metrics"));
                request.Headers.Add("X-TokenScope-Token", accessToken);
                using var response = await client.SendAsync(request);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    using var document = JsonDocument.Parse(
                        await response.Content.ReadAsStringAsync());
                    var operations = document.RootElement
                        .GetProperty("operations")
                        .EnumerateArray()
                        .Select(static item => item.GetProperty("operation").GetString())
                        .Where(static value => value is not null)
                        .ToHashSet(StringComparer.Ordinal);
                    observedSharedInfrastructure =
                        operations.Contains("maintenance.collector.cold_index.run")
                        && operations.Contains("maintenance.content.purge.run")
                        && operations.Contains("collector.cold_index.file");
                }

                if (!observedSharedInfrastructure)
                {
                    await Task.Delay(50);
                }
            }

            Expect(
                observedSharedInfrastructure,
                "CLI collector and dashboard maintenance did not publish into one shared runtime snapshot.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Expect(
                process.ExitCode == 0
                && stdout.Contains("host_started", StringComparison.Ordinal)
                && stdout.Contains("host_stopped", StringComparison.Ordinal),
                $"The CLI runtime did not stop cleanly: {stderr}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task<CliResult> RunCliAsync(
        string cliPath,
        string root,
        IReadOnlyList<string> arguments)
    {
        using var process = CreateCliProcess(cliPath, root);
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Expect(process.Start(), "The CLI validation process did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException(
                "The fingerprint CLI did not exit within its bounded validation window.");
        }

        return new CliResult(
            process.ExitCode,
            await stdoutTask,
            await stderrTask);
    }

    private static Process CreateCliProcess(string cliPath, string root)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add(cliPath);
        process.StartInfo.Environment["CODEX_HOME"] = Path.Combine(root, "codex-home");
        return process;
    }

    private static string FindCliPath()
    {
        var repositoryRoot = FindRepositoryRoot();
        var configuration = new DirectoryInfo(
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
            .Parent?.Name
            ?? throw new InvalidOperationException(
                "Could not determine the reliability build configuration.");
        var cliPath = Path.Combine(
            repositoryRoot,
            "src",
            "TokenScope.Cli",
            "bin",
            configuration,
            "net8.0",
            "TokenScope.Cli.dll");
        Expect(File.Exists(cliPath), $"The CLI build output is missing: {cliPath}");
        return cliPath;
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory);
             current is not null;
             current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "TokenScope.sln")))
            {
                return current.FullName;
            }
        }

        throw new InvalidOperationException(
            "Could not locate TokenScope.sln from the reliability output.");
    }

    private static async Task WriteSessionFixtureAsync(
        string path,
        string sessionId,
        DateTimeOffset timestamp)
    {
        var line = JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    cwd = @"C:\fixture",
                    originator = "codex_cli_rs",
                    cli_version = "fixture",
                    source = "cli"
                }
            });
        await File.WriteAllTextAsync(
            path,
            line + Environment.NewLine,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetLastWriteTimeUtc(path, timestamp.UtcDateTime);
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream))
            .ToLowerInvariant();
    }

    private static async Task WaitForConditionAsync(
        Func<bool> condition,
        TimeSpan timeout,
        string message)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException(message);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record CliResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);
}
