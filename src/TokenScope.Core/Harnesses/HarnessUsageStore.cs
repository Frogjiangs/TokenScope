using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Harnesses;

/// <summary>
/// Zero-breaking v12-compatible SQLite sidecar store for multi-harness registry, deduplicated usage events,
/// and incremental collector checkpoints.
/// <para>
/// Architectural guarantees:
/// <list type="bullet">
///   <item><description>Never modifies <c>PRAGMA user_version</c> or any pre-existing v12 table/index/trigger.</description></item>
///   <item><description>All DDL is strictly additive and idempotent (<c>CREATE TABLE/INDEX IF NOT EXISTS</c>).</description></item>
///   <item><description>Every online read and reconciliation query hits a covering or targeted B-tree index (zero full-table <c>SCAN</c>).</description></item>
///   <item><description>Batch writes commit atomically in single-transaction chunks (128 rows/tx); empty batches perform zero writes.</description></item>
///   <item><description>Read-only overview aggregations verify the exact conservation invariant <c>Sum(ByHarness) == GlobalExact == Sum(ByBillingProvider)</c>.</description></item>
/// </list>
/// </para>
/// </summary>
public sealed partial class HarnessUsageStore : IHarnessUsageStore
{
    public const int DefaultWriteBatchSize = 128;

    private const string MinUtcIso = "0001-01-01T00:00:00.0000000Z";
    private const string MaxUtcIso = "9999-12-31T23:59:59.9999999Z";
    private const string MinKeyBound = "";
    private const string MaxKeyBound = "\uFFFF";

    internal const string SchemaDdlSql =
        """
        CREATE TABLE IF NOT EXISTS harness_registry (
            harness_id          TEXT NOT NULL,
            instance_slot       TEXT NOT NULL DEFAULT 'default',
            display_name        TEXT NOT NULL,
            source_tier         INTEGER NOT NULL CHECK (source_tier IN (10, 20, 30, 40)),
            discovery_kind      TEXT NOT NULL CHECK (discovery_kind IN ('builtin', 'local_probe', 'wsl_probe', 'otlp_auto', 'manual')),
            install_state       TEXT NOT NULL CHECK (install_state IN ('not_installed', 'installed_idle', 'active', 'unavailable', 'disabled')),
            platform_env        TEXT NOT NULL DEFAULT 'windows',
            wsl_distro          TEXT,
            root_locator_hash   TEXT,
            last_probe_at       TEXT NOT NULL,
            last_activity_at    TEXT,
            last_error_code     TEXT,
            metadata_json       TEXT,
            PRIMARY KEY (harness_id, instance_slot)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_harness_registry_visible
            ON harness_registry(
                source_tier,
                harness_id,
                instance_slot,
                display_name,
                discovery_kind,
                install_state,
                platform_env,
                wsl_distro,
                root_locator_hash,
                last_probe_at,
                last_activity_at,
                last_error_code,
                metadata_json)
            WHERE install_state <> 'not_installed';

        CREATE INDEX IF NOT EXISTS ix_harness_registry_active_t1
            ON harness_registry(harness_id, platform_env)
            WHERE source_tier = 10 AND install_state = 'active';

        CREATE TABLE IF NOT EXISTS harness_usage_events (
            event_key                TEXT NOT NULL PRIMARY KEY,
            harness_id               TEXT NOT NULL,
            inner_harness_id         TEXT,
            harness_source_tier      INTEGER NOT NULL CHECK (harness_source_tier IN (10, 20, 30, 40)),
            billing_provider_id      TEXT NOT NULL,
            billing_mode             TEXT NOT NULL DEFAULT 'unknown'
                CHECK (billing_mode IN ('subscription_pool', 'api_metered', 'free_tier', 'local_compute', 'unknown')),
            account_hint_hash        TEXT,
            quota_plan_id            TEXT,
            quota_pool_key           TEXT,
            session_id               TEXT NOT NULL COLLATE NOCASE,
            parent_session_id        TEXT COLLATE NOCASE,
            root_session_id          TEXT COLLATE NOCASE,
            turn_id                  TEXT COLLATE NOCASE,
            response_id              TEXT COLLATE NOCASE,
            trace_id                 TEXT COLLATE NOCASE,
            span_id                  TEXT COLLATE NOCASE,
            parent_span_id           TEXT COLLATE NOCASE,
            agent_name               TEXT,
            operation_name           TEXT,
            is_leaf_llm_operation    INTEGER NOT NULL DEFAULT 1 CHECK (is_leaf_llm_operation IN (0, 1)),
            observed_at              TEXT NOT NULL,
            started_at               TEXT,
            model_raw                TEXT,
            model_normalized         TEXT,
            input_tokens             INTEGER NOT NULL DEFAULT 0 CHECK (input_tokens >= 0),
            cached_input_tokens      INTEGER NOT NULL DEFAULT 0 CHECK (cached_input_tokens >= 0),
            cache_write_5m_tokens    INTEGER NOT NULL DEFAULT 0 CHECK (cache_write_5m_tokens >= 0),
            cache_write_1h_tokens    INTEGER NOT NULL DEFAULT 0 CHECK (cache_write_1h_tokens >= 0),
            output_tokens            INTEGER NOT NULL DEFAULT 0 CHECK (output_tokens >= 0),
            reasoning_output_tokens  INTEGER NOT NULL DEFAULT 0 CHECK (reasoning_output_tokens >= 0),
            total_tokens             INTEGER NOT NULL DEFAULT 0 CHECK (total_tokens >= 0),
            cost_usd                 REAL,
            exactness                TEXT NOT NULL CHECK (exactness IN ('exact', 'partial', 'estimated')),
            dedup_level              TEXT NOT NULL CHECK (dedup_level IN ('l1_resp', 'l2_turn', 'l3_tuple', 'none')),
            dedup_fingerprint        TEXT NOT NULL,
            content_fingerprint      TEXT NOT NULL DEFAULT '',
            supersede_state          TEXT NOT NULL DEFAULT 'active'
                CHECK (supersede_state IN ('active', 'superseded_by_higher_tier', 'corroboration_only', 'duplicate', 'conflict')),
            superseded_by_key        TEXT,
            platform_env             TEXT NOT NULL DEFAULT 'windows',
            source_locator_hash      TEXT NOT NULL,
            source_position          TEXT NOT NULL,
            ingested_at              TEXT NOT NULL
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_hue_active_time
            ON harness_usage_events(
                observed_at,
                harness_id,
                billing_provider_id,
                inner_harness_id,
                session_id,
                exactness,
                input_tokens,
                cached_input_tokens,
                cache_write_5m_tokens,
                cache_write_1h_tokens,
                output_tokens,
                reasoning_output_tokens,
                total_tokens,
                cost_usd,
                harness_source_tier)
            WHERE supersede_state = 'active';

        CREATE INDEX IF NOT EXISTS ix_hue_provider_time
            ON harness_usage_events(
                billing_provider_id,
                observed_at,
                harness_id,
                session_id,
                exactness,
                input_tokens,
                cached_input_tokens,
                cache_write_5m_tokens,
                cache_write_1h_tokens,
                output_tokens,
                reasoning_output_tokens,
                total_tokens,
                cost_usd)
            WHERE supersede_state = 'active';

        CREATE INDEX IF NOT EXISTS ix_hue_dedup_tier
            ON harness_usage_events(dedup_fingerprint, harness_source_tier);

        CREATE INDEX IF NOT EXISTS ix_hue_response_id
            ON harness_usage_events(billing_provider_id, response_id)
            WHERE response_id IS NOT NULL;

        CREATE INDEX IF NOT EXISTS ix_hue_session_time
            ON harness_usage_events(harness_id, session_id, observed_at);

        CREATE INDEX IF NOT EXISTS ix_hue_session_turn
            ON harness_usage_events(session_id, turn_id, harness_source_tier)
            WHERE turn_id IS NOT NULL;

        CREATE INDEX IF NOT EXISTS ix_hue_session_window
            ON harness_usage_events(session_id, observed_at, harness_source_tier);

        CREATE INDEX IF NOT EXISTS ix_hue_superseded_by
            ON harness_usage_events(superseded_by_key, harness_source_tier)
            WHERE supersede_state = 'superseded_by_higher_tier';

        CREATE INDEX IF NOT EXISTS ix_hue_parent_session
            ON harness_usage_events(parent_session_id, observed_at)
            WHERE parent_session_id IS NOT NULL;

        CREATE INDEX IF NOT EXISTS ix_hue_root_session
            ON harness_usage_events(root_session_id, observed_at)
            WHERE root_session_id IS NOT NULL;

        CREATE INDEX IF NOT EXISTS ix_hue_trace_span
            ON harness_usage_events(trace_id, span_id)
            WHERE trace_id IS NOT NULL;

        CREATE TABLE IF NOT EXISTS harness_checkpoints (
            harness_id          TEXT NOT NULL,
            source_path         TEXT NOT NULL COLLATE NOCASE,
            byte_offset         INTEGER NOT NULL DEFAULT 0,
            file_length         INTEGER NOT NULL DEFAULT 0,
            last_write_utc      TEXT NOT NULL,
            file_identity       TEXT,
            cursor_token        TEXT,
            records_seen        INTEGER NOT NULL DEFAULT 0,
            completed           INTEGER NOT NULL DEFAULT 0,
            updated_at          TEXT NOT NULL,
            PRIMARY KEY (harness_id, source_path)
        ) WITHOUT ROWID;
        """;

    // Production SQL queries exposed as internal constants so specs can assert EXPLAIN QUERY PLAN directly.
    internal const string QueryActiveUsageRangeSql =
        """
        SELECT
            harness_id,
            inner_harness_id,
            billing_provider_id,
            session_id,
            exactness,
            input_tokens,
            cached_input_tokens,
            cache_write_5m_tokens,
            cache_write_1h_tokens,
            output_tokens,
            reasoning_output_tokens,
            cost_usd,
            observed_at,
            harness_source_tier
        FROM harness_usage_events
        WHERE supersede_state = 'active'
          AND observed_at >= $from_utc
          AND observed_at <= $to_utc;
        """;

    internal const string QuerySingleBillingProviderRangeSql =
        """
        SELECT
            billing_provider_id,
            harness_id,
            session_id,
            exactness,
            input_tokens,
            cached_input_tokens,
            cache_write_5m_tokens,
            cache_write_1h_tokens,
            output_tokens,
            reasoning_output_tokens,
            cost_usd,
            observed_at
        FROM harness_usage_events
        WHERE supersede_state = 'active'
          AND billing_provider_id = $billing_provider_id
          AND observed_at >= $from_utc
          AND observed_at <= $to_utc;
        """;

    internal const string QueryDedupByFingerprintSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE dedup_fingerprint = $dedup_fingerprint;
        """;

    internal const string QueryDedupByResponseIdSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE response_id IS NOT NULL
          AND billing_provider_id = $billing_provider_id
          AND response_id = $response_id;
        """;

    internal const string QuerySessionTurnSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE turn_id IS NOT NULL
          AND session_id = $session_id
          AND turn_id = $turn_id;
        """;

    internal const string QuerySessionWindowSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE session_id = $session_id
          AND observed_at >= $from_utc
          AND observed_at <= $to_utc;
        """;

    internal const string QueryMatchedLowerSql =
        """
        SELECT 1 FROM harness_usage_events
        WHERE supersede_state = 'superseded_by_higher_tier'
          AND superseded_by_key = $higher_key
          AND harness_source_tier > $higher_tier
        LIMIT 1;
        """;

    internal const string QueryHarnessSessionRangeSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE harness_id = $harness_id
          AND session_id = $session_id
          AND observed_at >= $from_utc
          AND observed_at <= $to_utc;
        """;

    internal const string QueryTraceSpansSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE trace_id IS NOT NULL
          AND trace_id = $trace_id;
        """;

    internal const string QueryChildSessionsByParentSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE parent_session_id IS NOT NULL
          AND parent_session_id = $parent_session_id;
        """;

    internal const string QueryChildSessionsByRootSql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE root_session_id IS NOT NULL
          AND root_session_id = $root_session_id;
        """;

    internal const string QueryEventByKeySql =
        """
        SELECT
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        FROM harness_usage_events
        WHERE event_key = $event_key;
        """;

    internal const string QueryActiveTier1RegistrySql =
        """
        SELECT harness_id, platform_env
        FROM harness_registry
        WHERE source_tier = 10
          AND install_state = 'active'
          AND harness_id >= $min_key
          AND harness_id <= $max_key;
        """;

