using TokenScope.Core.Domain;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const int CodexOtelWriteBatchSize = 128;

    public async Task<int> InsertCodexOtelEventsAsync(
        IReadOnlyList<CodexOtelEvent> events,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return 0;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        ConfigureCodexOtelInsertCommand(command, events[0]);
        command.Prepare();

        var inserted = 0;
        for (var start = 0; start < events.Count; start += CodexOtelWriteBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            var end = Math.Min(events.Count, start + CodexOtelWriteBatchSize);
            var changedContext = false;
            try
            {
                for (var index = start; index < end; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SetCodexOtelInsertParameters(command, events[index]);
                    var added = await command.ExecuteNonQueryAsync(cancellationToken);
                    inserted += added;
                    changedContext |= added > 0 && (events[index].ContextWindow is > 0
                        || events[index].EventKind == "response.completed");
                }

                await transaction.CommitAsync(cancellationToken);
                if (changedContext) MarkRunwayFilterCommitted();
            }
            finally
            {
                command.Transaction = null;
            }
        }

        return inserted;
    }

    public async Task<CodexOtelPruneResult> PruneCodexOtelEventsAsync(
        DateTimeOffset olderThan,
        long maximumRows = CodexOtelRuntimeOptions.DefaultMaximumRetainedEvents,
        CancellationToken cancellationToken = default)
    {
        if (maximumRows < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumRows));
        }

        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            long deletedByAge;
            await using (var deleteByAge = connection.CreateCommand())
            {
                deleteByAge.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                deleteByAge.CommandText =
                    "DELETE FROM otel_events WHERE observed_at < $older_than;";
                AddParameter(
                    deleteByAge,
                    "$older_than",
                    olderThan.UtcDateTime.ToString("O"));
                deletedByAge = await deleteByAge.ExecuteNonQueryAsync(cancellationToken);
            }

            long countAfterAge;
            await using (var count = connection.CreateCommand())
            {
                count.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                count.CommandText = "SELECT COUNT(*) FROM otel_events;";
                countAfterAge = Convert.ToInt64(
                    await count.ExecuteScalarAsync(cancellationToken));
            }

            var excess = Math.Max(0, countAfterAge - maximumRows);
            long deletedByRowLimit = 0;
            if (excess > 0)
            {
                await using var deleteOldest = connection.CreateCommand();
                deleteOldest.Transaction =
                    (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                deleteOldest.CommandText =
                    """
                    DELETE FROM otel_events
                    WHERE event_key IN (
                        SELECT event_key
                        FROM otel_events
                        ORDER BY observed_at, event_key
                        LIMIT $excess
                    );
                    """;
                AddParameter(deleteOldest, "$excess", excess);
                deletedByRowLimit =
                    await deleteOldest.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            if (deletedByAge + deletedByRowLimit > 0) MarkRunwayFilterCommitted();
            return new CodexOtelPruneResult(
                olderThan,
                maximumRows,
                deletedByAge,
                deletedByRowLimit,
                countAfterAge - deletedByRowLimit,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public async Task<CodexOtelSummary> GetCodexOtelSummaryAsync(
        DateTimeOffset? since = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COUNT(*),
                COUNT(DISTINCT conversation_id),
                COALESCE(SUM(CASE WHEN event_name = 'codex.api_request' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.api_request' AND success = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.sse_event' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.websocket_request' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.websocket_request' AND success = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.websocket_event' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.tool_result' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN event_name = 'codex.tool_result' AND success = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(input_tokens), 0),
                COALESCE(SUM(cached_input_tokens), 0),
                COALESCE(SUM(cache_write_input_tokens), 0),
                COALESCE(SUM(output_tokens), 0),
                COALESCE(SUM(reasoning_output_tokens), 0),
                COALESCE(SUM(total_tokens), 0),
                MAX(observed_at)
            FROM otel_events
            WHERE event_name GLOB 'codex.*'
              AND ($since IS NULL OR observed_at >= $since);
            """;
        AddParameter(command, "$since", since?.UtcDateTime.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new CodexOtelSummary(
            since,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            new TokenUsage(
                reader.GetInt64(10),
                reader.GetInt64(11),
                reader.GetInt64(12),
                reader.GetInt64(13),
                reader.GetInt64(14),
                reader.GetInt64(15)),
            reader.IsDBNull(16) ? null : DateTimeOffset.Parse(reader.GetString(16)),
            ProvenanceGrade.OfficialLive);
    }

    private static void ConfigureCodexOtelInsertCommand(
        Microsoft.Data.Sqlite.SqliteCommand command,
        CodexOtelEvent first)
    {
        command.CommandText =
            """
            INSERT OR IGNORE INTO otel_events (
                event_key, observed_at, event_name, conversation_id, model, slug, app_version,
                originator, terminal_type, duration_ms, success, http_status_code, attempt,
                event_kind, provider_name, reasoning_effort, context_window, approval_policy,
                sandbox_policy, prompt_length, tool_name, call_id, decision, decision_source,
                input_tokens, cached_input_tokens, cache_write_input_tokens, output_tokens,
                reasoning_output_tokens, total_tokens, ttft_ms, service_tier,
                model_reasoning_effort, provenance
            ) VALUES (
                $event_key, $observed_at, $event_name, $conversation_id, $model, $slug, $app_version,
                $originator, $terminal_type, $duration_ms, $success, $http_status_code, $attempt,
                $event_kind, $provider_name, $reasoning_effort, $context_window, $approval_policy,
                $sandbox_policy, $prompt_length, $tool_name, $call_id, $decision, $decision_source,
                $input_tokens, $cached_input_tokens, $cache_write_input_tokens, $output_tokens,
                $reasoning_output_tokens, $total_tokens, $ttft_ms, $service_tier,
                $model_reasoning_effort, $provenance
            );
            """;
        AddParameter(command, "$event_key", first.EventKey);
        AddParameter(command, "$observed_at", first.Timestamp.UtcDateTime.ToString("O"));
        AddParameter(command, "$event_name", first.EventName);
        AddParameter(command, "$conversation_id", first.ConversationId);
        AddParameter(command, "$model", first.Model);
        AddParameter(command, "$slug", first.Slug);
        AddParameter(command, "$app_version", first.AppVersion);
        AddParameter(command, "$originator", first.Originator);
        AddParameter(command, "$terminal_type", first.TerminalType);
        AddParameter(command, "$duration_ms", first.DurationMilliseconds);
        AddParameter(command, "$success", first.Success is null ? null : first.Success.Value ? 1 : 0);
        AddParameter(command, "$http_status_code", first.HttpStatusCode);
        AddParameter(command, "$attempt", first.Attempt);
        AddParameter(command, "$event_kind", first.EventKind);
        AddParameter(command, "$provider_name", first.ProviderName);
        AddParameter(command, "$reasoning_effort", first.ReasoningEffort);
        AddParameter(command, "$context_window", first.ContextWindow);
        AddParameter(command, "$approval_policy", first.ApprovalPolicy);
        AddParameter(command, "$sandbox_policy", first.SandboxPolicy);
        AddParameter(command, "$prompt_length", first.PromptLength);
        AddParameter(command, "$tool_name", first.ToolName);
        AddParameter(command, "$call_id", first.CallId);
        AddParameter(command, "$decision", first.Decision);
        AddParameter(command, "$decision_source", first.DecisionSource);
        AddParameter(command, "$input_tokens", first.Usage?.InputTokens);
        AddParameter(command, "$cached_input_tokens", first.Usage?.CachedInputTokens);
        AddParameter(command, "$cache_write_input_tokens", first.Usage?.CacheWriteInputTokens);
        AddParameter(command, "$output_tokens", first.Usage?.OutputTokens);
        AddParameter(command, "$reasoning_output_tokens", first.Usage?.ReasoningOutputTokens);
        AddParameter(command, "$total_tokens", first.Usage?.ReportedTotalTokens);
        AddParameter(command, "$ttft_ms", first.TimeToFirstTokenMilliseconds);
        AddParameter(command, "$service_tier", first.ServiceTier);
        AddParameter(command, "$model_reasoning_effort", first.ModelReasoningEffort);
        AddParameter(command, "$provenance", first.Provenance.ToString());
    }

    private static void SetCodexOtelInsertParameters(
        Microsoft.Data.Sqlite.SqliteCommand command,
        CodexOtelEvent item)
    {
        command.Parameters["$event_key"].Value = item.EventKey;
        command.Parameters["$observed_at"].Value =
            item.Timestamp.UtcDateTime.ToString("O");
        command.Parameters["$event_name"].Value = item.EventName;
        command.Parameters["$conversation_id"].Value = item.ConversationId;
        command.Parameters["$model"].Value = item.Model ?? (object)DBNull.Value;
        command.Parameters["$slug"].Value = item.Slug ?? (object)DBNull.Value;
        command.Parameters["$app_version"].Value =
            item.AppVersion ?? (object)DBNull.Value;
        command.Parameters["$originator"].Value =
            item.Originator ?? (object)DBNull.Value;
        command.Parameters["$terminal_type"].Value =
            item.TerminalType ?? (object)DBNull.Value;
        command.Parameters["$duration_ms"].Value =
            item.DurationMilliseconds ?? (object)DBNull.Value;
        command.Parameters["$success"].Value = item.Success is null
            ? DBNull.Value
            : item.Success.Value ? 1 : 0;
        command.Parameters["$http_status_code"].Value =
            item.HttpStatusCode ?? (object)DBNull.Value;
        command.Parameters["$attempt"].Value =
            item.Attempt ?? (object)DBNull.Value;
        command.Parameters["$event_kind"].Value =
            item.EventKind ?? (object)DBNull.Value;
        command.Parameters["$provider_name"].Value =
            item.ProviderName ?? (object)DBNull.Value;
        command.Parameters["$reasoning_effort"].Value =
            item.ReasoningEffort ?? (object)DBNull.Value;
        command.Parameters["$context_window"].Value =
            item.ContextWindow ?? (object)DBNull.Value;
        command.Parameters["$approval_policy"].Value =
            item.ApprovalPolicy ?? (object)DBNull.Value;
        command.Parameters["$sandbox_policy"].Value =
            item.SandboxPolicy ?? (object)DBNull.Value;
        command.Parameters["$prompt_length"].Value =
            item.PromptLength ?? (object)DBNull.Value;
        command.Parameters["$tool_name"].Value =
            item.ToolName ?? (object)DBNull.Value;
        command.Parameters["$call_id"].Value =
            item.CallId ?? (object)DBNull.Value;
        command.Parameters["$decision"].Value =
            item.Decision ?? (object)DBNull.Value;
        command.Parameters["$decision_source"].Value =
            item.DecisionSource ?? (object)DBNull.Value;
        command.Parameters["$input_tokens"].Value =
            item.Usage?.InputTokens ?? (object)DBNull.Value;
        command.Parameters["$cached_input_tokens"].Value =
            item.Usage?.CachedInputTokens ?? (object)DBNull.Value;
        command.Parameters["$cache_write_input_tokens"].Value =
            item.Usage?.CacheWriteInputTokens ?? (object)DBNull.Value;
        command.Parameters["$output_tokens"].Value =
            item.Usage?.OutputTokens ?? (object)DBNull.Value;
        command.Parameters["$reasoning_output_tokens"].Value =
            item.Usage?.ReasoningOutputTokens ?? (object)DBNull.Value;
        command.Parameters["$total_tokens"].Value =
            item.Usage?.ReportedTotalTokens ?? (object)DBNull.Value;
        command.Parameters["$ttft_ms"].Value =
            item.TimeToFirstTokenMilliseconds ?? (object)DBNull.Value;
        command.Parameters["$service_tier"].Value =
            item.ServiceTier ?? (object)DBNull.Value;
        command.Parameters["$model_reasoning_effort"].Value =
            item.ModelReasoningEffort ?? (object)DBNull.Value;
        command.Parameters["$provenance"].Value = item.Provenance.ToString();
    }
}
