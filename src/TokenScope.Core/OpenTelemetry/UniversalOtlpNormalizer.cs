using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;

namespace TokenScope.Core.OpenTelemetry;

internal enum OtelSignalKind { Logs, Traces, Metrics }

internal interface IOtlpPayloadDecoder
{
    UniversalOtlpBatch Normalize(OtelSignalKind signal, ReadOnlyMemory<byte> payload);
}

// Only the whitelisted projection survives disposal of the request's JsonDocument.
// Codex keeps its original event key, fields and storage-only diagnostic semantics.
internal sealed record UniversalOtelEvent(
    OtelSignalKind SignalKind,
    string SchemaFamily,
    string HarnessId,
    string BillingProviderId,
    string? ServiceName,
    string? ServiceVersion,
    string? TraceId,
    string? SpanId,
    string? ParentSpanId,
    CodexOtelEvent Diagnostic,
    HarnessUsageEvent? Usage,
    bool Cumulative = false)
{
    public bool IsCodex => SchemaFamily == "codex_otel";
    public long? StartNanos { get; init; }
    public long EndNanos { get; init; }
    public string? ExplicitSession { get; init; }
    public string? RequestModel { get; init; }
    public string? ResponseModel { get; init; }
    public string? LegacyMetricKey { get; init; }
    public string? Meter { get; init; }
    public string? GeminiLogScope { get; init; }
    public long? GeminiEventTicks { get; init; }
    public string? AgentName { get; init; }
    public string? OperationName { get; init; }
    public decimal? CostUsd { get; init; }
}

// The receiver counts only diagnostic events. An export can also consist entirely
// of unmetered spans connecting two other exports.
internal sealed class UniversalOtelEvents : List<UniversalOtelEvent>
{
    public Dictionary<(string Trace, string Span), string> Bridges { get; } = [];
}

internal sealed class UniversalOtlpBatch
{
    public UniversalOtelEvents Events { get; } = [];
    public string? ErrorCode { get; init; }
    public int TotalRecords { get; set; }
    public int UnknownRecords { get; set; }
    public int MalformedRecords { get; set; }
    public int CodexRecords { get; set; }
    public int CodexUnknown { get; set; }
    public int CodexMalformed { get; set; }
    public bool HasOtherHarness { get; set; }
}

internal sealed partial class UniversalOtlpNormalizer : IOtlpPayloadDecoder
{
    private readonly CodexOtelReceiverOptions _options;
    private readonly CodexOtlpJsonNormalizer _codex;

    public UniversalOtlpNormalizer(CodexOtelReceiverOptions options)
    {
        _options = options;
        _codex = new CodexOtlpJsonNormalizer(options);
    }

    public UniversalOtlpBatch Normalize(OtelSignalKind signal, ReadOnlyMemory<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return new() { ErrorCode = "empty_body" };
        }

        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
            var (resourceKey, scopeKey, recordsKey) = signal switch
            {
                OtelSignalKind.Logs => ("resourceLogs", "scopeLogs", "logRecords"),
                OtelSignalKind.Traces => ("resourceSpans", "scopeSpans", "spans"),
                OtelSignalKind.Metrics => ("resourceMetrics", "scopeMetrics", "metrics"),
                _ => throw new ArgumentOutOfRangeException(nameof(signal))
            };
            var resources = Field(document.RootElement, resourceKey);
            if (resources.ValueKind != JsonValueKind.Array)
            {
                return new() { ErrorCode = "unsupported_otlp_structure" };
            }

            var batch = new UniversalOtlpBatch();
            foreach (var group in resources.EnumerateArray())
            {
                var scopes = Field(group, scopeKey);
                if (scopes.ValueKind != JsonValueKind.Array)
                {
                    batch.MalformedRecords++;
                    continue;
                }

                var resource = new Resource(Attributes.Read(
                    Field(group, "resource"), _options.MaximumAttributesPerRecord));
                foreach (var scope in scopes.EnumerateArray())
                {
                    var records = Field(scope, recordsKey);
                    if (records.ValueKind != JsonValueKind.Array)
                    {
                        batch.MalformedRecords++;
                        continue;
                    }

                    foreach (var record in records.EnumerateArray())
                    {
                        if (signal == OtelSignalKind.Metrics && IsTokenMetric(record, out var points, out var cumulative))
                        {
                            // Each data point consumes the same budget as a span or log.
                            if (points.GetArrayLength() > _options.MaximumRecordsPerRequest - batch.TotalRecords)
                            {
                                return new() { ErrorCode = "record_limit_exceeded" };
                            }
                            foreach (var point in points.EnumerateArray())
                            {
                                batch.TotalRecords++;
                                NormalizeRecord(batch, signal, resource, point, cumulative);
                            }
                            continue;
                        }

                        if (++batch.TotalRecords > _options.MaximumRecordsPerRequest)
                        {
                            return new() { ErrorCode = "record_limit_exceeded" };
                        }
                        if (signal == OtelSignalKind.Metrics)
                        {
                            if (Text(Field(record, "name")) == TokenMetric)
                            {
                                batch.MalformedRecords++;
                            }
                            else
                            {
                                batch.UnknownRecords++;
                            }
                            continue;
                        }

                        NormalizeRecord(batch, signal, resource, record, cumulative: false);
                    }
                }
            }