    internal const string QueryVisibleRegistrySql =
        """
        SELECT
            harness_id,
            instance_slot,
            display_name,
            source_tier,
            discovery_kind,
            install_state,
            platform_env,
            wsl_distro,
            root_locator_hash,
            last_probe_at,
            last_activity_at,
            last_error_code,
            metadata_json
        FROM harness_registry
        WHERE install_state <> 'not_installed'
          AND source_tier >= $min_tier
          AND source_tier <= $max_tier
        ORDER BY source_tier, harness_id, instance_slot;
        """;

    internal const string QueryAllRegistrySql =
        """
        SELECT
            harness_id,
            instance_slot,
            display_name,
            source_tier,
            discovery_kind,
            install_state,
            platform_env,
            wsl_distro,
            root_locator_hash,
            last_probe_at,
            last_activity_at,
            last_error_code,
            metadata_json
        FROM harness_registry
        WHERE harness_id >= $min_key
          AND harness_id <= $max_key
        ORDER BY source_tier, harness_id, instance_slot;
        """;

    internal const string QueryCheckpointSql =
        """
        SELECT
            harness_id,
            source_path,
            byte_offset,
            file_length,
            last_write_utc,
            file_identity,
            cursor_token,
            records_seen,
            completed,
            updated_at
        FROM harness_checkpoints
        WHERE harness_id = $harness_id
          AND source_path = $source_path;
        """;

    private const string UpsertRegistrySql =
        """
        INSERT INTO harness_registry (
            harness_id, instance_slot, display_name, source_tier,
            discovery_kind, install_state, platform_env, wsl_distro,
            root_locator_hash, last_probe_at, last_activity_at,
            last_error_code, metadata_json
        ) VALUES (
            $harness_id, $instance_slot, $display_name, $source_tier,
            $discovery_kind, $install_state, $platform_env, $wsl_distro,
            $root_locator_hash, $last_probe_at, $last_activity_at,
            $last_error_code, $metadata_json
        )
        ON CONFLICT(harness_id, instance_slot) DO UPDATE SET
            display_name      = excluded.display_name,
            source_tier       = excluded.source_tier,
            discovery_kind    = excluded.discovery_kind,
            install_state     = excluded.install_state,
            platform_env      = excluded.platform_env,
            wsl_distro        = excluded.wsl_distro,
            root_locator_hash = COALESCE(excluded.root_locator_hash, harness_registry.root_locator_hash),
            last_probe_at     = excluded.last_probe_at,
            last_activity_at  = COALESCE(excluded.last_activity_at, harness_registry.last_activity_at),
            last_error_code   = excluded.last_error_code,
            metadata_json     = COALESCE(excluded.metadata_json, harness_registry.metadata_json);
        """;

    private const string UpsertUsageEventSql =
        """
        INSERT INTO harness_usage_events (
            event_key, harness_id, inner_harness_id, harness_source_tier,
            billing_provider_id, billing_mode, account_hint_hash, quota_plan_id, quota_pool_key,
            session_id, parent_session_id, root_session_id, turn_id, response_id,
            trace_id, span_id, parent_span_id, agent_name, operation_name, is_leaf_llm_operation,
            observed_at, started_at, model_raw, model_normalized,
            input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
            output_tokens, reasoning_output_tokens, total_tokens, cost_usd, exactness,
            dedup_level, dedup_fingerprint, content_fingerprint, supersede_state, superseded_by_key,
            platform_env, source_locator_hash, source_position, ingested_at
        ) VALUES (
            $event_key, $harness_id, $inner_harness_id, $harness_source_tier,
            $billing_provider_id, $billing_mode, $account_hint_hash, $quota_plan_id, $quota_pool_key,
            $session_id, $parent_session_id, $root_session_id, $turn_id, $response_id,
            $trace_id, $span_id, $parent_span_id, $agent_name, $operation_name, $is_leaf_llm_operation,
            $observed_at, $started_at, $model_raw, $model_normalized,
            $input_tokens, $cached_input_tokens, $cache_write_5m_tokens, $cache_write_1h_tokens,
            $output_tokens, $reasoning_output_tokens, $total_tokens, $cost_usd, $exactness,
            $dedup_level, $dedup_fingerprint, $content_fingerprint, $supersede_state, $superseded_by_key,
            $platform_env, $source_locator_hash, $source_position, $ingested_at
        )
        ON CONFLICT(event_key) DO UPDATE SET
            harness_id          = excluded.harness_id,
            inner_harness_id    = COALESCE(excluded.inner_harness_id, harness_usage_events.inner_harness_id),
            session_id          = CASE WHEN excluded.harness_source_tier = 10
                                       AND coalesce(excluded.inner_harness_id, excluded.harness_id) = 'gemini_cli'
                                  THEN excluded.session_id ELSE harness_usage_events.session_id END,
            response_id         = CASE WHEN $metric_response_id IS NOT NULL THEN NULL
                                  ELSE harness_usage_events.response_id END,
            supersede_state     = excluded.supersede_state,
            superseded_by_key   = excluded.superseded_by_key,
            dedup_level         = excluded.dedup_level,
            dedup_fingerprint   = excluded.dedup_fingerprint,
            content_fingerprint = excluded.content_fingerprint,
            ingested_at         = excluded.ingested_at;
        """;

    // A Gemini JSONL message can be revised after its first exact observation.
    // The general upsert deliberately preserves the original usage columns.
    private const string UpdateGeminiJsonlSql =
        """
        UPDATE harness_usage_events
        SET harness_id = $harness_id, inner_harness_id = $inner_harness_id, session_id = $session_id,
            observed_at = $observed_at, model_raw = $model_raw, model_normalized = $model_normalized,
            input_tokens = $input_tokens, cached_input_tokens = $cached_input_tokens,
            output_tokens = $output_tokens, reasoning_output_tokens = $reasoning_output_tokens,
            total_tokens = $total_tokens, exactness = $exactness, content_fingerprint = $content_fingerprint,
            source_position = $source_position, source_locator_hash = $source_locator_hash,
            supersede_state = $supersede_state, superseded_by_key = $superseded_by_key,
            dedup_level = $dedup_level, dedup_fingerprint = $dedup_fingerprint, ingested_at = $ingested_at
        WHERE event_key = $event_key;
        """;

    private const string FinalizeCursorUsageSql =
        """
        UPDATE harness_usage_events
        SET model_raw = $model_raw, model_normalized = $model_normalized, billing_provider_id = $billing_provider_id,
            input_tokens = $input_tokens, cached_input_tokens = $cached_input_tokens,
            cache_write_5m_tokens = $cache_write_5m_tokens, cache_write_1h_tokens = $cache_write_1h_tokens,
            output_tokens = $output_tokens, reasoning_output_tokens = $reasoning_output_tokens,
            total_tokens = $total_tokens, cost_usd = $cost_usd, exactness = $exactness,
            content_fingerprint = $content_fingerprint, source_position = $source_position,
            supersede_state = $supersede_state, superseded_by_key = $superseded_by_key,
            ingested_at = $ingested_at
        WHERE event_key = $event_key AND exactness = 'partial' AND $exactness = 'exact';
        """;

    private const string UpdateSupersedeStateSql =
        """
        UPDATE harness_usage_events
        SET supersede_state = $supersede_state,
            superseded_by_key = $superseded_by_key
        WHERE event_key = $event_key;
        """;

    private const string UpdateAttributionSql =
        """
        UPDATE harness_usage_events
        SET harness_id = $harness_id,
            inner_harness_id = $inner_harness_id
        WHERE event_key = $event_key;
        """;

    private const string UpsertCheckpointSql =
        """
        INSERT INTO harness_checkpoints (
            harness_id, source_path, byte_offset, file_length,
            last_write_utc, file_identity, cursor_token,
            records_seen, completed, updated_at
        ) VALUES (
            $harness_id, $source_path, $byte_offset, $file_length,
            $last_write_utc, $file_identity, $cursor_token,
            $records_seen, $completed, $updated_at
        )
        ON CONFLICT(harness_id, source_path) DO UPDATE SET
            byte_offset    = excluded.byte_offset,
            file_length    = excluded.file_length,
            last_write_utc = excluded.last_write_utc,
            file_identity  = COALESCE(excluded.file_identity, harness_checkpoints.file_identity),
            cursor_token   = excluded.cursor_token,
            records_seen   = excluded.records_seen,
            completed      = excluded.completed,
            updated_at     = excluded.updated_at;
        """;

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private int _schemaReady;

