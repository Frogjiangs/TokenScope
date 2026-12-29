using Microsoft.Data.Sqlite;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Harnesses;

public sealed partial class HarnessUsageStore
{
    // Native writes may precede the first receiver request, including on an upgraded store.
    internal const string OtlpUsageSchemaSql = """
        CREATE TABLE IF NOT EXISTS otlp_usage_signals (
            event_key TEXT PRIMARY KEY, meter TEXT NOT NULL, kind TEXT NOT NULL,
            start_ns INTEGER, end_ns INTEGER NOT NULL, service_version TEXT,
            request_model TEXT, response_model TEXT, explicit_session TEXT,
            response_id TEXT, span_id TEXT
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_otlp_usage_meter_time
            ON otlp_usage_signals(meter, kind, end_ns);
        CREATE INDEX IF NOT EXISTS ix_otlp_usage_signals_resp
            ON otlp_usage_signals(response_id COLLATE NOCASE, kind) WHERE response_id IS NOT NULL;
        CREATE TABLE IF NOT EXISTS otlp_gemini_logs (
            event_key TEXT PRIMARY KEY, scope TEXT NOT NULL, is_api INTEGER NOT NULL,
            end_ns INTEGER NOT NULL, event_ticks INTEGER, api_key TEXT
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX IF NOT EXISTS ix_otlp_gemini_api
            ON otlp_gemini_logs(api_key) WHERE api_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_otlp_gemini_peer
            ON otlp_gemini_logs(scope, is_api, end_ns);
        """;

    internal sealed class OtlpUsageBatch : List<HarnessUsageEvent>
    {
        public Dictionary<string, UniversalOtelEvent> Signals { get; } = new(StringComparer.Ordinal);
        public IReadOnlyDictionary<(string Trace, string Span), string>? Bridges { get; }

        public OtlpUsageBatch(IEnumerable<UniversalOtelEvent> events,
            IReadOnlyDictionary<(string Trace, string Span), string>? bridges)
        {
            Bridges = bridges;
            foreach (var item in events)
            {
                if (item.Cumulative || item.Usage is not { } row || !Signals.TryAdd(row.EventKey, item))
                    continue;

                // A directional metric is neither a full response nor a node in the span graph.
                // Retain its call identifiers for coverage, away from whole-response L1 arbitration.
                Add(item.SignalKind == OtelSignalKind.Metrics
                    ? row with
                    {
                        MetricResponseId = row.ResponseId, ResponseId = null, SpanId = null, ParentSpanId = null,
                        DedupLevel = HarnessDedupLevel.None, DedupFingerprint = "", ContentFingerprint = null
                    }
                    : item.SignalKind == OtelSignalKind.Logs && !row.IsOtlpLog
                        ? row with { IsOtlpLog = true }
                        : row);
            }
        }
    }

