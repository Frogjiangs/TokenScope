using System.Text.Json;
using TokenScope.Core.Harnesses;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Storage;

public static partial class HarnessCoreAndDedupSpecs
{
    private static async Task ResponseIdentityReconciliationAsync(string root)
    {
        var native = NativeCall("1") with
        {
            ModelRaw = "gpt-4.1", ObservedAt = DateTimeOffset.FromUnixTimeSeconds(1735689600)
        };
        var gemini = native with
        {
            EventKey = "gemini_cli:windows:session-s:A", HarnessId = HarnessIds.GeminiCli,
            SessionId = "session-s", TurnId = "A", ResponseId = "A",
            ModelRaw = "gemini-test", BillingProviderId = BillingProviderIds.Google,
            FreshInputTokens = 12, OutputTokens = 0
        };

        // Only the meter retains the original response. The usage row must stay out of L1.
        var different = IdentitySignal(OtelSignalKind.Metrics, gemini, "google_genai", "B");
        var same = IdentitySignal(OtelSignalKind.Metrics, gemini, "google_genai", "A");
        var router = IdentitySignal(OtelSignalKind.Traces, native, "openrouter", null);
        foreach (var localFirst in new[] { true, false })
        {
            await CheckTupleAsync("metric-distinct", gemini, different, localFirst, expectMatch: false);
            await CheckTupleAsync("metric-same", gemini, same, localFirst, expectMatch: true);
            await CheckTupleAsync("provider-distinct", native, router, localFirst, expectMatch: false);
        }

        var span = IdentitySignal(OtelSignalKind.Traces, native, "openai", "R");
        var log = IdentitySignal(OtelSignalKind.Logs, native, "openai", "R");
        var independent = IdentitySignal(OtelSignalKind.Logs, native, "openai", "other");
        foreach (var logFirst in new[] { true, false })
        foreach (var localFirst in new[] { true, false })
        {
            var path = Path.Combine(root, $"response-copies-{logFirst}-{localFirst}.db");
            var repository = new TelemetryRepository(path);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var store = new HarnessUsageStore(path);
            var (first, second) = logFirst ? (log, span) : (span, log);
            if (localFirst) await store.UpsertUsageEventsAsync([native]);
            var signals = new[] { first, second, second, first };
            for (var i = 0; i < signals.Length; i++)
            {
                var signal = signals[i];
                await repository.InsertUniversalOtelEventsAsync([signal], CancellationToken.None);
                if (!localFirst && i == 0) await store.UpsertUsageEventsAsync([native]);
                var saved = await store.GetEventByKeyAsync(signal.Usage!.EventKey);
                var overview = await store.GetUsageOverviewAsync();
                Expect(saved is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier }
                    && saved.SupersededByKey == native.EventKey
                    && overview.ActiveEventCount == 1 && overview.GlobalExactTokens.TotalTokens == 12,
                    $"The {signal.SignalKind} copy lost the existing native winner (logFirst={logFirst}, localFirst={localFirst}).");
            }

            await repository.InsertUniversalOtelEventsAsync([independent], CancellationToken.None);
            await store.UpsertUsageEventsAsync([native]);
            Expect(await store.GetEventByKeyAsync(independent.Usage!.EventKey)
                    is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null }
                && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 24,
                "A different response reused an occupied native call.");
        }

        // A reference to an absent external row cannot establish a counted owner for a new copy.
        var external = new HarnessUsageStore(Path.Combine(root, "response-no-owner.db"));
        await external.UpsertUsageEventsAsync([span.Usage!]);
        Expect(await external.ReconcileHigherTierEventsAsync([native]) == 1, "Missing external match fixture.");
        await external.UpsertUsageEventsAsync([log.Usage!]);
        Expect(await external.GetEventByKeyAsync(log.Usage!.EventKey)
                is { SupersedeState: HarnessSupersedeState.Active, SupersededByKey: null }
            && (await external.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
            "A link without a counted winner suppressed a new observation.");

        async Task CheckTupleAsync(string label, HarnessUsageEvent local, UniversalOtelEvent signal,
            bool localFirst, bool expectMatch)
        {
            var path = Path.Combine(root, $"{label}-{localFirst}.db");
            var repository = new TelemetryRepository(path);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var store = new HarnessUsageStore(path);
            for (var pass = 0; pass < 2; pass++)
            {
                var nativeBeforeSignal = pass == 0 ? localFirst : !localFirst;
                if (nativeBeforeSignal) await store.UpsertUsageEventsAsync([local]);
                await repository.InsertUniversalOtelEventsAsync([signal], CancellationToken.None);
                store = new HarnessUsageStore(path);
                if (!nativeBeforeSignal)
                {
                    if (!expectMatch)
                    {
                        Expect(await store.ReconcileHigherTierEventsAsync([local]) == 0,
                            $"{label} was consumed by external reconciliation.");
                    }
                    await store.UpsertUsageEventsAsync([local]);
                }

                var saved = await store.GetEventByKeyAsync(signal.Usage!.EventKey);
                var overview = await store.GetUsageOverviewAsync();
                var expectedState = expectMatch ? HarnessSupersedeState.SupersededByHigherTier : HarnessSupersedeState.Active;
                Expect(saved is { ResponseId: null, DedupLevel: HarnessDedupLevel.L3Tuple }
                    && saved.SupersedeState == expectedState
                    && saved.SupersededByKey == (expectMatch ? local.EventKey : null)
                    && await store.GetEventByKeyAsync(local.EventKey) is { SupersedeState: HarnessSupersedeState.Active }
                    && overview.ActiveEventCount == (expectMatch ? 1 : 2)
                    && overview.GlobalExactTokens.TotalTokens == (expectMatch ? 12 : 24)
                    && overview.IsExactConserved,
                    $"{label} incorrect winner or total (localFirst={localFirst}, pass={pass}).");
                if (local.BillingProviderId != signal.BillingProviderId)
                {
                    Expect(overview.ByBillingProvider.Count == 2
                        && overview.ByBillingProvider.All(row => row.ExactTokens.TotalTokens == 12),
                        "The two known billing providers should each retain their own 12 tokens.");
                }
            }
        }
    }

    private static UniversalOtelEvent IdentitySignal(
        OtelSignalKind kind, HarnessUsageEvent local, string provider, string? response)
    {
        static object Attr(string key, string stringValue) => new { key, value = new { stringValue } };
        var service = local.HarnessId == HarnessIds.GeminiCli ? "gemini-cli" : "opencode";
        var resource = new { attributes = new[] { Attr("service.name", service) } };
        var attributes = new List<object>
        {
            Attr("gen_ai.operation.name", "chat"), Attr("gen_ai.provider.name", provider),
            Attr("gen_ai.request.model", local.ModelRaw!), Attr("gen_ai.conversation.id", local.SessionId)
        };
        if (response != null) attributes.Add(Attr("gen_ai.response.id", response));
        var timeUnixNano = local.ObservedAt.ToUnixTimeMilliseconds() * 1_000_000;
        object request;
        if (kind == OtelSignalKind.Metrics)
        {
            attributes.Add(Attr("gen_ai.token.type", "input"));
            var point = new { startTimeUnixNano = timeUnixNano - 1, timeUnixNano, asInt = 12, attributes };
            var sum = new { aggregationTemporality = 1, dataPoints = new[] { point } };
            var metrics = new[] { new { name = "gen_ai.client.token.usage", sum } };
            request = new { resourceMetrics = new[] { new { resource, scopeMetrics = new[] { new { metrics } } } } };
        }
        else
        {
            attributes.Add(Attr("gen_ai.usage.input_tokens", "10"));
            attributes.Add(Attr("gen_ai.usage.output_tokens", "2"));
            if (kind == OtelSignalKind.Traces)
            {
                var span = new
                {
                    traceId = "0123456789abcdef0123456789abcdef", spanId = "1111111111111111",
                    startTimeUnixNano = timeUnixNano - 1, endTimeUnixNano = timeUnixNano, attributes
                };
                var scopeSpans = new[] { new { spans = new[] { span } } };
                request = new { resourceSpans = new[] { new { resource, scopeSpans } } };
            }
            else
            {
                var log = new { eventName = "gen_ai.client.inference.operation.details", timeUnixNano, attributes };
                var scopeLogs = new[] { new { logRecords = new[] { log } } };
                request = new { resourceLogs = new[] { new { resource, scopeLogs } } };
            }
        }

        var normalizer = new UniversalOtlpNormalizer(new CodexOtelReceiverOptions());
        return normalizer.Normalize(kind, JsonSerializer.SerializeToUtf8Bytes(request)).Events.Single();
    }
}
