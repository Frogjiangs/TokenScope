using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public async Task<NativeTelemetrySummary> GetNativeTelemetrySummaryAsync(
        CancellationToken cancellationToken = default)
    {
        var live = await GetDashboardLiveSnapshotAsync(
            sessionLimit: 24,
            cancellationToken: cancellationToken);
        return await GetNativeTelemetrySummaryAsync(live, cancellationToken);
    }

    /// <summary>What the tray asks for every few seconds. It reads the conversations of the last ten minutes and no usage.</summary>
    public async Task<SessionActivity> GetSessionActivityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadSessionActivityAsync(connection, DateTimeOffset.UtcNow, cancellationToken);
    }

    private static async Task<SessionActivity> ReadSessionActivityAsync(SqliteConnection connection, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                COUNT(*),
                COALESCE(
                    MAX(
                        CASE
                            WHEN context_window > 0
                                 AND last_input_tokens IS NOT NULL
                            THEN MIN(
                                100.0,
                                last_input_tokens * 100.0 / context_window)
                            ELSE 0
                        END),
                    0)
            FROM sessions
                INDEXED BY ix_sessions_quality_kind_last_event
            WHERE quality_epoch = $quality_epoch
              AND provider = 'codex'
              AND session_kind = 'root'
              AND last_event_at >= $active_since
              AND NOT {BuildHistoricalGhostEligibilitySql("sessions")};
            """;
        AddParameter(
            command,
            "$quality_epoch",
            CurrentQualityEpoch);
        AddParameter(
            command,
            "$active_since",
            at.AddMinutes(-10).UtcDateTime.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new(reader.GetInt32(0), reader.GetDouble(1));
    }

    internal async Task<NativeTelemetrySummary> GetNativeTelemetrySummaryAsync(
        DashboardLiveSnapshot live,
        CancellationToken cancellationToken = default)
    {
        var generatedAt = live.GeneratedAt;
        await using var connection = await OpenAsync(cancellationToken);
        var maxActiveRootContextPercent = (await ReadSessionActivityAsync(connection, generatedAt, cancellationToken)).MaxContextPercent;

        string? recentRootSessionId = null;
        string? recentRootProjectPath = null;
        string? recentRootProjectName = null;
        string? recentRootModel = null;
        DateTimeOffset? recentRootLastEventAt = null;
        ProjectIdentity? recentRootProject = null;
        await using (var recentCommand = connection.CreateCommand())
        {
            recentCommand.CommandText =
                $"""
                SELECT
                    session_id,
                    project_path,
                    project_name,
                    model,
                    last_event_at
                FROM sessions
                    INDEXED BY ix_sessions_quality_kind_last_event
                WHERE quality_epoch = $quality_epoch
                  AND provider = 'codex'
                  AND session_kind = 'root'
                  AND NOT {BuildHistoricalGhostEligibilitySql("sessions")}
                ORDER BY last_event_at DESC
                LIMIT 1;
                """;
            AddParameter(
                recentCommand,
                "$quality_epoch",
                CurrentQualityEpoch);
            await using var reader =
                await recentCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                recentRootSessionId = reader.GetString(0);
                recentRootProjectPath =
                    reader.IsDBNull(1) ? null : reader.GetString(1);
                recentRootProjectName =
                    reader.IsDBNull(2) ? null : reader.GetString(2);
                recentRootModel =
                    reader.IsDBNull(3) ? null : reader.GetString(3);
                recentRootLastEventAt =
                    DateTimeOffset.Parse(reader.GetString(4));
            }
        }

        if (recentRootSessionId is not null)
        {
            recentRootProject = ResolveProject(
                recentRootProjectPath,
                recentRootProjectName,
                recentRootSessionId);
            var projectAlias = await ReadProjectAliasAsync(
                connection,
                recentRootProject.ProjectId,
                cancellationToken);
            var worktreeAlias = await ReadProjectAliasAsync(
                connection,
                recentRootProject.WorktreeId,
                cancellationToken);
            var repositoryAlias = await ReadProjectAliasAsync(
                connection,
                recentRootProject.RepositoryId,
                cancellationToken);
            recentRootProject = recentRootProject with
            {
                CanonicalDisplayName = recentRootProject.DisplayName,
                DisplayName =
                    projectAlias
                    ?? worktreeAlias
                    ?? repositoryAlias
                    ?? recentRootProject.DisplayName,
                DisplayAlias = projectAlias,
                WorktreeDisplayAlias = worktreeAlias,
                RepositoryDisplayAlias = repositoryAlias
            };
        }

        return new NativeTelemetrySummary(
            generatedAt,
            live.Codex.QuotaUsedPercent,
            live.Codex.QuotaResetsAt,
            live.Codex.QuotaProvenance,
            live.Codex.QuotaWindows,
            live.Codex.ExactDeltaTokensToday!.Value,
            live.Codex.ActiveSessionCount,
            maxActiveRootContextPercent,
            recentRootSessionId,
            recentRootProjectPath,
            recentRootProjectName,
            recentRootModel,
            recentRootLastEventAt)
        {
            QuotaAssessment = live.Codex.QuotaAssessment,
            RecentRootProject = recentRootProject
        };
    }

    private static async Task<string?> ReadProjectAliasAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string? projectId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT display_alias
            FROM project_aliases
            WHERE project_id = $project_id
            LIMIT 1;
            """;
        AddParameter(command, "$project_id", projectId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}
