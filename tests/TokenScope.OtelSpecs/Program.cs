using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

if (args is ["--hold-probe-pipes"])
{
    await Task.Delay(TimeSpan.FromSeconds(30));
    return 0;
}

if (args is ["--version"]
    && string.Equals(
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX"),
        "1",
        StringComparison.Ordinal))
{
    if (Environment.GetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX_EXECUTION_MARKER") is { Length: > 0 }
        executionMarker)
    {
        await File.AppendAllTextAsync(
            executionMarker,
            (Environment.ProcessPath ?? "unknown") + Environment.NewLine,
            Encoding.UTF8);
    }

    if (string.Equals(
            Environment.GetEnvironmentVariable(
                "TOKENSCOPE_TEST_FAKE_CODEX_HOLD_PIPES"),
            "1",
            StringComparison.Ordinal)
        && Environment.GetEnvironmentVariable(
            "TOKENSCOPE_TEST_PROBE_HELPER") is { Length: > 0 } helperPath)
    {
        var helperStart = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        helperStart.ArgumentList.Add("--hold-probe-pipes");
        using var helperProcess = Process.Start(helperStart);
        if (helperProcess is not null
            && Environment.GetEnvironmentVariable(
                "TOKENSCOPE_TEST_PROBE_HELPER_PID_FILE") is { Length: > 0 } pidFile)
        {
            // Record the assigned child PID before this short-lived fake CLI
            // exits. Having the helper record itself races the 250 ms hard
            // deadline on cold Windows apphost startup and can make a correct
            // kill-on-close job look unverified.
            File.AppendAllText(
                pidFile,
                helperProcess.Id + Environment.NewLine,
                Encoding.UTF8);
        }
    }

    var markerPath = Path.Combine(AppContext.BaseDirectory, "fake-codex-version.txt");
    var fakeVersion = File.Exists(markerPath)
        ? File.ReadAllText(markerPath, Encoding.UTF8).Trim()
        : "0.0.0-test";
    Console.WriteLine("codex-cli " + fakeVersion);
    return 0;
}

if (args is ["app-server", "--stdio"]
    && string.Equals(
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX"),
        "1",
        StringComparison.Ordinal))
{
    return await RunFakeAppServerAsync();
}

const string BodySecret = "SECRET-PROMPT-AND-TOOL-OUTPUT-DO-NOT-PERSIST-8675309";
const string HeaderSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

var allSpecs = new List<(string Name, Func<Task> Run)>
{
    ("official Codex OTLP fields normalize without private content", OfficialPayloadIsPrivateAsync),
    ("OTLP retries deduplicate and independent summary counts transports", DeduplicatesAndSummarizesAsync),
    ("receiver fails closed on media structure record and body limits", ReceiverFailsClosedAsync),
    ("schema v1 migrates idempotently through v12 while retaining OTel", SchemaMigratesToVersionSixAsync),
    ("config snippet is local explicit and side-effect free", ConfigSnippetIsSafe),
    ("config manager previews backs up validates conflicts and rolls back", ConfigManagerIsTransactionalAsync),
    ("secret store creates one stable restricted value atomically", SecretStoreIsStableAsync),
    ("CLI resolver skips WindowsApps prioritizes explicit path and follows updates", CliResolverIsUpdateAdaptiveAsync),
    ("CLI resolver requires explicit opt-in before probing PATH", CliResolverPathDiscoveryIsOptInAsync),
    ("CLI resolver counts skipped Codex processes for restart lifecycle", CliResolverCountsSkippedProcessLifecycleAsync),
    ("CLI resolver probe deadline includes inherited output drains", CliResolverProbeDeadlineIsHardAsync),
    ("app-server account scope is normalized hashed and fail closed", AppServerAccountScopeIsPrivateAndFailClosedAsync),
    ("app-server quota batches account scope and rate limits once", AppServerQuotaBatchIsSingleProcessAndDegradableAsync),
    ("app-server reuses only a verified version and still reads every quota", AppServerConfirmsVersionWithoutSkippingQuotaAsync),
    ("app-server one-shot gate timeout and exit are bounded", AppServerOneShotLifecycleIsBoundedAsync),
    ("installed Windows Codex CLI resolves outside WindowsApps when present", InstalledCliResolvesSafelyAsync),
    ("configuration diagnostics are comment aware secret free and restart explicit", ConfigurationDiagnosticsAreSafeAsync),
    ("loopback host enforces route auth media size and port isolation", HttpHostIsStrictAsync),
    ("runtime degrades safely when its fixed port is unavailable", RuntimeDegradesSafelyAsync),
    ("runtime supervisor retries port and secret failures until recovery", RuntimeSupervisorRecoversAsync),
    ("runtime health accepts startup phase but degrades true faults and cleanly recovers", RuntimeBatchHealthIsTruthfulAsync),
    ("default runtime summary is a cached explicit recent 24 hour window", RuntimeSummaryIsRecentAndCachedAsync),
    ("raw OTel retention prunes by age then deterministic row cap", RetentionPrunesAgeAndRowCapAsync),
    ("runtime retention lifecycle starts cancels and waits independently", RuntimeRetentionLifecycleIsBoundedAsync),
    ("runtime startup defers historical reads and retention writes", RuntimeStartupDefersHistoricalMaintenanceAsync),
    ("large OTel batch and JSONL token writes share SQLite without loss", LargeBatchDoesNotStarveJsonlWritesAsync),
    ("dashboard exposes authenticated OTel status and explicit config", DashboardOtelApiIsExplicitAsync),
    ("dashboard refuses config while same-port OTel runtime is degraded", DashboardRejectsDegradedOtelConfigAsync),
    ("universal OTLP GenAI gateway supports multi-harness traces logs metrics safely", UniversalGenAiOtlpSpecs.RunAllAsync)
};

// Apply --part=k/n after matching spec names.
if (!SpecSelection.TrySelect(allSpecs, args, "TokenScope.Otel", out var specs))
{
    return 2;
}

var failures = new List<string>();
foreach (var spec in specs)
{
    try
    {
        await spec.Run();
        Console.WriteLine($"PASS {spec.Name}");
    }
    catch (Exception exception)
    {
        failures.Add(spec.Name + ": " + exception.Message);
        Console.WriteLine($"FAIL {spec.Name}");
        Console.WriteLine(exception);
    }
}

Console.WriteLine($"RESULT total={specs.Count} passed={specs.Count - failures.Count} failed={failures.Count}");
return failures.Count == 0 ? 0 : 1;

static async Task<int> RunFakeAppServerAsync()
{
    var logPath = Environment.GetEnvironmentVariable(
        "TOKENSCOPE_TEST_APP_SERVER_LOG");
    if (!string.IsNullOrWhiteSpace(logPath))
    {
        await File.AppendAllTextAsync(
            logPath,
            $"start|{Environment.ProcessId}|{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    if (string.Equals(
            Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_APP_SERVER_HANG"),
            "1",
            StringComparison.Ordinal))
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        return 0;
    }

    var delayMilliseconds = int.TryParse(
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_APP_SERVER_DELAY_MS"),
        out var parsedDelay)
        ? Math.Clamp(parsedDelay, 0, 5_000)
        : 0;
    while (await Console.In.ReadLineAsync() is { } line)
    {
        using var request = JsonDocument.Parse(line);
        var root = request.RootElement;
        if (!root.TryGetProperty("id", out var id)
            || !root.TryGetProperty("method", out var methodElement)
            || methodElement.ValueKind != JsonValueKind.String)
        {
            continue;
        }

        var idText = id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : id.GetRawText();
        var method = methodElement.GetString();
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            var requestDetail = method switch
            {
                "initialize" => ReadBooleanRequestDetail(
                    root,
                    "capabilities",
                    "experimentalApi"),
                "account/read" => ReadBooleanRequestDetail(
                    root,
                    null,
                    "refreshToken"),
                _ => "none"
            };
            await File.AppendAllTextAsync(
                logPath,
                $"request|{Environment.ProcessId}|{method}|{requestDetail}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        object result;
        if (string.Equals(method, "initialize", StringComparison.Ordinal))
        {
            result = new { };
        }
        else if (string.Equals(method, "account/read", StringComparison.Ordinal))
        {
            var accountReadMode = Environment.GetEnvironmentVariable(
                "TOKENSCOPE_TEST_ACCOUNT_READ_MODE");
            if (string.Equals(
                    accountReadMode,
                    "rpc_error",
                    StringComparison.Ordinal))
            {
                await Console.Out.WriteLineAsync(
                    JsonSerializer.Serialize(
                        new
                        {
                            id = idText,
                            error = new { code = -32601, message = "not found" }
                        }));
                await Console.Out.FlushAsync();
                continue;
            }

            if (string.Equals(
                    accountReadMode,
                    "hang",
                    StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                return 0;
            }

            result = new
            {
                account = new
                {
                    type = "chatgpt",
                    email = " Test.User@Example.COM ",
                    planType = "test"
                }
            };
        }
        else if (string.Equals(
                     method,
                     "account/rateLimits/read",
                     StringComparison.Ordinal))
        {
            await Task.Delay(delayMilliseconds);
            result = new
            {
                rateLimits = new
                {
                    planType = "test",
                    primary = new
                    {
                        usedPercent = 25d,
                        windowDurationMins = 300,
                        resetsAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
                    }
                }
            };
        }
        else if (string.Equals(
                     method,
                     "account/usage/read",
                     StringComparison.Ordinal))
        {
            await Task.Delay(delayMilliseconds);
            result = new
            {
                summary = new
                {
                    lifetimeTokens = 100L,
                    peakDailyTokens = 50L,
                    longestRunningTurnSec = 10L,
                    currentStreakDays = 1,
                    longestStreakDays = 2
                },
                dailyUsageBuckets = Array.Empty<object>()
            };
        }
        else
        {
            await Console.Out.WriteLineAsync(
                JsonSerializer.Serialize(
                    new
                    {
                        id = idText,
                        error = new { code = -32601, message = "not found" }
                    }));
            await Console.Out.FlushAsync();
            continue;
        }

        await Console.Out.WriteLineAsync(
            JsonSerializer.Serialize(new { id = idText, result }));
        await Console.Out.FlushAsync();
    }

    return 0;
}

static string ReadBooleanRequestDetail(
    JsonElement request,
    string? nestedObjectName,
    string propertyName)
{
    if (!request.TryGetProperty("params", out var parameters)
        || parameters.ValueKind != JsonValueKind.Object)
    {
        return "missing";
    }

    var owner = parameters;
    if (nestedObjectName is not null
        && (!parameters.TryGetProperty(nestedObjectName, out owner)
            || owner.ValueKind != JsonValueKind.Object))
    {
        return "missing";
    }

    return owner.TryGetProperty(propertyName, out var value)
           && value.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? propertyName + "=" + value.GetBoolean().ToString().ToLowerInvariant()
        : "missing";
}

static async Task OfficialPayloadIsPrivateAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var receiver = new CodexOtelReceiver(repository);
            var payload = CreateOfficialPayload();
            await using var body = new MemoryStream(payload, writable: false);
            var result = await receiver.ReceiveJsonAsync(
                body,
                payload.Length,
                "application/json; charset=utf-8",
                null);

            Expect(result.Accepted, "The official payload was rejected.");
            Expect(result.NormalizedEvents == 8 && result.InsertedEvents == 8,
                "Not all official records were normalized.");
            Expect(result.UnknownRecords == 0 && result.MalformedRecords == 0,
                "The official payload produced compatibility errors.");
            Expect(await repository.CountAsync("otel_events") == 8, "Wrong OTel event count.");

            var serializedResult = JsonSerializer.Serialize(result);
            Expect(!serializedResult.Contains(BodySecret, StringComparison.Ordinal),
                "Receiver result leaked private content.");

            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var fileBytes = await File.ReadAllBytesAsync(file);
                var fileText = Encoding.UTF8.GetString(fileBytes);
                Expect(!fileText.Contains(BodySecret, StringComparison.Ordinal),
                    $"Private prompt/tool content was persisted in {Path.GetFileName(file)}.");
            }
        });
}

static async Task DeduplicatesAndSummarizesAsync()
{
    await WithRepositoryAsync(
        async (repository, _) =>
        {
            var receiver = new CodexOtelReceiver(repository);
            var payload = CreateOfficialPayload();
            var first = await ReceiveAsync(receiver, payload);
            var second = await ReceiveAsync(receiver, payload);

            Expect(first.InsertedEvents == 8, "The first batch did not insert every event.");
            Expect(second.InsertedEvents == 0 && second.DuplicateEvents == 8,
                "The retry was not fully deduplicated.");
            Expect(receiver.LastResult == second, "Last-batch diagnostics were not updated.");

            var summary = await repository.GetCodexOtelSummaryAsync();
            Expect(summary.EventCount == 8 && summary.ConversationCount == 1,
                "The OTel summary double-counted a retried batch.");
            Expect(summary.ApiRequestCount == 1 && summary.SuccessfulApiRequestCount == 1,
                "API request metadata was not summarized.");
            Expect(summary.SseEventCount == 1, "SSE events were not summarized.");
            Expect(
                summary.WebsocketRequestCount == 1
                && summary.SuccessfulWebsocketRequestCount == 1
                && summary.WebsocketEventCount == 1,
                "WebSocket events were not summarized.");
            Expect(summary.ToolResultCount == 1 && summary.SuccessfulToolResultCount == 1,
                "Tool success metadata was not summarized.");
            Expect(
                summary.Usage.InputTokens == 130
                && summary.Usage.CachedInputTokens == 55
                && summary.Usage.CacheWriteInputTokens == 5
                && summary.Usage.OutputTokens == 32
                && summary.Usage.ReasoningOutputTokens == 12
                && summary.Usage.ReportedTotalTokens == 162,
                "response.completed usage was mapped incorrectly.");
            Expect(await repository.CountAsync("sessions") == 0, "OTel incorrectly mutated JSONL sessions.");
            Expect(await repository.CountAsync("token_samples") == 0,
                "OTel incorrectly mutated authoritative JSONL token samples.");

            var future = await repository.GetCodexOtelSummaryAsync(DateTimeOffset.UtcNow.AddDays(1));
            Expect(future.EventCount == 0, "The OTel time bound was ignored.");
        });
}

static async Task ReceiverFailsClosedAsync()
{
    await WithRepositoryAsync(
        async (repository, _) =>
        {
            var boundedOptions = new CodexOtelReceiverOptions
            {
                MaximumRequestBodyBytes = 4096,
                MaximumRecordsPerRequest = 1,
                MaximumAttributesPerRecord = 32
            };
            var receiver = new CodexOtelReceiver(repository, boundedOptions);
            var unknown = CreatePayload(
                CreateRecord(
                    "codex.future_event",
                    0,
                    ("future.private", Scalar(BodySecret))));
            var unknownResult = await ReceiveAsync(receiver, unknown);
            Expect(unknownResult.Accepted && unknownResult.UnknownRecords == 1,
                "A future event was not safely ignored.");

            var malformedUsage = CreatePayload(
                CreateRecord(
                    "codex.sse_event",
                    0,
                    ("event.kind", Scalar("response.completed")),
                    ("input_token_count", ScalarInt(100)),
                    ("cached_token_count", ScalarInt(10)),
                    ("output_token_count", ScalarInt(20)),
                    ("reasoning_token_count", ScalarInt(5)),
                    ("tool_token_count", ScalarInt(2))));
            var malformedResult = await ReceiveAsync(receiver, malformedUsage);
            Expect(
                malformedResult.Accepted
                && malformedResult.MalformedRecords == 1
                && malformedResult.InsertedEvents == 0,
                "An invalid token record was not failed closed.");

            var twoRecords = CreatePayload(
                CreateRecord("codex.api_request", 0, ("duration_ms", Scalar("1"))),
                CreateRecord("codex.api_request", 1, ("duration_ms", Scalar("2"))));
            var recordLimit = await ReceiveAsync(receiver, twoRecords);
            Expect(!recordLimit.Accepted && recordLimit.ErrorCode == "record_limit_exceeded",
                "The per-request record cap was not enforced.");

            var snakeCase = Encoding.UTF8.GetBytes("""{"resource_logs":[]}""");
            var structure = await ReceiveAsync(receiver, snakeCase);
            Expect(!structure.Accepted && structure.ErrorCode == "unsupported_otlp_structure",
                "A non-OTLP JSON structure was accepted.");

            await using var noRead = new ThrowingReadStream();
            var advertisedOversize = await receiver.ReceiveJsonAsync(
                noRead,
                4097,
                "application/json",
                null);
            Expect(
                !advertisedOversize.Accepted
                && advertisedOversize.ErrorCode == "body_limit_exceeded"
                && !noRead.WasRead,
                "An oversized advertised body was read.");

            var actualOversize = await ReceiveAsync(receiver, new byte[4097]);
            Expect(!actualOversize.Accepted && actualOversize.ErrorCode == "body_limit_exceeded",
                "A chunked oversized body was not bounded.");

            var valid = CreatePayload(CreateRecord("codex.api_request", 0));
            await using var wrongTypeBody = new MemoryStream(valid, writable: false);
            var wrongType = await receiver.ReceiveJsonAsync(
                wrongTypeBody,
                valid.Length,
                "text/plain",
                null);
            Expect(!wrongType.Accepted && wrongType.ErrorCode == "unsupported_content_type",
                "A non-JSON media type was accepted.");

            await using var encodedBody = new MemoryStream(valid, writable: false);
            var encoded = await receiver.ReceiveJsonAsync(
                encodedBody,
                valid.Length,
                "application/json",
                "gzip");
            Expect(!encoded.Accepted && encoded.ErrorCode == "unsupported_content_encoding",
                "A compressed payload bypassed the hard decoded-size policy.");
            Expect(await repository.CountAsync("otel_events") == 0,
                "Rejected/degraded fixtures persisted an event.");
        });
}

