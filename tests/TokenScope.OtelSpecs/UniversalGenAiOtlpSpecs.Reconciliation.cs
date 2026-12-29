using System.Text.Json;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Harnesses.Collectors;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Storage;

public static partial class UniversalGenAiOtlpSpecs
{
    private const string OtherTrace = "20000000000000000000000000000002";
    private const string Before = "1735689599999999999";
    private const string After = "1735689600000000001";

    private static async Task CheckSignalReconciliationAsync(DirectoryInfo directory)
    {
        async Task Check(string name, Func<TelemetryRepository, Task> test)
        {
            var repository = new TelemetryRepository(Path.Combine(directory.FullName, name + ".db"));
            try
            {
                await repository.InitializeAsync();
                await test(repository);
            }
            finally
            {
                repository.ClearIdleConnectionPool();
            }
        }

        var parent = Call(Trace, Parent, null, 10, 2, "invoke_agent");
        var bridge = new { traceId = Trace, spanId = Wrapper, parentSpanId = Parent, name = Private };
        var leaf = Call(Trace, Leaf, Wrapper, 10, 2);
        var cases = new Dictionary<string, byte[][]>
        {
            ["together"] = [Traces(parent, bridge, leaf)],
            ["reverse"] = [Traces(leaf, bridge, parent)],
            ["parent-first"] = [Traces(parent), Traces(bridge), Traces(leaf)],
            ["leaf-first"] = [Traces(leaf), Traces(bridge), Traces(parent)],
            ["bridge-first"] = [Traces(bridge), Traces(leaf, parent)],
            ["bridge-last"] = [Traces(parent), Traces(leaf), Traces(bridge)]
        };
        foreach (var (name, requests) in cases)
        {
            await Check(name, async repository =>
            {
                foreach (var request in requests)
                {
                    await ReceiveAsync(repository, OtelSignalKind.Traces, request);
                    if (name == "bridge-first" && request == requests[0])
                    {
                        Require(await ScalarAsync(repository, "SELECT count(*) FROM harness_registry;") == 0
                            && await ScalarAsync(repository, "SELECT count(*) FROM harness_usage_events;") == 0
                            && await ScalarAsync(repository, "SELECT count(*) FROM otel_events;") == 0,
                            "A bridge-only request created a harness or a synthetic event.");
                    }
                    if (name == "bridge-last" && request == requests[1])
                        await ExpectUsageAsync(repository, 20, 4, "missing bridge");
                }
                await ExpectUsageAsync(repository, 10, 2, name);
                foreach (var request in requests.Reverse())
                    await ReceiveAsync(repository, OtelSignalKind.Traces, request);
                await ExpectUsageAsync(repository, 10, 2, name + " replay");
                Require(await ScalarAsync(repository, """
                    SELECT count(*) FROM harness_usage_events p JOIN harness_usage_events l
                      ON p.superseded_by_key=l.event_key AND p.trace_id=l.trace_id
                    WHERE p.operation_name='invoke_agent' AND l.operation_name='chat'
                      AND p.response_id IS NULL AND l.response_id IS NULL AND l.supersede_state='active';
                    """) == 1 && await ScalarAsync(repository, "SELECT count(*) FROM otlp_span_edges;") == 1,
                    name + " lost the leaf link or duplicated an edge on replay.");

                await ReceiveAsync(repository, OtelSignalKind.Traces, Traces(
                    Call(OtherTrace, Parent, null, 10, 2, "invoke_agent"), Call(OtherTrace, Leaf, Wrapper, 10, 2)));
                await ExpectUsageAsync(repository, 30, 6, name + " unrelated trace");
            });
        }

        var calls = MeterSpans(Call(Trace, Leaf, null, 41, 4), Call(OtherTrace, Leaf, null, 47, 5));
        foreach (var order in new[] { "metrics-first", "traces-first", "mixed" })
        {
            await Check(order, async repository =>
            {
                if (order == "mixed")
                {
                    // The wire has one endpoint per signal. Exercise a combined repository batch too.
                    var decoder = new UniversalOtlpNormalizer(new());
                    var signals = decoder.Normalize(OtelSignalKind.Traces, calls).Events
                        .Concat(decoder.Normalize(OtelSignalKind.Metrics, Metrics()).Events).ToArray();
                    var written = await repository.InsertUniversalOtelEventsAsync(signals, CancellationToken.None);
                    Require(written.Inserted == 5, "The mixed batch lost a diagnostic.");
                }
                else if (order == "metrics-first")
                {
                    await ReceiveAsync(repository, OtelSignalKind.Metrics, Metrics());
                    await ExpectUsageAsync(repository, 88, 9, "metric-only");
                    await ReceiveAsync(repository, OtelSignalKind.Traces, calls);
                }
                else
                {
                    await ReceiveAsync(repository, OtelSignalKind.Traces, calls);
                    await ReceiveAsync(repository, OtelSignalKind.Metrics, Metrics());
                }
                await ExpectUsageAsync(repository, 88, 9, order);
                await ReceiveAsync(repository, OtelSignalKind.Metrics, Metrics());
                await ReceiveAsync(repository, OtelSignalKind.Traces, calls);
                await ExpectUsageAsync(repository, 88, 9, order + " replay");
                Require(await ScalarAsync(repository, """
                    SELECT count(*) FROM harness_usage_events h JOIN otel_events e ON h.event_key=e.event_key
                    WHERE (e.signal_kind='span' AND h.supersede_state='active')
                       OR (e.signal_kind='metric' AND h.supersede_state='corroboration_only');
                    """) == 4 && await ScalarAsync(repository, "SELECT count(*) FROM harness_usage_events;") == 4
                    && await ScalarAsync(repository, "SELECT count(*) FROM otel_events;") == 5,
                    order + " misattributed the winner, a cumulative point, or its replay.");
            });
        }
        foreach (var reverse in new[] { false, true })
        {
            await Check($"completed-{reverse}", r => CheckCompletionAsync(r, reverse, includeSpan: true));
            await Check($"log-delta-{reverse}", r => CheckCompletionAsync(r, reverse, includeSpan: false));
            await Check($"same-span-{reverse}", r => CheckSameSpanAsync(r, reverse));
            await Check($"takeover-{reverse}", r => CheckTakeoverAsync(r, nativeFirst: reverse));
            await Check($"native-bridge-{reverse}", r => CheckNativeBridgeAsync(r, reverse));
            await Check($"gemini-file-{reverse}", r => CheckGeminiFileAsync(r, reverse, includeDetails: false));
            await Check($"gemini-file-pair-{reverse}", r => CheckGeminiFileAsync(r, reverse, includeDetails: true));
            await Check($"gemini-batch-{reverse}", r => CheckGeminiPairAsync(r, reverse, together: true));
            await Check($"gemini-split-{reverse}", r => CheckGeminiPairAsync(r, reverse, together: false));
            await Check($"gemini-independent-{reverse}", r => CheckIndependentGeminiAsync(r, reverse));
            await Check($"gemini-nested-{reverse}", r => CheckGeminiNestedLogsAsync(r, spanFirst: reverse));
            await Check($"gemini-timestamp-wide-{reverse}", r => CheckGeminiEventTimestampWindowAsync(r, reverse, sameTimestamp: true, missingTimestamp: false));
            await Check($"gemini-timestamp-distinct-{reverse}", r => CheckGeminiEventTimestampWindowAsync(r, reverse, sameTimestamp: false, missingTimestamp: false));
            await Check($"gemini-timestamp-missing-{reverse}", r => CheckGeminiEventTimestampWindowAsync(r, reverse, sameTimestamp: false, missingTimestamp: true));
            await Check($"metric-native-{reverse}", r => CheckNativeDirectionsAsync(r, reverse, inputOnly: false));
            await Check($"metric-restore-{reverse}", r => CheckNativeDirectionsAsync(r, reverse, inputOnly: true));
        }
        foreach (var order in new[] { "logs-first", "spans-first", "mixed", "split" })
            await Check($"copilot-chat-{order}", r => CheckCopilotChatAsync(r, order));
        for (var perm = 0; perm < 6; perm++)
            await Check($"mutual-yield-cycle-{perm}", r => CheckMutualYieldCycleAsync(r, perm));
        await CheckGeminiLlmCallMatrixAsync(Check);
        await Check("gemini-llm-call-non-gemini", CheckNonGeminiLlmCallUnaffectedAsync);
        await Check("linked-directions", CheckWinnerDirectionsAsync);
        await Check("gemini-overlap", CheckOverlappingGeminiAsync);
        await Check("no-winner", CheckUnlinkedCallAsync);
        await Check("meter-boundaries", CheckMeterBoundariesAsync);
        await Check("metric-retry", async repository =>
        {
            var metric = Delta("input", 88);
            var item = new UniversalOtlpNormalizer(new()).Normalize(OtelSignalKind.Metrics, metric).Events.Single();
            var oldKey = item.LegacyMetricKey!;
            var store = new HarnessUsageStore(repository.DatabasePath);
            // Previous release committed the sidecar before a diagnostic write failure.
            var old = item.Usage! with { EventKey = oldKey, SessionId = "otel:" + oldKey, SourcePosition = oldKey };
            await store.UpsertUsageEventsAsync([old]);
            await ReceiveAsync(repository, OtelSignalKind.Metrics, metric);
            await ReceiveAsync(repository, OtelSignalKind.Metrics, metric);
            await ExpectUsageAsync(repository, 88, 0, "pre-upgrade metric retry");
            Require(await ScalarAsync(repository, "SELECT count(*) FROM otel_events;") == 1,
                "Metric retry duplicated the legacy diagnostic.");
        });
        await Check("direction", async repository =>
        {
            await ReceiveAsync(repository, OtelSignalKind.Traces, MeterSpans(
                Call(Trace, Leaf, null, 88, 0, response: "one")));
            await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("output", 9));
            await ReceiveAsync(repository, OtelSignalKind.Metrics,
                Delta("input", 88, start: null, end: After, response: "one"));
            await ExpectUsageAsync(repository, 88, 9, "unreported direction and explicitly identified call");
            await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, start: null, end: After));
            await ExpectUsageAsync(repository, 176, 9, "nearby point outside span without call evidence");
        });
    }

    private static byte[] CompletionLog(int input, int output, string? response = null, string? traceId = null,
        string? spanId = null, string? session = null, string service = "metric-agent") =>
        Logs(LogGroup(service, new
        {
            eventName = "gen_ai.client.inference.operation.details", timeUnixNano = At, traceId, spanId,
            attributes = CallAttributes(input, output, "chat", response, session)
        }));

    private static async Task CheckCompletionAsync(TelemetryRepository repository, bool reverse, bool includeSpan)
    {
        var requests = new List<(OtelSignalKind Signal, byte[] Payload)>
        {
            (OtelSignalKind.Logs, CompletionLog(88, 9, "R"))
        };
        if (includeSpan)
            requests.Add((OtelSignalKind.Traces, MeterSpans(Call(Trace, Leaf, null, 88, 9, response: "R"))));
        requests.Add((OtelSignalKind.Metrics, Delta("input", 88, response: "R")));
        requests.Add((OtelSignalKind.Metrics, Delta("output", 9, response: "R")));
        if (reverse) requests.Reverse();
        foreach (var (signal, payload) in requests)
            await ReceiveAsync(repository, signal, payload);
        await ExpectUsageAsync(repository, 88, 9, "completed operation");
        requests.Reverse();
        foreach (var (signal, payload) in requests)
        {
            await ReceiveAsync(repository, signal, payload);
            await ExpectUsageAsync(repository, 88, 9, $"completed operation replay {signal}");
        }
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM otlp_usage_signals s JOIN harness_usage_events h USING(event_key)
            WHERE s.kind='metric' AND s.response_id='R' AND h.supersede_state='corroboration_only';
            """) == 2 && await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events d JOIN harness_usage_events w ON w.event_key=d.superseded_by_key
            WHERE d.supersede_state='duplicate' AND w.supersede_state='active' AND d.response_id=w.response_id;
            """) == (includeSpan ? 1 : 0), "Lost a completed call, its duplicate link or the two directional points.");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, response: "another"));
        await ExpectUsageAsync(repository, 176, 9, "independent delta with different response");
        if (!includeSpan)
        {
            await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, start: null));
            await ExpectUsageAsync(repository, 264, 9, "a log timestamp alone cannot identify an unbounded point");
        }
    }

    private static async Task CheckSameSpanAsync(TelemetryRepository repository, bool reverse)
    {
        var log = CompletionLog(10, 2, traceId: Trace, spanId: Leaf, session: "shared");
        var span = MeterSpans(Call(Trace, Leaf, null, 10, 2, session: "shared"));
        if (reverse) await ReceiveAsync(repository, OtelSignalKind.Traces, span);
        await ReceiveAsync(repository, OtelSignalKind.Logs, log);
        if (!reverse) await ReceiveAsync(repository, OtelSignalKind.Traces, span);
        await ExpectUsageAsync(repository, 10, 2, "log and span without response ID");
        await ReceiveAsync(repository, OtelSignalKind.Logs, log);
        await ExpectUsageAsync(repository, 10, 2, "same-span log replay");
        await ReceiveAsync(repository, OtelSignalKind.Traces, span);
        await ExpectUsageAsync(repository, 10, 2, "same-span trace replay");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events d JOIN harness_usage_events w ON w.event_key=d.superseded_by_key
            WHERE d.supersede_state='duplicate' AND w.supersede_state='active'
              AND d.trace_id=w.trace_id AND d.span_id=w.span_id;
            """) == 1, "The two completion records did not preserve their common span identity.");

        await ReceiveAsync(repository, OtelSignalKind.Traces, MeterSpans(
            Call(OtherTrace, Leaf, null, 10, 2, session: "shared"), Call(Trace, Chain, null, 10, 2, session: "shared")));
        await ReceiveAsync(repository, OtelSignalKind.Logs, CompletionLog(10, 2, session: "shared"));
        await ExpectUsageAsync(repository, 40, 8, "same session, model, time and counts across independent calls");
        await ReceiveAsync(repository, OtelSignalKind.Logs, CompletionLog(10, 2, "A", Trace, Wrapper, "shared"));
        await ReceiveAsync(repository, OtelSignalKind.Traces,
            MeterSpans(Call(Trace, Wrapper, null, 10, 2, response: "B", session: "shared")));
        await ExpectUsageAsync(repository, 60, 12, "different responses in one span");
    }

    private static async Task CheckCopilotChatAsync(TelemetryRepository repository, string order)
    {
        static (object Chat, object Details, object Turn) ModelCall(string spanId, string response, int input, string end)
        {
            var usage = new[] { Attr("gen_ai.usage.input_tokens", input), Attr("gen_ai.usage.output_tokens", 2) };
            object[] chat = [Attr("gen_ai.operation.name", "chat"), Attr("gen_ai.request.model", "gpt-4o"),
                Attr("gen_ai.response.id", response), .. usage];
            // Both logs attach to the current agent span. Only the chat span reports the provider.
            return (new
            {
                traceId = Trace, spanId, parentSpanId = Parent, name = "chat gpt-4o",
                startTimeUnixNano = At, endTimeUnixNano = end,
                attributes = chat.Append(Attr("gen_ai.provider.name", "github"))
            }, new
            {
                traceId = Trace, spanId = Parent, timeUnixNano = end,
                attributes = chat.Prepend(Attr("event.name", "gen_ai.client.inference.operation.details"))
            }, new
            {
                traceId = Trace, spanId = Parent, timeUnixNano = end,
                attributes = usage.Prepend(Attr("event.name", "copilot_chat.agent.turn"))
            });
        }

        var (chat1, details1, turn1) = ModelCall(Leaf, "q1", 10, "1735689601000000000");
        var (chat2, details2, turn2) = ModelCall(Chain, "q2", 18, "1735689602000000000");
        var agent = new
        {
            traceId = Trace, spanId = Parent, name = "invoke_agent",
            startTimeUnixNano = Before, endTimeUnixNano = "1735689603000000000",
            attributes = new[] { Attr("gen_ai.operation.name", "invoke_agent"), Attr("gen_ai.provider.name", "github"),
                Attr("gen_ai.usage.input_tokens", 28), Attr("gen_ai.usage.output_tokens", 4) }
        };
        static (OtelSignalKind Signal, byte[] Payload) LogBatch(params object[] records) =>
            (OtelSignalKind.Logs, Logs(LogGroup("copilot-chat", records)));
        static (OtelSignalKind Signal, byte[] Payload) SpanBatch(params object[] spans) =>
            (OtelSignalKind.Traces, ServiceSpans("copilot-chat", spans));

        var singles = new[] { LogBatch(turn2), SpanBatch(chat1), LogBatch(details1), SpanBatch(agent),
            LogBatch(turn1), SpanBatch(chat2), LogBatch(details2) };
        if (order == "mixed")
        {
            // Each wire request has one signal. Decode separately so the whole graph reaches dedup in one batch.
            var decoder = new UniversalOtlpNormalizer(new());
            var signals = singles.SelectMany(r => decoder.Normalize(r.Signal, r.Payload).Events).ToArray();
            var batch = CrossHarnessDeduplicator.Deduplicate(signals.Select(s => s.Usage!).ToArray());
            Require(batch.GlobalActiveExactTokens.TotalTokens == 32 && batch.IsExactConserved
                && batch.Events.Count(e => e.SpanId == Parent
                    && e.SupersedeState == HarnessSupersedeState.SupersededByHigherTier) == 5,
                "Copilot mixed-batch dedup did not yield all five outer records to the two chat spans.");
            await repository.InsertUniversalOtelEventsAsync(signals, CancellationToken.None);
        }
        else
        {
            var logs = LogBatch(details1, turn1, details2, turn2);
            var spans = SpanBatch(chat1, chat2, agent);
            var requests = order switch
            {
                "logs-first" => new[] { logs, spans },
                "spans-first" => new[] { spans, logs },
                "split" => new[] { LogBatch(turn2, details1), SpanBatch(agent), SpanBatch(chat2),
                    LogBatch(details2, turn1), SpanBatch(chat1) },
                _ => throw new InvalidOperationException(order)
            };
            foreach (var (signal, payload) in requests)
                await ReceiveAsync(repository, signal, payload);
        }

        async Task AssertCallsAsync(string phase)
        {
            await ExpectUsageAsync(repository, 28, 4, $"Copilot {order} {phase}");
            Require(await ScalarAsync(repository, $"""
                SELECT count(*) = 7
                  AND count(*) FILTER (WHERE s.kind='span' AND h.operation_name='chat' AND h.parent_span_id='{Parent}'
                      AND h.billing_provider_id='custom' AND h.supersede_state='active' AND h.exactness='exact'
                      AND ((h.span_id='{Leaf}' AND h.response_id='q1' AND h.total_tokens=12)
                        OR (h.span_id='{Chain}' AND h.response_id='q2' AND h.total_tokens=20))) = 2
                  AND count(*) FILTER (WHERE h.span_id='{Parent}' AND h.supersede_state='superseded_by_higher_tier'
                      AND w.supersede_state='active' AND w.operation_name='chat' AND w.parent_span_id=h.span_id) = 5
                  AND count(*) FILTER (WHERE s.kind='span' AND h.operation_name='invoke_agent' AND h.total_tokens=32) = 1
                  AND count(*) FILTER (WHERE s.kind='log' AND h.operation_name='chat'
                      AND h.billing_provider_id='openai' AND h.response_id IN ('q1','q2')) = 2
                  AND count(*) FILTER (WHERE s.kind='log' AND h.operation_name IS NULL AND h.response_id IS NULL) = 2
                FROM harness_usage_events h JOIN otlp_usage_signals s USING(event_key)
                LEFT JOIN harness_usage_events w ON w.event_key=h.superseded_by_key
                WHERE h.trace_id='{Trace}';
                """) == 1, $"Copilot {order} {phase} lost a chat span, outer record or owner link.");
        }

        await AssertCallsAsync("initial");
        for (var i = 0; i < singles.Length; i++)
        {
            var (signal, payload) = singles[i];
            await ReceiveAsync(repository, signal, payload);
            await AssertCallsAsync($"replay {i + 1} ({signal})");
        }
    }

    private const string GeminiService = "gemini-cli";

    private const string GeminiSession = "aaaa1111-2222-4333-8444-555566667777";
    private const string GeminiModel = "gemini-2.5-pro";

    private static object GeminiApi(string time = At, bool rich = false, string? traceId = null,
        string? stamp = "2025-01-01T00:00:00Z", string? spanId = null, int input = 10,
        int? output = null, int? cached = null, int? thoughts = null)
    {
        var outCount = output ?? (rich ? 1 : 2);
        var cachedCount = cached ?? (rich ? 4 : 0);
        var thoughtsCount = thoughts ?? (rich ? 1 : 0);
        var attributes = new List<object>
        {
            Attr("event.name", "gemini_cli.api_response"), Attr("session.id", GeminiSession),
            Attr("model", GeminiModel), Attr("input_token_count", input), Attr("output_token_count", outCount),
            Attr("cached_content_token_count", cachedCount), Attr("thoughts_token_count", thoughtsCount),
            Attr("total_token_count", input + outCount + thoughtsCount)
        };
        if (stamp != null) attributes.Add(Attr("event.timestamp", stamp));
        return new { timeUnixNano = time, traceId, spanId, attributes };
    }

    private static object GeminiDetails(string response = "R", string time = At, string provider = "google_genai",
        int output = 2, string? traceId = null, string? stamp = "2025-01-01T00:00:00Z",
        string? spanId = null, int input = 10, string operation = "chat")
    {
        var attributes = new List<object>
        {
            Attr("session.id", GeminiSession), Attr("gen_ai.operation.name", operation),
            Attr("gen_ai.provider.name", provider), Attr("gen_ai.response.id", response),
            Attr("gen_ai.request.model", GeminiModel), Attr("gen_ai.usage.input_tokens", input),
            Attr("gen_ai.usage.output_tokens", output)
        };
        if (stamp != null) attributes.Add(Attr("event.timestamp", stamp));
        return new
        {
            eventName = "gen_ai.client.inference.operation.details", timeUnixNano = time, traceId, spanId, attributes
        };
    }

    private static byte[] GeminiLogs(params object[] records) => Logs(LogGroup(GeminiService, records));

    private static byte[] GeminiSpans(params object[] spans) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        resourceSpans = new[]
        {
            new
            {
                resource = new { attributes = WithPrivate(Attr("service.name", GeminiService)) },
                scopeSpans = new[] { new { spans } }
            }
        }
    });

    private static object GeminiLlmCallSpan(string traceId, string spanId, string? parentSpanId,
        int? input = null, int? output = null, string? session = GeminiSession, string name = "llm_call",
        string? operation = "llm_call")
    {
        var attributes = new List<object>();
        if (operation != null) attributes.Add(Attr("gen_ai.operation.name", operation));
        attributes.Add(Attr("gen_ai.agent.name", GeminiService));
        if (session != null) attributes.Add(Attr("session.id", session));
        if (input.HasValue || output.HasValue)
        {
            attributes.Add(Attr("gen_ai.request.model", GeminiModel));
            if (input.HasValue) attributes.Add(Attr("gen_ai.usage.input_tokens", input.Value));
            if (output.HasValue) attributes.Add(Attr("gen_ai.usage.output_tokens", output.Value));
        }
        return new
        {
            traceId, spanId, parentSpanId, name, startTimeUnixNano = Before, endTimeUnixNano = At,
            attributes = WithPrivate(attributes.ToArray())
        };
    }

    private static Task WriteRichGeminiNativeAsync(TelemetryRepository repository,
        string sessionId = GeminiSession, string responseId = "gemini-msg-uuid") =>
        new HarnessUsageStore(repository.DatabasePath).UpsertUsageEventsAsync([new HarnessUsageEvent
        {
            EventKey = $"gemini_cli:windows:session-local:{responseId}",
            HarnessId = HarnessIds.GeminiCli,
            HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
            BillingProviderId = BillingProviderIds.Google,
            SessionId = sessionId,
            TurnId = responseId,
            ResponseId = responseId,
            ModelRaw = GeminiModel,
            ObservedAt = DateTimeOffset.FromUnixTimeSeconds(1735689600),
            FreshInputTokens = 6,
            CachedInputTokens = 4,
            OutputTokens = 2,
            ReasoningOutputTokens = 1
        }], HarnessDedupContext.Empty);

    private static async Task CheckGeminiNestedLogsAsync(TelemetryRepository repository, bool spanFirst)
    {
        // Main streaming call logs hang on user_prompt span P (12 tokens); sub-call logs hang on llm_call span L2 (4 tokens).
        var mainApi = GeminiApi(time: At, rich: true, traceId: Trace, spanId: Parent, stamp: "2025-01-01T00:00:00.000Z");
        var mainDetails = GeminiDetails("R-main", time: "1735689600001000000", provider: "gcp.vertex_ai",
            output: 1, traceId: Trace, spanId: Parent, stamp: "2025-01-01T00:00:00.000Z", operation: "generate_content");
        var subApi = GeminiApi(time: "1735689601000000000", traceId: Trace, spanId: Leaf,
            stamp: "2025-01-01T00:00:01.000Z", input: 3, output: 1, cached: 0, thoughts: 0);
        var subDetails = GeminiDetails("R-sub", time: "1735689601001000000", provider: "gcp.vertex_ai",
            output: 1, traceId: Trace, spanId: Leaf, stamp: "2025-01-01T00:00:01.000Z", input: 3, operation: "generate_content");
        var bridge = GeminiSpans(GeminiLlmCallSpan(Trace, Leaf, Parent));

        async Task AssertNestedAsync(string label, bool expectBridge)
        {
            var overview = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
            Require(overview is { ActiveEventCount: 2, IsExactConserved: true }
                && overview.GlobalExactTokens is { TotalTokens: 16, FreshInputTokens: 9, CachedInputTokens: 4,
                    OutputTokens: 3, ReasoningOutputTokens: 1 }
                && await ScalarAsync(repository, $"""
                    SELECT count(*) FROM harness_usage_events h JOIN otlp_usage_signals s USING(event_key)
                    WHERE s.kind='log' AND h.trace_id='{Trace}' AND h.span_id='{Parent}'
                      AND h.supersede_state='active' AND h.total_tokens=12;
                    """) == 1
                && await ScalarAsync(repository, $"""
                    SELECT count(*) FROM harness_usage_events h JOIN otlp_usage_signals s USING(event_key)
                    WHERE s.kind='log' AND h.trace_id='{Trace}' AND h.span_id='{Leaf}'
                      AND h.supersede_state='active' AND h.total_tokens=4;
                    """) == 1
                && await ScalarAsync(repository, $"""
                    SELECT count(*) FROM harness_usage_events
                    WHERE trace_id='{Trace}' AND supersede_state='superseded_by_higher_tier';
                    """) == 0
                && await ScalarAsync(repository, $"""
                    SELECT count(*) FROM otlp_span_edges
                    WHERE trace_id='{Trace}' AND span_id='{Leaf}' AND parent_span_id='{Parent}';
                    """) == (expectBridge ? 1 : 0),
                $"Nested Gemini logs failed ({label}, spanFirst={spanFirst}): got {overview.GlobalExactTokens.TotalTokens}.");
        }

        if (spanFirst)
        {
            await ReceiveAsync(repository, OtelSignalKind.Traces, bridge);
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(mainApi, mainDetails));
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(subApi, subDetails));
        }
        else
        {
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(mainApi, mainDetails));
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(subApi, subDetails));
            await AssertNestedAsync("before bridge", expectBridge: false);
            await ReceiveAsync(repository, OtelSignalKind.Traces, bridge);
        }
        await AssertNestedAsync("after ingest", expectBridge: true);

        var replays = new (OtelSignalKind Signal, byte[] Payload, string Label)[]
        {
            (OtelSignalKind.Logs, GeminiLogs(mainApi), "replay mainApi"),
            (OtelSignalKind.Logs, GeminiLogs(mainDetails), "replay mainDetails"),
            (OtelSignalKind.Logs, GeminiLogs(subApi), "replay subApi"),
            (OtelSignalKind.Logs, GeminiLogs(subDetails), "replay subDetails"),
            (OtelSignalKind.Traces, bridge, "replay bridge")
        };
        foreach (var (signal, payload, label) in replays.Concat(replays.Reverse()))
        {
            await ReceiveAsync(repository, signal, payload);
            await AssertNestedAsync(label, expectBridge: true);
        }

        // A child log must still serve as child evidence to suppress a genuine outer invoke_agent rollup span.
        var outerSpan = ServiceSpans(GeminiService, Call(OtherTrace, Parent, null, 10, 2, "invoke_agent"));
        var outerBridge = GeminiSpans(GeminiLlmCallSpan(OtherTrace, Leaf, Parent));
        var childLog = CompletionLog(10, 2, traceId: OtherTrace, spanId: Leaf, service: GeminiService);
        var outerBatch = spanFirst
            ? new[] { (OtelSignalKind.Traces, outerBridge), (OtelSignalKind.Traces, outerSpan), (OtelSignalKind.Logs, childLog) }
            : new[] { (OtelSignalKind.Logs, childLog), (OtelSignalKind.Traces, outerSpan), (OtelSignalKind.Traces, outerBridge) };
        foreach (var (signal, payload) in outerBatch)
            await ReceiveAsync(repository, signal, payload);
        foreach (var (signal, payload) in outerBatch.Reverse())
            await ReceiveAsync(repository, signal, payload);

        var combined = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
        Require(combined is { ActiveEventCount: 3, IsExactConserved: true }
            && combined.GlobalExactTokens is { TotalTokens: 28, FreshInputTokens: 19, CachedInputTokens: 4,
                OutputTokens: 5, ReasoningOutputTokens: 1 }
            && await ScalarAsync(repository, $"""
                SELECT count(*) FROM harness_usage_events p JOIN harness_usage_events l ON p.superseded_by_key=l.event_key
                JOIN otlp_usage_signals sp ON sp.event_key=p.event_key
                JOIN otlp_usage_signals sl ON sl.event_key=l.event_key
                WHERE p.trace_id='{OtherTrace}' AND sp.kind='span' AND p.operation_name='invoke_agent'
                  AND p.supersede_state='superseded_by_higher_tier'
                  AND sl.kind='log' AND l.supersede_state='active';
                """) == 1,
            $"Child log did not suppress outer invoke_agent span while keeping nested logs active (spanFirst={spanFirst}).");
    }

    private static async Task CheckGeminiLlmCallMatrixAsync(Func<string, Func<TelemetryRepository, Task>, Task> check)
    {
        // 1) No T1: streaming nested (L2 -> P), streaming standalone (L2), non-streaming same-span (L2).
        var noNativeModes = new (string Label, bool Streaming, bool Nested)[]
        {
            ("stream-nested", true, true),
            ("stream-standalone", true, false),
            ("nonstream", false, true)
        };
        foreach (var (label, streaming, nested) in noNativeModes)
        {
            foreach (var order in new[] { "logs-span", "span-logs", "api-span-det", "det-span-api" })
            {
                await check($"gemini-llm-call-{label}-{order}", r => CheckGeminiLlmCallCaseAsync(
                    r, streaming, nested, withNative: false, resumed: false, order));
            }
        }

        // 2) With local T1: all 6 arrival permutations of {logs, span, native}, streaming and non-streaming.
        var allSixOrders = new[]
        {
            "logs-span-t1", "span-logs-t1", "logs-t1-span",
            "span-t1-logs", "t1-logs-span", "t1-span-logs"
        };
        foreach (var streaming in new[] { true, false })
        {
            var mode = streaming ? "stream" : "nonstream";
            foreach (var order in allSixOrders)
            {
                await check($"gemini-llm-call-t1-{mode}-{order}", r => CheckGeminiLlmCallCaseAsync(
                    r, streaming, nested: true, withNative: true, resumed: false, order));
            }
        }

        // 3) --resume with active T1 loopback coverage gate and a different process-startup session ID on the span.
        foreach (var order in new[] { "t1-logs-span", "t1-span-logs", "logs-span-t1", "span-logs-t1" })
        {
            await check($"gemini-llm-call-resume-{order}", r => CheckGeminiLlmCallCaseAsync(
                r, streaming: true, nested: true, withNative: true, resumed: true, order));
        }
    }

    private static async Task CheckGeminiLlmCallCaseAsync(TelemetryRepository repository,
        bool streaming, bool nested, bool withNative, bool resumed, string order)
    {
        var logSpanId = streaming ? Parent : Leaf;
        var spanParentId = nested ? Parent : null;
        var spanSession = resumed ? "process-startup-session" : GeminiSession;

        var api = GeminiApi(time: At, rich: true, traceId: Trace, spanId: logSpanId, stamp: "2025-01-01T00:00:00.000Z");
        var details = GeminiDetails("R-call", time: "1735689600001000000", provider: "gcp.vertex_ai",
            output: 1, traceId: Trace, spanId: logSpanId, stamp: "2025-01-01T00:00:00.000Z", operation: "generate_content");
        var span = GeminiSpans(GeminiLlmCallSpan(Trace, Leaf, spanParentId, input: 10, output: 1, session: spanSession));

        if (resumed)
        {
            repository.CurrentHarnessCoverage = () => new HarnessDedupContext
            {
                ActiveTier1LoopbackSessions = new HashSet<(string, string)> { (HarnessIds.GeminiCli, GeminiSession) }
            };
        }

        try
        {
            async Task StepAsync(string step)
            {
                switch (step)
                {
                    case "logs": await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(api, details)); break;
                    case "api": await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(api)); break;
                    case "det": await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(details)); break;
                    case "span": await ReceiveAsync(repository, OtelSignalKind.Traces, span); break;
                    case "t1": await WriteRichGeminiNativeAsync(repository); break;
                    default: throw new InvalidOperationException("Unknown step: " + step);
                }
            }

            async Task AssertCallAsync(string phase)
            {
                var overview = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
                Require(overview is { ActiveEventCount: 1, IsExactConserved: true }
                    && overview.GlobalExactTokens is { TotalTokens: 12, FreshInputTokens: 6, CachedInputTokens: 4,
                        OutputTokens: 2, ReasoningOutputTokens: 1 }
                    && await ScalarAsync(repository, "SELECT count(*) FROM otlp_usage_signals WHERE kind='span';") == 0
                    && await ScalarAsync(repository, "SELECT count(*) FROM harness_usage_events;") == (withNative ? 3 : 2)
                    && await ScalarAsync(repository, $"""
                        SELECT count(*) FROM otel_events
                        WHERE signal_kind='span' AND harness_id='gemini_cli' AND operation_name='llm_call'
                          AND trace_id='{Trace}' AND span_id='{Leaf}';
                        """) == 1
                    && await ScalarAsync(repository, "SELECT count(*) FROM otlp_span_edges;") == (nested ? 1 : 0),
                    $"Gemini llm_call spec failed ({order}, {phase}, streaming={streaming}, nested={nested}, t1={withNative}, resumed={resumed}): "
                    + $"total={overview.GlobalExactTokens.TotalTokens}, cache={overview.GlobalExactTokens.CachedInputTokens}, thoughts={overview.GlobalExactTokens.ReasoningOutputTokens}.");
            }

            foreach (var step in order.Split('-'))
                await StepAsync(step);
            await AssertCallAsync("initial");

            var replays = withNative
                ? new[] { "api", "det", "span", "t1", "span", "det", "api" }
                : new[] { "api", "det", "span", "det", "api" };
            foreach (var replay in replays)
            {
                await StepAsync(replay);
                await AssertCallAsync("replay-" + replay);
            }
        }
        finally
        {
            repository.CurrentHarnessCoverage = null;
        }
    }

    private static async Task CheckNonGeminiLlmCallUnaffectedAsync(TelemetryRepository repository)
    {
        // A non-Gemini service emitting an llm_call span must still be metered normally.
        var foreignLlmCall = ServiceSpans("custom-agent", Call(Trace, Leaf, null, 10, 2, operation: "llm_call"));
        await ReceiveAsync(repository, OtelSignalKind.Traces, foreignLlmCall);
        await ExpectUsageAsync(repository, 10, 2, "non-Gemini llm_call span");

        // A standard Gemini CLI chat span (neither operation nor span name is llm_call) remains metered.
        var geminiChat = ServiceSpans(GeminiService, Call(OtherTrace, Leaf, null, 10, 2, operation: "chat"));
        await ReceiveAsync(repository, OtelSignalKind.Traces, geminiChat);
        await ExpectUsageAsync(repository, 20, 4, "standard Gemini chat span");

        // A Gemini CLI span identified solely by span name "llm_call" (without gen_ai.operation.name) emits diagnostic + edge only.
        var nameOnlyLlmCall = GeminiSpans(GeminiLlmCallSpan(Trace, Chain, Parent, input: 10, output: 1, operation: null));
        await ReceiveAsync(repository, OtelSignalKind.Traces, nameOnlyLlmCall);
        await ExpectUsageAsync(repository, 20, 4, "Gemini span named llm_call without operation attribute");
        Require(await ScalarAsync(repository, $"""
            SELECT count(*) FROM otel_events
            WHERE signal_kind='span' AND harness_id='gemini_cli' AND operation_name='llm_call' AND span_id='{Chain}';
            """) == 1
            && await ScalarAsync(repository, $"""
                SELECT count(*) FROM otlp_span_edges
                WHERE trace_id='{Trace}' AND span_id='{Chain}' AND parent_span_id='{Parent}';
                """) == 1,
            "Gemini span named llm_call lost its diagnostic or span edge.");
    }

    private static async Task CheckGeminiEventTimestampWindowAsync(TelemetryRepository repository,
        bool reverse, bool sameTimestamp, bool missingTimestamp)
    {
        const string tenMsLater = "1735689600010000000";

        if (sameTimestamp)
        {
            // Identical explicit event.timestamp relaxes emittedAt drift (e.g. 10ms prompt serialization lag) -> pairs to 12.
            var api = GeminiApi(time: At, rich: true, stamp: "2025-01-01T00:00:00.123Z");
            var details = GeminiDetails("R-wide", time: tenMsLater, provider: "gcp.vertex_ai",
                output: 1, stamp: "2025-01-01T00:00:00.123Z", operation: "generate_content");
            var pair = reverse ? new[] { details, api } : new[] { api, details };
            foreach (var log in pair)
                await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            foreach (var log in pair.Reverse())
                await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            var overview = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
            Require(overview is { ActiveEventCount: 1, IsExactConserved: true }
                && overview.GlobalExactTokens is { TotalTokens: 12, FreshInputTokens: 6, CachedInputTokens: 4,
                    OutputTokens: 2, ReasoningOutputTokens: 1 },
                $"Same event.timestamp with 10ms emittedAt gap did not pair to 12 (reverse={reverse}): got {overview.GlobalExactTokens.TotalTokens}.");
            return;
        }

        if (!missingTimestamp)
        {
            // Distinct explicit event.timestamps 10ms apart represent two independent calls -> 24.
            var first = GeminiApi(time: At, stamp: "2025-01-01T00:00:00.200Z");
            var second = GeminiDetails("R-indep", time: tenMsLater, output: 2,
                stamp: "2025-01-01T00:00:00.210Z", operation: "generate_content");
            var pair = reverse ? new[] { second, first } : new[] { first, second };
            foreach (var log in pair)
                await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            foreach (var log in pair.Reverse())
                await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            var overview = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
            Require(overview is { ActiveEventCount: 2, IsExactConserved: true }
                && overview.GlobalExactTokens is { TotalTokens: 24, FreshInputTokens: 20, OutputTokens: 4 },
                $"Distinct event.timestamps 10ms apart were falsely merged (reverse={reverse}): got {overview.GlobalExactTokens.TotalTokens}.");
            return;
        }

        // Without explicit event.timestamp, strictly keep the original 5ms emittedAt limit:
        // 10ms apart stays separate (24), whereas 3ms apart pairs cleanly (+12 -> 36).
        var noStampApi10 = GeminiApi(time: At, stamp: null);
        var noStampDet10 = GeminiDetails("R-no-stamp-10", time: tenMsLater, output: 2, stamp: null, operation: "generate_content");
        var batch10 = reverse ? new[] { noStampDet10, noStampApi10 } : new[] { noStampApi10, noStampDet10 };
        foreach (var log in batch10)
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
        await ExpectUsageAsync(repository, 20, 4, $"missing event.timestamp 10ms apart (reverse={reverse})");

        var noStampApi3 = GeminiApi(time: "1735689601000000000", stamp: null);
        var noStampDet3 = GeminiDetails("R-no-stamp-3", time: "1735689601003000000", output: 2, stamp: null, operation: "generate_content");
        var batch3 = reverse ? new[] { noStampDet3, noStampApi3 } : new[] { noStampApi3, noStampDet3 };
        foreach (var log in batch3)
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
        await ExpectUsageAsync(repository, 30, 6, $"missing event.timestamp 3ms apart (reverse={reverse})");
    }

    private static async Task CheckGeminiFileAsync(TelemetryRepository repository, bool nativeFirst, bool includeDetails)
    {
        const string stem = "session-2026-12-20T12-00-aaaa1111";
        var tmp = Directory.CreateTempSubdirectory("tokenscope-gemini-");
        const string stamp = "2026-12-20T12:00:00Z";
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var nanos = (now.ToUnixTimeSeconds() * 1_000_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var id = Guid.NewGuid().ToString();
        var store = new HarnessUsageStore(repository.DatabasePath);
        try
        {
            var chats = tmp.CreateSubdirectory("project").CreateSubdirectory("chats");
            var file = Path.Combine(chats.FullName, stem + ".json");
            var snapshot = JsonSerializer.Serialize(new
            {
                messages = new[] { new { type = "gemini", id, timestamp = now, model = GeminiModel,
                    tokens = new { input = 10, output = 2, total = 12 } } },
                sessionId = GeminiSession
            });
            await File.WriteAllTextAsync(file, snapshot);
            var collector = new GeminiCliCollector(new GeminiCliCollectorOptions
            {
                TmpRootOverrides = [tmp.FullName], ColdFileTiering = false, CheckpointFlushInterval = TimeSpan.Zero
            });
            await using var discovery = new HarnessDiscoveryService(store, [collector],
                new HarnessDiscoveryOptions { WslDiscoveryEnabled = false, UtcNow = () => now });
            repository.CurrentHarnessCoverage = () => discovery.CurrentDedupContext;
            var decoder = new UniversalOtlpNormalizer(new());
            var api = decoder.Normalize(OtelSignalKind.Logs, GeminiLogs(GeminiApi(nanos, stamp: stamp))).Events.Single();
            var details = decoder.Normalize(OtelSignalKind.Logs, GeminiLogs(GeminiDetails(time: nanos, stamp: stamp))).Events.Single();
            var nativeKey = $"gemini_cli:windows:{stem}:{id}";

            async Task CollectAsync(int inserted)
            {
                var pass = await discovery.RefreshAsync(forceProbe: true);
                Require(pass.EventsRead == 1 && pass.EventsInserted == inserted
                    && discovery.CurrentDedupContext.IsTier1ActiveFor(api.Usage!)
                    && !discovery.CurrentDedupContext.IsTier1ActiveFor(api.Usage! with { SessionId = stem })
                    && await store.GetEventByKeyAsync(nativeKey) is
                        { SessionId: GeminiSession, SupersedeState: HarnessSupersedeState.Active, TotalTokens: 12 },
                    "Gemini file lost its original key, canonical session or scoped discovery evidence.");
                await ExpectUsageAsync(repository, 10, 2, "Gemini file");
            }

            async Task ExportAsync(UniversalOtelEvent item)
            {
                await repository.InsertUniversalOtelEventsAsync([item], CancellationToken.None);
                await ExpectUsageAsync(repository, 10, 2, "Gemini file and " + item.SchemaFamily);
            }

            if (nativeFirst) await CollectAsync(1);
            await ExportAsync(api);
            if (includeDetails) await ExportAsync(details);
            if (!nativeFirst) await CollectAsync(1);
            // Change the actual snapshot to force resubmission despite the checkpoint.
            await File.WriteAllTextAsync(file, " " + snapshot);
            await CollectAsync(0);
            repository.CurrentHarnessCoverage = null;
            if (includeDetails) await ExportAsync(details);
            await ExportAsync(api);
            Require(await store.GetEventByKeyAsync(api.Usage!.EventKey) is
                { SupersedeState: HarnessSupersedeState.SupersededByHigherTier } saved && saved.SupersededByKey == nativeKey
                && (!includeDetails || await store.GetEventByKeyAsync(details.Usage!.EventKey) is
                    { SupersedeState: HarnessSupersedeState.Duplicate, ResponseId: "R" } copy
                    && copy.SupersededByKey == saved.EventKey)
                && await ScalarAsync(repository, "SELECT count(*) FROM harness_usage_events;") == (includeDetails ? 3 : 2),
                "Gemini file replay broke a physical owner link or added a second charge.");
        }
        finally
        {
            repository.CurrentHarnessCoverage = null;
            store.ClearIdleConnectionPool();
            tmp.Delete(recursive: true);
        }
    }

    private static async Task CheckGeminiPairAsync(TelemetryRepository repository, bool reverse, bool together)
    {
        var api = GeminiApi(rich: true);
        var details = GeminiDetails(time: "1735689600001000000", provider: "gcp.vertex_ai", output: together ? 2 : 1);
        var (first, second) = reverse ? (details, api) : (api, details);
        async Task AssertPairAsync()
        {
            var overview = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
            Require(overview is { ActiveEventCount: 1, IsExactConserved: true }
                && overview.GlobalExactTokens is { TotalTokens: 12, FreshInputTokens: 6, CachedInputTokens: 4,
                    OutputTokens: 2, ReasoningOutputTokens: 1 }
                && await ScalarAsync(repository, """
                    SELECT count(*) FROM harness_usage_events d JOIN harness_usage_events a ON d.superseded_by_key=a.event_key
                    JOIN otlp_usage_signals s ON s.event_key=d.event_key
                    WHERE a.billing_provider_id='google' AND a.supersede_state='active' AND a.response_id IS NULL
                      AND d.billing_provider_id='gcp_vertex' AND d.supersede_state='duplicate'
                      AND d.response_id='R' AND s.response_id='R';
                    """) == 1, "Gemini log pairing lost cache, reasoning, ownership or the upstream response ID.");
        }

        if (together) await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(first, second));
        else
        {
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(first));
            Require(await ScalarAsync(repository, "SELECT total_tokens FROM harness_usage_events WHERE supersede_state='active';")
                == (reverse ? 11 : 12), "An unpaired Gemini log must count independently.");
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(second));
        }
        await AssertPairAsync();
        var point = Delta("input", 10, service: GeminiService, provider: "gcp.vertex_ai", model: GeminiModel,
            response: "R", harness: GeminiService, end: "1735689600001000000");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, point);
        await AssertPairAsync();
        foreach (var log in new[] { second, first })
        {
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            await AssertPairAsync();
        }
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events WHERE supersede_state='corroboration_only' AND input_tokens=10;
            """) == 1, "The details response ID could not account for a matching metric.");

        // No tuple or session match: the details identity alone must let T1 take over the API row.
        await WriteGeminiAsync(repository, 10, 2, BillingProviderIds.GcpVertex);
        await ExpectUsageAsync(repository, 10, 2, "Gemini native owner by details identity");
        foreach (var log in new[] { first, second })
        {
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            await ExpectUsageAsync(repository, 10, 2, "Gemini pair after T1");
        }
    }

    private static async Task CheckIndependentGeminiAsync(TelemetryRepository repository, bool reverse)
    {
        const string later = "1735689600500000000";
        var first = GeminiApi();
        var second = GeminiDetails("B", later);
        if (reverse) (first, second) = (second, first);
        await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(first, second));
        await ExpectUsageAsync(repository, 20, 4, "independent same-second Gemini exports");
        var other = new[] { GeminiDetails("A"), GeminiApi(later) };
        if (reverse) Array.Reverse(other);
        foreach (var log in other.Concat([first, second]))
        {
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            await ExpectUsageAsync(repository, 20, 4, "two same-second Gemini pairs");
        }
        Require(await ScalarAsync(repository, """
            SELECT count(DISTINCT superseded_by_key) FROM harness_usage_events WHERE supersede_state='duplicate';
            """) == 2, "A Gemini API log was used twice.");
        await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(
            GeminiApi(traceId: Trace), GeminiDetails("C", traceId: OtherTrace)));
        await ExpectUsageAsync(repository, 40, 8, "different traces at the very same instant");
    }

    private static async Task CheckOverlappingGeminiAsync(TelemetryRepository repository)
    {
        // Two calls inside the pairing window. Even an identical API export may
        // explain only one of two different response IDs.
        var first = GeminiApi();
        var detailA = GeminiDetails("A");
        var detailB = GeminiDetails("B", "1735689600001000000");
        await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(first, detailA, detailB));
        await ExpectUsageAsync(repository, 20, 4, "one API log and two distinct details");
        foreach (var log in new[] { detailB, first, GeminiApi("1735689600001000000"), detailA, detailB })
        {
            await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(log));
            await ExpectUsageAsync(repository, 20, 4, "overlapping pairs and individual retries");
        }
        Require(await ScalarAsync(repository, """
            SELECT count(DISTINCT superseded_by_key) FROM harness_usage_events WHERE supersede_state='duplicate';
            """) == 2, "Overlapping Gemini calls did not retain two distinct owners.");
        await ReceiveAsync(repository, OtelSignalKind.Logs, GeminiLogs(
            GeminiApi("1735689600002000000", stamp: "2025-01-01T00:00:00.002Z"),
            GeminiDetails("C", "1735689600003000000", stamp: "2025-01-01T00:00:00.003Z")));
        await ExpectUsageAsync(repository, 40, 8, "explicit Gemini event timestamps disagree");
    }

    private static Task WriteGeminiAsync(TelemetryRepository repository, int input, int output,
        string provider = BillingProviderIds.Google) =>
        new HarnessUsageStore(repository.DatabasePath).UpsertUsageEventsAsync([new HarnessUsageEvent
        {
            EventKey = "gemini_cli:windows:local:R", HarnessId = HarnessIds.GeminiCli,
            HarnessSourceTier = HarnessSourceTier.NativeResponseLedger, BillingProviderId = provider,
            SessionId = "local", TurnId = "R", ResponseId = "R", ModelRaw = "served",
            ObservedAt = DateTimeOffset.FromUnixTimeSeconds(1735689600), FreshInputTokens = input, OutputTokens = output
        }], HarnessDedupContext.Empty);

    private static async Task CheckTakeoverAsync(TelemetryRepository repository, bool nativeFirst)
    {
        var span = ServiceSpans(GeminiService, Call(Trace, Leaf, null, 88, 9, response: "R"));
        var input = Delta("input", 88, service: GeminiService, response: "R", harness: GeminiService);
        var output = Delta("output", 9, service: GeminiService, response: "R", harness: GeminiService);
        if (nativeFirst) await WriteGeminiAsync(repository, 88, 9);
        await ReceiveAsync(repository, OtelSignalKind.Traces, span);
        await ReceiveAsync(repository, OtelSignalKind.Metrics, input);
        await ReceiveAsync(repository, OtelSignalKind.Metrics, output);
        await ExpectUsageAsync(repository, 88, 9, "span and points before replay");
        if (!nativeFirst) await WriteGeminiAsync(repository, 88, 9);
        await ExpectUsageAsync(repository, 88, 9, "native ownership");
        foreach (var point in new[] { output, input })
        {
            await ReceiveAsync(repository, OtelSignalKind.Metrics, point);
            await ExpectUsageAsync(repository, 88, 9, "metric-only replay after takeover");
        }
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events s JOIN harness_usage_events w ON s.superseded_by_key=w.event_key
            WHERE s.supersede_state='superseded_by_higher_tier' AND s.response_id=w.response_id
              AND w.harness_source_tier=10 AND w.supersede_state='active';
            """) == 1 && await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events WHERE supersede_state='corroboration_only';
            """) == 2, "The native winner or its two corroborating points were lost.");
    }

    private static async Task CheckNativeDirectionsAsync(TelemetryRepository repository, bool nativeFirst, bool inputOnly)
    {
        var input = Delta("input", 88, service: GeminiService, response: "r", harness: GeminiService);
        var output = Delta("output", 9, service: GeminiService, response: "R", harness: GeminiService);
        var span = ServiceSpans(GeminiService, Call(Trace, Leaf, null, 88, 9, response: "R"));
        Task NativeAsync() => WriteGeminiAsync(repository, 88, inputOnly ? 0 : 9);

        async Task AssertRowsAsync()
        {
            await ExpectUsageAsync(repository, 88, 9, $"directional points, nativeFirst={nativeFirst}, inputOnly={inputOnly}");
            Require(await ScalarAsync(repository, "SELECT count(*) FROM harness_usage_events;") == (inputOnly ? 4 : 3)
                && await ScalarAsync(repository, """
                    SELECT count(*) FROM harness_usage_events WHERE harness_source_tier=10 AND response_id='R'
                        AND supersede_state='active' AND input_tokens=88 AND superseded_by_key IS NULL;
                    """) == 1
                && await ScalarAsync(repository, """
                    SELECT count(*) FROM otlp_usage_signals s JOIN harness_usage_events h USING(event_key)
                    WHERE s.kind='metric' AND s.response_id='r' AND h.response_id IS NULL AND h.input_tokens=88
                      AND h.supersede_state='corroboration_only' AND h.superseded_by_key IS NULL;
                    """) == 1
                && await ScalarAsync(repository, """
                    SELECT count(*) FROM otlp_usage_signals s JOIN harness_usage_events h USING(event_key)
                    WHERE s.kind='metric' AND s.response_id='R' AND h.response_id IS NULL AND h.output_tokens=9
                      AND h.supersede_state='active' AND h.superseded_by_key IS NULL;
                    """) == (inputOnly ? 1 : 0)
                && await ScalarAsync(repository, """
                    SELECT count(*) FROM otlp_usage_signals s JOIN harness_usage_events h USING(event_key)
                    WHERE s.kind='metric' AND h.supersede_state='corroboration_only' AND h.superseded_by_key IS NULL;
                    """) == (inputOnly ? 1 : 2)
                && await ScalarAsync(repository, """
                    SELECT count(*) FROM otlp_usage_signals s JOIN harness_usage_events h USING(event_key)
                    WHERE s.kind='span' AND h.supersede_state='superseded_by_higher_tier'
                      AND h.superseded_by_key='gemini_cli:windows:local:R';
                    """) == (inputOnly ? 1 : 0), "A directional metric or its owner has the wrong physical state.");
        }

        if (nativeFirst) await NativeAsync();
        if (inputOnly) await ReceiveAsync(repository, OtelSignalKind.Traces, span);
        await ReceiveAsync(repository, OtelSignalKind.Metrics, input);
        await ReceiveAsync(repository, OtelSignalKind.Metrics, output);
        await ExpectUsageAsync(repository, 88, 9, "before native replay");
        if (!nativeFirst)
        {
            Require(await ScalarAsync(repository, """
                SELECT count(*) FROM harness_usage_events WHERE supersede_state='corroboration_only';
                """) == (inputOnly ? 2 : 0), "Wrong point states before T1 took ownership.");
            await NativeAsync();
        }
        await AssertRowsAsync();
        foreach (var point in new[] { output, input })
        {
            await ReceiveAsync(repository, OtelSignalKind.Metrics, point);
            await AssertRowsAsync();
        }
        if (inputOnly)
        {
            await ReceiveAsync(repository, OtelSignalKind.Traces, span);
            await AssertRowsAsync();
        }
        await NativeAsync();
        await AssertRowsAsync();
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("output", 9, service: GeminiService,
            harness: GeminiService, response: "other"));
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, service: GeminiService,
            harness: GeminiService, provider: "openrouter", response: "R"));
        await NativeAsync();
        await ExpectUsageAsync(repository, 176, 18, "independent provider and response");
    }

    private static async Task CheckWinnerDirectionsAsync(TelemetryRepository repository)
    {
        // Only the duplicate span has the point's trace identity. Its log winner
        // has since yielded to a native row that reports input only.
        await ReceiveAsync(repository, OtelSignalKind.Logs, CompletionLog(88, 9, "R", service: GeminiService));
        await ReceiveAsync(repository, OtelSignalKind.Traces,
            ServiceSpans(GeminiService, Call(Trace, Leaf, null, 88, 9, response: "R")));
        await WriteGeminiAsync(repository, 88, 0);
        foreach (var (type, value) in new[] { ("input", 88), ("output", 9) })
            await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta(type, value, service: GeminiService,
                harness: GeminiService, response: "R", traceId: Trace, spanId: Leaf));
        await ExpectUsageAsync(repository, 88, 9, "only suppress directions counted by the final winner");
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events s JOIN harness_usage_events l ON s.superseded_by_key=l.event_key
            JOIN harness_usage_events w ON l.superseded_by_key=w.event_key
            WHERE s.supersede_state='duplicate' AND l.supersede_state='superseded_by_higher_tier'
              AND w.supersede_state='active' AND w.output_tokens=0;
            """) == 1, "The test did not exercise a duplicate followed by a native takeover.");
    }

    private static async Task CheckNativeBridgeAsync(TelemetryRepository repository, bool reverse)
    {
        await WriteGeminiAsync(repository, 10, 2);
        byte[][] requests =
        [
            ServiceSpans(GeminiService, Call(Trace, Parent, null, 10, 2, "invoke_agent")),
            ServiceSpans(GeminiService, Call(Trace, Leaf, Wrapper, 10, 2, response: "R")),
            ServiceSpans(GeminiService, new { traceId = Trace, spanId = Wrapper, parentSpanId = Parent })
        ];
        if (reverse) Array.Reverse(requests);
        foreach (var request in requests)
        {
            await ReceiveAsync(repository, OtelSignalKind.Traces, request);
            if (!reverse && request == requests[1]) await ExpectUsageAsync(repository, 20, 4, "native, missing bridge");
        }
        await ExpectUsageAsync(repository, 10, 2, "bridge to native winner");
        foreach (var request in requests.Reverse())
        {
            await ReceiveAsync(repository, OtelSignalKind.Traces, request);
            await ExpectUsageAsync(repository, 10, 2, "native bridge replay");
        }
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events p JOIN harness_usage_events l ON p.superseded_by_key=l.event_key
            JOIN harness_usage_events w ON l.superseded_by_key=w.event_key
            WHERE p.operation_name='invoke_agent' AND l.operation_name='chat' AND w.harness_source_tier=10
              AND p.trace_id=l.trace_id AND w.supersede_state='active';
            """) == 1, "Lost the physical leaf between its parent and its native winner.");

        // Neither span is active now. The late log must still yield through the bridge to the counted chat span.
        await ReceiveAsync(repository, OtelSignalKind.Logs,
            CompletionLog(10, 2, traceId: Trace, spanId: Parent, service: GeminiService));
        await ExpectUsageAsync(repository, 10, 2, "outer log with a native-owned child span");
        Require(await ScalarAsync(repository, $"""
            SELECT count(*) FROM harness_usage_events h JOIN otlp_usage_signals s USING(event_key)
            JOIN harness_usage_events l ON l.event_key=h.superseded_by_key
            WHERE h.trace_id='{Trace}' AND h.span_id='{Parent}' AND s.kind='log'
              AND h.supersede_state='superseded_by_higher_tier' AND l.span_id='{Leaf}' AND l.operation_name='chat';
            """) == 1, "Skipped a late outer log when no span was active.");
    }

    private static async Task CheckUnlinkedCallAsync(TelemetryRepository repository)
    {
        var leaf = ServiceSpans(GeminiService, Call(Trace, Leaf, Wrapper, 10, 2, response: "R"));
        repository.CurrentHarnessCoverage = () => new HarnessDedupContext
        {
            ActiveTier1ByPlatform = new HashSet<(string, string)> { (HarnessIds.GeminiCli, HarnessPlatformEnvs.OtlpLoopback) }
        };
        await repository.InsertUniversalOtelEventsAsync(
            new UniversalOtlpNormalizer(new()).Normalize(OtelSignalKind.Traces, leaf).Events, CancellationToken.None);
        repository.CurrentHarnessCoverage = null;
        Require(await ScalarAsync(repository, """
            SELECT count(*) FROM harness_usage_events WHERE supersede_state='corroboration_only' AND superseded_by_key IS NULL;
            """) == 1, "Expected an unlinked coverage-only observation.");
        await ReceiveAsync(repository, OtelSignalKind.Traces, ServiceSpans(GeminiService,
            Call(Trace, Parent, null, 10, 2, "invoke_agent")));
        await ReceiveAsync(repository, OtelSignalKind.Traces, ServiceSpans(GeminiService,
            new { traceId = Trace, spanId = Wrapper, parentSpanId = Parent }));
        await ExpectUsageAsync(repository, 10, 2, "unlinked leaf cannot suppress a parent");
        await ReceiveAsync(repository, OtelSignalKind.Metrics,
            Delta("input", 10, service: GeminiService, response: "R", harness: GeminiService));
        await ExpectUsageAsync(repository, 20, 2, "unlinked leaf cannot suppress a point");
    }

    private static async Task CheckMeterBoundariesAsync(TelemetryRepository repository)
    {
        await ReceiveAsync(repository, OtelSignalKind.Traces, MeterSpans(
            Call(Trace, Leaf, null, 88, 9, response: "call-a")));
        var input = Delta("input", 88, response: "call-a");
        var output = Delta("output", 9, response: "call-a");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, input);
        await ReceiveAsync(repository, OtelSignalKind.Metrics, output);
        await ExpectUsageAsync(repository, 88, 9, "two directions with the same response id");

        // Equal quantities and endpoints cannot bridge explicit dimension mismatches.
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, response: "call-b"));
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("output", 9, response: "call-b"));
        await ExpectUsageAsync(repository, 176, 18, "independent response id");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, model: "different"));
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, operation: "embeddings"));
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, provider: "anthropic"));
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, service: "other-service"));
        await ExpectUsageAsync(repository, 528, 18, "independent meters");

        // Same end, counts and dimensions. Only (Before, After] contains At.
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, start: Before, end: After));
        await ExpectUsageAsync(repository, 528, 18, "inside interval");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, start: At, end: After));
        await ExpectUsageAsync(repository, 616, 18, "open left boundary");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, start: At, end: After));
        await ExpectUsageAsync(repository, 616, 18, "independent interval replay");
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, provider: "custom-one"));
        await ReceiveAsync(repository, OtelSignalKind.Metrics, Delta("input", 88, provider: "custom-two"));
        await ExpectUsageAsync(repository, 792, 18, "providers sharing the custom billing bucket");
    }

    private static async Task CheckMutualYieldCycleAsync(TelemetryRepository repository, int permutation)
    {
        var items = new (OtelSignalKind Signal, byte[] Payload)[]
        {
            (OtelSignalKind.Logs, CompletionLog(10, 2, "q1", traceId: Trace, spanId: Parent)),
            (OtelSignalKind.Traces, MeterSpans(Call(Trace, Leaf, Wrapper, 10, 2, response: "q1"))),
            (OtelSignalKind.Traces, MeterSpans(new { traceId = Trace, spanId = Wrapper, parentSpanId = Parent }))
        };
        int[][] orders = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
        var seq = orders[permutation];
        foreach (var idx in seq)
            await ReceiveAsync(repository, items[idx].Signal, items[idx].Payload);
        await ExpectUsageAsync(repository, 10, 2, $"mutual-yield cycle order {permutation}");
        foreach (var idx in seq.Reverse())
        {
            await ReceiveAsync(repository, items[idx].Signal, items[idx].Payload);
            await ExpectUsageAsync(repository, 10, 2, $"mutual-yield cycle replay {permutation}/{idx}");
        }
        Require(await ScalarAsync(repository, "SELECT count(*) FROM harness_usage_events WHERE supersede_state='active';") == 1,
            $"mutual-yield cycle order {permutation} must leave exactly one active row.");
    }

    private static async Task ReceiveAsync(TelemetryRepository repository, OtelSignalKind signal, byte[] payload)
    {
        // A fresh receiver and repository per request rule out process-local ancestry or signal caches.
        var fresh = new TelemetryRepository(repository.DatabasePath)
        {
            CurrentHarnessCoverage = repository.CurrentHarnessCoverage
        };
        var receiver = new CodexOtelReceiver(fresh);
        using var body = new MemoryStream(payload);
        var result = await receiver.ReceiveSignalAsync(signal, body, payload.Length, "application/json", null);
        Require(result.Accepted && result.MalformedRecords == 0, $"Synthetic {signal} failed: {result.State}.");
    }

    private static async Task ExpectUsageAsync(TelemetryRepository repository, long input, long output, string label)
    {
        var snapshot = await new HarnessUsageStore(repository.DatabasePath).GetUsageOverviewAsync();
        var exact = snapshot.GlobalExactTokens;
        Require(exact.FreshInputTokens == input && exact.OutputTokens == output && exact.TotalTokens == input + output
            && snapshot.GlobalPartialTokens.IsZero && snapshot.GlobalEstimatedTokens.IsZero && snapshot.IsExactConserved,
            $"{label} expected {input}/{output}, got {exact.FreshInputTokens}/{exact.OutputTokens}.");
    }

    private static object[] CallAttributes(int input, int output, string operation, string? response, string? session)
    {
        var attributes = new List<object>
        {
            Attr("gen_ai.operation.name", operation), Attr("gen_ai.provider.name", "google_genai"),
            Attr("gen_ai.request.model", "asked"), Attr("gen_ai.response.model", "served"),
            Attr("gen_ai.usage.input_tokens", input), Attr("gen_ai.usage.output_tokens", output)
        };
        if (response != null) attributes.Add(Attr("gen_ai.response.id", response));
        if (session != null) attributes.Add(Attr("gen_ai.conversation.id", session));
        return WithPrivate(attributes.ToArray());
    }

    private static object Call(string traceId, string spanId, string? parentSpanId, int input, int output,
        string operation = "chat", string? response = null, string? session = null)
    {
        return new
        {
            traceId, spanId, parentSpanId, startTimeUnixNano = Before, endTimeUnixNano = At,
            name = Private, attributes = CallAttributes(input, output, operation, response, session)
        };
    }

    private static byte[] MeterSpans(params object[] spans) => ServiceSpans("metric-agent", spans);

    private static byte[] ServiceSpans(string service, params object[] spans) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        resourceSpans = new[]
        {
            new
            {
                resource = new { attributes = new[] { Attr("service.name", service), Attr("harness.name", service) } },
                scopeSpans = new[] { new { spans } }
            }
        }
    });

    private static byte[] Delta(string type, int value, string? start = Before, string end = At,
        string service = "metric-agent", string provider = "google_genai", string operation = "chat",
        string model = "asked", string? response = null, string harness = "metric-agent",
        string? traceId = null, string? spanId = null)
    {
        var attributes = new List<object>
        {
            Attr("gen_ai.operation.name", operation), Attr("gen_ai.provider.name", provider),
            Attr("gen_ai.request.model", model), Attr("gen_ai.token.type", type)
        };
        if (response != null) attributes.Add(Attr("gen_ai.response.id", response));
        var point = new { startTimeUnixNano = start, timeUnixNano = end, traceId, spanId, asInt = value, attributes };
        var sum = new { aggregationTemporality = 1, dataPoints = new[] { point } };
        var metrics = new[] { new { name = "gen_ai.client.token.usage", sum } };
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            resourceMetrics = new[]
            {
                new
                {
                    resource = new { attributes = new[] { Attr("service.name", service), Attr("harness.name", harness) } },
                    scopeMetrics = new[] { new { metrics } }
                }
            }
        });
    }
}