    internal async Task WriteOtlpBridgesAsync(
        IReadOnlyDictionary<(string Trace, string Span), string> bridges, CancellationToken cancellationToken)
    {
        // No usage (and hence no registry write or usage transaction) in this request.
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var traces = new HashSet<string>(StringComparer.Ordinal);
        await WriteEdgesAsync(connection, transaction, bridges, traces, cancellationToken);
        await ReconcileTracesAsync(connection, transaction, traces, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ReconcileOtlpBatchAsync(SqliteConnection connection, SqliteTransaction transaction,
        OtlpUsageBatch batch, IReadOnlyList<HarnessUsageEvent> rows, int start, int end,
        HashSet<(string Provider, string Id)> responses, CancellationToken cancellationToken)
    {
        var traces = new HashSet<string>(StringComparer.Ordinal);
        if (start == 0 && batch.Bridges is { Count: > 0 } bridges)
            await WriteEdgesAsync(connection, transaction, bridges, traces, cancellationToken);

        for (var i = start; i < end; i++)
        {
            var item = batch.Signals[rows[i].EventKey];
            await RecordSignalAsync(connection, transaction, item, cancellationToken);
            if (item.GeminiLogScope != null)
                await RecordGeminiLogAsync(connection, transaction, item, cancellationToken);
            if (item.SignalKind != OtelSignalKind.Metrics && item.TraceId is { } trace && item.SpanId != null)
                traces.Add(trace);
        }
        await ReconcileTracesAsync(connection, transaction, traces, cancellationToken);

        for (var i = start; i < end; i++)
        {
            var item = batch.Signals[rows[i].EventKey];
            if (item.GeminiLogScope != null)
                await PairGeminiLogAsync(connection, transaction, item, responses, cancellationToken);
        }
    }

    private static async Task ReconcileAnonymousMetersAsync(SqliteConnection connection, SqliteTransaction transaction,
        OtlpUsageBatch batch, IReadOnlyList<HarnessUsageEvent> rows, int start, int end,
        CancellationToken cancellationToken)
    {
        for (var i = start; i < end; i++)
        {
            var item = batch.Signals[rows[i].EventKey];
            if (item.SignalKind == OtelSignalKind.Metrics && item.Usage!.ResponseId != null) continue;
            await ReconcileMeterAsync(connection, transaction, item, cancellationToken);
        }
    }

    private static async Task RecordGeminiLogAsync(SqliteConnection connection, SqliteTransaction transaction,
        UniversalOtelEvent item, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO otlp_gemini_logs(event_key, scope, is_api, end_ns, event_ticks)
            VALUES ($key, $scope, $api, $end, $ticks);
            """;
        AddParam(command, "$key", item.Usage!.EventKey);
        AddParam(command, "$scope", item.GeminiLogScope);
        AddParam(command, "$api", item.SchemaFamily == "gemini_otel" ? 1 : 0);
        AddParam(command, "$end", item.EndNanos);
        AddParam(command, "$ticks", item.GeminiEventTicks);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // The scope includes the common input count. Compare shared timestamps and
    // allow semconv output to omit thoughts. Identical explicit event.timestamp values
    // relax emittedAt drift to 250ms (for large prompt-logging serialization) while
    // missing event.timestamp stays bounded to 5ms. A prior reservation wins on
    // single-row retries. The detail PK and unique api_key enforce one use of each observation.
    internal const string QueryGeminiPeerSql = """
        SELECT api.event_key, detail.event_key, detail.billing_provider_id, detail.response_id, d.api_key
        FROM otlp_gemini_logs incoming
        JOIN otlp_gemini_logs peer ON peer.scope = incoming.scope AND peer.is_api = 1 - incoming.is_api
            AND peer.end_ns BETWEEN incoming.end_ns - 250000000 AND incoming.end_ns + 250000000
        JOIN harness_usage_events api ON api.event_key =
            CASE incoming.is_api WHEN 1 THEN incoming.event_key ELSE peer.event_key END
        JOIN otlp_gemini_logs d ON d.event_key =
            CASE incoming.is_api WHEN 1 THEN peer.event_key ELSE incoming.event_key END
        JOIN harness_usage_events detail ON detail.event_key = d.event_key
        LEFT JOIN otlp_gemini_logs claimed ON claimed.api_key = api.event_key
        WHERE incoming.event_key = $key
          AND (
              (incoming.event_ticks IS NOT NULL AND peer.event_ticks = incoming.event_ticks)
              OR (
                  (incoming.event_ticks IS NULL OR peer.event_ticks IS NULL)
                  AND peer.end_ns BETWEEN incoming.end_ns - 5000000 AND incoming.end_ns + 5000000
              )
          )
          AND (d.api_key IS NULL OR d.api_key = api.event_key)
          AND (claimed.event_key IS NULL OR claimed.event_key = detail.event_key)
          AND api.is_leaf_llm_operation = 1 AND detail.is_leaf_llm_operation = 1
          AND (api.trace_id IS NULL OR detail.trace_id IS NULL OR api.trace_id = detail.trace_id)
          AND (api.span_id IS NULL OR detail.span_id IS NULL OR api.span_id = detail.span_id)
          AND (api.response_id IS NULL OR detail.response_id IS NULL OR api.response_id = detail.response_id)
          AND detail.output_tokens IN (api.output_tokens, api.output_tokens - api.reasoning_output_tokens)
        ORDER BY abs(incoming.end_ns - peer.end_ns), peer.event_key
        LIMIT 1;
        """;

    private static async Task PairGeminiLogAsync(SqliteConnection connection, SqliteTransaction transaction,
        UniversalOtelEvent item, HashSet<(string Provider, string Id)> responses, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryGeminiPeerSql;
        AddParam(command, "$key", item.Usage!.EventKey);
        string api, detail;
        bool reserved, identified;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return;
            api = reader.GetString(0);
            detail = reader.GetString(1);
            identified = !reader.IsDBNull(3);
            if (identified) responses.Add((reader.GetString(2), reader.GetString(3)));
            reserved = !reader.IsDBNull(4);
        }
        if (!reserved)
        {
            command.CommandText = "UPDATE otlp_gemini_logs SET api_key = $api WHERE event_key = $detail;";
            command.Parameters.Clear();
            AddParam(command, "$api", api);
            AddParam(command, "$detail", detail);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!identified)
            await ApplyGeminiPairAsync(connection, transaction, api, detail, [], cancellationToken);
    }

    // The detail keeps its original provider and response ID. A native match on
    // either member therefore takes over the rich API row, even across providers.
    private static async Task ApplyGeminiPairAsync(SqliteConnection connection, SqliteTransaction transaction,
        string apiKey, string detailKey, IReadOnlyList<HarnessUsageEvent> calls, CancellationToken cancellationToken)
    {
        var api = await ReadEventByKeyAsync(connection, transaction, apiKey, cancellationToken);
        var detail = await ReadEventByKeyAsync(connection, transaction, detailKey, cancellationToken);
        if (api == null || detail == null) return;

        var native = calls.FirstOrDefault(c => c.HarnessSourceTier == HarnessSourceTier.NativeResponseLedger
            && c.SupersedeState == HarnessSupersedeState.Active);
        var nativeKey = native?.EventKey ?? (detail.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
            ? detail.SupersededByKey : null);
        if (nativeKey != null && api.SupersedeState != HarnessSupersedeState.SupersededByHigherTier)
        {
            await ExecuteSupersedeUpdateAsync(connection, transaction, apiKey,
                HarnessSupersedeState.SupersededByHigherTier, nativeKey, cancellationToken);
        }
        else if (api.SupersedeState is HarnessSupersedeState.Duplicate or HarnessSupersedeState.Conflict
            && (api.SupersededByKey == detailKey || calls.Any(c => c.EventKey == api.SupersededByKey
                && c.SupersedeState == HarnessSupersedeState.Active)))
        {
            // Same-span arbitration may have picked the span before the API log was identified.
            await ExecuteSupersedeUpdateAsync(connection, transaction, apiKey,
                HarnessSupersedeState.Active, null, cancellationToken);
        }

        if (detail.SupersedeState != HarnessSupersedeState.Duplicate || detail.SupersededByKey != apiKey)
            await ExecuteSupersedeUpdateAsync(connection, transaction, detailKey,
                HarnessSupersedeState.Duplicate, apiKey, cancellationToken);

        foreach (var call in calls)
        {
            if (call.EventKey != apiKey && call.EventKey != detailKey && call.IsLeafLlmOperation
                && call.HarnessSourceTier == HarnessSourceTier.VerifiedOtlpGenAi
                && call.SupersedeState == HarnessSupersedeState.Active)
                await ExecuteSupersedeUpdateAsync(connection, transaction, call.EventKey,
                    HarnessSupersedeState.Duplicate, apiKey, cancellationToken);
        }
    }

    private static void TrackResponse(HashSet<(string Provider, string Id)> responses, HarnessUsageEvent row)
    {
        if ((row.ResponseId ?? row.MetricResponseId) is { } response && !string.IsNullOrWhiteSpace(response))
            responses.Add((row.BillingProviderId, response.Trim()));
    }

    // An L3 takeover can have no upstream ID, or a Gemini message UUID unrelated
    // to the ID on the details log. Collect the affected aliases before commit.
    internal const string QueryLinkedResponsesSql = """
        SELECT lower.billing_provider_id, lower.response_id, detail.billing_provider_id, detail.response_id
        FROM harness_usage_events lower
        LEFT JOIN otlp_gemini_logs g ON g.api_key = lower.event_key
        LEFT JOIN harness_usage_events detail ON detail.event_key = g.event_key
        WHERE lower.supersede_state = 'superseded_by_higher_tier'
          AND lower.superseded_by_key = $key AND lower.harness_source_tier > $tier;
        """;

    private static async Task TrackLinkedResponsesAsync(SqliteConnection connection, SqliteTransaction transaction,
        HarnessUsageEvent higher, HashSet<(string Provider, string Id)> responses, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryLinkedResponsesSql;
        AddParam(command, "$key", higher.EventKey);
        AddParam(command, "$tier", (int)higher.HarnessSourceTier);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(1)) responses.Add((reader.GetString(0), reader.GetString(1)));
            if (!reader.IsDBNull(3)) responses.Add((reader.GetString(2), reader.GetString(3)));
        }
    }

    internal const string QueryResponseSignalsSql = """
        SELECT h.event_key, g.api_key, h.output_tokens, h.supersede_state
        FROM otlp_usage_signals s
        JOIN harness_usage_events h ON h.event_key = s.event_key
        LEFT JOIN otlp_gemini_logs g ON g.event_key = s.event_key
        WHERE s.response_id COLLATE NOCASE = $response AND h.billing_provider_id = $provider
          AND (g.api_key IS NOT NULL OR (s.kind = 'metric' AND h.superseded_by_key IS NULL
              AND h.supersede_state IN ('active', 'corroboration_only')));
        """;

    private static async Task ReconcileResponsesAsync(SqliteConnection connection, SqliteTransaction transaction,
        HashSet<(string Provider, string Id)> responses, CancellationToken cancellationToken)
    {
        if (responses.Count == 0) return;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryResponseSignalsSql;
        var provider = command.Parameters.Add("$provider", SqliteType.Text);
        var response = command.Parameters.Add("$response", SqliteType.Text);
        var pairs = new List<(string Api, string Detail)>();
        var points = new List<(string Key, bool Output, bool Active)>();
        foreach (var identity in responses)
        {
            provider.Value = identity.Provider;
            response.Value = identity.Id;
            pairs.Clear();
            points.Clear();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (!reader.IsDBNull(1)) pairs.Add((reader.GetString(1), reader.GetString(0)));
                    else points.Add((reader.GetString(0), reader.GetInt64(2) > 0, reader.GetString(3) == "active"));
                }
            }
            if (pairs.Count == 0 && points.Count == 0) continue;
            var calls = await ReadPersistedByResponseIdAsync(connection, transaction, identity.Provider,
                identity.Id, "", cancellationToken);
            foreach (var pair in pairs)
                await ApplyGeminiPairAsync(connection, transaction, pair.Api, pair.Detail, calls, cancellationToken);

            // With no identified call, preserve any discovery-only gate. Pairing
            // may just have changed the call's owner, so read its final link.
            if (points.Count == 0 || calls.Count == 0) continue;
            if (pairs.Count != 0)
                calls = await ReadPersistedByResponseIdAsync(connection, transaction, identity.Provider,
                    identity.Id, "", cancellationToken);

            var inputCovered = false;
            var outputCovered = false;
            foreach (var call in calls)
            {
                if (!call.IsLeafLlmOperation || call.HarnessSourceTier > HarnessSourceTier.VerifiedOtlpGenAi) continue;
                var winner = await ResolveCountedCallAsync(connection, transaction, call, cancellationToken);
                if (winner == null) continue;
                inputCovered |= winner.TotalTokens > winner.OutputTokens;
                outputCovered |= winner.OutputTokens > 0;
            }

            foreach (var point in points)
            {
                var covered = point.Output ? outputCovered : inputCovered;
                var shouldBeActive = !covered;
                if (point.Active == shouldBeActive) continue;
                await ExecuteSupersedeUpdateAsync(connection, transaction, point.Key,
                    covered ? HarnessSupersedeState.CorroborationOnly : HarnessSupersedeState.Active,
                    null, cancellationToken);
            }
        }
    }

    // Same ownership rules as CountedCallJoin. Resolve by PK only, never through
    // a same-tier parent rollup or a coverage-only observation without an owner.
    private static async Task<HarnessUsageEvent?> ResolveCountedCallAsync(SqliteConnection connection,
        SqliteTransaction transaction, HarnessUsageEvent call, CancellationToken cancellationToken)
    {
        HashSet<string>? visited = null;
        while (call.SupersedeState != HarnessSupersedeState.Active)
        {
            if (call.SupersededByKey is not { } key || !(visited ??= []).Add(key)) return null;
            var owner = await ReadEventByKeyAsync(connection, transaction, key, cancellationToken);
            if (owner == null || !(call.SupersedeState is HarnessSupersedeState.Duplicate or HarnessSupersedeState.Conflict
                || (call.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
                    && owner.HarnessSourceTier < call.HarnessSourceTier))) return null;
            call = owner;
        }
        return call.Exactness == HarnessExactness.Exact && call.IsLeafLlmOperation && call.TotalTokens > 0 ? call : null;
    }

    private static async Task WriteEdgesAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyDictionary<(string Trace, string Span), string> edges, HashSet<string> traces,
        CancellationToken cancellationToken)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR IGNORE INTO otlp_span_edges(trace_id, span_id, parent_span_id)
            VALUES ($trace, $span, $parent);
            """;
        foreach (var ((trace, span), parent) in edges)
        {
            insert.Parameters.Clear();
            AddParam(insert, "$trace", trace);
            AddParam(insert, "$span", span);
            AddParam(insert, "$parent", parent);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            traces.Add(trace);
        }
    }

    // The signal owns the OTLP dimensions, but a different row may own the tokens.
    // Follow copies and actual tier changes, never a rollup -> child edge at the same
    // tier. UNION terminates a cycle without inventing a winner for it.
    private const string CountedCallJoin = """
        JOIN harness_usage_events winner ON winner.event_key =
            CASE WHEN call.supersede_state = 'active' THEN call.event_key ELSE (
                WITH RECURSIVE owners(event_key) AS (
                    SELECT call.event_key
                    UNION
                    SELECT target.event_key FROM owners
                    JOIN harness_usage_events source ON source.event_key = owners.event_key
                    JOIN harness_usage_events target ON target.event_key = source.superseded_by_key
                    WHERE source.supersede_state IN ('duplicate', 'conflict')
                       OR (source.supersede_state = 'superseded_by_higher_tier'
                           AND target.harness_source_tier < source.harness_source_tier)
                )
                SELECT h.event_key FROM owners JOIN harness_usage_events h USING(event_key)
                WHERE h.supersede_state = 'active'
            ) END
          AND winner.exactness = 'exact' AND winner.is_leaf_llm_operation = 1 AND winner.total_tokens > 0
        """;

    private static async Task ReconcileTracesAsync(SqliteConnection connection, SqliteTransaction transaction,
        HashSet<string> traces, CancellationToken cancellationToken)
    {
        foreach (var trace in traces)
        {
            var rows = await ReadTraceSpansAsync(connection, transaction, trace, cancellationToken);
            var spans = rows.Where(row => row.SpanId != null
                && row.HarnessSourceTier == HarnessSourceTier.VerifiedOtlpGenAi).ToArray();
            if (spans.Length < 2) continue;

            await using var query = connection.CreateCommand();
            query.Transaction = transaction;
            AddParam(query, "$trace", trace);
            if (spans.GroupBy(row => row.SpanId).Any(group => group.Count() > 1))
            {
                // L1 handles two known responses. When one is missing, require the
                // very same operation span and matching content across log and trace.
                // Keep the linked call, then the identified call, then the span.
                query.CommandText = $"""
                    UPDATE harness_usage_events AS copy
                    SET supersede_state = 'duplicate', superseded_by_key = call.event_key
                    FROM harness_usage_events call
                    JOIN otlp_usage_signals s ON s.event_key = call.event_key
                    JOIN otlp_usage_signals c ON c.meter = s.meter
                    {CountedCallJoin}
                    WHERE call.trace_id = $trace AND call.span_id IS NOT NULL
                      AND copy.event_key = c.event_key AND copy.trace_id = call.trace_id AND copy.span_id = call.span_id
                      AND copy.supersede_state = 'active' AND call.supersede_state IN ('active', 'superseded_by_higher_tier')
                      AND copy.is_leaf_llm_operation = 1 AND call.is_leaf_llm_operation = 1
                      AND call.exactness = 'exact' AND copy.content_fingerprint = call.content_fingerprint
                      AND ((s.kind = 'log' AND c.kind = 'span') OR (s.kind = 'span' AND c.kind = 'log'))
                      AND (s.service_version IS NULL OR c.service_version IS NULL OR s.service_version = c.service_version)
                      AND (s.explicit_session IS NULL OR c.explicit_session IS NULL OR s.explicit_session = c.explicit_session)
                      AND (s.request_model IS NULL OR c.request_model IS NULL OR s.request_model = c.request_model)
                      AND (call.agent_name IS NULL OR copy.agent_name IS NULL OR call.agent_name = copy.agent_name)
                      AND (call.operation_name IS NULL OR copy.operation_name IS NULL OR call.operation_name = copy.operation_name)
                      AND (copy.response_id IS NULL OR call.response_id IS NULL)
                      AND (copy.response_id IS NULL OR winner.response_id IS NULL OR copy.response_id = winner.response_id)
                      AND (call.supersede_state <> 'active'
                        OR (copy.response_id IS NULL AND (call.response_id IS NOT NULL OR s.kind = 'span')));
                    """;
                await query.ExecuteNonQueryAsync(cancellationToken);
            }
            query.CommandText = "SELECT span_id, parent_span_id FROM otlp_span_edges WHERE trace_id = $trace;";
            var parents = new Dictionary<(string Trace, string Span), string>();
            await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    parents.Add((trace, reader.GetString(0)), reader.GetString(1));
            }
            if (parents.Count == 0 && spans.All(row => row.ParentSpanId == null)) continue;

            var logKeys = await ApplyTraceCoveringPassAsync(connection, transaction, trace, spans, parents, cancellationToken);
            if (await ReviveOrphanedLeafCopiesAsync(connection, transaction, trace, parents, logKeys, cancellationToken))
            {
                var refreshed = (await ReadTraceSpansAsync(connection, transaction, trace, cancellationToken))
                    .Where(row => row.SpanId != null && row.HarnessSourceTier == HarnessSourceTier.VerifiedOtlpGenAi)
                    .ToArray();
                await ApplyTraceCoveringPassAsync(connection, transaction, trace, refreshed, parents, cancellationToken);
            }
        }
    }

    private static async Task<HashSet<string>> ApplyTraceCoveringPassAsync(SqliteConnection connection,
        SqliteTransaction transaction, string trace, HarnessUsageEvent[] spans,
        Dictionary<(string Trace, string Span), string> parents, CancellationToken cancellationToken)
    {
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        AddParam(query, "$trace", trace);

        // Re-read activity after same-span arbitration, including logs with no active span left.
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var logKeys = new HashSet<string>(StringComparer.Ordinal);
        query.CommandText = """
            SELECT s.event_key, s.kind, h.supersede_state
            FROM harness_usage_events h
            JOIN otlp_usage_signals s ON s.event_key = h.event_key
            WHERE h.trace_id IS NOT NULL AND h.trace_id = $trace;
            """;
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var eventKey = reader.GetString(0);
                var kind = reader.GetString(1);
                if (kind == "log") logKeys.Add(eventKey);
                if ((kind is "span" or "log") && reader.GetString(2) == "active") activeKeys.Add(eventKey);
            }
        }
        if (activeKeys.Count == 0) return logKeys;

