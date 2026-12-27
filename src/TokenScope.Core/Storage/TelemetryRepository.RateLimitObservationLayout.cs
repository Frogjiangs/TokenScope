namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // Keep a real table: WS-B checks sqlite_master.type='table'. The first 34
    // columns are the v0.2 read contract. VIRTUAL columns decode the packed row
    // using built-in SQLite functions, including from an unmodified WS-B reader.
    private const string CodexRateLimitPackedTableSql =
        """
        CREATE TABLE IF NOT EXISTS codex_rate_limit_observations (
            source_event_key TEXT AS (CASE typeof(_event_key) WHEN 'blob' THEN hex(_event_key) ELSE _event_key END) VIRTUAL NOT NULL,
            equivalence_key TEXT AS (CASE typeof(_equiv_key) WHEN 'blob' THEN hex(_equiv_key) ELSE _equiv_key END) VIRTUAL NOT NULL,
            source TEXT AS (CASE _source WHEN 0 THEN 'codex_jsonl' WHEN 1 THEN 'codex_app_server' ELSE _source END) VIRTUAL NOT NULL,
            thread_id TEXT,
            page_id TEXT,
            origin_thread_id TEXT AS (CASE _origin WHEN 0 THEN thread_id ELSE _origin END) VIRTUAL,
            event_ordinal INTEGER,
            line_number INTEGER,
            line_offset INTEGER,
            collection_item TEXT,
            first_event_key TEXT AS (CASE typeof(_first_key) WHEN 'blob' THEN hex(_first_key) ELSE _first_key END) VIRTUAL,
            first_scan_file_id INTEGER,
            observed_at TEXT AS (strftime('%Y-%m-%dT%H:%M:%fZ', _observed_ms / 1000.0, 'unixepoch')) VIRTUAL NOT NULL,
            observed_at_raw TEXT AS (COALESCE(_raw_time, observed_at)) VIRTUAL NOT NULL,
            fetched_at TEXT AS (strftime('%Y-%m-%dT%H:%M:%fZ', _fetched_ms / 1000.0, 'unixepoch')) VIRTUAL,
            ingested_at TEXT AS (strftime('%Y-%m-%dT%H:%M:%fZ', _ingested_ms / 1000.0, 'unixepoch')) VIRTUAL NOT NULL,
            limit_id TEXT AS (CASE _limit WHEN 0 THEN 'codex' WHEN 1 THEN 'base_model_inference' WHEN 2 THEN 'premium' ELSE _limit END) VIRTUAL,
            limit_name TEXT,
            plan_type TEXT AS (CASE _plan WHEN 0 THEN 'pro' ELSE _plan END) VIRTUAL,
            primary_used_percent REAL,
            primary_window_minutes INTEGER,
            primary_resets_at_unix INTEGER,
            secondary_used_percent REAL,
            secondary_window_minutes INTEGER,
            secondary_resets_at_unix INTEGER,
            credits_balance_text TEXT,
            credits_balance_e10 INTEGER,
            credits_has_credits INTEGER,
            credits_unlimited INTEGER,
            rate_limit_reached_type TEXT,
            spend_control_reached_json TEXT,
            individual_limit_json TEXT,
            extra_json TEXT,
            parse_warnings TEXT,
            _event_key BLOB NOT NULL,
            _equiv_key BLOB NOT NULL,
            _source BLOB NOT NULL,
            _origin BLOB,
            _first_key BLOB,
            _observed_ms INTEGER NOT NULL,
            _raw_time TEXT,
            _fetched_ms INTEGER,
            _ingested_ms INTEGER NOT NULL,
            _limit BLOB,
            _plan BLOB
        );
        """;

    // Rowid keeps chronological appends densely packed. Index the decoded key
    // so WS-B can keep its existing JOIN ... USING (source_event_key) and ORDER BY.
    private const string CodexRateLimitPackedIndexSql =
        """
        CREATE UNIQUE INDEX IF NOT EXISTS ix_crlo_source_event_key
            ON codex_rate_limit_observations(source_event_key);
        CREATE INDEX IF NOT EXISTS ix_crlo_observed_ms
            ON codex_rate_limit_observations(_observed_ms);
        """;

    private const string CodexRateLimitPackedColumns =
        """
        _event_key, _equiv_key, _source, thread_id, page_id, _origin,
        event_ordinal, line_number, line_offset, collection_item, _first_key, first_scan_file_id,
        _observed_ms, _raw_time, _fetched_ms, _ingested_ms, _limit, limit_name, _plan,
        primary_used_percent, primary_window_minutes, primary_resets_at_unix,
        secondary_used_percent, secondary_window_minutes, secondary_resets_at_unix,
        credits_balance_text, credits_balance_e10, credits_has_credits, credits_unlimited,
        rate_limit_reached_type, spend_control_reached_json, individual_limit_json,
        extra_json, parse_warnings
        """;

    // Encode only when the original can be reproduced exactly. BLOB affinity
    // leaves literal strings as TEXT and the dictionary tags as INTEGER.
    private const string CodexRateLimitPackedValues =
        """
        CASE WHEN length($source_event_key)=32 AND hex(unhex($source_event_key))=$source_event_key
             THEN unhex($source_event_key) ELSE $source_event_key END,
        CASE WHEN length($equivalence_key)=32 AND hex(unhex($equivalence_key))=$equivalence_key
             THEN unhex($equivalence_key) ELSE $equivalence_key END,
        CASE $source WHEN 'codex_jsonl' THEN 0 WHEN 'codex_app_server' THEN 1 ELSE $source END,
        $thread_id, $page_id, CASE WHEN $origin_thread_id=$thread_id THEN 0 ELSE $origin_thread_id END,
        $event_ordinal, $line_number, $line_offset, $collection_item,
        CASE WHEN length($first_event_key)=64 AND hex(unhex($first_event_key))=$first_event_key
             THEN unhex($first_event_key) ELSE $first_event_key END,
        $first_scan_file_id,
        CAST(ROUND(unixepoch($observed_at, 'subsec') * 1000) AS INTEGER),
        NULLIF($observed_at_raw, $observed_at),
        CAST(ROUND(unixepoch($fetched_at, 'subsec') * 1000) AS INTEGER),
        CAST(ROUND(unixepoch($ingested_at, 'subsec') * 1000) AS INTEGER),
        CASE $limit_id WHEN 'codex' THEN 0 WHEN 'base_model_inference' THEN 1 WHEN 'premium' THEN 2 ELSE $limit_id END,
        $limit_name, CASE $plan_type WHEN 'pro' THEN 0 ELSE $plan_type END,
        $primary_used_percent, $primary_window_minutes, $primary_resets_at_unix,
        $secondary_used_percent, $secondary_window_minutes, $secondary_resets_at_unix,
        $credits_balance_text, $credits_balance_e10, $credits_has_credits, $credits_unlimited,
        $rate_limit_reached_type, $spend_control_reached_json, $individual_limit_json,
        $extra_json, $parse_warnings
        """;
}
