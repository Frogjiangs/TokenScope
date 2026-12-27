using Microsoft.Data.Sqlite;

namespace TokenScope.Core.Storage;

public sealed record SourceLifecycleRefreshResult(
    long PresentSources,
    long MissingSources,
    long UnknownSources,
    long EligibleGhostSessions);

public sealed partial class TelemetryRepository
{
    private const int EligibleGhostMissingScans = 2;
    private static readonly TimeSpan EligibleGhostAge = TimeSpan.FromDays(7);

    private static async Task EnsureSourceLifecycleNoCaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        string? primaryKeyIndex;
        await using (var indexCommand = connection.CreateCommand())
        {
            indexCommand.Transaction = transaction;
            indexCommand.CommandText =
                """
                SELECT name
                FROM pragma_index_list('source_lifecycle')
                WHERE origin = 'pk'
                LIMIT 1;
                """;
            primaryKeyIndex = Convert.ToString(
                await indexCommand.ExecuteScalarAsync(cancellationToken));
        }

        string? sourcePathCollation = null;
        if (!string.IsNullOrWhiteSpace(primaryKeyIndex))
        {
            await using var collationCommand = connection.CreateCommand();
            collationCommand.Transaction = transaction;
            collationCommand.CommandText =
                """
                SELECT coll
                FROM pragma_index_xinfo($index_name)
                WHERE name = 'source_path'
                  AND key = 1
                LIMIT 1;
                """;
            AddParameter(collationCommand, "$index_name", primaryKeyIndex);
            sourcePathCollation = Convert.ToString(
                await collationCommand.ExecuteScalarAsync(cancellationToken));
        }

