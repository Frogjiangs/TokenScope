using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static void RegisterProjectIdentityFunctions(SqliteConnection connection)
    {
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_id",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).ProjectId,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_display_name",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).DisplayName,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_project_observed_path",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).ObservedPath,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_source",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).Source,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_confidence",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).Confidence,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_repository_id",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).RepositoryId,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_repository_display_name",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).RepositoryDisplayName,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_worktree_id",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).WorktreeId,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_worktree_display_name",
            static (projectPath, projectName, sessionId) =>
                ResolveProject(projectPath, projectName, sessionId).WorktreeDisplayName,
            isDeterministic: true);
    }

    private static ProjectIdentity ResolveProject(
        string? projectPath,
        string? projectName,
        string sessionId)
    {
        return ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName);
    }
}