static async Task SchemaMigratesToVersionSixAsync()
{
    var directory = CreateTemporaryDirectory();
    var databasePath = Path.Combine(directory, "migration.db");
    try
    {
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE legacy_marker (value TEXT);
                PRAGMA user_version = 1;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.InitializeAsync();
        await using var verified = new SqliteConnection($"Data Source={databasePath}");
        await verified.OpenAsync();
        await using var versionCommand = verified.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        Expect(Convert.ToInt32(await versionCommand.ExecuteScalarAsync()) == 12,
            "Schema version was not upgraded to 12.");
        await using var tableCommand = verified.CreateCommand();
        tableCommand.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='otel_events';";
        Expect(Convert.ToInt32(await tableCommand.ExecuteScalarAsync()) == 1,
            "The OTel table was not created by migration.");
        await using var indexCommand = verified.CreateCommand();
        indexCommand.CommandText =
            """
            SELECT COUNT(*)
            FROM sqlite_master
            WHERE type = 'index'
              AND name = 'ix_otel_events_retention';
            """;
        Expect(Convert.ToInt32(await indexCommand.ExecuteScalarAsync()) == 1,
            "The additive OTel retention index was not created.");
        await using var sidecarCommand = verified.CreateCommand();
        sidecarCommand.CommandText =
            """
            SELECT COUNT(*)
            FROM sqlite_master
            WHERE type = 'table'
              AND name IN ('quota_sample_admissions', 'metering_anomalies');
            """;
        Expect(Convert.ToInt32(await sidecarCommand.ExecuteScalarAsync()) == 2,
            "The schema-12 metering sidecars were not created.");
        await using var epochCommand = verified.CreateCommand();
        epochCommand.CommandText =
            """
            SELECT COUNT(*)
            FROM accounting_quality_epochs
            WHERE epoch = 2
              AND activated_at IS NULL;
            """;
        Expect(Convert.ToInt32(await epochCommand.ExecuteScalarAsync()) == 1,
            "Schema 12 incorrectly activated canonical quality epoch 2.");
        await using var legacyCommand = verified.CreateCommand();
        legacyCommand.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='legacy_marker';";
        Expect(Convert.ToInt32(await legacyCommand.ExecuteScalarAsync()) == 1,
            "The additive migration removed a legacy table.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        DeleteTemporaryDirectory(directory);
    }
}

static Task ConfigSnippetIsSafe()
{
    var before = Directory.GetFiles(Directory.GetCurrentDirectory());
    var snippet = CodexOtelConfigSnippet.Create(
        new Uri("http://127.0.0.1:4318/v1/logs"),
        HeaderSecret);
    var after = Directory.GetFiles(Directory.GetCurrentDirectory());
    Expect(snippet.Contains("[otel]", StringComparison.Ordinal), "Missing [otel] table.");
    Expect(snippet.Contains("log_user_prompt = false", StringComparison.Ordinal),
        "Prompt logging was not explicitly disabled.");
    Expect(snippet.Contains("protocol = \"json\"", StringComparison.Ordinal),
        "The JSON OTLP protocol was not selected.");
    Expect(snippet.Contains("authorization = \"Bearer " + HeaderSecret + "\"", StringComparison.Ordinal),
        "The Authorization header was not generated.");
    Expect(before.SequenceEqual(after, StringComparer.OrdinalIgnoreCase),
        "The pure config helper wrote a file.");
    ExpectThrows<ArgumentException>(
        () => CodexOtelConfigSnippet.Create(
            new Uri("https://collector.example/v1/logs"),
            HeaderSecret));
    ExpectThrows<ArgumentException>(
        () => CodexOtelConfigSnippet.Create(
            new Uri("http://127.0.0.1:4318/v1/logs?secret=query"),
            HeaderSecret));
    ExpectThrows<ArgumentException>(() => CodexOtelConfigSnippet.Create(4318, "too-short"));
    return Task.CompletedTask;
}

static async Task ConfigManagerIsTransactionalAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var configPath = Path.Combine(directory, "config.toml");
        var original =
            "model = \"gpt-5.6\"\r\n"
            + "\r\n"
            + "[features]\r\n"
            + "shell_tool = true\r\n"
            + "\r\n"
            + "[otel]\r\n"
            + "log_user_prompt = true\r\n"
            + "[otel.exporter.\"otlp-http\"]\r\n"
            + "endpoint = \"http://127.0.0.1:9999/v1/logs\"\r\n"
            + "protocol = \"protobuf\"\r\n"
            + "[otel.exporter.\"otlp-http\".headers]\r\n"
            + "authorization = \"Bearer old-value\"\r\n"
            + "\r\n"
            + "[projects.demo]\r\n"
            + "trust_level = \"trusted\"\r\n";
        await File.WriteAllTextAsync(
            configPath,
            original,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var originalBytes = await File.ReadAllBytesAsync(configPath);
        var manager = new CodexOtelConfigurationManager(directory);
        var snippet = CodexOtelConfigSnippet.Create(4318, HeaderSecret);

        var userOwnedPreview = await manager.PreviewAsync(4318, snippet);
        Expect(
            userOwnedPreview.State == "blocked"
            && !userOwnedPreview.HasChanges
            && userOwnedPreview.ConfigExists
            && userOwnedPreview.IssueCodes.Contains(
                "otel_user_owned_configuration")
            && userOwnedPreview.Diff.Length == 0,
            "A user-owned OTel family was offered for automatic replacement.");
        Expect(
            (await File.ReadAllBytesAsync(configPath)).SequenceEqual(originalBytes),
            "Preview mutated a user-owned config.toml.");
        var blockedApply = await manager.ApplyAsync(
            4318,
            snippet,
            userOwnedPreview.OriginalSha256,
            confirmed: true);
        Expect(
            blockedApply.State == "blocked"
            && blockedApply.BackupPath is null
            && blockedApply.Message.Contains("user-owned", StringComparison.Ordinal)
            && (await File.ReadAllBytesAsync(configPath)).SequenceEqual(originalBytes),
            "Applying a blocked preview changed or backed up user-owned configuration.");

        var baseConfiguration =
            "model = \"gpt-5.6\"\r\n"
            + "\r\n"
            + "[features]\r\n"
            + "shell_tool = true\r\n"
            + "\r\n"
            + "[projects.demo]\r\n"
            + "trust_level = \"trusted\"\r\n";
        await File.WriteAllTextAsync(
            configPath,
            baseConfiguration,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var baseBytes = await File.ReadAllBytesAsync(configPath);
        var preview = await manager.PreviewAsync(4318, snippet);
        Expect(
            preview.State == "ready"
            && preview.HasChanges
            && preview.ConfigExists
            && preview.OriginalSha256.Length == 64
            && preview.ProposedSha256.Length == 64
            && preview.OriginalSha256 != preview.ProposedSha256,
            "The configuration manager did not produce a guarded preview for an unowned slot.");
        Expect(
            preview.Diff.Contains("+[otel]", StringComparison.Ordinal)
            && preview.Diff.Contains("Bearer ***", StringComparison.Ordinal)
            && !preview.Diff.Contains(HeaderSecret, StringComparison.Ordinal),
            "The configuration diff was incomplete or exposed its bearer secret.");

        await ExpectThrowsAsync<ArgumentException>(
            () => manager.ApplyAsync(
                4318,
                snippet,
                preview.OriginalSha256,
                confirmed: false));
        var conflict = await manager.ApplyAsync(
            4318,
            snippet,
            new string('A', 64),
            confirmed: true);
        Expect(
            conflict.State == "conflict"
            && (await File.ReadAllBytesAsync(configPath)).SequenceEqual(baseBytes),
            "A stale preview hash was allowed to overwrite config.toml.");

        var applied = await manager.ApplyAsync(
            4318,
            snippet,
            preview.OriginalSha256,
            confirmed: true);
        Expect(
            applied.State == "applied"
            && applied.RestartRequired
            && applied.BackupPath is not null
            && File.Exists(applied.BackupPath)
            && applied.CurrentSha256 == preview.ProposedSha256,
            "The guarded configuration apply did not create a usable backup.");
        var configured = await File.ReadAllTextAsync(configPath, Encoding.UTF8);
        Expect(
            configured.Contains("model = \"gpt-5.6\"", StringComparison.Ordinal)
            && configured.Contains("[features]", StringComparison.Ordinal)
            && configured.Contains("[projects.demo]", StringComparison.Ordinal)
            && configured.Contains(
                "# BEGIN TokenScope managed Codex OpenTelemetry",
                StringComparison.Ordinal)
            && configured.Contains("Bearer " + HeaderSecret, StringComparison.Ordinal)
            && configured.Split("[otel]", StringSplitOptions.None).Length == 2,
            "The managed OTel block lost unrelated settings or duplicated OTel data.");
        var appliedDiagnostic = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            null,
            new CodexCliResolution(
                "ready",
                "codex.exe",
                "test",
                "config-manager-spec",
                0,
                null,
                DateTimeOffset.UtcNow,
                []));
        Expect(
            appliedDiagnostic.OtelTableCount == 1
            && appliedDiagnostic.EndpointState == "matches"
            && appliedDiagnostic.ProtocolState == "json"
            && appliedDiagnostic.AuthorizationState == "bearer"
            && appliedDiagnostic.LogUserPromptState == "false",
            "The applied configuration did not pass the production inspector.");

        var unchanged = await manager.PreviewAsync(4318, snippet);
        Expect(
            unchanged.State == "unchanged"
            && !unchanged.HasChanges
            && unchanged.OriginalSha256 == applied.CurrentSha256,
            "An idempotent preview proposed configuration churn.");

        var managedBytes = await File.ReadAllBytesAsync(configPath);
        var updatedSnippet = CodexOtelConfigSnippet.Create(4319, HeaderSecret);
        var managedUpdatePreview = await manager.PreviewAsync(
            4319,
            updatedSnippet);
        Expect(
            managedUpdatePreview.State == "ready"
            && managedUpdatePreview.HasChanges
            && managedUpdatePreview.IssueCodes.Count == 0,
            "A TokenScope-owned OTel block could not be updated.");
        var managedUpdate = await manager.ApplyAsync(
            4319,
            updatedSnippet,
            managedUpdatePreview.OriginalSha256,
            confirmed: true);
        Expect(
            managedUpdate.State == "applied"
            && managedUpdate.BackupPath is not null
            && (await File.ReadAllTextAsync(configPath, Encoding.UTF8))
                .Contains("127.0.0.1:4319", StringComparison.Ordinal),
            "Updating the TokenScope-owned block did not apply the new endpoint.");
        var managedRollback = await manager.RollbackAsync(
            managedUpdate.BackupPath!,
            managedUpdate.CurrentSha256,
            confirmed: true);
        Expect(
            managedRollback.State == "rolled_back"
            && (await File.ReadAllBytesAsync(configPath)).SequenceEqual(managedBytes),
            "The managed-block update rollback did not restore its prior state.");

        var rolledBack = await manager.RollbackAsync(
            applied.BackupPath!,
            managedRollback.CurrentSha256,
            confirmed: true);
        Expect(
            rolledBack.State == "rolled_back"
            && rolledBack.RestartRequired
            && (await File.ReadAllBytesAsync(configPath)).SequenceEqual(baseBytes),
            "Rollback did not restore the byte-identical original configuration.");

        await File.WriteAllTextAsync(
            configPath,
            "# BEGIN TokenScope managed Codex OpenTelemetry\n[otel]\n");
        var unterminated = await manager.PreviewAsync(4318, snippet);
        Expect(
            unterminated.State == "blocked"
            && unterminated.IssueCodes.Contains(
                "tokenscope_managed_block_unterminated"),
            "An unterminated managed block was not rejected.");

        await File.WriteAllTextAsync(
            configPath,
            "otel = { log_user_prompt = false }\n");
        var topLevel = await manager.PreviewAsync(4318, snippet);
        Expect(
            topLevel.State == "blocked"
            && topLevel.IssueCodes.Contains(
                "otel_top_level_assignment_unsupported"),
            "An unsafe top-level OTel assignment was overwritten.");
    }
    finally
    {
        DeleteTemporaryDirectory(directory);
    }
}

static async Task SecretStoreIsStableAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var path = Path.Combine(directory, "otel-secret.txt");
        var first = await CodexOtelSecretStore.LoadOrCreateAsync(path);
        var second = await CodexOtelSecretStore.LoadOrCreateAsync(path);
        Expect(first == second, "The persisted OTLP secret changed.");
        Expect(first.Length == 64 && first.All(Uri.IsHexDigit),
            "The generated secret was not 32 random bytes in hex.");
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = FileSystemAclExtensions.GetAccessControl(
                new FileInfo(path),
                AccessControlSections.Owner | AccessControlSections.Access);
            var owner =
                security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            Expect(
                identity.User is not null
                && owner is not null
                && identity.User.Equals(owner),
                "The Windows OTLP secret is not owned by the current user.");
            Expect(
                security.AreAccessRulesProtected,
                "The Windows OTLP secret ACL still inherits access rules.");
        }

        var racedPath = Path.Combine(directory, "otel-raced-secret.txt");
        var raced = await Task.WhenAll(
            Enumerable.Range(0, 8)
                .Select(_ => CodexOtelSecretStore.LoadOrCreateAsync(racedPath)));
        Expect(raced.Distinct(StringComparer.Ordinal).Count() == 1,
            "Concurrent atomic creation returned different secrets.");

        await File.WriteAllTextAsync(path, "invalid\n", Encoding.ASCII);
        await ExpectThrowsAsync<InvalidDataException>(
            () => CodexOtelSecretStore.LoadOrCreateAsync(path));
    }
    finally
    {
        DeleteTemporaryDirectory(directory);
    }
}

static async Task CliResolverIsUpdateAdaptiveAsync()
{
    var directory = CreateTemporaryDirectory();
    var originalFakeFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX");
    try
    {
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX", "1");
        var localAppData = Path.Combine(directory, "local-app-data");
        var binRoot = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        var firstPath = CopyFakeCodex(
            Path.Combine(binRoot, "hash-a"),
            "1.2.3-test",
            DateTimeOffset.UtcNow.AddMinutes(-2));
        var resolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                LocalApplicationDataDirectory = localAppData,
                PathEnvironment = string.Empty,
                DiscoverRunningProcesses = false,
                ProbeTimeout = TimeSpan.FromSeconds(3),
                SuccessfulProbeCacheDuration = TimeSpan.FromHours(1)
            });

        var first = await resolver.ResolveAsync();
        Expect(
            first.State == "ready"
            && first.ExecutablePath == firstPath
            && first.Version == "1.2.3-test"
            && first.DiscoverySource == "local_install",
            "The initial LocalAppData Codex CLI was not resolved.");

        var secondPath = CopyFakeCodex(
            Path.Combine(binRoot, "hash-b"),
            "2.0.0-alpha.1",
            DateTimeOffset.UtcNow);
        var second = await resolver.ResolveAsync();
        Expect(
            second.ExecutablePath == secondPath
            && second.Version == "2.0.0-alpha.1",
            "The cached resolver did not follow a newer Codex installation.");

        var explicitPath = CopyFakeCodex(
            Path.Combine(directory, "explicit"),
            "9.1.0-explicit",
            DateTimeOffset.UtcNow.AddMinutes(-5));
        var explicitResolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = explicitPath,
                LocalApplicationDataDirectory = localAppData,
                PathEnvironment = string.Empty,
                DiscoverRunningProcesses = false
            });
        var explicitResult = await explicitResolver.ResolveAsync();
        Expect(
            explicitResult.ExecutablePath == explicitPath
            && explicitResult.Version == "9.1.0-explicit"
            && explicitResult.DiscoverySource == "explicit_fallback",
            "An explicit accessible CLI path did not take precedence.");

        var windowsAppsPath = CopyFakeCodex(
            Path.Combine(directory, "WindowsApps", "RestrictedPackage"),
            "99.0.0-should-not-run",
            DateTimeOffset.UtcNow.AddMinutes(1));
        var windowsAppsResolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = windowsAppsPath,
                LocalApplicationDataDirectory = Path.Combine(directory, "empty"),
                PathEnvironment = string.Empty,
                DiscoverRunningProcesses = false
            });
        var skipped = await windowsAppsResolver.ResolveAsync();
        Expect(
            skipped.State == "unavailable"
            && skipped.ExecutablePath is null
            && skipped.FailureCodes.Contains("windowsapps_candidate_skipped"),
            "The resolver attempted to use a WindowsApps CLI.");

    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX",
            originalFakeFlag);
        DeleteTemporaryDirectory(directory);
    }
}

static async Task CliResolverProbeDeadlineIsHardAsync()
{
    var directory = CreateTemporaryDirectory();
    var originalFakeFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX");
    var originalHoldFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX_HOLD_PIPES");
    var originalHelper =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_PROBE_HELPER");
    var originalHelperPidFile =
        Environment.GetEnvironmentVariable(
            "TOKENSCOPE_TEST_PROBE_HELPER_PID_FILE");
    var helperPidFile = Path.Combine(directory, "probe-helper-pids.txt");
    var probeInvocation = 0;
    var firstHelperProcessId = 0;
    Stopwatch? activeProbeTimer = null;
    TimeSpan? firstProbeReadyAt = null;
    try
    {
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX", "1");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX_HOLD_PIPES",
            "1");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_PROBE_HELPER",
            TestAppHostPath());
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_PROBE_HELPER_PID_FILE",
            helperPidFile);
        var fakePath = CopyFakeCodex(
            Path.Combine(directory, "fake"),
            "1.0.0-holds-pipes",
            DateTimeOffset.UtcNow);
        var resolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = fakePath,
                LocalApplicationDataDirectory = Path.Combine(directory, "empty"),
                PathEnvironment = string.Empty,
                DiscoverRunningProcesses = false,
                ProbeTimeout = TimeSpan.FromMilliseconds(250),
                SuccessfulProbeCacheDuration = TimeSpan.Zero,
                ProbeProcessReadyAsync = async (_, _) =>
                {
                    if (Interlocked.Increment(ref probeInvocation) != 1)
                    {
                        return;
                    }

                    firstHelperProcessId =
                        await WaitForProbeHelperProcessIdAsync(
                            helperPidFile,
                            occurrenceIndex: 0);
                    firstProbeReadyAt = activeProbeTimer?.Elapsed;
                }
            });

        activeProbeTimer = Stopwatch.StartNew();
        var first = await resolver.ResolveAsync();
        activeProbeTimer.Stop();
        Expect(
            first.State == "unavailable"
            && first.FailureCodes.Contains("probe_timeout"),
            "A child process retaining redirected output did not time out.");
        Expect(
            firstProbeReadyAt is not null
            && activeProbeTimer.Elapsed - firstProbeReadyAt.Value
                < TimeSpan.FromSeconds(1.5),
            "The first probe exceeded its hard deadline after the inherited "
            + $"pipe was established: total={activeProbeTimer.Elapsed}, "
            + $"ready={firstProbeReadyAt}.");
        if (OperatingSystem.IsWindows())
        {
            await WaitUntilAsync(
                () => Task.FromResult(
                    !IsProcessAlive(firstHelperProcessId)),
                TimeSpan.FromSeconds(2));
        }

        var secondTimer = Stopwatch.StartNew();
        var second = await resolver.ResolveAsync();
        secondTimer.Stop();
        Expect(
            second.State == "unavailable"
            && second.FailureCodes.Contains("probe_timeout")
            && secondTimer.Elapsed < TimeSpan.FromSeconds(1.5),
            "The timed-out probe retained the resolver gate.");
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX",
            originalFakeFlag);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX_HOLD_PIPES",
            originalHoldFlag);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_PROBE_HELPER",
            originalHelper);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_PROBE_HELPER_PID_FILE",
            originalHelperPidFile);
        foreach (var processId in ReadProbeHelperProcessIds(helperPidFile))
        {
            TryTerminateProcess(processId);
        }

        if (Directory.Exists(directory))
        {
            DeleteTemporaryDirectory(directory);
        }
    }
}

