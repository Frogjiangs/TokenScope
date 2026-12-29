using System.Globalization;
using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.OpenTelemetry;

internal sealed partial class UniversalOtlpNormalizer
{
    private const string TokenMetric = "gen_ai.client.token.usage";
    private static readonly string[] MetricKinds = ["histogram", "exponentialHistogram", "sum", "gauge"];

    private static bool IsTokenMetric(JsonElement metric, out JsonElement points, out bool cumulative)
    {
        points = default;
        cumulative = false;
        if (Text(Field(metric, "name")) != TokenMetric) return false;

        foreach (var key in MetricKinds)
        {
            var data = Field(metric, key);
            points = Field(data, "dataPoints");
            if (points.ValueKind != JsonValueKind.Array || points.GetArrayLength() == 0) continue;

            var temporality = Field(data, "aggregationTemporality");
            cumulative = Text(temporality) == "AGGREGATION_TEMPORALITY_CUMULATIVE"
                || TryNumber(temporality, out var code) && code == 2;
            return true;
        }
        return false;
    }

    private static UniversalOtelEvent? MapUsage(
        OtelSignalKind signal, string family, string? eventName, string harness,
        string? trace, string? span, string? parent, JsonElement record, Resource resource,
        Attributes attributes, bool cumulative, out bool malformed)
    {
        malformed = false;
        var tokens = ReadTokens(signal, family, record, attributes, out var exactness);
        var duration = attributes.Count("duration_ms");
        var status = attributes.Count("http.response.status_code");
        var cost = attributes.Cost();
        if (!attributes.Valid || status is < 100 or > 599 || tokens is null)
        {
            malformed = true;
            return null;
        }
        if (tokens.Value.IsZero)
        {
            // Lifecycle records and unmetered intermediate spans carry no accounting evidence.
            return null;
        }

        var startNanos = TimestampNanos(record, "startTimeUnixNano");
        var endNanos = TimestampNanos(record, "endTimeUnixNano") ?? TimestampNanos(record, "timeUnixNano")
            ?? TimestampNanos(record, "observedTimeUnixNano") ?? startNanos;
        DateTimeOffset? started = startNanos is long start ? DateTimeOffset.UnixEpoch.AddTicks(start / 100) : null;
        DateTimeOffset? observed = endNanos is long end ? DateTimeOffset.UnixEpoch.AddTicks(end / 100) : null;
        if (observed is null || endNanos < startNanos || observed > DateTimeOffset.UtcNow.AddDays(1))
        {
            malformed = true;
            return null;
        }
        if (started is not null && signal == OtelSignalKind.Traces)
        {
            duration ??= (long)(observed.Value - started.Value).TotalMilliseconds;
        }

        var operation = attributes.Identifier("gen_ai.operation.name")?.ToLowerInvariant();
        var requestModel = attributes.Identifier("gen_ai.request.model");
        var responseModel = attributes.Identifier("gen_ai.response.model");
        var model = responseModel ?? requestModel ?? attributes.Identifier("model");
        var provider = ResolveProvider(family, model, resource, attributes, out var providerName);
        // The public billing bucket "custom" can represent several distinct providers.
        var meterProvider = provider == BillingProviderIds.Custom ? providerName?.ToLowerInvariant() : provider;
        var meter = EventKeyFactory.Create("otlp-meter-v1", $"{harness}|{meterProvider}|{resource.Service}");
        var response = attributes.Identifier("gen_ai.response.id");
        var explicitSession = attributes.Identifier("gen_ai.conversation.id") ?? attributes.Identifier("session.id")
            ?? attributes.Identifier("session_id") ?? resource.Session;
        var session = explicitSession ?? trace ?? response;
        var usage = tokens.Value;
        // Require the two named Gemini exports. A service-based family fallback,
        // generated session or anonymous model is not strong enough to pair logs.
        string? geminiLogScope = null;
        if (signal == OtelSignalKind.Logs && harness == HarnessIds.GeminiCli
            && resource.Service != null && explicitSession != null && model != null
            && exactness == HarnessExactness.Exact
            && eventName is "gemini_cli.api_response" or "gen_ai.client.inference.operation.details")
        {
            // Both exporters use the same prompt count. The native log may also
            // include tool tokens which have already been added to its usage.
            var prompt = family == "gemini_otel" ? attributes.Count("input_token_count") : usage.TotalTokens - usage.OutputTokens;
            geminiLogScope = EventKeyFactory.Create("gemini-cli-logs-v1", string.Create(CultureInfo.InvariantCulture,
                $"{resource.Service}|{explicitSession.ToLowerInvariant()}|{HarnessFingerprints.NormalizeModel(model)}|{prompt}"));
        }
        var agentName = attributes.Identifier("gen_ai.agent.name");
        var isGeminiLlmCallSpan = signal == OtelSignalKind.Traces
            && harness == HarnessIds.GeminiCli
            && (string.Equals(operation, "llm_call", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Text(Field(record, "name")), "llm_call", StringComparison.OrdinalIgnoreCase));
        var diagnosticOperation = operation ?? (isGeminiLlmCallSpan ? "llm_call" : null);

        var tokenType = attributes.Identifier("gen_ai.token.type");
        var identity = string.Create(CultureInfo.InvariantCulture,
            $"{signal}|{family}|{harness}|{provider}|{session}|{trace}|{span}|{response}|{operation}|{model}|{observed:O}|{tokenType}|{cumulative}|{usage.FreshInputTokens}|{usage.CachedInputTokens}|{usage.CacheWriteTotalTokens}|{usage.OutputTokens}|{usage.ReasoningOutputTokens}");
        var key = EventKeyFactory.Create("universal-otlp-json-v1", identity);
        string? legacyMetricKey = null;
        if (signal == OtelSignalKind.Metrics && !cumulative)
        {
            // A common driver can export independent services and intervals with the same end and value.
            legacyMetricKey = key;
            key = EventKeyFactory.Create("universal-otlp-metric-v2", string.Create(CultureInfo.InvariantCulture,
                $"{key}|{meter}|{resource.Version}|{requestModel}|{responseModel}|{agentName}|{startNanos}|{endNanos}"));
        }
        session ??= "otel:" + key;

        // Gemini CLI llm_call spans always accompany the SDK's api_response / operation.details logs
        // and omit cache, thoughts and response IDs. Keep their span edge and diagnostic only.
        var projection = isGeminiLlmCallSpan
            ? null
            : CrossHarnessDeduplicator.NormalizeEvent(new HarnessUsageEvent
            {
                EventKey = key,
                HarnessId = harness,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = provider,
                SessionId = session,
                ResponseId = response,
                TraceId = trace,
                SpanId = span,
                ParentSpanId = parent,
                AgentName = agentName,
                OperationName = operation,
                IsLeafLlmOperation = operation is not ("invoke_agent" or "chain" or "execute_tool" or "create_agent"),
                IsOtlpLog = signal == OtelSignalKind.Logs,
                ObservedAt = observed.Value,
                StartedAt = started,
                ModelRaw = model,
                FreshInputTokens = usage.FreshInputTokens,
                CachedInputTokens = usage.CachedInputTokens,
                CacheWrite5mTokens = usage.CacheWrite5mTokens,
                OutputTokens = usage.OutputTokens,
                ReasoningOutputTokens = usage.ReasoningOutputTokens,
                Exactness = exactness,
                CostUsd = cost,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = span ?? key
            });

        var diagnostic = new CodexOtelEvent
        {
            EventKey = key,
            Timestamp = observed.Value,
            EventName = family switch
            {
                "claude_otel" => "claude_code.api_request",
                "gemini_otel" => "gemini_cli.api_response",
                _ when signal == OtelSignalKind.Metrics => TokenMetric,
                _ => "gen_ai.operation"
            },
            EventKind = cumulative ? "cumulative" : tokenType,
            ConversationId = session,
            ProviderName = provider,
            Model = model,
            DurationMilliseconds = duration,
            HttpStatusCode = (int?)status,
            Success = status is null ? null : status is >= 200 and < 300,
            Usage = new TokenUsage(usage.FreshInputTokens + usage.CachedInputTokens + usage.CacheWriteTotalTokens,
                usage.CachedInputTokens, usage.CacheWriteTotalTokens, usage.OutputTokens,
                usage.ReasoningOutputTokens, usage.TotalTokens)
        };

        // Repeated cumulative snapshots and Gemini CLI llm_call spans are evidence, not additive token deltas.
        return new(signal, family, harness, provider, resource.Service, resource.Version, trace, span, parent,
            diagnostic, projection, cumulative)
        {
            StartNanos = startNanos,
            EndNanos = endNanos!.Value,
            ExplicitSession = explicitSession,
            RequestModel = requestModel,
            ResponseModel = responseModel,
            LegacyMetricKey = legacyMetricKey,
            GeminiLogScope = geminiLogScope,
            GeminiEventTicks = geminiLogScope != null ? attributes.EventUtcTicks() : null,
            Meter = meter,
            AgentName = agentName,
            OperationName = diagnosticOperation,
            CostUsd = cost
        };
    }

