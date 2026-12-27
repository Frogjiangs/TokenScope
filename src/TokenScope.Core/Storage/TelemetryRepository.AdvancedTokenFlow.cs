using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public const int MaximumAdvancedTokenFlowSeries = 20;
    public const int MaximumAdvancedTokenFlowPointsPerSeries = 600;
    public const int MaximumAdvancedTokenFlowTotalPoints = 5_000;
    public const int MaximumAdvancedTokenFlowWindowDays = 90;
    private const int ToolAttributionHorizonMinutes = 15;

    public async Task<TokenFlowAnalysisSnapshot> GetAdvancedTokenFlowAsync(
        TokenFlowQuery query,
        CancellationToken cancellationToken = default)
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var windowEnd = query.WindowEnd <= query.WindowStart
            ? generatedAt
            : query.WindowEnd;
        var earliestStart = windowEnd.AddDays(-MaximumAdvancedTokenFlowWindowDays);
        var windowStart = query.WindowStart < earliestStart
            ? earliestStart
            : query.WindowStart;
        if (windowStart >= windowEnd)
        {
            windowStart = windowEnd.AddSeconds(-1);
        }

        var groupBy = NormalizeAdvancedAnalyticsDimension(query.GroupBy);
        var requestedBucketSeconds = Math.Clamp(query.BucketSeconds, 1, 24 * 60 * 60);
        var seriesLimit = groupBy == "none"
            ? 1
            : Math.Clamp(query.SeriesLimit, 1, MaximumAdvancedTokenFlowSeries);
        var requestedPointLimit = Math.Clamp(
            query.PointLimit,
            2,
            MaximumAdvancedTokenFlowPointsPerSeries);
        var totalBoundedPointLimit = Math.Max(
            2,
            Math.Min(
                requestedPointLimit,
                MaximumAdvancedTokenFlowTotalPoints / seriesLimit));
        var durationSeconds = Math.Max(1, (windowEnd - windowStart).TotalSeconds);
        var minimumBucketSeconds = Math.Max(
            1,
            (int)Math.Ceiling(durationSeconds / Math.Max(1, totalBoundedPointLimit - 1)));
        var bucketSeconds = Math.Max(requestedBucketSeconds, minimumBucketSeconds);
        var filter = NormalizeAdvancedAnalyticsFilter(query.Filter);
        var dimension = GetAdvancedAnalyticsDimension(groupBy);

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
        var taskProjectLabel = useDerivedReadModel
            ? "task_roots.canonical_project_name"
            :
            """
            tokenscope_project_display_name(
                COALESCE(task_roots.task_project_path, member.project_path),
                COALESCE(task_roots.task_project_name, member.project_name),
                COALESCE(task_roots.task_id, samples.session_id))
            """;
        var sampleProjectArguments =
            "samples.task_project_path, samples.task_project_name, samples.task_id";
        string ProjectField(string derivedColumn, string legacyFunction) =>
            useDerivedReadModel
                ? "samples." + derivedColumn
                : legacyFunction + "(" + sampleProjectArguments + ")";
        var timeCoverage = await ReadTokenFlowCoverageAsync(
            connection,
            cancellationToken);
        var sourceGapBuckets = await ReadTokenFlowSourceGapBucketsAsync(
            connection,
            bucketSeconds,
            windowStart,
            windowEnd,
            cancellationToken);
        var continuity = query.IncludeEmptyBuckets
            ? await ReadTokenFlowContinuityAsync(connection, bucketSeconds, windowStart, windowEnd, cancellationToken)
            : null;
        await using var command = connection.CreateCommand();
        command.CommandText =
            $$"""
            WITH {{BuildTaskBundleCtesSql(useDerivedReadModel)}},
            sample_task_context AS MATERIALIZED (
                SELECT
                    samples.*,
                    COALESCE(task_roots.task_id, samples.session_id)
                        AS task_id,
                    COALESCE(
                        task_roots.task_title,
                        '未命名任务 · '
                            || {{taskProjectLabel}}
                            || CASE
                                WHEN task_roots.task_started_at IS NOT NULL
                                    THEN ' · ' || strftime(
                                        '%m-%d %H:%M',
                                        task_roots.task_started_at)
                                ELSE ''
                            END) AS task_label,
                    COALESCE(
                        task_roots.task_visibility,
                        'technical_unattributed') AS task_visibility,
                    COALESCE(task_roots.task_project_path, member.project_path)
                        AS task_project_path,
                    COALESCE(task_roots.task_project_name, member.project_name)
                        AS task_project_name,
                    task_roots.task_project_id,
                    task_roots.repository_id,
                    task_roots.worktree_id,
                    task_roots.canonical_project_name,
                    task_roots.repository_display_name,
                    task_roots.worktree_display_name,
                    task_roots.project_observed_path,
                    task_roots.project_source,
                    task_roots.project_confidence
                FROM ({{BuildCodexUsageRowsSql("$window_start", "$window_end")}}) AS samples
                LEFT JOIN sessions AS member
                    ON member.provider = samples.provider
                    AND member.session_id = samples.session_id
                    AND member.quality_epoch = $quality_epoch
                LEFT JOIN task_members
                    ON task_members.provider = samples.provider
                    AND task_members.member_session_key = LOWER(samples.session_id)
                LEFT JOIN task_roots
                    ON task_roots.provider = task_members.provider
                    AND task_roots.task_key = task_members.task_key
                WHERE samples.provider = 'codex'
            ),
            base_samples AS (
                SELECT
                    samples.provider,
                    samples.session_id,
                    samples.task_id,
                    samples.task_label,
                    samples.task_visibility,
                    samples.observed_at,
                    samples.delta_input_tokens,
                    samples.delta_cached_input_tokens,
                    samples.delta_cache_write_input_tokens,
                    samples.delta_output_tokens,
                    samples.delta_reasoning_output_tokens,
                    samples.delta_total_tokens,
                    COALESCE(sessions.coverage, 'unindexed_session') AS source_coverage,
                    -- The model that served each response (per-response
                    -- ledger, or the legacy model event in force), never the
                    -- session's current model (C-03).
                    COALESCE(samples.model, '(unattributed-model)') AS model_key,
                    COALESCE(samples.model, 'Unattributed model') AS model_label,
                    CASE
                        WHEN {{ProjectField("project_source", "tokenscope_project_source")}}
                                = 'unknown'
                             AND NOT EXISTS (
                                 SELECT 1
                                 FROM project_aliases AS raw_project_alias
                                 WHERE raw_project_alias.project_id =
                                     {{ProjectField("task_project_id", "tokenscope_project_id")}})
                            THEN 'unknown:all'
                        ELSE {{ProjectField("task_project_id", "tokenscope_project_id")}}
                    END AS project_key,
                    {{ProjectField("repository_id", "tokenscope_repository_id")}}
                        AS repository_key,
                    {{ProjectField("worktree_id", "tokenscope_worktree_id")}}
                        AS worktree_key,
                    {{ProjectField("canonical_project_name", "tokenscope_project_display_name")}}
                        AS canonical_project_label,
                    {{ProjectField("repository_display_name", "tokenscope_repository_display_name")}}
                        AS repository_display_name,
                    {{ProjectField("worktree_display_name", "tokenscope_worktree_display_name")}}
                        AS worktree_display_name,
                    {{ProjectField("project_observed_path", "tokenscope_project_observed_path")}}
                        AS project_observed_path,
                    {{ProjectField("project_source", "tokenscope_project_source")}}
                        AS project_source,
                    {{ProjectField("project_confidence", "tokenscope_project_confidence")}}
                        AS project_confidence,
                    'agent:' || LOWER(samples.session_id) AS agent_key,
                    COALESCE(
                        NULLIF(TRIM(sessions.agent_nickname), ''),
                        NULLIF(TRIM(sessions.agent_role), ''),
                        NULLIF(TRIM(sessions.agent_path), ''),
                        CASE
                            WHEN COALESCE(sessions.session_kind, 'root') = 'root'
                                THEN 'Root · ' || samples.session_id
                            ELSE samples.session_id
                        END) AS agent_label,
                    (
                        SELECT tool_events.event_key
                        FROM tool_events
                        WHERE tool_events.provider = samples.provider
                          AND tool_events.session_id = samples.session_id
                          AND tool_events.quality_epoch = $quality_epoch
                          AND tool_events.observed_at <= samples.observed_at
                          AND julianday(tool_events.observed_at)
                              >= julianday(samples.observed_at)
                                  - ({{ToolAttributionHorizonMinutes}}.0 / 1440.0)
                        ORDER BY tool_events.observed_at DESC, tool_events.event_key DESC
                        LIMIT 1
                    ) AS attributed_tool_event_key
                FROM sample_task_context AS samples
                LEFT JOIN sessions
                    ON sessions.provider = samples.provider
                    AND sessions.session_id = samples.session_id
                    AND sessions.quality_epoch = $quality_epoch
                WHERE samples.delta_total_tokens IS NOT NULL
                  AND samples.observed_at >= $window_start
                  AND samples.observed_at < $window_end
            ),
            enriched_samples AS (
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
            filtered_samples AS (
                SELECT
                    enriched_samples.*,
                    {{dimension.KeyExpression}} AS dimension_key,
                    {{dimension.LabelExpression}} AS dimension_label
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
                    SUM(delta_total_tokens) AS ranked_total,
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
                    CAST(strftime('%s', observed_at) AS INTEGER)
                        / $bucket_seconds AS bucket_index,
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
                    COUNT(*) AS sample_count,
                    GROUP_CONCAT(DISTINCT source_coverage) AS source_coverages
                FROM filtered_samples
                GROUP BY bucket_index, dimension_key
            )
            SELECT
                grouped.bucket_index,
                grouped.dimension_key,
                grouped.dimension_label,
                grouped.project_observed_path,
                grouped.project_source,
                grouped.project_confidence,
                grouped.input_tokens,
                grouped.cached_input_tokens,
                grouped.cache_write_input_tokens,
                grouped.output_tokens,
                grouped.reasoning_output_tokens,
                grouped.total_tokens,
                grouped.sample_count,
                grouped.source_coverages,
                grouped.canonical_project_label,
                grouped.repository_key,
                grouped.repository_display_name,
                grouped.project_display_alias,
                grouped.worktree_display_alias,
                grouped.repository_display_alias,
                grouped.worktree_key,
                grouped.worktree_display_name
            FROM grouped
            INNER JOIN ranked_dimensions
                ON ranked_dimensions.dimension_key = grouped.dimension_key
            WHERE ranked_dimensions.dimension_rank <= $series_limit
            ORDER BY
                ranked_dimensions.dimension_rank,
                grouped.bucket_index;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$window_start", windowStart.UtcDateTime.ToString("O"));
        AddParameter(command, "$window_end", windowEnd.UtcDateTime.ToString("O"));
        AddParameter(command, "$bucket_seconds", bucketSeconds);
        AddParameter(command, "$series_limit", seriesLimit);
        AddParameter(command, "$session_id", filter.SessionId);
        AddParameter(command, "$project_id", filter.ProjectId);
        AddParameter(command, "$model", filter.Model);
        AddParameter(command, "$tool", filter.Tool);
        AddParameter(command, "$agent", filter.Agent);

        var rawSeries = new Dictionary<string, AdvancedTokenFlowSeriesBuilder>(
            StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetString(1);
            if (!rawSeries.TryGetValue(key, out var series))
            {
                series = new AdvancedTokenFlowSeriesBuilder(
                    key,
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(14) ? null : reader.GetString(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.IsDBNull(16) ? null : reader.GetString(16),
                    reader.IsDBNull(20) ? null : reader.GetString(20),
                    reader.IsDBNull(21) ? null : reader.GetString(21),
                    reader.IsDBNull(17) ? null : reader.GetString(17),
                    reader.IsDBNull(18) ? null : reader.GetString(18),
                    reader.IsDBNull(19) ? null : reader.GetString(19));
                rawSeries.Add(key, series);
            }

            var bucketIndex = reader.GetInt64(0);
            var coverageStates = SplitAdvancedCoverageStates(
                reader.IsDBNull(13) ? null : reader.GetString(13));
            series.Add(
                bucketIndex,
                new TokenFlowAnalysisPoint(
                    DateTimeOffset.FromUnixTimeSeconds(bucketIndex * bucketSeconds),
                    bucketSeconds,
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9),
                    reader.GetInt64(10),
                    reader.GetInt64(11),
                    ReadAdvancedBoundedInt32(reader.GetInt64(12)),
                    HasSamples: true,
                    GapReason: null,
                    Coverage: JoinAdvancedCoverageStates(coverageStates),
                    ProvenanceGrade.LocalExact),
                coverageStates);
        }

        if (rawSeries.Count == 0 && groupBy == "none")
        {
            rawSeries.Add(
                "all",
                new AdvancedTokenFlowSeriesBuilder(
                    "all",
                    "全部精确 Token 样本",
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null));
        }

        var startBucketIndex = FloorAdvancedBucketIndex(
            windowStart.ToUnixTimeSeconds(),
            bucketSeconds);
        var exclusiveEndUnix = windowEnd.ToUnixTimeSeconds();
        var endBucketIndex = FloorAdvancedBucketIndex(
            Math.Max(windowStart.ToUnixTimeSeconds(), exclusiveEndUnix - 1),
            bucketSeconds);
        var expectedPointCount = ReadAdvancedBoundedInt32(
            Math.Max(0, endBucketIndex - startBucketIndex + 1));
        var attribution = GetAdvancedAnalyticsAttribution(groupBy);
        var materialized = new List<TokenFlowSeries>(rawSeries.Count);
        foreach (var builder in rawSeries.Values)
        {
            var points = new List<TokenFlowAnalysisPoint>(
                query.IncludeEmptyBuckets
                    ? expectedPointCount
                    : builder.Points.Count);
            if (query.IncludeEmptyBuckets)
            {
                for (var bucketIndex = startBucketIndex;
                     bucketIndex <= endBucketIndex;
                     bucketIndex++)
                {
                    if (builder.Points.TryGetValue(bucketIndex, out var observed))
                    {
                        points.Add(observed);
                    }
                    else
                    {
                        var bucketStart = DateTimeOffset.FromUnixTimeSeconds(
                            bucketIndex * bucketSeconds);
                        var classification = ClassifyEmptyTokenFlowBucket(
                            bucketStart,
                            bucketStart.AddSeconds(bucketSeconds),
                            generatedAt,
                            windowEnd,
                            timeCoverage.ExactStart,
                            timeCoverage.ExactEnd,
                            continuity!.HasNearbyObservations(bucketIndex),
                            sourceGapBuckets.Contains(bucketIndex));
                        points.Add(
                            new TokenFlowAnalysisPoint(
                                bucketStart,
                                bucketSeconds,
                                0,
                                0,
                                0,
                                0,
                                0,
                                0,
                                0,
                                HasSamples: false,
                                GapReason: classification.Reason,
                                Coverage: "no_session_sample",
                                classification.Provenance)
                            {
                                TimeCoverageState = classification.State
                            });
                    }
                }
            }
            else
            {
                points.AddRange(builder.Points.Values);
            }

            var coverage = CreateAdvancedCoverageSummary(
                expectedPointCount,
                points,
                builder.SampleCount,
                builder.CoverageStates);
            var item = new TokenFlowSeries(
                builder.Key,
                builder.Label,
                attribution,
                builder.TotalTokens,
                coverage,
                points);
            if (groupBy == "project")
            {
                item = item with
                {
                    Project = new ProjectIdentity(
                        builder.Key,
                        builder.Label,
                        builder.ProjectObservedPath,
                        builder.ProjectSource ?? ProjectIdentityResolver.UnknownSource,
                        builder.ProjectConfidence ?? ProjectIdentityResolver.UnknownConfidence)
                    {
                        CanonicalDisplayName =
                            builder.CanonicalProjectLabel ?? builder.Label,
                        RepositoryId = builder.RepositoryId,
                        RepositoryDisplayName = builder.RepositoryDisplayName,
                        WorktreeId = builder.WorktreeId,
                        WorktreeDisplayName = builder.WorktreeDisplayName,
                        DisplayAlias = builder.ProjectDisplayAlias,
                        WorktreeDisplayAlias = builder.WorktreeDisplayAlias,
                        RepositoryDisplayAlias = builder.RepositoryDisplayAlias
                    }
                };
            }

            materialized.Add(item);
        }

        var globalExpectedPoints = expectedPointCount * materialized.Count;
        var globalSamples = materialized.Sum(
            static series => series.Coverage.ObservedSampleCount);
        var globalPoints = materialized
            .SelectMany(static series => series.Points)
            .ToArray();
        var globalCoverageStates = materialized
            .SelectMany(static series => series.Coverage.SourceCoverageStates)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();

        return new TokenFlowAnalysisSnapshot(
            generatedAt,
            windowStart,
            windowEnd,
            requestedBucketSeconds,
            bucketSeconds,
            seriesLimit,
            totalBoundedPointLimit,
            bucketSeconds > requestedBucketSeconds,
            groupBy,
            attribution,
            filter,
            CreateAdvancedCoverageSummary(
                globalExpectedPoints,
                globalPoints,
                globalSamples,
                globalCoverageStates),
            materialized);
    }

    private static TokenFlowCoverageSummary CreateAdvancedCoverageSummary(
        int expectedPointCount,
        IReadOnlyList<TokenFlowAnalysisPoint> points,
        long observedSampleCount,
        IEnumerable<string> sourceCoverageStates)
    {
        var observedPointCount = points.Count(static point => point.HasSamples);
        expectedPointCount = Math.Max(expectedPointCount, observedPointCount);
        var missing = points.Count(
            static point => TokenFlowCoverageStates.BreaksContinuity(
                point.TimeCoverageState));
        var noEvent = points.Count(
            static point => string.Equals(
                point.TimeCoverageState,
                TokenFlowCoverageStates.NoEvent,
                StringComparison.Ordinal));
        var pending = points.Count(
            static point => string.Equals(
                point.TimeCoverageState,
                TokenFlowCoverageStates.Pending,
                StringComparison.Ordinal));
        missing += Math.Max(0, expectedPointCount - points.Count);
        var coveragePercent = expectedPointCount == 0
            ? 0
            : Math.Clamp((expectedPointCount - missing) * 100d / expectedPointCount, 0, 100);
        var state = observedPointCount == 0 && noEvent == 0 && pending == 0
            ? "none"
            : missing == 0
                ? observedPointCount == 0 ? "covered_no_event" : "observed"
                : "partial";
        return new TokenFlowCoverageSummary(
            state,
            observedPointCount,
            missing,
            observedSampleCount,
            coveragePercent,
            sourceCoverageStates
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static value => value, StringComparer.Ordinal)
                .ToArray())
        {
            NoEventPointCount = noEvent,
            PendingPointCount = pending
        };
    }

    private static string GetAdvancedAnalyticsAttribution(string groupBy)
    {
        return groupBy == "tool"
            ? $"nearest_prior_tool_event_within_{ToolAttributionHorizonMinutes}m_derived"
            : "exact_token_delta_joined_to_canonical_session_metadata";
    }

    private static AdvancedAnalyticsDimension GetAdvancedAnalyticsDimension(
        string groupBy)
    {
        return groupBy switch
        {
            "session" => new("task_id", "task_label"),
            "project" => new("project_key", "project_label"),
            "model" => new("model_key", "model_label"),
            "tool" => new("tool_key", "tool_label"),
            "agent" => new("agent_key", "agent_label"),
            _ => new("'all'", "'全部精确 Token 样本'")
        };
    }

    private static string NormalizeAdvancedAnalyticsDimension(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "session" or "project" or "model" or "tool" or "agent"
            ? normalized
            : "none";
    }

    private static TokenAnalyticsFilter NormalizeAdvancedAnalyticsFilter(
        TokenAnalyticsFilter? filter)
    {
        filter ??= new TokenAnalyticsFilter();
        return new TokenAnalyticsFilter(
            NormalizeAdvancedFilterValue(filter.SessionId),
            NormalizeAdvancedFilterValue(filter.ProjectId),
            NormalizeAdvancedFilterValue(filter.Model)?.ToLowerInvariant(),
            NormalizeAdvancedFilterValue(filter.Tool)?.ToLowerInvariant(),
            NormalizeAdvancedFilterValue(filter.Agent)?.ToLowerInvariant());
    }

    private static string? NormalizeAdvancedFilterValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        const int maximumLength = 256;
        var trimmed = value.Trim();
        return trimmed.Length <= maximumLength
            ? trimmed
            : trimmed[..maximumLength];
    }

    private static IReadOnlyList<string> SplitAdvancedCoverageStates(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(
                ',',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string JoinAdvancedCoverageStates(
        IReadOnlyList<string> states)
    {
        return states.Count == 0
            ? "observed"
            : string.Join(
                "+",
                states
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(static value => value, StringComparer.Ordinal));
    }

    private static long FloorAdvancedBucketIndex(
        long unixSeconds,
        int bucketSeconds)
    {
        return unixSeconds >= 0
            ? unixSeconds / bucketSeconds
            : (unixSeconds - bucketSeconds + 1) / bucketSeconds;
    }

    private static int ReadAdvancedBoundedInt32(long value)
    {
        return (int)Math.Clamp(value, 0, int.MaxValue);
    }

    private sealed record AdvancedAnalyticsDimension(
        string KeyExpression,
        string LabelExpression);

    private sealed class AdvancedTokenFlowSeriesBuilder
    {
        public AdvancedTokenFlowSeriesBuilder(
            string key,
            string label,
            string? projectObservedPath,
            string? projectSource,
            string? projectConfidence,
            string? canonicalProjectLabel,
            string? repositoryId,
            string? repositoryDisplayName,
            string? worktreeId,
            string? worktreeDisplayName,
            string? projectDisplayAlias,
            string? worktreeDisplayAlias,
            string? repositoryDisplayAlias)
        {
            Key = key;
            Label = label;
            ProjectObservedPath = projectObservedPath;
            ProjectSource = projectSource;
            ProjectConfidence = projectConfidence;
            CanonicalProjectLabel = canonicalProjectLabel;
            RepositoryId = repositoryId;
            RepositoryDisplayName = repositoryDisplayName;
            WorktreeId = worktreeId;
            WorktreeDisplayName = worktreeDisplayName;
            ProjectDisplayAlias = projectDisplayAlias;
            WorktreeDisplayAlias = worktreeDisplayAlias;
            RepositoryDisplayAlias = repositoryDisplayAlias;
        }

        public string Key { get; }
        public string Label { get; }
        public string? ProjectObservedPath { get; }
        public string? ProjectSource { get; }
        public string? ProjectConfidence { get; }
        public string? CanonicalProjectLabel { get; }
        public string? RepositoryId { get; }
        public string? RepositoryDisplayName { get; }
        public string? WorktreeId { get; }
        public string? WorktreeDisplayName { get; }
        public string? ProjectDisplayAlias { get; }
        public string? WorktreeDisplayAlias { get; }
        public string? RepositoryDisplayAlias { get; }
        public SortedDictionary<long, TokenFlowAnalysisPoint> Points { get; } = new();
        public HashSet<string> CoverageStates { get; } = new(StringComparer.Ordinal);
        public long TotalTokens { get; private set; }
        public long SampleCount { get; private set; }

        public void Add(
            long bucketIndex,
            TokenFlowAnalysisPoint point,
            IReadOnlyList<string> coverageStates)
        {
            Points.Add(bucketIndex, point);
            TotalTokens += point.TotalTokens;
            SampleCount += point.SampleCount;
            foreach (var state in coverageStates)
            {
                CoverageStates.Add(state);
            }
        }
    }
}