static Task AppServerAccountScopeIsPrivateAndFailClosedAsync()
{
    var decomposed = JsonSerializer.Serialize(
        new
        {
            account = new
            {
                type = "chatgpt",
                email = " Use\u0301r@Example.COM ",
                planType = "pro"
            }
        });
    var composed = JsonSerializer.Serialize(
        new
        {
            account = new
            {
                type = "chatgpt",
                email = "us\u00e9r@example.com",
                planType = "free"
            }
        });
    var different = JsonSerializer.Serialize(
        new
        {
            account = new
            {
                type = "chatgpt",
                email = "different@example.com",
                planType = "pro"
            }
        });

    var first = CodexAppServerQuotaClient.ParseAccountScopeResult(decomposed);
    var second = CodexAppServerQuotaClient.ParseAccountScopeResult(composed);
    var other = CodexAppServerQuotaClient.ParseAccountScopeResult(different);
    Expect(
        first.AccountScopeHash is { Length: 64 }
        && first.AccountScopeHash.All(Uri.IsHexDigit)
        && first.AccountScopeHash == first.AccountScopeHash.ToLowerInvariant()
        && first.AccountScopeHash == second.AccountScopeHash
        && first.AccountScopeHash != other.AccountScopeHash
        && first.AccountScopeProvenance
            == CodexAppServerQuotaClient.AccountScopeProvenanceAccountReadEmailV1
        && first.FailureCode is null,
        "Managed account emails were not normalized into a stable private scope.");

    string[] invalidResults =
    [
        "[]",
        "{",
        "{}",
        "{\"account\":null}",
        "{\"account\":[]}",
        "{\"account\":{\"email\":\"owner@example.com\"}}",
        "{\"account\":{\"type\":7,\"email\":\"owner@example.com\"}}",
        "{\"account\":{\"type\":\"api\",\"email\":\"owner@example.com\"}}",
        "{\"account\":{\"type\":\"chatgpt\",\"email\":null}}",
        "{\"account\":{\"type\":\"chatgpt\",\"email\":7}}",
        "{\"account\":{\"type\":\"chatgpt\",\"email\":\"  \"}}",
        "{\"account\":{\"type\":\"chatgpt\",\"email\":\"not-an-email\"}}"
    ];
    foreach (var invalidJson in invalidResults)
    {
        var invalid = CodexAppServerQuotaClient.ParseAccountScopeResult(
            invalidJson);
        Expect(
            invalid.AccountScopeHash is null
            && invalid.AccountScopeProvenance is null
            && !string.IsNullOrWhiteSpace(invalid.FailureCode),
            "A null, malformed, or non-ChatGPT account invented a scope.");
    }

    var quotaResult = new CodexQuotaFetchResult(
        "ready",
        null,
        Array.Empty<QuotaWindow>(),
        DateTimeOffset.UnixEpoch,
        "test")
    {
        AccountScopeHash = first.AccountScopeHash,
        AccountScopeProvenance = first.AccountScopeProvenance
    };
    var serialized = JsonSerializer.Serialize(
        new { ParsedScope = first, Quota = quotaResult });
    Expect(
        !serialized.Contains("example.com", StringComparison.OrdinalIgnoreCase)
        && !serialized.Contains("us\u00e9r", StringComparison.OrdinalIgnoreCase)
        && typeof(CodexQuotaFetchResult).GetProperties().All(
            static property => !property.Name.Contains(
                "email",
                StringComparison.OrdinalIgnoreCase)),
        "An account-scope result or public quota field exposed the raw email.");
    return Task.CompletedTask;
}

static async Task AppServerConfirmsVersionWithoutSkippingQuotaAsync()
{
    if (!OperatingSystem.IsWindows()) return;
    var directory = CreateTemporaryDirectory();
    var log = Path.Combine(directory, "requests.log");
    var probes = Path.Combine(directory, "probes.log");
    var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
    var variables = new Dictionary<string, string?>
    {
        ["TOKENSCOPE_TEST_FAKE_CODEX"] = "1",
        ["TOKENSCOPE_TEST_FAKE_CODEX_EXECUTION_MARKER"] = probes,
        ["TOKENSCOPE_TEST_APP_SERVER_LOG"] = log,
        ["TOKENSCOPE_TEST_ACCOUNT_READ_MODE"] = null
    };
    var saved = variables.Keys.ToDictionary(key => key, key => Environment.GetEnvironmentVariable(key));
    try
    {
        foreach (var pair in variables) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        var folder = Path.Combine(directory, "OpenAI", "Codex", "bin", "current");
        var path = CopyFakeCodex(folder, "1.0.0", clock.GetUtcNow());
        var resolver = new CodexCliExecutableResolver(new CodexCliResolverOptions
        {
            ExplicitFallbackPath = null,
            LocalApplicationDataDirectory = directory,
            DiscoverRunningProcesses = false,
            ReuseVerifiedAppServerVersion = true,
            TimeProvider = clock
        });
        var client = new CodexAppServerQuotaClient(resolver, timeProvider: clock);
        int calls = 0;
        async Task Poll(int minutes, int expectedProbes, string version)
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            var result = await client.FetchAsync();
            calls++;
            Expect(result.State == "ready" && result.CliVersion == version && result.Windows.Count == 1
                && ReadFakeAppServerStarts(log).Count == calls
                && ReadFakeAppServerRequests(log).Count(r => r.Method == "account/rateLimits/read") == calls,
                "A version check replaced an actual quota read or used a stale executable.");
            Expect(File.ReadAllLines(probes).Length == expectedProbes,
                $"Unexpected version probe count after {calls} real RPC batches.");
        }
        await Poll(0, 1, "1.0.0");
        // Idle polling waits five minutes *after* completion and dispatch.
        clock.Advance(TimeSpan.FromSeconds(2));
        await Poll(5, 1, "1.0.0");
        await Poll(4, 1, "1.0.0");
        await Poll(6, 2, "1.0.0");
        var stamp = File.GetLastWriteTimeUtc(path);
        var next = path + ".next";
        File.Copy(path, next);
        File.SetLastWriteTimeUtc(next, stamp);
        File.Move(next, path, overwrite: true);
        File.WriteAllText(Path.Combine(folder, "fake-codex-version.txt"), "2.0.0");
        await Poll(1, 3, "2.0.0");
        for (int i = 0; i < 14; i++) await Poll(4, 3, "2.0.0");
        clock.Advance(TimeSpan.FromSeconds(15));
        await Poll(4, 4, "2.0.0");
        await Poll(4, 4, "2.0.0");
        clock.Advance(TimeSpan.FromMinutes(2));
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_ACCOUNT_READ_MODE", "rpc_error");
        var degraded = await client.FetchAsync();
        calls++;
        Expect(degraded.AccountScopeFailureCode is not null && File.ReadAllLines(probes).Length == 4,
            "The failure fixture did not use the live account RPC.");
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_ACCOUNT_READ_MODE", null);
        await Poll(1, 5, "2.0.0");

        // An explicit path may point at a launcher whose target changes.
        var wrapper = new CodexCliExecutableResolver(new CodexCliResolverOptions
        {
            ExplicitFallbackPath = path,
            LocalApplicationDataDirectory = Path.Combine(directory, "empty"),
            DiscoverRunningProcesses = false,
            ReuseVerifiedAppServerVersion = true,
            TimeProvider = clock
        });
        client = new CodexAppServerQuotaClient(wrapper, timeProvider: clock);
        await Poll(0, 6, "2.0.0");
        await Poll(4, 6, "2.0.0");
        File.WriteAllText(Path.Combine(folder, "fake-codex-version.txt"), "3.0.0");
        await Poll(2, 7, "3.0.0");
    }
    finally
    {
        foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        DeleteTemporaryDirectory(directory);
    }
}

static async Task AppServerQuotaBatchIsSingleProcessAndDegradableAsync()
{
    var directory = CreateTemporaryDirectory();
    var originalFakeFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX");
    var originalLog =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_APP_SERVER_LOG");
    var originalMode = Environment.GetEnvironmentVariable(
        "TOKENSCOPE_TEST_ACCOUNT_READ_MODE");
    var logPath = Path.Combine(directory, "account-quota-app-server.log");
    try
    {
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX", "1");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_LOG",
            logPath);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_ACCOUNT_READ_MODE",
            null);
        var fakePath = CopyFakeCodex(
            Path.Combine(directory, "fake"),
            "1.0.0-account-scope",
            DateTimeOffset.UtcNow);
        var resolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = fakePath,
                LocalApplicationDataDirectory = Path.Combine(directory, "empty"),
                PathEnvironment = string.Empty,
                DiscoverRunningProcesses = false,
                ProbeTimeout = TimeSpan.FromSeconds(2),
                SuccessfulProbeCacheDuration = TimeSpan.FromMinutes(1)
            });
        var client = new CodexAppServerQuotaClient(
            resolver,
            new CodexAppServerQuotaClientOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(3),
                MaximumResponseLineCharacters = 64 * 1024
            });

        var result = await client.FetchAsync();
        var starts = ReadFakeAppServerStarts(logPath);
        var requests = ReadFakeAppServerRequests(logPath);
        Expect(
            result.State == "ready"
            && result.Windows.Count == 1
            && result.AccountScopeHash is { Length: 64 }
            && result.AccountScopeProvenance
                == CodexAppServerQuotaClient.AccountScopeProvenanceAccountReadEmailV1
            && result.AccountScopeFailureCode is null,
            "The managed account scope was not attached to usable quota windows.");
        Expect(
            starts.Count == 1
            && requests.Select(static request => request.Method).SequenceEqual(
                ["initialize", "account/rateLimits/read", "account/read"])
            && requests[0].Detail == "experimentalApi=false"
            && requests[2].Detail == "refreshToken=false"
            && requests.Select(static request => request.ProcessId).Distinct().Count() == 1
            && requests[0].ProcessId == starts[0].ProcessId,
            "Quota collection did not use one non-experimental initialized process and ordered RPC batch.");
        await WaitUntilAsync(
            () => Task.FromResult(!IsProcessAlive(starts[0].ProcessId)),
            TimeSpan.FromSeconds(2));

        await File.WriteAllTextAsync(logPath, string.Empty, Encoding.UTF8);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_ACCOUNT_READ_MODE",
            "rpc_error");
        var accountFailure = await client.FetchAsync();
        var failureStarts = ReadFakeAppServerStarts(logPath);
        var failureRequests = ReadFakeAppServerRequests(logPath);
        Expect(
            accountFailure.State == "ready"
            && accountFailure.Windows.Count == 1
            && accountFailure.AccountScopeHash is null
            && accountFailure.AccountScopeProvenance is null
            && accountFailure.AccountScopeFailureCode == "account_read_rpc_-32601",
            "An unsupported account/read incorrectly degraded valid rate limits or invented scope.");
        Expect(
            failureStarts.Count == 1
            && failureRequests.Select(static request => request.Method).SequenceEqual(
                ["initialize", "account/rateLimits/read", "account/read"]),
            "The account/read RPC failure prevented the quota RPC in the same process.");
        await WaitUntilAsync(
            () => Task.FromResult(!IsProcessAlive(failureStarts[0].ProcessId)),
            TimeSpan.FromSeconds(2));

        await File.WriteAllTextAsync(logPath, string.Empty, Encoding.UTF8);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_ACCOUNT_READ_MODE",
            "hang");
        var boundedAccountClient = new CodexAppServerQuotaClient(
            resolver,
            new CodexAppServerQuotaClientOptions
            {
                RequestTimeout = TimeSpan.FromMilliseconds(600),
                MaximumResponseLineCharacters = 64 * 1024
            });
        var hangTimer = Stopwatch.StartNew();
        var accountTimeout = await boundedAccountClient.FetchAsync();
        hangTimer.Stop();
        var hangStarts = ReadFakeAppServerStarts(logPath);
        var hangRequests = ReadFakeAppServerRequests(logPath);
        Expect(
            accountTimeout.State == "ready"
            && accountTimeout.Windows.Count == 1
            && accountTimeout.AccountScopeHash is null
            && accountTimeout.AccountScopeProvenance is null
            && accountTimeout.AccountScopeFailureCode == "app_server_timeout"
            && hangTimer.Elapsed < TimeSpan.FromSeconds(3),
            "A hanging optional account/read discarded the completed quota reply or escaped its deadline.");
        Expect(
            hangStarts.Count == 1
            && hangRequests.Select(static request => request.Method).SequenceEqual(
                ["initialize", "account/rateLimits/read", "account/read"]),
            "The account timeout used multiple processes or violated quota-first ordering.");
        await WaitUntilAsync(
            () => Task.FromResult(!IsProcessAlive(hangStarts[0].ProcessId)),
            TimeSpan.FromSeconds(2));

        await File.WriteAllTextAsync(logPath, string.Empty, Encoding.UTF8);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_ACCOUNT_READ_MODE",
            null);
        var recovered = await client.FetchAsync();
        var recoveredStarts = ReadFakeAppServerStarts(logPath);
        Expect(
            recovered.State == "ready"
            && recovered.Windows.Count == 1
            && recovered.AccountScopeHash is { Length: 64 }
            && recoveredStarts.Count == 1,
            "The timed-out account/read retained the shared execution gate.");
        await WaitUntilAsync(
            () => Task.FromResult(!IsProcessAlive(recoveredStarts[0].ProcessId)),
            TimeSpan.FromSeconds(2));
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX",
            originalFakeFlag);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_LOG",
            originalLog);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_ACCOUNT_READ_MODE",
            originalMode);
        foreach (var start in ReadFakeAppServerStarts(logPath))
        {
            TryTerminateProcess(start.ProcessId);
        }

        if (Directory.Exists(directory))
        {
            DeleteTemporaryDirectory(directory);
        }
    }
}

static async Task AppServerOneShotLifecycleIsBoundedAsync()
{
    var directory = CreateTemporaryDirectory();
    var originalFakeFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX");
    var originalLog =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_APP_SERVER_LOG");
    var originalDelay = Environment.GetEnvironmentVariable(
        "TOKENSCOPE_TEST_APP_SERVER_DELAY_MS");
    var originalHang = Environment.GetEnvironmentVariable(
        "TOKENSCOPE_TEST_APP_SERVER_HANG");
    var logPath = Path.Combine(directory, "app-server.log");
    try
    {
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX", "1");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_LOG",
            logPath);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_DELAY_MS",
            "300");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_HANG",
            null);
        var fakePath = CopyFakeCodex(
            Path.Combine(directory, "fake"),
            "1.0.0-app-server",
            DateTimeOffset.UtcNow);
        var resolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = fakePath,
                LocalApplicationDataDirectory = Path.Combine(directory, "empty"),
                PathEnvironment = string.Empty,
                DiscoverRunningProcesses = false,
                ProbeTimeout = TimeSpan.FromSeconds(2),
                SuccessfulProbeCacheDuration = TimeSpan.FromMinutes(1)
            });
        var normalOptions = new CodexAppServerQuotaClientOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(3),
            MaximumResponseLineCharacters = 64 * 1024
        };
        var quotaClient = new CodexAppServerQuotaClient(
            resolver,
            normalOptions);
        var accountClient = new CodexAppServerAccountUsageClient(
            resolver,
            normalOptions);

        var quotaTask = quotaClient.FetchAsync();
        var accountTask = accountClient.FetchAsync();
        await Task.WhenAll(quotaTask, accountTask);
        Expect(
            quotaTask.Result.State == "ready"
            && accountTask.Result.State == "ready",
            "Serialized app-server requests did not return their independent evidence.");
        var starts = ReadFakeAppServerStarts(logPath);
        Expect(
            starts.Count == 2
            && starts[1].StartedAtUnixMilliseconds
                - starts[0].StartedAtUnixMilliseconds >= 200,
            "The shared app-server gate allowed overlapping one-shot processes.");
        await WaitUntilAsync(
            () => Task.FromResult(starts.All(static item => !IsProcessAlive(item.ProcessId))),
            TimeSpan.FromSeconds(2));

        await File.WriteAllTextAsync(logPath, string.Empty, Encoding.UTF8);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_DELAY_MS",
            null);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_HANG",
            "1");
        var longClient = new CodexAppServerQuotaClient(
            resolver,
            normalOptions with { RequestTimeout = TimeSpan.FromMilliseconds(1_200) });
        var shortClient = new CodexAppServerAccountUsageClient(
            resolver,
            normalOptions with { RequestTimeout = TimeSpan.FromMilliseconds(250) });
        var longFetch = longClient.FetchAsync();
        await WaitUntilAsync(
            () => Task.FromResult(ReadFakeAppServerStarts(logPath).Count == 1),
            TimeSpan.FromSeconds(2));
        var gateTimer = Stopwatch.StartNew();
        var shortResult = await shortClient.FetchAsync();
        gateTimer.Stop();
        var longResult = await longFetch;
        Expect(
            shortResult.FailureCode == "app_server_timeout"
            && longResult.FailureCode == "app_server_timeout"
            && gateTimer.Elapsed < TimeSpan.FromSeconds(1)
            && ReadFakeAppServerStarts(logPath).Count == 1,
            "A gate wait escaped its request timeout or started a second process.");
        var timedOutProcess = ReadFakeAppServerStarts(logPath).Single();
        await WaitUntilAsync(
            () => Task.FromResult(!IsProcessAlive(timedOutProcess.ProcessId)),
            TimeSpan.FromSeconds(2));

        await File.WriteAllTextAsync(logPath, string.Empty, Encoding.UTF8);
        using var cancellation = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(300));
        var cancellationObserved = false;
        try
        {
            await quotaClient.FetchAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            cancellationObserved = true;
        }

        var cancelledStarts = ReadFakeAppServerStarts(logPath);
        Expect(
            cancellationObserved && cancelledStarts.Count == 1,
            "Caller cancellation was swallowed or started multiple app-server processes.");
        await WaitUntilAsync(
            () => Task.FromResult(!IsProcessAlive(cancelledStarts[0].ProcessId)),
            TimeSpan.FromSeconds(2));
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX",
            originalFakeFlag);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_LOG",
            originalLog);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_DELAY_MS",
            originalDelay);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_APP_SERVER_HANG",
            originalHang);
        foreach (var start in ReadFakeAppServerStarts(logPath))
        {
            TryTerminateProcess(start.ProcessId);
        }

        if (Directory.Exists(directory))
        {
            DeleteTemporaryDirectory(directory);
        }
    }
}