            if (signal == OtelSignalKind.Traces)
            {
                SuppressAncestors(batch.Events);
            }
            return batch;
        }
        catch (JsonException)
        {
            return new() { ErrorCode = "invalid_json" };
        }
        catch (InvalidOperationException)
        {
            // System.Text.Json can defer UTF-8 and invalid surrogate errors until GetString.
            return new() { ErrorCode = "invalid_json" };
        }
    }

    private void NormalizeRecord(
        UniversalOtlpBatch batch, OtelSignalKind signal, Resource resource, JsonElement record,
        bool cumulative)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            batch.MalformedRecords++;
            return;
        }

        var trace = HexId(record, "traceId", 32);
        var span = HexId(record, "spanId", 16);
        var parent = HexId(record, "parentSpanId", 16);
        var attributes = Attributes.Read(record, _options.MaximumAttributesPerRecord);
        void KeepBridge()
        {
            if (signal == OtelSignalKind.Traces && resource.Valid && attributes.Valid
                && trace != null && span != null && parent != null && span != parent)
            {
                batch.Events.Bridges.TryAdd((trace, span), parent);
            }
        }

        var name = attributes.Identifier("event.name") ?? Identifier(Text(Field(record, "eventName")));
        var service = resource.Service;
        var version = resource.Version;
        var explicitHarness = resource.Harness;
        var family = Family(signal, name, service, attributes);

        if (signal == OtelSignalKind.Logs && family is (null or "codex_otel"))
        {
            // Unknown and malformed legacy records must keep the original classification.
            var codex = family == "codex_otel";
            if (codex) batch.CodexRecords++;
            else if (name is not null) batch.HasOtherHarness = true;
            var outcome = _codex.TryNormalizeRecord(record);
            switch (outcome.State)
            {
                case CodexOtlpJsonNormalizer.RecordState.Accepted:
                    var item = outcome.Event!;
                    var driver = HarnessIds.FromCodexOriginator(item.Originator);
                    var harness = explicitHarness is not null || service is not null && item.Originator is null
                        ? HarnessIds.FromOtlpService(service, explicitHarness) : driver;
                    batch.Events.Add(new(signal, "codex_otel", harness, BillingProviderIds.OpenAi,
                        service, version, trace, span, parent, item, null));
                    break;
                case CodexOtlpJsonNormalizer.RecordState.Unknown:
                    batch.UnknownRecords++;
                    if (codex) batch.CodexUnknown++;
                    break;
                case CodexOtlpJsonNormalizer.RecordState.Malformed:
                    batch.MalformedRecords++;
                    if (codex) batch.CodexMalformed++;
                    break;
            }
            return;
        }

        if (family is null)
        {
            KeepBridge();
            batch.UnknownRecords++;
            return;
        }

        batch.HasOtherHarness = true;
        if (!attributes.Valid || !resource.Valid)
        {
            batch.MalformedRecords++;
            return;
        }

        var defaultHarness = family switch
        {
            "claude_otel" => HarnessIds.ClaudeCode,
            "gemini_otel" => HarnessIds.GeminiCli,
            _ => null
        };
        var harnessId = HarnessIds.FromOtlpService(service ?? defaultHarness, explicitHarness);
        var result = MapUsage(signal, family, name, harnessId, trace, span, parent,
            record, resource, attributes, cumulative, out var malformed);
        if (malformed)
        {
            batch.MalformedRecords++;
        }
        else if (result is not null)
        {
            if (result.Usage is null)
            {
                KeepBridge();
            }
            batch.Events.Add(result);
        }
        else
        {
            KeepBridge();
        }
    }

    private static string? Family(
        OtelSignalKind signal, string? name, string? service, Attributes attributes)
    {
        if (signal == OtelSignalKind.Metrics)
        {
            return "genai_semconv";
        }
        if (signal == OtelSignalKind.Logs)
        {
            if (name?.StartsWith("codex.", StringComparison.Ordinal) == true)
            {
                return "codex_otel";
            }
            if (name == "claude_code.api_request") return "claude_otel";
            if (name == "gemini_cli.api_response") return "gemini_otel";
            if (name?.StartsWith("gen_ai.", StringComparison.Ordinal) == true) return "genai_semconv";
            if (service is "claude-code" or "claude_code") return "claude_otel";
            if (service is "gemini-cli" or "gemini_cli") return "gemini_otel";
        }

        return attributes.IsGenAi ? "genai_semconv" : null;
    }

    internal static (Dictionary<(string Trace, string Span), string> ForSpans,
        Dictionary<(string Trace, string Span), string> ForLogs) CoveredAncestors(
        IReadOnlyList<HarnessUsageEvent> rows, Dictionary<(string Trace, string Span), string> parents,
        IReadOnlySet<string>? countedByWinner = null,
        IReadOnlySet<string>? logEventKeys = null)
    {
        var hasLogs = false;
        foreach (var row in rows)
        {
            if (row.IsOtlpLog || logEventKeys?.Contains(row.EventKey) == true)
                hasLogs = true;
            else if (row is { TraceId: { } trace, SpanId: { } span, ParentSpanId: { } parent })
                parents[(trace, span)] = parent;
        }

        var ancestorSpans = new HashSet<(string Trace, string Span)>();
        foreach (var row in rows)
        {
            if (row is not { TraceId: { } trace, SpanId: { } span, Exactness: HarnessExactness.Exact, TotalTokens: > 0 })
            {
                continue;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal) { span };
            var current = span;
            while (parents.TryGetValue((trace, current), out var parent) && visited.Add(parent))
            {
                if (!ancestorSpans.Add((trace, parent))) break;
                current = parent;
            }
        }

        // A child log can cover a rollup span, but only a metered child span can cover an outer log.
        var forSpans = new Dictionary<(string Trace, string Span), string>();
        var forLogs = new Dictionary<(string Trace, string Span), string>();
        foreach (var usage in rows)
        {
            var isLog = usage.IsOtlpLog || logEventKeys?.Contains(usage.EventKey) == true;
            if (usage is not { TraceId: { } trace, SpanId: { } span, IsLeafLlmOperation: true, TotalTokens: > 0 }
                || usage.Exactness != HarnessExactness.Exact
                || (usage.SupersedeState != HarnessSupersedeState.Active && countedByWinner?.Contains(usage.EventKey) != true)
                || (!isLog && ancestorSpans.Contains((trace, span))))
            {
                continue;
            }

            // A log may have reached this ancestor first. Continue until both applicable maps are covered.
            while (parents.TryGetValue((trace, span), out var parent))
            {
                var added = forSpans.TryAdd((trace, parent), usage.EventKey);
                if (hasLogs && !isLog) added |= forLogs.TryAdd((trace, parent), usage.EventKey);
                if (!added) break;
                span = parent;
            }
        }

        return (forSpans, forLogs);
    }

    private static void SuppressAncestors(UniversalOtelEvents events)
    {
        var usages = new List<HarnessUsageEvent>(events.Count);
        HashSet<string>? logKeys = null;
        foreach (var item in events)
        {
            if (item.SignalKind == OtelSignalKind.Metrics || item.Usage is not { } usage) continue;
            usages.Add(usage);
            if (item.SignalKind == OtelSignalKind.Logs)
            {
                logKeys ??= new HashSet<string>(StringComparer.Ordinal);
                logKeys.Add(usage.EventKey);
            }
        }
        if (usages.Count < 2) return;

        var covered = CoveredAncestors(usages, new(events.Bridges), logEventKeys: logKeys);
        for (var i = 0; i < events.Count; i++)
        {
            var item = events[i];
            if (item is { SignalKind: not OtelSignalKind.Metrics, TraceId: { } trace, SpanId: { } span, Usage: { } usage }
                && (item.SignalKind == OtelSignalKind.Logs || usage.IsOtlpLog ? covered.ForLogs : covered.ForSpans)
                    .TryGetValue((trace, span), out var winner) && winner != usage.EventKey)
            {
                // Retain lineage for later reconciliation without charging the aggregate.
                events[i] = item with
                {
                    Diagnostic = item.Diagnostic with { Usage = null },
                    Usage = usage with
                    {
                        IsLeafLlmOperation = false,
                        SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                        SupersededByKey = winner
                    }
                };
            }
        }
    }

    private static JsonElement Field(JsonElement owner, string key) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? HexId(JsonElement owner, string key, int length)
    {
        var value = Text(Field(owner, key));
        return value?.Length == length && value.All(Uri.IsHexDigit) && value.Any(c => c != '0')
            ? value.ToLowerInvariant() : null;
    }
}
