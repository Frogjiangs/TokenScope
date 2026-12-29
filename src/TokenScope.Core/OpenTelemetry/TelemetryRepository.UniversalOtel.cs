using Microsoft.Data.Sqlite;
using TokenScope.Core.Harnesses;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static readonly string[] ExtraOtelColumns =
    [
        "signal_kind", "schema_family", "harness_id", "billing_provider_id",
        "service_name", "service_version", "response_id", "trace_id", "span_id", "parent_span_id",
        "agent_name", "operation_name", "cost_usd", "dedup_fingerprint", "superseded_by_key"
    ];

    private volatile bool _universalOtelReady;
    private HarnessUsageStore? _otlpUsageStore;
    internal Func<HarnessDedupContext>? CurrentHarnessCoverage { get; set; }

    internal async Task<(int Inserted, int CodexInserted)> InsertUniversalOtelEventsAsync(
        IReadOnlyList<UniversalOtelEvent> events, CancellationToken cancellationToken)
    {
        var bridges = CollectBridges(events);
        if (events.Count == 0 && bridges is not { Count: > 0 }) return (0, 0);

        // No historical database work on deferred receiver startup. Only an actual
        // batch can trigger additive DDL, and Codex never enters the harness ledger.
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureUniversalOtelSchemaAsync(connection, cancellationToken);

        if (events.Any(e => !e.IsCodex) || bridges is { Count: > 0 })
        {
            var store = LazyInitializer.EnsureInitialized(ref _otlpUsageStore,
                () => new HarnessUsageStore(DatabasePath));
            if (events.Any(e => e.LegacyMetricKey != null))
            {
                await store.EnsureSchemaAsync(cancellationToken);
                events = await ResolveMetricReplaysAsync(connection, events, cancellationToken);
            }
            await WriteHarnessEventsAsync(store, events.Where(e => !e.IsCodex).ToArray(), bridges, cancellationToken);
        }
        if (events.Count == 0) return (0, 0);

        // Reuse every legacy binding (including the response.completed fields)
        // and the original 128-row writer yield points. Only code-defined parameter
        // names supply column identifiers. Every incoming value is bound.
        await using var command = connection.CreateCommand();
        ConfigureCodexOtelInsertCommand(command, events[0].Diagnostic);
        foreach (var column in ExtraOtelColumns)
        {
            AddParameter(command, "$" + column, null);
        }
        var parameters = command.Parameters.Cast<SqliteParameter>().Select(p => p.ParameterName).ToArray();
        var columns = parameters.Select(p => p[1..]);
        command.CommandText = $"INSERT OR IGNORE INTO otel_events ({string.Join(", ", columns)}) "
            + $"VALUES ({string.Join(", ", parameters)});";
        command.Prepare();

        var inserted = 0;
        var codexInserted = 0;
        for (var start = 0; start < events.Count; start += CodexOtelWriteBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            command.Transaction = (SqliteTransaction)transaction;
            var changedContext = false;
            var end = Math.Min(events.Count, start + CodexOtelWriteBatchSize);
            for (var i = start; i < end; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = events[i];
                SetCodexOtelInsertParameters(command, item.Diagnostic);
                BindUniversalFields(command, item);
                var added = await command.ExecuteNonQueryAsync(cancellationToken);
                inserted += added;
                if (item.IsCodex) codexInserted += added;
                changedContext |= added > 0 && (item.Diagnostic.ContextWindow is > 0
                    || item.Diagnostic.EventKind == "response.completed");
            }
            await transaction.CommitAsync(cancellationToken);
            command.Transaction = null;
            if (changedContext) MarkRunwayFilterCommitted();
        }
        return (inserted, codexInserted);
    }

    // A pre-upgrade point has the original key but no meter row. Probe only that key
    // and retain it on retry, including the generated session id used by older writers.
    private static async Task<IReadOnlyList<UniversalOtelEvent>> ResolveMetricReplaysAsync(
        SqliteConnection connection, IReadOnlyList<UniversalOtelEvent> events, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT h.session_id FROM harness_usage_events h
            LEFT JOIN otel_events e ON e.event_key = h.event_key
            LEFT JOIN otlp_usage_signals s ON s.event_key = h.event_key
            WHERE h.event_key = $key AND h.started_at IS $started AND h.agent_name IS $agent
              AND (e.event_key IS NULL OR (e.service_name IS $service AND e.service_version IS $version))
              AND (s.event_key IS NULL OR (s.meter = $meter AND s.start_ns IS $start AND s.end_ns = $end
                AND s.request_model IS $request AND s.response_model IS $response));
            """;
        var resolved = events.ToArray();
        for (var i = 0; i < resolved.Length; i++)
        {
            var item = resolved[i];
            if (item.LegacyMetricKey is not { } key || item.Usage is not { } usage) continue;
            command.Parameters.Clear();
            AddParameter(command, "$key", key);
            AddParameter(command, "$started", usage.StartedAt?.UtcDateTime.ToString("O"));
            AddParameter(command, "$agent", usage.AgentName);
            AddParameter(command, "$service", item.ServiceName);
            AddParameter(command, "$version", item.ServiceVersion);
            AddParameter(command, "$meter", item.Meter);
            AddParameter(command, "$start", item.StartNanos);
            AddParameter(command, "$end", item.EndNanos);
            AddParameter(command, "$request", item.RequestModel);
            AddParameter(command, "$response", item.ResponseModel);
            if (await command.ExecuteScalarAsync(cancellationToken) is string session)
            {
                resolved[i] = item with
                {
                    Usage = usage with { EventKey = key, SessionId = session },
                    Diagnostic = item.Diagnostic with { EventKey = key, ConversationId = session }
                };
            }
        }
        return resolved;
    }

    private async Task WriteHarnessEventsAsync(
        HarnessUsageStore store, UniversalOtelEvent[] events,
        IReadOnlyDictionary<(string Trace, string Span), string>? bridges, CancellationToken cancellationToken)
    {
        var registry = events.GroupBy(e => e.HarnessId, StringComparer.Ordinal)
            .Select(group => HarnessRegistryDefaults.CreateOtlpAutoRegistryEntry(
                group.Key, group.Max(e => e.Diagnostic.Timestamp)))
            .ToArray();
        await store.UpsertRegistryEntriesAsync(registry, cancellationToken);

        var usage = new HarnessUsageStore.OtlpUsageBatch(events, bridges);
        if (usage.Count == 0)
        {
            if (bridges is { Count: > 0 })
                await store.WriteOtlpBridgesAsync(bridges, cancellationToken);
            return;
        }

        // Always replay the idempotent sidecar upsert. A failure between ledger
        // and diagnostic commits must be repairable by the exporter's retry.
        await store.UpsertUsageEventsAsync(usage, CurrentHarnessCoverage?.Invoke() ?? HarnessDedupContext.Empty,
            cancellationToken);
    }

    private static IReadOnlyDictionary<(string Trace, string Span), string>? CollectBridges(
        IReadOnlyList<UniversalOtelEvent> events)
    {
        var existing = (events as UniversalOtelEvents)?.Bridges;
        Dictionary<(string Trace, string Span), string>? merged = null;
        foreach (var item in events)
        {
            if (item is { SignalKind: OtelSignalKind.Traces, Usage: null, TraceId: { } trace, SpanId: { } span, ParentSpanId: { } parent }
                && span != parent
                && existing?.ContainsKey((trace, span)) != true)
            {
                merged ??= existing is null
                    ? new Dictionary<(string Trace, string Span), string>()
                    : new Dictionary<(string Trace, string Span), string>(existing);
                merged.TryAdd((trace, span), parent);
            }
        }
        return merged ?? existing;
    }

    private static void BindUniversalFields(SqliteCommand command, UniversalOtelEvent item)
    {
        void Bind(string name, object? value) => command.Parameters[name].Value = value ?? DBNull.Value;

        Bind("$signal_kind", item.SignalKind switch
        {
            OtelSignalKind.Traces => "span",
            OtelSignalKind.Metrics => "metric",
            _ => "log"
        });
        Bind("$schema_family", item.SchemaFamily);
        Bind("$harness_id", item.HarnessId);
        Bind("$billing_provider_id", item.BillingProviderId);
        Bind("$service_name", item.ServiceName);
        Bind("$service_version", item.ServiceVersion);
        Bind("$response_id", item.Usage?.ResponseId);
        Bind("$trace_id", item.TraceId);
        Bind("$span_id", item.SpanId);
        Bind("$parent_span_id", item.ParentSpanId);
        Bind("$agent_name", item.Usage?.AgentName ?? item.AgentName);
        Bind("$operation_name", item.Usage?.OperationName ?? item.OperationName);
        Bind("$cost_usd", (double?)(item.Usage?.CostUsd ?? item.CostUsd));
        Bind("$dedup_fingerprint", item.Usage?.DedupFingerprint);
        Bind("$superseded_by_key", item.Usage?.SupersededByKey);
    }

    private async Task EnsureUniversalOtelSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (_universalOtelReady) return;
        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            if (_universalOtelReady) return;
            if (await HasUniversalOtelSchemaAsync(connection, transaction: null, cancellationToken))
            {
                _universalOtelReady = true;
                return;
            }

            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var transaction = connection.BeginTransaction(deferred: false);
                    var existing = await ReadOtelEventColumnsAsync(connection, transaction, cancellationToken);
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    foreach (var column in ExtraOtelColumns)
                    {
                        if (existing.Contains(column)) continue;
                        var type = column == "cost_usd" ? "REAL" : "TEXT";
                        command.CommandText = $"ALTER TABLE otel_events ADD COLUMN {column} {type};";
                        try
                        {
                            await command.ExecuteNonQueryAsync(cancellationToken);
                            existing.Add(column);
                        }
                        catch (SqliteException exception) when (IsDuplicateColumnError(exception))
                        {
                            existing = await ReadOtelEventColumnsAsync(connection, transaction, cancellationToken);
                            if (!existing.Contains(column)) throw;
                        }
                    }

                    command.CommandText = """
                        CREATE INDEX IF NOT EXISTS ix_otel_events_harness_time
                            ON otel_events(harness_id, observed_at DESC) WHERE harness_id IS NOT NULL;
                        CREATE TABLE IF NOT EXISTS otlp_span_edges (
                            trace_id TEXT NOT NULL, span_id TEXT NOT NULL, parent_span_id TEXT NOT NULL,
                            PRIMARY KEY (trace_id, span_id)
                        ) WITHOUT ROWID;
                        """ + HarnessUsageStore.OtlpUsageSchemaSql;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    _universalOtelReady = true;
                    return;
                }
                catch (SqliteException exception) when (IsConcurrentSchemaError(exception))
                {
                    try
                    {
                        if (await HasUniversalOtelSchemaAsync(connection, transaction: null, cancellationToken))
                        {
                            _universalOtelReady = true;
                            return;
                        }
                    }
                    catch (SqliteException) when (attempt < maxAttempts)
                    {
                    }

                    if (attempt == maxAttempts) throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
                }
            }
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    private static async Task<HashSet<string>> ReadOtelEventColumnsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(otel_events);";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var columns = await command.ExecuteReaderAsync(cancellationToken);
        while (await columns.ReadAsync(cancellationToken))
        {
            existing.Add(columns.GetString(1));
        }

        return existing;
    }

    private static async Task<bool> HasUniversalOtelSchemaAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        var existing = await ReadOtelEventColumnsAsync(connection, transaction, cancellationToken);
        foreach (var column in ExtraOtelColumns)
        {
            if (!existing.Contains(column)) return false;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM sqlite_schema
            WHERE type = 'index' AND name = 'ix_otel_events_harness_time'
              AND EXISTS (SELECT 1 FROM sqlite_schema WHERE type='table' AND name='otlp_span_edges')
              AND EXISTS (SELECT 1 FROM sqlite_schema WHERE type='index' AND name='ix_otlp_usage_meter_time')
              AND EXISTS (SELECT 1 FROM sqlite_schema WHERE type='index' AND name='ix_otlp_usage_signals_resp')
              AND EXISTS (SELECT 1 FROM sqlite_schema WHERE type='index' AND name='ix_otlp_gemini_peer')
              AND EXISTS (SELECT 1 FROM sqlite_schema WHERE type='index' AND name='ix_otlp_gemini_api')
            LIMIT 1;
            """;
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static bool IsDuplicateColumnError(SqliteException exception) =>
        exception.SqliteErrorCode == 1
        && exception.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase);

    private static bool IsConcurrentSchemaError(SqliteException exception) =>
        exception.SqliteErrorCode is 5 or 6 or 17
        || IsDuplicateColumnError(exception);
}
