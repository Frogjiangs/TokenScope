namespace TokenScope.Core.Configuration;

public static class CodexPathResolver
{
    public static string GetHomeDirectory()
    {
        var configured = Environment.GetEnvironmentVariable(
            "CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var userProfile = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            throw new InvalidOperationException(
                "The current user profile could not be resolved.");
        }

        return Path.Combine(userProfile, ".codex");
    }

    public static string GetSessionsRoot()
    {
        return Path.Combine(GetHomeDirectory(), "sessions");
    }

    public static string GetArchiveRoot()
    {
        return Path.Combine(
            GetHomeDirectory(),
            "archived_sessions");
    }

    public static string GetSessionIndexPath()
    {
        return Path.Combine(
            GetHomeDirectory(),
            "session_index.jsonl");
    }
}
