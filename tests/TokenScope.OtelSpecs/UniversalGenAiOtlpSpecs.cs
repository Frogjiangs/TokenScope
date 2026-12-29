using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.IO;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Storage;

public static partial class UniversalGenAiOtlpSpecs
{
    private const string Secret = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Private = "NEVER_PERSIST_OTLP_BODY_8353471";
    private const string At = "1735689600000000000";
    private const string Trace = "10000000000000000000000000000001";
    private const string Parent = "1000000000000001";
    private const string Chain = "1000000000000002";
    private const string Wrapper = "1000000000000003";
    private const string Leaf = "1000000000000004";

    public static async Task RunAllAsync()
    {
        ProviderAndLimitContracts();
        SnippetContracts();

        var directory = Directory.CreateTempSubdirectory("tokenscope-genai-otel-");
        var repository = new TelemetryRepository(Path.Combine(directory.FullName, "synthetic.db"));
        try
        {
            await repository.InitializeAsync();
            await ExerciseGatewayAsync(repository);
            await CheckSignalReconciliationAsync(directory);
            await CheckDoctorAsync(repository);

            repository.ClearIdleConnectionPool();
            foreach (var file in directory.GetFiles())
            {
                var data = await File.ReadAllBytesAsync(file.FullName);
                var text = Encoding.UTF8.GetString(data);
                Require(!text.Contains(Private, StringComparison.Ordinal)
                    && !text.Contains(Secret, StringComparison.Ordinal),
                    "A request body, private attribute or credential reached SQLite.");
            }
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            directory.Delete(recursive: true);
        }
    }

    private static void ProviderAndLimitContracts()
    {
        var decoder = new UniversalOtlpNormalizer(new());
        foreach (var (raw, expected) in new[]
        {
            ("openai", "openai"), ("anthropic", "anthropic"), ("google_genai", "google"),
            ("gcp.gemini", "google"), ("aws.bedrock", "aws_bedrock"), ("gcp.vertex_ai", "gcp_vertex"),
            ("az.ai.inference", "azure_openai"), ("openrouter", "openrouter"), ("deepseek", "deepseek")
        })
        {
            var json = Traces(Span(Trace, Leaf, null, "chat", raw));
            var item = decoder.Normalize(OtelSignalKind.Traces, json).Events.Single();
            Require(item is { SchemaFamily: "genai_semconv", HarnessId: "otlp:my_agent" }
                && item.BillingProviderId == expected && item.Usage is
                {
                    ModelRaw: "actual-model", SessionId: "conversation-1", AgentName: "assistant",
                    FreshInputTokens: 67, CachedInputTokens: 30, CacheWrite5mTokens: 3,
                    OutputTokens: 20, ReasoningOutputTokens: 4, TotalTokens: 120,
                    HarnessSourceTier: HarnessSourceTier.VerifiedOtlpGenAi
                }, "GenAI resource, provider, model or inclusive token mapping failed for " + raw);
        }

        var bounded = new UniversalOtlpNormalizer(new() { MaximumRecordsPerRequest = 1 });
        var tooMany = bounded.Normalize(OtelSignalKind.Metrics, Metrics());
        Require(tooMany.ErrorCode == "record_limit_exceeded" && tooMany.Events.Count == 0,
            "A metric envelope bypassed the per-request data point budget.");
        var malformed = decoder.Normalize(OtelSignalKind.Logs, Logs(LogGroup("claude-code",
            Log(Attr("input_tokens", -1), Attr("output_tokens", 9)))));
        Require(malformed.MalformedRecords == 1 && malformed.Events.Count == 0,
            "A negative usage counter was charged.");
        var privateOnly = decoder.Normalize(OtelSignalKind.Logs, Logs(LogGroup("custom",
            Log(Attr("event.name", "gen_ai.prompt"), Attr("gen_ai.prompt", Private)))));
        Require(privateOnly.Events.Count == 0 && !JsonSerializer.Serialize(privateOnly).Contains(Private),
            "An unmetered prompt became a diagnostic event.");
    }