        if (string.Equals(
                sourcePathCollation,
                "NOCASE",
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var rebuildCommand = connection.CreateCommand();
        rebuildCommand.Transaction = transaction;
        rebuildCommand.CommandText =
            """
            DROP TABLE IF EXISTS source_lifecycle_nocase_upgrade;
            CREATE TABLE source_lifecycle_nocase_upgrade (
                source_path TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                state TEXT NOT NULL CHECK (state IN ('present', 'missing', 'unknown')),
                last_seen_at TEXT,
                missing_since TEXT,
                consecutive_missing_scans INTEGER NOT NULL DEFAULT 0
                    CHECK (consecutive_missing_scans >= 0)
            );

            WITH ranked AS (
                SELECT
                    source_path,
                    ROW_NUMBER() OVER (
                        PARTITION BY source_path COLLATE NOCASE
                        ORDER BY
                            CASE state
                                WHEN 'present' THEN 3
                                WHEN 'unknown' THEN 2
                                ELSE 1
                            END DESC,
                            CASE WHEN last_seen_at IS NULL THEN 1 ELSE 0 END,
                            last_seen_at DESC,
                            source_path COLLATE BINARY
                    ) AS row_rank,
                    MAX(
                        CASE state
                            WHEN 'present' THEN 3
                            WHEN 'unknown' THEN 2
                            ELSE 1
                        END
                    ) OVER (
                        PARTITION BY source_path COLLATE NOCASE
                    ) AS state_rank,
                    MAX(last_seen_at) OVER (
                        PARTITION BY source_path COLLATE NOCASE
                    ) AS merged_last_seen_at,
                    MIN(
                        CASE
                            WHEN state = 'missing' THEN missing_since
                            ELSE NULL
                        END
                    ) OVER (
                        PARTITION BY source_path COLLATE NOCASE
                    ) AS merged_missing_since,
                    MAX(consecutive_missing_scans) OVER (
                        PARTITION BY source_path COLLATE NOCASE
                    ) AS merged_missing_scans
                FROM source_lifecycle
            )
            INSERT INTO source_lifecycle_nocase_upgrade (
                source_path,
                state,
                last_seen_at,
                missing_since,
                consecutive_missing_scans
            )
            SELECT
                source_path,
                CASE state_rank
                    WHEN 3 THEN 'present'
                    WHEN 2 THEN 'unknown'
                    ELSE 'missing'
                END,
                merged_last_seen_at,
                CASE WHEN state_rank = 1 THEN merged_missing_since ELSE NULL END,
                CASE WHEN state_rank = 1 THEN merged_missing_scans ELSE 0 END
            FROM ranked
            WHERE row_rank = 1;

            DROP TABLE source_lifecycle;
            ALTER TABLE source_lifecycle_nocase_upgrade
                RENAME TO source_lifecycle;
            CREATE INDEX ix_source_lifecycle_state
                ON source_lifecycle(
                    state,
                    consecutive_missing_scans,
                    missing_since);
            """;
        await rebuildCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string BuildHistoricalGhostEligibilitySql(string sessionAlias)
    {
        return
            $"""
            (
                {sessionAlias}.session_kind <> 'root'
                AND {sessionAlias}.coverage = 'fork_partial'
                AND julianday({sessionAlias}.last_event_at)
                    <= julianday('now', '-7 days')
                AND EXISTS (
                    SELECT 1
                    FROM source_lifecycle AS ghost_lifecycle
                    WHERE ghost_lifecycle.source_path = {sessionAlias}.source_path
                      AND ghost_lifecycle.state = 'missing'
                      AND ghost_lifecycle.consecutive_missing_scans
                          >= {EligibleGhostMissingScans}
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM token_samples AS ghost_tokens
                    WHERE ghost_tokens.provider = {sessionAlias}.provider
                      AND ghost_tokens.session_id = {sessionAlias}.session_id
                      AND ghost_tokens.quality_epoch = $quality_epoch
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM tool_events AS ghost_tools
                    WHERE ghost_tools.provider = {sessionAlias}.provider
                      AND ghost_tools.session_id = {sessionAlias}.session_id
                      AND ghost_tools.quality_epoch = $quality_epoch
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM messages AS ghost_messages
                    WHERE ghost_messages.provider = {sessionAlias}.provider
                      AND ghost_messages.session_id = {sessionAlias}.session_id
                      AND ghost_messages.quality_epoch = $quality_epoch
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM quota_samples AS ghost_quota
                    WHERE ghost_quota.provider = {sessionAlias}.provider
                      AND ghost_quota.session_id = {sessionAlias}.session_id
                      AND ghost_quota.quality_epoch = $quality_epoch
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM session_titles AS ghost_titles
                    WHERE ghost_titles.provider = {sessionAlias}.provider
                      AND ghost_titles.session_id = {sessionAlias}.session_id
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM session_tags AS ghost_tags
                    WHERE ghost_tags.provider = {sessionAlias}.provider
                      AND ghost_tags.session_id = {sessionAlias}.session_id
                )
                AND NOT EXISTS (
                    SELECT 1
                    FROM sessions AS ghost_children
                    WHERE ghost_children.provider = {sessionAlias}.provider
                      AND ghost_children.parent_session_id = {sessionAlias}.session_id
                      AND ghost_children.quality_epoch = $quality_epoch
                )
            )
            """;
    }

    public async Task<SourceLifecycleRefreshResult> RefreshSourceLifecycleAsync(
        string provider,
        IReadOnlyCollection<string> discoveredPaths,
        bool scanComplete,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(discoveredPaths);

        provider = provider.Trim();
        var observedAt = now.ToUniversalTime();
        var observedAtText = observedAt.UtcDateTime.ToString("O");
        var eligibleCutoffText =
            observedAt.Subtract(EligibleGhostAge).UtcDateTime.ToString("O");
        var normalizedPaths = discoveredPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => Path.GetFullPath(path.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var initializeDiscovered = connection.CreateCommand())
        {
            initializeDiscovered.Transaction = transaction;
            initializeDiscovered.CommandText =
                """
                DROP TABLE IF EXISTS temp.tokenscope_discovered_sources;
                CREATE TEMP TABLE tokenscope_discovered_sources (
                    source_path TEXT NOT NULL COLLATE NOCASE PRIMARY KEY
                ) WITHOUT ROWID;
                """;
            await initializeDiscovered.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insertDiscovered = connection.CreateCommand())
        {
            insertDiscovered.Transaction = transaction;
            insertDiscovered.CommandText =
                """
                INSERT OR IGNORE INTO temp.tokenscope_discovered_sources(source_path)
                VALUES($source_path);
                """;
            AddParameter(insertDiscovered, "$source_path", string.Empty);
            foreach (var path in normalizedPaths)
            {
                insertDiscovered.Parameters["$source_path"].Value = path;
                await insertDiscovered.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var markDiscoveredPresent = connection.CreateCommand())
        {
            markDiscoveredPresent.Transaction = transaction;
            markDiscoveredPresent.CommandText =
                """
                INSERT INTO source_lifecycle (
                    source_path,
                    state,
                    last_seen_at,
                    missing_since,
                    consecutive_missing_scans
                )
                SELECT
                    source_path,
                    'present',
                    $observed_at,
                    NULL,
                    0
                FROM temp.tokenscope_discovered_sources
                WHERE true
                ON CONFLICT(source_path) DO UPDATE SET
                    state = 'present',
                    last_seen_at = excluded.last_seen_at,
                    missing_since = NULL,
                    consecutive_missing_scans = 0
                WHERE source_lifecycle.state <> 'present'
                   OR source_lifecycle.last_seen_at IS NULL
                   OR source_lifecycle.missing_since IS NOT NULL
                   OR source_lifecycle.consecutive_missing_scans <> 0;
                """;
            AddParameter(markDiscoveredPresent, "$observed_at", observedAtText);
            await markDiscoveredPresent.ExecuteNonQueryAsync(cancellationToken);
        }

        if (scanComplete)
        {
            await using var markMissing = connection.CreateCommand();
            markMissing.Transaction = transaction;
            markMissing.CommandText =
                """
                INSERT INTO source_lifecycle (
                    source_path,
                    state,
                    last_seen_at,
                    missing_since,
                    consecutive_missing_scans
                )
                SELECT DISTINCT
                    sessions.source_path,
                    'missing',
                    NULL,
                    $observed_at,
                    1
                FROM sessions
                WHERE sessions.provider = $provider COLLATE NOCASE
                  AND sessions.quality_epoch = $quality_epoch
                  AND NOT EXISTS (
                      SELECT 1
                      FROM temp.tokenscope_discovered_sources AS discovered
                      WHERE discovered.source_path = sessions.source_path
                  )
                ON CONFLICT(source_path) DO UPDATE SET
                    state = 'missing',
                    missing_since = CASE
                        WHEN source_lifecycle.state = 'missing'
                            THEN COALESCE(
                                source_lifecycle.missing_since,
                                excluded.missing_since)
                        ELSE excluded.missing_since
                    END,
                    consecutive_missing_scans = CASE
                        WHEN source_lifecycle.state = 'missing'
                            THEN MIN(
                                source_lifecycle.consecutive_missing_scans + 1,
                                $eligible_missing_scans)
                        ELSE 1
                    END
                WHERE source_lifecycle.state <> 'missing'
                   OR source_lifecycle.missing_since IS NULL
                   OR source_lifecycle.consecutive_missing_scans
                      < $eligible_missing_scans;
                """;
            AddParameter(markMissing, "$provider", provider);
            AddParameter(markMissing, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(markMissing, "$observed_at", observedAtText);
            AddParameter(
                markMissing,
                "$eligible_missing_scans",
                EligibleGhostMissingScans);
            await markMissing.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            await using var markUnknown = connection.CreateCommand();
            markUnknown.Transaction = transaction;
            markUnknown.CommandText =
                """
                INSERT INTO source_lifecycle (
                    source_path,
                    state,
                    last_seen_at,
                    missing_since,
                    consecutive_missing_scans
                )
                SELECT DISTINCT
                    sessions.source_path,
                    'unknown',
                    NULL,
                    NULL,
                    0
                FROM sessions
                WHERE sessions.provider = $provider COLLATE NOCASE
                  AND sessions.quality_epoch = $quality_epoch
                  AND NOT EXISTS (
                      SELECT 1
                      FROM temp.tokenscope_discovered_sources AS discovered
                      WHERE discovered.source_path = sessions.source_path
                  )
                ON CONFLICT(source_path) DO UPDATE SET
                    state = 'unknown',
                    missing_since = NULL,
                    consecutive_missing_scans = 0
                WHERE source_lifecycle.state <> 'unknown'
                   OR source_lifecycle.missing_since IS NOT NULL
                   OR source_lifecycle.consecutive_missing_scans <> 0;
                """;
            AddParameter(markUnknown, "$provider", provider);
            AddParameter(markUnknown, "$quality_epoch", CurrentQualityEpoch);
            await markUnknown.ExecuteNonQueryAsync(cancellationToken);
        }

        long presentSources;
        long missingSources;
        long unknownSources;
        await using (var countStates = connection.CreateCommand())
        {
            countStates.Transaction = transaction;
            countStates.CommandText =
                """
                WITH provider_sources AS (
                    SELECT DISTINCT source_path
                    FROM sessions
                    WHERE provider = $provider COLLATE NOCASE
                      AND quality_epoch = $quality_epoch
                )
                SELECT
                    COALESCE(SUM(
                        CASE WHEN lifecycle.state = 'present' THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(
                        CASE WHEN lifecycle.state = 'missing' THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(
                        CASE
                            WHEN lifecycle.state IS NULL
                                 OR lifecycle.state = 'unknown'
                                THEN 1
                            ELSE 0
                        END), 0)
                FROM provider_sources
                LEFT JOIN source_lifecycle AS lifecycle
                  ON lifecycle.source_path = provider_sources.source_path;
                """;
            AddParameter(countStates, "$provider", provider);
            AddParameter(countStates, "$quality_epoch", CurrentQualityEpoch);
            await using var reader =
                await countStates.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            presentSources = reader.GetInt64(0);
            missingSources = reader.GetInt64(1);
            unknownSources = reader.GetInt64(2);
        }

        long eligibleGhostSessions;
        await using (var countEligibleGhosts = connection.CreateCommand())
        {
            countEligibleGhosts.Transaction = transaction;
            countEligibleGhosts.CommandText =
                """
                SELECT COUNT(*)
                FROM sessions
                INNER JOIN source_lifecycle AS lifecycle
                  ON lifecycle.source_path = sessions.source_path
                WHERE sessions.provider = $provider COLLATE NOCASE
                  AND sessions.quality_epoch = $quality_epoch
                  AND sessions.session_kind <> 'root'
                  AND sessions.coverage = 'fork_partial'
                  AND lifecycle.state = 'missing'
                  AND lifecycle.consecutive_missing_scans >= $minimum_missing_scans
                  AND julianday(sessions.last_event_at) <= julianday($eligible_cutoff)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM token_samples
                      WHERE token_samples.provider = sessions.provider
                        AND token_samples.session_id = sessions.session_id
                        AND token_samples.quality_epoch = $quality_epoch
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM tool_events
                      WHERE tool_events.provider = sessions.provider
                        AND tool_events.session_id = sessions.session_id
                        AND tool_events.quality_epoch = $quality_epoch
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM messages
                      WHERE messages.provider = sessions.provider
                        AND messages.session_id = sessions.session_id
                        AND messages.quality_epoch = $quality_epoch
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM quota_samples
                      WHERE quota_samples.provider = sessions.provider
                        AND quota_samples.session_id = sessions.session_id
                        AND quota_samples.quality_epoch = $quality_epoch
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM session_titles
                      WHERE session_titles.provider = sessions.provider
                        AND session_titles.session_id = sessions.session_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM session_tags
                      WHERE session_tags.provider = sessions.provider
                        AND session_tags.session_id = sessions.session_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM sessions AS children
                      WHERE children.provider = sessions.provider
                        AND children.parent_session_id = sessions.session_id
                        AND children.quality_epoch = $quality_epoch
                  );
                """;
            AddParameter(countEligibleGhosts, "$provider", provider);
            AddParameter(
                countEligibleGhosts,
                "$quality_epoch",
                CurrentQualityEpoch);
            AddParameter(
                countEligibleGhosts,
                "$minimum_missing_scans",
                EligibleGhostMissingScans);
            AddParameter(
                countEligibleGhosts,
                "$eligible_cutoff",
                eligibleCutoffText);
            eligibleGhostSessions = Convert.ToInt64(
                await countEligibleGhosts.ExecuteScalarAsync(cancellationToken));
        }

        await using (var dropDiscovered = connection.CreateCommand())
        {
            dropDiscovered.Transaction = transaction;
            dropDiscovered.CommandText =
                "DROP TABLE temp.tokenscope_discovered_sources;";
            await dropDiscovered.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new SourceLifecycleRefreshResult(
            presentSources,
            missingSources,
            unknownSources,
            eligibleGhostSessions);
    }
}