        var counted = new HashSet<string>(StringComparer.Ordinal);
        query.CommandText = $"""
            SELECT call.event_key FROM harness_usage_events call
            {CountedCallJoin}
            WHERE call.trace_id = $trace AND call.span_id IS NOT NULL
              AND call.supersede_state <> 'active' AND call.is_leaf_llm_operation = 1;
            """;
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                counted.Add(reader.GetString(0));
        }
        var covered = UniversalOtlpNormalizer.CoveredAncestors(spans, parents, counted, logKeys);
        foreach (var row in spans)
        {
            var winners = logKeys.Contains(row.EventKey) ? covered.ForLogs : covered.ForSpans;
            if (activeKeys.Contains(row.EventKey)
                && winners.TryGetValue((trace, row.SpanId!), out var leaf) && leaf != row.EventKey)
            {
                await ExecuteSupersedeUpdateAsync(connection, transaction, row.EventKey,
                    HarnessSupersedeState.SupersededByHigherTier, leaf, cancellationToken);
            }
        }
        return logKeys;
    }

    private static async Task<bool> ReviveOrphanedLeafCopiesAsync(SqliteConnection connection,
        SqliteTransaction transaction, string trace, Dictionary<(string Trace, string Span), string> parents,
        HashSet<string> logKeys, CancellationToken cancellationToken)
    {
        // When a log/outer row on an ancestor span won L1 before the bridge arrived, the covering pass
        // retires that ancestor in favour of the descendant span whose count relied on it. Revive one
        // leaf copy per call (span before log) and re-run covering so neither row vanishes nor doubles.
        var rows = (await ReadTraceSpansAsync(connection, transaction, trace, cancellationToken))
            .Where(row => row.SpanId != null && row.HarnessSourceTier == HarnessSourceTier.VerifiedOtlpGenAi)
            .ToArray();
        if (!rows.Any(row => row.SupersedeState is HarnessSupersedeState.Duplicate or HarnessSupersedeState.Conflict))
            return false;

        var byKey = new Dictionary<string, HarnessUsageEvent>(rows.Length, StringComparer.Ordinal);
        var states = new Dictionary<string, (HarnessSupersedeState State, string? By)>(rows.Length, StringComparer.Ordinal);
        var spanParents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ((_, child), parent) in parents)
            spanParents[child] = parent;
        foreach (var row in rows)
        {
            byKey[row.EventKey] = row;
            states[row.EventKey] = (row.SupersedeState, row.SupersededByKey);
            if (!logKeys.Contains(row.EventKey) && !string.IsNullOrEmpty(row.ParentSpanId))
                spanParents[row.SpanId!] = row.ParentSpanId;
        }

        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var cur = row.SpanId!;
            var seen = new HashSet<string>(StringComparer.Ordinal) { cur };
            while (spanParents.TryGetValue(cur, out var next) && seen.Add(next))
            {
                ancestors.Add(next);
                cur = next;
            }
        }

        static bool SameCall(HarnessUsageEvent a, HarnessUsageEvent b) =>
            string.Equals(a.SpanId, b.SpanId, StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(a.ResponseId) && !string.IsNullOrWhiteSpace(b.ResponseId)
                && a.BillingProviderId == b.BillingProviderId
                && string.Equals(a.ResponseId, b.ResponseId, StringComparison.OrdinalIgnoreCase));

        var ordered = rows
            .OrderBy(row => logKeys.Contains(row.EventKey) ? 1 : 0)
            .ThenBy(row => row.EventKey, StringComparer.Ordinal)
            .ToArray();
        var revived = false;
        foreach (var row in ordered)
        {
            var (st, _) = states[row.EventKey];
            if (st is not (HarnessSupersedeState.Duplicate or HarnessSupersedeState.Conflict)
                || !row.IsLeafLlmOperation || row.Exactness != HarnessExactness.Exact
                || row.Tokens.TotalTokens <= 0 || ancestors.Contains(row.SpanId!))
                continue;

            var owner = row;
            var chain = new HashSet<string>(StringComparer.Ordinal);
            while (owner != null
                && states[owner.EventKey].State is HarnessSupersedeState.Duplicate or HarnessSupersedeState.Conflict
                && chain.Add(owner.EventKey))
            {
                var nextKey = states[owner.EventKey].By;
                owner = nextKey != null && byKey.TryGetValue(nextKey, out var nextRow) ? nextRow : null;
            }
            if (owner == null) continue;
            var (ownerState, ownerBy) = states[owner.EventKey];
            if (ownerState != HarnessSupersedeState.SupersededByHigherTier
                || ownerBy == null || !byKey.ContainsKey(ownerBy)
                || string.Equals(owner.SpanId, row.SpanId, StringComparison.Ordinal))
                continue;

            HarnessUsageEvent? activePeer = null;
            foreach (var peer in ordered)
            {
                if (peer.EventKey != row.EventKey
                    && states[peer.EventKey].State == HarnessSupersedeState.Active
                    && !ancestors.Contains(peer.SpanId!)
                    && SameCall(peer, row))
                {
                    activePeer = peer;
                    break;
                }
            }

            var nextState = activePeer != null ? HarnessSupersedeState.Duplicate : HarnessSupersedeState.Active;
            var nextBy = activePeer?.EventKey;
            await ExecuteSupersedeUpdateAsync(connection, transaction, row.EventKey, nextState, nextBy, cancellationToken);
            states[row.EventKey] = (nextState, nextBy);
            if (nextState == HarnessSupersedeState.Active) revived = true;
        }
        return revived;
    }

    private static async Task RecordSignalAsync(SqliteConnection connection, SqliteTransaction transaction,
        UniversalOtelEvent item, CancellationToken cancellationToken)
    {
        var usage = item.Usage!;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO otlp_usage_signals (
                event_key, meter, kind, start_ns, end_ns, service_version, request_model, response_model,
                explicit_session, response_id, span_id
            ) VALUES (
                $key, $meter, $kind, $start, $end, $version, $request, $response, $session, $responseId, $span
            );
            """;
        AddParam(command, "$key", usage.EventKey);
        AddParam(command, "$meter", item.Meter);
        AddParam(command, "$kind", item.SignalKind switch
        {
            OtelSignalKind.Metrics => "metric",
            OtelSignalKind.Logs => "log",
            _ => "span"
        });
        AddParam(command, "$start", item.StartNanos);
        AddParam(command, "$end", item.EndNanos);
        AddParam(command, "$version", item.ServiceVersion);
        AddParam(command, "$request", item.RequestModel);
        AddParam(command, "$response", item.ResponseModel);
        AddParam(command, "$session", item.ExplicitSession);
        AddParam(command, "$responseId", usage.ResponseId);
        AddParam(command, "$span", item.SpanId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReconcileMeterAsync(SqliteConnection connection, SqliteTransaction transaction,
        UniversalOtelEvent item, CancellationToken cancellationToken)
    {
        var metric = item.SignalKind == OtelSignalKind.Metrics;
        var usage = item.Usage!;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A delta covers calls completed in (start,end]. Without a start, require a
        // point inside the span or an explicit call identity. An aggregate can cover
        // other calls too, so retain the whole point without claiming a duplicate.
        command.CommandText = $"""
            UPDATE harness_usage_events SET supersede_state = 'corroboration_only'
            WHERE supersede_state = 'active' AND event_key IN (
                SELECT m.event_key
                FROM otlp_usage_signals m
                JOIN otlp_usage_signals s ON s.meter = m.meter
                JOIN harness_usage_events point ON point.event_key = m.event_key
                JOIN harness_usage_events call ON call.event_key = s.event_key
                {CountedCallJoin}
                WHERE {(metric ? "m" : "s")}.event_key = $key AND m.kind = 'metric' AND s.kind IN ('span', 'log')
                  AND call.exactness = 'exact'
                  AND call.is_leaf_llm_operation = 1
                  AND (point.harness_id <> 'unknown'
                    OR (point.trace_id = call.trace_id AND m.span_id = s.span_id))
                  AND ((point.output_tokens > 0 AND call.output_tokens > 0 AND winner.output_tokens > 0)
                    OR (point.input_tokens > 0 AND call.total_tokens > call.output_tokens
                      AND winner.total_tokens > winner.output_tokens))
                  AND s.end_ns >= $lowerBound
                  AND m.end_ns >= coalesce(s.start_ns, s.end_ns)
                  AND (s.end_ns > m.start_ns AND s.end_ns <= m.end_ns
                    OR (m.start_ns IS NULL AND ((s.kind = 'span' AND m.end_ns <= s.end_ns)
                      OR (point.trace_id = call.trace_id AND m.span_id = s.span_id))))
                  AND (m.service_version IS NULL OR s.service_version IS NULL OR m.service_version = s.service_version)
                  AND (point.operation_name IS NULL OR point.operation_name = call.operation_name)
                  AND (point.agent_name IS NULL OR point.agent_name = call.agent_name)
                  AND (m.request_model IS NULL OR m.request_model = coalesce(s.request_model, call.model_raw))
                  AND (m.response_model IS NULL OR m.response_model = coalesce(s.response_model, call.model_raw))
                  AND (m.request_model IS NOT NULL OR m.response_model IS NOT NULL
                    OR point.model_raw IS NULL OR point.model_raw = call.model_raw)
                  AND (m.explicit_session IS NULL OR m.explicit_session = s.explicit_session)
                  AND m.response_id IS NULL
                  AND (point.trace_id IS NULL OR point.trace_id = call.trace_id)
                  AND (m.span_id IS NULL OR m.span_id = s.span_id)
            );
            """;
        AddParam(command, "$key", usage.EventKey);
        // Bound indexed call lookups, except for an open-ended point with an explicit call id.
        AddParam(command, "$lowerBound", !metric ? 0L : item.StartNanos
            ?? (item.TraceId != null && item.SpanId != null ? 0L : item.EndNanos));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
