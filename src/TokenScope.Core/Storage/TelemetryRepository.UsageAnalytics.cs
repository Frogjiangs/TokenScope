using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public const int DefaultUsageAnalyticsHours = 24;
    public const int MaximumUsageAnalyticsHours = 24 * 365;
    public const int DefaultUsageAnalyticsLimit = 12;
    public const int MaximumUsageAnalyticsLimit = 50;

    public async Task<UsageAnalyticsSnapshot> GetUsageAnalyticsAsync(
        int hours = DefaultUsageAnalyticsHours,
        int limit = DefaultUsageAnalyticsLimit,
        CancellationToken cancellationToken = default)
    {
        hours = hours == 0
            ? 0
            : Math.Clamp(hours, 1, MaximumUsageAnalyticsHours);
        limit = Math.Clamp(limit, 1, MaximumUsageAnalyticsLimit);
        var generatedAt = DateTimeOffset.UtcNow;
        var since = hours == 0
            ? null
            : generatedAt.AddHours(-hours).UtcDateTime.ToString("O");
        var activeSince = generatedAt.AddMinutes(-10).UtcDateTime.ToString("O");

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
        var projects = await ReadUsageDimensionsAsync(
            connection,
            UsageDimension.Project,
            since,
            activeSince,
            limit,
            useDerivedReadModel,
            cancellationToken);
        var models = await ReadUsageDimensionsAsync(
            connection,
            UsageDimension.Model,
            since,
            activeSince,
            limit,
            useDerivedReadModel,
            cancellationToken);
        var tools = await ReadUsageActivitiesAsync(
            connection,
            isSubAgent: false,
            since,
            limit,
            useDerivedReadModel,
            cancellationToken);
        var subAgents = await ReadUsageActivitiesAsync(
            connection,
            isSubAgent: true,
            since,
            limit,
            useDerivedReadModel,
            cancellationToken);

        return new UsageAnalyticsSnapshot(
            generatedAt,
            hours,
            limit,
            new UsageAttributionPolicy(
                $"Project dimensions use session metadata from accounting quality epoch {CurrentQualityEpoch}; unattributed projects share the unknown:all aggregate bucket. Model dimensions use the model that served each response (per-response ledger epoch {CodexResponseLedgerEpoch}; legacy samples use the model event in force at the sample time), never the session's current model.",
                $"Attributed indexed tokens are all-time exact usage from the single effective view: each API response once from the per-response ledger, plus all-time non-baseline exact deltas from accounting quality epoch {CurrentQualityEpoch} that no scanned rollout covers; fork cumulative snapshots are excluded.",
                $"Period exact deltas sum the same effective view (per-response ledger plus uncovered non-baseline token samples of accounting quality epoch {CurrentQualityEpoch}) within the window.",
                $"Tool observations include only rows upgraded or written under accounting quality epoch {CurrentQualityEpoch}. Observed distinct call IDs count only non-empty recorded IDs; for sub-agent activity this is not a unique-agent count."),
            projects,
            models,
            tools,
            subAgents);
    }

    private static async Task<IReadOnlyList<UsageDimensionSummary>> ReadUsageDimensionsAsync(
        SqliteConnection connection,
        UsageDimension dimension,
        string? since,
        string activeSince,
        int limit,
        bool useDerivedReadModel,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var projectIdentityArguments =
            """
            COALESCE(task_roots.task_project_path, members.project_path),
            COALESCE(task_roots.task_project_name, members.project_name),
            task_members.task_id
            """;
        string ProjectField(string derivedColumn, string legacyFunction) =>
            useDerivedReadModel
                ? "task_roots." + derivedColumn
                : legacyFunction + "(" + projectIdentityArguments + ")";
        command.CommandText = dimension switch
        {
            UsageDimension.Project =>
                $"""
                WITH RECURSIVE
                {BuildTaskBundleCtesSql(useDerivedReadModel)},
                effective_usage AS MATERIALIZED (
                    SELECT provider, session_id, observed_at, delta_total_tokens
                    FROM ({BuildCodexUsageRowsSql()})
                ),
                raw_session_dimensions AS (
                    SELECT
                        members.provider,
                        members.session_id,
                        task_members.task_id,
                        task_roots.task_visibility,
                        {ProjectField("task_project_id", "tokenscope_project_id")}
                            AS raw_dimension_key,
                        {ProjectField("canonical_project_name", "tokenscope_project_display_name")}
                            AS dimension_label,
                        {ProjectField("project_observed_path", "tokenscope_project_observed_path")}
                            AS observed_path,
                        {ProjectField("project_source", "tokenscope_project_source")}
                            AS project_source,
                        {ProjectField("project_confidence", "tokenscope_project_confidence")}
                            AS project_confidence,
                        {ProjectField("repository_id", "tokenscope_repository_id")}
                            AS repository_id,
                        {ProjectField("repository_display_name", "tokenscope_repository_display_name")}
                            AS repository_display_name,
                        {ProjectField("worktree_id", "tokenscope_worktree_id")}
                            AS worktree_id,
                        {ProjectField("worktree_display_name", "tokenscope_worktree_display_name")}
                            AS worktree_display_name,
                        task_members.is_auxiliary,
                        members.last_event_at
                    FROM task_members
                    INNER JOIN eligible_task_sessions AS members
                        ON members.provider = task_members.provider
                       AND members.session_key
                           = task_members.member_session_key
                    INNER JOIN task_roots
                        ON task_roots.provider = task_members.provider
                       AND task_roots.task_key
                           = task_members.task_key
                ),
                session_dimensions AS (
                    SELECT
                        provider,
                        session_id,
                        task_id,
                        task_visibility,
                        CASE
                            WHEN project_source = 'unknown'
                                 AND NOT EXISTS (
                                     SELECT 1
                                     FROM project_aliases AS raw_project_alias
                                     WHERE raw_project_alias.project_id =
                                         raw_session_dimensions.raw_dimension_key)
                                THEN 'unknown:all'
                            WHEN project_source = 'git_worktree'
                                 AND repository_id IS NOT NULL
                                THEN repository_id
                            ELSE raw_dimension_key
                        END AS dimension_key,
                        CASE
                            WHEN project_source = 'git_worktree'
                                 AND repository_id IS NOT NULL
                                THEN COALESCE(
                                    repository_display_name,
                                    dimension_label)
                            ELSE dimension_label
                        END AS dimension_label,
                        CASE
                            WHEN project_source IN ('unknown', 'git_worktree')
                                THEN NULL
                            ELSE observed_path
                        END AS observed_path,
                        project_source,
                        project_confidence,
                        repository_id,
                        repository_display_name,
                        CASE
                            WHEN project_source = 'git_worktree'
                                 AND repository_id IS NOT NULL
                                THEN NULL
                            ELSE worktree_id
                        END AS worktree_id,
                        CASE
                            WHEN project_source = 'git_worktree'
                                 AND repository_id IS NOT NULL
                                THEN NULL
                            ELSE worktree_display_name
                        END AS worktree_display_name,
                        is_auxiliary,
                        last_event_at
                    FROM raw_session_dimensions
                ),
                indexed AS (
                    SELECT
                        dimension_key,
                        MAX(dimension_label) AS dimension_label,
                        MAX(observed_path) AS observed_path,
                        MAX(project_source) AS project_source,
                        MAX(project_confidence) AS project_confidence,
                        MAX(repository_id) AS repository_id,
                        MAX(repository_display_name) AS repository_display_name,
                        MAX(worktree_id) AS worktree_id,
                        MAX(worktree_display_name) AS worktree_display_name,
                        COUNT(
                            DISTINCT CASE
                                WHEN task_visibility = 'user' THEN task_id
                                ELSE NULL
                            END) AS session_count,
                        COUNT(
                            DISTINCT CASE
                                WHEN task_visibility = 'user'
                                     AND last_event_at >= $active_since
                                    THEN task_id
                                ELSE NULL
                            END) AS active_session_count,
                        COUNT(
                            DISTINCT CASE
                                WHEN task_visibility <> 'user' THEN task_id
                                ELSE NULL
                            END) AS technical_task_count,
                        COUNT(
                            DISTINCT CASE
                                WHEN is_auxiliary = 1 THEN session_id
                                ELSE NULL
                            END) AS auxiliary_session_count,
                        MAX(last_event_at) AS last_event_at
                    FROM session_dimensions
                    GROUP BY dimension_key
                ),
                lifetime_exact AS (
                    SELECT
                        COALESCE(
                            dimensions.dimension_key,
                            'unknown:all') AS dimension_key,
                        COALESCE(SUM(samples.delta_total_tokens), 0) AS exact_delta_tokens,
                        MAX(samples.observed_at) AS last_event_at
                    FROM effective_usage AS samples
                    LEFT JOIN session_dimensions AS dimensions
                        ON dimensions.provider = samples.provider
                        AND dimensions.session_id = samples.session_id
                    GROUP BY COALESCE(
                        dimensions.dimension_key,
                        'unknown:all')
                ),
                exact AS (
                    SELECT
                        COALESCE(
                            dimensions.dimension_key,
                            'unknown:all') AS dimension_key,
                        COALESCE(SUM(samples.delta_total_tokens), 0) AS exact_delta_tokens,
                        MAX(samples.observed_at) AS last_event_at
                    FROM effective_usage AS samples
                    LEFT JOIN session_dimensions AS dimensions
                        ON dimensions.provider = samples.provider
                        AND dimensions.session_id = samples.session_id
                    WHERE ($since IS NULL OR samples.observed_at >= $since)
                    GROUP BY COALESCE(
                        dimensions.dimension_key,
                        'unknown:all')
                ),
                dimension_keys AS (
                    SELECT dimension_key FROM indexed
                    UNION
                    SELECT dimension_key FROM lifetime_exact
                    UNION
                    SELECT dimension_key FROM exact
                )
                SELECT
                    dimension_keys.dimension_key,
                    COALESCE(
                        project_alias.display_alias,
                        worktree_alias.display_alias,
                        repository_alias.display_alias,
                        indexed.dimension_label,
                        '未归属项目'),
                    COALESCE(lifetime_exact.exact_delta_tokens, 0),
                    COALESCE(exact.exact_delta_tokens, 0),
                    COALESCE(indexed.session_count, 0),
                    COALESCE(indexed.active_session_count, 0),
                    COALESCE(
                        indexed.last_event_at,
                        lifetime_exact.last_event_at,
                        exact.last_event_at),
                    indexed.observed_path,
                    COALESCE(indexed.project_source, 'unknown'),
                    COALESCE(indexed.project_confidence, 'unknown'),
                    indexed.repository_id,
                    indexed.repository_display_name,
                    COALESCE(
                        project_alias.display_alias,
                        worktree_alias.display_alias,
                        repository_alias.display_alias),
                    COALESCE(indexed.dimension_label, '未归属项目'),
                    project_alias.display_alias,
                    repository_alias.display_alias,
                    indexed.worktree_id,
                    indexed.worktree_display_name,
                    worktree_alias.display_alias,
                    COALESCE(indexed.technical_task_count, 0),
                    COALESCE(indexed.auxiliary_session_count, 0)
                FROM dimension_keys
                LEFT JOIN indexed ON indexed.dimension_key = dimension_keys.dimension_key
                LEFT JOIN lifetime_exact
                    ON lifetime_exact.dimension_key = dimension_keys.dimension_key
                LEFT JOIN exact ON exact.dimension_key = dimension_keys.dimension_key
                LEFT JOIN project_aliases AS project_alias
                    ON project_alias.project_id = dimension_keys.dimension_key
                LEFT JOIN project_aliases AS worktree_alias
                    ON worktree_alias.project_id = indexed.worktree_id
                LEFT JOIN project_aliases AS repository_alias
                    ON repository_alias.project_id = indexed.repository_id
                ORDER BY
                    COALESCE(exact.exact_delta_tokens, 0) DESC,
                    COALESCE(lifetime_exact.exact_delta_tokens, 0) DESC,
                    COALESCE(
                        indexed.last_event_at,
                        lifetime_exact.last_event_at,
                        exact.last_event_at) DESC,
                    dimension_keys.dimension_key
                LIMIT $limit;
                """,
            UsageDimension.Model =>
                $"""
                WITH RECURSIVE
                {BuildTaskBundleCtesSql(useDerivedReadModel)},
                effective_usage AS MATERIALIZED (
                    SELECT
                        provider,
                        session_id,
                        observed_at,
                        COALESCE(model, '(unattributed-model)') AS dimension_key,
                        delta_total_tokens
                    FROM ({BuildCodexUsageRowsSql()})
                ),
                session_model_pairs AS (
                    SELECT DISTINCT provider, session_id, dimension_key
                    FROM effective_usage
                ),
                session_dimensions AS (
                    SELECT
                        members.provider,
                        members.session_id,
                        task_members.task_id,
                        task_roots.task_visibility,
                        pairs.dimension_key,
                        CASE
                            WHEN pairs.dimension_key = '(unattributed-model)'
                                THEN '未记录模型'
                            ELSE pairs.dimension_key
                        END AS dimension_label,
                        task_members.is_auxiliary,
                        members.last_event_at
                    FROM task_members
                    INNER JOIN eligible_task_sessions AS members
                        ON members.provider = task_members.provider
                       AND members.session_key
                           = task_members.member_session_key
                    INNER JOIN task_roots
                        ON task_roots.provider = task_members.provider
                       AND task_roots.task_key
                           = task_members.task_key
                    INNER JOIN session_model_pairs AS pairs
                        ON pairs.provider = members.provider
                       AND pairs.session_id = members.session_id
                ),
                indexed AS (
                    SELECT
                        dimension_key,
                        MAX(dimension_label) AS dimension_label,
                        COUNT(
                            DISTINCT CASE
                                WHEN task_visibility = 'user' THEN task_id
                                ELSE NULL
                            END) AS session_count,
                        COUNT(
                            DISTINCT CASE
                                WHEN task_visibility = 'user'
                                     AND last_event_at >= $active_since
                                    THEN task_id
                                ELSE NULL
                            END) AS active_session_count,
                        COUNT(
                            DISTINCT CASE
                                WHEN task_visibility <> 'user' THEN task_id
                                ELSE NULL
                            END) AS technical_task_count,
                        COUNT(
                            DISTINCT CASE
                                WHEN is_auxiliary = 1 THEN session_id
                                ELSE NULL
                            END) AS auxiliary_session_count,
                        MAX(last_event_at) AS last_event_at
                    FROM session_dimensions
                    GROUP BY dimension_key
                ),
                lifetime_exact AS (
                    SELECT
                        samples.dimension_key,
                        COALESCE(SUM(samples.delta_total_tokens), 0) AS exact_delta_tokens,
                        MAX(samples.observed_at) AS last_event_at
                    FROM effective_usage AS samples
                    GROUP BY samples.dimension_key
                ),
                exact AS (
                    SELECT
                        samples.dimension_key,
                        COALESCE(SUM(samples.delta_total_tokens), 0) AS exact_delta_tokens,
                        MAX(samples.observed_at) AS last_event_at
                    FROM effective_usage AS samples
                    WHERE ($since IS NULL OR samples.observed_at >= $since)
                    GROUP BY samples.dimension_key
                ),
                dimension_keys AS (
                    SELECT dimension_key FROM indexed
                    UNION
                    SELECT dimension_key FROM lifetime_exact
                    UNION
                    SELECT dimension_key FROM exact
                )
                SELECT
                    dimension_keys.dimension_key,
                    COALESCE(indexed.dimension_label, '未记录模型'),
                    COALESCE(lifetime_exact.exact_delta_tokens, 0),
                    COALESCE(exact.exact_delta_tokens, 0),
                    COALESCE(indexed.session_count, 0),
                    COALESCE(indexed.active_session_count, 0),
                    COALESCE(
                        indexed.last_event_at,
                        lifetime_exact.last_event_at,
                        exact.last_event_at),
                    COALESCE(indexed.technical_task_count, 0),
                    COALESCE(indexed.auxiliary_session_count, 0)
                FROM dimension_keys
                LEFT JOIN indexed ON indexed.dimension_key = dimension_keys.dimension_key
                LEFT JOIN lifetime_exact
                    ON lifetime_exact.dimension_key = dimension_keys.dimension_key
                LEFT JOIN exact ON exact.dimension_key = dimension_keys.dimension_key
                ORDER BY
                    COALESCE(exact.exact_delta_tokens, 0) DESC,
                    COALESCE(lifetime_exact.exact_delta_tokens, 0) DESC,
                    COALESCE(
                        indexed.last_event_at,
                        lifetime_exact.last_event_at,
                        exact.last_event_at) DESC,
                    dimension_keys.dimension_key
                LIMIT $limit;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(dimension))
        };
        AddParameter(command, "$since", since);
        AddParameter(command, "$active_since", activeSince);
        AddParameter(command, "$limit", limit);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);

        var result = new List<UsageDimensionSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var summary = new UsageDimensionSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                ReadBoundedInt32(reader, 4),
                ReadBoundedInt32(reader, 5),
                reader.IsDBNull(6)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(6)))
            {
                TechnicalTaskCount = ReadBoundedInt32(
                    reader,
                    dimension == UsageDimension.Project ? 19 : 7),
                AuxiliarySessionCount = ReadBoundedInt32(
                    reader,
                    dimension == UsageDimension.Project ? 20 : 8)
            };
            if (dimension == UsageDimension.Project)
            {
                summary = summary with
                {
                    Project = new ProjectIdentity(
                        summary.Key,
                        summary.Label,
                        reader.IsDBNull(7) ? null : reader.GetString(7),
                        reader.GetString(8),
                        reader.GetString(9))
                    {
                        CanonicalDisplayName = reader.GetString(13),
                        RepositoryId = reader.IsDBNull(10) ? null : reader.GetString(10),
                        RepositoryDisplayName =
                            reader.IsDBNull(11) ? null : reader.GetString(11),
                        WorktreeId =
                            reader.IsDBNull(16) ? null : reader.GetString(16),
                        WorktreeDisplayName =
                            reader.IsDBNull(17) ? null : reader.GetString(17),
                        DisplayAlias = reader.IsDBNull(12) ? null : reader.GetString(12),
                        WorktreeDisplayAlias =
                            reader.IsDBNull(18) ? null : reader.GetString(18),
                        RepositoryDisplayAlias =
                            reader.IsDBNull(15) ? null : reader.GetString(15)
                    }
                };
            }

            result.Add(summary);
        }

        return result;
    }

    private static async Task<IReadOnlyList<UsageActivitySummary>> ReadUsageActivitiesAsync(
        SqliteConnection connection,
        bool isSubAgent,
        string? since,
        int limit,
        bool useDerivedReadModel,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var projectSourceExpression = useDerivedReadModel
            ? "attribution.project_source"
            :
            """
            tokenscope_project_source(
                COALESCE(sessions.project_path, events.project_path),
                sessions.project_name,
                events.session_id)
            """;
        var projectIdExpression = useDerivedReadModel
            ? "attribution.project_id"
            :
            """
            tokenscope_project_id(
                COALESCE(sessions.project_path, events.project_path),
                sessions.project_name,
                events.session_id)
            """;
        var attributionJoin = useDerivedReadModel
            ?
            $"""
                LEFT JOIN session_attribution_read_model AS attribution
                  ON attribution.provider = events.provider
                 AND attribution.session_id = events.session_id
                 AND attribution.quality_epoch = $quality_epoch
                 AND attribution.contract_version =
                        '{ProjectIdentityResolver.AttributionReadModelContractVersion}'
            """
            : string.Empty;
        command.CommandText =
            $"""
            WITH classified AS (
                SELECT
                    CASE
                        WHEN TRIM(COALESCE(events.tool_name, '')) <> ''
                            THEN TRIM(events.tool_name)
                        ELSE 'unknown'
                    END AS activity_name,
                    NULLIF(LOWER(TRIM(events.tool_namespace)), '') AS activity_namespace,
                    events.call_id,
                    events.session_id,
                    CASE
                        WHEN {projectSourceExpression} = 'unknown'
                            THEN 'unknown:all'
                        ELSE {projectIdExpression}
                    END AS project_key,
                    events.observed_at,
                    CASE
                        WHEN LOWER(TRIM(COALESCE(events.tool_namespace, ''))) = 'collaboration'
                            OR LOWER(TRIM(COALESCE(events.tool_name, ''))) LIKE 'sub_agent:%'
                            THEN 1
                        ELSE 0
                    END AS is_sub_agent
                FROM tool_events AS events
                LEFT JOIN sessions
                    ON sessions.provider = events.provider
                    AND sessions.session_id = events.session_id
                    AND sessions.quality_epoch = $quality_epoch
                {attributionJoin}
                WHERE events.provider = 'codex'
                    AND events.quality_epoch = $quality_epoch
                    AND ($since IS NULL OR events.observed_at >= $since)
            )
            SELECT
                activity_name,
                activity_namespace,
                COUNT(*) AS event_count,
                COUNT(
                    DISTINCT CASE
                        WHEN TRIM(COALESCE(call_id, '')) <> '' THEN call_id
                        ELSE NULL
                    END) AS observed_distinct_call_ids,
                COUNT(DISTINCT session_id) AS session_count,
                COUNT(DISTINCT project_key) AS project_count,
                MAX(observed_at) AS last_used_at
            FROM classified
            WHERE is_sub_agent = $is_sub_agent
            GROUP BY activity_name, activity_namespace
            ORDER BY event_count DESC, last_used_at DESC, activity_name
            LIMIT $limit;
            """;
        AddParameter(command, "$since", since);
        AddParameter(command, "$is_sub_agent", isSubAgent ? 1 : 0);
        AddParameter(command, "$limit", limit);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);

        var result = new List<UsageActivitySummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new UsageActivitySummary(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    ReadBoundedInt32(reader, 4),
                    ReadBoundedInt32(reader, 5),
                    DateTimeOffset.Parse(reader.GetString(6))));
        }

        return result;
    }

    private static int ReadBoundedInt32(SqliteDataReader reader, int ordinal)
    {
        var value = reader.IsDBNull(ordinal) ? 0 : reader.GetInt64(ordinal);
        return (int)Math.Clamp(value, 0, int.MaxValue);
    }

    private enum UsageDimension
    {
        Project,
        Model
    }
}
