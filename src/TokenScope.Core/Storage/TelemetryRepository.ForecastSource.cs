namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    static partial void SelectEffectiveForecastSource(ref string? usageSql, MeterRange range, bool recent) =>
        usageSql = BuildLegacyForecastRowsSql(range, responses: ActiveCodexUsageLedgerGeneration == 2, recent);

    // An inline record or turn_context does not depend on a subsequent
    // deferred context. A setting matters only if used for the model or tier.
    private static (string Model, string Tier, string Available) ForecastResponseFields(string r, string context)
    {
        var model = BuildCodexResponseModelSql(r, context);
        var tier = BuildCodexResponseServiceTierSql(r, context);
        var direct = $"COALESCE(NULLIF({r}.record_model,''), NULLIF({r}.turn_context_model,''))";
        return (
            $"CASE WHEN {r}.settings_observed_at > $until THEN COALESCE({direct}, NULLIF({context}.model,'')) ELSE {model} END",
            $"CASE WHEN {r}.settings_observed_at > $until THEN NULL ELSE {tier} END",
            $"""
             MAX({r}.observed_at, CASE WHEN $live THEN {r}.inserted_at ELSE '' END,
                 CASE WHEN {direct} IS NULL AND NULLIF({context}.model,'') IS NOT NULL
                      THEN {context}.observed_at ELSE '' END,
                 CASE WHEN {r}.settings_observed_at <= $until AND NULLIF({r}.settings_model,'') IS NOT NULL
                        AND (({direct} IS NULL AND NULLIF({context}.model,'') IS NULL)
                          OR (NULLIF({r}.settings_service_tier,'') IS NOT NULL AND {r}.settings_model={model}))
                      THEN {r}.settings_observed_at ELSE '' END)
             """);
    }

    // The forecast only needs these meter columns. Keep the same Gen1 samples,
    // pair selection, metadata fallbacks and order of the time-index scan.
    // Materialize the one exact pair lookup per sample; flattening the generic
    // usage view repeats that lookup for model, tier, kind and the tier guard.
    // A recent read takes the rows from $from on, in the same order.
    // "awaited" is null for a response that no later evidence can change. It
    // is empty if a clock lies ahead, whatever else is missing, names the turn
    // whose context is, and marks every sample; "+" if only its turn left it uncovered.
    private static string BuildLegacyForecastRowsSql(MeterRange range, bool responses, bool recent)
    {
        // Keep tied timestamps together. The median is only a partition key;
        // both scans still apply the complete eligibility and until predicates.
        var partition = responses || range == MeterRange.All ? "" : $"""
            AND legacy.observed_at {(range == MeterRange.First ? "<" : ">=")} (
                SELECT observed_at FROM token_samples ORDER BY observed_at
                LIMIT 1 OFFSET $middle)
            """;
        string Since(string alias) => recent ? $"AND {alias}.observed_at >= $from" : "";
        var paired = ForecastResponseFields("paired_rl", "paired_rtc");
        var tuple = $"json_array({paired.Model}, {paired.Tier}, paired_rl.session_kind, {paired.Available})";
        var uncovered = !responses ? "" : $"""
            AND NOT EXISTS (
                SELECT 1 FROM codex_response_ledger_sources AS legacy_rs
                WHERE {BuildCodexResponseSourceCoversSql("legacy_rs", "legacy")})
            """;
        // Responses split at the instant $middle along their time index. The
        // unary + leaves that bound, not the cutoff, to end the first scan.
        var slice = range switch
        {
            MeterRange.First => "rl.observed_at < $middle AND +rl.observed_at <= $until",
            MeterRange.Second => "rl.observed_at >= $middle AND rl.observed_at <= $until",
            _ => $"rl.observed_at <= $until {Since("rl")}"
        };
        // The reader itself drops rows and pairs whose clock lies after $until,
        // and has to know that it did. The same goes for a copy of a response
        // that another one replaces: its count still explains a sample.
        var current = ForecastResponseFields("rl", "rtc");
        var native = !responses ? "" : $"""
            SELECT rl.observed_at, rl.session_id, rl.input_tokens AS delta_input_tokens,
                   rl.cached_input_tokens AS delta_cached_input_tokens, rl.output_tokens AS delta_output_tokens,
                   rl.reasoning_output_tokens AS delta_reasoning_output_tokens, rl.total_tokens AS delta_total_tokens,
                   rl.cache_write_input_tokens AS delta_cache_write_input_tokens,
                   {current.Model} AS model, {current.Tier} AS service_tier, rl.session_kind,
                   pair.token_count_observed_at, {current.Available} AS available_at,
                   CASE WHEN rl.settings_observed_at > $until THEN ''
                        WHEN rtc.turn_id IS NULL AND {DeferredModelTurnSql("rl")} IS NOT NULL THEN rl.turn_id END AS awaited,
                   EXISTS (
                       SELECT 1 FROM codex_response_ledger v
                       WHERE v.issuer=rl.issuer AND v.response_id=rl.response_id AND v.ledger_epoch=rl.ledger_epoch
                         AND v.content_fingerprint < rl.content_fingerprint
                         AND v.observed_at <= $until AND (NOT $live OR v.inserted_at <= $until)) AS replaced
            FROM codex_response_ledger rl
            LEFT JOIN codex_response_turn_contexts rtc ON rtc.session_id=rl.session_id
                AND rtc.turn_id={DeferredModelTurnSql("rl")} AND rtc.observed_at <= $until
            LEFT JOIN codex_response_token_pairs pair ON pair.issuer=rl.issuer AND pair.response_id=rl.response_id
                AND pair.session_id=rl.session_id
            WHERE rl.ledger_epoch={CodexResponseLedgerEpoch} AND {slice}
            """;
        // Uncovered samples follow every response, so they stay with the
        // second range.
        if (responses && range == MeterRange.First) return native;
        var reason = !responses ? "'-'" : """
            CASE WHEN EXISTS (
                SELECT 1 FROM codex_response_ledger_sources AS timed
                WHERE timed.session_id=a.session_id AND timed.records_seen > 0
                  AND timed.first_record_at <= a.observed_at) THEN '+' ELSE '-' END
            """;
        return $"""
        WITH forecast_legacy AS MATERIALIZED (
            SELECT legacy.provider, legacy.session_id, legacy.observed_at, legacy.delta_input_tokens,
                   legacy.delta_cached_input_tokens, legacy.delta_output_tokens,
                   legacy.delta_reasoning_output_tokens, legacy.delta_total_tokens,
                   legacy.delta_cache_write_input_tokens,
                   {BuildPairedResponseSql("legacy", "forecast_tuple", tuple)} AS pair
            FROM token_samples AS legacy
            WHERE legacy.provider = 'codex'
              AND legacy.quality_epoch = {CurrentQualityEpoch}
              AND {BuildCanonicalExactTokenEligibilitySql("legacy")}
              AND legacy.observed_at <= $until {Since("legacy")}
              {partition}
              {uncovered}
        )
        {native}
        {(responses ? "UNION ALL" : "")}
        SELECT a.observed_at, a.session_id, a.delta_input_tokens, a.delta_cached_input_tokens,
               a.delta_output_tokens, a.delta_reasoning_output_tokens, a.delta_total_tokens,
               a.delta_cache_write_input_tokens,
               COALESCE(json_extract(a.pair, '$[0]'), {BuildLegacySampleModelSql("a")}) AS model,
               CASE WHEN json_extract(a.pair, '$[2]') IS NOT NULL THEN json_extract(a.pair, '$[1]')
                    ELSE {BuildLegacySampleTierSql("a", BuildLegacySampleModelSql("a"))} END AS service_tier,
               COALESCE(json_extract(a.pair, '$[2]'), s.session_kind) AS session_kind,
               a.observed_at AS token_count_observed_at,
               COALESCE(json_extract(a.pair, '$[3]'), s.started_at) AS available_at,
               {reason} AS awaited, 0 AS replaced
        FROM forecast_legacy a
        LEFT JOIN sessions s ON a.pair IS NULL AND s.provider=a.provider AND s.session_id=a.session_id
            AND s.quality_epoch={CurrentQualityEpoch} AND (s.started_at IS NULL OR s.started_at <= $until)
        """;
    }
}
