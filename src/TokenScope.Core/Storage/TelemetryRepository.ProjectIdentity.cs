using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static void RegisterProjectIdentityFunctions(SqliteConnection connection)
    {
        // Every query opens its connection and registers these anew.
        var folders = new ProjectIdentityResolver.FolderLookups();
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_id",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).ProjectId,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_display_name",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).DisplayName,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_project_observed_path",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).ObservedPath,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_source",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).Source,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string>(
            "tokenscope_project_confidence",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).Confidence,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_repository_id",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).RepositoryId,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_repository_display_name",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).RepositoryDisplayName,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_worktree_id",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).WorktreeId,
            isDeterministic: true);
        connection.CreateFunction<string?, string?, string, string?>(
            "tokenscope_worktree_display_name",
            (projectPath, projectName, sessionId) =>
                ProjectIdentityResolver.Resolve(projectPath, sessionId, projectName, folders).WorktreeDisplayName,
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
