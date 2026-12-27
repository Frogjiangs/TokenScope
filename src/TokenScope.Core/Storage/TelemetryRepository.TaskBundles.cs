using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// One visibility contract shared by every task-oriented read model.
    /// Explicit lineage wins. A root with neither a user source nor any
    /// stable title is retained as technical detail instead of inflating the
    /// user-visible task count.
    /// </summary>
    private static string BuildTaskVisibilitySql(
        string rootAlias,
        string titleAlias,
        string unresolvedParentSql = "0",
        string technicalSessionSql = "0")
    {
        return
            $"""
            CASE
                WHEN ({technicalSessionSql}) = 1
                    THEN 'technical_session'
                WHEN ({unresolvedParentSql}) = 1
                    THEN 'technical_unresolved'
                WHEN COALESCE({rootAlias}.agent_depth, 0) > 0
                     OR NULLIF(TRIM({rootAlias}.agent_path), '') IS NOT NULL
                    THEN 'technical_agent'
                WHEN LOWER(TRIM(COALESCE({rootAlias}.thread_source, '')))
                        IN (
                            'subagent',
                            'sub_agent',
                            'automation',
                            'test')
                    THEN 'technical_automation'
                WHEN LOWER(
                        TRIM(
                            COALESCE(
                                {titleAlias}.official_title,
                                ''))) LIKE 'lab-%'
                     OR LOWER(
                            TRIM(
                                COALESCE(
                                    {titleAlias}.official_title,
                                    ''))) LIKE 'semantic-canary%'
                    THEN 'technical_validation'
                WHEN LOWER(COALESCE({rootAlias}.project_path, ''))
                        LIKE '%outputs%codex_context_rotator_lab%'
                     OR LOWER(COALESCE({rootAlias}.project_path, ''))
                        LIKE '%outputs%ccr-cal%'
                    THEN 'technical_validation'
                WHEN LOWER(TRIM(COALESCE({rootAlias}.thread_source, '')))
                        = 'user'
                    THEN 'user'
                -- A manual alias changes the label only. It is not evidence
                -- that an otherwise unattributed root is a user task.
                WHEN NULLIF(
                        TRIM(
                            COALESCE(
                                {titleAlias}.official_title,
                                '')),
                        '') IS NULL
                    THEN 'technical_unattributed'
                ELSE 'user'
            END
            """;
    }

    /// <summary>
    /// Shared read-model contract for user-visible tasks and their technical
    /// descendants. It never rewrites source rows: every session remains
    /// addressable through member_session_id while task_id supplies the
    /// user-facing attribution boundary.
    /// </summary>
    private static string BuildTaskBundleCtesSql(bool useDerivedReadModel = false)
    {
        return useDerivedReadModel
            ? BuildDerivedTaskBundleCtesSql()
            : BuildLegacyTaskBundleCtesSql();
    }

    private static string BuildEligibleTaskSessionsCteSql() =>
        $"""
        eligible_task_sessions AS MATERIALIZED (
            SELECT
                candidate.provider,
                candidate.session_id,
                LOWER(candidate.session_id) AS session_key,
                candidate.started_at,
                candidate.last_event_at,
                candidate.project_path,
                candidate.project_name,
                candidate.coverage,
                candidate.session_kind,
                candidate.thread_source,
                candidate.agent_nickname,
                candidate.agent_role,
                candidate.agent_path,
                candidate.agent_depth
            FROM sessions AS candidate
            WHERE candidate.provider = 'codex'
              AND candidate.quality_epoch = $quality_epoch
              AND NOT {BuildHistoricalGhostEligibilitySql("candidate")}
        )
        """;

    private static string BuildDerivedTaskBundleCtesSql()
    {
        return
            $"""
            {BuildEligibleTaskSessionsCteSql()},
            task_title_keys AS MATERIALIZED (
                SELECT
                    provider,
                    LOWER(session_id) AS session_key,
                    MAX(NULLIF(TRIM(manual_alias), '')) AS manual_alias,
                    MAX(NULLIF(TRIM(official_title), '')) AS official_title
                FROM session_titles
                GROUP BY provider, LOWER(session_id)
            ),
            task_members AS MATERIALIZED (
                SELECT
                    attribution.provider,
                    attribution.session_id AS member_session_id,
                    LOWER(attribution.session_id) AS member_session_key,
                    attribution.task_id,
                    attribution.task_key,
                    attribution.unresolved_parent,
                    attribution.is_auxiliary
                FROM session_attribution_read_model AS attribution
                INNER JOIN eligible_task_sessions AS member
                  ON member.provider = attribution.provider
                 AND member.session_key = LOWER(attribution.session_id)
                WHERE attribution.quality_epoch = $quality_epoch
                  AND attribution.contract_version =
                        '{ProjectIdentityResolver.AttributionReadModelContractVersion}'
            ),
            task_roots AS MATERIALIZED (
                SELECT
                    attribution.provider,
                    attribution.task_id,
                    attribution.task_key,
                    MAX(attribution.unresolved_parent) AS unresolved_parent,
                    roots.started_at AS task_started_at,
                    roots.last_event_at AS task_last_event_at,
                    attribution.task_project_path,
                    attribution.task_project_name,
                    roots.thread_source AS task_thread_source,
                    roots.agent_nickname AS task_agent_nickname,
                    roots.agent_role AS task_agent_role,
                    roots.agent_path AS task_agent_path,
                    roots.agent_depth AS task_agent_depth,
                    COALESCE(titles.manual_alias, titles.official_title)
                        AS task_title,
                    attribution.task_visibility,
                    attribution.project_id AS task_project_id,
                    attribution.canonical_project_name,
                    attribution.project_observed_path,
                    attribution.project_source,
                    attribution.project_confidence,
                    attribution.repository_id,
                    attribution.repository_display_name,
                    attribution.worktree_id,
                    attribution.worktree_display_name
                FROM session_attribution_read_model AS attribution
                INNER JOIN eligible_task_sessions AS roots
                  ON roots.provider = attribution.provider
                 AND roots.session_key = attribution.task_key
                LEFT JOIN task_title_keys AS titles
                  ON titles.provider = attribution.provider
                 AND titles.session_key = attribution.task_key
                WHERE attribution.quality_epoch = $quality_epoch
                  AND attribution.contract_version =
                        '{ProjectIdentityResolver.AttributionReadModelContractVersion}'
                GROUP BY attribution.provider, attribution.task_key
            )
            """;
    }

    private static string BuildLegacyTaskBundleCtesSql()
    {
        return
            $"""
            {BuildEligibleTaskSessionsCteSql()},
            task_title_keys AS MATERIALIZED (
                SELECT
                    provider,
                    LOWER(session_id) AS session_key,
                    MAX(NULLIF(TRIM(manual_alias), '')) AS manual_alias,
                    MAX(NULLIF(TRIM(official_title), '')) AS official_title
                FROM session_titles
                GROUP BY provider, LOWER(session_id)
            ),
            task_descendants(
                provider,
                member_session_id,
                member_session_key,
                task_id,
                task_key,
                depth,
                visited_path) AS MATERIALIZED (
                SELECT
                    roots.provider,
                    roots.session_id,
                    roots.session_key,
                    roots.session_id,
                    roots.session_key,
                    0,
                    '|' || roots.session_key || '|'
                FROM eligible_task_sessions AS roots
                WHERE COALESCE(roots.session_kind, 'root') = 'root'

                UNION ALL

                SELECT
                    children.provider,
                    children.session_id,
                    LOWER(children.session_id),
                    task_descendants.task_id,
                    task_descendants.task_key,
                    task_descendants.depth + 1,
                    task_descendants.visited_path
                        || LOWER(children.session_id) || '|'
                FROM task_descendants
                CROSS JOIN sessions AS children
                    INDEXED BY ix_sessions_quality_parent_key
                WHERE children.quality_epoch = $quality_epoch
                  AND children.provider = task_descendants.provider
                  AND LOWER(children.parent_session_id)
                      = task_descendants.member_session_key
                  AND task_descendants.depth < 32
                  AND NOT {BuildHistoricalGhostEligibilitySql("children")}
                  AND INSTR(
                        task_descendants.visited_path,
                        '|' || LOWER(children.session_id) || '|') = 0
            ),
            task_member_candidates AS MATERIALIZED (
                SELECT
                    task_descendants.provider,
                    task_descendants.member_session_id,
                    task_descendants.member_session_key,
                    task_descendants.task_id,
                    task_descendants.task_key,
                    0 AS unresolved_parent,
                    CASE
                        WHEN task_descendants.member_session_key
                             <> task_descendants.task_key
                            THEN 1
                        ELSE 0
                    END AS is_auxiliary,
                    0 AS candidate_rank,
                    task_descendants.depth
                FROM task_descendants

                UNION ALL

                SELECT
                    members.provider,
                    members.session_id,
                    members.session_key,
                    members.session_id,
                    members.session_key,
                    CASE
                        WHEN COALESCE(members.session_kind, 'root') <> 'root'
                            THEN 1
                        ELSE 0
                    END AS unresolved_parent,
                    0 AS is_auxiliary,
                    1 AS candidate_rank,
                    0 AS depth
                FROM eligible_task_sessions AS members
            ),
            ranked_task_members AS MATERIALIZED (
                SELECT
                    task_member_candidates.*,
                    ROW_NUMBER() OVER (
                        PARTITION BY provider, member_session_key
                        ORDER BY
                            candidate_rank,
                            depth,
                            member_session_id,
                            task_id
                    ) AS member_rank
                FROM task_member_candidates
            ),
            task_members AS MATERIALIZED (
                SELECT
                    provider,
                    member_session_id,
                    member_session_key,
                    task_id,
                    task_key,
                    unresolved_parent,
                    is_auxiliary
                FROM ranked_task_members
                WHERE member_rank = 1
            ),
            task_ids AS MATERIALIZED (
                SELECT
                    provider,
                    task_key,
                    MIN(task_id) AS task_id,
                    MAX(unresolved_parent) AS unresolved_parent
                FROM task_members
                GROUP BY provider, task_key
            ),
            task_roots AS MATERIALIZED (
                SELECT
                    task_ids.provider,
                    task_ids.task_id,
                    task_ids.task_key,
                    task_ids.unresolved_parent,
                    roots.started_at AS task_started_at,
                    roots.last_event_at AS task_last_event_at,
                    roots.project_path AS task_project_path,
                    roots.project_name AS task_project_name,
                    roots.thread_source AS task_thread_source,
                    roots.agent_nickname AS task_agent_nickname,
                    roots.agent_role AS task_agent_role,
                    roots.agent_path AS task_agent_path,
                    roots.agent_depth AS task_agent_depth,
                    COALESCE(
                        titles.manual_alias,
                        titles.official_title)
                        AS task_title,
                    {BuildTaskVisibilitySql(
                        "roots",
                        "titles",
                        "task_ids.unresolved_parent")}
                        AS task_visibility,
                    tokenscope_project_id(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS task_project_id,
                    tokenscope_project_display_name(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS canonical_project_name,
                    tokenscope_project_observed_path(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS project_observed_path,
                    tokenscope_project_source(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS project_source,
                    tokenscope_project_confidence(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS project_confidence,
                    tokenscope_repository_id(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS repository_id,
                    tokenscope_repository_display_name(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS repository_display_name,
                    tokenscope_worktree_id(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS worktree_id,
                    tokenscope_worktree_display_name(
                        roots.project_path,
                        roots.project_name,
                        task_ids.task_id) AS worktree_display_name
                FROM task_ids
                LEFT JOIN eligible_task_sessions AS roots
                    ON roots.provider = task_ids.provider
                   AND roots.session_key = task_ids.task_key
                LEFT JOIN task_title_keys AS titles
                    ON titles.provider = task_ids.provider
                   AND titles.session_key = task_ids.task_key
            )
            """;
    }
}