static async Task CliResolverPathDiscoveryIsOptInAsync()
{
    var directory = CreateTemporaryDirectory();
    var originalFakeFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX");
    var originalExecutionMarker = Environment.GetEnvironmentVariable(
        "TOKENSCOPE_TEST_FAKE_CODEX_EXECUTION_MARKER");
    try
    {
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX", "1");
        var executionMarker = Path.Combine(directory, "path-probe-executed.txt");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX_EXECUTION_MARKER",
            executionMarker);
        var pathDirectory = Path.Combine(directory, "untrusted-path");
        var pathCandidate = CopyFakeCodex(
            pathDirectory,
            "6.6.6-path",
            DateTimeOffset.UtcNow);
        var options = new CodexCliResolverOptions
        {
            ExplicitFallbackPath = null,
            LocalApplicationDataDirectory =
                Path.Combine(directory, "empty-local-app-data"),
            PathEnvironment = pathDirectory,
            DiscoverRunningProcesses = false,
            SuccessfulProbeCacheDuration = TimeSpan.Zero
        };

        var defaultResolution =
            await new CodexCliExecutableResolver(options).ResolveAsync();
        Expect(
            defaultResolution.State == "unavailable"
            && defaultResolution.ExecutablePath is null
            && !File.Exists(executionMarker),
            "A default resolver executed an untrusted PATH candidate.");

        var optedInResolution = await new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = options.ExplicitFallbackPath,
                LocalApplicationDataDirectory =
                    options.LocalApplicationDataDirectory,
                PathEnvironment = options.PathEnvironment,
                DiscoverPathCandidates = true,
                DiscoverRunningProcesses = false,
                SuccessfulProbeCacheDuration = TimeSpan.Zero
            }).ResolveAsync();
        Expect(
            optedInResolution.State == "ready"
            && optedInResolution.ExecutablePath == pathCandidate
            && optedInResolution.DiscoverySource == "path"
            && File.ReadAllLines(executionMarker, Encoding.UTF8).Any(
                executedPath => string.Equals(
                    Path.GetFullPath(executedPath),
                    pathCandidate,
                    StringComparison.OrdinalIgnoreCase)),
            "An explicitly enabled PATH candidate was not probed.");

        var localAppData = Path.Combine(directory, "local-app-data");
        var localCandidate = CopyFakeCodex(
            Path.Combine(localAppData, "OpenAI", "Codex", "bin", "hash-local"),
            "7.7.7-local",
            DateTimeOffset.UtcNow.AddMinutes(1));
        var localExecutionMarker = Path.Combine(
            directory,
            "local-probe-executed.txt");
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX_EXECUTION_MARKER",
            localExecutionMarker);
        var localResolution = await new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                ExplicitFallbackPath = null,
                LocalApplicationDataDirectory = localAppData,
                PathEnvironment = pathDirectory,
                DiscoverRunningProcesses = false,
                SuccessfulProbeCacheDuration = TimeSpan.Zero
            }).ResolveAsync();
        var locallyExecutedPaths = File.ReadAllLines(
            localExecutionMarker,
            Encoding.UTF8);
        Expect(
            localResolution.State == "ready"
            && localResolution.ExecutablePath == localCandidate
            && localResolution.DiscoverySource == "local_install"
            && locallyExecutedPaths.Any(
                executedPath => string.Equals(
                    Path.GetFullPath(executedPath),
                    localCandidate,
                    StringComparison.OrdinalIgnoreCase))
            && !locallyExecutedPaths.Any(
                executedPath => string.Equals(
                    Path.GetFullPath(executedPath),
                    pathCandidate,
                    StringComparison.OrdinalIgnoreCase)),
            "Default PATH hardening disrupted or bypassed LocalAppData discovery.");
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX",
            originalFakeFlag);
        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX_EXECUTION_MARKER",
            originalExecutionMarker);
        if (Directory.Exists(directory))
        {
            DeleteTemporaryDirectory(directory);
        }
    }
}

static async Task CliResolverCountsSkippedProcessLifecycleAsync()
{
    if (!OperatingSystem.IsWindows())
    {
        return;
    }

    var directory = CreateTemporaryDirectory();
    var originalFakeFlag =
        Environment.GetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX");
    Process? skippedProcess = null;
    Process? recognizedProcess = null;
    try
    {
        Environment.SetEnvironmentVariable("TOKENSCOPE_TEST_FAKE_CODEX", "1");
        var localAppData = Path.Combine(directory, "local-app-data");
        var skippedPath = CopyFakeCodex(
            Path.Combine(directory, "WindowsApps", "RestrictedPackage"),
            "9.9.9-skipped",
            DateTimeOffset.UtcNow);
        var recognizedPath = CopyFakeCodex(
            Path.Combine(localAppData, "OpenAI", "Codex", "bin", "hash-a"),
            "1.2.3-recognized",
            DateTimeOffset.UtcNow);

        skippedProcess = StartHeldFakeCodex(skippedPath);
        var skippedStartedAtUtc =
            new DateTimeOffset(skippedProcess.StartTime.ToUniversalTime());
        await Task.Delay(250);
        recognizedProcess = StartHeldFakeCodex(recognizedPath);
        var recognizedStartedAtUtc =
            new DateTimeOffset(recognizedProcess.StartTime.ToUniversalTime());
        Expect(
            recognizedStartedAtUtc > skippedStartedAtUtc,
            "The skipped/recognized lifecycle fixture did not establish process order.");

        var resolver = new CodexCliExecutableResolver(
            new CodexCliResolverOptions
            {
                LocalApplicationDataDirectory = localAppData,
                PathEnvironment = string.Empty,
                ProbeTimeout = TimeSpan.FromSeconds(3),
                SuccessfulProbeCacheDuration = TimeSpan.Zero
            });
        var resolution = await resolver.ResolveAsync();
        Expect(
            resolution.State == "ready"
            && resolution.ExecutablePath == recognizedPath
            && resolution.RunningProcessCount >= 2
            && resolution.OldestRunningProcessStartedAtUtc
                <= skippedStartedAtUtc
            && resolution.FailureCodes.Contains(
                "windowsapps_candidate_skipped"),
            "A skipped WindowsApps Codex process was omitted from lifecycle statistics.");

        var configTimestamp = skippedStartedAtUtc
            + TimeSpan.FromTicks(
                (recognizedStartedAtUtc - skippedStartedAtUtc).Ticks / 2);
        var configPath = Path.Combine(directory, "config.toml");
        await File.WriteAllTextAsync(
            configPath,
            CodexOtelConfigSnippet.Create(4318, HeaderSecret),
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var diagnostic = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            recognizedStartedAtUtc.AddMinutes(1),
            resolution);
        Expect(
            diagnostic.State == "restart_required"
            && diagnostic.RestartState == "restart_required",
            "An old skipped process plus a new recognized process falsely confirmed restart.");
    }
    finally
    {
        if (recognizedProcess is not null)
        {
            TryTerminateProcess(recognizedProcess.Id);
            recognizedProcess.Dispose();
        }

        if (skippedProcess is not null)
        {
            TryTerminateProcess(skippedProcess.Id);
            skippedProcess.Dispose();
        }

        Environment.SetEnvironmentVariable(
            "TOKENSCOPE_TEST_FAKE_CODEX",
            originalFakeFlag);
        if (Directory.Exists(directory))
        {
            DeleteTemporaryDirectory(directory);
        }
    }
}

static async Task ConfigurationDiagnosticsAreSafeAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var configPath = Path.Combine(directory, "config.toml");
        var configTimestamp = DateTimeOffset.UtcNow.AddMinutes(-3);
        var safeConfig =
            "developer_instructions = \"\"\"\n"
            + "# This content must not be parsed as TOML structure.\n"
            + "[otel]\n"
            + "authorization = \"Bearer " + HeaderSecret + "\"\n"
            + "\"\"\"\n"
            + "# [otel]\n"
            + CodexOtelConfigSnippet.Create(4318, HeaderSecret);
        await File.WriteAllTextAsync(configPath, safeConfig, Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var readyCli = new CodexCliResolution(
            "ready",
            @"C:\Users\example\AppData\Local\OpenAI\Codex\bin\hash\codex.exe",
            "0.146.0",
            "local_install",
            1,
            configTimestamp.AddMinutes(1),
            DateTimeOffset.UtcNow,
            []);

        var ready = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            readyCli);
        Expect(
            ready.State == "ready"
            && ready.OtelTableCount == 1
            && ready.EndpointState == "matches"
            && ready.ProtocolState == "json"
            && ready.AuthorizationState == "bearer"
            && ready.LogUserPromptState == "false"
            && ready.RestartState == "confirmed"
            && ready.IssueCodes.Contains("toml_validation_partial"),
            "A correct inline exporter config was not diagnosed as ready.");
        Expect(
            !JsonSerializer.Serialize(ready).Contains(
                HeaderSecret,
                StringComparison.Ordinal),
            "Configuration diagnostics leaked the authorization value.");

        var nestedConfig =
            "[otel]\n"
            + "log_user_prompt = false\n"
            + "[otel.exporter.\"otlp-http\"]\n"
            + "endpoint = \"http://127.0.0.1:4318/v1/logs\"\n"
            + "protocol = \"json\"\n"
            + "[otel.exporter.\"otlp-http\".headers]\n"
            + "authorization = \"Bearer " + HeaderSecret + "\"\n";
        await File.WriteAllTextAsync(configPath, nestedConfig, Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var nested = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            readyCli);
        Expect(
            nested.State == "ready"
            && nested.OtelTableCount == 1
            && nested.EndpointState == "matches"
            && nested.AuthorizationState == "bearer",
            "The official nested otlp-http table layout was not supported.");

        var unknownNestedConfig =
            "[otel]\n"
            + "log_user_prompt = false\n"
            + "[otel.unrelated]\n"
            + "endpoint = \"http://127.0.0.1:4318/v1/logs\"\n"
            + "protocol = \"json\"\n"
            + "authorization = \"Bearer " + HeaderSecret + "\"\n";
        await File.WriteAllTextAsync(
            configPath,
            unknownNestedConfig,
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var unknownNested = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            readyCli);
        Expect(
            unknownNested.State == "action_required"
            && unknownNested.EndpointState == "missing"
            && unknownNested.ProtocolState == "missing"
            && unknownNested.AuthorizationState == "missing",
            "Keys from an unknown nested OTel table were accepted.");

        var duplicateKeyConfig = CodexOtelConfigSnippet
            .Create(4318, HeaderSecret)
            .Replace(
                "log_user_prompt = false\n",
                "log_user_prompt = false\nlog_user_prompt = false\n",
                StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            configPath,
            duplicateKeyConfig,
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var duplicateKey = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            readyCli);
        Expect(
            duplicateKey.State == "action_required"
            && duplicateKey.IssueCodes.Contains("otel_configuration_invalid"),
            "A duplicate OTel key was not rejected fail-closed.");

        var malformedInlineConfig =
            "[otel]\n"
            + "log_user_prompt = false\n"
            + "exporter = { otlp-http = { endpoint = "
            + "\"http://127.0.0.1:4318/v1/logs\"\n";
        await File.WriteAllTextAsync(
            configPath,
            malformedInlineConfig,
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var malformedInline = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            readyCli);
        Expect(
            malformedInline.State == "action_required"
            && malformedInline.IssueCodes.Contains("otel_configuration_invalid"),
            "Malformed inline exporter TOML was not rejected fail-closed.");

        var validOtelConfig = CodexOtelConfigSnippet.Create(4318, HeaderSecret);
        var brokenUnrelatedDocuments = new[]
        {
            (
                Name: "malformed unrelated table header",
                Suffix: "\n[display\n"),
            (
                Name: "unterminated unrelated string",
                Suffix: "\n[display]\ntheme = \"dark\n"),
            (
                Name: "unassigned unrelated statement",
                Suffix: "\n[display]\ntheme = \"dark\"\nthis is not an assignment\n"),
            (
                Name: "invalid bare scalar",
                Suffix: "\n[display]\ntheme = ???\n"),
            (
                Name: "consecutive array commas",
                Suffix: "\n[display]\npalette = [\"dark\",, \"light\"]\n"),
            (
                Name: "invalid basic-string escape",
                Suffix: "\n[display]\ntheme = \"dark\\q\"\n"),
            (
                Name: "duplicate ordinary key",
                Suffix: "\n[display]\ntheme = \"dark\"\ntheme = \"light\"\n"),
            (
                Name: "duplicate ordinary table",
                Suffix: "\n[display]\ntheme = \"dark\"\n[display]\nscale = 1\n"),
            (
                Name: "value redefined as table",
                Suffix: "\n[display]\nmode = \"compact\"\n[display.mode]\ntheme = \"dark\"\n"),
            (
                Name: "table redefined as value",
                Suffix: "\n[display.theme]\ncontrast = 1\n[display]\ntheme = \"dark\"\n")
        };
        foreach (var brokenDocument in brokenUnrelatedDocuments)
        {
            await File.WriteAllTextAsync(
                configPath,
                validOtelConfig + brokenDocument.Suffix,
                Encoding.UTF8);
            File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
            var brokenUnrelated =
                CodexOtelConfigurationInspector.InspectFile(
                    configPath,
                    4318,
                    configTimestamp.AddMinutes(2),
                    readyCli);
            Expect(
                brokenUnrelated.State == "action_required"
                && brokenUnrelated.OtelTableCount == 1
                && brokenUnrelated.IssueCodes.Contains(
                    "otel_configuration_invalid"),
                $"A valid OTel block plus {brokenDocument.Name} was not rejected fail-closed.");
        }

        var validComplexUnrelatedConfig =
            validOtelConfig
            + "\n[display]\n"
            + "palette = [\"dark\", \"light\",]\n"
            + "layout = { columns = 2, compact = true }\n"
            + "[[profiles]]\nname = \"main\"\n"
            + "[[profiles]]\nname = \"focus\"\n";
        await File.WriteAllTextAsync(
            configPath,
            validComplexUnrelatedConfig,
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var validComplexUnrelated =
            CodexOtelConfigurationInspector.InspectFile(
                configPath,
                4318,
                configTimestamp.AddMinutes(2),
                readyCli);
        Expect(
            validComplexUnrelated.State == "ready"
            && validComplexUnrelated.IssueCodes.Contains(
                "toml_validation_partial")
            && !validComplexUnrelated.IssueCodes.Contains(
                "otel_configuration_invalid"),
            "Valid complex unrelated TOML was rejected by structural checks.");

        ExpectThrows<ArgumentException>(
            () => CodexOtelConfigSnippet.Create(
                new Uri("http://[::1]:4318/v1/logs"),
                HeaderSecret));
        ExpectThrows<ArgumentException>(
            () => CodexOtelConfigSnippet.Create(
                new Uri("http://localhost:4318/v1/logs"),
                HeaderSecret));
        var ipv6LoopbackConfig = validOtelConfig.Replace(
            "127.0.0.1",
            "[::1]",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            configPath,
            ipv6LoopbackConfig,
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var ipv6Loopback = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            readyCli);
        Expect(
            ipv6Loopback.State == "action_required"
            && ipv6Loopback.EndpointState == "other_loopback",
            "An IPv6 loopback endpoint was accepted for an IPv4-only receiver.");

        var mismatchConfig =
            "[otel]\n"
            + "log_user_prompt = true\n"
            + "exporter = { otlp-http = { endpoint = \"http://collector.example/v1/logs\", "
            + "protocol = \"binary\", headers = { authorization = \"Basic "
            + HeaderSecret + "\" } } }\n"
            + "[otel]\n"
            + "log_user_prompt = false\n";
        await File.WriteAllTextAsync(configPath, mismatchConfig, Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var mismatch = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            null,
            readyCli);
        Expect(
            mismatch.State == "action_required"
            && mismatch.OtelTableCount == 2
            && mismatch.EndpointState == "non_loopback"
            && mismatch.ProtocolState == "other"
            && mismatch.AuthorizationState == "configured_non_bearer"
            && mismatch.LogUserPromptState == "true"
            && mismatch.IssueCodes.Contains("otel_table_duplicate"),
            "Duplicate or unsafe OTel configuration was not classified precisely.");
        Expect(
            !JsonSerializer.Serialize(mismatch).Contains(
                HeaderSecret,
                StringComparison.Ordinal),
            "A mismatched authorization value leaked into diagnostics.");

        await File.WriteAllTextAsync(
            configPath,
            CodexOtelConfigSnippet.Create(4318, HeaderSecret),
            Encoding.UTF8);
        File.SetLastWriteTimeUtc(configPath, configTimestamp.UtcDateTime);
        var oldProcessCli = readyCli with
        {
            OldestRunningProcessStartedAtUtc =
                configTimestamp.AddMinutes(-10)
        };
        var restart = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            null,
            oldProcessCli);
        Expect(
            restart.State == "restart_required"
            && restart.RestartState == "restart_required"
            && restart.IssueCodes.Contains("codex_restart_required"),
            "A Codex process older than config.toml was not marked for restart.");

        var staleProcessTelemetry = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(2),
            oldProcessCli);
        Expect(
            staleProcessTelemetry.State == "restart_required"
            && staleProcessTelemetry.RestartState == "restart_required",
            "Telemetry from a pre-configuration Codex process falsely confirmed restart.");

        var mixedOldAndNewProcesses = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            configTimestamp.AddMinutes(3),
            readyCli with
            {
                RunningProcessCount = 2,
                OldestRunningProcessStartedAtUtc =
                    configTimestamp.AddMinutes(-10)
            });
        Expect(
            mixedOldAndNewProcesses.State == "restart_required"
            && mixedOldAndNewProcesses.RestartState == "restart_required",
            "A mixed old/new process set falsely confirmed restart.");

        var newProcessStarted = configTimestamp.AddMinutes(1);
        var newProcessCli = readyCli with
        {
            OldestRunningProcessStartedAtUtc = newProcessStarted
        };
        var confirmedNewProcess = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            newProcessStarted.AddMinutes(1),
            newProcessCli);
        Expect(
            confirmedNewProcess.State == "ready"
            && confirmedNewProcess.RestartState == "confirmed",
            "A post-configuration process and event were not confirmed.");

        var unknownStartTime = CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            newProcessStarted.AddMinutes(1),
            newProcessCli with
            {
                OldestRunningProcessStartedAtUtc = null,
                FailureCodes = ["process_start_time_unavailable"]
            });
        Expect(
            unknownStartTime.State == "action_required"
            && unknownStartTime.RestartState == "process_state_unknown"
            && unknownStartTime.IssueCodes.Contains(
                "codex_process_state_unknown"),
            "An unknown Codex start time falsely confirmed restart.");

        var knownLifecycleUnknownProcessPath =
            CodexOtelConfigurationInspector.InspectFile(
            configPath,
            4318,
            newProcessStarted.AddMinutes(1),
            newProcessCli with
            {
                RunningProcessCount = 1,
                FailureCodes = ["process_path_unavailable"]
            });
        Expect(
            knownLifecycleUnknownProcessPath.State == "ready"
            && knownLifecycleUnknownProcessPath.RestartState == "confirmed"
            && !knownLifecycleUnknownProcessPath.IssueCodes.Contains(
                "codex_process_state_unknown"),
            "An unreadable process path overrode a known process start time.");
    }
    finally
    {
        DeleteTemporaryDirectory(directory);
    }
}

