using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const char TagSeparator = '\u001f';

    private static async Task InitializeSessionCatalogSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS project_aliases (
                project_id TEXT PRIMARY KEY,
                display_alias TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS session_tags (
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                tag TEXT NOT NULL COLLATE NOCASE,
                created_at TEXT NOT NULL,
                PRIMARY KEY (provider, session_id, tag),
                FOREIGN KEY (provider, session_id)
                    REFERENCES sessions(provider, session_id)
                    ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS ix_session_tags_tag
                ON session_tags(tag, provider, session_id);

            CREATE TABLE IF NOT EXISTS project_tags (
                project_id TEXT NOT NULL,
                tag TEXT NOT NULL COLLATE NOCASE,
                created_at TEXT NOT NULL,
                PRIMARY KEY (project_id, tag)
            );

            CREATE INDEX IF NOT EXISTS ix_project_tags_tag
                ON project_tags(tag, project_id);

            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<SessionCatalogPage> GetSessionCatalogAsync(
        SessionCatalogQuery query,
        CancellationToken cancellationToken = default)
    {
        return GetSessionCatalogCoreAsync(
            query,
            prelimitRecentSessions: false,
            skipTotalCount: false,
            prelimitProviderFilter: null,
            allowDerivedReadModel: true,
            cancellationToken: cancellationToken);
    }

    private Task<SessionCatalogPage> GetRecentSessionCatalogAsync(
        SessionCatalogQuery query,
        string? providerFilter,
        bool allowDerivedReadModel,
        CancellationToken cancellationToken)
    {
        return GetSessionCatalogCoreAsync(
            query,
            prelimitRecentSessions: true,
            skipTotalCount: true,
            prelimitProviderFilter: providerFilter,
            allowDerivedReadModel: allowDerivedReadModel,
            cancellationToken: cancellationToken);
    }

    private async Task<SessionCatalogPage> GetSessionCatalogCoreAsync(
        SessionCatalogQuery query,
        bool prelimitRecentSessions,
        bool skipTotalCount,
        string? prelimitProviderFilter,
        bool allowDerivedReadModel,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var normalized = NormalizeSessionQuery(query);

        await using var connection = await OpenAsync(cancellationToken);
        var useDerivedReadModel = allowDerivedReadModel
            && await EnsureDerivedReadModelsReadyAsync(
                connection,
                cancellationToken);
        await using var derivedReadSnapshot =
            allowDerivedReadModel
                ? await TryOpenDerivedReadSnapshotAsync(
                    connection,
                    useDerivedReadModel,
                    cancellationToken)
                : null;
        useDerivedReadModel = derivedReadSnapshot is not null;
        if (!useDerivedReadModel)
        {
            RegisterProjectIdentityFunctions(connection);
        }
        connection.CreateFunction<string?, string?>(
            "tokenscope_path_leaf",
            static path =>
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return null;
                }

                var normalized = path.Trim().TrimEnd('\\', '/');
                var separator = normalized.LastIndexOfAny(['\\', '/']);
                return separator >= 0 && separator + 1 < normalized.Length
                    ? normalized[(separator + 1)..]
                    : normalized;
            },
            isDeterministic: true);
        if (normalized.IncludeDerivedTitle)
        {
            connection.CreateFunction<string?, string?>(
                "tokenscope_derive_session_title",
                DeriveSessionTitle,
                isDeterministic: true);
        }

        var prelimitCatalogPage =
            !prelimitRecentSessions
            && CanPrelimitSessionCatalogPage(normalized);
        var fastCatalogCount = CanUseFastSessionCatalogCount(normalized);
        var titleExpression = normalized.IncludeDerivedTitle
            ?
            """
            (
                SELECT tokenscope_derive_session_title(messages.content)
                FROM messages INDEXED BY ix_messages_quality_session_role_time
                WHERE messages.provider = sessions.provider
                  AND messages.session_id = sessions.session_id
                  AND messages.quality_epoch = $quality_epoch
                  AND messages.role = 'user'
                  AND tokenscope_derive_session_title(messages.content) IS NOT NULL
                ORDER BY messages.observed_at, messages.rowid
                LIMIT 1
            )
            """
            : "NULL";
        var includeExactDelta = normalized.IncludeExactDelta
            || normalized.Sort == "exactDelta";
        var computeExactDeltaInCatalog = includeExactDelta
            && normalized.Sort == "exactDelta";
        var computeTagTextInCatalog = normalized.Filter is not null;
        var catalogCte = BuildSessionCatalogCte(
            titleExpression,
            normalized.IncludeHistoricalGhosts,
            prelimitRecentSessions,
            prelimitCatalogPage,
            normalized.CatalogScope,
            normalized.Direction,
            normalized.TaskVisibility,
            normalized.VisibleTitledOnly,
            computeExactDeltaInCatalog,
            computeTagTextInCatalog,
            useDerivedReadModel,
            prelimitProviderFilter);
        var whereClause = BuildSessionCatalogWhereClause(normalized);
        var orderBy = ResolveSessionOrderBy(normalized);

        long total = 0;
        if (!skipTotalCount)
        {
            await using var countCommand = connection.CreateCommand();
            countCommand.CommandText = fastCatalogCount
                ? BuildFastSessionCatalogCountSql(
                    normalized,
                    useDerivedReadModel)
                : $"{BuildSessionCatalogCte(
                    titleExpression,
                    normalized.IncludeHistoricalGhosts,
                    prelimitRecentSessions: false,
                    prelimitCatalogPage: false,
                    normalized.CatalogScope,
                    normalized.Direction,
                    normalized.TaskVisibility,
                    normalized.VisibleTitledOnly,
                    computeExactDeltaInCatalog: false,
                    computeTagTextInCatalog,
                    useDerivedReadModel,
                    prelimitProviderFilter: null)}\n"
                    + $"SELECT COUNT(*) FROM catalog\n{whereClause};";
            AddSessionQueryParameters(countCommand, normalized);
            total = Convert.ToInt64(
                await countCommand.ExecuteScalarAsync(cancellationToken));
        }

        var finalExactDeltaExpression = !includeExactDelta
            ? "NULL"
            : computeExactDeltaInCatalog
                ? "exact_delta_tokens"
                : BuildPageExactDeltaSql("catalog");
        var finalProjectTagsExpression = computeTagTextInCatalog
            ? "project_tags_text"
            : BuildPageProjectTagsSql("catalog");
        var finalAllTagsExpression = computeTagTextInCatalog
            ? "all_tags_text"
            : BuildPageAllTagsSql("catalog");
        var finalChildCountExpression = BuildPageChildCountSql(
            "catalog",
            normalized.IncludeHistoricalGhosts);
        var archivedAndOther = normalized.VisibleTitledOnly
            && normalized.IncludeActivityAggregate
            ? await ReadArchivedAndOtherActivityAsync(
                connection,
                useDerivedReadModel,
                cancellationToken)
            : null;

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            {catalogCte}
            SELECT
                provider,
                session_id,
                stored_project_name,
                project_path,
                model,
                started_at,
                last_event_at,
                input_tokens,
                cached_input_tokens,
                cache_write_input_tokens,
                output_tokens,
                reasoning_output_tokens,
                total_tokens,
                last_input_tokens,
                last_cached_input_tokens,
                last_cache_write_input_tokens,
                last_output_tokens,
                last_reasoning_output_tokens,
                last_total_tokens,
                context_window,
                coverage,
                provenance,
                {finalExactDeltaExpression} AS exact_delta_tokens,
                parent_session_id,
                session_kind,
                thread_source,
                agent_nickname,
                agent_role,
                agent_path,
                agent_depth,
                {finalChildCountExpression} AS child_session_count,
                derived_title,
                display_title,
                prompt_preview,
                title_provenance,
                title_updated_at,
                project_id,
                repository_id,
                canonical_project_name,
                display_alias,
                worktree_display_alias,
                repository_display_alias,
                {finalProjectTagsExpression} AS project_tags_text,
                {finalAllTagsExpression} AS all_tags_text,
                official_title,
                official_title_provenance,
                official_title_updated_at,
                task_visibility,
                source_lifecycle_state,
                attribution_contract_version,
                project_observed_path,
                project_source,
                project_confidence,
                repository_display_name,
                worktree_id,
                worktree_display_name
            FROM catalog
            {whereClause}
            ORDER BY {orderBy} {normalized.Direction.ToUpperInvariant()},
                     last_event_at DESC,
                     session_id ASC
            LIMIT $limit OFFSET $result_offset;
            """;
        AddSessionQueryParameters(command, normalized);
        if (prelimitProviderFilter is not null)
        {
            AddParameter(command, "$source_provider", prelimitProviderFilter);
        }
        AddParameter(command, "$limit", normalized.Limit);
        if (prelimitRecentSessions || prelimitCatalogPage)
        {
            AddParameter(
                command,
                "$source_offset",
                prelimitCatalogPage ? normalized.Offset : 0);
        }

        AddParameter(
            command,
            "$result_offset",
            prelimitCatalogPage ? 0 : normalized.Offset);

        var result = new List<SessionListItem>(normalized.Limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var provider = reader.GetString(0);
            var sessionId = reader.GetString(1);
            var storedProjectName = reader.IsDBNull(2) ? null : reader.GetString(2);
            var projectPath = reader.IsDBNull(3) ? null : reader.GetString(3);
            var project = reader.IsDBNull(49)
                ? ResolveProject(projectPath, storedProjectName, sessionId)
                : new ProjectIdentity(
                    reader.GetString(36),
                    reader.GetString(38),
                    reader.IsDBNull(50) ? null : reader.GetString(50),
                    reader.GetString(51),
                    reader.GetString(52))
                {
                    CanonicalDisplayName = reader.GetString(38),
                    RepositoryId = reader.IsDBNull(37) ? null : reader.GetString(37),
                    RepositoryDisplayName = reader.IsDBNull(53)
                        ? null
                        : reader.GetString(53),
                    WorktreeId = reader.IsDBNull(54) ? null : reader.GetString(54),
                    WorktreeDisplayName = reader.IsDBNull(55)
                        ? null
                        : reader.GetString(55)
                };
            var displayAlias = reader.IsDBNull(39) ? null : reader.GetString(39);
            var worktreeDisplayAlias =
                reader.IsDBNull(40) ? null : reader.GetString(40);
            var repositoryDisplayAlias =
                reader.IsDBNull(41) ? null : reader.GetString(41);
            var projectTags = ParseTags(reader, 42);
            project = project with
            {
                CanonicalDisplayName = project.DisplayName,
                DisplayName = displayAlias ?? project.DisplayName,
                DisplayAlias = displayAlias,
                WorktreeDisplayAlias = worktreeDisplayAlias,
                RepositoryDisplayAlias = repositoryDisplayAlias,
                Tags = projectTags
            };

            long? contextWindow = reader.IsDBNull(19) ? null : reader.GetInt64(19);
            var lastUsage = reader.IsDBNull(13)
                ? null
                : ReadTokenUsage(reader, 13);
            double? contextEstimate = null;
            if (contextWindow > 0 && lastUsage is not null)
            {
                contextEstimate = Math.Clamp(
                    lastUsage.InputTokens * 100.0 / contextWindow.Value,
                    0,
                    100);
            }

            result.Add(
                new SessionListItem(
                    provider,
                    sessionId,
                    displayAlias ?? project.DisplayName,
                    projectPath,
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5)),
                    DateTimeOffset.Parse(reader.GetString(6)),
                    ReadTokenUsage(reader, 7),
                    lastUsage,
                    contextWindow,
                    contextEstimate,
                    reader.GetString(20),
                    Enum.Parse<ProvenanceGrade>(reader.GetString(21)))
                {
                    Project = project,
                    ExactDeltaTokens = reader.IsDBNull(22) ? null : reader.GetInt64(22),
                    ParentSessionId = reader.IsDBNull(23) ? null : reader.GetString(23),
                    SessionKind = reader.GetString(24),
                    TaskVisibility = reader.GetString(47),
                    SourceScope = reader.GetString(48),
                    ThreadSource = reader.IsDBNull(25) ? null : reader.GetString(25),
                    AgentNickname = reader.IsDBNull(26) ? null : reader.GetString(26),
                    AgentRole = reader.IsDBNull(27) ? null : reader.GetString(27),
                    AgentPath = reader.IsDBNull(28) ? null : reader.GetString(28),
                    AgentDepth = reader.IsDBNull(29) ? null : reader.GetInt32(29),
                    ChildSessionCount = reader.GetInt32(30),
                    DerivedTitle = reader.IsDBNull(31) ? null : reader.GetString(31),
                    DisplayTitle = reader.IsDBNull(32) ? null : reader.GetString(32),
                    OfficialTitle = reader.IsDBNull(44) ? null : reader.GetString(44),
                    OfficialTitleProvenance =
                        reader.IsDBNull(45) ? null : reader.GetString(45),
                    OfficialTitleUpdatedAt = reader.IsDBNull(46)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(46)),
                    PromptPreview = reader.IsDBNull(33) ? null : reader.GetString(33),
                    TitleProvenance = reader.IsDBNull(34) ? null : reader.GetString(34),
                    TitleUpdatedAt = reader.IsDBNull(35)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(35)),
                    Tags = ParseTags(reader, 43)
                });
        }

        return new SessionCatalogPage(
            result,
            normalized.Offset,
            normalized.Limit,
            skipTotalCount ? result.Count : total,
            normalized.Sort,
            normalized.Direction)
        {
            Scope = normalized.CatalogScope,
            ArchivedAndOther = archivedAndOther
        };
    }

    public async Task<IReadOnlyList<ProjectAliasEntry>> GetProjectAliasesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT project_id, display_alias, updated_at
            FROM project_aliases
            ORDER BY display_alias COLLATE NOCASE, project_id;
            """;
        var result = new List<ProjectAliasEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new ProjectAliasEntry(
                    reader.GetString(0),
                    reader.GetString(1),
                    DateTimeOffset.Parse(reader.GetString(2))));
        }

        return result;
    }

    public async Task SetProjectAliasAsync(
        string projectId,
        string displayAlias,
        CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId);
        displayAlias = NormalizeDisplayAlias(displayAlias);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO project_aliases(project_id, display_alias, updated_at)
            VALUES($project_id, $display_alias, $updated_at)
            ON CONFLICT(project_id) DO UPDATE SET
                display_alias = excluded.display_alias,
                updated_at = excluded.updated_at;
            """;
        AddParameter(command, "$project_id", projectId);
        AddParameter(command, "$display_alias", displayAlias);
        AddParameter(
            command,
            "$updated_at",
            DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteProjectAliasAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM project_aliases WHERE project_id = $project_id;";
        AddParameter(command, "$project_id", projectId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<string>> GetSessionTagsAsync(
        string provider,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        provider = NormalizeProvider(provider);
        sessionId = NormalizeSessionId(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT tag
            FROM session_tags
            WHERE provider = $provider AND session_id = $session_id
            ORDER BY tag COLLATE NOCASE;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        return await ReadTagsAsync(command, cancellationToken);
    }

    public async Task<bool> AddSessionTagAsync(
        string provider,
        string sessionId,
        string tag,
        CancellationToken cancellationToken = default)
    {
        provider = NormalizeProvider(provider);
        sessionId = NormalizeSessionId(sessionId);
        tag = NormalizeTag(tag);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO session_tags(provider, session_id, tag, created_at)
            SELECT $provider, $session_id, $tag, $created_at
            WHERE EXISTS (
                SELECT 1
                FROM sessions
                WHERE provider = $provider
                  AND session_id = $session_id
                  AND quality_epoch = $quality_epoch
            )
            ON CONFLICT(provider, session_id, tag) DO UPDATE SET
                created_at = session_tags.created_at;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$tag", tag);
        AddParameter(command, "$created_at", DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> RemoveSessionTagAsync(
        string provider,
        string sessionId,
        string tag,
        CancellationToken cancellationToken = default)
    {
        provider = NormalizeProvider(provider);
        sessionId = NormalizeSessionId(sessionId);
        tag = NormalizeTag(tag);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM session_tags
            WHERE provider = $provider AND session_id = $session_id AND tag = $tag;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$session_id", sessionId);
        AddParameter(command, "$tag", tag);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<string>> GetProjectTagsAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT tag
            FROM project_tags
            WHERE project_id = $project_id
            ORDER BY tag COLLATE NOCASE;
            """;
        AddParameter(command, "$project_id", projectId);
        return await ReadTagsAsync(command, cancellationToken);
    }

    public async Task<bool> AddProjectTagAsync(
        string projectId,
        string tag,
        CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId);
        tag = NormalizeTag(tag);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO project_tags(project_id, tag, created_at)
            VALUES($project_id, $tag, $created_at)
            ON CONFLICT(project_id, tag) DO NOTHING;
            """;
        AddParameter(command, "$project_id", projectId);
        AddParameter(command, "$tag", tag);
        AddParameter(command, "$created_at", DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> RemoveProjectTagAsync(
        string projectId,
        string tag,
        CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId);
        tag = NormalizeTag(tag);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM project_tags
            WHERE project_id = $project_id AND tag = $tag;
            """;
        AddParameter(command, "$project_id", projectId);
        AddParameter(command, "$tag", tag);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<TagSummary>> GetTagSummariesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            WITH tags AS (
                SELECT tag, COUNT(*) AS session_count, 0 AS project_count
                FROM session_tags
                GROUP BY tag
                UNION ALL
                SELECT tag, 0 AS session_count, COUNT(*) AS project_count
                FROM project_tags
                GROUP BY tag
            )
            SELECT tag, SUM(session_count), SUM(project_count)
            FROM tags
            GROUP BY tag
            ORDER BY tag COLLATE NOCASE;
            """;
        var result = new List<TagSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new TagSummary(
                    reader.GetString(0),
                    reader.GetInt64(1),
                    reader.GetInt64(2)));
        }

        return result;
    }

    private static string BuildPageExactDeltaSql(string sessionAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        return
            $"""
            CASE WHEN {sessionAlias}.provider = 'codex' THEN (
                SELECT SUM(page_usage.delta_total_tokens)
                FROM ({BuildCodexUsageRowsSql(sessionIdExpression: sessionAlias + ".session_id")}) AS page_usage
            ) ELSE (
                SELECT SUM(page_samples.delta_total_tokens)
                FROM token_samples AS page_samples
                    INDEXED BY ix_token_samples_quality_session_time
                WHERE page_samples.provider = {sessionAlias}.provider
                  AND page_samples.session_id = {sessionAlias}.session_id
                  AND page_samples.quality_epoch = $quality_epoch
                  AND page_samples.is_baseline = 0
                  AND {BuildCanonicalExactTokenEligibilitySql("page_samples")}
                  AND page_samples.delta_total_tokens IS NOT NULL
            ) END
            """;
    }

    private static string BuildPageChildCountSql(
        string sessionAlias,
        bool includeHistoricalGhosts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        var ghostExclusion = includeHistoricalGhosts
            ? string.Empty
            : $"AND NOT {BuildHistoricalGhostEligibilitySql("page_children")}";
        return
            $"""
            (
                SELECT COUNT(*)
                FROM sessions AS page_children
                WHERE page_children.provider = {sessionAlias}.provider
                  AND page_children.parent_session_id = {sessionAlias}.session_id
                  AND page_children.quality_epoch = $quality_epoch
                  {ghostExclusion}
            )
            """;
    }

    private static string BuildPageProjectTagsSql(string sessionAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        return
            $"""
            (
                SELECT group_concat(page_project_tag.tag, char(31))
                FROM (
                    SELECT DISTINCT tag
                    FROM project_tags
                    WHERE project_id = {sessionAlias}.project_id
                       OR project_id = {sessionAlias}.worktree_id
                       OR project_id = {sessionAlias}.repository_id
                    ORDER BY tag COLLATE NOCASE
                ) AS page_project_tag
            )
            """;
    }

    private static string BuildPageAllTagsSql(string sessionAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        return
            $"""
            (
                SELECT group_concat(page_all_tag.tag, char(31))
                FROM (
                    SELECT tag
                    FROM session_tags
                    WHERE provider = {sessionAlias}.provider
                      AND session_id = {sessionAlias}.session_id
                    UNION
                    SELECT tag
                    FROM project_tags
                    WHERE project_id = {sessionAlias}.project_id
                       OR project_id = {sessionAlias}.worktree_id
                       OR project_id = {sessionAlias}.repository_id
                    ORDER BY tag COLLATE NOCASE
                ) AS page_all_tag
            )
            """;
    }

    private static string BuildSessionCatalogCte(
        string titleExpression,
        bool includeHistoricalGhosts,
        bool prelimitRecentSessions,
        bool prelimitCatalogPage,
        string catalogScope,
        string direction,
        string? taskVisibility,
        bool visibleTitledOnly,
        bool computeExactDeltaInCatalog,
        bool computeTagTextInCatalog,
        bool useDerivedReadModel,
        string? prelimitProviderFilter)
    {
        var prelimitSessions = prelimitRecentSessions || prelimitCatalogPage;
        var pageSessionsIndex = prelimitProviderFilter is null
            ? "ix_sessions_last_event"
            : "ix_sessions_quality_last_event";
        var pageProviderPredicate = prelimitProviderFilter is null
            ? string.Empty
            : "AND page_sessions.provider = $source_provider";
        var pageGhostExclusion = includeHistoricalGhosts
            ? string.Empty
            : $"AND NOT {BuildHistoricalGhostEligibilitySql("page_sessions")}";
        var pageTitleJoin = taskVisibility is null && !visibleTitledOnly
            ? string.Empty
            :
            """
            LEFT JOIN session_titles AS page_titles
              ON page_titles.provider = page_sessions.provider
             AND page_titles.session_id = page_sessions.session_id
            """;
        var pageAttributionJoin = useDerivedReadModel
            ?
            """
            INNER JOIN session_attribution_read_model AS page_attribution
              ON page_attribution.provider = page_sessions.provider
             AND page_attribution.session_id = page_sessions.session_id
             AND page_attribution.quality_epoch = $quality_epoch
             AND page_attribution.contract_version = $attribution_contract
            """
            : string.Empty;
        var pageVisibilityPredicate = BuildCatalogTaskVisibilityPredicate(
            "page_sessions",
            "page_titles",
            taskVisibility,
            useDerivedReadModel ? "page_attribution" : null);
        var pageVisibleTitlePredicate = visibleTitledOnly
            ? BuildVisibleTitledActivityPredicate(
                "page_sessions",
                "page_titles",
                useDerivedReadModel ? "page_attribution" : null)
            : "1 = 1";
        var pageKeysCte = prelimitSessions
            ?
            $"""
            page_keys AS MATERIALIZED (
                SELECT
                    page_sessions.provider,
                    page_sessions.session_id
                FROM sessions AS page_sessions
                    INDEXED BY {pageSessionsIndex}
                {pageAttributionJoin}
                {pageTitleJoin}
                WHERE page_sessions.quality_epoch = $quality_epoch
                  {pageProviderPredicate}
                  {pageGhostExclusion}
                  AND {BuildCatalogScopeSourcePredicate(
                      "page_sessions",
                      catalogScope,
                      useDerivedReadModel ? "page_attribution" : null)}
                  AND {pageVisibilityPredicate}
                  AND {pageVisibleTitlePredicate}
                ORDER BY page_sessions.last_event_at {direction.ToUpperInvariant()},
                         page_sessions.session_id ASC
                LIMIT $limit OFFSET $source_offset
            ),
            """
            : string.Empty;
        var sessionsSource = prelimitSessions
            ?
            """
            page_keys
            INNER JOIN sessions
              ON sessions.provider = page_keys.provider
             AND sessions.session_id = page_keys.session_id
            """
            : "sessions";
        var selectedTitleJoin = prelimitSessions
            || (taskVisibility is null && !visibleTitledOnly)
            ? string.Empty
            :
            """
            LEFT JOIN session_titles AS selected_titles
              ON selected_titles.provider = sessions.provider
             AND selected_titles.session_id = sessions.session_id
            """;
        var selectedAttributionJoin = useDerivedReadModel
            ?
            """
            INNER JOIN session_attribution_read_model AS selected_attribution
              ON selected_attribution.provider = sessions.provider
             AND selected_attribution.session_id = sessions.session_id
             AND selected_attribution.quality_epoch = $quality_epoch
             AND selected_attribution.contract_version = $attribution_contract
            """
            : string.Empty;
        var selectedGhostExclusion = includeHistoricalGhosts
            ? string.Empty
            : $"AND NOT {BuildHistoricalGhostEligibilitySql("sessions")}";
        var selectedVisibilityPredicate = BuildCatalogTaskVisibilityPredicate(
            "sessions",
            "selected_titles",
            taskVisibility,
            useDerivedReadModel ? "selected_attribution" : null);
        var selectedVisibleTitlePredicate = visibleTitledOnly
            ? BuildVisibleTitledActivityPredicate(
                "sessions",
                "selected_titles",
                useDerivedReadModel ? "selected_attribution" : null)
            : "1 = 1";
        var sessionsSelectionFilter = prelimitSessions
            ? string.Empty
            :
            $"""
            WHERE sessions.quality_epoch = $quality_epoch
              {selectedGhostExclusion}
              AND {BuildCatalogScopeSourcePredicate(
                  "sessions",
                  catalogScope,
                  useDerivedReadModel ? "selected_attribution" : null)}
              AND {selectedVisibilityPredicate}
              AND {selectedVisibleTitlePredicate}
            """;
        var catalogExactDeltaExpression = computeExactDeltaInCatalog
            ? BuildPageExactDeltaSql("sessions")
            : "NULL";
        var catalogProjectTagsExpression = computeTagTextInCatalog
            ? BuildPageProjectTagsSql("raw_catalog")
            : "NULL";
        var catalogAllTagsExpression = computeTagTextInCatalog
            ? BuildPageAllTagsSql("raw_catalog")
            : "NULL";
        return
            $"""
            {(useDerivedReadModel ? "WITH" : "WITH RECURSIVE")} {pageKeysCte}catalog_selected_sessions AS MATERIALIZED (
                SELECT sessions.*
                FROM {sessionsSource}
                {selectedAttributionJoin}
                {selectedTitleJoin}
                {sessionsSelectionFilter}
            ),
            {(useDerivedReadModel ? BuildDerivedCatalogTaskRootCte() : BuildLegacyCatalogTaskRootCtes())},
            raw_catalog AS (
                SELECT
                    sessions.provider,
                    sessions.session_id,
                    sessions.source_path,
                    COALESCE(
                        catalog_task_root.task_project_name,
                        sessions.project_name) AS stored_project_name,
                    COALESCE(
                        catalog_task_root.task_project_path,
                        sessions.project_path) AS project_path,
                    sessions.model,
                    sessions.started_at,
                    sessions.last_event_at,
                    sessions.input_tokens,
                    sessions.cached_input_tokens,
                    sessions.cache_write_input_tokens,
                    sessions.output_tokens,
                    sessions.reasoning_output_tokens,
                    sessions.total_tokens,
                    sessions.last_input_tokens,
                    sessions.last_cached_input_tokens,
                    sessions.last_cache_write_input_tokens,
                    sessions.last_output_tokens,
                    sessions.last_reasoning_output_tokens,
                    sessions.last_total_tokens,
                    sessions.context_window,
                    sessions.coverage,
                    sessions.provenance,
                    {catalogExactDeltaExpression} AS exact_delta_tokens,
                    sessions.parent_session_id,
                    sessions.session_kind,
                    {(useDerivedReadModel
                        ? "catalog_attribution.session_visibility"
                        : BuildTaskVisibilitySql(
                            "sessions",
                            "session_titles",
                            "0",
                            "CASE WHEN COALESCE(sessions.session_kind, 'root') "
                            + "<> 'root' THEN 1 ELSE 0 END"))}
                        AS task_visibility,
                    sessions.thread_source,
                    sessions.agent_nickname,
                    sessions.agent_role,
                    sessions.agent_path,
                    tokenscope_path_leaf(sessions.agent_path)
                        AS agent_path_leaf,
                    sessions.agent_depth,
                    NULL AS child_session_count,
                    {titleExpression} AS prompt_preview,
                    NULLIF(TRIM(session_titles.manual_alias), '') AS manual_alias,
                    NULLIF(TRIM(session_titles.official_title), '') AS official_title,
                    CASE
                        WHEN NULLIF(TRIM(session_titles.official_title), '') IS NOT NULL
                            THEN COALESCE(
                                session_titles.official_source,
                                'codex_session_index')
                        ELSE NULL
                    END AS official_title_provenance,
                    CASE
                        WHEN NULLIF(TRIM(session_titles.official_title), '') IS NOT NULL
                            THEN session_titles.official_updated_at
                        ELSE NULL
                    END AS official_title_updated_at,
                    COALESCE(
                        NULLIF(TRIM(session_titles.manual_alias), ''),
                        NULLIF(TRIM(session_titles.official_title), '')
                    ) AS display_title,
                    CASE
                        WHEN NULLIF(TRIM(session_titles.manual_alias), '') IS NOT NULL
                            THEN 'manual_alias'
                        WHEN NULLIF(TRIM(session_titles.official_title), '') IS NOT NULL
                            THEN session_titles.official_source
                        ELSE NULL
                    END AS stored_title_provenance,
                    CASE
                        WHEN NULLIF(TRIM(session_titles.manual_alias), '') IS NOT NULL
                            THEN session_titles.manual_alias_updated_at
                        WHEN NULLIF(TRIM(session_titles.official_title), '') IS NOT NULL
                            THEN session_titles.official_updated_at
                        ELSE NULL
                    END AS title_updated_at,
                    {(useDerivedReadModel
                        ? "catalog_attribution.project_id"
                        : "tokenscope_project_id(COALESCE(catalog_task_root.task_project_path, sessions.project_path), COALESCE(catalog_task_root.task_project_name, sessions.project_name), COALESCE(catalog_task_root.task_id, sessions.session_id))")}
                        AS project_id,
                    {(useDerivedReadModel
                        ? "catalog_attribution.repository_id"
                        : "tokenscope_repository_id(COALESCE(catalog_task_root.task_project_path, sessions.project_path), COALESCE(catalog_task_root.task_project_name, sessions.project_name), COALESCE(catalog_task_root.task_id, sessions.session_id))")}
                        AS repository_id,
                    {(useDerivedReadModel
                        ? "catalog_attribution.worktree_id"
                        : "tokenscope_worktree_id(COALESCE(catalog_task_root.task_project_path, sessions.project_path), COALESCE(catalog_task_root.task_project_name, sessions.project_name), COALESCE(catalog_task_root.task_id, sessions.session_id))")}
                        AS worktree_id,
                    {(useDerivedReadModel
                        ? "catalog_attribution.canonical_project_name"
                        : "tokenscope_project_display_name(COALESCE(catalog_task_root.task_project_path, sessions.project_path), COALESCE(catalog_task_root.task_project_name, sessions.project_name), COALESCE(catalog_task_root.task_id, sessions.session_id))")}
                        AS canonical_project_name,
                    {(useDerivedReadModel
                        ? "catalog_attribution.source_scope"
                        : BuildCatalogSourceStateSql("sessions"))}
                        AS source_lifecycle_state,
                    {(useDerivedReadModel
                        ? "catalog_attribution.contract_version"
                        : "NULL")}
                        AS attribution_contract_version,
                    {(useDerivedReadModel
                        ? "catalog_attribution.project_observed_path"
                        : "NULL")}
                        AS project_observed_path,
                    {(useDerivedReadModel
                        ? "catalog_attribution.project_source"
                        : "NULL")}
                        AS project_source,
                    {(useDerivedReadModel
                        ? "catalog_attribution.project_confidence"
                        : "NULL")}
                        AS project_confidence,
                    {(useDerivedReadModel
                        ? "catalog_attribution.repository_display_name"
                        : "NULL")}
                        AS repository_display_name,
                    {(useDerivedReadModel
                        ? "catalog_attribution.worktree_display_name"
                        : "NULL")}
                        AS worktree_display_name
                FROM catalog_selected_sessions AS sessions
                LEFT JOIN session_titles
                  ON session_titles.provider = sessions.provider
                 AND session_titles.session_id = sessions.session_id
                LEFT JOIN catalog_task_roots AS catalog_task_root
                  ON catalog_task_root.provider = sessions.provider
                 AND catalog_task_root.member_session_id = sessions.session_id
                {(useDerivedReadModel
                    ? "INNER JOIN session_attribution_read_model AS catalog_attribution ON catalog_attribution.provider = sessions.provider AND catalog_attribution.session_id = sessions.session_id AND catalog_attribution.quality_epoch = $quality_epoch AND catalog_attribution.contract_version = $attribution_contract"
                    : string.Empty)}
            ),
            catalog AS (
                SELECT
                    raw_catalog.*,
                    COALESCE(raw_catalog.display_title, raw_catalog.prompt_preview)
                        AS derived_title,
                    CASE
                        WHEN raw_catalog.display_title IS NOT NULL
                            THEN raw_catalog.stored_title_provenance
                        WHEN raw_catalog.prompt_preview IS NOT NULL
                            THEN 'derived'
                        ELSE NULL
                    END AS title_provenance,
                    COALESCE(
                        project_alias.display_alias,
                        worktree_alias.display_alias,
                        repository_alias.display_alias)
                        AS display_alias,
                    worktree_alias.display_alias AS worktree_display_alias,
                    repository_alias.display_alias AS repository_display_alias,
                    COALESCE(
                        project_alias.display_alias,
                        worktree_alias.display_alias,
                        repository_alias.display_alias,
                        raw_catalog.canonical_project_name)
                        AS effective_project_name,
                    {catalogProjectTagsExpression} AS project_tags_text,
                    {catalogAllTagsExpression} AS all_tags_text
                FROM raw_catalog
                LEFT JOIN project_aliases AS project_alias
                  ON project_alias.project_id = raw_catalog.project_id
                LEFT JOIN project_aliases AS worktree_alias
                  ON worktree_alias.project_id = raw_catalog.worktree_id
                LEFT JOIN project_aliases AS repository_alias
                  ON repository_alias.project_id = raw_catalog.repository_id
            )
            """;
    }

    private static string BuildLegacyCatalogTaskRootCtes()
    {
        return
            """
            catalog_ancestor_chain(
                provider,
                member_session_id,
                ancestor_session_id,
                parent_key,
                ancestor_kind,
                task_project_path,
                task_project_name,
                depth,
                visited_path) AS MATERIALIZED (
                SELECT
                    selected.provider,
                    selected.session_id,
                    selected.session_id,
                    LOWER(selected.parent_session_id),
                    COALESCE(selected.session_kind, 'root'),
                    selected.project_path,
                    selected.project_name,
                    0,
                    '|' || LOWER(selected.session_id) || '|'
                FROM catalog_selected_sessions AS selected

                UNION ALL

                SELECT
                    lineage.provider,
                    lineage.member_session_id,
                    parent.session_id,
                    LOWER(parent.parent_session_id),
                    COALESCE(parent.session_kind, 'root'),
                    parent.project_path,
                    parent.project_name,
                    lineage.depth + 1,
                    lineage.visited_path || LOWER(parent.session_id) || '|'
                FROM catalog_ancestor_chain AS lineage
                JOIN sessions AS parent
                    INDEXED BY ix_sessions_quality_identity_key
                  ON parent.quality_epoch = $quality_epoch
                 AND parent.provider = lineage.provider
                 AND LOWER(parent.session_id) = lineage.parent_key
                WHERE lineage.parent_key IS NOT NULL
                  AND lineage.parent_key <> ''
                  AND lineage.depth < 32
                  AND INSTR(
                        lineage.visited_path,
                        '|' || LOWER(parent.session_id) || '|') = 0
            ),
            catalog_ranked_task_roots AS MATERIALIZED (
                SELECT
                    lineage.*,
                    ROW_NUMBER() OVER (
                        PARTITION BY provider, member_session_id
                        ORDER BY
                            CASE WHEN ancestor_kind = 'root' THEN 0 ELSE 1 END,
                            depth DESC,
                            ancestor_session_id
                    ) AS root_rank
                FROM catalog_ancestor_chain AS lineage
            ),
            catalog_task_roots AS MATERIALIZED (
                SELECT
                    provider,
                    member_session_id,
                    ancestor_session_id AS task_id,
                    task_project_path,
                    task_project_name
                FROM catalog_ranked_task_roots
                WHERE root_rank = 1
            )
            """;
    }

    private static string BuildDerivedCatalogTaskRootCte()
    {
        return
            """
            catalog_task_roots AS MATERIALIZED (
                SELECT
                    attribution.provider,
                    attribution.session_id AS member_session_id,
                    attribution.task_id,
                    attribution.task_project_path,
                    attribution.task_project_name
                FROM catalog_selected_sessions AS selected
                INNER JOIN session_attribution_read_model AS attribution
                  ON attribution.provider = selected.provider
                 AND attribution.session_id = selected.session_id
                 AND attribution.quality_epoch = $quality_epoch
                 AND attribution.contract_version = $attribution_contract
            )
            """;
    }

    private static bool CanPrelimitSessionCatalogPage(SessionCatalogQuery query)
    {
        return query.Sort == "lastEvent"
            && CanUseFastSessionCatalogCount(query);
    }

    private static bool CanUseFastSessionCatalogCount(SessionCatalogQuery query)
    {
        return query.Filter is null
            && query.ProjectId is null
            && query.Model is null
            && query.SessionKind is null
            && query.FilterTag is null;
    }

    private static string BuildCatalogTaskVisibilityPredicate(
        string sessionAlias,
        string titleAlias,
        string? taskVisibility,
        string? attributionAlias = null)
    {
        if (taskVisibility is null)
        {
            return "1 = 1";
        }

        var expression = attributionAlias is null
            ? BuildTaskVisibilitySql(
                sessionAlias,
                titleAlias,
                technicalSessionSql:
                    $"CASE WHEN COALESCE({sessionAlias}.session_kind, 'root') "
                    + "<> 'root' THEN 1 ELSE 0 END")
            : attributionAlias + ".session_visibility";
        return taskVisibility switch
        {
            "user" => $"({expression}) = 'user'",
            "visible" => $"({expression}) <> 'technical_validation'",
            _ => $"({expression}) <> 'user'"
        };
    }

    private static string BuildVisibleTitledActivityPredicate(
        string sessionAlias,
        string titleAlias,
        string? attributionAlias = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        ArgumentException.ThrowIfNullOrWhiteSpace(titleAlias);
        var activeSource = attributionAlias is null
            ? BuildCatalogActiveSourcePredicate(sessionAlias)
            : attributionAlias + ".source_scope = 'active'";
        return
            $"""
            (
                {activeSource}
                AND NULLIF(TRIM({titleAlias}.official_title), '') IS NOT NULL
                AND {titleAlias}.official_source = 'codex_session_index'
            )
            """;
    }

    private static string BuildFastSessionCatalogCountSql(
        SessionCatalogQuery query,
        bool useDerivedReadModel)
    {
        var ghostExclusion = query.IncludeHistoricalGhosts
            ? string.Empty
            : $"AND NOT {BuildHistoricalGhostEligibilitySql("counted_sessions")}";
        var titleJoin = query.TaskVisibility is null
            && !query.VisibleTitledOnly
            ? string.Empty
            :
            """
            LEFT JOIN session_titles AS counted_titles
              ON counted_titles.provider = counted_sessions.provider
             AND counted_titles.session_id = counted_sessions.session_id
            """;
        var attributionJoin = useDerivedReadModel
            ?
            """
            INNER JOIN session_attribution_read_model AS counted_attribution
              ON counted_attribution.provider = counted_sessions.provider
             AND counted_attribution.session_id = counted_sessions.session_id
             AND counted_attribution.quality_epoch = $quality_epoch
             AND counted_attribution.contract_version = $attribution_contract
            """
            : string.Empty;
        var visibilityPredicate = BuildCatalogTaskVisibilityPredicate(
            "counted_sessions",
            "counted_titles",
            query.TaskVisibility,
            useDerivedReadModel ? "counted_attribution" : null);
        var visibleTitlePredicate = query.VisibleTitledOnly
            ? BuildVisibleTitledActivityPredicate(
                "counted_sessions",
                "counted_titles",
                useDerivedReadModel ? "counted_attribution" : null)
            : "1 = 1";
        return
            $"""
            SELECT COUNT(*)
            FROM sessions AS counted_sessions
            {attributionJoin}
            {titleJoin}
            WHERE counted_sessions.quality_epoch = $quality_epoch
              {ghostExclusion}
              AND {BuildCatalogScopeSourcePredicate(
                  "counted_sessions",
                  query.CatalogScope,
                  useDerivedReadModel ? "counted_attribution" : null)}
              AND {visibilityPredicate}
              AND {visibleTitlePredicate};
            """;
    }

    private static string BuildSessionCatalogWhereClause(SessionCatalogQuery query)
    {
        var clauses = new List<string>();
        clauses.Add(
            query.CatalogScope switch
            {
                "current" => "source_lifecycle_state = 'active'",
                "history" => "source_lifecycle_state <> 'active'",
                _ => "1 = 1"
            });
        if (!query.IncludeHistoricalGhosts)
        {
            clauses.Add($"NOT {BuildHistoricalGhostEligibilitySql("catalog")}");
        }

        if (query.Filter is not null)
        {
            var visibleTitleFilter = query.TitleMode switch
            {
                "official" =>
                    """
                    OR COALESCE(manual_alias, '') LIKE $filter ESCAPE '\'
                    OR COALESCE(official_title, '') LIKE $filter ESCAPE '\'
                    OR (
                        session_kind <> 'root'
                        AND (
                            COALESCE(agent_nickname, '') LIKE $filter ESCAPE '\'
                            OR COALESCE(agent_role, '') LIKE $filter ESCAPE '\'
                            OR COALESCE(agent_path_leaf, '') LIKE $filter ESCAPE '\'
                        )
                    )
                    OR (
                        session_kind = 'root'
                        AND COALESCE(prompt_preview, '') LIKE $filter ESCAPE '\'
                    )
                    """,
                "smart" =>
                    """
                    OR COALESCE(manual_alias, '') LIKE $filter ESCAPE '\'
                    OR COALESCE(official_title, '') LIKE $filter ESCAPE '\'
                    OR (
                        session_kind <> 'root'
                        AND (
                            COALESCE(agent_nickname, '') LIKE $filter ESCAPE '\'
                            OR COALESCE(agent_role, '') LIKE $filter ESCAPE '\'
                            OR COALESCE(agent_path_leaf, '') LIKE $filter ESCAPE '\'
                        )
                    )
                    """,
                _ =>
                    """
                    OR COALESCE(manual_alias, '') LIKE $filter ESCAPE '\'
                    OR (
                        session_kind <> 'root'
                        AND COALESCE(agent_nickname, '') LIKE $filter ESCAPE '\'
                    )
                    """
            };
            clauses.Add(
                $"""
                (
                    session_id LIKE $filter ESCAPE '\'
                    OR effective_project_name LIKE $filter ESCAPE '\'
                    OR COALESCE(model, '') LIKE $filter ESCAPE '\'
                    OR COALESCE(all_tags_text, '') LIKE $filter ESCAPE '\'
                    {visibleTitleFilter}
                )
                """);
        }

        if (query.ProjectId is not null)
        {
            clauses.Add(
                "(project_id = $project_id OR worktree_id = $project_id "
                + "OR repository_id = $project_id)");
        }

        if (query.Model is not null)
        {
            clauses.Add("model = $model COLLATE NOCASE");
        }

        if (query.SessionKind is not null)
        {
            clauses.Add("session_kind = $session_kind COLLATE NOCASE");
        }

        if (query.TaskVisibility is not null)
        {
            clauses.Add(
                query.TaskVisibility switch
                {
                    "user" => "task_visibility = 'user'",
                    "visible" => "task_visibility <> 'technical_validation'",
                    _ => "task_visibility <> 'user'"
                });
        }

        if (query.FilterTag is not null)
        {
            clauses.Add(
                """
                (
                    EXISTS (
                        SELECT 1
                        FROM session_tags
                        WHERE provider = catalog.provider
                          AND session_id = catalog.session_id
                          AND tag = $filter_tag COLLATE NOCASE
                    )
                    OR EXISTS (
                        SELECT 1
                        FROM project_tags
                        WHERE (project_id = catalog.project_id
                               OR project_id = catalog.worktree_id
                               OR project_id = catalog.repository_id)
                          AND tag = $filter_tag COLLATE NOCASE
                    )
                )
                """);
        }

        return clauses.Count == 0
            ? string.Empty
            : "WHERE " + string.Join("\nAND ", clauses);
    }

    private static string ResolveSessionOrderBy(SessionCatalogQuery query)
    {
        return query.Sort switch
        {
            "status" =>
                """
                CASE
                    WHEN julianday(last_event_at) >= julianday('now', '-10 minutes')
                        THEN 1
                    ELSE 0
                END
                """,
            "startedAt" => "COALESCE(started_at, '')",
            "title" =>
                query.TitleMode is "official" or "smart"
                    ?
                    """
                    CASE
                        WHEN session_kind <> 'root'
                            THEN COALESCE(
                                manual_alias,
                                NULLIF(TRIM(agent_nickname), ''),
                                official_title,
                                NULLIF(TRIM(agent_role), ''),
                                NULLIF(TRIM(agent_path_leaf), ''),
                                effective_project_name || char(31) || session_id,
                                session_id)
                        ELSE COALESCE(
                            manual_alias,
                            official_title,
                            effective_project_name
                                || char(31)
                                || COALESCE(started_at, last_event_at, '')
                                || char(31)
                                || session_id,
                            session_id)
                    END
                        COLLATE NOCASE
                    """
                    :
                    """
                    CASE
                        WHEN session_kind <> 'root'
                            THEN COALESCE(
                                manual_alias,
                                NULLIF(TRIM(agent_nickname), ''),
                                session_id)
                        ELSE COALESCE(
                            manual_alias,
                            session_id)
                    END
                        COLLATE NOCASE
                    """,
            "project" => "effective_project_name COLLATE NOCASE",
            "model" => "COALESCE(model, '') COLLATE NOCASE",
            "totalTokens" => "total_tokens",
            "exactDelta" => "COALESCE(exact_delta_tokens, -1)",
            "context" =>
                """
                CASE
                    WHEN context_window > 0 AND last_input_tokens IS NOT NULL
                        THEN last_input_tokens * 1.0 / context_window
                    ELSE -1
                END
                """,
            "coverage" => "coverage COLLATE NOCASE",
            "sessionId" => "session_id COLLATE NOCASE",
            "tag" =>
                """
                CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM session_tags
                        WHERE provider = catalog.provider
                          AND session_id = catalog.session_id
                          AND tag = $sort_tag COLLATE NOCASE
                    )
                    OR EXISTS (
                        SELECT 1
                        FROM project_tags
                        WHERE (project_id = catalog.project_id
                               OR project_id = catalog.worktree_id
                               OR project_id = catalog.repository_id)
                          AND tag = $sort_tag COLLATE NOCASE
                    )
                    THEN 1
                    ELSE 0
                END
                """,
            _ => "last_event_at"
        };
    }

    private static SessionCatalogQuery NormalizeSessionQuery(SessionCatalogQuery query)
    {
        var requestedSort = query.Sort?.Trim() switch
        {
            "status" => "status",
            "startedAt" => "startedAt",
            "title" => "title",
            "project" => "project",
            "model" => "model",
            "totalTokens" => "totalTokens",
            "exactDelta" => "exactDelta",
            "context" => "context",
            "coverage" => "coverage",
            "sessionId" => "sessionId",
            "tag" => "tag",
            "tokens" => "exactDelta",
            "lastEventAt" => "lastEvent",
            _ => "lastEvent"
        };
        var sortTag = NormalizeOptionalQueryValue(query.SortTag, 48);
        var sort = requestedSort == "tag" && sortTag is null
            ? "lastEvent"
            : requestedSort;
        var direction = string.Equals(
                query.Direction?.Trim(),
                "asc",
                StringComparison.OrdinalIgnoreCase)
            ? "asc"
            : "desc";
        var titleMode = query.TitleMode?.Trim().ToLowerInvariant() switch
        {
            "official" => "official",
            "smart" => "smart",
            _ => "stable"
        };
        var catalogScope = query.CatalogScope?.Trim().ToLowerInvariant() switch
        {
            "history" => "history",
            "all" => "all",
            _ => "current"
        };
        var taskVisibility =
            query.TaskVisibility?.Trim().ToLowerInvariant() switch
            {
                "user" => "user",
                "visible" => "visible",
                "technical" => "technical",
                _ => null
            };
        return query with
        {
            Offset = Math.Clamp(query.Offset, 0, 1_000_000),
            Limit = Math.Clamp(query.Limit, 1, 1000),
            Sort = sort,
            Direction = direction,
            Filter = NormalizeOptionalQueryValue(query.Filter, 200),
            ProjectId = NormalizeOptionalProjectId(query.ProjectId),
            Model = NormalizeOptionalQueryValue(query.Model, 120),
            SessionKind = NormalizeOptionalQueryValue(query.SessionKind, 80),
            TaskVisibility = query.VisibleTitledOnly ? null : taskVisibility,
            FilterTag = NormalizeOptionalQueryValue(query.FilterTag ?? query.Tag, 48),
            SortTag = sortTag,
            TitleMode = titleMode,
            CatalogScope = query.VisibleTitledOnly ? "current" : catalogScope,
            IncludeHistoricalGhosts = query.VisibleTitledOnly
                ? false
                : query.IncludeHistoricalGhosts,
            Tag = NormalizeOptionalQueryValue(query.Tag, 48)
        };
    }

    private static string BuildCatalogScopeSourcePredicate(
        string sessionAlias,
        string catalogScope,
        string? attributionAlias = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        var active = attributionAlias is null
            ? BuildCatalogActiveSourcePredicate(sessionAlias)
            : attributionAlias + ".source_scope = 'active'";
        return catalogScope switch
        {
            "current" => active,
            "history" => $"NOT ({active})",
            _ => "1 = 1"
        };
    }

    private static string BuildCatalogActiveSourcePredicate(string sessionAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        return
            $"""
            EXISTS (
                SELECT 1
                FROM source_lifecycle AS active_lifecycle
                WHERE active_lifecycle.source_path =
                        {sessionAlias}.source_path COLLATE NOCASE
                  AND active_lifecycle.state = 'present'
            )
            AND REPLACE(
                    LOWER(COALESCE({sessionAlias}.source_path, '')),
                    '/',
                    '\') NOT LIKE '%\archived_sessions\%'
            """;
    }

    private static string BuildCatalogArchivedSourcePredicate(string sessionAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        return
            $"""
            (
                REPLACE(
                    LOWER(COALESCE({sessionAlias}.source_path, '')),
                    '/',
                    '\') LIKE '%\archived_sessions\%'
                OR EXISTS (
                    SELECT 1
                    FROM history_backfill_files AS archived_history
                    WHERE archived_history.quality_epoch = $quality_epoch
                      AND archived_history.replay_contract_version =
                            $history_replay_contract
                      AND archived_history.session_id =
                            {sessionAlias}.session_id COLLATE NOCASE
                      AND REPLACE(
                            LOWER(archived_history.source_path),
                            '/',
                            '\') LIKE '%\archived_sessions\%'
                )
            )
            """;
    }

    private static string BuildCatalogSourceStateSql(string sessionAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionAlias);
        return
            $"""
            CASE
                WHEN {BuildCatalogActiveSourcePredicate(sessionAlias)}
                    THEN 'active'
                WHEN {BuildCatalogArchivedSourcePredicate(sessionAlias)}
                    THEN 'archived'
                WHEN EXISTS (
                    SELECT 1
                    FROM source_lifecycle AS missing_lifecycle
                    WHERE missing_lifecycle.source_path =
                            {sessionAlias}.source_path COLLATE NOCASE
                      AND missing_lifecycle.state = 'missing'
                )
                    THEN 'missing'
                ELSE 'unknown'
            END
            """;
    }

    private static async Task<SessionActivityAggregate>
        ReadArchivedAndOtherActivityAsync(
            SqliteConnection connection,
            bool useDerivedReadModel,
            CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var activityJoin = useDerivedReadModel
            ?
            """
                INNER JOIN session_attribution_read_model AS attribution
                  ON attribution.provider = sessions.provider
                 AND attribution.session_id = sessions.session_id
                 AND attribution.quality_epoch = $quality_epoch
                 AND attribution.contract_version = $attribution_contract
            """
            :
            """
                LEFT JOIN session_titles AS titles
                  ON titles.provider = sessions.provider
                 AND titles.session_id = sessions.session_id
            """;
        var activityKind = useDerivedReadModel
            ?
            """
                    CASE attribution.activity_bucket
                        WHEN 'archived' THEN 'archived'
                        ELSE 'other'
                    END
            """
            :
            $"""
                    CASE
                        WHEN {BuildCatalogArchivedSourcePredicate("sessions")}
                         AND NULLIF(TRIM(titles.official_title), '') IS NOT NULL
                         AND titles.official_source = 'codex_session_index'
                            THEN 'archived'
                        ELSE 'other'
                    END
            """;
        var hiddenPredicate = useDerivedReadModel
            ? "attribution.activity_bucket <> 'visible'"
            : $"NOT {BuildVisibleTitledActivityPredicate("sessions", "titles")}";
        command.CommandText =
            $"""
            WITH hidden_sessions AS MATERIALIZED (
                SELECT
                    sessions.provider,
                    sessions.session_id,
                    sessions.last_event_at,
                    {activityKind} AS activity_kind
                FROM sessions
                {activityJoin}
                WHERE sessions.provider = 'codex'
                  AND sessions.quality_epoch = $quality_epoch
                  AND {hiddenPredicate}
            ),
            hidden_counts AS (
                SELECT
                    COALESCE(
                        SUM(CASE WHEN activity_kind = 'archived' THEN 1 ELSE 0 END),
                        0) AS archived_count,
                    COALESCE(
                        SUM(CASE WHEN activity_kind = 'other' THEN 1 ELSE 0 END),
                        0) AS other_count,
                    MAX(last_event_at) AS last_event_at
                FROM hidden_sessions
            ),
            hidden_exact AS (
                SELECT
                    hidden_sessions.activity_kind,
                    COALESCE(SUM(samples.delta_total_tokens), 0) AS exact_tokens
                FROM hidden_sessions
                JOIN ({BuildCodexUsageRowsSql()}) AS samples
                  ON samples.provider = hidden_sessions.provider
                 AND samples.session_id = hidden_sessions.session_id
                GROUP BY hidden_sessions.activity_kind
            )
            SELECT
                COALESCE(
                    (SELECT SUM(exact_tokens) FROM hidden_exact),
                    0),
                COALESCE(
                    (SELECT exact_tokens FROM hidden_exact
                     WHERE activity_kind = 'archived'),
                    0),
                COALESCE(
                    (SELECT exact_tokens FROM hidden_exact
                     WHERE activity_kind = 'other'),
                    0),
                hidden_counts.archived_count,
                hidden_counts.other_count,
                hidden_counts.last_event_at
            FROM hidden_counts;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$attribution_contract",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        AddParameter(
            command,
            "$history_replay_contract",
            CurrentHistoryReplayContract);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new SessionActivityAggregate(0, 0, 0, 0, 0, null);
        }

        return new SessionActivityAggregate(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.IsDBNull(5)
                ? null
                : DateTimeOffset.Parse(reader.GetString(5)));
    }

    private static void AddSessionQueryParameters(
        SqliteCommand command,
        SessionCatalogQuery query)
    {
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$attribution_contract",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        AddParameter(
            command,
            "$history_replay_contract",
            CurrentHistoryReplayContract);
        if (query.Filter is not null)
        {
            AddParameter(command, "$filter", $"%{EscapeLike(query.Filter)}%");
        }
        if (query.ProjectId is not null)
        {
            AddParameter(command, "$project_id", query.ProjectId);
        }
        if (query.Model is not null)
        {
            AddParameter(command, "$model", query.Model);
        }
        if (query.SessionKind is not null)
        {
            AddParameter(command, "$session_kind", query.SessionKind);
        }
        if (query.FilterTag is not null)
        {
            AddParameter(command, "$filter_tag", query.FilterTag);
        }
        if (query.Sort == "tag" && query.SortTag is not null)
        {
            AddParameter(command, "$sort_tag", query.SortTag);
        }
    }

    private static string EscapeLike(string value)
    {
        return value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }

    private static string? NormalizeOptionalQueryValue(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormC);
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength];
    }

    private static string NormalizeProjectId(string projectId)
    {
        return NormalizeKnownProjectId(
            NormalizeRequiredValue(projectId, 200, "projectId"));
    }

    private static string? NormalizeOptionalProjectId(string? projectId)
    {
        var normalized = NormalizeOptionalQueryValue(projectId, 200);
        return normalized is null ? null : NormalizeKnownProjectId(normalized);
    }

    private static string NormalizeKnownProjectId(string projectId)
    {
        return projectId.StartsWith("p1:", StringComparison.OrdinalIgnoreCase)
               || projectId.StartsWith("p2w:", StringComparison.OrdinalIgnoreCase)
               || projectId.StartsWith("p2r:", StringComparison.OrdinalIgnoreCase)
               || projectId.StartsWith("p3:", StringComparison.OrdinalIgnoreCase)
               || projectId.StartsWith("unknown:", StringComparison.OrdinalIgnoreCase)
            ? projectId.ToLowerInvariant()
            : projectId;
    }

    private static string NormalizeProvider(string provider)
    {
        return NormalizeRequiredValue(provider, 40, "provider").ToLowerInvariant();
    }

    private static string NormalizeSessionId(string sessionId)
    {
        return NormalizeRequiredValue(sessionId, 200, "sessionId");
    }

    private static string NormalizeDisplayAlias(string displayAlias)
    {
        return NormalizeRequiredValue(displayAlias, 80, "displayAlias");
    }

    private static string NormalizeTag(string tag)
    {
        var normalized = NormalizeRequiredValue(tag, 48, "tag");
        if (normalized.Contains(TagSeparator))
        {
            throw new ArgumentException("Tag contains an unsupported control character.", nameof(tag));
        }

        return normalized;
    }

    private static string NormalizeRequiredValue(
        string value,
        int maximumLength,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be empty.", parameterName);
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"Value cannot exceed {maximumLength} characters.",
                parameterName);
        }

        return normalized;
    }

    private static IReadOnlyList<string> ParseTags(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal)
            ? Array.Empty<string>()
            : reader.GetString(ordinal)
                .Split(
                    TagSeparator,
                    StringSplitOptions.RemoveEmptyEntries
                        | StringSplitOptions.TrimEntries);
    }

    private static async Task<IReadOnlyList<string>> ReadTagsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }
}