    private static HarnessTokenBreakdown? ReadTokens(
        OtelSignalKind signal, string family, JsonElement record, Attributes a, out HarnessExactness exactness)
    {
        exactness = HarnessExactness.Exact;
        if (signal == OtelSignalKind.Metrics)
        {
            var value = Field(record, "sum");
            if (value.ValueKind == JsonValueKind.Undefined) value = Field(record, "asInt");
            if (value.ValueKind == JsonValueKind.Undefined) value = Field(record, "asDouble");
            if (!TryTokenCount(value, out var count)) return null;
            return a.Identifier("gen_ai.token.type") switch
            {
                "input" => new HarnessTokenBreakdown(count, 0, 0, 0, 0),
                "output" => new HarnessTokenBreakdown(0, 0, 0, 0, count),
                _ => null
            };
        }

        if (family == "claude_otel")
        {
            var fresh = a.Count("input_tokens");
            var generated = a.Count("output_tokens");
            if (fresh is null || generated is null) exactness = HarnessExactness.Partial;
            return new HarnessTokenBreakdown(fresh ?? 0, a.Count("cache_read_tokens") ?? 0,
                a.Count("cache_creation_tokens") ?? 0, 0, generated ?? 0);
        }

        var gemini = family == "gemini_otel";
        var input = a.Count(gemini ? "input_token_count" : "gen_ai.usage.input_tokens");
        var output = a.Count(gemini ? "output_token_count" : "gen_ai.usage.output_tokens");
        if (input is null || output is null) exactness = HarnessExactness.Partial;

        var cached = gemini ? a.Count("cached_content_token_count") ?? 0
            : a.Count("gen_ai.usage.cache_read.input_tokens") ?? a.Count("gen_ai.usage.cache_read") ?? 0;
        var written = gemini ? 0
            : a.Count("gen_ai.usage.cache_creation.input_tokens") ?? a.Count("gen_ai.usage.cache_creation") ?? 0;
        var reasoning = a.Count(gemini ? "thoughts_token_count" : "gen_ai.usage.reasoning_tokens") ?? 0;
        var inclusive = input ?? (cached + written);
        var generatedTokens = output ?? 0;
        if (gemini)
        {
            // Gemini exporters can report thoughts/tool inputs separately or already
            // included. Reconcile against the supplied total before adding either.
            var tools = a.Count("tool_token_count") ?? 0;
            var total = a.Count("total_token_count");
            var extra = total - inclusive - generatedTokens;
            if (extra is null || extra == tools + reasoning)
            {
                inclusive += tools;
                generatedTokens += reasoning;
            }
            else if (extra == reasoning) generatedTokens += reasoning;
            else if (extra == tools) inclusive += tools;
            else if (extra != 0) return null;
        }
        if (cached + written > inclusive || reasoning > generatedTokens) return null;
        return HarnessTokenBreakdown.FromInclusiveInputUsage(inclusive, cached, written, 0, generatedTokens, reasoning);
    }

