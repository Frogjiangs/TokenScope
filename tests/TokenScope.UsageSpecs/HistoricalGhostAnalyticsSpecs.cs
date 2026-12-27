using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

public static class HistoricalGhostAnalyticsSpecs
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-historical-ghost-analytics-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "usage.db");
        var rootSourcePath = Path.Combine(root, "root.jsonl");
        var liveChildSourcePath = Path.Combine(root, "live-child.jsonl");
        var ghostSourcePath = Path.Combine(root, "historical-ghost.jsonl");

        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;

            await repository.UpsertSessionAsync(
                CreateSession(
                    "root-session",
                    rootSourcePath,
                    "active-project",
                    @"C:\work\active-project",
                    "gpt-active",
                    now) with
                {
                    SessionKind = "root",
                    Coverage = "full"
                });
            await repository.UpsertSessionAsync(
                CreateSession(
                    "live-child",
                    liveChildSourcePath,
                    "active-project",
                    @"C:\work\active-project",
                    "gpt-active",
                    now.AddMinutes(-1)) with
                {
                    ParentSessionId = "root-session",
                    SessionKind = "subagent",
                    ThreadSource = "sub_agent",
                    Coverage = "fork_partial"
                });
            await repository.UpsertSessionAsync(
                CreateSession(
                    "historical-ghost",
                    ghostSourcePath,
                    "ghost-only-project",
                    @"C:\work\ghost-only-project",
                    "gpt-ghost-only",
                    now.AddDays(-8)) with
                {
                    ParentSessionId = "root-session",
                    SessionKind = "subagent",
                    ThreadSource = "sub_agent",
                    Coverage = "fork_partial"
                });
            // The active model appears because usage was served by it
            // (model event in force at the sample), not because the session
            // is labelled with it.
            await repository.GetCodexResponseUsageAsync(now.AddDays(-1), now);
            await CodexResponseLedgerSpecs.RecordModelEventAsync(databasePath, "root-session", now.AddMinutes(-30), "gpt-active");
            var activeUsage = new TokenUsage(120, 0, 0, 0, 0, 120);
            var sampleOrdinal = now.AddMinutes(-10).UtcTicks;
            await repository.InsertTokenSampleAsync(
                new TokenSample("root-usage", "codex", "root-session", now.AddMinutes(-10), activeUsage, activeUsage, false, ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = TokenScope.Core.Parsing.EventKeyFactory.CreateLogicalToken("codex", "root-session", sampleOrdinal),
                    TokenOrdinal = sampleOrdinal,
                    SemanticFingerprint = TokenScope.Core.Parsing.EventKeyFactory.CreateTokenSemanticFingerprint(now.AddMinutes(-10), activeUsage, activeUsage, null)
                });
            await repository.InsertMessageAsync(
                new MessageObservation(
                    "root-message",
                    "codex",
                    "root-session",
                    now,
                    "user",
                    "Root content remains visible.",
                    @"C:\work\active-project"));

            var discoveredSources = new[]
            {
                rootSourcePath,
                liveChildSourcePath
            };
            await repository.RefreshSourceLifecycleAsync(
                "codex",
                discoveredSources,
                scanComplete: true,
                now: now);
            var lifecycle = await repository.RefreshSourceLifecycleAsync(
                "codex",
                discoveredSources,
                scanComplete: true,
                now: now.AddSeconds(1));
            Expect(
                lifecycle.EligibleGhostSessions == 1,
                "The fixture did not establish exactly one eligible historical ghost.");

            var content = await repository.GetContentAnalyticsAsync(
                now.AddHours(-1),
                dimensionLimit: 12,
                sessionLimit: 12);
            var rootContent = content.Sessions.Single(
                item => item.SessionId == "root-session");
            Expect(
                rootContent.ChildSessionCount == 1,
                "Content analytics counted the eligible historical ghost as a child.");

            var usage = await repository.GetUsageAnalyticsAsync(hours: 24, limit: 50);
            Expect(
                usage.Projects.Any(
                    item => string.Equals(
                        item.Label,
                        "active-project",
                        StringComparison.Ordinal)),
                "The active project dimension disappeared with ghost filtering.");
            Expect(
                usage.Models.Any(
                    item => string.Equals(
                        item.Label,
                        "gpt-active",
                        StringComparison.Ordinal)),
                "The active model dimension disappeared with ghost filtering.");
            Expect(
                usage.Projects.All(
                    item => !string.Equals(
                        item.Label,
                        "ghost-only-project",
                        StringComparison.Ordinal)),
                "Usage analytics exposed a zero-count project dimension from a historical ghost.");
            Expect(
                usage.Models.All(
                    item => !string.Equals(
                        item.Label,
                        "gpt-ghost-only",
                        StringComparison.Ordinal)),
                "Usage analytics exposed a zero-count model dimension from a historical ghost.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static SessionSnapshot CreateSession(
        string sessionId,
        string sourcePath,
        string projectName,
        string projectPath,
        string model,
        DateTimeOffset lastEventAt)
    {
        return new SessionSnapshot
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = sourcePath,
            ProjectName = projectName,
            ProjectPath = projectPath,
            Model = model,
            StartedAt = lastEventAt.AddMinutes(-10),
            LastEventAt = lastEventAt,
            Coverage = "full",
            Provenance = ProvenanceGrade.LocalExact
        };
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