    private static async Task ExerciseGatewayAsync(TelemetryRepository repository)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var receiver = new CodexOtelReceiver(repository);
        await using var host = new CodexOtelHttpHost(receiver, port, Secret);
        await host.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = host.BaseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };

        var spans = Traces(
            Span(Trace, Leaf, Wrapper, "chat", "openrouter"),
            new { traceId = Trace, spanId = Wrapper, parentSpanId = Chain, name = Private },
            Span(Trace, Chain, Parent, "chain", "openrouter"),
            Span(Trace, Parent, null, "invoke_agent", "openrouter"),
            Span("20000000000000000000000000000002", Parent, null, "invoke_agent", "anthropic"));
        await PostAsync(client, "traces", Gzip(spans), gzip: true, chunked: true, alternate: true);
        Require(receiver.LastResult is { Accepted: true, InsertedEvents: 4 }
            && host.CodexStatus.LastBatch is null, "Traces changed official Codex liveness.");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events
            WHERE supersede_state='superseded_by_higher_tier' AND superseded_by_key IS NOT NULL
              AND operation_name IN ('invoke_agent','chain');
            """) == 2, "An ancestor survived the leaf, or a different trace was suppressed.");
        Require(await ScalarAsync(repository, """
            SELECT sum(total_tokens) FROM harness_usage_events WHERE supersede_state='active';
            """) == 240, "Trace ancestry double-counted usage or merged unrelated traces.");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM otel_events
            WHERE signal_kind='span' AND schema_family='genai_semconv' AND harness_id='otlp:my_agent'
              AND service_name='proxy' AND service_version='1.2.3' AND total_tokens IS NULL
              AND superseded_by_key IS NOT NULL;
            """) == 2, "The parent diagnostic retained chargeable usage or lost its provenance.");

        await PostAsync(client, "traces", spans);
        Require(receiver.LastResult is { InsertedEvents: 0, DuplicateEvents: 4 },
            "An identical uncompressed trace export bypassed deduplication.");

        await PostAsync(client, "metrics", Metrics());
        Require(await ScalarAsync(repository, """
            SELECT sum(total_tokens) FROM harness_usage_events
            WHERE harness_id='otlp:metric_agent' AND supersede_state='active';
            """) == 97, "Metric points were lost or a cumulative snapshot was charged twice.");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM otel_events WHERE signal_kind='metric' AND schema_family='genai_semconv';
            """) == 3, "Token metric histogram, sum or cumulative diagnostic was missing.");
        Require(await ScalarAsync(repository, "SELECT count(*) FROM harness_registry WHERE instance_slot='otlp';") == 2
            && host.CodexStatus.LastBatch is null, "OTLP registration or liveness separation failed.");

        var logs = Logs(
            LogGroup("codex_cli_rs", Log(
                Attr("event.name", "codex.sse_event"), Attr("conversation.id", "synthetic-codex"),
                Attr("event.kind", "response.completed"), Attr("input_token_count", 10),
                Attr("output_token_count", 2), Attr("tool_token_count", 12))),
            LogGroup("claude-code", Log(
                Attr("event.name", "claude_code.api_request"), Attr("session.id", "claude-1"),
                Attr("model", "claude-synthetic"), Attr("input_tokens", 50), Attr("output_tokens", 10),
                Attr("cache_read_tokens", 11), Attr("cache_creation_tokens", 4),
                Attr("cost_usd", 0.125), Attr("duration_ms", 82), Attr("server.address", "bedrock-runtime.us-east-1.amazonaws.com"))),
            LogGroup("gemini-cli", Log(
                Attr("session.id", "gemini-1"), Attr("model", "gemini-synthetic"),
                Attr("input_token_count", 100), Attr("output_token_count", 20),
                Attr("cached_content_token_count", 35), Attr("thoughts_token_count", 6),
                Attr("tool_token_count", 2), Attr("total_token_count", 128))),
            LogGroup("custom", Log(
                Attr("event.name", "gen_ai.client.inference.operation.details"), Attr("gen_ai.system", "deepseek"),
                Attr("gen_ai.request.model", "deepseek-synthetic"), Attr("gen_ai.usage.input_tokens", 19),
                Attr("gen_ai.usage.output_tokens", 5), Attr("gen_ai.usage.cache_read", 3),
                Attr("gen_ai.usage.cache_creation", 2))));

        await PostAsync(client, "logs", Gzip(logs), gzip: true);
        Require(receiver.LastResult is { InsertedEvents: 4, MalformedRecords: 0, UnknownRecords: 0 },
            "A mixed log batch did not route each record independently.");
        var summary = await repository.GetCodexOtelSummaryAsync();
        Require(summary.EventCount == 1 && summary.Usage.ReportedTotalTokens == 12
            && await repository.CountAsync("token_samples") == 0 && await repository.CountAsync("sessions") == 0,
            "Foreign signals polluted the Codex summary or authoritative JSONL tables.");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM otel_events WHERE signal_kind='log' AND (
                (schema_family='codex_otel' AND billing_provider_id='openai' AND harness_id='codex_cli') OR
                (schema_family='claude_otel' AND billing_provider_id='aws_bedrock' AND duration_ms=82 AND cost_usd=0.125) OR
                (schema_family='gemini_otel' AND billing_provider_id='google' AND total_tokens=128) OR
                (schema_family='genai_semconv' AND billing_provider_id='deepseek' AND model='deepseek-synthetic'));
            """) == 4, "A dedicated log route, provider or numeric field was missing.");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events WHERE supersede_state='active' AND harness_source_tier=20 AND (
                (harness_id='claude_code' AND input_tokens=50 AND cached_input_tokens=11 AND cache_write_5m_tokens=4
                    AND output_tokens=10 AND total_tokens=75) OR
                (harness_id='gemini_cli' AND input_tokens=67 AND cached_input_tokens=35
                    AND output_tokens=26 AND reasoning_output_tokens=6 AND total_tokens=128) OR
                (harness_id='otlp:custom' AND input_tokens=14 AND total_tokens=24));
            """) == 3, "Cache or reasoning tokens were counted incorrectly.");
        var official = host.CodexStatus.LastBatch;
        await PostAsync(client, "metrics", Metrics());
        Require(official is { TotalRecords: 1, NormalizedEvents: 1, InsertedEvents: 1 }
            && host.CodexStatus.LastBatch == official
            && !JsonSerializer.Serialize(host.Status).Contains(Private), "A foreign export replaced Codex status or leaked text.");

        await PostAsync(client, "logs", Logs(LogGroup("codex", Log(
            Attr("event.name", "codex.api_request"), Attr("conversation.id", "synthetic-codex"))),
            LogGroup("claude-code", Log(Attr("input_tokens", -1)))));
        Require(host.Status.LastBatch is { MalformedRecords: 1 }
            && host.CodexStatus.LastBatch is { MalformedRecords: 0, InsertedEvents: 1, State: "accepted" },
            "A malformed foreign record degraded the Codex batch.");

        var nativeStore = new HarnessUsageStore(repository.DatabasePath);
        await nativeStore.UpsertRegistryEntryAsync(new HarnessRegistryEntry(
            HarnessIds.ClaudeCode, "windows", "Claude Code", HarnessSourceTier.NativeResponseLedger,
            HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active, HarnessPlatformEnvs.Windows,
            null, null, DateTimeOffset.UtcNow));
        await PostAsync(client, "logs", Logs(LogGroup("claude-code", Log(
            Attr("session.id", "native-stale"), Attr("model", "deepseek-chat"),
            Attr("input_tokens", 30), Attr("output_tokens", 2)))));
        Require(await ScalarAsync(repository, """
            SELECT sum(total_tokens) FROM harness_usage_events
            WHERE session_id='native-stale' AND supersede_state='active';
            """) == 32, "A stale active registry row was mistaken for current native coverage.");

        repository.CurrentHarnessCoverage = () => new HarnessDedupContext
        {
            ActiveTier1ByPlatform = new HashSet<(string, string)>
            {
                (HarnessIds.ClaudeCode, HarnessPlatformEnvs.Windows)
            }
        };
        await PostAsync(client, "logs", Logs(LogGroup("claude-code", Log(
            Attr("session.id", "native-active"), Attr("model", "deepseek-chat"),
            Attr("input_tokens", 30), Attr("output_tokens", 2)))));
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events
            WHERE session_id='native-active' AND billing_provider_id='deepseek'
              AND harness_id='claude_code' AND supersede_state='corroboration_only';
            """) == 1, "An active native ledger did not take precedence over OTLP.");

        await CheckProtocolAsync(client, port, host);
        Require(await ScalarAsync(repository, "PRAGMA user_version;") == 12,
            "OTLP extensions changed the database compatibility version.");
    }

    private static async Task CheckProtocolAsync(HttpClient client, int port, CodexOtelHttpHost host)
    {
        var json = """{"resourceLogs":[]}"""u8.ToArray();
        await PostAsync(client, "logs", json, HttpStatusCode.UnsupportedMediaType, gzip: true);
        await PostAsync(client, "logs", json, HttpStatusCode.UnsupportedMediaType, protobuf: true);
        Require(host.Status.LastRejectedRequestCode == "protobuf_requires_http_json",
            "A protobuf exporter received no actionable rejection code.");
        await PostAsync(client, "logs", json, HttpStatusCode.Unauthorized, alternate: true, secret: Secret + "x");
        await PostAsync(client, "traces", json, HttpStatusCode.BadRequest);

        var padded = new byte[8 * 1024 * 1024 + 1];
        Array.Fill(padded, (byte)' ');
        json.CopyTo(padded, 0);
        await PostAsync(client, "logs", Gzip(padded.AsSpan(0, padded.Length - 1)), gzip: true);
        await PostAsync(client, "logs", Gzip(padded), HttpStatusCode.RequestEntityTooLarge, gzip: true);

        var prefix = $"POST /v1/logs HTTP/1.1\r\nHost: localhost:{port}\r\n"
            + $"Content-Type: application/json\r\nX-TokenScope-Token: {Secret}\r\n";
        var chunked = prefix + "Transfer-Encoding: chunked\r\n";
        var text = Encoding.ASCII.GetString(json);
        await RawAsync(port, chunked + $"\r\n3\r\n{text[..3]}\r\n{text.Length - 3:X}\r\n{text[3..]}\r\n0\r\n\r\n", 200);
        await RawAsync(port, chunked + "Content-Length: 0\r\n\r\n0\r\n\r\n", 400);
        await RawAsync(port, chunked + "\r\n1\r\n{\r\n100000\r\n", 413);
        await RawAsync(port, chunked + "\r\nFFFFFFFFFFFFFFFF\r\n", 413);
        await RawAsync(port, chunked + "\r\n100000000\r\n", 413);
        await RawAsync(port, chunked + "\r\n80000000\r\n", 413);
        await RawAsync(port, chunked + "\r\n00000000000000001\r\n", 400);
        await RawAsync(port, chunked + "\r\nZ\r\n", 400);
        await RawAsync(port, chunked + "\r\n2\r\n{}\r\n0\r\nX-Trailer: data\r\n\r\n", 400);
        await RawAsync(port, prefix + "Content-Encoding: gzip\r\nContent-Length: 2097153\r\n\r\n", 413);
        await RawAsync(port, prefix + "Transfer-Encoding: gzip, chunked\r\n\r\n", 400);
        await RawAsync(port, prefix + $"Authorization: Bearer {Secret}\r\nContent-Length: 0\r\n\r\n", 401);
        await RawAsync(port, prefix + $"X-TokenScope-Token: {Secret}\r\nContent-Length: 0\r\n\r\n", 401);
        await RawAsync(port, prefix.Replace("localhost", "localhost.attacker.invalid", StringComparison.Ordinal)
            + "Content-Length: 0\r\n\r\n", 400);
    }

    private static async Task CheckDoctorAsync(TelemetryRepository repository)
    {
        async Task Check(string id, string state, string core, string optional)
        {
            var source = new SourceDiagnostic(id, "synthetic", state, "fixture", DateTimeOffset.UtcNow, 0, 0, 0, 0);
            var doctor = new SourceDoctorService(repository, new SourcePathStatusRegistry(),
                diagnosticsLoader: _ => Task.FromResult<IReadOnlyList<SourceDiagnostic>>([source]));
            var snapshot = await doctor.InspectAsync();
            Require(snapshot.CoreState == core && snapshot.OptionalState == optional,
                $"Source Doctor classified {id}/{state} incorrectly.");
        }

        await Check("harness:cursor", "failed", "healthy", "degraded");
        await Check("OTEL:custom", "degraded", "healthy", "degraded");
        await Check("otel:gemini", "not_installed", "healthy", "neutral");
        await Check("harness:goose", "installed_idle", "healthy", "neutral");
        await Check("harness-other", "failed", "degraded", "neutral");
    }

    private static void SnippetContracts()
    {
        var preview = OtelConfigSnippetGallery.CreateGenAi(4319);
        var claude = OtelConfigSnippetGallery.CreateClaudeCode(4319, Secret);
        using var gemini = JsonDocument.Parse(OtelConfigSnippetGallery.CreateGeminiCli(4319));
        Require(preview.Contains("http/json") && preview.Contains("<local-secret>")
            && claude.Contains("OTEL_LOG_USER_PROMPTS=0") && claude.Contains(Secret)
            && !gemini.RootElement.GetProperty("telemetry").GetProperty("logPrompts").GetBoolean(),
            "OTLP manual configuration lost privacy defaults.");
    }

    private static object Attr(string key, object scalar)
    {
        object value = scalar switch
        {
            int number => new { intValue = number.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            double fraction => new { doubleValue = fraction },
            _ => new { stringValue = (string)scalar }
        };
        return new { key, value };
    }

    private static object[] WithPrivate(params object[] attributes) =>
    [
        .. attributes,
        Attr("gen_ai.prompt", Private), Attr("gen_ai.completion", Private),
        Attr("gen_ai.input.messages", Private), Attr("gen_ai.output.messages", Private),
        Attr("gen_ai.system_instructions", Private), Attr("gen_ai.tool.call.arguments", Private),
        Attr("gen_ai.tool.call.result", Private), Attr("error.message", Private),
        Attr("user.email", Private), Attr("enduser.id", Private), Attr("unrelated", Private)
    ];

    private static object Span(string traceId, string spanId, string? parentSpanId, string operation, string provider) =>
        new
        {
            traceId, spanId, parentSpanId, name = Private, startTimeUnixNano = At, endTimeUnixNano = "1735689600010000000",
            attributes = WithPrivate(
                Attr("gen_ai.operation.name", operation), Attr("gen_ai.system", "ignored"),
                Attr("gen_ai.provider.name", provider), Attr("gen_ai.request.model", "requested-model"),
                Attr("gen_ai.response.model", "actual-model"), Attr("gen_ai.response.id", "resp_" + traceId + spanId),
                Attr("gen_ai.agent.name", "assistant"), Attr("gen_ai.conversation.id", "conversation-1"),
                Attr("gen_ai.usage.input_tokens", 100), Attr("gen_ai.usage.output_tokens", 20),
                Attr("gen_ai.usage.cache_read.input_tokens", 30), Attr("gen_ai.usage.cache_creation.input_tokens", 3),
                Attr("gen_ai.usage.reasoning_tokens", 4))
        };

    private static byte[] Traces(params object[] spans) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        resourceSpans = new[]
        {
            new
            {
                resource = new { attributes = WithPrivate(Attr("service.name", "proxy"), Attr("service.version", "1.2.3"),
                    Attr("tokenscope.harness", "wrong-agent"), Attr("harness.name", "my-agent")) },
                scopeSpans = spans.Select(span => new { spans = new[] { span } })
            }
        }
    });

    private static object Log(params object[] attributes) => new
    {
        timeUnixNano = At, body = new { stringValue = Private }, attributes = WithPrivate(attributes)
    };

    private static object LogGroup(string service, params object[] logRecords) => new
    {
        resource = new { attributes = WithPrivate(Attr("service.name", service)) },
        scopeLogs = new[] { new { logRecords } }
    };

    private static byte[] Logs(params object[] resourceLogs) => JsonSerializer.SerializeToUtf8Bytes(new { resourceLogs });

    private static byte[] Metrics()
    {
        object Point(string type, int count) => new
        {
            timeUnixNano = At, asInt = count,
            attributes = WithPrivate(Attr("gen_ai.token.type", type), Attr("gen_ai.system", "google_genai"))
        };
        const string name = "gen_ai.client.token.usage";
        var histogramPoint = new { timeUnixNano = At, sum = 88.0, count = "2",
            attributes = WithPrivate(Attr("gen_ai.token.type", "input"), Attr("gen_ai.system", "google_genai")) };
        object[] metrics =
        [
            new { name, histogram = new { aggregationTemporality = 1, dataPoints = new[] { histogramPoint } } },
            new { name, sum = new { aggregationTemporality = 1, dataPoints = new[] { Point("output", 9) } } },
            new { name, sum = new { aggregationTemporality = 2, dataPoints = new[] { Point("output", 3000) } } }
        ];
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            resourceMetrics = new[]
            {
                new
                {
                    resource = new { attributes = new[] { Attr("service.name", "metric-agent") } },
                    scopeMetrics = new[] { new { metrics } }
                }
            }
        });
    }

    private static byte[] Gzip(ReadOnlySpan<byte> data)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(data);
        }
        return buffer.ToArray();
    }

    private static async Task PostAsync(HttpClient client, string signal, byte[] payload,
        HttpStatusCode expected = HttpStatusCode.OK, bool gzip = false, bool chunked = false,
        bool alternate = false, bool protobuf = false, string secret = Secret)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/" + signal);
        if (alternate)
        {
            request.Headers.Host = $"LOCALHOST:{client.BaseAddress!.Port}";
            request.Headers.Add("X-TokenScope-Token", secret);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(protobuf ? "application/x-protobuf" : "application/json");
        if (gzip) request.Content.Headers.ContentEncoding.Add("gzip");
        if (chunked) request.Headers.TransferEncodingChunked = true;
        using var response = await client.SendAsync(request);
        Require(response.StatusCode == expected, $"{signal} returned {response.StatusCode}, expected {expected}.");
        if (expected == HttpStatusCode.OK)
        {
            Require(await response.Content.ReadAsStringAsync() == "{}", "Unexpected OTLP response.");
        }
    }

    private static async Task RawAsync(int port, string request, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
        tcp.Client.Shutdown(SocketShutdown.Send);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var line = await reader.ReadLineAsync(timeout.Token);
        Require(line?.StartsWith($"HTTP/1.1 {expected} ", StringComparison.Ordinal) == true,
            $"Unexpected framing response {line}, expected {expected}.");
    }

    private static async Task<long> ScalarAsync(TelemetryRepository repository, string sql)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = repository.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