    private static string ResolveProvider(string family, string? model, Resource resource, Attributes attributes,
        out string? provider)
    {
        provider = attributes.Identifier("gen_ai.provider.name") ?? attributes.Identifier("gen_ai.system")
            ?? attributes.Identifier("provider") ?? attributes.Identifier("provider_name")
            ?? resource.Provider;
        if (family == "claude_otel" && provider is null)
        {
            var host = (attributes.Identifier("server.address") ?? resource.Server)
                ?.ToLowerInvariant();
            if (host?.EndsWith(".amazonaws.com", StringComparison.Ordinal) == true
                || model?.Contains("anthropic.claude", StringComparison.OrdinalIgnoreCase) == true)
                return BillingProviderIds.AwsBedrock;
            if (host == "aiplatform.googleapis.com" || host?.EndsWith("-aiplatform.googleapis.com", StringComparison.Ordinal) == true)
                return BillingProviderIds.GcpVertex;
            if (host == "api.deepseek.com") return BillingProviderIds.DeepSeek;
            if (host == "openrouter.ai") return BillingProviderIds.OpenRouter;
        }
        var resolved = BillingProviderIds.Resolve(provider, model);
        if (resolved != BillingProviderIds.Unknown) return resolved;
        return family switch
        {
            "claude_otel" => BillingProviderIds.Anthropic,
            "gemini_otel" => BillingProviderIds.Google,
            _ => resolved
        };
    }
}