static async Task InstalledCliResolvesSafelyAsync()
{
    if (!OperatingSystem.IsWindows())
    {
        return;
    }

    var localAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    var installRoot = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
    if (!Directory.Exists(installRoot))
    {
        return;
    }

    var resolution = await new CodexCliExecutableResolver().ResolveAsync();
    Expect(
        resolution.State == "ready"
        && resolution.ExecutablePath is not null
        && File.Exists(resolution.ExecutablePath)
        && resolution.Version is not null
        && !resolution.ExecutablePath.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Contains("WindowsApps", StringComparer.OrdinalIgnoreCase),
        "The installed Codex CLI did not resolve to an accessible non-WindowsApps binary.");
}

static async Task HttpHostIsStrictAsync()
{
    await WithRepositoryAsync(
        async (repository, _) =>
        {
            var options = new CodexOtelReceiverOptions
            {
                MaximumRequestBodyBytes = 4096,
                MaximumRecordsPerRequest = 32,
                MaximumAttributesPerRecord = 64
            };
            var receiver = new CodexOtelReceiver(repository, options);
            var port = ReservePort();
            await using var host = new CodexOtelHttpHost(receiver, port, HeaderSecret);
            await host.StartAsync();
            Expect(host.Status.State == "running" && host.Endpoint is not null,
                "The OTel host did not expose running status.");
            using var client = new HttpClient { BaseAddress = host.BaseUri };

            Expect((await client.GetAsync("v1/logs")).StatusCode == HttpStatusCode.NotFound,
                "GET /v1/logs was not hidden as 404.");
            Expect((await client.PostAsync("other", new ByteArrayContent([]))).StatusCode
                   == HttpStatusCode.NotFound,
                "An unrelated path was not 404.");
            Expect((await client.PostAsync("v1/logs?token=bad", new ByteArrayContent([]))).StatusCode
                   == HttpStatusCode.NotFound,
                "The OTLP endpoint accepted a query string.");

            var noAuth = CreateJsonContent(CreatePayload(CreateRecord("codex.api_request", 0)));
            Expect((await client.PostAsync("v1/logs", noAuth)).StatusCode == HttpStatusCode.Unauthorized,
                "The OTLP endpoint accepted a missing bearer secret.");

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", HeaderSecret + "bad");
            var wrongAuth = CreateJsonContent(CreatePayload(CreateRecord("codex.api_request", 0)));
            Expect((await client.PostAsync("v1/logs", wrongAuth)).StatusCode == HttpStatusCode.Unauthorized,
                "The OTLP endpoint accepted an invalid bearer secret.");
            var rejectedAudit = host.Status;
            var serializedAudit = JsonSerializer.Serialize(rejectedAudit);
            Expect(
                rejectedAudit.LastRejectedRequestAtUtc is not null
                && rejectedAudit.LastRejectedRequestCode == "authorization_invalid"
                && rejectedAudit.RejectedRequestCount == 2
                && !serializedAudit.Contains(HeaderSecret, StringComparison.Ordinal)
                && !serializedAudit.Contains(HeaderSecret + "bad", StringComparison.Ordinal),
                "Authentication rejection audit was missing or retained credential material.");

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", HeaderSecret);
            var wrongType = new ByteArrayContent(CreatePayload(CreateRecord("codex.api_request", 0)));
            wrongType.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            Expect((await client.PostAsync("v1/logs", wrongType)).StatusCode
                   == HttpStatusCode.UnsupportedMediaType,
                "The host accepted a non-JSON media type.");

            var compressed = CreateJsonContent(CreatePayload(CreateRecord("codex.api_request", 0)));
            compressed.Headers.ContentEncoding.Add("gzip");
            Expect((await client.PostAsync("v1/logs", compressed)).StatusCode
                   == HttpStatusCode.UnsupportedMediaType,
                "The host accepted an encoded request.");

            var oversized = CreateJsonContent(new byte[4097]);
            Expect((await client.PostAsync("v1/logs", oversized)).StatusCode
                   == HttpStatusCode.RequestEntityTooLarge,
                "The host did not return 413 for an oversized request.");

            var validPayload = CreatePayload(CreateRecord("codex.api_request", 0));
            var validResponse = await client.PostAsync("v1/logs", CreateJsonContent(validPayload));
            Expect(validResponse.StatusCode == HttpStatusCode.OK, "A valid OTLP request failed.");
            Expect(await validResponse.Content.ReadAsStringAsync() == "{}",
                "The OTLP success response was not an empty JSON object.");
            Expect(validResponse.Content.Headers.ContentType?.MediaType == "application/json",
                "The OTLP response had the wrong media type.");
            Expect(
                host.Status.State == "running"
                && host.Status.ErrorCode is null
                && host.Status.LastBatch?.Accepted == true,
                "A valid batch did not recover host request health.");

            var duplicateResponse = await client.PostAsync("v1/logs", CreateJsonContent(validPayload));
            Expect(duplicateResponse.StatusCode == HttpStatusCode.OK,
                "A retried OTLP request failed.");
            Expect(host.Status.LastBatch?.DuplicateEvents == 1,
                "Host status did not expose the deduplicated last batch.");

            var rawPrefix =
                "POST /v1/logs HTTP/1.1\r\n"
                + $"Host: 127.0.0.1:{port}\r\n"
                + $"Authorization: Bearer {HeaderSecret}\r\n"
                + "Content-Type: application/json\r\n";
            // A client waiting for 100 Continue must see the final 413
            // without sending any body; the earlier assertion covers an
            // eager client that sends all 4,097 bytes.
            var unstartedOversizedBody = await SendRawHttpAsync(
                port,
                rawPrefix + "Content-Length: 4097\r\nExpect: 100-continue\r\n\r\n");
            ExpectStatus(unstartedOversizedBody, 413, "Oversize headers did not receive a final 413.");
            var duplicateLength = await SendRawHttpAsync(
                port,
                rawPrefix
                + "Content-Length: 0\r\n"
                + "Content-Length: 0\r\n\r\n");
            ExpectStatus(duplicateLength, 400, "Duplicate Content-Length was accepted.");

            var duplicateAuthorization = await SendRawHttpAsync(
                port,
                rawPrefix
                + $"Authorization: Bearer {HeaderSecret}\r\n"
                + "Content-Length: 0\r\n\r\n");
            ExpectStatus(duplicateAuthorization, 401, "Duplicate Authorization was accepted.");
            Expect(
                host.Status.LastRejectedRequestCode == "authorization_invalid"
                && host.Status.RejectedRequestCount == 3,
                "Duplicate Authorization was not recorded as an invalid credential attempt.");

            var transferEncoding = await SendRawHttpAsync(
                port,
                rawPrefix
                + "Transfer-Encoding: chunked\r\n"
                + "Content-Length: 0\r\n\r\n");
            ExpectStatus(transferEncoding, 400, "Transfer-Encoding was accepted.");

            var wrongHost = await SendRawHttpAsync(
                port,
                "POST /v1/logs HTTP/1.1\r\n"
                + "Host: localhost\r\n"
                + $"Authorization: Bearer {HeaderSecret}\r\n"
                + "Content-Type: application/json\r\n"
                + "Content-Length: 0\r\n\r\n");
            ExpectStatus(wrongHost, 400, "A non-canonical Host was accepted.");

            var encodedPath = await SendRawHttpAsync(
                port,
                "POST /v1/%6cogs HTTP/1.1\r\n"
                + $"Host: 127.0.0.1:{port}\r\n\r\n");
            ExpectStatus(encodedPath, 404, "An encoded endpoint path was accepted.");

            var bareLineFeed = await SendRawHttpAsync(
                port,
                "GET /v1/logs HTTP/1.1\r\n"
                + $"Host: 127.0.0.1:{port}\n"
                + "X-Test: value\r\n\r\n");
            ExpectStatus(bareLineFeed, 400, "A bare-LF header was accepted.");

            var oversizedHeader = await SendRawHttpAsync(
                port,
                "GET /v1/logs HTTP/1.1\r\n"
                + $"Host: 127.0.0.1:{port}\r\n"
                + "X-Fill: " + new string('a', 8 * 1024) + "\r\n\r\n");
            ExpectStatus(oversizedHeader, 431, "An oversized header block was accepted.");

            var truncatedBody = await SendRawHttpAsync(
                port,
                rawPrefix + "Content-Length: 3\r\n\r\n{");
            ExpectStatus(truncatedBody, 400, "A truncated request body was accepted.");

            var payloadText = Encoding.UTF8.GetString(validPayload);
            var expectContinue = await SendRawHttpAsync(
                port,
                rawPrefix
                + $"Content-Length: {validPayload.Length}\r\n"
                + "Expect: 100-continue\r\n\r\n"
                + payloadText);
            Expect(
                expectContinue.Contains("HTTP/1.1 100 Continue", StringComparison.Ordinal)
                && expectContinue.Contains("HTTP/1.1 200 OK", StringComparison.Ordinal),
                "Expect: 100-continue did not preserve the accepted OTLP request.");

            var pipelined = await SendRawHttpAsync(
                port,
                rawPrefix
                + $"Content-Length: {validPayload.Length}\r\n\r\n"
                + payloadText
                + "GET /v1/logs HTTP/1.1\r\n"
                + $"Host: 127.0.0.1:{port}\r\n\r\n");
            Expect(
                CountOccurrences(pipelined, "HTTP/1.1 ") == 1
                && pipelined.Contains("HTTP/1.1 200 OK", StringComparison.Ordinal),
                "A pipelined second request was processed on the bounded connection.");

            var conflictReceiver = new CodexOtelReceiver(repository, options);
            await using var conflict = new CodexOtelHttpHost(conflictReceiver, port, HeaderSecret);
            await ExpectThrowsAsync<Exception>(() => conflict.StartAsync());
            Expect(
                conflict.Status.State == "failed"
                && conflict.Status.ErrorCode == "port_unavailable",
                "A fixed-port conflict was not diagnosable.");

            using var stalled = new TcpClient();
            await stalled.ConnectAsync(IPAddress.Loopback, port);
            await stalled.GetStream().WriteAsync(
                Encoding.ASCII.GetBytes("POST /v1/logs HTTP/1.1\r\nHost:"));
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Expect(host.Status.State == "stopped" && host.Endpoint is null,
                "The OTel host did not drain a partial request during stop.");

            var startTokenPort = ReservePort();
            await using (var startTokenHost = new CodexOtelHttpHost(
                             new CodexOtelReceiver(repository, options),
                             startTokenPort,
                             HeaderSecret))
            {
                using var startCancellation = new CancellationTokenSource();
                await startTokenHost.StartAsync(startCancellation.Token);
                startCancellation.Cancel();
                await Task.Delay(50);
                using var startTokenClient = new HttpClient
                {
                    BaseAddress = startTokenHost.BaseUri
                };
                startTokenClient.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", HeaderSecret);
                var response = await startTokenClient.PostAsync(
                    "v1/logs",
                    CreateJsonContent(validPayload));
                Expect(
                    response.StatusCode == HttpStatusCode.OK
                    && startTokenHost.Status.State == "running",
                    "Canceling a completed start operation stopped the receiver lifetime.");
            }

            var canceledStopPort = ReservePort();
            var receiveEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseReceive = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var directServer = new CodexOtelLoopbackServer(
                             canceledStopPort,
                             options.MaximumRequestBodyBytes,
                             _ => true,
                             _ => { },
                             async (_, _, _, _, _) =>
                             {
                                 receiveEntered.TrySetResult();
                                 await releaseReceive.Task;
                                 return new CodexOtelIngestResult(
                                     true,
                                     "accepted",
                                     null,
                                     2,
                                     0,
                                     0,
                                     0,
                                     0,
                                     0,
                                     0);
                             }))
            {
                directServer.Start(CancellationToken.None);
                var request = SendRawHttpAsync(
                    canceledStopPort,
                    "POST /v1/logs HTTP/1.1\r\n"
                    + $"Host: 127.0.0.1:{canceledStopPort}\r\n"
                    + $"Authorization: Bearer {HeaderSecret}\r\n"
                    + "Content-Type: application/json\r\n"
                    + "Content-Length: 2\r\n\r\n{}");
                await receiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                using var canceledStop = new CancellationTokenSource();
                canceledStop.Cancel();
                await ExpectThrowsAsync<OperationCanceledException>(
                    () => directServer.StopAsync(canceledStop.Token));
                releaseReceive.TrySetResult();
                await directServer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await request.WaitAsync(TimeSpan.FromSeconds(2));
            }

            var rebound = new TcpListener(IPAddress.Loopback, canceledStopPort);
            rebound.Server.ExclusiveAddressUse = true;
            rebound.Start();
            rebound.Stop();
        });
}

static async Task RuntimeDegradesSafelyAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var disabledDirectory = Path.Combine(directory, "disabled");
            await using (var disabled = new CodexOtelRuntime(
                             repository,
                             disabledDirectory,
                             enabled: false,
                             ReservePort()))
            {
                await disabled.StartAsync();
                var disabledSnapshot = await disabled.GetSnapshotAsync();
                Expect(
                    !disabledSnapshot.Enabled && disabledSnapshot.State == "disabled",
                    "A disabled runtime did not remain disabled.");
                Expect(
                    !File.Exists(Path.Combine(disabledDirectory, "otel-receiver.secret")),
                    "A disabled runtime created a receiver secret.");
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                await using var runtime = new CodexOtelRuntime(
                    repository,
                    Path.Combine(directory, "conflict"),
                    enabled: true,
                    port);
                await runtime.StartAsync();
                var snapshot = await runtime.GetSnapshotAsync();
                Expect(
                    snapshot.Enabled
                    && snapshot.State == "degraded"
                    && snapshot.ErrorCode == "port_unavailable",
                    "A port conflict escaped or was not exposed as degraded.");
                Expect(
                    snapshot.Summary.EventCount == 0,
                    "Runtime status unexpectedly mixed OTel and JSONL usage.");
                var snippet = await runtime.CreateConfigurationSnippetAsync();
                Expect(
                    snippet.Contains($"127.0.0.1:{port}/v1/logs", StringComparison.Ordinal)
                    && snippet.Contains("log_user_prompt = false", StringComparison.Ordinal),
                    "The explicit recovery snippet used the wrong endpoint or privacy setting.");
            }
            finally
            {
                listener.Stop();
            }
        });
}

static async Task RuntimeSupervisorRecoversAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var occupiedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            await using var portRuntime = new CodexOtelRuntime(
                repository,
                Path.Combine(directory, "supervisor-port"),
                enabled: true,
                occupiedPort,
                new CodexOtelRuntimeOptions
                {
                    ReceiverRetryInterval = TimeSpan.FromMilliseconds(40),
                    RetentionInterval = TimeSpan.FromHours(1)
                });
            await portRuntime.StartAsync();
            var conflict = await portRuntime.GetSnapshotAsync();
            Expect(
                conflict.State == "degraded"
                && conflict.ListenerState == "degraded"
                && conflict.ErrorCode == "port_unavailable",
                $"The supervisor fixture did not begin with a classified port conflict: {conflict.State}, {conflict.ListenerState}, {conflict.ErrorCode}.");

            listener.Stop();
            var portRecovered = await WaitForRuntimeSnapshotAsync(
                portRuntime,
                snapshot =>
                    snapshot.ListenerState == "running"
                    && snapshot.State == "listening",
                TimeSpan.FromSeconds(5));
            Expect(
                portRecovered.ErrorCode is null,
                "The receiver supervisor did not recover after the occupied port was released.");

            var secretMode = 0;
            var secretDirectory = Path.Combine(directory, "supervisor-secret");
            await using var secretRuntime = new CodexOtelRuntime(
                repository,
                secretDirectory,
                enabled: true,
                ReservePort(),
                new CodexOtelRuntimeOptions
                {
                    ReceiverRetryInterval = TimeSpan.FromMilliseconds(40),
                    RetentionInterval = TimeSpan.FromHours(1),
                    SecretLoaderAsync = async (path, cancellationToken) =>
                    {
                        return Volatile.Read(ref secretMode) switch
                        {
                            0 => throw new UnauthorizedAccessException("injected"),
                            1 => "invalid",
                            _ => await CodexOtelSecretStore.LoadOrCreateAsync(
                                path,
                                cancellationToken)
                        };
                    }
                });
            await secretRuntime.StartAsync();
            var denied = await secretRuntime.GetSnapshotAsync();
            Expect(
                denied.State == "degraded"
                && denied.ErrorCode == "secret_access_denied",
                "A denied secret load was not classified separately.");

            Volatile.Write(ref secretMode, 1);
            var invalid = await WaitForRuntimeSnapshotAsync(
                secretRuntime,
                snapshot => snapshot.ErrorCode == "secret_invalid",
                TimeSpan.FromSeconds(5));
            Expect(
                invalid.ListenerState == "degraded",
                "An invalid recovered secret was not classified separately.");

            Volatile.Write(ref secretMode, 2);
            var secretRecovered = await WaitForRuntimeSnapshotAsync(
                secretRuntime,
                snapshot =>
                    snapshot.ListenerState == "running"
                    && snapshot.State == "listening",
                TimeSpan.FromSeconds(5));
            Expect(
                secretRecovered.ErrorCode is null,
                "The receiver supervisor did not recover after secret access was restored.");
        });
}

static async Task RuntimeBatchHealthIsTruthfulAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var runtimeDirectory = Path.Combine(directory, "runtime-health");
            var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
            await using var runtime = new CodexOtelRuntime(
                repository,
                runtimeDirectory,
                enabled: true,
                ReservePort(),
                new CodexOtelRuntimeOptions
                {
                    RetentionInterval = TimeSpan.FromHours(1),
                    TelemetryStaleAfter = TimeSpan.FromMinutes(5),
                    TimeProvider = timeProvider
                });
            await runtime.StartAsync();

            var waiting = await runtime.GetSnapshotAsync();
            Expect(
                waiting.State == "listening"
                && waiting.ErrorCode is null
                && waiting.LastBatch is null
                && waiting.LastReceivedAtUtc is null
                && waiting.LastAcceptedCleanBatchAtUtc is null,
                "A bound receiver with no Codex batch was mislabeled as official live.");
            Expect(
                waiting.Summary.Since is not null,
                "The default runtime summary did not expose its time boundary.");

            var firstDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-official-otel");
            await runtime.GetSnapshotAsync();
            var unchangedDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-official-otel");
            Expect(
                unchangedDiagnostic.UpdatedAt == firstDiagnostic.UpdatedAt,
                "An unchanged runtime snapshot rewrote source diagnostics.");

            var secret = (
                await File.ReadAllTextAsync(
                    Path.Combine(runtimeDirectory, "otel-receiver.secret")))
                .Trim();
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", secret);

            var startupAndUsage = CreatePayload(
                CreateRecord(
                    "codex.startup_phase",
                    35,
                    ("phase", Scalar("loading_config")),
                    ("future.private", Scalar(BodySecret))),
                CreateRecord(
                    "codex.sse_event",
                    36,
                    ("event.kind", Scalar("response.completed")),
                    ("input_token_count", ScalarInt(10)),
                    ("cached_token_count", ScalarInt(2)),
                    ("output_token_count", ScalarInt(4)),
                    ("reasoning_token_count", ScalarInt(1)),
                    ("tool_token_count", ScalarInt(14))),
                CreateRecord(
                    "codex.tool_result",
                    37,
                    ("tool_name", Scalar("functions.exec_command")),
                    ("call_id", Scalar("startup-compatible-call")),
                    ("success", ScalarBool(true))));
            var startupResponse = await client.PostAsync(
                waiting.Endpoint,
                CreateJsonContent(startupAndUsage));
            Expect(
                startupResponse.StatusCode == HttpStatusCode.OK,
                "A known startup-phase batch was rejected.");
            var startupCompatible = await runtime.GetSnapshotAsync();
            var startupReceivedAt = startupCompatible.LastReceivedAtUtc;
            Expect(
                startupCompatible.State == "running"
                && startupCompatible.ErrorCode is null
                && startupCompatible.LastBatch is
                {
                    Accepted: true,
                    TotalRecords: 3,
                    NormalizedEvents: 2,
                    UnknownRecords: 0,
                    MalformedRecords: 0
                }
                && startupReceivedAt is not null
                && startupReceivedAt
                    == startupCompatible.LastBatch.ReceivedAtUtc
                && startupCompatible.LastAcceptedCleanBatchAtUtc
                    == startupReceivedAt
                && startupCompatible.ListenerState == "running"
                && startupCompatible.FreshnessState == "fresh"
                && startupCompatible.LastBatchAgeSeconds == 0,
                "Known startup lifecycle telemetry degraded a valid usage/tool batch.");
            var startupReceivedAtValue = startupReceivedAt
                ?? throw new InvalidOperationException(
                    "The accepted startup-compatible batch had no receive time.");
            Expect(
                await repository.CountAsync("otel_events") == 2,
                "The non-accounting startup phase was persisted or valid events were lost.");
            var startupAccounting =
                await repository.GetCodexOtelSummaryAsync();
            Expect(
                startupAccounting.EventCount == 2
                && startupAccounting.SseEventCount == 1
                && startupAccounting.ToolResultCount == 1
                && startupAccounting.Usage.InputTokens == 10
                && startupAccounting.Usage.ReportedTotalTokens == 14,
                "The startup phase changed valid response/tool accounting.");

            var wrongType = new ByteArrayContent(
                CreatePayload(CreateRecord("codex.api_request", 40)));
            wrongType.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            var rejectedResponse = await client.PostAsync(waiting.Endpoint, wrongType);
            Expect(
                rejectedResponse.StatusCode == HttpStatusCode.UnsupportedMediaType,
                "The health fixture was not rejected by the receiver.");
            var rejected = await runtime.GetSnapshotAsync();
            Expect(
                rejected.State == "degraded"
                && rejected.ErrorCode == "unsupported_content_type"
                && rejected.LastBatch?.Accepted == false
                && rejected.LastAcceptedCleanBatchAtUtc is null,
                "A rejected last batch did not immediately degrade runtime health.");

            var unknownResponse = await client.PostAsync(
                waiting.Endpoint,
                CreateJsonContent(
                    CreatePayload(
                        CreateRecord("codex.future_event", 41),
                        CreateRecord(
                            "codex.api_request",
                            41,
                            ("duration_ms", ScalarInt(10)),
                            ("http.response.status_code", ScalarInt(200))))));
            Expect(
                unknownResponse.StatusCode == HttpStatusCode.OK,
                "The forward-compatible unknown-record fixture was not accepted.");
            var unknown = await runtime.GetSnapshotAsync();
            Expect(
                unknown.State == "running"
                && unknown.ErrorCode is null
                && unknown.CompatibilityWarningCode == "unknown_optional_records"
                && unknown.LastBatch is
                {
                    UnknownRecords: 1,
                    NormalizedEvents: 1,
                    MalformedRecords: 0
                }
                && unknown.LastAcceptedCleanBatchAtUtc
                    == unknown.LastReceivedAtUtc,
                "An optional unknown record degraded or hid a valid known record.");

            var malformedPayload = CreatePayload(
                CreateRecord(
                    "codex.sse_event",
                    42,
                    ("event.kind", Scalar("response.completed")),
                    ("input_token_count", ScalarInt(100)),
                    ("cached_token_count", ScalarInt(10)),
                    ("output_token_count", ScalarInt(20)),
                    ("reasoning_token_count", ScalarInt(5)),
                    ("tool_token_count", ScalarInt(2))));
            var malformedResponse = await client.PostAsync(
                waiting.Endpoint,
                CreateJsonContent(malformedPayload));
            Expect(
                malformedResponse.StatusCode == HttpStatusCode.OK,
                "The malformed-record health fixture was not handled safely.");
            var malformed = await runtime.GetSnapshotAsync();
            Expect(
                malformed.State == "degraded"
                && malformed.ErrorCode == "last_batch_malformed_records"
                && malformed.LastBatch?.MalformedRecords == 1
                && malformed.LastAcceptedCleanBatchAtUtc is null,
                "A malformed record was hidden behind a healthy listener state.");

            var cleanResponse = await client.PostAsync(
                waiting.Endpoint,
                CreateJsonContent(
                    CreatePayload(
                        CreateRecord(
                            "codex.api_request",
                            43,
                            ("duration_ms", ScalarInt(15)),
                            ("http.response.status_code", ScalarInt(200))))));
            Expect(
                cleanResponse.StatusCode == HttpStatusCode.OK,
                "The clean recovery batch failed.");
            var recovered = await runtime.GetSnapshotAsync();
            Expect(
                recovered.State == "running"
                && recovered.ErrorCode is null
                && recovered.LastReceivedAtUtc is not null
                && recovered.LastReceivedAtUtc.Value
                    >= startupReceivedAtValue
                && recovered.LastBatch is
                {
                    Accepted: true,
                    UnknownRecords: 0,
                    MalformedRecords: 0
                }
                && recovered.LastAcceptedCleanBatchAtUtc
                    == recovered.LastReceivedAtUtc,
                "A clean successful batch did not restore official-live health.");

            timeProvider.Advance(TimeSpan.FromMinutes(6));
            var stale = await runtime.GetSnapshotAsync();
            Expect(
                stale.State == "stale"
                && stale.ListenerState == "running"
                && stale.FreshnessState == "stale"
                && stale.ErrorCode == "telemetry_stale"
                && stale.LastBatchAgeSeconds is >= 360
                && stale.LastAcceptedCleanBatchAtUtc is null,
                "A stale batch remained indistinguishable from ready live telemetry.");

            var freshAfterStaleResponse = await client.PostAsync(
                waiting.Endpoint,
                CreateJsonContent(
                    CreatePayload(
                        CreateRecord(
                            "codex.api_request",
                            44,
                            ("duration_ms", ScalarInt(20)),
                            ("http.response.status_code", ScalarInt(200))))));
            Expect(
                freshAfterStaleResponse.StatusCode == HttpStatusCode.OK,
                "The post-stale recovery batch failed.");
            var freshAfterStale = await runtime.GetSnapshotAsync();
            Expect(
                freshAfterStale.State == "running"
                && freshAfterStale.ListenerState == "running"
                && freshAfterStale.FreshnessState == "fresh"
                && freshAfterStale.LastBatchAgeSeconds == 0,
                "A fresh batch did not recover stale telemetry health.");

            var recoveredDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-official-otel");
            Expect(
                recoveredDiagnostic.State == "healthy"
                && recoveredDiagnostic.ParseErrors == 0,
                "Source diagnostics did not recover with the clean batch.");
            await runtime.GetSnapshotAsync();
            var repeatedRecoveryDiagnostic =
                (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-official-otel");
            Expect(
                repeatedRecoveryDiagnostic.UpdatedAt
                    == recoveredDiagnostic.UpdatedAt,
                "Repeated clean snapshots caused diagnostic write churn.");
        });
}

static async Task RuntimeSummaryIsRecentAndCachedAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var now = DateTimeOffset.UtcNow;
            await repository.InsertCodexOtelEventsAsync(
                new[]
                {
                    CreateDirectOtelEvent("outside-window", now.AddHours(-25)),
                    CreateDirectOtelEvent("inside-window-1", now.AddHours(-1))
                });
            await using var runtime = new CodexOtelRuntime(
                repository,
                Path.Combine(directory, "runtime-summary"),
                enabled: true,
                ReservePort(),
                new CodexOtelRuntimeOptions
                {
                    SummaryCacheDuration = TimeSpan.FromMilliseconds(120),
                    RetentionInterval = TimeSpan.FromHours(1)
                });
            await runtime.StartAsync();

            var first = await runtime.GetSnapshotAsync();
            Expect(
                first.Summary.EventCount == 1,
                "The default summary included an event older than 24 hours.");
            Expect(
                first.Summary.Since is not null
                && first.Summary.Since.Value >= now.AddHours(-24).AddSeconds(-5)
                && first.Summary.Since.Value <= now.AddHours(-24).AddSeconds(5),
                "The default summary did not declare a recent 24-hour boundary.");

            await repository.InsertCodexOtelEventsAsync(
                new[]
                {
                    CreateDirectOtelEvent(
                        "inside-window-2",
                        DateTimeOffset.UtcNow)
                });
            var cached = await runtime.GetSnapshotAsync();
            Expect(
                cached.Summary.EventCount == 1
                && cached.Summary.Since == first.Summary.Since,
                "The approximately 30-second default summary cache was bypassed.");

            await Task.Delay(180);
            var refreshed = await runtime.GetSnapshotAsync();
            Expect(
                refreshed.Summary.EventCount == 2
                && refreshed.Summary.Since > first.Summary.Since,
                "The default summary did not refresh after cache expiry.");
        });
}

static async Task RetentionPrunesAgeAndRowCapAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var defaults = new CodexOtelRuntimeOptions();
            Expect(
                defaults.RetentionAge == TimeSpan.FromDays(14)
                && defaults.InitialRetentionDelay == TimeSpan.FromMinutes(2)
                && defaults.RetentionInterval == TimeSpan.FromHours(6)
                && defaults.MaximumRetainedEvents == 250_000,
                "Production OTel retention defaults drifted from 14 days, two-minute startup grace, six hours, or 250,000 rows.");
            var now = DateTimeOffset.UtcNow;
            var events = Enumerable.Range(0, 3)
                .Select(index => CreateDirectOtelEvent(
                    $"expired-{index}",
                    now.AddDays(-20).AddMinutes(index)))
                .Concat(
                    Enumerable.Range(0, 7)
                        .Select(index => CreateDirectOtelEvent(
                            $"recent-{index}",
                            now.AddHours(-7 + index))))
                .ToArray();
            Expect(
                await repository.InsertCodexOtelEventsAsync(events) == 10,
                "The retention fixture was not inserted.");

            var result = await repository.PruneCodexOtelEventsAsync(
                now.AddDays(-14),
                maximumRows: 5);
            Expect(
                result.DeletedByAge == 3
                && result.DeletedByRowLimit == 2
                && result.RemainingRows == 5,
                "Age and row-cap deletion counts were incorrect.");
            Expect(
                await repository.CountAsync("otel_events") == 5,
                "The hard OTel row cap was not enforced.");

            await using var connection = new SqliteConnection(
                $"Data Source={Path.Combine(directory, "otel.db")}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT event_key FROM otel_events ORDER BY observed_at, event_key;";
            var keys = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    keys.Add(reader.GetString(0));
                }
            }

            Expect(
                keys.SequenceEqual(
                    Enumerable.Range(2, 5).Select(index => $"recent-{index}"),
                    StringComparer.Ordinal),
                "The row cap did not deterministically keep the newest events.");

            var repeated = await repository.PruneCodexOtelEventsAsync(
                now.AddDays(-14),
                maximumRows: 5);
            Expect(
                repeated.DeletedByAge == 0
                && repeated.DeletedByRowLimit == 0
                && repeated.RemainingRows == 5,
                "An idempotent retention pass changed bounded data.");
        });
}

static async Task RuntimeRetentionLifecycleIsBoundedAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var now = DateTimeOffset.UtcNow;
            await repository.InsertCodexOtelEventsAsync(
                Enumerable.Range(0, 2)
                    .Select(index => CreateDirectOtelEvent(
                        $"lifecycle-expired-{index}",
                        now.AddDays(-3).AddMinutes(index)))
                    .Concat(
                        Enumerable.Range(0, 5)
                            .Select(index => CreateDirectOtelEvent(
                                $"lifecycle-recent-{index}",
                                now.AddMinutes(-5 + index))))
                    .ToArray());

            await using var runtime = new CodexOtelRuntime(
                repository,
                Path.Combine(directory, "runtime-retention"),
                enabled: false,
                ReservePort(),
                new CodexOtelRuntimeOptions
                {
                    SummaryCacheDuration = TimeSpan.Zero,
                    RetentionAge = TimeSpan.FromDays(1),
                    InitialRetentionDelay = TimeSpan.Zero,
                    RetentionInterval = TimeSpan.FromMilliseconds(40),
                    MaximumRetainedEvents = 3
                });
            await runtime.StartAsync();
            await WaitUntilAsync(
                async () => await repository.CountAsync("otel_events") == 3,
                TimeSpan.FromSeconds(2));

            await runtime.StopAsync();
            Expect(
                await repository.InsertCodexOtelEventsAsync(
                    new[]
                    {
                        CreateDirectOtelEvent(
                            "after-retention-stop",
                            now.AddDays(-5))
                    }) == 1,
                "The post-stop retention fixture was not inserted.");
            await Task.Delay(150);
            Expect(
                await repository.CountAsync("otel_events") == 4,
                "Retention continued writing after its cancellation was awaited.");
        });
}

static async Task RuntimeStartupDefersHistoricalMaintenanceAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-otel-deferred-startup",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var databasePath = Path.Combine(directory, "never-opened.db");
        var repository = new TelemetryRepository(databasePath);
        await using var runtime = new CodexOtelRuntime(
            repository,
            Path.Combine(directory, "runtime"),
            enabled: false,
            ReservePort(),
            new CodexOtelRuntimeOptions
            {
                InitialRetentionDelay = TimeSpan.FromMinutes(2)
            });

        await runtime.StartAsync(
            CancellationToken.None,
            loadHistoricalSummary: false);
        await Task.Delay(100);
        Expect(
            !File.Exists(databasePath),
            "Deferred OTel startup opened the historical database before product demand.");
        await runtime.StopAsync();
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