    public HarnessUsageStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path must not be empty.", nameof(databasePath));
        }

        var fullPath = Path.GetFullPath(databasePath);
        _databasePath = fullPath;
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public void ClearIdleConnectionPool()
    {
        using var marker = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(marker);
    }

    /// <summary>
    /// Idempotently creates the v12-compatible sidecar tables and covering indexes on an existing open connection
    /// without ever modifying <c>PRAGMA user_version</c> or pre-existing tables.
    /// </summary>
    public static async Task EnsureSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SchemaDdlSql + OtlpUsageSchemaSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _schemaReady) == 1)
        {
            return;
        }

        await _schemaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _schemaReady) == 1)
            {
                return;
            }

            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _schemaReady, 1);
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    public Task UpsertRegistryEntryAsync(
        HarnessRegistryEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return UpsertRegistryEntriesAsync([entry], cancellationToken);
    }

    public async Task UpsertRegistryEntriesAsync(
        IReadOnlyList<HarnessRegistryEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertRegistrySql;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            command.Parameters.Clear();
            var normalizedId = HarnessIds.Normalize(entry.HarnessId);
            var displayName = string.IsNullOrWhiteSpace(entry.DisplayName)
                ? HarnessRegistryDefaults.ResolveDisplayName(normalizedId)
                : entry.DisplayName.Trim();
            var slot = string.IsNullOrWhiteSpace(entry.InstanceSlot) ? "default" : entry.InstanceSlot.Trim();

            AddParam(command, "$harness_id", normalizedId);
            AddParam(command, "$instance_slot", slot);
            AddParam(command, "$display_name", displayName);
            AddParam(command, "$source_tier", (int)entry.SourceTier);
            AddParam(command, "$discovery_kind", HarnessStorageCodec.ToStorageValue(entry.DiscoveryKind));
            AddParam(command, "$install_state", HarnessStorageCodec.ToStorageValue(entry.InstallState));
            AddParam(command, "$platform_env", HarnessPlatformEnvs.Normalize(entry.PlatformEnv));
            AddParam(command, "$wsl_distro", string.IsNullOrWhiteSpace(entry.WslDistro) ? null : entry.WslDistro.Trim());
            AddParam(command, "$root_locator_hash", string.IsNullOrWhiteSpace(entry.RootLocatorHash) ? null : entry.RootLocatorHash.Trim());
            AddParam(command, "$last_probe_at", FormatUtc(entry.LastProbeAt));
            AddParam(command, "$last_activity_at", entry.LastActivityAt.HasValue ? FormatUtc(entry.LastActivityAt.Value) : null);
            AddParam(command, "$last_error_code", string.IsNullOrWhiteSpace(entry.LastErrorCode) ? null : entry.LastErrorCode.Trim());
            AddParam(command, "$metadata_json", string.IsNullOrWhiteSpace(entry.MetadataJson) ? null : entry.MetadataJson);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(
        bool includeNotInstalled = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadRegistryEntriesAsync(connection, includeNotInstalled, cancellationToken).ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesReadOnlyOrEmptyAsync(
        bool includeNotInstalled = false,
        CancellationToken cancellationToken = default)
    {
        return Volatile.Read(ref _schemaReady) == 1
            ? GetRegistryEntriesAsync(includeNotInstalled, cancellationToken)
            : TryGetRegistryEntriesReadOnlyAsync(_databasePath, includeNotInstalled, cancellationToken);
    }

    internal static async Task<IReadOnlyList<HarnessRegistryEntry>> TryGetRegistryEntriesReadOnlyAsync(
        string databasePath,
        bool includeNotInstalled = false,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadOnlyIfTableExistsAsync(
            databasePath,
            "harness_registry",
            cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return Array.Empty<HarnessRegistryEntry>();
        }

        return await ReadRegistryEntriesAsync(connection, includeNotInstalled, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HarnessRegistryEntry>> ReadRegistryEntriesAsync(
        SqliteConnection connection,
        bool includeNotInstalled,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        if (includeNotInstalled)
        {
            command.CommandText = QueryAllRegistrySql;
            AddParam(command, "$min_key", MinKeyBound);
            AddParam(command, "$max_key", MaxKeyBound);
        }
        else
        {
            command.CommandText = QueryVisibleRegistrySql;
            AddParam(command, "$min_tier", (int)HarnessSourceTier.NativeResponseLedger);
            AddParam(command, "$max_tier", (int)HarnessSourceTier.FallbackEstimate);
        }

        var results = new List<HarnessRegistryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new HarnessRegistryEntry(
                HarnessId: reader.GetString(0),
                InstanceSlot: reader.GetString(1),
                DisplayName: reader.GetString(2),
                SourceTier: HarnessStorageCodec.ParseSourceTier(reader.GetInt32(3)),
                DiscoveryKind: HarnessStorageCodec.ParseDiscoveryKind(reader.GetString(4)),
                InstallState: HarnessStorageCodec.ParseInstallState(reader.GetString(5)),
                PlatformEnv: reader.GetString(6),
                WslDistro: reader.IsDBNull(7) ? null : reader.GetString(7),
                RootLocatorHash: reader.IsDBNull(8) ? null : reader.GetString(8),
                LastProbeAt: ParseUtc(reader.GetString(9)),
                LastActivityAt: reader.IsDBNull(10) ? null : ParseUtc(reader.GetString(10)),
                LastErrorCode: reader.IsDBNull(11) ? null : reader.GetString(11),
                MetadataJson: reader.IsDBNull(12) ? null : reader.GetString(12)));
        }

        return results;
    }

    public async Task<IReadOnlySet<(string HarnessId, string PlatformEnv)>> GetActiveTier1PlatformsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadActiveTier1PlatformsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
        IReadOnlyList<HarnessUsageEvent> events,
        CancellationToken cancellationToken = default)
    {
        return UpsertUsageEventsAsync(events, dedupContext: null, cancellationToken);
    }

    public async Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
        IReadOnlyList<HarnessUsageEvent> events,
        HarnessDedupContext? dedupContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return new HarnessUsageWriteResult(0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var effectiveContext = dedupContext;
        if (effectiveContext is null)
        {
            var activeT1 = await ReadActiveTier1PlatformsAsync(connection, transaction: null, cancellationToken)
                .ConfigureAwait(false);
            effectiveContext = activeT1.Count > 0
                ? new HarnessDedupContext { ActiveTier1ByPlatform = activeT1 }
                : HarnessDedupContext.Empty;
        }

        // A tuple match spends one higher-tier call. Decide it only once, against the links
        // visible in the write transaction, including earlier rows of this very batch.
        var normalizedBatch = CrossHarnessDeduplicator.Deduplicate(events, effectiveContext, forPersistence: true).Events;
        HashSet<string>? batchLogKeys = null;
        if (events is OtlpUsageBatch otlpBatch)
        {
            foreach (var pair in otlpBatch.Signals)
            {
                if (pair.Value.SignalKind == OtelSignalKind.Logs)
                {
                    batchLogKeys ??= new HashSet<string>(StringComparer.Ordinal);
                    batchLogKeys.Add(pair.Key);
                }
            }
        }
        else
        {
            foreach (var row in normalizedBatch)
            {
                if (row.IsOtlpLog)
                {
                    batchLogKeys ??= new HashSet<string>(StringComparer.Ordinal);
                    batchLogKeys.Add(row.EventKey);
                }
            }
        }

        var insertedCount = 0;
        var updatedCount = 0;
        var activeCount = 0;
        var supersededCount = 0;
        var corroborationCount = 0;
        var duplicateCount = events.Count - normalizedBatch.Count;
        var conflictCount = 0;
        var existingRowsSuperseded = 0;

        for (var start = 0; start < normalizedBatch.Count; start += DefaultWriteBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = Math.Min(normalizedBatch.Count, start + DefaultWriteBatchSize);
            await using var transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var responses = new HashSet<(string Provider, string Id)>();

            for (var index = start; index < end; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = normalizedBatch[index];

                // Check whether event_key already exists (idempotent re-upsert check).
                var existingSameKey = await ReadEventByKeyAsync(
                    connection,
                    transaction,
                    candidate.EventKey,
                    cancellationToken).ConfigureAwait(false);

                var reviseGemini = existingSameKey is { ExecutionHarnessId: HarnessIds.GeminiCli,
                        HarnessSourceTier: HarnessSourceTier.NativeResponseLedger }
                    && candidate.ExecutionHarnessId == HarnessIds.GeminiCli
                    && candidate.HarnessSourceTier == HarnessSourceTier.NativeResponseLedger
                    && candidate.SourcePosition.StartsWith("jsonl:", StringComparison.Ordinal)
                    && candidate.ResponseId is not null && candidate.ResponseId == existingSameKey.ResponseId;
                if (reviseGemini && existingSameKey is { Exactness: HarnessExactness.Exact }
                    && candidate.Exactness != HarnessExactness.Exact)
                    candidate = existingSameKey;

                var finalizeCursor = false;
                // A replay may repair a pre-upgrade metric that still carries a
                // whole-response ID. Do not reopen an independent L1 conflict or copy.
                if (candidate.MetricResponseId != null && existingSameKey is
                    { SupersedeState: HarnessSupersedeState.Duplicate or HarnessSupersedeState.Conflict, SupersededByKey: not null })
                {
                    candidate = candidate with
                    {
                        SupersedeState = existingSameKey.SupersedeState, SupersededByKey = existingSameKey.SupersededByKey
                    };
                }
                if (existingSameKey is not null && existingSameKey.ExecutionHarnessId == HarnessIds.Cursor
                    && existingSameKey.HarnessSourceTier == HarnessSourceTier.WrapperHarnessTurn)
                {
                    finalizeCursor = CanFinalizeCursor(existingSameKey, candidate);
                    if (finalizeCursor)
                    {
                        candidate = FinalizeCursorUsage(existingSameKey, candidate);
                    }
                    else if (existingSameKey.Exactness != candidate.Exactness
                             || existingSameKey.ContentFingerprint != candidate.ContentFingerprint)
                    {
                        // Do not reconcile stale partial counts or replace the final fingerprint on replay.
                        candidate = existingSameKey;
                    }
                }

                // Reconcile candidate against previously persisted rows across L1 / L2 / session / L3 / trace / lineage.
                var (resolved, supersededNow) = await ReconcileAgainstPersistedAsync(
                    connection,
                    transaction,
                    candidate,
                    existingSameKey,
                    batchLogKeys,
                    cancellationToken).ConfigureAwait(false);
                existingRowsSuperseded += supersededNow;
                TrackResponse(responses, resolved);
                if (supersededNow > 0)
                    await TrackLinkedResponsesAsync(connection, transaction, resolved, responses, cancellationToken);

                if (existingSameKey is not null)
                {
                    if (finalizeCursor || !IsPersistedStateEquivalent(existingSameKey, resolved)
                        || (reviseGemini && (existingSameKey.ObservedAt != resolved.ObservedAt
                            || existingSameKey.ModelRaw != resolved.ModelRaw)))
                    {
                        await ExecuteUpsertUsageEventAsync(connection, transaction, resolved, cancellationToken, finalizeCursor, reviseGemini)
                            .ConfigureAwait(false);
                        updatedCount++;
                    }
                }
                else
                {
                    await ExecuteUpsertUsageEventAsync(connection, transaction, resolved, cancellationToken)
                        .ConfigureAwait(false);
                    insertedCount++;
                }

                // Propagate outer attribution onto any previously persisted child/subagent rows.
                if (resolved.SupersedeState == HarnessSupersedeState.Active
                    && (!string.IsNullOrWhiteSpace(resolved.InnerHarnessId)
                        || HarnessRegistryDefaults.IsWrapperShell(resolved.HarnessId)))
                {
                    await PropagateAttributionToPersistedChildrenAsync(
                        connection,
                        transaction,
                        resolved.SessionId,
                        resolved.HarnessId,
                        cancellationToken).ConfigureAwait(false);
                }

                switch (resolved.SupersedeState)
                {
                    case HarnessSupersedeState.Active:
                        activeCount++;
                        break;
                    case HarnessSupersedeState.SupersededByHigherTier:
                        supersededCount++;
                        break;
                    case HarnessSupersedeState.CorroborationOnly:
                        corroborationCount++;
                        break;
                    case HarnessSupersedeState.Duplicate:
                        duplicateCount++;
                        break;
                    case HarnessSupersedeState.Conflict:
                        conflictCount++;
                        break;
                }
            }

            if (events is OtlpUsageBatch otlp)
            {
                await ReconcileOtlpBatchAsync(connection, transaction, otlp, normalizedBatch, start, end, responses, cancellationToken)
                    .ConfigureAwait(false);
            }
            await ReconcileResponsesAsync(connection, transaction, responses, cancellationToken).ConfigureAwait(false);
            if (events is OtlpUsageBatch signals)
                await ReconcileAnonymousMetersAsync(connection, transaction, signals, normalizedBatch, start, end, cancellationToken);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new HarnessUsageWriteResult(
            InputCount: events.Count,
            InsertedCount: insertedCount,
            UpdatedCount: updatedCount,
            ActiveCount: activeCount,
            SupersededCount: supersededCount,
            CorroborationOnlyCount: corroborationCount,
            DuplicateCount: duplicateCount,
            ConflictCount: conflictCount,
            ExistingRowsSuperseded: existingRowsSuperseded);
    }

    public async Task<int> ReconcileHigherTierEventsAsync(
        IReadOnlyList<HarnessUsageEvent> higherTierEvents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(higherTierEvents);
        if (higherTierEvents.Count == 0)
        {
            return 0;
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var totalSuperseded = 0;

        for (var start = 0; start < higherTierEvents.Count; start += DefaultWriteBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = Math.Min(higherTierEvents.Count, start + DefaultWriteBatchSize);
            await using var transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var responses = new HashSet<(string Provider, string Id)>();

            for (var index = start; index < end; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var higher = CrossHarnessDeduplicator.NormalizeEvent(higherTierEvents[index]);
                var superseded = await SupersedePersistedLowerTierRowsAsync(
                    connection,
                    transaction,
                    higher,
                    cancellationToken).ConfigureAwait(false);
                totalSuperseded += superseded;
                TrackResponse(responses, higher);
                if (superseded > 0)
                    await TrackLinkedResponsesAsync(connection, transaction, higher, responses, cancellationToken);
            }

            await ReconcileResponsesAsync(connection, transaction, responses, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return totalSuperseded;
    }

    public async Task<HarnessUsageEvent?> GetEventByKeyAsync(
        string eventKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventKey))
        {
            return null;
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadEventByKeyAsync(connection, transaction: null, eventKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HarnessUsageEvent>> GetEventsBySessionAsync(
        string harnessId,
        string sessionId,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(harnessId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = QueryHarnessSessionRangeSql;
        AddParam(command, "$harness_id", HarnessIds.Normalize(harnessId));
        AddParam(command, "$session_id", sessionId.Trim());
        AddParam(command, "$from_utc", fromUtc.HasValue ? FormatUtc(fromUtc.Value) : MinUtcIso);
        AddParam(command, "$to_utc", toUtc.HasValue ? FormatUtc(toUtc.Value) : MaxUtcIso);
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HarnessCheckpoint?> GetCheckpointAsync(
        string harnessId,
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(harnessId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = QueryCheckpointSql;
        AddParam(command, "$harness_id", HarnessIds.Normalize(harnessId));
        AddParam(command, "$source_path", sourcePath.Trim());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new HarnessCheckpoint(
            HarnessId: reader.GetString(0),
            SourcePath: reader.GetString(1),
            ByteOffset: reader.GetInt64(2),
            FileLength: reader.GetInt64(3),
            LastWriteUtc: ParseUtc(reader.GetString(4)),
            FileIdentity: reader.IsDBNull(5) ? null : reader.GetString(5),
            CursorToken: reader.IsDBNull(6) ? null : reader.GetString(6),
            RecordsSeen: reader.GetInt64(7),
            Completed: reader.GetInt64(8) != 0,
            UpdatedAt: ParseUtc(reader.GetString(9)));
    }

    public Task UpsertCheckpointAsync(
        HarnessCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return UpsertCheckpointsAsync([checkpoint], cancellationToken);
    }

    public async Task UpsertCheckpointsAsync(
        IReadOnlyList<HarnessCheckpoint> checkpoints,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        if (checkpoints.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertCheckpointSql;

        foreach (var checkpoint in checkpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            command.Parameters.Clear();
            AddParam(command, "$harness_id", HarnessIds.Normalize(checkpoint.HarnessId));
            AddParam(command, "$source_path", checkpoint.SourcePath.Trim());
            AddParam(command, "$byte_offset", Math.Max(0L, checkpoint.ByteOffset));
            AddParam(command, "$file_length", Math.Max(0L, checkpoint.FileLength));
            AddParam(command, "$last_write_utc", FormatUtc(checkpoint.LastWriteUtc));
            AddParam(command, "$file_identity", string.IsNullOrWhiteSpace(checkpoint.FileIdentity) ? null : checkpoint.FileIdentity.Trim());
            AddParam(command, "$cursor_token", string.IsNullOrWhiteSpace(checkpoint.CursorToken) ? null : checkpoint.CursorToken.Trim());
            AddParam(command, "$records_seen", Math.Max(0L, checkpoint.RecordsSeen));
            AddParam(command, "$completed", checkpoint.Completed ? 1 : 0);
            AddParam(command, "$updated_at", FormatUtc(checkpoint.UpdatedAt));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static HarnessUsageOverviewSnapshot CreateEmptyOverviewSnapshot(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null) =>
        new(
            FromUtc: fromUtc,
            ToUtc: toUtc,
            ActiveEventCount: 0,
            ActiveSessionCount: 0,
            GlobalExactTokens: HarnessTokenBreakdown.Empty,
            GlobalPartialTokens: HarnessTokenBreakdown.Empty,
            GlobalEstimatedTokens: HarnessTokenBreakdown.Empty,
            GlobalExactCostUsd: 0m,
            GlobalEstimatedCostUsd: 0m,
            ByHarness: Array.Empty<HarnessUsageBreakdownRow>(),
            ByBillingProvider: Array.Empty<BillingProviderUsageBreakdownRow>(),
            IsExactConserved: true);

    public async Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadUsageOverviewAsync(connection, fromUtc, toUtc, cancellationToken).ConfigureAwait(false);
    }

    internal Task<HarnessUsageOverviewSnapshot> GetUsageOverviewReadOnlyOrEmptyAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        return Volatile.Read(ref _schemaReady) == 1
            ? GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken)
            : TryGetUsageOverviewReadOnlyAsync(_databasePath, fromUtc, toUtc, cancellationToken);
    }

    internal static async Task<HarnessUsageOverviewSnapshot> TryGetUsageOverviewReadOnlyAsync(
        string databasePath,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadOnlyIfTableExistsAsync(
            databasePath,
            "harness_usage_events",
            cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return CreateEmptyOverviewSnapshot(fromUtc, toUtc);
        }

        return await ReadUsageOverviewAsync(connection, fromUtc, toUtc, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HarnessUsageOverviewSnapshot> ReadUsageOverviewAsync(
        SqliteConnection connection,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = QueryActiveUsageRangeSql;
        AddParam(command, "$from_utc", fromUtc.HasValue ? FormatUtc(fromUtc.Value) : MinUtcIso);
        AddParam(command, "$to_utc", toUtc.HasValue ? FormatUtc(toUtc.Value) : MaxUtcIso);

        long activeEvents = 0;
        var activeSessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var globalExact = HarnessTokenBreakdown.Empty;
        var globalPartial = HarnessTokenBreakdown.Empty;
        var globalEstimated = HarnessTokenBreakdown.Empty;
        decimal globalExactCost = 0m;
        decimal globalEstimatedCost = 0m;

        var byHarnessMap = new Dictionary<string, HarnessBucketAccumulator>(StringComparer.Ordinal);
        var byProviderMap = new Dictionary<string, ProviderBucketAccumulator>(StringComparer.Ordinal);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var harnessId = reader.GetString(0);
            var innerHarnessId = reader.IsDBNull(1) ? null : reader.GetString(1);
            var billingProviderId = reader.GetString(2);
            var sessionId = reader.GetString(3);
            var exactness = HarnessStorageCodec.ParseExactness(reader.GetString(4));
            var tokens = new HarnessTokenBreakdown(
                FreshInputTokens: reader.GetInt64(5),
                CachedInputTokens: reader.GetInt64(6),
                CacheWrite5mTokens: reader.GetInt64(7),
                CacheWrite1hTokens: reader.GetInt64(8),
                OutputTokens: reader.GetInt64(9),
                ReasoningOutputTokens: reader.GetInt64(10));
            var costUsd = reader.IsDBNull(11)
                ? 0m
                : Convert.ToDecimal(reader.GetDouble(11), CultureInfo.InvariantCulture);
            var observedAt = ParseUtc(reader.GetString(12));
            var sourceTier = HarnessStorageCodec.ParseSourceTier(reader.GetInt32(13));

            activeEvents++;
            activeSessions.Add(harnessId + "\0" + sessionId);

            switch (exactness)
            {
                case HarnessExactness.Exact:
                    globalExact = globalExact.Add(tokens);
                    globalExactCost += costUsd;
                    break;
                case HarnessExactness.Partial:
                    globalPartial = globalPartial.Add(tokens);
                    globalEstimatedCost += costUsd;
                    break;
                default:
                    globalEstimated = globalEstimated.Add(tokens);
                    globalEstimatedCost += costUsd;
                    break;
            }

            if (!byHarnessMap.TryGetValue(harnessId, out var harnessAcc))
            {
                harnessAcc = new HarnessBucketAccumulator(harnessId);
                byHarnessMap[harnessId] = harnessAcc;
            }

            harnessAcc.Add(innerHarnessId, sessionId, sourceTier, exactness, tokens, costUsd, observedAt);

            if (!byProviderMap.TryGetValue(billingProviderId, out var providerAcc))
            {
                providerAcc = new ProviderBucketAccumulator(billingProviderId);
                byProviderMap[billingProviderId] = providerAcc;
            }

            providerAcc.Add(harnessId + "\0" + sessionId, exactness, tokens, costUsd, observedAt);
        }

        var byHarness = byHarnessMap.Values
            .Select(static acc => acc.ToRow())
            .OrderByDescending(static row => row.ExactTokens.TotalTokens)
            .ThenByDescending(static row => row.PartialTokens.TotalTokens + row.EstimatedTokens.TotalTokens)
            .ThenBy(static row => row.HarnessId, StringComparer.Ordinal)
            .ToArray();

        var byProvider = byProviderMap.Values
            .Select(static acc => acc.ToRow())
            .OrderByDescending(static row => row.ExactTokens.TotalTokens)
            .ThenByDescending(static row => row.PartialTokens.TotalTokens + row.EstimatedTokens.TotalTokens)
            .ThenBy(static row => row.BillingProviderId, StringComparer.Ordinal)
            .ToArray();

        // Mandatory conservation check: Sum(ByHarness.ExactTokens) == GlobalExact == Sum(ByBillingProvider.ExactTokens).
        var sumByHarnessExact = HarnessTokenBreakdown.Empty;
        foreach (var row in byHarness)
        {
            sumByHarnessExact = sumByHarnessExact.Add(row.ExactTokens);
        }

        var sumByProviderExact = HarnessTokenBreakdown.Empty;
        foreach (var row in byProvider)
        {
            sumByProviderExact = sumByProviderExact.Add(row.ExactTokens);
        }

        var isConserved = sumByHarnessExact == globalExact && sumByProviderExact == globalExact;
        if (!isConserved)
        {
            throw new InvalidOperationException(
                $"Harness store conservation invariant violated: globalExact={globalExact.TotalTokens}, "
                + $"sumByHarness={sumByHarnessExact.TotalTokens}, sumByProvider={sumByProviderExact.TotalTokens}.");
        }

        return new HarnessUsageOverviewSnapshot(
            FromUtc: fromUtc,
            ToUtc: toUtc,
            ActiveEventCount: activeEvents,
            ActiveSessionCount: activeSessions.Count,
            GlobalExactTokens: globalExact,
            GlobalPartialTokens: globalPartial,
            GlobalEstimatedTokens: globalEstimated,
            GlobalExactCostUsd: globalExactCost,
            GlobalEstimatedCostUsd: globalEstimatedCost,
            ByHarness: byHarness,
            ByBillingProvider: byProvider,
            IsExactConserved: true);
    }

    public async Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        var overview = await GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken).ConfigureAwait(false);
        return overview.ByHarness;
    }

    public async Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        var overview = await GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken).ConfigureAwait(false);
        return overview.ByBillingProvider;
    }

    /// <summary>
    /// Covering-index aggregation for a single orthogonal billing provider (hits <c>ix_hue_provider_time</c>).
    /// </summary>
    public async Task<BillingProviderUsageBreakdownRow> GetUsageForBillingProviderAsync(
        string billingProviderId,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(billingProviderId);
        var normalizedProvider = BillingProviderIds.Normalize(billingProviderId);

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = QuerySingleBillingProviderRangeSql;
        AddParam(command, "$billing_provider_id", normalizedProvider);
        AddParam(command, "$from_utc", fromUtc.HasValue ? FormatUtc(fromUtc.Value) : MinUtcIso);
        AddParam(command, "$to_utc", toUtc.HasValue ? FormatUtc(toUtc.Value) : MaxUtcIso);

        var acc = new ProviderBucketAccumulator(normalizedProvider);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var harnessId = reader.GetString(1);
            var sessionId = reader.GetString(2);
            var exactness = HarnessStorageCodec.ParseExactness(reader.GetString(3));
            var tokens = new HarnessTokenBreakdown(
                FreshInputTokens: reader.GetInt64(4),
                CachedInputTokens: reader.GetInt64(5),
                CacheWrite5mTokens: reader.GetInt64(6),
                CacheWrite1hTokens: reader.GetInt64(7),
                OutputTokens: reader.GetInt64(8),
                ReasoningOutputTokens: reader.GetInt64(9));
            var costUsd = reader.IsDBNull(10)
                ? 0m
                : Convert.ToDecimal(reader.GetDouble(10), CultureInfo.InvariantCulture);
            var observedAt = ParseUtc(reader.GetString(11));
            acc.Add(harnessId + "\0" + sessionId, exactness, tokens, costUsd, observedAt);
        }

        return acc.ToRow();
    }

    private static async Task<SqliteConnection?> OpenReadOnlyIfTableExistsAsync(
        string databasePath,
        string requiredTableName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(databasePath);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA query_only=ON;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var check = connection.CreateCommand())
            {
                check.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $table_name;";
                AddParam(check, "$table_name", requiredTableName);
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
            }

            return connection;
        }
        catch (SqliteException) when (!File.Exists(fullPath))
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await SqliteSession.ConfigureAsync(connection, cancellationToken).ConfigureAwait(false);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=8192; PRAGMA mmap_size=2147483648;";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(HarnessUsageEvent Resolved, int SupersededCount)> ReconcileAgainstPersistedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent candidate,
        HarnessUsageEvent? existingSameKey,
        IReadOnlySet<string>? batchLogKeys,
        CancellationToken cancellationToken)
    {
        var current = candidate;
        var supersededCount = 0;

        // Preserve previously established outer wrapper attribution during idempotent replay of a raw inner event.
        if (existingSameKey is not null
            && string.IsNullOrWhiteSpace(current.InnerHarnessId)
            && !HarnessRegistryDefaults.IsWrapperShell(current.HarnessId)
            && !string.IsNullOrWhiteSpace(existingSameKey.InnerHarnessId)
            && string.Equals(existingSameKey.ExecutionHarnessId, current.ExecutionHarnessId, StringComparison.Ordinal))
        {
            current = ApplyOuterAttribution(current, existingSameKey.HarnessId);
        }

        // 1) Trace parent/child span leaf-LLM-first reconciliation against persisted rows.
        if (current.SupersedeState == HarnessSupersedeState.Active
            && !string.IsNullOrWhiteSpace(current.TraceId)
            && !string.IsNullOrWhiteSpace(current.SpanId))
        {
            var traceRows = await ReadTraceSpansAsync(connection, transaction, current.TraceId, cancellationToken)
                .ConfigureAwait(false);
            if (traceRows.Count > 0)
            {
                (current, var traceSuperseded) = await ReconcileTraceSpansWithPersistedAsync(
                    connection,
                    transaction,
                    current,
                    traceRows,
                    batchLogKeys,
                    cancellationToken).ConfigureAwait(false);
                supersededCount += traceSuperseded;
            }
        }

        // 2) Level 1 response_id / fp_resp cross-batch reconciliation.
        if (current.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
            && !string.IsNullOrWhiteSpace(current.ResponseId))
        {
            var responseId = current.ResponseId.Trim();
            var matches = await ReadPersistedByResponseIdAsync(
                connection,
                transaction,
                current.BillingProviderId,
                responseId,
                current.DedupFingerprint,
                cancellationToken).ConfigureAwait(false);

            foreach (var existing in matches)
            {
                if (string.Equals(existing.EventKey, current.EventKey, StringComparison.Ordinal))
                {
                    continue;
                }

                // A previous copy of this response may already have spent the sole L3
                // match on a native call with no response ID. Reuse its active winner.
                var higher = existing;
                if (existing.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
                    && existing.SupersededByKey is { } key && key != current.EventKey
                    && existing.HarnessSourceTier == current.HarnessSourceTier
                    && existing.BillingProviderId == current.BillingProviderId
                    && string.Equals(existing.ResponseId, responseId, StringComparison.OrdinalIgnoreCase))
                {
                    higher = await ReadEventByKeyAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false);
                    if (higher is null || !CrossHarnessDeduplicator.MatchesLevel3Tuple(higher, existing))
                    {
                        continue;
                    }
                }

                if (higher.SupersedeState == HarnessSupersedeState.Active
                    && higher.HarnessSourceTier < current.HarnessSourceTier)
                {
                    current = current with
                    {
                        SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                        SupersededByKey = higher.EventKey
                    };
                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(current, higher))
                    {
                        await ApplyAttributionUpdateAsync(
                            connection,
                            transaction,
                            higher,
                            current.HarnessId,
                            cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }

                if (current.SupersedeState == HarnessSupersedeState.Active
                    && existing.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
                    && current.HarnessSourceTier < existing.HarnessSourceTier)
                {
                    await ExecuteSupersedeUpdateAsync(
                        connection,
                        transaction,
                        existing.EventKey,
                        HarnessSupersedeState.SupersededByHigherTier,
                        current.EventKey,
                        cancellationToken).ConfigureAwait(false);
                    supersededCount++;

                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(existing, current))
                    {
                        current = ApplyOuterAttribution(current, existing.HarnessId);
                    }
                }
                else if (current.SupersedeState == HarnessSupersedeState.Active
                         && existing.SupersedeState == HarnessSupersedeState.Active
                         && existing.HarnessSourceTier == current.HarnessSourceTier)
                {
                    if (string.Equals(existing.ContentFingerprint, current.ContentFingerprint, StringComparison.Ordinal))
                    {
                        current = current with
                        {
                            SupersedeState = HarnessSupersedeState.Duplicate,
                            SupersededByKey = existing.EventKey
                        };
                        break;
                    }

                    if (CrossHarnessDeduplicator.CompareAuthority(current, existing) < 0)
                    {
                        await ExecuteSupersedeUpdateAsync(
                            connection,
                            transaction,
                            existing.EventKey,
                            HarnessSupersedeState.Conflict,
                            current.EventKey,
                            cancellationToken).ConfigureAwait(false);
                        supersededCount++;
                    }
                    else
                    {
                        current = current with
                        {
                            SupersedeState = HarnessSupersedeState.Conflict,
                            SupersededByKey = existing.EventKey
                        };
                        break;
                    }
                }
            }
        }

        // 3) Level 2 turn anchor cross-batch reconciliation.
        if (current.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
            && !string.IsNullOrWhiteSpace(current.SessionId)
            && !string.IsNullOrWhiteSpace(current.TurnId))
        {
            var turnRows = await ReadPersistedBySessionTurnAsync(
                connection,
                transaction,
                current.SessionId,
                current.TurnId,
                cancellationToken).ConfigureAwait(false);

            var sameExecTurnRows = turnRows
                .Where(row => !string.Equals(row.EventKey, current.EventKey, StringComparison.Ordinal)
                              && string.Equals(row.ExecutionHarnessId, current.ExecutionHarnessId, StringComparison.Ordinal))
                .ToList();

            var activeHigher = sameExecTurnRows
                .Where(row => row.SupersedeState == HarnessSupersedeState.Active
                              && row.HarnessSourceTier < current.HarnessSourceTier)
                .OrderBy(static row => row, Comparer<HarnessUsageEvent>.Create(CrossHarnessDeduplicator.CompareAuthority))
                .ToList();

            if (activeHigher.Count > 0)
            {
                var winner = activeHigher[0];
                current = current with
                {
                    SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                    SupersededByKey = winner.EventKey
                };
                if (CrossHarnessDeduplicator.IsOuterWrapperFor(current, winner))
                {
                    foreach (var higher in activeHigher)
                    {
                        await ApplyAttributionUpdateAsync(
                            connection,
                            transaction,
                            higher,
                            current.HarnessId,
                            cancellationToken).ConfigureAwait(false);
                    }

                    await PropagateAttributionToPersistedChildrenAsync(
                        connection,
                        transaction,
                        current.SessionId,
                        current.HarnessId,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            else if (current.SupersedeState == HarnessSupersedeState.Active)
            {
                var lowerRows = sameExecTurnRows
                    .Where(row => row.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
                                  && row.HarnessSourceTier > current.HarnessSourceTier)
                    .ToList();

                foreach (var lower in lowerRows)
                {
                    await ExecuteSupersedeUpdateAsync(
                        connection,
                        transaction,
                        lower.EventKey,
                        HarnessSupersedeState.SupersededByHigherTier,
                        current.EventKey,
                        cancellationToken).ConfigureAwait(false);
                    supersededCount++;

                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(lower, current))
                    {
                        current = ApplyOuterAttribution(current, lower.HarnessId);
                    }
                }

                // If another T1 response or an already-superseded wrapper in this exact turn already established
                // outer wrapper attribution (e.g., multi-call T3 -> Codex/Claude turn arriving across batches), inherit it.
                if (string.IsNullOrWhiteSpace(current.InnerHarnessId)
                    && !HarnessRegistryDefaults.IsWrapperShell(current.HarnessId))
                {
                    var turnOuter = sameExecTurnRows
                        .FirstOrDefault(row =>
                            (row.SupersedeState == HarnessSupersedeState.Active
                             && !string.IsNullOrWhiteSpace(row.InnerHarnessId))
                            || (row.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
                                && CrossHarnessDeduplicator.IsOuterWrapperFor(row, current)));
                    if (turnOuter is not null)
                    {
                        current = ApplyOuterAttribution(current, turnOuter.HarnessId);
                    }
                }

                // Same-tier turn-level dedup when neither row has a ResponseId.
                if (string.IsNullOrWhiteSpace(current.ResponseId))
                {
                    var sameTierNoResp = sameExecTurnRows
                        .Where(row => row.SupersedeState == HarnessSupersedeState.Active
                                      && row.HarnessSourceTier == current.HarnessSourceTier
                                      && string.IsNullOrWhiteSpace(row.ResponseId))
                        .OrderBy(static row => row, Comparer<HarnessUsageEvent>.Create(CrossHarnessDeduplicator.CompareAuthority))
                        .FirstOrDefault();

                    if (sameTierNoResp is not null)
                    {
                        if (string.Equals(sameTierNoResp.ContentFingerprint, current.ContentFingerprint, StringComparison.Ordinal))
                        {
                            current = current with
                            {
                                SupersedeState = HarnessSupersedeState.Duplicate,
                                SupersededByKey = sameTierNoResp.EventKey
                            };
                        }
                        else if (CrossHarnessDeduplicator.CompareAuthority(current, sameTierNoResp) < 0)
                        {
                            await ExecuteSupersedeUpdateAsync(
                                connection,
                                transaction,
                                sameTierNoResp.EventKey,
                                HarnessSupersedeState.Conflict,
                                current.EventKey,
                                cancellationToken).ConfigureAwait(false);
                            supersededCount++;
                        }
                        else
                        {
                            current = current with
                            {
                                SupersedeState = HarnessSupersedeState.Conflict,
                                SupersededByKey = sameTierNoResp.EventKey
                            };
                        }
                    }
                }
            }
        }

        // 4) Session-level wrapper overlap (e.g., T3 -> OpenCode / Antigravity without TurnId).
        if (current.SupersedeState == HarnessSupersedeState.Active
            && !string.IsNullOrWhiteSpace(current.SessionId))
        {
            if (current.HarnessSourceTier >= HarnessSourceTier.WrapperHarnessTurn
                && !string.IsNullOrWhiteSpace(current.InnerHarnessId)
                && string.IsNullOrWhiteSpace(current.TurnId))
            {
                var sessionRows = await ReadPersistedBySessionWindowAsync(
                    connection,
                    transaction,
                    current.SessionId,
                    fromUtc: null,
                    toUtc: null,
                    cancellationToken).ConfigureAwait(false);

                var higherInSession = sessionRows
                    .Where(row => !string.Equals(row.EventKey, current.EventKey, StringComparison.Ordinal)
                                  && row.SupersedeState == HarnessSupersedeState.Active
                                  && row.HarnessSourceTier < current.HarnessSourceTier
                                  && string.Equals(row.ExecutionHarnessId, current.ExecutionHarnessId, StringComparison.Ordinal))
                    .OrderBy(static row => row, Comparer<HarnessUsageEvent>.Create(CrossHarnessDeduplicator.CompareAuthority))
                    .ToList();

                if (higherInSession.Count > 0)
                {
                    var winner = higherInSession[0];
                    current = current with
                    {
                        SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                        SupersededByKey = winner.EventKey
                    };
                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(current, winner))
                    {
                        foreach (var higher in higherInSession)
                        {
                            await ApplyAttributionUpdateAsync(
                                connection,
                                transaction,
                                higher,
                                current.HarnessId,
                                cancellationToken).ConfigureAwait(false);
                        }

                        await PropagateAttributionToPersistedChildrenAsync(
                            connection,
                            transaction,
                            current.SessionId,
                            current.HarnessId,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            else if (current.HarnessSourceTier <= HarnessSourceTier.VerifiedOtlpGenAi)
            {
                var sessionRows = await ReadPersistedBySessionWindowAsync(
                    connection,
                    transaction,
                    current.SessionId,
                    fromUtc: null,
                    toUtc: null,
                    cancellationToken).ConfigureAwait(false);

                var sessionWrappers = sessionRows
                    .Where(row => !string.Equals(row.EventKey, current.EventKey, StringComparison.Ordinal)
                                  && row.SupersedeState == HarnessSupersedeState.Active
                                  && row.HarnessSourceTier > current.HarnessSourceTier
                                  && string.IsNullOrWhiteSpace(row.TurnId)
                                  && !string.IsNullOrWhiteSpace(row.InnerHarnessId)
                                  && string.Equals(row.ExecutionHarnessId, current.ExecutionHarnessId, StringComparison.Ordinal))
                    .ToList();

                foreach (var wrapper in sessionWrappers)
                {
                    await ExecuteSupersedeUpdateAsync(
                        connection,
                        transaction,
                        wrapper.EventKey,
                        HarnessSupersedeState.SupersededByHigherTier,
                        current.EventKey,
                        cancellationToken).ConfigureAwait(false);
                    supersededCount++;

                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(wrapper, current))
                    {
                        current = ApplyOuterAttribution(current, wrapper.HarnessId);
                    }
                }

                // Inherit outer wrapper attribution if a session-level wrapper for this session was already reconciled earlier.
                if (string.IsNullOrWhiteSpace(current.InnerHarnessId)
                    && !HarnessRegistryDefaults.IsWrapperShell(current.HarnessId))
                {
                    var existingSessionWrapper = sessionRows.FirstOrDefault(row =>
                        !string.Equals(row.EventKey, current.EventKey, StringComparison.Ordinal)
                        && row.SupersedeState == HarnessSupersedeState.SupersededByHigherTier
                        && string.IsNullOrWhiteSpace(row.TurnId)
                        && !string.IsNullOrWhiteSpace(row.InnerHarnessId)
                        && string.Equals(row.ExecutionHarnessId, current.ExecutionHarnessId, StringComparison.Ordinal)
                        && CrossHarnessDeduplicator.IsOuterWrapperFor(row, current));
                    if (existingSessionWrapper is not null)
                    {
                        current = ApplyOuterAttribution(current, existingSessionWrapper.HarnessId);
                    }
                }
            }
        }

        // 5) Level 3 ±5s 4-token-tuple reconciliation (OTLP <-> T1 cross-batch).
        if (current.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
            && !string.IsNullOrWhiteSpace(current.SessionId))
        {
            var tupleMatches = await ReadLevel3MatchesAsync(connection, transaction, current, cancellationToken)
                .ConfigureAwait(false);

            // A replay keeps its own link, including one to an external ledger. Never spend
            // another higher-tier observation just because it is now closer in time.
            if (existingSameKey is { SupersedeState: HarnessSupersedeState.SupersededByHigherTier, SupersededByKey: { } prior }
                && prior != current.EventKey && existingSameKey.ContentFingerprint == current.ContentFingerprint)
            {
                current = current with
                {
                    SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                    SupersededByKey = prior
                };
            }
            else if (current.HarnessSourceTier >= HarnessSourceTier.VerifiedOtlpGenAi)
            {
                var higherCandidates = tupleMatches
                    .Where(row => row.SupersedeState == HarnessSupersedeState.Active
                                  && row.HarnessSourceTier <= HarnessSourceTier.VerifiedOtlpGenAi
                                  && row.HarnessSourceTier < current.HarnessSourceTier)
                    .OrderBy(row => Math.Abs((row.ObservedAt - current.ObservedAt).TotalSeconds))
                    .ThenBy(static row => row, Comparer<HarnessUsageEvent>.Create(CrossHarnessDeduplicator.CompareAuthority));

                foreach (var higher in higherCandidates)
                {
                    if (await HasMatchedLowerAsync(connection, transaction, higher, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    current = current with
                    {
                        SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                        SupersededByKey = higher.EventKey
                    };
                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(current, higher))
                    {
                        await ApplyAttributionUpdateAsync(connection, transaction, higher, current.HarnessId, cancellationToken)
                            .ConfigureAwait(false);
                        await PropagateAttributionToPersistedChildrenAsync(
                            connection, transaction, higher.SessionId, current.HarnessId, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }
            }

            if (current.SupersedeState == HarnessSupersedeState.Active
                && current.HarnessSourceTier <= HarnessSourceTier.VerifiedOtlpGenAi)
            {
                var matchingLower = tupleMatches
                    .Where(row => row.HarnessSourceTier > current.HarnessSourceTier)
                    .OrderBy(row => Math.Abs((current.ObservedAt - row.ObservedAt).TotalSeconds))
                    .ThenBy(static row => row.EventKey, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (matchingLower is not null
                    && !await HasMatchedLowerAsync(connection, transaction, current, cancellationToken).ConfigureAwait(false))
                {
                    await ExecuteSupersedeUpdateAsync(
                        connection,
                        transaction,
                        matchingLower.EventKey,
                        HarnessSupersedeState.SupersededByHigherTier,
                        current.EventKey,
                        cancellationToken).ConfigureAwait(false);
                    supersededCount++;

                    if (CrossHarnessDeduplicator.IsOuterWrapperFor(matchingLower, current))
                    {
                        current = ApplyOuterAttribution(current, matchingLower.HarnessId);
                    }
                }
            }
        }

        // 6) Subagent / fork lineage attribution inheritance from persisted parent/root session.
        if (current.SupersedeState == HarnessSupersedeState.Active
            && string.IsNullOrWhiteSpace(current.InnerHarnessId)
            && !HarnessRegistryDefaults.IsWrapperShell(current.HarnessId))
        {
            var inheritedOuter = await FindInheritedOuterHarnessAsync(
                connection,
                transaction,
                current.ParentSessionId,
                current.RootSessionId,
                cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(inheritedOuter))
            {
                current = ApplyOuterAttribution(current, inheritedOuter);
            }
        }

        return (current, supersededCount);
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadLevel3MatchesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent current,
        CancellationToken cancellationToken)
    {
        var nearby = await ReadPersistedBySessionWindowAsync(
            connection, transaction, current.SessionId,
            current.ObservedAt.AddSeconds(-HarnessFingerprints.TupleBucketSeconds),
            current.ObservedAt.AddSeconds(HarnessFingerprints.TupleBucketSeconds),
            cancellationToken).ConfigureAwait(false);
        var matches = nearby.Where(row => row.EventKey != current.EventKey
                && row.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
                && row.HarnessSourceTier != current.HarnessSourceTier
                && CrossHarnessDeduplicator.MatchesLevel3Tuple(current, row))
            .ToList();

        // Look up the original response by key only when a persisted directional
        // point could contradict this tuple.
        static bool CouldBeMetric(HarnessUsageEvent row) =>
            row.HarnessSourceTier == HarnessSourceTier.VerifiedOtlpGenAi
            && row.ResponseId is null && row.SpanId is null
            && (row.FreshInputTokens == 0 || row.OutputTokens == 0);

        if (string.IsNullOrWhiteSpace(current.ResponseId) || !matches.Any(CouldBeMetric))
        {
            return matches;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT response_id FROM otlp_usage_signals WHERE event_key = $key AND kind = 'metric';";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            if (!CouldBeMetric(matches[i])) continue;
            key.Value = matches[i].EventKey;
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string responseId
                && CrossHarnessDeduplicator.DifferentIds(responseId, current.ResponseId))
            {
                matches.RemoveAt(i);
            }
        }

        return matches;
    }

    private static async Task<bool> HasMatchedLowerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent higher,
        CancellationToken cancellationToken)
    {
        // Look up the durable link by key. Two calls can be on opposite edges of
        // the higher event's ±5s window, outside each other's session-time lookup.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryMatchedLowerSql;
        AddParam(command, "$higher_key", higher.EventKey);
        AddParam(command, "$higher_tier", (int)higher.HarnessSourceTier);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<int> SupersedePersistedLowerTierRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent higher,
        CancellationToken cancellationToken)
    {
        var supersededKeys = new HashSet<string>(StringComparer.Ordinal);

        // L1 response_id match
        if (!string.IsNullOrWhiteSpace(higher.ResponseId))
        {
            var respMatches = await ReadPersistedByResponseIdAsync(
                connection,
                transaction,
                higher.BillingProviderId,
                higher.ResponseId,
                higher.DedupFingerprint,
                cancellationToken).ConfigureAwait(false);

            foreach (var row in respMatches)
            {
                if (!string.Equals(row.EventKey, higher.EventKey, StringComparison.Ordinal)
                    && row.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
                    && row.HarnessSourceTier > higher.HarnessSourceTier
                    && supersededKeys.Add(row.EventKey))
                {
                    await ExecuteSupersedeUpdateAsync(
                        connection,
                        transaction,
                        row.EventKey,
                        HarnessSupersedeState.SupersededByHigherTier,
                        higher.EventKey,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // L2 turn match
        if (!string.IsNullOrWhiteSpace(higher.SessionId) && !string.IsNullOrWhiteSpace(higher.TurnId))
        {
            var turnMatches = await ReadPersistedBySessionTurnAsync(
                connection,
                transaction,
                higher.SessionId,
                higher.TurnId,
                cancellationToken).ConfigureAwait(false);

            foreach (var row in turnMatches)
            {
                if (!string.Equals(row.EventKey, higher.EventKey, StringComparison.Ordinal)
                    && row.SupersedeState is HarnessSupersedeState.Active or HarnessSupersedeState.CorroborationOnly
                    && row.HarnessSourceTier > higher.HarnessSourceTier
                    && string.Equals(row.ExecutionHarnessId, higher.ExecutionHarnessId, StringComparison.Ordinal)
                    && supersededKeys.Add(row.EventKey))
                {
                    await ExecuteSupersedeUpdateAsync(
                        connection,
                        transaction,
                        row.EventKey,
                        HarnessSupersedeState.SupersededByHigherTier,
                        higher.EventKey,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // L3 ±5s exact 4-token-tuple match (1-to-1)
        if (!string.IsNullOrWhiteSpace(higher.SessionId))
        {
            var matches = await ReadLevel3MatchesAsync(connection, transaction, higher, cancellationToken)
                .ConfigureAwait(false);
            var tupleMatch = matches
                .Where(row => !supersededKeys.Contains(row.EventKey) && row.HarnessSourceTier > higher.HarnessSourceTier)
                .OrderBy(row => Math.Abs((higher.ObservedAt - row.ObservedAt).TotalSeconds))
                .ThenBy(static row => row.EventKey, StringComparer.Ordinal)
                .FirstOrDefault();

            if (tupleMatch is not null
                && !await HasMatchedLowerAsync(connection, transaction, higher, cancellationToken).ConfigureAwait(false)
                && supersededKeys.Add(tupleMatch.EventKey))
            {
                await ExecuteSupersedeUpdateAsync(
                    connection,
                    transaction,
                    tupleMatch.EventKey,
                    HarnessSupersedeState.SupersededByHigherTier,
                    higher.EventKey,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return supersededKeys.Count;
    }

    private async Task<(HarnessUsageEvent Resolved, int SupersededCount)> ReconcileTraceSpansWithPersistedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent current,
        IReadOnlyList<HarnessUsageEvent> traceRows,
        IReadOnlySet<string>? batchLogKeys,
        CancellationToken cancellationToken)
    {
        var nonSpanKeys = await ReadTraceNonSpanKeysAsync(
            connection,
            transaction,
            current.TraceId!,
            cancellationToken).ConfigureAwait(false);

        bool IsNonSpan(HarnessUsageEvent row) =>
            row.IsOtlpLog
            || nonSpanKeys.Contains(row.EventKey)
            || (batchLogKeys?.Contains(row.EventKey) == true);

        var currentIsNonSpan = IsNonSpan(current);

        var rowsBySpan = new Dictionary<string, List<HarnessUsageEvent>>(StringComparer.OrdinalIgnoreCase);
        var parentBySpan = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in traceRows)
        {
            if (string.IsNullOrWhiteSpace(row.SpanId))
            {
                continue;
            }

            var spanId = row.SpanId.Trim().ToLowerInvariant();
            if (!rowsBySpan.TryGetValue(spanId, out var list))
            {
                list = [];
                rowsBySpan[spanId] = list;
            }

            list.Add(row);

            if (!IsNonSpan(row) && !string.IsNullOrWhiteSpace(row.ParentSpanId))
            {
                parentBySpan.TryAdd(spanId, row.ParentSpanId.Trim().ToLowerInvariant());
            }
        }

        var currentSpanId = current.SpanId!.Trim().ToLowerInvariant();
        if (!currentIsNonSpan && !string.IsNullOrWhiteSpace(current.ParentSpanId))
        {
            parentBySpan[currentSpanId] = current.ParentSpanId.Trim().ToLowerInvariant();
        }

        // Only a span can cover an incoming log. Prefer span evidence when a new bridge
        // also connects outer logs to several persisted leaves.
        if (!currentIsNonSpan || parentBySpan.Count > 0)
        {
            var persistedLeaves = traceRows
                .Where(row => !string.Equals(row.EventKey, current.EventKey, StringComparison.Ordinal)
                              && row.IsLeafLlmOperation
                              && row.Exactness == HarnessExactness.Exact
                              && row.TotalTokens > 0
                              && (!currentIsNonSpan || !IsNonSpan(row))
                              && row.SupersedeState == HarnessSupersedeState.Active)
                .OrderBy(IsNonSpan)
                .ThenBy(static row => row.EventKey, StringComparer.Ordinal);

            foreach (var row in persistedLeaves)
            {
                var leafSpanId = row.SpanId?.Trim().ToLowerInvariant();
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(leafSpanId))
                {
                    visited.Add(leafSpanId);
                }

                var parentId = row.ParentSpanId?.Trim().ToLowerInvariant();
                while (!string.IsNullOrEmpty(parentId) && visited.Add(parentId))
                {
                    if (string.Equals(parentId, currentSpanId, StringComparison.OrdinalIgnoreCase))
                    {
                        var bridgedSuperseded = 0;
                        var ancestorId = currentIsNonSpan ? null : current.ParentSpanId?.Trim().ToLowerInvariant();
                        while (!string.IsNullOrEmpty(ancestorId) && visited.Add(ancestorId))
                        {
                            if (rowsBySpan.TryGetValue(ancestorId, out var ancestorRows))
                            {
                                foreach (var ancestorRow in ancestorRows)
                                {
                                    if (!string.Equals(ancestorRow.EventKey, current.EventKey, StringComparison.Ordinal)
                                        && !string.Equals(ancestorRow.EventKey, row.EventKey, StringComparison.Ordinal)
                                        && (!IsNonSpan(ancestorRow) || !IsNonSpan(row))
                                        && ancestorRow.SupersedeState == HarnessSupersedeState.Active)
                                    {
                                        await ExecuteSupersedeUpdateAsync(
                                            connection,
                                            transaction,
                                            ancestorRow.EventKey,
                                            HarnessSupersedeState.SupersededByHigherTier,
                                            row.EventKey,
                                            cancellationToken).ConfigureAwait(false);
                                        bridgedSuperseded++;
                                    }
                                }
                            }

                            if (!parentBySpan.TryGetValue(ancestorId, out var nextAncestor))
                            {
                                break;
                            }

                            ancestorId = nextAncestor;
                        }

                        return (
                            current with
                            {
                                IsLeafLlmOperation = false,
                                SupersedeState = HarnessSupersedeState.SupersededByHigherTier,
                                SupersededByKey = row.EventKey
                            },
                            bridgedSuperseded);
                    }

                    if (!parentBySpan.TryGetValue(parentId, out var nextParent))
                    {
                        break;
                    }

                    parentId = nextParent;
                }
            }
        }

        if (current.IsLeafLlmOperation && current.Exactness == HarnessExactness.Exact && current.TotalTokens > 0)
        {
            var superseded = 0;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentSpanId };
            var parentId = current.ParentSpanId?.Trim().ToLowerInvariant();
            while (!string.IsNullOrEmpty(parentId) && visited.Add(parentId))
            {
                if (rowsBySpan.TryGetValue(parentId, out var parentRows))
                {
                    foreach (var parentRow in parentRows)
                    {
                        if (!string.Equals(parentRow.EventKey, current.EventKey, StringComparison.Ordinal)
                            && (!IsNonSpan(parentRow) || !currentIsNonSpan)
                            && parentRow.SupersedeState == HarnessSupersedeState.Active)
                        {
                            await ExecuteSupersedeUpdateAsync(
                                connection,
                                transaction,
                                parentRow.EventKey,
                                HarnessSupersedeState.SupersededByHigherTier,
                                current.EventKey,
                                cancellationToken).ConfigureAwait(false);
                            superseded++;
                        }
                    }
                }

                if (!parentBySpan.TryGetValue(parentId, out var nextParent))
                {
                    break;
                }

                parentId = nextParent;
            }

            return (current, superseded);
        }

        return (current, 0);
    }

    private static async Task<HashSet<string>> ReadTraceNonSpanKeysAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string traceId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT s.event_key
            FROM harness_usage_events h
            JOIN otlp_usage_signals s ON s.event_key = h.event_key
            WHERE h.trace_id IS NOT NULL
              AND h.trace_id = $trace_id
              AND s.kind <> 'span';
            """;
        AddParam(command, "$trace_id", traceId.Trim());
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    private async Task<string?> FindInheritedOuterHarnessAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? parentSessionId,
        string? rootSessionId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(parentSessionId))
        {
            var parentRows = await ReadPersistedBySessionWindowAsync(
                connection,
                transaction,
                parentSessionId,
                fromUtc: null,
                toUtc: null,
                cancellationToken).ConfigureAwait(false);
            var wrappedParent = parentRows.FirstOrDefault(static r =>
                r.SupersedeState == HarnessSupersedeState.Active
                && (!string.IsNullOrWhiteSpace(r.InnerHarnessId) || HarnessRegistryDefaults.IsWrapperShell(r.HarnessId)));
            if (wrappedParent is not null)
            {
                return wrappedParent.HarnessId;
            }
        }

        if (!string.IsNullOrWhiteSpace(rootSessionId)
            && !string.Equals(rootSessionId, parentSessionId, StringComparison.OrdinalIgnoreCase))
        {
            var rootRows = await ReadPersistedBySessionWindowAsync(
                connection,
                transaction,
                rootSessionId,
                fromUtc: null,
                toUtc: null,
                cancellationToken).ConfigureAwait(false);
            var wrappedRoot = rootRows.FirstOrDefault(static r =>
                r.SupersedeState == HarnessSupersedeState.Active
                && (!string.IsNullOrWhiteSpace(r.InnerHarnessId) || HarnessRegistryDefaults.IsWrapperShell(r.HarnessId)));
            if (wrappedRoot is not null)
            {
                return wrappedRoot.HarnessId;
            }
        }

        return null;
    }

    private async Task PropagateAttributionToPersistedChildrenAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string attributedSessionId,
        string outerHarnessId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(attributedSessionId))
        {
            return;
        }

        var normalizedOuter = HarnessIds.Normalize(outerHarnessId);
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        queue.Enqueue(attributedSessionId.Trim());
        visited.Add(attributedSessionId.Trim());

        var hops = 0;
        const int maxVisitedSessions = 64;
        while (queue.Count > 0 && hops < maxVisitedSessions)
        {
            hops++;
            var session = queue.Dequeue();

            var byParent = await ReadChildrenByParentSessionAsync(connection, transaction, session, cancellationToken)
                .ConfigureAwait(false);
            var byRoot = await ReadChildrenByRootSessionAsync(connection, transaction, session, cancellationToken)
                .ConfigureAwait(false);

            foreach (var child in byParent.Concat(byRoot))
            {
                if (child.SupersedeState != HarnessSupersedeState.Active)
                {
                    continue;
                }

                if (!string.Equals(child.HarnessId, normalizedOuter, StringComparison.Ordinal)
                    && !string.Equals(child.ExecutionHarnessId, normalizedOuter, StringComparison.Ordinal))
                {
                    await ApplyAttributionUpdateAsync(
                        connection,
                        transaction,
                        child,
                        normalizedOuter,
                        cancellationToken).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(child.SessionId) && visited.Add(child.SessionId.Trim()))
                {
                    queue.Enqueue(child.SessionId.Trim());
                }
            }
        }
    }

    private static HarnessUsageEvent ApplyOuterAttribution(HarnessUsageEvent target, string outerHarnessId)
    {
        var normalizedOuter = HarnessIds.Normalize(outerHarnessId);
        var execHarness = target.ExecutionHarnessId;
        if (string.Equals(normalizedOuter, HarnessIds.Unknown, StringComparison.Ordinal)
            || string.Equals(normalizedOuter, execHarness, StringComparison.Ordinal))
        {
            return target;
        }

        return target with
        {
            HarnessId = normalizedOuter,
            InnerHarnessId = execHarness
        };
    }

    private static async Task ApplyAttributionUpdateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent target,
        string outerHarnessId,
        CancellationToken cancellationToken)
    {
        var updated = ApplyOuterAttribution(target, outerHarnessId);
        if (string.Equals(updated.HarnessId, target.HarnessId, StringComparison.Ordinal)
            && string.Equals(updated.InnerHarnessId, target.InnerHarnessId, StringComparison.Ordinal))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpdateAttributionSql;
        AddParam(command, "$harness_id", updated.HarnessId);
        AddParam(command, "$inner_harness_id", updated.InnerHarnessId);
        AddParam(command, "$event_key", updated.EventKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteSupersedeUpdateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventKey,
        HarnessSupersedeState newState,
        string? supersededByKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpdateSupersedeStateSql;
        AddParam(command, "$supersede_state", HarnessStorageCodec.ToStorageValue(newState));
        AddParam(command, "$superseded_by_key", supersededByKey);
        AddParam(command, "$event_key", eventKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool CanFinalizeCursor(HarnessUsageEvent existing, HarnessUsageEvent incoming) =>
        existing.Exactness == HarnessExactness.Partial && incoming.Exactness == HarnessExactness.Exact
        && !incoming.Tokens.IsZero
        && incoming.ExecutionHarnessId == HarnessIds.Cursor
        && incoming.HarnessSourceTier == HarnessSourceTier.WrapperHarnessTurn
        && incoming.PlatformEnv == HarnessPlatformEnvs.Windows && existing.PlatformEnv == incoming.PlatformEnv
        && !string.IsNullOrWhiteSpace(incoming.SessionId) && existing.SessionId == incoming.SessionId
        && !string.IsNullOrWhiteSpace(incoming.TurnId) && existing.TurnId == incoming.TurnId
        && existing.SourceLocatorHash == incoming.SourceLocatorHash
        // NormalizeEvent synthesizes this value when there is no actual source locator.
        && incoming.SourceLocatorHash != HarnessFingerprints.HashLocator($"{HarnessIds.Cursor}|{incoming.SessionId}");

    private static HarnessUsageEvent FinalizeCursorUsage(HarnessUsageEvent existing, HarnessUsageEvent incoming)
    {
        var fillModel = HarnessFingerprints.NormalizeModel(existing.ModelNormalized ?? existing.ModelRaw) == "unknown"
            && incoming.ModelNormalized is not (null or "unknown");
        var finalized = existing with
        {
            ModelRaw = fillModel ? incoming.ModelRaw : existing.ModelRaw,
            ModelNormalized = fillModel ? incoming.ModelNormalized : existing.ModelNormalized,
            BillingProviderId = existing.BillingProviderId == BillingProviderIds.Unknown
                ? incoming.BillingProviderId : existing.BillingProviderId,
            FreshInputTokens = incoming.FreshInputTokens,
            CachedInputTokens = incoming.CachedInputTokens,
            CacheWrite5mTokens = incoming.CacheWrite5mTokens,
            CacheWrite1hTokens = incoming.CacheWrite1hTokens,
            OutputTokens = incoming.OutputTokens,
            ReasoningOutputTokens = incoming.ReasoningOutputTokens,
            CostUsd = incoming.CostUsd,
            Exactness = HarnessExactness.Exact,
            SourcePosition = incoming.SourcePosition,
            IngestedAt = incoming.IngestedAt,
            SupersedeState = incoming.SupersedeState,
            SupersededByKey = incoming.SupersededByKey
        };
        return finalized with { ContentFingerprint = HarnessFingerprints.ComputeContentFingerprint(finalized) };
    }

    private static async Task ExecuteUpsertUsageEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HarnessUsageEvent ev,
        CancellationToken cancellationToken,
        bool finalizeCursor = false,
        bool reviseGemini = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = reviseGemini ? UpdateGeminiJsonlSql
            : finalizeCursor ? FinalizeCursorUsageSql : UpsertUsageEventSql;

        AddParam(command, "$event_key", ev.EventKey);
        AddParam(command, "$harness_id", ev.HarnessId);
        AddParam(command, "$inner_harness_id", ev.InnerHarnessId);
        AddParam(command, "$harness_source_tier", (int)ev.HarnessSourceTier);
        AddParam(command, "$billing_provider_id", ev.BillingProviderId);
        AddParam(command, "$billing_mode", HarnessStorageCodec.ToStorageValue(ev.BillingMode));
        AddParam(command, "$account_hint_hash", ev.AccountHintHash ?? ev.QuotaPoolRef?.AccountHash);
        AddParam(command, "$quota_plan_id", ev.QuotaPoolRef?.PlanId);
        AddParam(command, "$quota_pool_key", ev.QuotaPoolRef?.PoolKey);
        AddParam(command, "$session_id", ev.SessionId.Trim());
        AddParam(command, "$parent_session_id", string.IsNullOrWhiteSpace(ev.ParentSessionId) ? null : ev.ParentSessionId.Trim());
        AddParam(command, "$root_session_id", string.IsNullOrWhiteSpace(ev.RootSessionId) ? null : ev.RootSessionId.Trim());
        AddParam(command, "$turn_id", string.IsNullOrWhiteSpace(ev.TurnId) ? null : ev.TurnId.Trim());
        AddParam(command, "$response_id", string.IsNullOrWhiteSpace(ev.ResponseId) ? null : ev.ResponseId.Trim());
        AddParam(command, "$metric_response_id", ev.MetricResponseId);
        AddParam(command, "$trace_id", string.IsNullOrWhiteSpace(ev.TraceId) ? null : ev.TraceId.Trim());
        AddParam(command, "$span_id", string.IsNullOrWhiteSpace(ev.SpanId) ? null : ev.SpanId.Trim());
        AddParam(command, "$parent_span_id", string.IsNullOrWhiteSpace(ev.ParentSpanId) ? null : ev.ParentSpanId.Trim());
        AddParam(command, "$agent_name", string.IsNullOrWhiteSpace(ev.AgentName) ? null : ev.AgentName.Trim());
        AddParam(command, "$operation_name", string.IsNullOrWhiteSpace(ev.OperationName) ? null : ev.OperationName.Trim());
        AddParam(command, "$is_leaf_llm_operation", ev.IsLeafLlmOperation ? 1 : 0);
        AddParam(command, "$observed_at", FormatUtc(ev.ObservedAt));
        AddParam(command, "$started_at", ev.StartedAt.HasValue ? FormatUtc(ev.StartedAt.Value) : null);
        AddParam(command, "$model_raw", string.IsNullOrWhiteSpace(ev.ModelRaw) ? null : ev.ModelRaw.Trim());
        AddParam(command, "$model_normalized", string.IsNullOrWhiteSpace(ev.ModelNormalized) ? null : ev.ModelNormalized.Trim());
        AddParam(command, "$input_tokens", Math.Max(0L, ev.FreshInputTokens));
        AddParam(command, "$cached_input_tokens", Math.Max(0L, ev.CachedInputTokens));
        AddParam(command, "$cache_write_5m_tokens", Math.Max(0L, ev.CacheWrite5mTokens));
        AddParam(command, "$cache_write_1h_tokens", Math.Max(0L, ev.CacheWrite1hTokens));
        AddParam(command, "$output_tokens", Math.Max(0L, ev.OutputTokens));
        AddParam(command, "$reasoning_output_tokens", Math.Max(0L, ev.ReasoningOutputTokens));
        AddParam(command, "$total_tokens", ev.TotalTokens);
        AddParam(command, "$cost_usd", ev.CostUsd.HasValue ? Convert.ToDouble(ev.CostUsd.Value, CultureInfo.InvariantCulture) : null);
        AddParam(command, "$exactness", HarnessStorageCodec.ToStorageValue(ev.Exactness));
        AddParam(command, "$dedup_level", HarnessStorageCodec.ToStorageValue(ev.DedupLevel));
        AddParam(command, "$dedup_fingerprint", ev.DedupFingerprint);
        AddParam(command, "$content_fingerprint", ev.ContentFingerprint ?? HarnessFingerprints.ComputeContentFingerprint(ev));
        AddParam(command, "$supersede_state", HarnessStorageCodec.ToStorageValue(ev.SupersedeState));
        AddParam(command, "$superseded_by_key", ev.SupersededByKey);
        AddParam(command, "$platform_env", HarnessPlatformEnvs.Normalize(ev.PlatformEnv));
        AddParam(command, "$source_locator_hash", ev.SourceLocatorHash);
        AddParam(command, "$source_position", ev.SourcePosition);
        AddParam(command, "$ingested_at", FormatUtc(ev.IngestedAt));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsPersistedStateEquivalent(HarnessUsageEvent existing, HarnessUsageEvent candidate)
    {
        return string.Equals(existing.HarnessId, candidate.HarnessId, StringComparison.Ordinal)
            && string.Equals(existing.InnerHarnessId, candidate.InnerHarnessId, StringComparison.Ordinal)
            && (candidate.HarnessSourceTier != HarnessSourceTier.NativeResponseLedger
                || candidate.ExecutionHarnessId != HarnessIds.GeminiCli || existing.SessionId == candidate.SessionId)
            && (candidate.MetricResponseId == null || existing.ResponseId == null)
            && existing.SupersedeState == candidate.SupersedeState
            && string.Equals(existing.SupersededByKey, candidate.SupersededByKey, StringComparison.Ordinal)
            && existing.DedupLevel == candidate.DedupLevel
            && string.Equals(existing.DedupFingerprint, candidate.DedupFingerprint, StringComparison.Ordinal)
            && string.Equals(existing.ContentFingerprint, candidate.ContentFingerprint, StringComparison.Ordinal);
    }

    private static async Task<IReadOnlySet<(string HarnessId, string PlatformEnv)>> ReadActiveTier1PlatformsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryActiveTier1RegistrySql;
        AddParam(command, "$min_key", MinKeyBound);
        AddParam(command, "$max_key", MaxKeyBound);

        var set = new HashSet<(string HarnessId, string PlatformEnv)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            set.Add((HarnessIds.Normalize(reader.GetString(0)), HarnessPlatformEnvs.Normalize(reader.GetString(1))));
        }

        return set;
    }

    private static async Task<HarnessUsageEvent?> ReadEventByKeyAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string eventKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryEventByKeySql;
        AddParam(command, "$event_key", eventKey);
        var rows = await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadPersistedByResponseIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string billingProviderId,
        string responseId,
        string dedupFingerprint,
        CancellationToken cancellationToken)
    {
        var seen = new Dictionary<string, HarnessUsageEvent>(StringComparer.Ordinal);

        await using (var byResp = connection.CreateCommand())
        {
            byResp.Transaction = transaction;
            byResp.CommandText = QueryDedupByResponseIdSql;
            AddParam(byResp, "$billing_provider_id", BillingProviderIds.Normalize(billingProviderId));
            AddParam(byResp, "$response_id", responseId.Trim());
            foreach (var row in await ReadEventsAsync(byResp, cancellationToken).ConfigureAwait(false))
            {
                seen[row.EventKey] = row;
            }
        }

        if (!string.IsNullOrWhiteSpace(dedupFingerprint))
        {
            await using var byFp = connection.CreateCommand();
            byFp.Transaction = transaction;
            byFp.CommandText = QueryDedupByFingerprintSql;
            AddParam(byFp, "$dedup_fingerprint", dedupFingerprint);
            foreach (var row in await ReadEventsAsync(byFp, cancellationToken).ConfigureAwait(false))
            {
                seen.TryAdd(row.EventKey, row);
            }
        }

        return seen.Values.ToList();
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadPersistedBySessionTurnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string turnId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QuerySessionTurnSql;
        AddParam(command, "$session_id", sessionId.Trim());
        AddParam(command, "$turn_id", turnId.Trim());
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadPersistedBySessionWindowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QuerySessionWindowSql;
        AddParam(command, "$session_id", sessionId.Trim());
        AddParam(command, "$from_utc", fromUtc.HasValue ? FormatUtc(fromUtc.Value) : MinUtcIso);
        AddParam(command, "$to_utc", toUtc.HasValue ? FormatUtc(toUtc.Value) : MaxUtcIso);
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadTraceSpansAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string traceId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryTraceSpansSql;
        AddParam(command, "$trace_id", traceId.Trim());
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadChildrenByParentSessionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string parentSessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryChildSessionsByParentSql;
        AddParam(command, "$parent_session_id", parentSessionId.Trim());
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadChildrenByRootSessionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string rootSessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QueryChildSessionsByRootSql;
        AddParam(command, "$root_session_id", rootSessionId.Trim());
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HarnessUsageEvent>> ReadEventsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var results = new List<HarnessUsageEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var billingProviderId = reader.GetString(4);
            var accountHintHash = reader.IsDBNull(6) ? null : reader.GetString(6);
            var quotaPlanId = reader.IsDBNull(7) ? null : reader.GetString(7);
            var quotaPoolKey = reader.IsDBNull(8) ? null : reader.GetString(8);
            QuotaPoolRef? poolRef = !string.IsNullOrWhiteSpace(accountHintHash)
                                    && !string.IsNullOrWhiteSpace(quotaPlanId)
                                    && !string.IsNullOrWhiteSpace(quotaPoolKey)
                ? new QuotaPoolRef(billingProviderId, accountHintHash, quotaPlanId, quotaPoolKey)
                : null;

            results.Add(new HarnessUsageEvent
            {
                EventKey = reader.GetString(0),
                HarnessId = reader.GetString(1),
                InnerHarnessId = reader.IsDBNull(2) ? null : reader.GetString(2),
                HarnessSourceTier = HarnessStorageCodec.ParseSourceTier(reader.GetInt32(3)),
                BillingProviderId = billingProviderId,
                BillingMode = HarnessStorageCodec.ParseBillingMode(reader.GetString(5)),
                AccountHintHash = accountHintHash,
                QuotaPoolRef = poolRef,
                SessionId = reader.GetString(9),
                ParentSessionId = reader.IsDBNull(10) ? null : reader.GetString(10),
                RootSessionId = reader.IsDBNull(11) ? null : reader.GetString(11),
                TurnId = reader.IsDBNull(12) ? null : reader.GetString(12),
                ResponseId = reader.IsDBNull(13) ? null : reader.GetString(13),
                TraceId = reader.IsDBNull(14) ? null : reader.GetString(14),
                SpanId = reader.IsDBNull(15) ? null : reader.GetString(15),
                ParentSpanId = reader.IsDBNull(16) ? null : reader.GetString(16),
                AgentName = reader.IsDBNull(17) ? null : reader.GetString(17),
                OperationName = reader.IsDBNull(18) ? null : reader.GetString(18),
                IsLeafLlmOperation = reader.GetInt64(19) != 0,
                ObservedAt = ParseUtc(reader.GetString(20)),
                StartedAt = reader.IsDBNull(21) ? null : ParseUtc(reader.GetString(21)),
                ModelRaw = reader.IsDBNull(22) ? null : reader.GetString(22),
                ModelNormalized = reader.IsDBNull(23) ? null : reader.GetString(23),
                FreshInputTokens = reader.GetInt64(24),
                CachedInputTokens = reader.GetInt64(25),
                CacheWrite5mTokens = reader.GetInt64(26),
                CacheWrite1hTokens = reader.GetInt64(27),
                OutputTokens = reader.GetInt64(28),
                ReasoningOutputTokens = reader.GetInt64(29),
                CostUsd = reader.IsDBNull(30) ? null : Convert.ToDecimal(reader.GetDouble(30), CultureInfo.InvariantCulture),
                Exactness = HarnessStorageCodec.ParseExactness(reader.GetString(31)),
                DedupLevel = HarnessStorageCodec.ParseDedupLevel(reader.GetString(32)),
                DedupFingerprint = reader.GetString(33),
                ContentFingerprint = reader.GetString(34),
                SupersedeState = HarnessStorageCodec.ParseSupersedeState(reader.GetString(35)),
                SupersededByKey = reader.IsDBNull(36) ? null : reader.GetString(36),
                PlatformEnv = reader.GetString(37),
                SourceLocatorHash = reader.GetString(38),
                SourcePosition = reader.GetString(39),
                IngestedAt = ParseUtc(reader.GetString(40))
            });
        }

        return results;
    }

    private static void AddParam(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed class HarnessBucketAccumulator(string harnessId)
    {
        private readonly HashSet<string> _innerHarnesses = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sessions = new(StringComparer.OrdinalIgnoreCase);
        private HarnessSourceTier? _strongestSourceTier;
        private long _eventCount;
        private HarnessTokenBreakdown _exact = HarnessTokenBreakdown.Empty;
        private HarnessTokenBreakdown _partial = HarnessTokenBreakdown.Empty;
        private HarnessTokenBreakdown _estimated = HarnessTokenBreakdown.Empty;
        private decimal _exactCost;
        private decimal _estimatedCost;
        private DateTimeOffset? _firstObservedAt;
        private DateTimeOffset? _lastObservedAt;

        public void Add(
            string? innerHarnessId,
            string sessionId,
            HarnessSourceTier sourceTier,
            HarnessExactness exactness,
            HarnessTokenBreakdown tokens,
            decimal costUsd,
            DateTimeOffset observedAt)
        {
            _eventCount++;
            _sessions.Add(sessionId);
            if (!_strongestSourceTier.HasValue || sourceTier < _strongestSourceTier.Value)
            {
                _strongestSourceTier = sourceTier;
            }

            if (!string.IsNullOrWhiteSpace(innerHarnessId))
            {
                _innerHarnesses.Add(innerHarnessId);
            }

            switch (exactness)
            {
                case HarnessExactness.Exact:
                    _exact = _exact.Add(tokens);
                    _exactCost += costUsd;
                    break;
                case HarnessExactness.Partial:
                    _partial = _partial.Add(tokens);
                    _estimatedCost += costUsd;
                    break;
                default:
                    _estimated = _estimated.Add(tokens);
                    _estimatedCost += costUsd;
                    break;
            }

            if (!_firstObservedAt.HasValue || observedAt < _firstObservedAt.Value)
            {
                _firstObservedAt = observedAt;
            }

            if (!_lastObservedAt.HasValue || observedAt > _lastObservedAt.Value)
            {
                _lastObservedAt = observedAt;
            }
        }

        public HarnessUsageBreakdownRow ToRow()
        {
            var inners = _innerHarnesses.Count == 0
                ? Array.Empty<string>()
                : _innerHarnesses.OrderBy(static x => x, StringComparer.Ordinal).ToArray();

            return new HarnessUsageBreakdownRow(
                HarnessId: harnessId,
                InnerHarnessIds: inners,
                EventCount: _eventCount,
                SessionCount: _sessions.Count,
                ExactTokens: _exact,
                PartialTokens: _partial,
                EstimatedTokens: _estimated,
                ExactCostUsd: _exactCost,
                EstimatedCostUsd: _estimatedCost,
                FirstObservedAt: _firstObservedAt,
                LastObservedAt: _lastObservedAt)
            {
                StrongestSourceTier = _strongestSourceTier
            };
        }
    }

    private sealed class ProviderBucketAccumulator(string billingProviderId)
    {
        private readonly HashSet<string> _sessions = new(StringComparer.OrdinalIgnoreCase);
        private long _eventCount;
        private HarnessTokenBreakdown _exact = HarnessTokenBreakdown.Empty;
        private HarnessTokenBreakdown _partial = HarnessTokenBreakdown.Empty;
        private HarnessTokenBreakdown _estimated = HarnessTokenBreakdown.Empty;
        private decimal _exactCost;
        private decimal _estimatedCost;
        private DateTimeOffset? _firstObservedAt;
        private DateTimeOffset? _lastObservedAt;

        public void Add(
            string scopedSessionKey,
            HarnessExactness exactness,
            HarnessTokenBreakdown tokens,
            decimal costUsd,
            DateTimeOffset observedAt)
        {
            _eventCount++;
            _sessions.Add(scopedSessionKey);

            switch (exactness)
            {
                case HarnessExactness.Exact:
                    _exact = _exact.Add(tokens);
                    _exactCost += costUsd;
                    break;
                case HarnessExactness.Partial:
                    _partial = _partial.Add(tokens);
                    _estimatedCost += costUsd;
                    break;
                default:
                    _estimated = _estimated.Add(tokens);
                    _estimatedCost += costUsd;
                    break;
            }

            if (!_firstObservedAt.HasValue || observedAt < _firstObservedAt.Value)
            {
                _firstObservedAt = observedAt;
            }

            if (!_lastObservedAt.HasValue || observedAt > _lastObservedAt.Value)
            {
                _lastObservedAt = observedAt;
            }
        }

        public BillingProviderUsageBreakdownRow ToRow()
        {
            return new BillingProviderUsageBreakdownRow(
                BillingProviderId: billingProviderId,
                EventCount: _eventCount,
                SessionCount: _sessions.Count,
                ExactTokens: _exact,
                PartialTokens: _partial,
                EstimatedTokens: _estimated,
                ExactCostUsd: _exactCost,
                EstimatedCostUsd: _estimatedCost,
                FirstObservedAt: _firstObservedAt,
                LastObservedAt: _lastObservedAt);
        }
    }
}
