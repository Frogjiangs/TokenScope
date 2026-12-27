using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public const int MaximumUsageReportWindowDays = 3_660;
    public const int MaximumUsageReportDimensions = 100;
    public const int MaximumUsageReportRows = 10_000;

    public Task<UsageReportSnapshot> GetUsageReportAsync(
        UsageReportQuery query,
        CancellationToken cancellationToken = default) =>
        GetUsageReportAtAsync(query, DateTimeOffset.UtcNow, cancellationToken);

    internal async Task<UsageReportSnapshot> GetUsageReportAtAsync(
        UsageReportQuery query,
        DateTimeOffset generatedAt,
        CancellationToken cancellationToken = default)
    {
        var windowEnd = query.WindowEnd <= query.WindowStart
            ? generatedAt
            : query.WindowEnd;
        var earliestStart = windowEnd.AddDays(-MaximumUsageReportWindowDays);
        var windowStart = query.WindowStart < earliestStart
            ? earliestStart
            : query.WindowStart;
        if (windowStart >= windowEnd)
        {
            windowStart = windowEnd.AddSeconds(-1);
        }

        var period = NormalizeUsageReportPeriod(query.Period);
        var groupBy = NormalizeAdvancedAnalyticsDimension(query.GroupBy);
        var dimensionLimit = groupBy == "none"
            ? 1
            : Math.Clamp(query.DimensionLimit, 1, MaximumUsageReportDimensions);
        var rowLimit = Math.Clamp(query.RowLimit, 1, MaximumUsageReportRows);
        var timeZoneOffsetMinutes = Math.Clamp(
            query.TimeZoneOffsetMinutes,
            -14 * 60,
            14 * 60);
        var filter = NormalizeAdvancedAnalyticsFilter(query.Filter);
        var dimension = groupBy == "session"
            ? new AdvancedAnalyticsDimension("task_id", "task_label")
            : GetAdvancedAnalyticsDimension(groupBy);
        var needsToolAttribution =
            groupBy == "tool"
            || !string.IsNullOrWhiteSpace(filter.Tool);
        var toolAttributionExpression = needsToolAttribution
            ? """
              (
                  SELECT tool_events.event_key
                  FROM tool_events
                  WHERE tool_events.provider = samples.provider
                    AND tool_events.session_id = samples.session_id
                    AND tool_events.quality_epoch = $quality_epoch
                    AND tool_events.observed_at <= samples.observed_at
                    AND julianday(tool_events.observed_at)
                        >= julianday(samples.observed_at)
                            - (15.0 / 1440.0)
                  ORDER BY
                      tool_events.observed_at DESC,
                      tool_events.event_key DESC
                  LIMIT 1
              )
              """
            : "NULL";
        var zone = query.TimeZone is null ? null : AnalyticsCalendar.Resolve(query.TimeZone);
        var periodExpression = period switch
        {
            _ when zone is not null && period != "total" => "tokenscope_period_start(samples.observed_at)",
            "week" =>
                """
                strftime(
                    '%Y-%m-%dT%H:%M:%SZ',
                    observed_at,
                    $timezone_offset,
                    printf(
                        '-%d days',
                        (
                            CAST(
                                strftime(
                                    '%w',
                                    observed_at,
                                    $timezone_offset)
                                AS INTEGER)
                            + 6)
                            % 7),
                    'start of day',
                    $timezone_offset_inverse)
                """,
            "month" =>
                """
                strftime(
                    '%Y-%m-%dT%H:%M:%SZ',
                    observed_at,
                    $timezone_offset,
                    'start of month',
                    $timezone_offset_inverse)
                """,
            "total" => "$window_start",
            _ =>
                """
                strftime(
                    '%Y-%m-%dT%H:%M:%SZ',
                    observed_at,
                    $timezone_offset,
                    'start of day',
                    $timezone_offset_inverse)
                """
        };
        var windowSamplesCte = needsToolAttribution
            ? $"""
              window_samples AS MATERIALIZED (
                  SELECT
                      samples.provider,
                      samples.session_id,
                      LOWER(samples.session_id) AS session_key,
                      samples.observed_at,
                      {periodExpression} AS period_start,
                      samples.delta_input_tokens,
                      samples.delta_cached_input_tokens,
                      samples.delta_cache_write_input_tokens,
                      samples.delta_output_tokens,
                      samples.delta_reasoning_output_tokens,
                      samples.delta_total_tokens,
                      samples.model,
                      samples.credit_version,
                      samples.credit_estimate,
                      1 AS sample_count
                  FROM priced_samples AS samples
              )
              """
            : $"""
              window_samples AS MATERIALIZED (
                  SELECT
                      samples.provider,
                      samples.session_id,
                      LOWER(samples.session_id) AS session_key,
                      MIN(samples.observed_at) AS observed_at,
                      {periodExpression} AS period_start,
                      SUM(samples.delta_input_tokens) AS delta_input_tokens,
                      SUM(samples.delta_cached_input_tokens)
                          AS delta_cached_input_tokens,
                      SUM(samples.delta_cache_write_input_tokens)
                          AS delta_cache_write_input_tokens,
                      SUM(samples.delta_output_tokens) AS delta_output_tokens,
                      SUM(samples.delta_reasoning_output_tokens)
                          AS delta_reasoning_output_tokens,
                      SUM(samples.delta_total_tokens) AS delta_total_tokens,
                      samples.model,
                      samples.credit_version,
                      SUM(samples.credit_estimate) AS credit_estimate,
                      COUNT(*) AS sample_count
                  FROM priced_samples AS samples
                  GROUP BY
                      samples.provider,
                      samples.session_id,
                      LOWER(samples.session_id),
                      period_start,
                      samples.model,
                      samples.credit_version,
                      samples.credit_estimate IS NULL
              )
              """;

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        var useDerivedReadModel = await EnsureDerivedReadModelsReadyAsync(
            connection,
            cancellationToken);
        await using var derivedReadSnapshot =
            await TryOpenDerivedReadSnapshotAsync(
                connection,
                useDerivedReadModel,
                cancellationToken);
        useDerivedReadModel = derivedReadSnapshot is not null;
        RegisterProjectIdentityFunctions(connection);
        RegisterCreditRateFunctions(connection);
        if (zone is not null && period != "total")
            connection.CreateFunction<string, string>("tokenscope_period_start", value =>
                AnalyticsCalendar.Start(DateTimeOffset.Parse(value, CultureInfo.InvariantCulture),
                    zone, period).UtcDateTime.ToString("O"), isDeterministic: true);
        string ProjectField(string derivedColumn, string legacyFunction) =>
            useDerivedReadModel
                ? derivedColumn
                : legacyFunction + "(project_path, project_name, task_id)";
        await using var command = connection.CreateCommand();
        command.CommandText =
            $$"""
            WITH RECURSIVE
            {{BuildTaskBundleCtesSql(useDerivedReadModel)}},
            session_dimension_base AS MATERIALIZED (
                SELECT
                    members.provider,
                    members.session_id,
                    members.session_key,
                    task_members.task_id,
                    task_members.task_key,
                    task_roots.task_title,
                    task_roots.task_started_at,
                    task_roots.task_visibility,
                    task_members.unresolved_parent,
                    task_members.is_auxiliary,
                    members.coverage,
                    members.session_kind,
                    members.agent_nickname,
                    members.agent_role,
                    members.agent_path,
                    COALESCE(
                        task_roots.task_project_path,
                        members.project_path) AS project_path,
                    COALESCE(
                        task_roots.task_project_name,
                        members.project_name) AS project_name,
                    task_roots.task_project_id,
                    task_roots.repository_id AS derived_repository_id,
                    task_roots.worktree_id AS derived_worktree_id,
                    task_roots.canonical_project_name
                        AS derived_canonical_project_name,
                    task_roots.repository_display_name
                        AS derived_repository_display_name,
                    task_roots.worktree_display_name
                        AS derived_worktree_display_name,
                    task_roots.project_observed_path
                        AS derived_project_observed_path,
                    task_roots.project_source AS derived_project_source,
                    task_roots.project_confidence AS derived_project_confidence
                FROM task_members
                INNER JOIN eligible_task_sessions AS members
                    ON members.provider = task_members.provider
                   AND members.session_key
                       = task_members.member_session_key
                INNER JOIN task_roots
                    ON task_roots.provider = task_members.provider
                   AND task_roots.task_key = task_members.task_key
            ),
            session_dimension_projected AS MATERIALIZED (
                SELECT
                    session_dimension_base.*,
                    {{ProjectField("task_project_id", "tokenscope_project_id")}}
                        AS raw_project_key,
                    {{ProjectField("derived_repository_id", "tokenscope_repository_id")}}
                        AS repository_key,
                    {{ProjectField("derived_worktree_id", "tokenscope_worktree_id")}}
                        AS worktree_key,
                    {{ProjectField("derived_canonical_project_name", "tokenscope_project_display_name")}}
                        AS canonical_project_label,
                    {{ProjectField("derived_repository_display_name", "tokenscope_repository_display_name")}}
                        AS repository_display_name,
                    {{ProjectField("derived_worktree_display_name", "tokenscope_worktree_display_name")}}
                        AS worktree_display_name,
                    {{ProjectField("derived_project_observed_path", "tokenscope_project_observed_path")}}
                        AS project_observed_path,
                    {{ProjectField("derived_project_source", "tokenscope_project_source")}}
                        AS raw_project_source,
                    {{ProjectField("derived_project_confidence", "tokenscope_project_confidence")}}
                        AS project_confidence
                FROM session_dimension_base
            ),
            session_dimensions AS MATERIALIZED (
                SELECT
                    session_dimension_projected.*,
                    CASE
                        WHEN raw_project_source = 'unknown'
                             AND NOT EXISTS (
                                SELECT 1
                                FROM project_aliases AS raw_project_alias
                                WHERE raw_project_alias.project_id =
                                    session_dimension_projected.raw_project_key
                             )
                            THEN 'unknown:all'
                        ELSE raw_project_key
                    END AS project_key,
                    CASE
                        WHEN raw_project_source = 'unknown'
                            THEN 'unknown'
                        ELSE raw_project_source
                    END AS project_source
                FROM session_dimension_projected
            ),
            -- Resolve both price and version while individual timestamps and
            -- execution tiers still exist. A session can span several cards.
            priced_samples AS MATERIALIZED (
                SELECT samples.provider, samples.session_id, samples.observed_at,
                    samples.model, samples.delta_input_tokens, samples.delta_cached_input_tokens,
                    samples.delta_cache_write_input_tokens, samples.delta_output_tokens,
                    samples.delta_reasoning_output_tokens, samples.delta_total_tokens,
                    tokenscope_credit_version(samples.model, samples.service_tier, samples.observed_at)
                        AS credit_version,
                    tokenscope_credit_estimate(samples.model, samples.service_tier, samples.observed_at,
                        samples.delta_input_tokens, samples.delta_cached_input_tokens, samples.delta_output_tokens)
                        AS credit_estimate
                FROM ({{BuildCodexUsageRowsSql("$window_start", "$window_end")}}) AS samples
                WHERE samples.delta_total_tokens IS NOT NULL
            ),
            {{windowSamplesCte}},
            base_samples AS MATERIALIZED (
                SELECT
                    samples.provider,
                    samples.session_id,
                    COALESCE(
                        dimensions.task_id,
                        samples.session_id) AS task_id,
                    COALESCE(
                        dimensions.task_title,
                        '未命名任务 · '
                            || COALESCE(
                                NULLIF(TRIM(dimensions.canonical_project_label), ''),
                                '未归属项目')
                            || CASE
                                WHEN dimensions.task_started_at IS NOT NULL
                                    THEN ' · ' || strftime(
                                        '%m-%d %H:%M',
                                        dimensions.task_started_at)
                                ELSE ''
                            END) AS task_label,
                    -- Exact samples without a task dimension are preserved,
                    -- but must not inflate the user-facing task count.
                    COALESCE(
                        dimensions.task_visibility,
                        'technical_unresolved') AS task_visibility,
                    COALESCE(dimensions.unresolved_parent, 1)
                        AS unresolved_parent,
                    COALESCE(dimensions.is_auxiliary, 0) AS is_auxiliary,
                    CASE
                        WHEN COALESCE(dimensions.unresolved_parent, 1) = 1
                            THEN 'unresolved'
                        WHEN COALESCE(dimensions.is_auxiliary, 0) = 1
                            THEN 'family'
                        ELSE 'direct'
                    END AS exact_token_attribution,
                    samples.observed_at,
                    samples.period_start,
                    samples.delta_input_tokens,
                    samples.delta_cached_input_tokens,
                    samples.delta_cache_write_input_tokens,
                    samples.delta_output_tokens,
                    samples.delta_reasoning_output_tokens,
                    samples.delta_total_tokens,
                    samples.sample_count,
                    samples.credit_estimate,
                    samples.credit_version,
                    COALESCE(dimensions.coverage, 'unindexed_session')
                        AS source_coverage,
                    -- The model that served each response (per-response
                    -- ledger, or the legacy model event in force), never the
                    -- session's current model (C-03).
                    COALESCE(samples.model, '(unattributed-model)') AS model_key,
                    COALESCE(samples.model, 'Unattributed model') AS model_label,
                    COALESCE(
                        dimensions.project_key,
                        'unknown:all') AS project_key,
                    dimensions.repository_key,
                    dimensions.worktree_key,
                    COALESCE(
                        dimensions.canonical_project_label,
                        '未归属项目') AS canonical_project_label,
                    dimensions.repository_display_name,
                    dimensions.worktree_display_name,
                    dimensions.project_observed_path,
                    COALESCE(
                        dimensions.project_source,
                        'unknown') AS project_source,
                    COALESCE(
                        dimensions.project_confidence,
                        'unknown') AS project_confidence,
                    'agent:' || LOWER(samples.session_id) AS agent_key,
                    COALESCE(
                        NULLIF(TRIM(dimensions.agent_nickname), ''),
                        NULLIF(TRIM(dimensions.agent_role), ''),
                        NULLIF(TRIM(dimensions.agent_path), ''),
                        CASE
                            WHEN COALESCE(
                                    dimensions.session_kind,
                                    'root') = 'root'
                                THEN 'Root · ' || samples.session_id
                            ELSE samples.session_id
                        END) AS agent_label,
                    {{toolAttributionExpression}}
                        AS attributed_tool_event_key
                FROM window_samples AS samples
                LEFT JOIN session_dimensions AS dimensions
                    ON dimensions.provider = samples.provider
                   AND dimensions.session_key = samples.session_key
            ),
            enriched_samples AS MATERIALIZED (
                SELECT
                    base_samples.*,
                    COALESCE(
                        project_alias.display_alias,
                        worktree_alias.display_alias,
                        repository_alias.display_alias,
                        base_samples.canonical_project_label)
                        AS project_label,
                    COALESCE(
                        project_alias.display_alias,
                        worktree_alias.display_alias,
                        repository_alias.display_alias)
                        AS project_display_alias,
                    worktree_alias.display_alias AS worktree_display_alias,
                    repository_alias.display_alias AS repository_display_alias,
                    CASE
                        WHEN attributed_tool.event_key IS NULL
                            THEN '(unattributed-tool)'
                        WHEN TRIM(COALESCE(attributed_tool.tool_namespace, '')) <> ''
                            THEN LOWER(TRIM(attributed_tool.tool_namespace))
                                || ':' || LOWER(TRIM(attributed_tool.tool_name))
                        ELSE LOWER(TRIM(attributed_tool.tool_name))
                    END AS tool_key,
                    CASE
                        WHEN attributed_tool.event_key IS NULL
                            THEN 'Unattributed tool'
                        WHEN TRIM(COALESCE(attributed_tool.tool_namespace, '')) <> ''
                            THEN TRIM(attributed_tool.tool_namespace)
                                || ':' || TRIM(attributed_tool.tool_name)
                        ELSE TRIM(attributed_tool.tool_name)
                    END AS tool_label
                FROM base_samples
                LEFT JOIN project_aliases AS project_alias
                    ON project_alias.project_id = base_samples.project_key
                LEFT JOIN project_aliases AS worktree_alias
                    ON worktree_alias.project_id = base_samples.worktree_key
                LEFT JOIN project_aliases AS repository_alias
                    ON repository_alias.project_id = base_samples.repository_key
                LEFT JOIN tool_events AS attributed_tool
                    ON attributed_tool.event_key =
                        base_samples.attributed_tool_event_key
            ),
            filtered_samples AS MATERIALIZED (
                SELECT
                    enriched_samples.*,
                    {{dimension.KeyExpression}} AS dimension_key,
                    {{dimension.LabelExpression}} AS dimension_label,
                    enriched_samples.period_start
                FROM enriched_samples
                WHERE ($session_id IS NULL
                        OR LOWER(session_id) = LOWER($session_id)
                        OR LOWER(task_id) = LOWER($session_id))
                  AND ($project_id IS NULL
                        OR LOWER(project_key) = LOWER($project_id)
                        OR LOWER(worktree_key) = LOWER($project_id)
                        OR LOWER(repository_key) = LOWER($project_id))
                  AND ($model IS NULL
                        OR LOWER(model_key) = LOWER($model))
                  AND ($tool IS NULL
                        OR LOWER(tool_key) = LOWER($tool)
                        OR LOWER(tool_label) = LOWER($tool))
                  AND ($agent IS NULL
                        OR LOWER(agent_key) = LOWER($agent)
                        OR LOWER(agent_label) = LOWER($agent))
            ),
            ranked_dimensions AS (
                SELECT
                    dimension_key,
                    ROW_NUMBER() OVER (
                        ORDER BY
                            SUM(delta_total_tokens) DESC,
                            dimension_key
                    ) AS dimension_rank
                FROM filtered_samples
                GROUP BY dimension_key
            ),
            grouped AS (
                SELECT
                    period_start,
                    dimension_key,
                    MAX(dimension_label) AS dimension_label,
                    MAX(project_observed_path) AS project_observed_path,
                    MAX(project_source) AS project_source,
                    MAX(project_confidence) AS project_confidence,
                    MAX(canonical_project_label) AS canonical_project_label,
                    MAX(repository_key) AS repository_key,
                    MAX(repository_display_name) AS repository_display_name,
                    MAX(worktree_key) AS worktree_key,
                    MAX(worktree_display_name) AS worktree_display_name,
                    MAX(project_display_alias) AS project_display_alias,
                    MAX(worktree_display_alias) AS worktree_display_alias,
                    MAX(repository_display_alias) AS repository_display_alias,
                    SUM(delta_input_tokens) AS input_tokens,
                    SUM(delta_cached_input_tokens) AS cached_input_tokens,
                    SUM(delta_cache_write_input_tokens) AS cache_write_input_tokens,
                    SUM(delta_output_tokens) AS output_tokens,
                    SUM(delta_reasoning_output_tokens) AS reasoning_output_tokens,
                    SUM(delta_total_tokens) AS total_tokens,
                    SUM(sample_count) AS sample_count,
                    COUNT(
                        DISTINCT CASE
                            WHEN task_visibility LIKE 'user%' THEN task_id
                            ELSE NULL
                        END) AS session_count,
                    GROUP_CONCAT(DISTINCT source_coverage) AS source_coverages,
                    SUM(COALESCE(credit_estimate, 0)) AS credit_amount,
                    GROUP_CONCAT(DISTINCT CASE WHEN credit_estimate IS NOT NULL
                        THEN credit_version END) AS credit_versions,
                    SUM(
                        CASE
                            WHEN credit_estimate IS NOT NULL
                                THEN delta_total_tokens
                            ELSE 0
                        END) AS credit_priced_tokens,
                    SUM(
                        CASE
                            WHEN credit_estimate IS NULL
                                THEN delta_total_tokens
                            ELSE 0
                        END) AS credit_unpriced_tokens,
                    COUNT(
                        DISTINCT CASE
                            WHEN task_visibility NOT LIKE 'user%' THEN task_id
                            ELSE NULL
                        END) AS technical_task_count,
                    COUNT(
                        DISTINCT CASE
                            WHEN is_auxiliary = 1 THEN session_id
                            ELSE NULL
                        END) AS auxiliary_session_count,
                    SUM(
                        CASE
                            WHEN exact_token_attribution = 'direct'
                                THEN delta_total_tokens
                            ELSE 0
                        END) AS direct_exact_tokens,
                    SUM(
                        CASE
                            WHEN exact_token_attribution = 'family'
                                THEN delta_total_tokens
                            ELSE 0
                        END) AS family_exact_tokens,
                    0 AS inherited_exact_tokens,
                    SUM(
                        CASE
                            WHEN exact_token_attribution = 'unresolved'
                                THEN delta_total_tokens
                            ELSE 0
                        END) AS unresolved_exact_tokens
                FROM filtered_samples
                GROUP BY period_start, dimension_key
            ),
            overall AS (
                SELECT
                    COALESCE(SUM(delta_input_tokens), 0) AS input_tokens,
                    COALESCE(SUM(delta_cached_input_tokens), 0) AS cached_input_tokens,
                    COALESCE(SUM(delta_cache_write_input_tokens), 0)
                        AS cache_write_input_tokens,
                    COALESCE(SUM(delta_output_tokens), 0) AS output_tokens,
                    COALESCE(SUM(delta_reasoning_output_tokens), 0)
                        AS reasoning_output_tokens,
                    COALESCE(SUM(delta_total_tokens), 0) AS total_tokens,
                    COALESCE(SUM(sample_count), 0) AS sample_count,
                    COUNT(
                        DISTINCT CASE
                            WHEN task_visibility LIKE 'user%' THEN task_id
                            ELSE NULL
                        END) AS session_count,
                    COUNT(DISTINCT dimension_key) AS dimension_count,
                    COALESCE(SUM(COALESCE(credit_estimate, 0)), 0)
                        AS credit_amount,
                    GROUP_CONCAT(DISTINCT CASE WHEN credit_estimate IS NOT NULL
                        THEN credit_version END) AS credit_versions,
                    COALESCE(
                        SUM(
                            CASE
                                WHEN credit_estimate IS NOT NULL
                                    THEN delta_total_tokens
                                ELSE 0
                            END),
                        0) AS credit_priced_tokens,
                    COALESCE(
                        SUM(
                            CASE
                                WHEN credit_estimate IS NULL
                                    THEN delta_total_tokens
                                ELSE 0
                            END),
                        0) AS credit_unpriced_tokens,
                    COUNT(
                        DISTINCT CASE
                            WHEN task_visibility NOT LIKE 'user%' THEN task_id
                            ELSE NULL
                        END) AS technical_task_count,
                    COUNT(
                        DISTINCT CASE
                            WHEN is_auxiliary = 1 THEN session_id
                            ELSE NULL
                        END) AS auxiliary_session_count,
                    COALESCE(
                        SUM(
                            CASE
                                WHEN exact_token_attribution = 'direct'
                                    THEN delta_total_tokens
                                ELSE 0
                            END),
                        0) AS direct_exact_tokens,
                    COALESCE(
                        SUM(
                            CASE
                                WHEN exact_token_attribution = 'family'
                                    THEN delta_total_tokens
                                ELSE 0
                            END),
                        0) AS family_exact_tokens,
                    0 AS inherited_exact_tokens,
                    COALESCE(
                        SUM(
                            CASE
                                WHEN exact_token_attribution = 'unresolved'
                                    THEN delta_total_tokens
                                ELSE 0
                            END),
                        0) AS unresolved_exact_tokens
                FROM filtered_samples
            )
            SELECT
                grouped.period_start,
                grouped.dimension_key,
                grouped.dimension_label,
                grouped.input_tokens,
                grouped.cached_input_tokens,
                grouped.cache_write_input_tokens,
                grouped.output_tokens,
                grouped.reasoning_output_tokens,
                grouped.total_tokens,
                grouped.sample_count,
                grouped.session_count,
                grouped.source_coverages,
                overall.input_tokens,
                overall.cached_input_tokens,
                overall.cache_write_input_tokens,
                overall.output_tokens,
                overall.reasoning_output_tokens,
                overall.total_tokens,
                overall.sample_count,
                overall.session_count,
                overall.dimension_count,
                grouped.project_observed_path,
                grouped.project_source,
                grouped.project_confidence,
                grouped.canonical_project_label,
                grouped.repository_key,
                grouped.repository_display_name,
                grouped.project_display_alias,
                grouped.worktree_display_alias,
                grouped.repository_display_alias,
                grouped.worktree_key,
                grouped.worktree_display_name,
                grouped.credit_amount,
                grouped.credit_priced_tokens,
                grouped.credit_unpriced_tokens,
                grouped.technical_task_count,
                grouped.auxiliary_session_count,
                overall.credit_amount,
                overall.credit_priced_tokens,
                overall.credit_unpriced_tokens,
                overall.technical_task_count,
                overall.auxiliary_session_count,
                grouped.direct_exact_tokens,
                grouped.family_exact_tokens,
                grouped.inherited_exact_tokens,
                grouped.unresolved_exact_tokens,
                overall.direct_exact_tokens,
                overall.family_exact_tokens,
                overall.inherited_exact_tokens,
                overall.unresolved_exact_tokens,
                grouped.credit_versions,
                overall.credit_versions
            FROM grouped
            INNER JOIN ranked_dimensions
                ON ranked_dimensions.dimension_key = grouped.dimension_key
            CROSS JOIN overall
            WHERE ranked_dimensions.dimension_rank <= $dimension_limit
            ORDER BY
                grouped.period_start,
                ranked_dimensions.dimension_rank,
                grouped.dimension_key
            LIMIT $row_limit_plus_one;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$window_start", windowStart.UtcDateTime.ToString("O"));
        AddParameter(command, "$window_end", windowEnd.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$timezone_offset",
            FormatSqliteOffsetModifier(timeZoneOffsetMinutes));
        AddParameter(
            command,
            "$timezone_offset_inverse",
            FormatSqliteOffsetModifier(-timeZoneOffsetMinutes));
        AddParameter(command, "$dimension_limit", dimensionLimit);
        AddParameter(command, "$row_limit_plus_one", checked(rowLimit + 1));
        AddParameter(command, "$session_id", filter.SessionId);
        AddParameter(command, "$project_id", filter.ProjectId);
        AddParameter(command, "$model", filter.Model);
        AddParameter(command, "$tool", filter.Tool);
        AddParameter(command, "$agent", filter.Agent);

        var rows = new List<UsageReportRow>(Math.Min(rowLimit + 1, 1024));
        UsageReportTotals totals = EmptyUsageReportTotals();
        var totalDimensionCount = 0L;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var periodStart = DateTimeOffset.Parse(
                reader.GetString(0),
                CultureInfo.InvariantCulture);
            var sourceCoverages = SplitAdvancedCoverageStates(
                reader.IsDBNull(11) ? null : reader.GetString(11));
            var rowPricedTokens = reader.GetInt64(33);
            var rowUnpricedTokens = reader.GetInt64(34);
            var rowCostSource = GetCreditCostSource(
                rowPricedTokens,
                rowUnpricedTokens,
                reader.IsDBNull(50) ? null : reader.GetString(50));
            var row = new UsageReportRow(
                periodStart,
                CalculateUsageReportPeriodEnd(
                    periodStart,
                    period,
                    windowEnd,
                    timeZoneOffsetMinutes, zone),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetInt64(9),
                ReadAdvancedBoundedInt32(reader.GetInt64(10)),
                JoinAdvancedCoverageStates(sourceCoverages),
                CostAmount: rowPricedTokens > 0
                    ? reader.GetInt64(32) / CreditScale
                    : null,
                CostCurrency: "CREDITS",
                CostSource: rowCostSource,
                ProvenanceGrade.LocalExact)
            {
                CreditPricedTokens = rowPricedTokens,
                CreditUnpricedTokens = rowUnpricedTokens,
                TechnicalTaskCount =
                    ReadAdvancedBoundedInt32(reader.GetInt64(35)),
                AuxiliarySessionCount =
                    ReadAdvancedBoundedInt32(reader.GetInt64(36)),
                ExactTokenAttribution = new ExactTokenAttribution(
                    reader.GetInt64(42),
                    reader.GetInt64(43),
                    reader.GetInt64(44),
                    reader.GetInt64(45))
            };
            if (groupBy == "project")
            {
                var projectSource = reader.IsDBNull(22)
                    ? ProjectIdentityResolver.UnknownSource
                    : reader.GetString(22);
                row = row with
                {
                    Project = new ProjectIdentity(
                        row.DimensionKey,
                        row.DimensionLabel,
                        reader.IsDBNull(21) ? null : reader.GetString(21),
                        projectSource,
                        reader.IsDBNull(23)
                            ? ProjectIdentityResolver.UnknownConfidence
                            : reader.GetString(23))
                    {
                        CanonicalDisplayName =
                            reader.IsDBNull(24) ? row.DimensionLabel : reader.GetString(24),
                        RepositoryId =
                            reader.IsDBNull(25) ? null : reader.GetString(25),
                        RepositoryDisplayName =
                            reader.IsDBNull(26) ? null : reader.GetString(26),
                        WorktreeId =
                            reader.IsDBNull(30) ? null : reader.GetString(30),
                        WorktreeDisplayName =
                            reader.IsDBNull(31) ? null : reader.GetString(31),
                        DisplayAlias =
                            reader.IsDBNull(27) ? null : reader.GetString(27),
                        WorktreeDisplayAlias =
                            reader.IsDBNull(28) ? null : reader.GetString(28),
                        RepositoryDisplayAlias =
                            reader.IsDBNull(29) ? null : reader.GetString(29)
                    }
                };
            }

            rows.Add(row);
            var totalPricedTokens = reader.GetInt64(38);
            var totalUnpricedTokens = reader.GetInt64(39);
            totals = new UsageReportTotals(
                reader.GetInt64(12),
                reader.GetInt64(13),
                reader.GetInt64(14),
                reader.GetInt64(15),
                reader.GetInt64(16),
                reader.GetInt64(17),
                reader.GetInt64(18),
                ReadAdvancedBoundedInt32(reader.GetInt64(19)),
                CostAmount: totalPricedTokens > 0
                    ? reader.GetInt64(37) / CreditScale
                    : null,
                CostCurrency: "CREDITS",
                CostSource: GetCreditCostSource(
                    totalPricedTokens,
                    totalUnpricedTokens,
                    reader.IsDBNull(51) ? null : reader.GetString(51)),
                ProvenanceGrade.LocalExact)
            {
                CreditPricedTokens = totalPricedTokens,
                CreditUnpricedTokens = totalUnpricedTokens,
                TechnicalTaskCount =
                    ReadAdvancedBoundedInt32(reader.GetInt64(40)),
                AuxiliarySessionCount =
                    ReadAdvancedBoundedInt32(reader.GetInt64(41)),
                ExactTokenAttribution = new ExactTokenAttribution(
                    reader.GetInt64(46),
                    reader.GetInt64(47),
                    reader.GetInt64(48),
                    reader.GetInt64(49))
            };
            totalDimensionCount = reader.GetInt64(20);
        }

        var rowLimitExceeded = rows.Count > rowLimit;
        if (rowLimitExceeded)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        return new UsageReportSnapshot(
            generatedAt,
            windowStart,
            windowEnd,
            period,
            zone?.Id ?? FormatUsageReportTimeZone(timeZoneOffsetMinutes),
            groupBy,
            GetAdvancedAnalyticsAttribution(groupBy),
            filter,
            rows,
            totals,
            rowLimitExceeded || totalDimensionCount > dimensionLimit);
    }

    private static UsageReportTotals EmptyUsageReportTotals()
    {
        return new UsageReportTotals(
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            CostAmount: null,
            CostCurrency: "CREDITS",
            CostSource: CodexCreditRateCard.NoPricedSamplesSourceId,
            ProvenanceGrade.LocalExact);
    }

    private static string GetCreditCostSource(
        long pricedTokens,
        long unpricedTokens,
        string? versions)
    {
        if (pricedTokens <= 0 || versions is null)
        {
            return CodexCreditRateCard.NoPricedSamplesSourceId;
        }

        var source = string.Join("+", versions.Split(',').Order(StringComparer.Ordinal));
        return unpricedTokens > 0 ? source + "_partial" : source;
    }

    private static string NormalizeUsageReportPeriod(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "week" or "month" or "total"
            ? normalized
            : "day";
    }

    private static DateTimeOffset CalculateUsageReportPeriodEnd(
        DateTimeOffset periodStart,
        string period,
        DateTimeOffset windowEnd,
        int timeZoneOffsetMinutes, TimeZoneInfo? zone)
    {
        if (period == "total") return windowEnd;
        if (zone is not null)
        {
            var end = AnalyticsCalendar.End(periodStart, zone, period);
            return end < windowEnd ? end : windowEnd;
        }
        var localStart = periodStart.AddMinutes(timeZoneOffsetMinutes);
        var calculatedLocal = period switch
        {
            "week" => localStart.AddDays(7),
            "month" => localStart.AddMonths(1),
            _ => localStart.AddDays(1)
        };
        var calculated = calculatedLocal.AddMinutes(-timeZoneOffsetMinutes);
        return calculated > windowEnd ? windowEnd : calculated;
    }

    private static string FormatSqliteOffsetModifier(int offsetMinutes)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{offsetMinutes:+0;-0;0} minutes");
    }

    private static string FormatUsageReportTimeZone(int offsetMinutes)
    {
        if (offsetMinutes == 0)
        {
            return "UTC";
        }

        var sign = offsetMinutes > 0 ? '+' : '-';
        var absolute = Math.Abs(offsetMinutes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"UTC{sign}{absolute / 60:00}:{absolute % 60:00}");
    }
}