static async Task LargeBatchDoesNotStarveJsonlWritesAsync()
{
    await WithRepositoryAsync(
        async (repository, _) =>
        {
            var records = Enumerable.Range(0, 2048)
                .Select(index => CreateRecord(
                    "codex.api_request",
                    index,
                    ("duration_ms", ScalarInt(index + 1)),
                    ("http.response.status_code", ScalarInt(200))))
                .ToArray();
            var payload = CreatePayload(records);
            var receiver = new CodexOtelReceiver(
                repository,
                new CodexOtelReceiverOptions
                {
                    MaximumRequestBodyBytes = 16 * 1024 * 1024,
                    MaximumRecordsPerRequest = 2048,
                    MaximumAttributesPerRecord = 64
                });
            var start = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = Stopwatch.StartNew();
            var otelWrite = Task.Run(
                async () =>
                {
                    await start.Task;
                    return await ReceiveAsync(receiver, payload);
                });
            var jsonlWrite = Task.Run(
                async () =>
                {
                    await start.Task;
                    var inserted = 0;
                    for (var index = 0; index < 256; index++)
                    {
                        var usage = new TokenUsage(
                            index + 1,
                            0,
                            0,
                            1,
                            0,
                            index + 2);
                        var observedAt = DateTimeOffset.UtcNow.AddMilliseconds(index);
                        if (await repository.InsertTokenSampleAsync(
                                new TokenSample(
                                    $"jsonl-concurrent-{index}",
                                    "codex",
                                    "jsonl-concurrent-session",
                                    observedAt,
                                    usage,
                                    usage,
                                    false,
                                    ProvenanceGrade.LocalExact)
                                {
                                    LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                                        "codex",
                                        "jsonl-concurrent-session",
                                        index),
                                    TokenOrdinal = index,
                                    SemanticFingerprint =
                                        EventKeyFactory.CreateTokenSemanticFingerprint(
                                            observedAt,
                                            usage,
                                            usage,
                                            null)
                                }))
                        {
                            inserted++;
                        }
                    }

                    return inserted;
                });
            start.SetResult(true);
            await Task.WhenAll(otelWrite, jsonlWrite);
            timer.Stop();

            var otelResult = await otelWrite;
            Expect(
                otelResult.Accepted
                && otelResult.InsertedEvents == 2048
                && await jsonlWrite == 256,
                "Concurrent OTel and JSONL writes lost records or timed out.");
            Expect(
                await repository.CountAsync("otel_events") == 2048
                && await repository.CountAsync("token_samples") == 256,
                "Concurrent writer counts did not match committed inputs.");
            Expect(
                timer.Elapsed < TimeSpan.FromSeconds(30),
                "The bounded OTel writer held SQLite long enough to starve JSONL writes.");

            var retry = await ReceiveAsync(receiver, payload);
            Expect(
                retry.Accepted
                && retry.InsertedEvents == 0
                && retry.DuplicateEvents == 2048,
                "Chunked prepared OTel transactions were not request-idempotent.");
        });
}

static async Task DashboardOtelApiIsExplicitAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var sessionsRoot = Path.Combine(directory, "sessions");
            var webRoot = Path.Combine(directory, "web");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(webRoot);
            await File.WriteAllTextAsync(
                Path.Combine(webRoot, "index.html"),
                "<!doctype html><script src=\"app.js\"></script>",
                Encoding.UTF8);
            await File.WriteAllTextAsync(
                Path.Combine(webRoot, "app.js"),
                "globalThis.tokenScopeStaticSmoke = true;",
                Encoding.UTF8);
            var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
            var runtimeDirectory = Path.Combine(directory, "runtime");
            await using var runtime = new CodexOtelRuntime(
                repository,
                runtimeDirectory,
                enabled: true,
                ReservePort());
            await runtime.StartAsync();
            await settings.SaveAsync(
                settings.Current with
                {
                    CodexOtelEnabled = true,
                    CodexOtelPort = runtime.Port
                });
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false
                },
                new TelemetryIngestor(new CodexEventParser(), repository),
                repository);
            var secret = (
                await File.ReadAllTextAsync(
                    Path.Combine(runtimeDirectory, "otel-receiver.secret")))
                .Trim();
            var codexHome = Path.Combine(directory, "codex-home");
            Directory.CreateDirectory(codexHome);
            await File.WriteAllTextAsync(
                Path.Combine(codexHome, "config.toml"),
                CodexOtelConfigSnippet.Create(runtime.Port, secret),
                Encoding.UTF8);
            var configurationInspector = new CodexOtelConfigurationInspector(
                codexHome,
                new CodexCliExecutableResolver(
                    new CodexCliResolverOptions
                    {
                        ExplicitFallbackPath = Path.Combine(
                            directory,
                            "WindowsApps",
                            "codex.exe"),
                        LocalApplicationDataDirectory =
                            Path.Combine(directory, "empty-local-app-data"),
                        PathEnvironment = string.Empty,
                        DiscoverRunningProcesses = false
                    }));
            await using var dashboard = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                runtime,
                configurationInspector);
            await dashboard.StartAsync();

            using var client = new HttpClient { BaseAddress = dashboard.BaseUri };
            var liveness = await client.GetAsync("health");
            liveness.EnsureSuccessStatusCode();
            var livenessText = await liveness.Content.ReadAsStringAsync();
            Expect(
                livenessText.Contains("\"status\":\"ok\"", StringComparison.Ordinal)
                && livenessText.Contains("\"provider\":\"codex\"", StringComparison.Ordinal)
                && livenessText.Contains("\"kind\":\"liveness\"", StringComparison.Ordinal)
                && !livenessText.Contains("\"database\"", StringComparison.Ordinal),
                "Unauthenticated liveness was not clearly separated from operational health.");
            var staticAsset = await client.GetAsync("app.js");
            staticAsset.EnsureSuccessStatusCode();
            Expect(
                staticAsset.Headers.CacheControl?.NoStore == true
                && staticAsset.Headers.CacheControl?.Private == true
                && staticAsset.Headers.Pragma.Any(
                    static value =>
                        string.Equals(
                            value.Name,
                            "no-cache",
                            StringComparison.OrdinalIgnoreCase)),
                "Static dashboard resources could remain stale in an existing browser tab.");
            var unauthorized = await client.GetAsync("api/v1/otel/status");
            Expect(
                unauthorized.StatusCode == HttpStatusCode.Unauthorized,
                "OTel status accepted an unauthenticated request.");
            var unauthorizedHealth = await client.GetAsync("api/v1/health");
            Expect(
                unauthorizedHealth.StatusCode == HttpStatusCode.Unauthorized,
                "Operational health accepted an unauthenticated request.");
            var unauthorizedRetention = await client.GetAsync(
                "api/v1/quota/retention/preview");
            Expect(
                unauthorizedRetention.StatusCode == HttpStatusCode.Unauthorized,
                "Quota retention preview accepted an unauthenticated request.");
            var unauthorizedPreview = await client.PostAsync(
                "api/v1/otel/config/preview",
                null);
            Expect(
                unauthorizedPreview.StatusCode == HttpStatusCode.Unauthorized,
                "OTel configuration preview accepted an unauthenticated request.");

            var dashboardUri = dashboard.GetDashboardUri();
            const string fragmentPrefix = "#token=";
            Expect(
                dashboardUri.Fragment.StartsWith(fragmentPrefix, StringComparison.Ordinal),
                "Dashboard token was not carried in the URL fragment.");
            client.DefaultRequestHeaders.Add(
                "X-TokenScope-Token",
                dashboardUri.Fragment[fragmentPrefix.Length..]);

            var status = await client.GetAsync("api/v1/otel/status");
            status.EnsureSuccessStatusCode();
            var statusText = await status.Content.ReadAsStringAsync();
            Expect(
                status.Headers.CacheControl?.NoStore == true
                && statusText.Contains("\"state\":\"listening\"", StringComparison.Ordinal)
                && statusText.Contains("\"listenerState\":\"running\"", StringComparison.Ordinal)
                && statusText.Contains("\"freshnessState\":\"no_data\"", StringComparison.Ordinal)
                && statusText.Contains("\"lastBatchAgeSeconds\":null", StringComparison.Ordinal)
                && statusText.Contains("\"compatibilityWarningCode\":null", StringComparison.Ordinal)
                && statusText.Contains("\"lastRejectedRequestAtUtc\":null", StringComparison.Ordinal)
                && statusText.Contains("\"lastRejectedRequestCode\":null", StringComparison.Ordinal)
                && statusText.Contains("\"rejectedRequestCount\":0", StringComparison.Ordinal)
                && statusText.Contains("\"evidenceState\":\"listening\"", StringComparison.Ordinal)
                && statusText.Contains("\"configurationOwnership\":\"user_owned\"", StringComparison.Ordinal)
                && statusText.Contains("\"configurationMutationAllowed\":false", StringComparison.Ordinal)
                && statusText.Contains("\"evidenceProvenance\":\"StaleOrUnknown\"", StringComparison.Ordinal)
                && statusText.Contains(
                    "\"authorizationState\":\"bearer\"",
                    StringComparison.Ordinal)
                && statusText.Contains(
                    "\"configPath\":",
                    StringComparison.Ordinal)
                && !statusText.Contains(secret, StringComparison.Ordinal),
                "OTel waiting status omitted integration diagnostics or leaked its bearer secret.");

            var officialActivity = await client.GetAsync("api/v1/account/activity");
            officialActivity.EnsureSuccessStatusCode();
            using (var activityDocument = JsonDocument.Parse(
                       await officialActivity.Content.ReadAsStringAsync()))
            {
                var root = activityDocument.RootElement;
                Expect(
                    root.GetProperty("state").GetString() == "unavailable"
                    && root.GetProperty("failureCode").GetString()
                        == "runtime_unavailable"
                    && root.GetProperty("source").GetString()
                        == OfficialAccountActivitySnapshot.SourceId
                    && root.GetProperty("provenance").GetInt32()
                        == (int)ProvenanceGrade.StaleOrUnknown,
                    "Unavailable official account activity was presented as live evidence.");
            }

            var operationalHealth = await client.GetAsync("api/v1/health");
            operationalHealth.EnsureSuccessStatusCode();
            using (var healthDocument = JsonDocument.Parse(
                       await operationalHealth.Content.ReadAsStringAsync()))
            {
                var root = healthDocument.RootElement;
                Expect(
                    root.GetProperty("kind").GetString() == "operational"
                    && root.GetProperty("provider").GetString() == "codex"
                    && root.GetProperty("core").TryGetProperty("state", out _)
                    && root.GetProperty("optional").TryGetProperty("state", out _)
                    && root.GetProperty("database").GetProperty("readable").GetBoolean()
                    && root.GetProperty("quota").GetProperty("state").GetString() == "waiting"
                    && root.GetProperty("quota").GetProperty("freshness").GetString() == "unknown"
                    && root.GetProperty("otel").GetProperty("listenerState").GetString() == "running"
                    && root.GetProperty("otel").GetProperty("freshnessState").GetString() == "no_data",
                    "Operational health omitted core/optional, database, quota, or OTel state.");
            }

            var retention = await client.GetAsync("api/v1/quota/retention/preview");
            retention.EnsureSuccessStatusCode();
            using (var retentionDocument = JsonDocument.Parse(
                       await retention.Content.ReadAsStringAsync()))
            {
                var root = retentionDocument.RootElement;
                Expect(
                    root.GetProperty("policyVersion").GetString()
                        == TelemetryRepository.QuotaRetentionPolicyVersion
                    && root.GetProperty("totalRows").GetInt64() == 0
                    && root.GetProperty("eligibleDeleteRows").GetInt64() == 0
                    && !root.GetProperty("destructiveActionExecuted").GetBoolean()
                    && root.GetProperty("backupRequiredBeforePurge").GetBoolean(),
                    "Authenticated quota retention preview was not read-only or complete.");
            }

            var config = await client.PostAsync("api/v1/otel/config-snippet", null);
            config.EnsureSuccessStatusCode();
            var configText = await config.Content.ReadAsStringAsync();
            Expect(
                configText.Contains("log_user_prompt = false", StringComparison.Ordinal)
                && configText.Contains("Bearer " + secret, StringComparison.Ordinal)
                && configText.Contains("\"restartRequired\":true", StringComparison.Ordinal),
                "The explicit OTel config response was incomplete.");

            var configPath = Path.Combine(codexHome, "config.toml");
            const string originalConfig =
                "model = \"gpt-test\"\n\n[features]\nshell_tool = true\n";
            await File.WriteAllTextAsync(
                configPath,
                originalConfig,
                Encoding.UTF8);
            var previewResponse = await client.PostAsync(
                "api/v1/otel/config/preview",
                null);
            var previewText = await previewResponse.Content.ReadAsStringAsync();
            Expect(
                previewResponse.StatusCode == HttpStatusCode.OK
                && previewText.Contains("\"state\":\"ready\"", StringComparison.Ordinal)
                && previewText.Contains("Bearer ***", StringComparison.Ordinal)
                && !previewText.Contains(secret, StringComparison.Ordinal)
                && await File.ReadAllTextAsync(configPath, Encoding.UTF8)
                    == originalConfig,
                "The authenticated preview was incomplete, leaked its bearer secret, or mutated config.toml.");
            using var previewDocument = JsonDocument.Parse(previewText);
            var originalSha256 = previewDocument.RootElement
                .GetProperty("originalSha256")
                .GetString();
            Expect(
                originalSha256?.Length == 64,
                "The OTel preview omitted its optimistic-concurrency hash.");

            var unconfirmedApply = await client.PostAsJsonAsync(
                "api/v1/otel/config/apply",
                new
                {
                    expectedOriginalSha256 = originalSha256,
                    confirmed = false
                });
            Expect(
                unconfirmedApply.StatusCode == HttpStatusCode.BadRequest
                && !(await unconfirmedApply.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal),
                "The OTel apply endpoint did not require explicit confirmation.");

            var staleApply = await client.PostAsJsonAsync(
                "api/v1/otel/config/apply",
                new
                {
                    expectedOriginalSha256 = new string('A', 64),
                    confirmed = true
                });
            Expect(
                staleApply.StatusCode == HttpStatusCode.Conflict
                && !(await staleApply.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal),
                "The OTel apply endpoint accepted a stale preview hash or leaked its secret.");

            var applyResponse = await client.PostAsJsonAsync(
                "api/v1/otel/config/apply",
                new
                {
                    expectedOriginalSha256 = originalSha256,
                    confirmed = true
                });
            var applyText = await applyResponse.Content.ReadAsStringAsync();
            Expect(
                applyResponse.StatusCode == HttpStatusCode.OK
                && applyText.Contains("\"state\":\"applied\"", StringComparison.Ordinal)
                && applyText.Contains("\"restartRequired\":true", StringComparison.Ordinal)
                && !applyText.Contains(secret, StringComparison.Ordinal),
                "The guarded OTel apply failed or exposed the bearer secret.");
            using var applyDocument = JsonDocument.Parse(applyText);
            var backupPath = applyDocument.RootElement
                .GetProperty("backupPath")
                .GetString();
            var appliedSha256 = applyDocument.RootElement
                .GetProperty("currentSha256")
                .GetString();
            Expect(
                backupPath is not null
                && File.Exists(backupPath)
                && appliedSha256?.Length == 64
                && (await File.ReadAllTextAsync(configPath, Encoding.UTF8))
                    .Contains("Bearer " + secret, StringComparison.Ordinal),
                "The OTel apply did not create a rollback point or write the active receiver configuration.");

            var unconfirmedRollback = await client.PostAsJsonAsync(
                "api/v1/otel/config/rollback",
                new
                {
                    backupPath,
                    expectedCurrentSha256 = appliedSha256,
                    confirmed = false
                });
            Expect(
                unconfirmedRollback.StatusCode == HttpStatusCode.BadRequest
                && !(await unconfirmedRollback.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal),
                "The OTel rollback endpoint did not require explicit confirmation.");

            var staleRollback = await client.PostAsJsonAsync(
                "api/v1/otel/config/rollback",
                new
                {
                    backupPath,
                    expectedCurrentSha256 = new string('A', 64),
                    confirmed = true
                });
            Expect(
                staleRollback.StatusCode == HttpStatusCode.Conflict
                && !(await staleRollback.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal)
                && (await File.ReadAllTextAsync(configPath, Encoding.UTF8))
                    .Contains("Bearer " + secret, StringComparison.Ordinal),
                "The OTel rollback endpoint accepted a stale current hash or leaked its secret.");

            var rollbackResponse = await client.PostAsJsonAsync(
                "api/v1/otel/config/rollback",
                new
                {
                    backupPath,
                    expectedCurrentSha256 = appliedSha256,
                    confirmed = true
                });
            var rollbackText = await rollbackResponse.Content.ReadAsStringAsync();
            Expect(
                rollbackResponse.StatusCode == HttpStatusCode.OK
                && rollbackText.Contains("\"state\":\"rolled_back\"", StringComparison.Ordinal)
                && !rollbackText.Contains(secret, StringComparison.Ordinal)
                && await File.ReadAllTextAsync(configPath, Encoding.UTF8)
                    == originalConfig,
                "The guarded OTel rollback failed, leaked its secret, or did not restore the original.");

            var pendingPort = runtime.Port == 65535 ? 65534 : runtime.Port + 1;
            await settings.SaveAsync(
                settings.Current with
                {
                    CodexOtelEnabled = true,
                    CodexOtelPort = pendingPort
                });
            var pendingStatus = await client.GetAsync("api/v1/otel/status");
            pendingStatus.EnsureSuccessStatusCode();
            var pendingStatusText = await pendingStatus.Content.ReadAsStringAsync();
            Expect(
                pendingStatusText.Contains("\"restartRequired\":true", StringComparison.Ordinal)
                && pendingStatusText.Contains(
                    $"\"configuredPort\":{pendingPort}",
                    StringComparison.Ordinal),
                "A pending receiver port change was not exposed.");
            var staleConfig = await client.PostAsync("api/v1/otel/config-snippet", null);
            Expect(
                staleConfig.StatusCode == HttpStatusCode.Conflict
                && !(await staleConfig.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal),
                "The dashboard emitted a stale-port OTel secret before TokenScope restart.");
            var stalePreview = await client.PostAsync(
                "api/v1/otel/config/preview",
                null);
            var staleWizardApply = await client.PostAsJsonAsync(
                "api/v1/otel/config/apply",
                new
                {
                    expectedOriginalSha256 = new string('A', 64),
                    confirmed = true
                });
            Expect(
                stalePreview.StatusCode == HttpStatusCode.Conflict
                && staleWizardApply.StatusCode == HttpStatusCode.Conflict
                && !(await stalePreview.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal)
                && !(await staleWizardApply.Content.ReadAsStringAsync())
                    .Contains(secret, StringComparison.Ordinal),
                "The OTel wizard ignored a configured/runtime port mismatch or leaked its secret.");
        });
}

static async Task DashboardRejectsDegradedOtelConfigAsync()
{
    await WithRepositoryAsync(
        async (repository, directory) =>
        {
            var sessionsRoot = Path.Combine(directory, "degraded-sessions");
            var webRoot = Path.Combine(directory, "degraded-web");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(webRoot);

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var runtimeDirectory = Path.Combine(directory, "degraded-runtime");
                await using var runtime = new CodexOtelRuntime(
                    repository,
                    runtimeDirectory,
                    enabled: true,
                    port);
                await runtime.StartAsync();
                var runtimeStatus = await runtime.GetSnapshotAsync();
                Expect(
                    runtimeStatus.State == "degraded"
                    && runtimeStatus.ErrorCode == "port_unavailable",
                    "The degraded-dashboard fixture did not hold the OTel port.");

                var settings = new SettingsStore(
                    Path.Combine(directory, "degraded-settings.json"));
                await settings.SaveAsync(
                    settings.Current with
                    {
                        CodexOtelEnabled = true,
                        CodexOtelPort = port
                    });
                await using var collector = new CodexCollector(
                    new CodexCollectorOptions
                    {
                        SessionsRoot = sessionsRoot,
                        CaptureMessageContent = false,
                        EnableFileSystemWatcher = false
                    },
                    new TelemetryIngestor(new CodexEventParser(), repository),
                    repository);
                await using var dashboard = new LocalDashboardHost(
                    repository,
                    collector,
                    settings,
                    new CodexProcessMonitor(),
                    webRoot,
                    runtime);
                await dashboard.StartAsync();

                using var client = new HttpClient
                {
                    BaseAddress = dashboard.BaseUri
                };
                var dashboardUri = dashboard.GetDashboardUri();
                const string fragmentPrefix = "#token=";
                client.DefaultRequestHeaders.Add(
                    "X-TokenScope-Token",
                    dashboardUri.Fragment[fragmentPrefix.Length..]);
                var secret = (
                    await File.ReadAllTextAsync(
                        Path.Combine(
                            runtimeDirectory,
                            "otel-receiver.secret")))
                    .Trim();

                var response = await client.PostAsync(
                    "api/v1/otel/config-snippet",
                    null);
                var responseText = await response.Content.ReadAsStringAsync();
                Expect(
                    response.StatusCode
                        == HttpStatusCode.ServiceUnavailable
                    && response.Headers.CacheControl?.NoStore == true,
                    "The dashboard did not fail closed on a degraded same-port runtime.");
                Expect(
                    !responseText.Contains(secret, StringComparison.Ordinal)
                    && responseText.Contains(
                        "port_unavailable",
                        StringComparison.Ordinal),
                    "The degraded config response leaked its secret or hid the diagnostic.");
                var preview = await client.PostAsync(
                    "api/v1/otel/config/preview",
                    null);
                var apply = await client.PostAsJsonAsync(
                    "api/v1/otel/config/apply",
                    new
                    {
                        expectedOriginalSha256 = new string('A', 64),
                        confirmed = true
                    });
                Expect(
                    preview.StatusCode == HttpStatusCode.ServiceUnavailable
                    && apply.StatusCode == HttpStatusCode.ServiceUnavailable
                    && !(await preview.Content.ReadAsStringAsync())
                        .Contains(secret, StringComparison.Ordinal)
                    && !(await apply.Content.ReadAsStringAsync())
                        .Contains(secret, StringComparison.Ordinal),
                    "The OTel wizard operated while the receiver was not listening: "
                    + $"preview={(int)preview.StatusCode}, apply={(int)apply.StatusCode}.");
            }
            finally
            {
                listener.Stop();
            }
        });
}

static async Task<CodexOtelIngestResult> ReceiveAsync(
    CodexOtelReceiver receiver,
    byte[] payload)
{
    await using var body = new MemoryStream(payload, writable: false);
    return await receiver.ReceiveJsonAsync(
        body,
        payload.Length,
        "application/json",
        null);
}

static ByteArrayContent CreateJsonContent(byte[] payload)
{
    var content = new ByteArrayContent(payload);
    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    return content;
}

static byte[] CreateOfficialPayload()
{
    return CreatePayload(
        CreateRecord(
            "codex.conversation_starts",
            0,
            ("provider_name", Scalar("openai")),
            ("reasoning_effort", Scalar("high")),
            ("context_window", ScalarInt(258400)),
            ("approval_policy", Scalar("on-request")),
            ("sandbox_policy", Scalar("workspace-write"))),
        CreateRecord(
            "codex.api_request",
            1,
            ("duration_ms", Scalar("321")),
            ("http.response.status_code", ScalarInt(200)),
            ("attempt", ScalarInt(1))),
        CreateRecord(
            "codex.sse_event",
            2,
            ("event.kind", Scalar("response.completed")),
            ("input_token_count", Scalar("100")),
            ("cached_token_count", ScalarInt(40)),
            ("cache_write_token_count", ScalarInt(5)),
            ("output_token_count", Scalar("25")),
            ("reasoning_token_count", ScalarInt(10)),
            // Current openai/codex maps usage.total_tokens to this historically
            // named field in SessionTelemetry::sse_event_completed.
            ("tool_token_count", Scalar("125")),
            ("ttft_ms", ScalarInt(88))),
        CreateRecord(
            "codex.user_prompt",
            3,
            ("prompt_length", ScalarInt(17)),
            ("prompt", Scalar(BodySecret))),
        CreateRecord(
            "codex.tool_decision",
            4,
            ("tool_name", Scalar("functions.exec_command")),
            ("call_id", Scalar("call_abc-123")),
            ("decision", Scalar("approved")),
            ("source", Scalar("user"))),
        CreateRecord(
            "codex.tool_result",
            5,
            ("tool_name", Scalar("functions.exec_command")),
            ("call_id", Scalar("call_abc-123")),
            ("duration_ms", ScalarInt(45)),
            ("success", ScalarBool(true)),
            ("arguments", Scalar(BodySecret)),
            ("output", Scalar(BodySecret))),
        CreateRecord(
            "codex.websocket_request",
            6,
            ("duration_ms", ScalarInt(12)),
            ("success", Scalar("true"))),
        CreateRecord(
            "codex.websocket_event",
            7,
            ("event.kind", Scalar("response.completed")),
            ("duration_ms", ScalarInt(9)),
            ("success", ScalarBool(true)),
            ("input_token_count", ScalarInt(30)),
            ("cached_token_count", Scalar("15")),
            ("output_token_count", ScalarInt(7)),
            ("reasoning_token_count", ScalarInt(2)),
            ("tool_token_count", ScalarInt(37))));
}

static byte[] CreatePayload(params Dictionary<string, object?>[] records)
{
    var payload = new Dictionary<string, object?>
    {
        ["resourceLogs"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["resource"] = new Dictionary<string, object?>
                {
                    ["attributes"] = Array.Empty<object>()
                },
                ["scopeLogs"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["scope"] = new Dictionary<string, object?>
                        {
                            ["name"] = "codex_otel.log_only"
                        },
                        ["logRecords"] = records
                    }
                }
            }
        }
    };
    return JsonSerializer.SerializeToUtf8Bytes(payload);
}

static Dictionary<string, object?> CreateRecord(
    string eventName,
    int offsetMilliseconds,
    params (string Key, Dictionary<string, object?> Value)[] fields)
{
    var timestamp = new DateTimeOffset(2026, 7, 26, 1, 2, 3, TimeSpan.Zero)
        .AddMilliseconds(offsetMilliseconds);
    var attributes = new List<object>
    {
        Attribute("event.name", Scalar(eventName)),
        Attribute("event.timestamp", Scalar(timestamp.ToString("O"))),
        Attribute("conversation.id", Scalar("00000000-0000-4000-8000-00000000f001")),
        Attribute("model", Scalar("gpt-5.6")),
        Attribute("app.version", Scalar("26.721.41059"))
    };
    attributes.AddRange(fields.Select(field => Attribute(field.Key, field.Value)));
    return new Dictionary<string, object?>
    {
        ["timeUnixNano"] = ((timestamp - DateTimeOffset.UnixEpoch).Ticks * 100).ToString(),
        ["traceId"] = (offsetMilliseconds + 1).ToString("x32"),
        ["spanId"] = (offsetMilliseconds + 1).ToString("x16"),
        ["body"] = new Dictionary<string, object?> { ["stringValue"] = BodySecret },
        ["attributes"] = attributes,
        ["futureField"] = new Dictionary<string, object?> { ["nested"] = BodySecret }
    };
}

static Dictionary<string, object?> Attribute(
    string key,
    Dictionary<string, object?> value)
{
    return new Dictionary<string, object?>
    {
        ["key"] = key,
        ["value"] = value
    };
}

static Dictionary<string, object?> Scalar(string value) =>
    new() { ["stringValue"] = value };

static Dictionary<string, object?> ScalarInt(long value) =>
    new() { ["intValue"] = value.ToString() };

static Dictionary<string, object?> ScalarBool(bool value) =>
    new() { ["boolValue"] = value };

static CodexOtelEvent CreateDirectOtelEvent(
    string eventKey,
    DateTimeOffset timestamp)
{
    return new CodexOtelEvent
    {
        EventKey = eventKey,
        Timestamp = timestamp,
        EventName = "codex.api_request",
        ConversationId = "retention-and-summary-fixture",
        Success = true,
        HttpStatusCode = 200
    };
}

static async Task WaitUntilAsync(
    Func<Task<bool>> condition,
    TimeSpan timeout)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        if (await condition())
        {
            return;
        }

        await Task.Delay(20);
    }

    throw new InvalidOperationException(
        $"Condition was not satisfied within {timeout}.");
}

static async Task<int> WaitForProbeHelperProcessIdAsync(
    string pidFile,
    int occurrenceIndex)
{
    IReadOnlyList<int> processIds = [];
    await WaitUntilAsync(
        () =>
        {
            processIds = ReadProbeHelperProcessIds(pidFile);
            return Task.FromResult(processIds.Count > occurrenceIndex);
        },
        TimeSpan.FromSeconds(2));
    return processIds[occurrenceIndex];
}

static IReadOnlyList<int> ReadProbeHelperProcessIds(string pidFile)
{
    if (!File.Exists(pidFile))
    {
        return [];
    }

    try
    {
        return File.ReadAllLines(pidFile, Encoding.UTF8)
            .Select(static line =>
                int.TryParse(line.Trim(), out var processId)
                    ? processId
                    : 0)
            .Where(static processId => processId > 0)
            .ToArray();
    }
    catch (IOException)
    {
        return [];
    }
}

static IReadOnlyList<(int ProcessId, long StartedAtUnixMilliseconds)>
    ReadFakeAppServerStarts(string logPath)
{
    if (!File.Exists(logPath))
    {
        return [];
    }

    try
    {
        return File.ReadAllLines(logPath, Encoding.UTF8)
            .Select(static line => line.TrimStart('\uFEFF').Split('|'))
            .Where(static parts =>
                parts.Length == 3
                && string.Equals(parts[0], "start", StringComparison.Ordinal)
                && int.TryParse(parts[1], out _)
                && long.TryParse(parts[2], out _))
            .Select(static parts => (
                int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)))
            .ToArray();
    }
    catch (IOException)
    {
        return [];
    }
}

static IReadOnlyList<(int ProcessId, string Method, string Detail)>
    ReadFakeAppServerRequests(string logPath)
{
    if (!File.Exists(logPath))
    {
        return [];
    }

    try
    {
        return File.ReadAllLines(logPath, Encoding.UTF8)
            .Select(static line => line.TrimStart('\uFEFF').Split('|'))
            .Where(static parts =>
                parts.Length == 4
                && string.Equals(parts[0], "request", StringComparison.Ordinal)
                && int.TryParse(parts[1], out _)
                && !string.IsNullOrWhiteSpace(parts[2]))
            .Select(static parts => (
                int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                parts[2],
                parts[3]))
            .ToArray();
    }
    catch (IOException)
    {
        return [];
    }
}

static bool IsProcessAlive(int processId)
{
    try
    {
        using var process = Process.GetProcessById(processId);
        return !process.HasExited;
    }
    catch (ArgumentException)
    {
        return false;
    }
    catch (InvalidOperationException)
    {
        return false;
    }
}

static void TryTerminateProcess(int processId)
{
    try
    {
        using var process = Process.GetProcessById(processId);
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }
    }
    catch
    {
        // This is a test-only finally fallback. The assertion above remains the
        // proof that the production job object performed normal cleanup.
    }
}

static async Task WithRepositoryAsync(
    Func<TelemetryRepository, string, Task> run)
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "otel.db"));
        await repository.InitializeAsync();
        await run(repository, directory);
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        DeleteTemporaryDirectory(directory);
    }
}

static string CreateTemporaryDirectory()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-otel-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
}

static void DeleteTemporaryDirectory(string directory)
{
    const int maximumAttempts = 100;
    for (var attempt = 1; attempt <= maximumAttempts; attempt++)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            return;
        }
        catch (Exception exception) when (
            attempt < maximumAttempts
            && exception is IOException or UnauthorizedAccessException)
        {
            // Windows Defender and the image loader can briefly retain a copied
            // test apphost after WaitForExit/Dispose. Retry only this temporary
            // directory and still fail closed if access does not recover.
            Thread.Sleep(50);
        }
    }
}

// These tests as a program of their own. Started as "dotnet TokenScope.OtelSpecs.dll", the process path is dotnet itself,
// which ends at once on arguments such as --hold-probe-pipes.
static string TestAppHostPath()
{
    var path = Path.Combine(
        AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "TokenScope.OtelSpecs.exe" : "TokenScope.OtelSpecs");
    return File.Exists(path)
        ? path
        : Environment.ProcessPath
            ?? throw new InvalidOperationException("The test apphost path is unavailable.");
}

static string CopyFakeCodex(
    string destinationDirectory,
    string version,
    DateTimeOffset executableTimestamp)
{
    Directory.CreateDirectory(destinationDirectory);
    foreach (var source in Directory.EnumerateFiles(AppContext.BaseDirectory))
    {
        File.Copy(
            source,
            Path.Combine(destinationDirectory, Path.GetFileName(source)),
            overwrite: true);
    }

    var codexPath = Path.Combine(
        destinationDirectory,
        OperatingSystem.IsWindows() ? "codex.exe" : "codex");
    File.Copy(TestAppHostPath(), codexPath, overwrite: true);
    File.WriteAllText(
        Path.Combine(destinationDirectory, "fake-codex-version.txt"),
        version,
        Encoding.UTF8);
    File.SetLastWriteTimeUtc(codexPath, executableTimestamp.UtcDateTime);
    return Path.GetFullPath(codexPath);
}

static Process StartHeldFakeCodex(string executablePath)
{
    var startInfo = new ProcessStartInfo(executablePath)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden
    };
    startInfo.ArgumentList.Add("--hold-probe-pipes");
    return Process.Start(startInfo)
        ?? throw new InvalidOperationException(
            "The fake Codex lifecycle process did not start.");
}

static int ReservePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task<string> SendRawHttpAsync(int port, string request)
{
    using var client = new TcpClient();
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await client.ConnectAsync(IPAddress.Loopback, port, cancellation.Token);
    var stream = client.GetStream();
    await stream.WriteAsync(Encoding.UTF8.GetBytes(request), cancellation.Token);
    client.Client.Shutdown(SocketShutdown.Send);

    using var response = new MemoryStream();
    var buffer = new byte[4096];
    while (true)
    {
        var read = await stream.ReadAsync(buffer, cancellation.Token);
        if (read == 0)
        {
            break;
        }

        await response.WriteAsync(buffer.AsMemory(0, read), cancellation.Token);
    }

    return Encoding.ASCII.GetString(response.ToArray());
}

static void ExpectStatus(string response, int statusCode, string message)
{
    Expect(
        response.StartsWith($"HTTP/1.1 {statusCode} ", StringComparison.Ordinal),
        message + " Response: " + response.Replace("\r", "\\r").Replace("\n", "\\n"));
}

static int CountOccurrences(string value, string pattern)
{
    var count = 0;
    var offset = 0;
    while ((offset = value.IndexOf(pattern, offset, StringComparison.Ordinal)) >= 0)
    {
        count++;
        offset += pattern.Length;
    }

    return count;
}

static async Task<CodexOtelRuntimeSnapshot> WaitForRuntimeSnapshotAsync(
    CodexOtelRuntime runtime,
    Func<CodexOtelRuntimeSnapshot, bool> predicate,
    TimeSpan timeout)
{
    var deadline = Stopwatch.StartNew();
    CodexOtelRuntimeSnapshot? last = null;
    while (deadline.Elapsed < timeout)
    {
        last = await runtime.GetSnapshotAsync();
        if (predicate(last))
        {
            return last;
        }

        await Task.Delay(20);
    }

    throw new InvalidOperationException(
        "Timed out waiting for OTel runtime state. Last state: "
        + (last is null
            ? "<none>"
            : $"{last.State}/{last.ListenerState}/{last.ErrorCode ?? "none"}"));
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void ExpectThrows<TException>(Action action)
    where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static async Task ExpectThrowsAsync<TException>(Func<Task> action)
    where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

sealed class ThrowingReadStream : Stream
{
    public bool WasRead { get; private set; }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        WasRead = true;
        throw new InvalidOperationException("The oversized stream must not be read.");
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        WasRead = true;
        throw new InvalidOperationException("The oversized stream must not be read.");
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}

sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private long _utcTicks = initialUtc.UtcTicks;

    public override DateTimeOffset GetUtcNow()
    {
        return new DateTimeOffset(
            Interlocked.Read(ref _utcTicks),
            TimeSpan.Zero);
    }

    public void Advance(TimeSpan duration)
    {
        Interlocked.Add(ref _utcTicks, duration.Ticks);
    }
}
