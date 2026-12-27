using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class AdvancedTokenAnalyticsSpecs
{
    public static async Task ContentAnalyticsHonorsProjectAliasesAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, root) =>
            {
                var repositoryRoot = Path.Combine(root, "content-alias-repository");
                var projectPath = Path.Combine(repositoryRoot, "src", "feature");
                Directory.CreateDirectory(Path.Combine(repositoryRoot, ".git"));
                Directory.CreateDirectory(projectPath);
                const string sessionId = "content-alias-session";
                var observedAt = DateTimeOffset.UtcNow;
                var identity = ProjectIdentityResolver.Resolve(
                    projectPath,
                    sessionId);
                Expect(
                    identity.RepositoryId is not null
                    && identity.ProjectId != identity.RepositoryId,
                    "Content alias fixture did not resolve repository/worktree IDs.");
                await repository.UpsertSessionAsync(
                    CreateSession(
                        sessionId,
                        "stale-project-name",
                        projectPath,
                        "gpt-content-alias",
                        observedAt));
                Expect(
                    await repository.InsertMessageAsync(
                        new MessageObservation(
                            "content-alias-message",
                            "codex",
                            sessionId,
                            observedAt,
                            "user",
                            "content alias fixture",
                            projectPath)),
                    "Content alias message was not inserted.");

                await repository.SetProjectAliasAsync(
                    identity.RepositoryId!,
                    "Repository Content Alias");
                var repositoryAliased = await repository.GetContentAnalyticsAsync(
                    observedAt.AddHours(-1));
                var repositoryUsage = await repository.GetUsageAnalyticsAsync(
                    hours: 24,
                    limit: 10);
                var repositoryUsageIdentity = repositoryUsage.Projects
                    .Single(item => item.Key == identity.RepositoryId)
                    .Project;
                var repositoryProject = repositoryAliased.Projects.Single();
                var repositorySession = repositoryAliased.Sessions.Single();
                var repositoryProjectIdentity = repositoryProject.Project
                    ?? throw new InvalidOperationException(
                        "Content project identity was omitted.");
                Expect(
                    repositoryProject.Key == identity.ProjectId
                    && repositoryProjectIdentity.DisplayName
                        == "Repository Content Alias"
                    && repositoryProjectIdentity.DisplayAlias
                        == "Repository Content Alias"
                    && repositoryProjectIdentity.WorktreeDisplayAlias is null
                    && repositoryProjectIdentity.RepositoryDisplayAlias
                        == "Repository Content Alias"
                    && repositoryProjectIdentity.RepositoryId
                        == identity.RepositoryId
                    && repositorySession.ProjectName
                        == "Repository Content Alias"
                    && repositorySession.Project?.ProjectId
                        == identity.ProjectId
                    && repositorySession.Project?.DisplayAlias
                        == "Repository Content Alias"
                    && repositorySession.Project?.WorktreeDisplayAlias is null
                    && repositorySession.Project?.RepositoryDisplayAlias
                        == "Repository Content Alias"
                    && repositoryUsageIdentity?.DisplayAlias
                        == "Repository Content Alias"
                    && repositoryUsageIdentity.WorktreeDisplayAlias is null
                    && repositoryUsageIdentity.RepositoryDisplayAlias
                        == "Repository Content Alias"
                    && !repositoryProjectIdentity.DisplayName.Contains(
                        projectPath,
                        StringComparison.OrdinalIgnoreCase),
                    "Content analytics did not apply the repository alias fallback.");

                await repository.SetProjectAliasAsync(
                    identity.ProjectId,
                    "Worktree Content Alias");
                var projectAliased = await repository.GetContentAnalyticsAsync(
                    observedAt.AddHours(-1));
                var projectUsage = await repository.GetUsageAnalyticsAsync(
                    hours: 24,
                    limit: 10);
                var projectUsageIdentity = projectUsage.Projects
                    .Single(item => item.Key == identity.RepositoryId)
                    .Project;
                var projectIdentity = projectAliased.Projects.Single().Project;
                var sessionIdentity = projectAliased.Sessions.Single().Project;
                Expect(
                    projectIdentity?.DisplayName
                        == "Worktree Content Alias"
                    && projectAliased.Sessions.Single().ProjectName
                        == "Worktree Content Alias"
                    && sessionIdentity?.DisplayAlias
                        == "Worktree Content Alias"
                    && projectIdentity.WorktreeDisplayAlias
                        == "Worktree Content Alias"
                    && projectIdentity.RepositoryDisplayAlias
                        == "Repository Content Alias"
                    && sessionIdentity.WorktreeDisplayAlias
                        == "Worktree Content Alias"
                    && sessionIdentity.RepositoryDisplayAlias
                        == "Repository Content Alias"
                    && projectUsageIdentity?.DisplayAlias
                        == "Repository Content Alias"
                    && projectUsageIdentity.WorktreeDisplayAlias is null
                    && projectUsageIdentity.RepositoryDisplayAlias
                        == "Repository Content Alias"
                    && projectAliased.Projects.Single().Key
                        == identity.ProjectId,
                    "Content project alias did not override the repository alias.");
                var serialized = JsonSerializer.Serialize(
                    projectAliased,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Expect(
                    serialized.Contains(
                        "\"worktreeDisplayAlias\":\"Worktree Content Alias\"",
                        StringComparison.Ordinal)
                    && serialized.Contains(
                        "\"repositoryDisplayAlias\":\"Repository Content Alias\"",
                        StringComparison.Ordinal),
                    "Content serialization omitted one of the explicit alias layers.");
            });
    }

    public static async Task UnknownAliasSurvivesAggregateDimensionsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                const string aliasedSessionId = "unknown-aliased-session";
                const string unaliasedSessionId = "unknown-aggregate-session";
                const string alias = "Recovered Anonymous Task";
                var now = DateTimeOffset.UtcNow;
                var aliasedIdentity = ProjectIdentityResolver.Resolve(
                    null,
                    aliasedSessionId);
                var unaliasedIdentity = ProjectIdentityResolver.Resolve(
                    null,
                    unaliasedSessionId);
                Expect(
                    aliasedIdentity.ProjectId != unaliasedIdentity.ProjectId
                    && aliasedIdentity.ProjectId.StartsWith(
                        "unknown:",
                        StringComparison.Ordinal),
                    "Anonymous alias fixture did not produce raw per-session IDs.");

                foreach (var session in new[]
                         {
                             CreateSession(
                                 aliasedSessionId,
                                 "ignored",
                                 string.Empty,
                                 "gpt-unknown-a",
                                 now) with
                             {
                                 ProjectPath = null,
                                 ProjectName = null
                             },
                             CreateSession(
                                 unaliasedSessionId,
                                 "ignored",
                                 string.Empty,
                                 "gpt-unknown-b",
                                 now) with
                             {
                                 ProjectPath = null,
                                 ProjectName = null
                             }
                         })
                {
                    await repository.UpsertSessionAsync(session);
                }

                Expect(
                    await repository.InsertMessageAsync(
                        new MessageObservation(
                            "unknown-alias-message",
                            "codex",
                            aliasedSessionId,
                            now.AddSeconds(-2),
                            "user",
                            "aliased anonymous content",
                            null))
                    && await repository.InsertMessageAsync(
                        new MessageObservation(
                            "unknown-aggregate-message",
                            "codex",
                            unaliasedSessionId,
                            now.AddSeconds(-1),
                            "user",
                            "unaliased anonymous content",
                            null)),
                    "Anonymous content fixtures were not inserted.");
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "unknown-alias-sample",
                        aliasedSessionId,
                        now.AddSeconds(-2),
                        11,
                        11));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "unknown-aggregate-sample",
                        unaliasedSessionId,
                        now.AddSeconds(-1),
                        13,
                        13));
                await repository.SetProjectAliasAsync(
                    aliasedIdentity.ProjectId,
                    alias);

                var usage = await repository.GetUsageAnalyticsAsync(24, 20);
                var usageAliased = usage.Projects.Single(
                    item => item.Key == aliasedIdentity.ProjectId);
                var usageAggregate = usage.Projects.Single(
                    item => item.Key == "unknown:all");
                Expect(
                    usageAliased.Label == alias
                    && usageAliased.PeriodExactDeltaTokens == 11
                    && usageAliased.Project?.DisplayAlias == alias
                    && usageAliased.Project?.WorktreeId is null
                    && usageAliased.Project?.WorktreeDisplayAlias is null
                    && usageAliased.Project?.RepositoryDisplayAlias is null
                    && usageAggregate.PeriodExactDeltaTokens == 13
                    && usageAggregate.Project?.DisplayAlias is null,
                    "Usage analytics collapsed an explicitly aliased raw unknown ID.");

                var content = await repository.GetContentAnalyticsAsync(
                    now.AddHours(-1),
                    dimensionLimit: 20,
                    sessionLimit: 20);
                var contentAliased = content.Projects.Single(
                    item => item.Key == aliasedIdentity.ProjectId);
                var contentAggregate = content.Projects.Single(
                    item => item.Key == "unknown:all");
                Expect(
                    contentAliased.Project?.DisplayName == alias
                    && contentAliased.MessageCount == 1
                    && contentAliased.Project?.WorktreeId is null
                    && contentAliased.Project?.WorktreeDisplayAlias is null
                    && contentAggregate.MessageCount == 1
                    && contentAggregate.Project?.DisplayAlias is null,
                    "Content analytics collapsed an explicitly aliased raw unknown ID.");

                var flow = await repository.GetAdvancedTokenFlowAsync(
                    new TokenFlowQuery(
                        now.AddMinutes(-1),
                        now.AddMinutes(1),
                        BucketSeconds: 5,
                        IncludeEmptyBuckets: false,
                        GroupBy: "project",
                        SeriesLimit: 20));
                var flowAliased = flow.Series.Single(
                    item => item.Key == aliasedIdentity.ProjectId);
                var flowAggregate = flow.Series.Single(
                    item => item.Key == "unknown:all");
                Expect(
                    flowAliased.Label == alias
                    && flowAliased.TotalTokens == 11
                    && flowAliased.Project?.WorktreeId is null
                    && flowAliased.Project?.WorktreeDisplayAlias is null
                    && flowAggregate.TotalTokens == 13
                    && flowAggregate.Project?.DisplayAlias is null,
                    "Advanced flow collapsed an explicitly aliased raw unknown ID.");

                var report = await repository.GetUsageReportAsync(
                    new UsageReportQuery(
                        now.AddMinutes(-1),
                        now.AddMinutes(1),
                        Period: "total",
                        GroupBy: "project",
                        DimensionLimit: 20,
                        RowLimit: 100));
                var reportAliased = report.Rows.Single(
                    item => item.DimensionKey == aliasedIdentity.ProjectId);
                var reportAggregate = report.Rows.Single(
                    item => item.DimensionKey == "unknown:all");
                Expect(
                    reportAliased.DimensionLabel == alias
                    && reportAliased.TotalTokens == 11
                    && reportAliased.Project?.WorktreeId is null
                    && reportAliased.Project?.WorktreeDisplayAlias is null
                    && reportAggregate.TotalTokens == 13
                    && reportAggregate.Project?.DisplayAlias is null,
                    "Usage report collapsed an explicitly aliased raw unknown ID.");
            });
    }

    public static async Task NestedManifestIdentityIsConsistentAcrossAnalyticsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, root) =>
            {
                var repositoryRoot = Path.Combine(root, "research-workspace");
                var tokenScopePath = Path.Combine(
                    repositoryRoot,
                    "code",
                    "tokenscope");
                var widgetPath = Path.Combine(
                    repositoryRoot,
                    "apps",
                    "monitor-widget");
                Directory.CreateDirectory(Path.Combine(repositoryRoot, ".git"));
                Directory.CreateDirectory(tokenScopePath);
                Directory.CreateDirectory(widgetPath);
                await File.WriteAllTextAsync(
                    Path.Combine(tokenScopePath, "TokenScope.csproj"),
                    "<Project Sdk=\"Microsoft.NET.Sdk\" />");
                await File.WriteAllTextAsync(
                    Path.Combine(widgetPath, "package.json"),
                    "{\"name\":\"monitor-widget\"}");

                const string tokenScopeSessionId = "manifest-tokenscope-session";
                const string widgetSessionId = "manifest-widget-session";
                var observedAt = DateTimeOffset.UtcNow;
                var tokenScopeIdentity = ProjectIdentityResolver.Resolve(
                    tokenScopePath,
                    tokenScopeSessionId,
                    "stale-outer-name");
                var widgetIdentity = ProjectIdentityResolver.Resolve(
                    widgetPath,
                    widgetSessionId,
                    "stale-outer-name");
                Expect(
                    tokenScopeIdentity.Source
                        == ProjectIdentityResolver.ProjectManifestSource
                    && widgetIdentity.Source
                        == ProjectIdentityResolver.ProjectManifestSource
                    && tokenScopeIdentity.ProjectId.StartsWith(
                        "p3:",
                        StringComparison.Ordinal)
                    && tokenScopeIdentity.ProjectId != widgetIdentity.ProjectId
                    && tokenScopeIdentity.WorktreeId is not null
                    && tokenScopeIdentity.WorktreeId == widgetIdentity.WorktreeId
                    && tokenScopeIdentity.RepositoryId is not null
                    && tokenScopeIdentity.RepositoryId == widgetIdentity.RepositoryId,
                    "Nested manifest fixture did not retain distinct projects and one outer Git scope.");

                await repository.UpsertSessionAsync(
                    CreateSession(
                        tokenScopeSessionId,
                        "stale-outer-name",
                        tokenScopePath,
                        "gpt-manifest",
                        observedAt));
                await repository.UpsertSessionAsync(
                    CreateSession(
                        widgetSessionId,
                        "stale-outer-name",
                        widgetPath,
                        "gpt-manifest",
                        observedAt.AddSeconds(1)));
                Expect(
                    await repository.InsertMessageAsync(
                        new MessageObservation(
                            "manifest-tokenscope-message",
                            "codex",
                            tokenScopeSessionId,
                            observedAt,
                            "user",
                            "nested tokenscope content",
                            tokenScopePath))
                    && await repository.InsertMessageAsync(
                        new MessageObservation(
                            "manifest-widget-message",
                            "codex",
                            widgetSessionId,
                            observedAt.AddSeconds(1),
                            "user",
                            "nested widget content",
                            widgetPath)),
                    "Nested manifest content fixtures were not inserted.");
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "manifest-tokenscope-sample",
                        tokenScopeSessionId,
                        observedAt,
                        31,
                        31));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "manifest-widget-sample",
                        widgetSessionId,
                        observedAt.AddSeconds(1),
                        17,
                        17));

                await repository.SetProjectAliasAsync(
                    tokenScopeIdentity.RepositoryId!,
                    "Research Repository Alias");
                await repository.SetProjectAliasAsync(
                    tokenScopeIdentity.WorktreeId!,
                    "Research Workspace Alias");
                await repository.SetProjectAliasAsync(
                    tokenScopeIdentity.ProjectId,
                    "TokenScope Project Alias");

                var usage = await repository.GetUsageAnalyticsAsync(24, 20);
                var usageTokenScope = usage.Projects.Single(
                    item => item.Key == tokenScopeIdentity.ProjectId);
                var usageWidget = usage.Projects.Single(
                    item => item.Key == widgetIdentity.ProjectId);
                ExpectManifestIdentity(
                    usageTokenScope.Project,
                    tokenScopeIdentity,
                    "TokenScope Project Alias",
                    "TokenScope usage");
                ExpectManifestIdentity(
                    usageWidget.Project,
                    widgetIdentity,
                    "Research Workspace Alias",
                    "Widget usage");

                var content = await repository.GetContentAnalyticsAsync(
                    observedAt.AddHours(-1),
                    dimensionLimit: 20,
                    sessionLimit: 20);
                var contentTokenScope = content.Projects.Single(
                    item => item.Key == tokenScopeIdentity.ProjectId);
                var contentWidget = content.Projects.Single(
                    item => item.Key == widgetIdentity.ProjectId);
                ExpectManifestIdentity(
                    contentTokenScope.Project,
                    tokenScopeIdentity,
                    "TokenScope Project Alias",
                    "TokenScope content project");
                ExpectManifestIdentity(
                    contentWidget.Project,
                    widgetIdentity,
                    "Research Workspace Alias",
                    "Widget content project");
                ExpectManifestIdentity(
                    content.Sessions.Single(
                        item => item.SessionId == tokenScopeSessionId).Project,
                    tokenScopeIdentity,
                    "TokenScope Project Alias",
                    "TokenScope content session");

                var flowByWorktree = await repository.GetAdvancedTokenFlowAsync(
                    new TokenFlowQuery(
                        observedAt.AddMinutes(-1),
                        observedAt.AddMinutes(1),
                        BucketSeconds: 5,
                        IncludeEmptyBuckets: false,
                        GroupBy: "project",
                        SeriesLimit: 20,
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: tokenScopeIdentity.WorktreeId)));
                Expect(
                    flowByWorktree.Series.Count == 2
                    && flowByWorktree.Series.Sum(
                        static item => item.TotalTokens) == 48,
                    "Worktree filter did not include both nested manifest projects.");
                ExpectManifestIdentity(
                    flowByWorktree.Series.Single(
                        item => item.Key == tokenScopeIdentity.ProjectId).Project,
                    tokenScopeIdentity,
                    "TokenScope Project Alias",
                    "TokenScope advanced flow");
                ExpectManifestIdentity(
                    flowByWorktree.Series.Single(
                        item => item.Key == widgetIdentity.ProjectId).Project,
                    widgetIdentity,
                    "Research Workspace Alias",
                    "Widget advanced flow");

                var reportByRepository = await repository.GetUsageReportAsync(
                    new UsageReportQuery(
                        observedAt.AddMinutes(-1),
                        observedAt.AddMinutes(1),
                        Period: "total",
                        GroupBy: "project",
                        DimensionLimit: 20,
                        RowLimit: 100,
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: tokenScopeIdentity.RepositoryId)));
                Expect(
                    reportByRepository.Rows.Count == 2
                    && reportByRepository.Rows.Sum(
                        static item => item.TotalTokens) == 48,
                    "Repository filter did not include both nested manifest projects.");
                ExpectManifestIdentity(
                    reportByRepository.Rows.Single(
                        item => item.DimensionKey
                            == tokenScopeIdentity.ProjectId).Project,
                    tokenScopeIdentity,
                    "TokenScope Project Alias",
                    "TokenScope usage report");
                ExpectManifestIdentity(
                    reportByRepository.Rows.Single(
                        item => item.DimensionKey
                            == widgetIdentity.ProjectId).Project,
                    widgetIdentity,
                    "Research Workspace Alias",
                    "Widget usage report");
            });
    }

    public static async Task AdvancedFlowGroupsFiltersAndBoundsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var alpha = CreateSession(
                    "flow-alpha",
                    "alpha-project",
                    @"C:\workspace\alpha-project",
                    "gpt-alpha",
                    now) with
                {
                    AgentNickname = "alpha-builder",
                    AgentRole = "implementation"
                };
                var beta = CreateSession(
                    "flow-beta",
                    "beta-project",
                    @"C:\workspace\beta-project",
                    "gpt-beta",
                    now) with
                {
                    SessionKind = "subagent",
                    AgentNickname = "beta-reviewer",
                    AgentRole = "review"
                };
                await repository.UpsertSessionAsync(alpha);
                await repository.UpsertSessionAsync(beta);
                await RecordModelEvidenceAsync(repository, alpha, beta);
                await repository.InsertToolObservationAsync(
                    new ToolObservation(
                        "tool-alpha",
                        "codex",
                        alpha.SessionId,
                        now.AddSeconds(-22),
                        "exec",
                        "shell",
                        "call-alpha",
                        10,
                        alpha.ProjectPath));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "flow-alpha-a",
                        alpha.SessionId,
                        now.AddSeconds(-20),
                        100,
                        70));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "flow-alpha-b",
                        alpha.SessionId,
                        now.AddSeconds(-8),
                        170,
                        70));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "flow-beta-a",
                        beta.SessionId,
                        now.AddSeconds(-12),
                        300,
                        300));

                var service = new TokenFlowAnalyticsService(repository);
                var grouped = await service.GetSnapshotAsync(
                    new TokenFlowQuery(
                        now.AddSeconds(-30),
                        now.AddSeconds(1),
                        BucketSeconds: 5,
                        IncludeEmptyBuckets: true,
                        GroupBy: "session",
                        SeriesLimit: 10,
                        PointLimit: 100));
                Expect(grouped.Series.Count == 2, "Session grouping lost a series.");
                Expect(
                    grouped.Series.Sum(static series => series.TotalTokens) == 440,
                    "Session grouping changed exact deltas.");
                Expect(
                    grouped.Series.All(
                        static series => series.Points.All(
                            static point => point.BucketSeconds == 5)),
                    "Five-second flow did not retain five-second buckets.");
                Expect(
                    grouped.SchemaVersion == 3
                    && grouped.Series.SelectMany(static item => item.Points)
                        .Any(
                            static point => !point.HasSamples
                                && point.TimeCoverageState
                                    == TokenFlowCoverageStates.NoEvent
                                && point.GapReason == "no_token_event_in_bucket"
                                && point.Provenance == ProvenanceGrade.LocalExact)
                    && grouped.Series.SelectMany(static item => item.Points)
                        .Any(
                            static point => !point.HasSamples
                                && point.TimeCoverageState
                                    == TokenFlowCoverageStates.Unavailable
                                && point.Provenance
                                    == ProvenanceGrade.StaleOrUnknown)
                    && grouped.Coverage.FilledGapPointCount
                        == grouped.Series.SelectMany(static item => item.Points)
                            .Count(
                                static point =>
                                    TokenFlowCoverageStates.BreaksContinuity(
                                        point.TimeCoverageState)),
                    "Advanced flow conflated no-event buckets with broken source coverage.");

                var alphaProject = ProjectIdentityResolver.Resolve(
                    alpha.ProjectPath,
                    alpha.SessionId,
                    alpha.ProjectName);
                var filtered = await service.GetSnapshotAsync(
                    new TokenFlowQuery(
                        now.AddMinutes(-1),
                        now.AddSeconds(1),
                        BucketSeconds: 1,
                        IncludeEmptyBuckets: false,
                        GroupBy: "model",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: alphaProject.ProjectId)));
                Expect(
                    filtered.Series.Count == 1
                    && filtered.Series[0].Key == "gpt-alpha"
                    && filtered.Series[0].TotalTokens == 140,
                    "Project filter or model grouping attributed the wrong tokens.");

                var tools = await service.GetSnapshotAsync(
                    new TokenFlowQuery(
                        now.AddMinutes(-1),
                        now.AddSeconds(1),
                        BucketSeconds: 5,
                        IncludeEmptyBuckets: false,
                        GroupBy: "tool",
                        Filter: new TokenAnalyticsFilter(SessionId: alpha.SessionId)));
                Expect(
                    tools.Series.Count == 1
                    && tools.Series[0].Key == "shell:exec"
                    && tools.Series[0].Attribution.Contains(
                        "nearest_prior_tool",
                        StringComparison.Ordinal),
                    "Derived tool attribution was missing or mislabeled.");

                var bounded = await service.GetSnapshotAsync(
                    new TokenFlowQuery(
                        now.AddDays(-90),
                        now,
                        BucketSeconds: 1,
                        IncludeEmptyBuckets: true,
                        GroupBy: "session",
                        SeriesLimit: 20,
                        PointLimit: 600));
                Expect(bounded.Downsampled && bounded.BucketSeconds > 1,
                    "A long, over-fine query was not downsampled.");
                Expect(
                    bounded.Series.Sum(static series => series.Points.Count)
                    <= TelemetryRepository.MaximumAdvancedTokenFlowTotalPoints,
                    "The server-side total point bound was exceeded.");
            });
    }

    public static async Task BurnAndRunwayRespectEvidenceThresholdsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                const string sessionId = "runway-session";
                await repository.UpsertSessionAsync(
                    CreateSession(
                        sessionId,
                        "runway-project",
                        @"C:\workspace\runway-project",
                        "gpt-runway",
                        now) with
                    {
                        ContextWindow = 100_000
                    });
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "burn-30m",
                        sessionId,
                        now.AddMinutes(-30),
                        1_000,
                        1_000));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "burn-4m",
                        sessionId,
                        now.AddMinutes(-4),
                        1_500,
                        500));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "burn-now",
                        sessionId,
                        now.AddSeconds(-30),
                        1_700,
                        200));

                var reset = now.AddHours(4);
                foreach (var quota in new[]
                         {
                             ("quota-a", now.AddMinutes(-20), 20d),
                             ("quota-b", now.AddMinutes(-10), 21d),
                             ("quota-c", now.AddMinutes(-1), 22d)
                         })
                {
                    await repository.InsertQuotaSampleAsync(
                        quota.Item1,
                        "codex",
                        sessionId,
                        quota.Item2,
                        new QuotaWindow(
                            "primary",
                            quota.Item3,
                            300,
                            reset,
                            "pro",
                            ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2 });
                }

                var otel = new List<CodexOtelEvent>
                {
                    new()
                    {
                        EventKey = "context-start",
                        Timestamp = now.AddMinutes(-4),
                        EventName = "codex.conversation_starts",
                        ConversationId = sessionId,
                        ContextWindow = 100_000
                    }
                };
                foreach (var observation in new[]
                         {
                             ("context-a", now.AddMinutes(-6), 20_000L),
                             ("context-b", now.AddMinutes(-3.5), 25_000L),
                             ("context-c", now.AddMinutes(-1), 30_000L)
                         })
                {
                    otel.Add(
                        new CodexOtelEvent
                        {
                            EventKey = observation.Item1,
                            Timestamp = observation.Item2,
                            EventName = "codex.sse_event",
                            EventKind = "response.completed",
                            ConversationId = sessionId,
                            Usage = new TokenUsage(
                                observation.Item3,
                                0,
                                0,
                                100,
                                0,
                                observation.Item3 + 100)
                        });
                }

                await repository.InsertCodexOtelEventsAsync(otel);
                var service = new RunwayAnalyticsService(repository);
                var snapshot = await service.GetSnapshotAsync(
                    new TokenAnalyticsFilter(SessionId: sessionId),
                    now);
                Expect(
                    snapshot.TokenBurn.Single(item => item.WindowMinutes == 1).State
                        == "known",
                    "One-minute exact burn remained unknown despite a recent delta.");
                Expect(
                    snapshot.TokenBurn.Single(item => item.WindowMinutes == 60)
                        .TotalTokens == 1_700,
                    "Sixty-minute burn changed the exact token total.");
                Expect(
                    snapshot.Quota.State == "observed"
                    && snapshot.Quota.BurnPercentPerHour > 0
                    && snapshot.Quota.LastsUntilReset is null && snapshot.Quota.EstimatedExhaustedAt is null
                    && snapshot.Quota.Provenance == ProvenanceGrade.DerivedEstimate,
                    "Reset-aware quota runway was not derived from same-reset official samples.");
                Expect(
                    snapshot.SchemaVersion == 2
                    && snapshot.ContractVersion == 2
                    && snapshot.Quota.Source == QuotaSources.CodexAppServerV2
                    && snapshot.Quota.CoverageMinutes is > 18 and < 20
                    && snapshot.Quota.DistinctValueCount == 3
                    && snapshot.Context.Source
                        == "codex_otel_response_input_tokens"
                    && snapshot.Context.CoverageMinutes == 5
                    && snapshot.Context.DistinctValueCount == 3,
                    "Runway v2 omitted its source or observation evidence.");
                Expect(
                    snapshot.Context.State == "known"
                    && snapshot.Context.CurrentContextTokens == 30_000
                    && snapshot.Context.GrowthTokensPerMinute is > 1_900 and < 2_100
                    && snapshot.Context.EstimatedMinutesRemaining is null && snapshot.Context.Latest?.RemainingTokens == 70_000
                    && snapshot.Context.Interval.Method == "observed_range"
                    && snapshot.Context.PairCount == 3,
                    "Per-session context runway did not use the post-compaction OTel slope.");

                var withoutSession = await service.GetSnapshotAsync(
                    new TokenAnalyticsFilter(),
                    now);
                Expect(
                    withoutSession.Context.State == "unknown"
                    && withoutSession.Context.Reason == "session_filter_required",
                    "Context runway invented a session without a filter.");

                await repository.InsertQuotaSampleAsync(
                    "quota-new-reset",
                    "codex",
                    sessionId,
                    now.AddSeconds(1),
                    new QuotaWindow(
                        "primary",
                        1,
                        300,
                        reset.AddDays(1),
                        "pro",
                        ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2 });
                await repository.InsertQuotaSampleAsync(
                    "zz-quota-secondary-same-time",
                    "codex",
                    sessionId,
                    now.AddSeconds(1),
                    new QuotaWindow(
                        "secondary",
                        55,
                        10_080,
                        reset.AddDays(7),
                        "pro",
                        ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2 });
                var sparseReset = await service.GetSnapshotAsync(
                    new TokenAnalyticsFilter(SessionId: sessionId),
                    now.AddSeconds(2));
                Expect(
                    sparseReset.Quota.State == "observed"
                    && sparseReset.Quota.WindowName == "primary"
                    && sparseReset.Quota.EstimatedMinutesRemaining is null
                    && sparseReset.Quota.BurnPercentPerHour is null
                    && sparseReset.Quota.SampleCount == 1,
                    $"Quota runway did not prefer the primary reset cycle: {JsonSerializer.Serialize(sparseReset.Quota)}");

                var steppedReset = reset.AddDays(2);
                var steppedTimes = new[] { 1d, 6d, 11d, 16d, 21d };
                var steppedValues = new[] { 50d, 50d, 51d, 51d, 52d };
                for (var index = 0; index < steppedTimes.Length; index++)
                {
                    await repository.InsertQuotaSampleAsync(
                        $"quota-stepped-{index}",
                        "codex",
                        sessionId,
                        now.AddMinutes(steppedTimes[index]),
                        new QuotaWindow(
                            "primary",
                            steppedValues[index],
                            300,
                            steppedReset,
                            "pro",
                            ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2 });
                }

                var stepped = (await service.GetSnapshotAsync(
                    new TokenAnalyticsFilter(SessionId: sessionId),
                    now.AddMinutes(21).AddSeconds(1))).Quota;
                var modes = stepped.Modes.ToDictionary(
                    static item => item.Mode,
                    StringComparer.Ordinal);
                Expect(
                    modes.Count == 3
                    && modes["recent"].State == "observed"
                    && modes["continuous_active"].Reason == "continuous_activity_not_measured"
                    && modes["continuous_active"].EstimatedMinutesRemaining is null
                    && modes["intermittent"].State == "observed"
                    && new[] { modes["recent"], modes["intermittent"] }.All(
                        mode => mode.EstimatedMinutesRemaining is null
                            && mode.EstimatedExhaustedAt is null && mode.BurnPercentPerHour > 0
                            && mode.ActiveIntervalCount == 2),
                    "Observed runway projected unmeasured continuous activity or left its cycle.");

                var flatReset = reset.AddDays(3);
                for (var index = 0; index < 3; index++)
                {
                    await repository.InsertQuotaSampleAsync(
                        $"quota-flat-{index}",
                        "codex",
                        sessionId,
                        now.AddMinutes(25 + index * 5),
                        new QuotaWindow(
                            "primary",
                            10,
                            300,
                            flatReset,
                            "pro",
                            ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2 });
                }

                var flatQuota = (await service.GetSnapshotAsync(
                    new TokenAnalyticsFilter(SessionId: sessionId),
                    now.AddMinutes(35).AddSeconds(1))).Quota;
                Expect(
                    flatQuota.Modes.Count == 3
                    && flatQuota.Modes.Where(static mode => mode.Mode != "continuous_active").All(
                        static mode => mode.State == "stable"
                            && mode.BurnPercentPerHour == 0
                            && mode.EstimatedExhaustedAt is null
                            && mode.LastsUntilReset is null),
                    "Flat quota evidence left a mode blank or invented an exhaustion time.");
            });

        // Dense quota sources repeat the same rounded percentage many times.
        // The user-facing recent mode is a time-window estimate, not the last
        // four database rows, and reset targets that differ by a few seconds
        // are still one official cycle.
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var reset = now.AddHours(6);
                var observations = new List<(DateTimeOffset At, double Used, int ResetOffset)>
                {
                    (now.AddMinutes(-59), 50, 0),
                    (now.AddMinutes(-54), 51, 1),
                    (now.AddMinutes(-49), 52, 3)
                };
                observations.AddRange(
                    Enumerable.Range(1, 20)
                        .Select(index => (
                            now.AddMinutes(-5).AddSeconds(index * 12),
                            52d,
                            index % 4)));
                for (var index = 0; index < observations.Count; index++)
                {
                    var observation = observations[index];
                    await repository.InsertQuotaSampleAsync(
                        $"quota-dense-plateau-{index}",
                        "codex",
                        null,
                        observation.At,
                        new QuotaWindow(
                            "primary",
                            observation.Used,
                            10_080,
                            reset.AddSeconds(observation.ResetOffset),
                            "pro",
                            ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2 });
                }

                var normalized = await repository.GetQuotaRunwayObservationsAsync(
                    now.AddHours(-2));
                var quota = (await new RunwayAnalyticsService(repository)
                    .GetSnapshotAsync(generatedAt: now.AddSeconds(1))).Quota;
                var modes = quota.Modes.ToDictionary(
                    static mode => mode.Mode,
                    StringComparer.Ordinal);
                Expect(
                    normalized.Count < observations.Count
                    && normalized.First().UsedPercent == 50
                    && normalized.Last().UsedPercent == 52,
                    "Runway input did not minute-deduplicate or tolerate second-level reset-target drift.");
                Expect(
                    modes["recent"].State == "observed"
                    && modes["continuous_active"].State == "unavailable"
                    && modes["intermittent"].State == "observed"
                    && modes["recent"].BurnPercentPerHour is > 2 and < 3
                    && modes["recent"].EstimatedMinutesRemaining is null
                    && modes["recent"].EstimatedExhaustedAt is null
                    && modes["recent"].LastsUntilReset is null,
                    "The observed rate was lost, or the forecast extended beyond the reset.");
            });
    }

    public static Task ContextRunwayShortSegments()
    {
        var at = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
        ContextRunwayObservation SampleAt(double offset, long tokens, long window = 100_000) =>
            new(at.AddMinutes(offset), "test", tokens, window, ProvenanceGrade.LocalExact);
        ContextRunwaySnapshot Run(params ContextRunwayObservation[] rows) =>
            RunwayAnalyticsService.CalculateContextRunway("test", rows, at);

        var single = Run(SampleAt(-2, 80_000), SampleAt(-1, 10_000));
        Expect(single.SampleCount == 1 && single.ReasonCode == "single_context_reading"
            && single.CoverageMinutes == 0 && single.Latest?.RemainingTokens == 90_000
            && single.GrowthTokensPerMinute is null, "A single post-compaction observation was lost.");
        var same = Run(SampleAt(-1, 10_000), SampleAt(-1, 10_100));
        Expect(same.ReasonCode == "same_context_timestamp" && same.PairCount == 0
            && same.DistinctTimeCount == 1, "Zero elapsed time was treated as growth.");
        var pair = Run(SampleAt(-.5, 10_000), SampleAt(0, 10_500), SampleAt(1, 99_000));
        Expect(pair.GrowthTokensPerMinute == 1000 && pair.EstimatedMinutesRemaining is null && pair.Latest?.RemainingTokens == 89_500
            && pair.Interval.Method == "point_only" && pair.EstimatedExhaustedAt is null,
            "A sub-minute pair was gated or a future observation leaked in.");
        var four = Run(SampleAt(-3, 1000), SampleAt(-2, 1100), SampleAt(-1, 1500), SampleAt(0, 1800));
        Expect(four.Interval is { Method: "observed_range", GrowthLow: 100, GrowthHigh: 400 }
            && four.PairCount == 6 && four.Interval.MinutesLow is null && four.Latest?.RemainingTokens == 98_200
            && four.EstimatedMinutesRemaining is null && four.Interval.MinutesHigh is null,
            "The observed growth range was lost or a personal duration was extrapolated.");
        var slow = Run(SampleAt(-4, 1000), SampleAt(-3, 1000), SampleAt(-2, 1000),
            SampleAt(-1, 3000), SampleAt(0, 4000));
        Expect(slow.Interval is { Method: "order_statistics", GrowthLow: 0, MinutesLow: null, MinutesHigh: null,
            OneSided: null } && slow.Latest?.RemainingTokens == 96_000 && slow.EstimatedMinutesRemaining is null, "A slow endpoint fabricated an upper bound.");
        var full = Run(SampleAt(0, 100000));
        Expect(full.State == "known" && full.EstimatedMinutesRemaining is null && full.Latest?.RemainingTokens == 0 &&
            full.ReasonCode == "context_limit_reached", "A directly observed limit needs no slope.");
        var stale = Run(SampleAt(-33, 10000), SampleAt(-32, 12000));
        Expect(stale.IsStale && stale.SampleCount == 2 && stale.CoverageMinutes == 1 &&
            stale.EstimatedMinutesRemaining is null && stale.GrowthTokensPerMinute == 2000 && stale.Latest?.RemainingTokens == 88_000, "Staleness erased the last observed slope.");
        var switched = Run(SampleAt(-2, 9900), SampleAt(-1, 10000, 200000), SampleAt(0, 12000, 200000));
        Expect(switched.PairCount == 1 && switched.Latest?.RemainingTokens == 188_000 && switched.EstimatedMinutesRemaining is null,
            "Changing context capacity did not start a new segment.");
        return Task.CompletedTask;
    }

    public static async Task RunwayIsolatesSourceCyclesAndCalibratesConfidenceAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var reset = now.AddHours(6);
                // A fresher unscoped JSONL observation must not replace the
                // current official account series used for prediction.
                var localTimes = new[] { -30d, -20d, -10d, -0.1d };
                for (var index = 0; index < localTimes.Length; index++)
                {
                    await repository.InsertQuotaSampleAsync(
                        $"quota-local-{index}",
                        "codex",
                        null,
                        now.AddMinutes(localTimes[index]),
                        new QuotaWindow(
                            "primary",
                            20 + index,
                            300,
                            reset,
                            "pro",
                            ProvenanceGrade.OfficialLive));
                }

                var appTimes = new[] { -41d, -35d, -30d, -25d, -20d, -15d, -10d, -1d };
                var appValues = new[] { 40d, 41d, 42d, 70d, 43d, 44d, 45d, 46d };
                for (var index = 0; index < appTimes.Length; index++)
                {
                    await repository.InsertQuotaSampleAsync(
                        $"quota-app-{index}",
                        "codex",
                        null,
                        now.AddMinutes(appTimes[index]),
                        new QuotaWindow(
                            "primary",
                            appValues[index],
                            300,
                            reset,
                            "pro",
                            ProvenanceGrade.OfficialLive)
                        {
                            Source = QuotaSources.CodexAppServerV2,
                            FetchedAt = now.AddMinutes(appTimes[index])
                        });
                }

                var selected = await repository.GetQuotaRunwayObservationsAsync(
                    now.AddHours(-2));
                Expect(
                    selected.Count == appTimes.Length
                    && selected.All(
                        static item =>
                            item.Source == QuotaSources.CodexAppServerV2)
                    && selected.All(item => item.ResetsAt == reset),
                    "Quota runway mixed sources after selecting its lead identity.");

                var service = new RunwayAnalyticsService(repository);
                var quota = (await service.GetSnapshotAsync(
                    generatedAt: now)).Quota;
                Expect(
                    quota.State == "observed"
                    && quota.Source == QuotaSources.CodexAppServerV2
                    // The previously isolated 70% poll is followed by a
                    // confirmed H2 drop to 43%. V2 retains that old regime
                    // but uses only 43 -> 46 over 19 minutes for this one.
                    && quota.SampleCount == 4 && quota.DistinctValueCount == 4
                    && quota.CoverageMinutes == 19
                    && quota.BurnPercentPerHour is > 9.47 and < 9.48,
                    $"The v2 quota trend did not isolate the conflicting meter: {JsonSerializer.Serialize(quota)}");
                Expect(
                    quota.EstimatedExhaustedAt is null && quota.EstimatedMinutesRemaining is null
                    && quota.LastsUntilReset is null && quota.ObservationEndedAt is not null
                    && quota.Modes.All(m => m.EstimatedMinutesRemaining is null && m.EstimatedExhaustedAt is null),
                    "Measured rates cannot be converted to personal exhaustion or reset predictions.");

                foreach (var session in new[]
                         {
                             (
                                 Id: "context-short",
                                 Minutes: new[] { -5d, -3d, -1d },
                                 Values: new[] { 10_000L, 12_000L, 14_000L }),
                             (
                                 Id: "context-medium",
                                 Minutes: new[] { -11d, -8.5d, -6d, -3.5d, -1d },
                                 Values: new[] { 10_000L, 12_000L, 14_000L, 16_000L, 18_000L }),
                             (
                                 Id: "context-high",
                                 Minutes: new[] { -36d, -31d, -26d, -21d, -16d, -11d, -6d, -1d },
                                 Values: new[] { 10_000L, 12_000L, 14_000L, 16_000L, 18_000L, 20_000L, 22_000L, 24_000L }),
                             (
                                 Id: "context-flat",
                                 Minutes: new[] { -11d, -8.5d, -6d, -3.5d, -1d },
                                 Values: new[] { 10_000L, 10_000L, 10_000L, 10_000L, 10_000L }),
                             (
                                 Id: "context-compacted",
                                 Minutes: new[] { -12d, -10d, -6d, -3.5d, -1d },
                                 Values: new[] { 70_000L, 80_000L, 10_000L, 15_000L, 20_000L })
                         })
                {
                    await repository.UpsertSessionAsync(
                        CreateSession(
                            session.Id,
                            "runway-project",
                            @"C:\workspace\runway-project",
                            "gpt-runway",
                            now) with
                        {
                            ContextWindow = 100_000
                        });
                    var events = new List<CodexOtelEvent>
                    {
                        new()
                        {
                            EventKey = $"{session.Id}-start",
                            Timestamp = now.AddMinutes(session.Minutes.Min() - 1),
                            EventName = "codex.conversation_starts",
                            ConversationId = session.Id,
                            ContextWindow = 100_000
                        }
                    };
                    for (var index = 0; index < session.Minutes.Length; index++)
                    {
                        events.Add(
                            new CodexOtelEvent
                            {
                                EventKey = $"{session.Id}-{index}",
                                Timestamp = now.AddMinutes(session.Minutes[index]),
                                EventName = "codex.sse_event",
                                EventKind = "response.completed",
                                ConversationId = session.Id,
                                Usage = new TokenUsage(
                                    session.Values[index],
                                    0,
                                    0,
                                    100,
                                    0,
                                    session.Values[index] + 100)
                            });
                    }

                    await repository.InsertCodexOtelEventsAsync(events);
                }

                async Task<ContextRunwaySnapshot> ContextAsync(string sessionId) =>
                    (await service.GetSnapshotAsync(
                        new TokenAnalyticsFilter(SessionId: sessionId),
                        now)).Context;

                var brief = await ContextAsync("context-short");
                Expect(brief.State == "known" && brief.CoverageMinutes == 4
                    && brief.SampleCount == 3 && brief.PairCount == 3
                    && brief.Latest is { ContextTokens: 14_000, RemainingTokens: 86_000 }
                    && brief.GrowthTokensPerMinute == 1000 && brief.EstimatedMinutesRemaining is null
                    && brief.Interval is { Method: "observed_range", GrowthLow: 1000, GrowthHigh: 1000, MinutesLow: null, MinutesHigh: null }
                    && brief.Detail.Contains("m≥9", StringComparison.Ordinal),
                    "A short observed segment lost its current reading, pairwise rate or measured range.");

                var medium = await ContextAsync("context-medium");
                Expect(medium.State == "known" && medium.CoverageMinutes == 10
                    && medium.SampleCount == 5 && medium.PairCount == 10
                    && medium.Interval is { Method: "order_statistics", Rank: 1, GrowthLow: 800, GrowthHigh: 800 },
                    "Five distinct instants should yield ten ordered slope samples.");

                var high = await ContextAsync("context-high");
                Expect(high.State == "known" && high.Interval.Rank == 2
                    && high.CoverageMinutes == 35 && high.SampleCount == 8 && high.PairCount == 28
                    && high.DistinctValueCount >= 3 && high.SlopeStability == "stable",
                    "A longer context segment lost its order statistics.");

                var flat = await ContextAsync("context-flat");
                Expect(
                    flat.State == "stable"
                    && flat.Reason == "no_positive_context_growth_observed"
                    && flat.GrowthTokensPerMinute == 0
                    && flat.EstimatedMinutesRemaining is null
                    && flat.EstimatedExhaustedAt is null
                    && flat.SlopeStability == "stable",
                    "A flat Context sequence invented an exhaustion time.");

                var compacted = await ContextAsync("context-compacted");
                Expect(
                    compacted.State == "known"
                    && compacted.SampleCount == 3
                    && compacted.ObservationStartedAt
                        == now.AddMinutes(-6)
                    && compacted.CoverageMinutes == 5
                    && compacted.CurrentContextTokens == 20_000,
                    "Context runway mixed pre-compaction and post-compaction evidence.");

                await repository.InsertQuotaSampleAsync(
                    "quota-null-reset",
                    "codex",
                    null,
                    now,
                    new QuotaWindow(
                        "primary",
                        47,
                        300,
                        null,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now
                    });
                var resetUnknown = (await service.GetSnapshotAsync(
                    generatedAt: now.AddSeconds(1))).Quota;
                Expect(
                    resetUnknown.State == "unknown"
                    && resetUnknown.Reason == "quota_reset_time_unknown"
                    && resetUnknown.Source == QuotaSources.CodexAppServerV2,
                    "A quota cycle without a reset time produced a runway.");

                await repository.InsertQuotaSampleAsync(
                    "quota-expired-reset",
                    "codex",
                    null,
                    now.AddSeconds(2),
                    new QuotaWindow(
                        "primary",
                        48,
                        300,
                        now.AddSeconds(3),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddSeconds(2)
                    });
                var expired = (await service.GetSnapshotAsync(
                    generatedAt: now.AddSeconds(4))).Quota;
                Expect(
                    expired.State == "unknown"
                    && expired.Reason == "quota_window_has_reset",
                    "An expired quota reset produced a runway.");

                await repository.InsertQuotaSampleAsync(
                    "quota-stale-lead",
                    "codex",
                    null,
                    now.AddSeconds(5),
                    new QuotaWindow(
                        "primary",
                        49,
                        300,
                        now.AddHours(6),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddSeconds(5)
                    });
                var stale = (await service.GetSnapshotAsync(
                    generatedAt: now.AddMinutes(20))).Quota;
                Expect(
                    stale.State == "unknown"
                    && stale.Reason == "latest_quota_sample_is_stale",
                    "A stale latest quota sample produced a runway.");
            });
    }

    public static async Task ReportsExportExactRowsAndCostProvenanceAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var alpha = CreateSession(
                    "report-alpha",
                    "report-alpha",
                    @"C:\workspace\report-alpha",
                    "gpt,alpha",
                    now);
                var beta = CreateSession(
                    "report-beta",
                    "report-beta",
                    @"C:\workspace\report-beta",
                    "gpt-beta",
                    now);
                await repository.UpsertSessionAsync(alpha);
                await repository.UpsertSessionAsync(beta);
                await RecordModelEvidenceAsync(repository, alpha, beta);
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "report-alpha-yesterday",
                        alpha.SessionId,
                        now.AddDays(-1).AddMinutes(-1),
                        100,
                        100));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "report-alpha-today",
                        alpha.SessionId,
                        now.AddMinutes(-2),
                        250,
                        150));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "report-beta-today",
                        beta.SessionId,
                        now.AddMinutes(-1),
                        400,
                        400));

                var service = new UsageReportService(repository);
                var report = await service.GetSnapshotAsync(
                    new UsageReportQuery(
                        now.AddDays(-2),
                        now.AddMinutes(1),
                        Period: "day",
                        GroupBy: "model",
                        DimensionLimit: 10,
                        RowLimit: 100));
                Expect(report.Rows.Count == 3,
                    "Daily model report returned the wrong row count.");
                Expect(report.Totals.TotalTokens == 650,
                    "Report totals changed exact token deltas.");
                Expect(
                    report.Rows.All(
                        static row => row.CostAmount is null
                            && row.CostCurrency == "CREDITS"
                            && row.CostSource.Contains(
                                "no_priced_samples",
                                StringComparison.Ordinal)
                            && row.CreditPricedTokens == 0
                            && row.CreditUnpricedTokens == row.TotalTokens
                            && row.Provenance == ProvenanceGrade.LocalExact),
                    "Unknown models were priced or lost explicit credit coverage.");

                foreach (var period in new[] { "week", "month", "total" })
                {
                    var periodReport = await service.GetSnapshotAsync(
                        new UsageReportQuery(
                            now.AddDays(-2),
                            now.AddMinutes(1),
                            Period: period,
                            GroupBy: "none",
                            DimensionLimit: 10,
                            RowLimit: 100));
                    Expect(
                        periodReport.Period == period
                        && periodReport.Rows.Sum(static row => row.TotalTokens) == 650
                        && periodReport.Totals.TotalTokens == 650,
                        $"{period} report changed the arbitrary-range token total.");
                }

                var csv = UsageReportService.ToCsv(report);
                Expect(
                    csv.StartsWith("period_start,period_end", StringComparison.Ordinal)
                    && csv.Contains("\"gpt,alpha\"", StringComparison.Ordinal)
                    && csv.Contains(
                        "official_openai_credits_no_priced_samples",
                        StringComparison.Ordinal),
                    "CSV export is missing quoting or cost provenance.");
                var json = JsonSerializer.Serialize(report);
                Expect(
                    json.Contains(
                        "official_openai_credits_no_priced_samples",
                        StringComparison.Ordinal),
                    "JSON export omitted cost provenance.");
            });
    }

    public static async Task ReportNamedCalendarAsync()
    {
        await WithRepositoryAsync(async (repository, _, root) =>
        {
            const string id = "dst-report";
            var first = DateTimeOffset.Parse("2026-11-01T04:00:00Z");
            await repository.UpsertSessionAsync(CreateSession(id, "dst", root, "gpt-6.2-sol", first));
            var times = new[] { first.AddMinutes(-1), first, first.AddMinutes(90),
                first.AddMinutes(150), first.AddHours(24).AddMinutes(59), first.AddHours(25) };
            for (var i = 0; i < times.Length; i++)
                await repository.InsertTokenSampleAsync(Sample("dst-" + i, id, times[i], (i + 1) * 100, 100));
            var query = new Microsoft.AspNetCore.Http.QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>()
            {
                ["from"] = "2026-10-31T04:00:00Z", ["to"] = "2026-11-02T05:00:00Z",
                ["tz"] = "America/New_York", ["tzOffsetMinutes"] = "ignored"
            });
            var report = await repository.GetUsageReportAsync(TokenAnalyticsApiQueryParser.ParseReport(query));
            Expect(report.TimeZone == "America/New_York" && report.Rows.Count == 2
                && report.Rows[0].TotalTokens == 100 && report.Rows[1].TotalTokens == 400 &&
                report.Rows[1].PeriodStart == first && report.Rows[1].PeriodEnd == first.AddHours(25),
                "The repeated hour or the midnight boundary was shifted to a neighboring day.");
            var zone = AnalyticsCalendar.Resolve("America/New_York");
            var spring = DateTimeOffset.Parse("2026-03-08T05:00:00Z");
            Expect(AnalyticsCalendar.End(spring, zone, "day") == spring.AddHours(23),
                "The spring daylight transition must not create a 24-hour day.");
            Expect(AnalyticsCalendar.End(AnalyticsCalendar.Start(first, zone, "week"), zone, "week")
                == first.AddHours(25), "Monday should be computed in local time.");
        });
    }

    public static async Task ReportsHonorLocalBoundariesAndAliasesAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, root) =>
            {
                var repositoryRoot = Path.Combine(root, "alias-repository");
                var projectPath = Path.Combine(repositoryRoot, "src", "feature");
                var commonGitDirectory = Path.Combine(repositoryRoot, ".git");
                var linkedWorktreeRoot = Path.Combine(root, "alias-linked-worktree");
                var linkedProjectPath = Path.Combine(linkedWorktreeRoot, "src", "linked");
                var linkedGitDirectory =
                    Path.Combine(commonGitDirectory, "worktrees", "linked");
                Directory.CreateDirectory(linkedGitDirectory);
                Directory.CreateDirectory(projectPath);
                Directory.CreateDirectory(linkedProjectPath);
                await File.WriteAllTextAsync(
                    Path.Combine(linkedWorktreeRoot, ".git"),
                    $"gitdir: {linkedGitDirectory}");
                await File.WriteAllTextAsync(
                    Path.Combine(linkedGitDirectory, "commondir"),
                    "../..");
                const string sessionId = "timezone-alias-session";
                const string linkedSessionId = "timezone-alias-linked-session";
                var identity = ProjectIdentityResolver.Resolve(
                    projectPath,
                    sessionId);
                var linkedIdentity = ProjectIdentityResolver.Resolve(
                    linkedProjectPath,
                    linkedSessionId);
                Expect(
                    identity.RepositoryId is not null
                    && identity.ProjectId != identity.RepositoryId,
                    "Alias fixture did not resolve distinct worktree and repository IDs.");
                Expect(
                    linkedIdentity.ProjectId != identity.ProjectId
                    && linkedIdentity.RepositoryId == identity.RepositoryId,
                    "Repository-filter fixture did not resolve two linked worktrees.");
                await repository.UpsertSessionAsync(
                    CreateSession(
                        sessionId,
                        "stale-project-name",
                        projectPath,
                        "gpt-alias",
                        DateTimeOffset.Parse("2026-08-01T00:00:00Z")));
                await repository.UpsertSessionAsync(
                    CreateSession(
                        linkedSessionId,
                        "stale-linked-project-name",
                        linkedProjectPath,
                        "gpt-alias-linked",
                        DateTimeOffset.Parse("2026-08-01T00:00:00Z")));
                await repository.SetProjectAliasAsync(
                    identity.RepositoryId!,
                    "Repository Alias");

                var dayBefore = DateTimeOffset.Parse("2026-07-26T15:30:00Z");
                var dayAfter = DateTimeOffset.Parse("2026-07-26T16:30:00Z");
                var monthBefore = DateTimeOffset.Parse("2026-07-31T15:30:00Z");
                var monthAfter = DateTimeOffset.Parse("2026-07-31T16:30:00Z");
                foreach (var sample in new[]
                         {
                             ("timezone-day-before", dayBefore, 10L, 10L),
                             ("timezone-day-after", dayAfter, 20L, 10L),
                             ("timezone-month-before", monthBefore, 30L, 10L),
                             ("timezone-month-after", monthAfter, 40L, 10L)
                         })
                {
                    await repository.InsertTokenSampleAsync(
                        Sample(
                            sample.Item1,
                            sessionId,
                            sample.Item2,
                            sample.Item3,
                            sample.Item4));
                }
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "timezone-linked-worktree",
                        linkedSessionId,
                        dayAfter.AddMinutes(5),
                        50,
                        50));

                var flowService = new TokenFlowAnalyticsService(repository);
                var repositoryAliasedFlow = await flowService.GetSnapshotAsync(
                    new TokenFlowQuery(
                        dayBefore.AddHours(-1),
                        dayAfter.AddHours(1),
                        BucketSeconds: 300,
                        IncludeEmptyBuckets: false,
                        GroupBy: "project",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: identity.ProjectId)));
                Expect(
                    repositoryAliasedFlow.Series.Single().Label
                        == "Repository Alias"
                    && repositoryAliasedFlow.Series.Single().Project?.DisplayName
                        == "Repository Alias"
                    && repositoryAliasedFlow.Series.Single().Project
                        ?.WorktreeDisplayAlias is null
                    && repositoryAliasedFlow.Series.Single().Project
                        ?.RepositoryDisplayAlias == "Repository Alias"
                    && !repositoryAliasedFlow.Series.Single().Label.Contains(
                        projectPath,
                        StringComparison.OrdinalIgnoreCase),
                    "Advanced flow ignored the repository alias or leaked a path.");

                var reportService = new UsageReportService(repository);
                var repositoryAliasedReport = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        dayBefore.AddHours(-1),
                        dayAfter.AddHours(1),
                        Period: "total",
                        GroupBy: "project",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: identity.ProjectId)));
                Expect(
                    repositoryAliasedReport.Rows.Single().DimensionLabel
                        == "Repository Alias"
                    && repositoryAliasedReport.Rows.Single().Project?.DisplayAlias
                        == "Repository Alias"
                    && repositoryAliasedReport.Rows.Single().Project
                        ?.WorktreeDisplayAlias is null
                    && repositoryAliasedReport.Rows.Single().Project
                        ?.RepositoryDisplayAlias == "Repository Alias",
                    "Usage report ignored the repository alias.");

                await repository.SetProjectAliasAsync(
                    identity.ProjectId,
                    "Worktree Alias");
                var directlyAliasedFlow = await flowService.GetSnapshotAsync(
                    new TokenFlowQuery(
                        dayBefore.AddHours(-1),
                        dayAfter.AddHours(1),
                        BucketSeconds: 300,
                        IncludeEmptyBuckets: false,
                        GroupBy: "project",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: identity.ProjectId)));
                var directlyAliasedReport = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        dayBefore.AddHours(-1),
                        dayAfter.AddHours(1),
                        Period: "total",
                        GroupBy: "project",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: identity.ProjectId)));
                Expect(
                    directlyAliasedFlow.Series.Single().Label == "Worktree Alias"
                    && directlyAliasedFlow.Series.Single().Project
                        ?.WorktreeDisplayAlias == "Worktree Alias"
                    && directlyAliasedFlow.Series.Single().Project
                        ?.RepositoryDisplayAlias == "Repository Alias"
                    && directlyAliasedReport.Rows.Single().DimensionLabel
                        == "Worktree Alias"
                    && directlyAliasedReport.Rows.Single().Project
                        ?.WorktreeDisplayAlias == "Worktree Alias"
                    && directlyAliasedReport.Rows.Single().Project
                        ?.RepositoryDisplayAlias == "Repository Alias",
                    "Project alias did not take precedence over repository alias.");

                var repositoryFilteredFlow = await flowService.GetSnapshotAsync(
                    new TokenFlowQuery(
                        dayBefore.AddHours(-1),
                        dayAfter.AddHours(1),
                        BucketSeconds: 300,
                        IncludeEmptyBuckets: false,
                        GroupBy: "project",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: identity.RepositoryId)));
                var repositoryFilteredReport = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        dayBefore.AddHours(-1),
                        dayAfter.AddHours(1),
                        Period: "total",
                        GroupBy: "project",
                        Filter: new TokenAnalyticsFilter(
                            ProjectId: identity.RepositoryId)));
                Expect(
                    repositoryFilteredFlow.Series.Count == 2
                    && repositoryFilteredFlow.Series.Sum(
                        static series => series.TotalTokens) == 70
                    && repositoryFilteredFlow.Series.Select(
                            static series => series.Key)
                        .ToHashSet(StringComparer.Ordinal)
                        .SetEquals(new[] { identity.ProjectId, linkedIdentity.ProjectId })
                    && repositoryFilteredReport.Rows.Count == 2
                    && repositoryFilteredReport.Rows.Sum(
                        static row => row.TotalTokens) == 70
                    && repositoryFilteredReport.Rows.Select(
                            static row => row.DimensionKey)
                        .ToHashSet(StringComparer.Ordinal)
                        .SetEquals(new[] { identity.ProjectId, linkedIdentity.ProjectId }),
                    "Repository ID filtering did not include every linked worktree.");
                var serializedReport = JsonSerializer.Serialize(
                    directlyAliasedReport,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Expect(
                    serializedReport.Contains(
                        "\"worktreeDisplayAlias\":\"Worktree Alias\"",
                        StringComparison.Ordinal)
                    && serializedReport.Contains(
                        "\"repositoryDisplayAlias\":\"Repository Alias\"",
                        StringComparison.Ordinal),
                    "Usage report serialization omitted explicit alias-layer metadata.");

                var dayWindowStart = dayBefore.AddHours(-1);
                var dayWindowEnd = dayAfter.AddHours(1);
                foreach (var period in new[] { "day", "week" })
                {
                    var local = await reportService.GetSnapshotAsync(
                        new UsageReportQuery(
                            dayWindowStart,
                            dayWindowEnd,
                            Period: period,
                            GroupBy: "none",
                            TimeZoneOffsetMinutes: 8 * 60));
                    var utc = await reportService.GetSnapshotAsync(
                        new UsageReportQuery(
                            dayWindowStart,
                            dayWindowEnd,
                            Period: period,
                            GroupBy: "none"));
                    Expect(
                        local.TimeZone == "UTC+08:00"
                        && local.Rows.Count == 2
                        && utc.TimeZone == "UTC"
                        && utc.Rows.Count == 1,
                        $"{period} report did not split the UTC+8 local boundary.");
                }

                var localDays = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        dayWindowStart,
                        dayWindowEnd,
                        Period: "day",
                        GroupBy: "none",
                        TimeZoneOffsetMinutes: 8 * 60));
                Expect(
                    localDays.Rows.Select(static row => row.PeriodStart)
                        .SequenceEqual(
                            new[]
                            {
                                DateTimeOffset.Parse("2026-07-25T16:00:00Z"),
                                DateTimeOffset.Parse("2026-07-26T16:00:00Z")
                            }),
                    "Daily UTC+8 buckets returned the wrong UTC instants.");
                var localWeeks = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        dayWindowStart,
                        dayWindowEnd,
                        Period: "week",
                        GroupBy: "none",
                        TimeZoneOffsetMinutes: 8 * 60));
                Expect(
                    localWeeks.Rows.Select(static row => row.PeriodStart)
                        .SequenceEqual(
                            new[]
                            {
                                DateTimeOffset.Parse("2026-07-19T16:00:00Z"),
                                DateTimeOffset.Parse("2026-07-26T16:00:00Z")
                            }),
                    "Weekly UTC+8 buckets did not start on local Monday.");

                var monthWindowStart = monthBefore.AddHours(-1);
                var monthWindowEnd = monthAfter.AddHours(1);
                var localMonths = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        monthWindowStart,
                        monthWindowEnd,
                        Period: "month",
                        GroupBy: "none",
                        TimeZoneOffsetMinutes: 8 * 60));
                var utcMonths = await reportService.GetSnapshotAsync(
                    new UsageReportQuery(
                        monthWindowStart,
                        monthWindowEnd,
                        Period: "month",
                        GroupBy: "none"));
                Expect(
                    localMonths.Rows.Count == 2
                    && utcMonths.Rows.Count == 1
                    && localMonths.Rows[0].PeriodStart
                        == DateTimeOffset.Parse("2026-06-30T16:00:00Z")
                    && localMonths.Rows[0].PeriodEnd
                        == DateTimeOffset.Parse("2026-07-31T16:00:00Z")
                    && localMonths.Rows[1].PeriodStart
                        == DateTimeOffset.Parse("2026-07-31T16:00:00Z"),
                    "Monthly UTC+8 buckets or month-end calculation drifted.");
            });
    }

    public static async Task UsageReportsConserveExactDeltasAcrossDimensionsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, root) =>
            {
                var windowStart = DateTimeOffset.Parse("2026-07-26T15:00:00Z");
                var windowEnd = DateTimeOffset.Parse("2026-07-26T18:00:00Z");
                const int utcPlusEightMinutes = 8 * 60;
                const int dimensionLimit = 20;
                const int rowLimit = 100;
                var filter = new TokenAnalyticsFilter();

                var alpha = CreateSession(
                    "conservation-alpha",
                    "conservation-alpha-project",
                    @"C:\workspace\conservation-alpha",
                    "gpt-conservation-alpha",
                    windowStart) with
                {
                    ThreadSource = "user"
                };
                var beta = CreateSession(
                    "conservation-beta",
                    "conservation-beta-project",
                    @"C:\workspace\conservation-beta",
                    "gpt-conservation-beta",
                    windowStart) with
                {
                    ThreadSource = "user"
                };
                await repository.UpsertSessionAsync(alpha);
                await repository.UpsertSessionAsync(beta);

                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-alpha-before-midnight",
                        alpha.SessionId,
                        DateTimeOffset.Parse("2026-07-26T15:30:00Z"),
                        100,
                        100));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-alpha-after-midnight",
                        alpha.SessionId,
                        DateTimeOffset.Parse("2026-07-26T16:30:00Z"),
                        140,
                        40));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-beta-after-midnight",
                        beta.SessionId,
                        DateTimeOffset.Parse("2026-07-26T17:00:00Z"),
                        60,
                        60));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-unattributed",
                        "conservation-unattributed-session",
                        DateTimeOffset.Parse("2026-07-26T17:30:00Z"),
                        25,
                        25));

                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-excluded-baseline",
                        alpha.SessionId,
                        DateTimeOffset.Parse("2026-07-26T16:45:00Z"),
                        500,
                        500) with
                    {
                        IsBaseline = true
                    });
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-excluded-old-epoch",
                        alpha.SessionId,
                        DateTimeOffset.Parse("2026-07-26T16:50:00Z"),
                        700,
                        700));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "conservation-excluded-non-codex",
                        beta.SessionId,
                        DateTimeOffset.Parse("2026-07-26T17:10:00Z"),
                        900,
                        900) with
                    {
                        Provider = "claude"
                    });

                await using (var connection =
                    new Microsoft.Data.Sqlite.SqliteConnection(
                        $"Data Source={Path.Combine(root, "analytics.db")}"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText =
                        """
                        UPDATE token_samples
                        SET quality_epoch = 0
                        WHERE raw_event_key = 'conservation-excluded-old-epoch';
                        """;
                    Expect(
                        await command.ExecuteNonQueryAsync() == 1,
                        "Older-epoch exclusion fixture was not created.");
                }

                var service = new UsageReportService(repository);
                Task<UsageReportSnapshot> ReportAsync(
                    string period,
                    string groupBy)
                {
                    return service.GetSnapshotAsync(
                        new UsageReportQuery(
                            windowStart,
                            windowEnd,
                            Period: period,
                            GroupBy: groupBy,
                            DimensionLimit: dimensionLimit,
                            RowLimit: rowLimit,
                            Filter: filter,
                            TimeZoneOffsetMinutes: utcPlusEightMinutes));
                }

                var global = await ReportAsync("total", "none");
                var byLocalDay = await ReportAsync("day", "none");
                var byProject = await ReportAsync("total", "project");
                var bySession = await ReportAsync("total", "session");
                var reports = new[]
                {
                    ("global", global),
                    ("local day", byLocalDay),
                    ("project", byProject),
                    ("session", bySession)
                };

                Expect(
                    reports.All(static item => !item.Item2.Truncated),
                    "A conservation projection was truncated.");
                Expect(
                    reports.All(
                        static item => item.Item2.TimeZone == "UTC+08:00"),
                    "A conservation projection changed the fixed UTC+08 offset.");
                Expect(
                    reports.All(
                        item => item.Item2.WindowStart == windowStart
                            && item.Item2.WindowEnd == windowEnd
                            && item.Item2.Filter == filter),
                    "A conservation projection changed the common window or filter.");

                Expect(
                    global.Rows.Count == 1
                    && global.Rows[0].TotalTokens == 225
                    && global.Rows[0].SampleCount == 4
                    && global.Totals.TotalTokens == 225
                    && global.Totals.SampleCount == 4
                    && global.Totals.SessionCount == 2
                    && global.Totals.TechnicalTaskCount == 1
                    && global.Totals.ExactTokenAttribution is
                    {
                        DirectExactTokens: 200,
                        FamilyExactTokens: 0,
                        InheritedExactTokens: 0,
                        UnresolvedExactTokens: 25,
                        InheritedIsProvenanceOnly: true
                    }
                    && global.Totals.ExactTokenAttribution
                        .ConservedExactTokens
                        == global.Totals.TotalTokens,
                    "Global exact total included an excluded row or lost an included row.");
                foreach (var (name, report) in reports)
                {
                    ExpectUsageReportRowsConserve(global.Totals, report, name);
                }

                Expect(
                    byLocalDay.Rows.Count == 2
                    && byLocalDay.Rows.Select(static row => row.PeriodStart)
                        .SequenceEqual(
                            new[]
                            {
                                DateTimeOffset.Parse("2026-07-25T16:00:00Z"),
                                DateTimeOffset.Parse("2026-07-26T16:00:00Z")
                            })
                    && byLocalDay.Rows[0].TotalTokens == 100
                    && byLocalDay.Rows[1].TotalTokens == 125,
                    "UTC+08 local-day projection did not conserve across midnight.");

                var unattributedProjects = byProject.Rows
                    .Where(static row => row.DimensionKey == "unknown:all")
                    .ToArray();
                Expect(
                    byProject.Rows.Count == 3
                    && unattributedProjects.Length == 1
                    && unattributedProjects[0].TotalTokens == 25
                    && unattributedProjects[0].SampleCount == 1
                    && unattributedProjects[0].SessionCount == 0
                    && unattributedProjects[0].TechnicalTaskCount == 1
                    && unattributedProjects[0].ExactTokenAttribution is
                    {
                        DirectExactTokens: 0,
                        FamilyExactTokens: 0,
                        InheritedExactTokens: 0,
                        UnresolvedExactTokens: 25
                    },
                    "The unattributed sample was missing, duplicated, or split by project.");
                var unattributedSessions = bySession.Rows
                    .Where(
                        static row => row.DimensionKey
                            == "conservation-unattributed-session")
                    .ToArray();
                Expect(
                    bySession.Rows.Count == 3
                    && unattributedSessions.Length == 1
                    && unattributedSessions[0].TotalTokens == 25
                    && unattributedSessions[0].SampleCount == 1
                    && unattributedSessions[0].SessionCount == 0
                    && unattributedSessions[0].TechnicalTaskCount == 1
                    && unattributedSessions[0].ExactTokenAttribution is
                    {
                        DirectExactTokens: 0,
                        FamilyExactTokens: 0,
                        InheritedExactTokens: 0,
                        UnresolvedExactTokens: 25
                    },
                    "The unattributed sample was missing or duplicated by session.");
            });
    }

    public static async Task TaskBundlesPreserveTokensAndCollapseTechnicalDescendantsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.Now;
                // CreateSession subtracts an hour from each observation.
                // Keep all six starts on the same local day for the daily
                // heatmap assertion, including runs around 00:55–01:00.
                var firstStart = now.AddHours(-1);
                if (firstStart.ToLocalTime().Date != firstStart.AddMinutes(5).ToLocalTime().Date)
                {
                    now = now.AddMinutes(-5);
                }
                var root = CreateSession(
                    "bundle-root",
                    "main-project",
                    @"C:\workspace\main-project",
                    "gpt-5.6-sol",
                    now);
                var child = CreateSession(
                    "bundle-child",
                    "temporary-worktree",
                    @"C:\Users\tester\.codex\worktrees\abc123",
                    "gpt-5.6-terra",
                    now.AddMinutes(1)) with
                {
                    ParentSessionId = root.SessionId,
                    SessionKind = "subagent",
                    AgentRole = "verification",
                    AgentDepth = 1
                };
                var lab = CreateSession(
                    "bundle-lab",
                    "lab-project",
                    @"C:\workspace\lab-project",
                    "gpt-5.6-luna",
                    now.AddMinutes(2));
                var untitledInternal = CreateSession(
                    "bundle-untitled-internal",
                    "internal-project",
                    @"C:\workspace\internal-project",
                    "gpt-5.6-luna",
                    now.AddMinutes(3));
                var semanticCanary = CreateSession(
                    "bundle-semantic-canary",
                    "canary-project",
                    @"C:\workspace\canary-project",
                    "gpt-5.6-luna",
                    now.AddMinutes(4));
                var generatedValidation = CreateSession(
                    "bundle-generated-validation",
                    "Git worktree · ABC123",
                    @"C:\workspace\outputs\codex_context_rotator_lab\cases\ordinary\workspace",
                    "gpt-5.6-luna",
                    now.AddMinutes(5));
                await repository.UpsertSessionAsync(root);
                await repository.UpsertSessionAsync(child);
                await repository.UpsertSessionAsync(lab);
                await repository.UpsertSessionAsync(untitledInternal);
                await repository.UpsertSessionAsync(semanticCanary);
                await repository.UpsertSessionAsync(generatedValidation);
                await repository.UpsertOfficialSessionTitlesAsync(
                    [
                        new SessionTitleMetadata(
                            "codex",
                            root.SessionId,
                            "主任务标题",
                            CodexSessionTitleIndex.OfficialSource,
                            now,
                            1),
                        new SessionTitleMetadata(
                            "codex",
                            lab.SessionId,
                            "lab-generated-check",
                            CodexSessionTitleIndex.OfficialSource,
                            now,
                            2),
                        new SessionTitleMetadata(
                            "codex",
                            semanticCanary.SessionId,
                            "semantic-canary · g01",
                            CodexSessionTitleIndex.OfficialSource,
                            now,
                            3),
                        new SessionTitleMetadata(
                            "codex",
                            generatedValidation.SessionId,
                            "普通标题也不能把实验工作区变成用户任务",
                            CodexSessionTitleIndex.OfficialSource,
                            now,
                            4)
                    ],
                    CodexSessionTitleIndex.OfficialSource,
                    replaceSourceSnapshot: false);
                await repository.InsertTokenSampleAsync(
                    Sample("bundle-root-sample", root.SessionId, now, 100, 100));
                await repository.InsertTokenSampleAsync(
                    Sample("bundle-child-sample", child.SessionId, now.AddSeconds(1), 50, 50));
                await repository.InsertTokenSampleAsync(
                    Sample("bundle-lab-sample", lab.SessionId, now.AddSeconds(2), 25, 25));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "bundle-untitled-sample",
                        untitledInternal.SessionId,
                        now.AddSeconds(3),
                        10,
                        10));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "bundle-canary-sample",
                        semanticCanary.SessionId,
                        now.AddSeconds(4),
                        15,
                        15));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "bundle-generated-validation-sample",
                        generatedValidation.SessionId,
                        now.AddSeconds(5),
                        20,
                        20));

                var usage = await repository.GetUsageAnalyticsAsync(24, 20);
                var mainProject = usage.Projects.Single(
                    item => item.Label == "main-project");
                Expect(
                    mainProject.PeriodExactDeltaTokens == 150
                    && mainProject.SessionCount == 1
                    && mainProject.AuxiliarySessionCount == 1,
                    "Child tokens were not attributed to the root task project.");
                Expect(
                    usage.Projects.All(item => item.Label != "temporary-worktree"),
                    "A child worktree leaked into the user-facing project dimension.");

                var advancedProjects = await repository.GetAdvancedTokenFlowAsync(
                    new TokenFlowQuery(
                        now.AddMinutes(-5),
                        now.AddMinutes(5),
                        BucketSeconds: 60,
                        IncludeEmptyBuckets: false,
                        GroupBy: "project",
                        SeriesLimit: 20));
                var advancedMainProject = advancedProjects.Series.Single(
                    item => item.Label == "main-project");
                Expect(
                    advancedProjects.Series.Sum(static item => item.TotalTokens) == 220
                    && advancedMainProject.TotalTokens == 150
                    && advancedProjects.Series.All(
                        item => item.Label != "temporary-worktree"),
                    "Advanced flow diverged from the shared mother-task project attribution.");

                var advancedSessions = await repository.GetAdvancedTokenFlowAsync(
                    new TokenFlowQuery(
                        now.AddMinutes(-5),
                        now.AddMinutes(5),
                        BucketSeconds: 60,
                        IncludeEmptyBuckets: false,
                        GroupBy: "session",
                        SeriesLimit: 20));
                var advancedRoot = advancedSessions.Series.Single(
                    item => item.Key == root.SessionId);
                Expect(
                    advancedRoot.Label == "主任务标题"
                    && advancedRoot.TotalTokens == 150
                    && advancedSessions.Series.All(
                        item => item.Key != child.SessionId),
                    "Advanced session flow exposed a technical child as a separate task.");
                var advancedUntitled = advancedSessions.Series.Single(
                    item => item.Key == untitledInternal.SessionId);
                Expect(
                    advancedUntitled.Label.StartsWith(
                        "未命名任务 · internal-project · ",
                        StringComparison.Ordinal)
                    && !advancedUntitled.Label.Contains(
                        untitledInternal.SessionId,
                        StringComparison.OrdinalIgnoreCase),
                    "Advanced session flow exposed an unreadable session ID as its label.");

                var filteredMotherTask = await repository.GetAdvancedTokenFlowAsync(
                    new TokenFlowQuery(
                        now.AddMinutes(-5),
                        now.AddMinutes(5),
                        BucketSeconds: 60,
                        IncludeEmptyBuckets: false,
                        GroupBy: "none",
                        Filter: new TokenAnalyticsFilter(
                            SessionId: root.SessionId)));
                Expect(
                    filteredMotherTask.Series.Sum(
                        static item => item.TotalTokens) == 150,
                    "Selecting a mother task did not include all descendant token events.");

                var report = await repository.GetUsageReportAsync(
                    new UsageReportQuery(
                        now.AddMinutes(-5),
                        now.AddMinutes(5),
                        Period: "total",
                        GroupBy: "session"));
                Expect(
                    report.Totals.TotalTokens == 220
                    && report.Totals.SessionCount == 1
                    && report.Totals.TechnicalTaskCount == 4
                    && report.Totals.AuxiliarySessionCount == 1,
                    "Task-level report counts lost tokens or exposed technical rows as main tasks.");
                var rootRow = report.Rows.Single(item => item.DimensionKey == root.SessionId);
                Expect(
                    rootRow.TotalTokens == 150
                    && rootRow.DimensionLabel == "主任务标题"
                    && rootRow.SessionCount == 1
                    && rootRow.AuxiliarySessionCount == 1,
                    "Root task row did not absorb its technical descendant.");
                var untitledRow = report.Rows.Single(
                    item => item.DimensionKey == untitledInternal.SessionId);
                Expect(
                    untitledRow.DimensionLabel.StartsWith(
                        "未命名任务 · internal-project · ",
                        StringComparison.Ordinal)
                    && !untitledRow.DimensionLabel.Contains(
                        untitledInternal.SessionId,
                        StringComparison.OrdinalIgnoreCase),
                    "Usage reports exposed an unreadable session ID as the task label.");

                var activity = await repository.GetSessionActivityDaysAsync(7);
                var rootStartDay = root.StartedAt!.Value
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd");
                var today = activity.Single(
                    item => item.LocalDate == rootStartDay);
                Expect(
                    today.SessionCount == 1
                    && today.TechnicalTaskCount == 4
                    && today.AuxiliarySessionCount == 1,
                    "Activity heatmap still counts raw session records as main tasks.");

                var catalog = await repository.GetSessionCatalogAsync(
                    new SessionCatalogQuery
                    {
                        Limit = 20,
                        CatalogScope = "all",
                        Sort = "sessionId",
                        Direction = "asc"
                    });
                var childCatalogRow = catalog.Items.Single(
                    item => item.SessionId == child.SessionId);
                Expect(
                    childCatalogRow.ProjectName == "main-project"
                    && childCatalogRow.ProjectPath == @"C:\workspace\main-project"
                    && childCatalogRow.Project?.WorktreeId is null,
                    "Technical child detail did not inherit the mother task project identity.");
                var generatedCatalogRow = catalog.Items.Single(
                    item => item.SessionId == generatedValidation.SessionId);
                Expect(
                    generatedCatalogRow.TaskVisibility == "technical_validation",
                    "A generated validation worktree with an ordinary title leaked into user tasks.");
                var userCatalog = await repository.GetSessionCatalogAsync(
                    new SessionCatalogQuery
                    {
                        Limit = 20,
                        CatalogScope = "all",
                        TaskVisibility = "user",
                        Sort = "sessionId",
                        Direction = "asc"
                    });
                Expect(
                    userCatalog.Items.All(
                        item => item.SessionId != generatedValidation.SessionId),
                    "The user-only catalog exposed a generated validation worktree.");
                var visibleCatalog = await repository.GetSessionCatalogAsync(
                    new SessionCatalogQuery
                    {
                        Limit = 20,
                        CatalogScope = "all",
                        TaskVisibility = "visible",
                        Sort = "sessionId",
                        Direction = "asc"
                    });
                Expect(
                    visibleCatalog.Items.Any(item => item.SessionId == root.SessionId)
                    && visibleCatalog.Items.Any(item => item.SessionId == child.SessionId)
                    && visibleCatalog.Items.All(
                        item => item.SessionId != generatedValidation.SessionId),
                    "The task-plus-background catalog did not exclude generated validation worktrees.");
            });
    }

    public static async Task OfficialCreditsFailClosedAndReportCoverageAsync()
    {
        var verifiedAt = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
        Expect(
            CodexCreditRateCard.Estimate(
                "gpt-5.6-sol",
                100,
                25,
                20,
                5, verifiedAt) == 0.01775m,
            "Official GPT-5.6 Sol credit formula drifted.");
        Expect(
            CodexCreditRateCard.Estimate(
                "gpt-6.1-sol",
                100,
                25,
                20,
                5, verifiedAt) == 0.0088125m
            && CodexCreditRateCard.Estimate(
                "gpt-6-astra",
                100,
                25,
                20,
                5, verifiedAt) == 0.044375m,
            "Official GPT-6 credit rates drifted.");
        Expect(
            CodexCreditRateCard.Estimate(
                "gpt-5.6-terra",
                100,
                25,
                20,
                5, verifiedAt) == 0.009875m,
            "Official GPT-5.6 Terra credit formula drifted.");
        Expect(
            CodexCreditRateCard.Estimate(
                "gpt-5.6-luna",
                100,
                25,
                20,
                5, verifiedAt) == 0.0009875m,
            "Official GPT-5.6 Luna credit formula drifted.");
        Expect(
            CodexCreditRateCard.Estimate(
                "codex-auto-review",
                100,
                25,
                20,
                5, verifiedAt) is null,
            "An unknown model alias was guessed into an official rate.");

        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = verifiedAt;
                var priced = CreateSession(
                    "credit-priced",
                    "credit-project",
                    @"C:\workspace\credit-project",
                    "gpt-5.6-sol",
                    now);
                var unknown = CreateSession(
                    "credit-unknown",
                    "credit-project",
                    @"C:\workspace\credit-project",
                    "codex-auto-review",
                    now);
                await repository.UpsertSessionAsync(priced);
                await repository.UpsertSessionAsync(unknown);
                await RecordModelEvidenceAsync(repository, priced, unknown);
                await repository.InsertTokenSampleAsync(
                    Sample("credit-priced-sample", priced.SessionId, now, 100, 100));
                await repository.InsertTokenSampleAsync(
                    Sample("credit-unknown-sample", unknown.SessionId, now.AddSeconds(1), 50, 50));

                var query = new UsageReportQuery(now.AddMinutes(-1), now.AddMinutes(1),
                    Period: "total", GroupBy: "project");
                var report = await repository.GetUsageReportAtAsync(query, verifiedAt);
                Expect(
                    report.Totals.CostAmount > 0
                    && report.Totals.CostCurrency == "CREDITS"
                    && report.Totals.CostSource.EndsWith(
                        "_partial",
                        StringComparison.Ordinal)
                    && report.Totals.CreditPricedTokens == 100
                    && report.Totals.CreditUnpricedTokens == 50
                    && Math.Abs(report.Totals.CreditCoveragePercent - 66.6666667) < 0.001,
                    "Mixed-model credit coverage was not explicit and fail-closed.");
                var reread = await repository.GetUsageReportAtAsync(
                    query, CodexCreditRateCard.Metadata.ReviewDueAtUtc.AddSeconds(1));
                Expect(reread.Totals == report.Totals,
                    "A later export changed the price of a previously covered response.");

                var gap = CodexCreditRateCard.Metadata.ReviewDueAtUtc.AddSeconds(1);
                await repository.InsertTokenSampleAsync(
                    Sample("credit-outside-coverage", priced.SessionId, gap, 180, 80));
                var expired = await repository.GetUsageReportAtAsync(
                    new UsageReportQuery(gap.AddSeconds(-1), gap.AddSeconds(1), Period: "total", GroupBy: "model"),
                    gap.AddDays(30));
                Expect(expired.Totals.CostAmount is null && expired.Totals.CreditPricedTokens == 0
                    && expired.Totals.CreditUnpricedTokens == 80,
                    "An event between documented price periods acquired a price from the export date.");
            });
    }

    public static async Task ReportPricesEventsBeforeAggregationAsync()
    {
        await WithRepositoryAsync(async (repository, _, _) =>
        {
            var day = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
            var session = CreateSession("report-tiers", "credits", @"C:\workspace\credits", "gpt-6.2-sol", day);
            await repository.UpsertSessionAsync(session);
            await repository.RecordCodexServiceTiersAsync("prices.jsonl", 0, 0,
            [
                new(session.SessionId, day.AddMonths(-1), "default", "gpt-6.2-sol"),
                new(session.SessionId, day.AddMinutes(1), "priority", "gpt-6.2-sol"),
                new(session.SessionId, day.AddMinutes(2), "unsupported", "gpt-6.2-sol")
            ]);
            // 1M input (250k cached), 200k output including 50k reasoning.
            // 37.5 + .625 + 50 = 88.125 credits; priority paid rate is 2x.
            var usage = new TokenUsage(1_000_000, 250_000, 0, 200_000, 50_000, 1_200_000);
            foreach (var minute in new[] { -1, 0, 1, 2 })
            {
                var at = day.AddMinutes(minute);
                var sample = Sample("priced-" + minute, session.SessionId, at, 1_200_000, 1_200_000)
                    with { Total = usage, Delta = usage,
                        SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, usage, usage, null) };
                await repository.InsertTokenSampleAsync(sample);
            }
            var query = new UsageReportQuery(day.AddHours(-1), day.AddHours(1), Period: "total", GroupBy: "model");
            foreach (var dimension in new[] { "model", "tool", "project" })
            {
                var report = await repository.GetUsageReportAtAsync(query with { GroupBy = dimension }, day.AddMonths(5));
                var row = report.Rows.Single();
                Expect(report.Totals.CostAmount == 352.5m && row.CostAmount == report.Totals.CostAmount
                    && row.SampleCount == 4 && row.CreditPricedTokens == 3_600_000
                    && row.CreditUnpricedTokens == 1_200_000 && report.Totals.TotalTokens == 4_800_000,
                    $"Mixed tiers lost their per-event prices or partial coverage in {dimension}.");
                Expect(row.CostSource == report.Totals.CostSource
                    && row.CostSource.Contains(CodexRateLedger.CardVersion + "-replay", StringComparison.Ordinal)
                    && row.CostSource.Split('+').Length == 2 && row.CostSource.EndsWith("_partial", StringComparison.Ordinal),
                    "The report lost a version boundary within a single group.");
            }
        });
    }

    public static async Task UsageCapacityAlignsOneResetCycleAsync()
    {
        // The formula is checked inside the card's verified window; whether the
        // card is still current is RateCardsExposeCoverageAndStaleness's job.
        Expect(
            OpenAiApiStandardRateCard.Estimate(
                "gpt-5.6-sol",
                100,
                25,
                10,
                20,
                5,
                new DateTimeOffset(2026, 8, 20, 0, 0, 0, TimeSpan.Zero)) == 0.001m,
            "The GPT-5.6 Sol API base-price formula drifted.");
        Expect(
            OpenAiApiStandardRateCard.Estimate(
                "codex-auto-review",
                100,
                25,
                10,
                20,
                5) is null,
            "An unknown model alias was guessed into an API price.");

        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var longReset = now.AddDays(6);
                var priced = CreateSession(
                    "capacity-priced",
                    "capacity-project",
                    @"C:\workspace\capacity-project",
                    "gpt-5.6-sol",
                    now);
                var unknown = CreateSession(
                    "capacity-unknown",
                    "capacity-project",
                    @"C:\workspace\capacity-project",
                    "codex-auto-review",
                    now);
                await repository.UpsertSessionAsync(priced);
                await repository.UpsertSessionAsync(unknown);
                await RecordModelEvidenceAsync(repository, priced, unknown);
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "capacity-priced-sample",
                        priced.SessionId,
                        now.AddHours(-12),
                        100_000_000,
                        100_000_000));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "capacity-unknown-sample",
                        unknown.SessionId,
                        now.AddHours(-11),
                        50_000_000,
                        50_000_000));

                await repository.InsertQuotaSampleAsync(
                    "capacity-short-current",
                    "codex",
                    priced.SessionId,
                    now.AddMinutes(-1),
                    new QuotaWindow(
                        "primary",
                        40,
                        300,
                        now.AddHours(4),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-1)
                    });
                foreach (var sample in new[]
                         {
                             ("capacity-long-first", now.AddHours(-24), 10d),
                             ("capacity-long-last", now.AddMinutes(-1), 20d)
                         })
                {
                    await repository.InsertQuotaSampleAsync(
                        sample.Item1,
                        "codex",
                        priced.SessionId,
                        sample.Item2,
                        new QuotaWindow(
                            "secondary",
                            sample.Item3,
                            10_080,
                            longReset,
                            "pro",
                            ProvenanceGrade.OfficialLive)
                        {
                            Source = QuotaSources.CodexAppServerV2,
                            FetchedAt = sample.Item2
                        });
                }

                var estimate = await repository.GetUsageCapacityEstimateAsync(now);
                Expect(
                    estimate.QuotaWindowName == "secondary"
                    && estimate.QuotaWindowMinutes == 10_080
                    && Math.Abs(estimate.QuotaPercentDelta!.Value - 10) < 0.001
                    && estimate.QuotaSampleCount == 2,
                    "Capacity estimation mixed the short and long quota windows.");
                Expect(
                    estimate.AlignedExact.ReportedTotalTokens == 150_000_000
                    && estimate.EstimatedCapacityTokens is null && estimate.Capacity is { Version: 1 }
                    && estimate.Capacity.Models.All(row => row.FullTokens is null && row.RemainingTokens is null),
                    "Unpriced usage cannot determine Token capacity; preserve exact counts instead.");
                Expect(
                    estimate.State == "reported"
                    && estimate.Reason == "reported"
                    && estimate.Credits.Amount is null
                    && estimate.StandardApiUsd.Amount is null
                    && estimate.Credits.PricedTokens == 0
                    && estimate.StandardApiUsd.PricedTokens == 0,
                    "Capacity estimation still produced a subscription-to-API price equivalent.");
            });

        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var sample in new[]
                         {
                             ("capacity-old-cycle", now.AddHours(-20), 80d, now.AddDays(1)),
                             ("capacity-new-cycle", now.AddMinutes(-1), 10d, now.AddDays(8))
                         })
                {
                    await repository.InsertQuotaSampleAsync(
                        sample.Item1,
                        "codex",
                        "capacity-reset-session",
                        sample.Item2,
                        new QuotaWindow(
                            "primary",
                            sample.Item3,
                            10_080,
                            sample.Item4,
                            "pro",
                            ProvenanceGrade.OfficialLive)
                        {
                            Source = QuotaSources.CodexAppServerV2,
                            FetchedAt = sample.Item2
                        });
                }

                var estimate = await repository.GetUsageCapacityEstimateAsync(now);
                Expect(
                    estimate.State == "reported" && estimate.CurrentCycleUsedPercent == 10
                    && estimate.Capacity is {Version: 1} && estimate.Capacity.Models.All(row => row.FullTokens is null)
                    && estimate.QuotaPercentDelta is null
                    && estimate.EstimatedCapacityTokens is null,
                    "Capacity estimation crossed a reset boundary instead of failing closed.");
            });

        // Calendar-day usage and quota-cycle usage are different windows. Keep
        // the lower bound aligned to the official quota cycle, then make a
        // repeated official percentage plateau stable until that level moves.
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var plateauMinute = new DateTimeOffset(
                        now.Year,
                        now.Month,
                        now.Day,
                        now.Hour,
                        now.Minute,
                        0,
                        TimeSpan.Zero)
                    .AddMinutes(-1);
                var reset = now.AddDays(6);
                var session = CreateSession(
                    "capacity-current-cycle-floor",
                    "capacity-project",
                    @"C:\workspace\capacity-project",
                    "gpt-5.6-sol",
                    now);
                await repository.UpsertSessionAsync(session);
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "capacity-before-current-cycle",
                        session.SessionId,
                        now.AddDays(-2),
                        19_234_851_338,
                        19_234_851_338));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "capacity-current-cycle-prior",
                        session.SessionId,
                        now.AddHours(-10),
                        20_158_300_000,
                        923_448_662));
                await repository.InsertQuotaSampleAsync(
                    "capacity-current-cycle-quota-first",
                    "codex",
                    session.SessionId,
                    now.AddHours(-2),
                    new QuotaWindow(
                        "secondary",
                        70,
                        10_080,
                        reset,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddHours(-2)
                    });
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "capacity-current-cycle-aligned",
                        session.SessionId,
                        now.AddHours(-1),
                        20_800_000_000,
                        641_700_000));
                await repository.InsertQuotaSampleAsync(
                    "capacity-current-cycle-quota-last",
                    "codex",
                    session.SessionId,
                    plateauMinute.AddSeconds(10),
                    new QuotaWindow(
                        "secondary",
                        73,
                        10_080,
                        reset,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = plateauMinute.AddSeconds(10)
                    });

                var estimate = await repository.GetUsageCapacityEstimateAsync(now);
                Expect(
                    estimate.AlignedExact.ReportedTotalTokens == 641_700_000
                    && estimate.CurrentCycleExactTokens == 1_565_148_662
                    && estimate.CurrentCycleUsedPercent == 73
                    && estimate.CurrentCycleCapacityFloorTokens is null
                    && estimate.EstimatedCapacityTokens is null
                    && !estimate.CapacityIsLowerBound
                    && estimate.EstimateMethod == "capacity_only_v1"
                    && estimate.Capacity is { Version: 1 },
                    "Current-cycle exact usage must not be extrapolated into a personal capacity.");
                Expect(
                    estimate.Credits.Amount is null
                    && estimate.StandardApiUsd.Amount is null,
                    "A lower-bound token capacity was incorrectly presented as a priced full-capacity estimate.");

                await repository.InsertTokenSampleAsync(
                    Sample(
                        "capacity-current-cycle-same-level-growth",
                        session.SessionId,
                        plateauMinute.AddSeconds(30),
                        21_800_000_000,
                        1_000_000_000));
                await repository.InsertQuotaSampleAsync(
                    "capacity-current-cycle-same-level-repeat",
                    "codex",
                    session.SessionId,
                    plateauMinute.AddSeconds(40),
                    new QuotaWindow(
                        "secondary",
                        73.04,
                        10_080,
                        reset.AddSeconds(2),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = plateauMinute.AddSeconds(40)
                    });
                var repeatedLevel = await repository.GetUsageCapacityEstimateAsync(now);
                Expect(
                    repeatedLevel.CurrentCycleAnchorAt
                        == estimate.CurrentCycleAnchorAt
                    && repeatedLevel.CurrentCycleAnchorUsedPercent == 73
                    && repeatedLevel.CurrentCycleAnchorUsedPercent
                        == estimate.CurrentCycleAnchorUsedPercent,
                    "A repeated 73% plateau moved the same-percent evidence anchor.");
                Expect(
                    repeatedLevel.CurrentCycleAnchorAt is not null
                    && repeatedLevel.CurrentCycleExactTokens
                        == estimate.CurrentCycleExactTokens,
                    $"A repeated 73% plateau changed same-cycle exact usage: {estimate.CurrentCycleExactTokens} -> {repeatedLevel.CurrentCycleExactTokens}.");
                Expect(
                    repeatedLevel.EstimatedCapacityTokens is null
                    && repeatedLevel.Capacity!.Models.SequenceEqual(estimate.Capacity!.Models),
                    "An unchanged meter with an unsettled tail moved the capacity.");
            });

        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var currentReset = now.AddDays(5);
                var session = CreateSession(
                    "capacity-history-fallback",
                    "capacity-project",
                    @"C:\workspace\capacity-project",
                    "gpt-5.6-sol",
                    now);
                await repository.UpsertSessionAsync(session);
                var total = 0L;
                foreach (var sample in new[]
                         {
                             ("capacity-history-tokens-1", now.AddDays(-20), 1_000_000_000L),
                             ("capacity-history-tokens-2", now.AddDays(-13), 1_100_000_000L),
                             ("capacity-history-tokens-3", now.AddDays(-6), 1_050_000_000L),
                             ("capacity-history-current", now.AddDays(-1), 100_000_000L)
                         })
                {
                    total += sample.Item3;
                    await repository.InsertTokenSampleAsync(
                        Sample(
                            sample.Item1,
                            session.SessionId,
                            sample.Item2,
                            total,
                            sample.Item3));
                }

                var scope = TelemetryRepository.CreateAccountReadEmailScopeV12(
                    "chatgpt",
                    "capacity-history@example.test")!;
                const int longWindowMinutes = 10_080;
                await repository.StoreQuotaSamplesV12Async(
                    [
                        StrictQuotaEnvelope(
                            "capacity-history-a-start", "secondary",
                            now.AddDays(-23), 0, now.AddDays(-16), scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-a-end", "secondary",
                            now.AddDays(-17), 100, now.AddDays(-16), scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-reset-1", "secondary",
                            now.AddDays(-16), 0, now.AddDays(-9), scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-confirm-1", "secondary",
                            now.AddDays(-16).AddMinutes(1), 1,
                            now.AddDays(-9), scope, longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-b-end", "secondary",
                            now.AddDays(-10), 100, now.AddDays(-9), scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-reset-2", "secondary",
                            now.AddDays(-9), 0, now.AddDays(-2), scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-confirm-2", "secondary",
                            now.AddDays(-9).AddMinutes(1), 1,
                            now.AddDays(-2), scope, longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-c-end", "secondary",
                            now.AddDays(-3), 100, now.AddDays(-2), scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-reset-3", "secondary",
                            now.AddDays(-2), 0, currentReset, scope,
                            longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-confirm-3", "secondary",
                            now.AddDays(-2).AddMinutes(1), 1,
                            currentReset, scope, longWindowMinutes),
                        StrictQuotaEnvelope(
                            "capacity-history-current-quota", "secondary",
                            now.AddMinutes(-1), 10, currentReset, scope,
                            longWindowMinutes)
                    ]);

                var estimate = await repository.GetUsageCapacityEstimateAsync(now);
                Expect(
                    estimate.HistoricalCycleCount == 0
                    && estimate.HistoricalCapacityTokens is null && estimate.HistoricalCapacityMadTokens is null
                    && estimate.EstimateMethod == "capacity_only_v1" && estimate.Capacity is { Version: 1 }
                    && estimate.CurrentCycleUsedPercent == 10 && estimate.QuotaPercentDelta == 9
                    && estimate.AlignedExact.ReportedTotalTokens == 100_000_000
                    && estimate.EstimatedCapacityTokens is null && estimate.CurrentCycleCapacityFloorTokens is null
                    && estimate.Credits.Amount is null
                    && estimate.StandardApiUsd.Amount is null,
                    "Prior usage must not set a budget or override the newly closed current span.");
            });
    }

    public static async Task QuotaHistoryMarksObservedResetsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var scope = TelemetryRepository.CreateAccountReadEmailScopeV12(
                    "chatgpt",
                    "quota-history@example.test")!;
                var resetTarget = now.AddHours(7);
                await repository.StoreQuotaSamplesV12Async(
                    [
                        StrictQuotaEnvelope(
                            "quota-history-anchor",
                            "primary",
                            now.AddMinutes(-3),
                            75,
                            resetTarget,
                            scope),
                        StrictQuotaEnvelope(
                            "quota-history-candidate",
                            "primary",
                            now.AddMinutes(-2),
                            0,
                            resetTarget.AddHours(5),
                            scope),
                        StrictQuotaEnvelope(
                            "quota-history-confirmation",
                            "primary",
                            now.AddMinutes(-1),
                            1,
                            resetTarget.AddHours(5),
                            scope)
                    ]);

                var history = await repository.GetQuotaHistoryAsync(1);
                Expect(
                    history.Points.Count == 3
                    && history.Points[^1].RemainingPercent == 99
                    && history.ResetEvents.Count == 1
                    && history.ResetEvents[0].SeriesKey
                        == history.Points[0].SeriesKey
                    && history.ResetEvents[0].BeforeUsedPercent == 75
                    && history.ResetEvents[0].AfterUsedPercent == 0,
                    "Quota history lost an admitted point or the reset between two of them.");
            });
    }

    public static async Task QuotaHistorySuppressesOnlyProvenTransientDropsAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var scope = TelemetryRepository.CreateAccountReadEmailScopeV12(
                    "chatgpt",
                    "quota-history-state-machine@example.test")!;
                var resetTarget = now.AddHours(7);
                await repository.StoreQuotaSamplesV12Async(
                    [
                        StrictQuotaEnvelope(
                            "quota-real-reset-before",
                            "real-reset",
                            now.AddMinutes(-12),
                            80,
                            resetTarget,
                            scope),
                        StrictQuotaEnvelope(
                            "quota-real-reset-zero",
                            "real-reset",
                            now.AddMinutes(-11),
                            0,
                            resetTarget.AddHours(5),
                            scope),
                        StrictQuotaEnvelope(
                            "quota-real-reset-after",
                            "real-reset",
                            now.AddMinutes(-10),
                            1,
                            resetTarget.AddHours(5),
                            scope),
                        StrictQuotaEnvelope(
                            "quota-cycle-island-before",
                            "cycle-island",
                            now.AddMinutes(-9),
                            80,
                            resetTarget,
                            scope),
                        StrictQuotaEnvelope(
                            "quota-cycle-island-zero",
                            "cycle-island",
                            now.AddMinutes(-8),
                            0,
                            resetTarget,
                            scope),
                        StrictQuotaEnvelope(
                            "quota-cycle-island-after",
                            "cycle-island",
                            now.AddMinutes(-7),
                            80,
                            resetTarget,
                            scope),
                        StrictQuotaEnvelope(
                            "quota-pending-tail-before",
                            "pending-tail",
                            now.AddMinutes(-2),
                            80,
                            resetTarget,
                            scope),
                        StrictQuotaEnvelope(
                            "quota-pending-tail-zero",
                            "pending-tail",
                            now.AddMinutes(-1),
                            0,
                            resetTarget,
                            scope)
                    ]);

                var history = await repository.GetQuotaHistoryAsync(1);
                var realReset = history.Points
                    .Where(static point => point.WindowName == "real-reset")
                    .ToArray();
                var cycleIsland = history.Points
                    .Where(static point => point.WindowName == "cycle-island")
                    .ToArray();
                var pendingTail = history.Points
                    .Where(static point => point.WindowName == "pending-tail")
                    .ToArray();
                Expect(
                    realReset.Select(static point => point.UsedPercent)
                        .SequenceEqual([80d, 0d, 1d])
                    && history.ResetEvents.Count == 1
                    && history.ResetEvents[0].WindowName == "real-reset"
                    && history.ResetEvents[0].BeforeUsedPercent == 80
                    && history.ResetEvents[0].AfterUsedPercent == 0,
                    "A reset was not retained as admitted points plus one event.");
                Expect(
                    cycleIsland.Length == 2
                    && cycleIsland.All(static point => point.UsedPercent == 80)
                    && history.ResetEvents.All(
                        static item => item.WindowName != "cycle-island"),
                    "An 80-to-0-to-80 island escaped rejection.");
                Expect(
                    pendingTail.Length == 1
                    && pendingTail[0].UsedPercent == 80
                    && history.ResetEvents.All(
                        static item => item.WindowName != "pending-tail"),
                    "A terminal unconfirmed drop leaked out of pending admission.");
            });
    }

    private static async Task LegacyQuotaHistoryHeuristicFixtureAsync()
    {
        await WithRepositoryAsync(
            async (repository, _, _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var resetTarget = now.AddDays(7);

                async Task InsertAsync(
                    string eventKey,
                    string windowName,
                    DateTimeOffset observedAt,
                    double usedPercent,
                    string source)
                {
                    await repository.InsertQuotaSampleAsync(
                        eventKey,
                        "codex",
                        source == QuotaSources.CodexLocalJsonl
                            ? "local-zero-session"
                            : null,
                        observedAt,
                        new QuotaWindow(
                            windowName,
                            usedPercent,
                            windowName == "primary" ? 10_080 : 300,
                            resetTarget,
                            "pro",
                            ProvenanceGrade.OfficialLive)
                        {
                            Source = source,
                            FetchedAt = observedAt
                        });
                }

                await InsertAsync(
                    "quota-local-spike-before",
                    "primary",
                    now.AddMinutes(-6),
                    68,
                    QuotaSources.CodexAppServerV2);
                await InsertAsync(
                    "quota-local-spike-zero",
                    "primary",
                    now.AddMinutes(-5),
                    0,
                    QuotaSources.CodexLocalJsonl);
                await InsertAsync(
                    "quota-local-spike-zero-cluster",
                    "primary",
                    now.AddMinutes(-4),
                    0,
                    QuotaSources.CodexLocalJsonl);
                await InsertAsync(
                    "quota-local-spike-low",
                    "primary",
                    now.AddMinutes(-3),
                    60,
                    QuotaSources.CodexLocalJsonl);
                await InsertAsync(
                    "quota-local-spike-after",
                    "primary",
                    now.AddMinutes(-2),
                    69,
                    QuotaSources.CodexAppServerV2);

                await InsertAsync(
                    "quota-real-reset-before",
                    "secondary",
                    now.AddMinutes(-6),
                    54,
                    QuotaSources.CodexAppServerV2);
                await InsertAsync(
                    "quota-real-reset-zero",
                    "secondary",
                    now.AddMinutes(-4),
                    0,
                    QuotaSources.CodexAppServerV2);
                await InsertAsync(
                    "quota-real-reset-after",
                    "secondary",
                    now.AddMinutes(-2),
                    1,
                    QuotaSources.CodexAppServerV2);

                await InsertAsync(
                    "quota-jitter-before",
                    "jitter",
                    now.AddMinutes(-6),
                    69,
                    QuotaSources.CodexAppServerV2);
                await repository.InsertQuotaSampleAsync(
                    "quota-jitter-low-a",
                    "codex",
                    null,
                    now.AddMinutes(-5),
                    new QuotaWindow(
                        "jitter",
                        68,
                        10_080,
                        resetTarget.AddSeconds(1),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-5)
                    });
                await repository.InsertQuotaSampleAsync(
                    "quota-jitter-low-b",
                    "codex",
                    null,
                    now.AddMinutes(-4),
                    new QuotaWindow(
                        "jitter",
                        68,
                        10_080,
                        resetTarget.AddSeconds(-1),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-4)
                    });
                await InsertAsync(
                    "quota-jitter-recovered",
                    "jitter",
                    now.AddMinutes(-3),
                    69,
                    QuotaSources.CodexAppServerV2);

                await InsertAsync(
                    "quota-low-reset-before",
                    "low-reset",
                    now.AddMinutes(-6),
                    4,
                    QuotaSources.CodexAppServerV2);
                await repository.InsertQuotaSampleAsync(
                    "quota-low-reset-after",
                    "codex",
                    null,
                    now.AddMinutes(-5),
                    new QuotaWindow(
                        "low-reset",
                        0,
                        10_080,
                        resetTarget.AddDays(7),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-5)
                    });

                var stillActiveOfficialReset = now.AddHours(4);
                await repository.InsertQuotaSampleAsync(
                    "quota-live-gap-official",
                    "codex",
                    null,
                    now.AddMinutes(-6),
                    new QuotaWindow(
                        "live-gap",
                        86,
                        10_080,
                        stillActiveOfficialReset,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-6)
                    });
                await repository.InsertQuotaSampleAsync(
                    "quota-live-gap-model-limit",
                    "codex",
                    "model-specific-session",
                    now.AddMinutes(-5),
                    new QuotaWindow(
                        "live-gap",
                        0,
                        10_080,
                        now.AddDays(7),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexLocalJsonl,
                        FetchedAt = now.AddMinutes(-5)
                    });

                var stableCycleReset = now.AddHours(3);
                await repository.InsertQuotaSampleAsync(
                    "quota-cycle-island-before",
                    "codex",
                    null,
                    now.AddMinutes(-40),
                    new QuotaWindow(
                        "cycle-island",
                        86,
                        10_080,
                        stableCycleReset,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-40)
                    });
                await repository.InsertQuotaSampleAsync(
                    "quota-cycle-island-model-a",
                    "codex",
                    null,
                    now.AddMinutes(-30),
                    new QuotaWindow(
                        "cycle-island",
                        0,
                        10_080,
                        now.AddDays(7),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-30)
                    });
                await repository.InsertQuotaSampleAsync(
                    "quota-cycle-island-model-b",
                    "codex",
                    null,
                    now.AddMinutes(-20),
                    new QuotaWindow(
                        "cycle-island",
                        2,
                        10_080,
                        now.AddDays(7).AddMinutes(10),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-20)
                    });
                await repository.InsertQuotaSampleAsync(
                    "quota-cycle-island-after",
                    "codex",
                    null,
                    now.AddMinutes(-10),
                    new QuotaWindow(
                        "cycle-island",
                        87,
                        10_080,
                        stableCycleReset,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-10)
                    });

                var announcedResetAt = now.AddMinutes(-5);
                await repository.InsertQuotaSampleAsync(
                    "quota-announced-local-before",
                    "codex",
                    null,
                    now.AddMinutes(-6),
                    new QuotaWindow(
                        "announced-local-reset",
                        4,
                        10_080,
                        announcedResetAt,
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddMinutes(-6)
                    });
                await repository.InsertQuotaSampleAsync(
                    "quota-announced-local-after",
                    "codex",
                    "canonical-local-session",
                    now.AddMinutes(-5),
                    new QuotaWindow(
                        "announced-local-reset",
                        0,
                        10_080,
                        now.AddDays(7),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexLocalJsonl,
                        FetchedAt = now.AddMinutes(-5)
                    });

                var history = await repository.GetQuotaHistoryAsync(1);
                var primary = history.Points
                    .Where(static point => point.WindowName == "primary")
                    .ToArray();
                var secondary = history.Points
                    .Where(static point => point.WindowName == "secondary")
                    .ToArray();
                var jitter = history.Points
                    .Where(static point => point.WindowName == "jitter")
                    .ToArray();
                var liveGap = history.Points
                    .Where(static point => point.WindowName == "live-gap")
                    .ToArray();
                var announcedLocalReset = history.Points
                    .Where(static point => point.WindowName == "announced-local-reset")
                    .ToArray();
                var cycleIsland = history.Points
                    .Where(static point => point.WindowName == "cycle-island")
                    .ToArray();
                Expect(
                    primary.Length == 2
                    && primary.All(static point => point.UsedPercent > 0)
                    && history.ResetEvents.All(
                        static item => item.WindowName != "primary"),
                    "A transient local drop overrode stable official quota history.");
                Expect(
                    secondary.Length == 3
                    && secondary.Any(static point => point.UsedPercent == 0)
                    && history.ResetEvents.Any(
                        static item => item.WindowName == "secondary"
                                       && item.BeforeUsedPercent == 54
                                       && item.AfterUsedPercent == 0),
                    "A real official reset was suppressed with the local artifact.");
                Expect(
                    jitter.Length == 2
                    && jitter.All(static point => point.UsedPercent == 69)
                    && history.ResetEvents.All(
                        static item => item.WindowName != "jitter"),
                    "A same-cycle percentage jitter remained in quota history.");
                Expect(
                    history.ResetEvents.Any(
                        static item => item.WindowName == "low-reset"
                                       && item.BeforeUsedPercent == 4
                                       && item.AfterUsedPercent == 0),
                    "A genuine low-usage reset was lost behind reset-time tolerance.");
                Expect(
                    liveGap.Length == 1
                    && liveGap[0].UsedPercent == 86
                    && history.ResetEvents.All(
                        static item => item.WindowName != "live-gap"),
                    "A conflicting local cycle leaked during an official sampling gap.");
                Expect(
                    announcedLocalReset.Length == 2
                    && announcedLocalReset.Any(static point => point.UsedPercent == 0)
                    && history.ResetEvents.Any(
                        static item => item.WindowName == "announced-local-reset"
                                       && item.BeforeUsedPercent == 4
                                       && item.AfterUsedPercent == 0),
                    "A local reset at the officially announced time was suppressed.");
                Expect(
                    cycleIsland.Length == 2
                    && cycleIsland.All(static point => point.UsedPercent >= 86)
                    && history.ResetEvents.All(
                        static item => item.WindowName != "cycle-island"),
                    "A transient app-server model-limit island remained in account history.");
            });
    }

    public static async Task AdvancedAnalyticsApiIsAuthenticatedAndExportsCsvAsync()
    {
        await WithRepositoryAsync(
            async (repository, settings, root) =>
            {
                var now = DateTimeOffset.UtcNow;
                await repository.UpsertSessionAsync(
                    CreateSession(
                        "api-flow",
                        "api-project",
                        @"C:\workspace\api-project",
                        "gpt-api",
                        now));
                await repository.InsertTokenSampleAsync(
                    Sample(
                        "api-flow-sample",
                        "api-flow",
                        now.AddSeconds(-2),
                        42,
                        42));
                await repository.InsertQuotaSampleAsync(
                    "api-quota-history",
                    "codex",
                    "api-flow",
                    now.AddSeconds(-1),
                    new QuotaWindow(
                        "primary",
                        42,
                        300,
                        now.AddHours(2),
                        "pro",
                        ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = now.AddSeconds(-1)
                    });
                var sessionsRoot = Path.Combine(root, "sessions");
                var webRoot = Path.Combine(root, "web");
                Directory.CreateDirectory(sessionsRoot);
                Directory.CreateDirectory(webRoot);
                var ingestor = new TelemetryIngestor(
                    new CodexEventParser(),
                    repository);
                await using var collector = new CodexCollector(
                    new CodexCollectorOptions
                    {
                        SessionsRoot = sessionsRoot,
                        CaptureMessageContent = false
                    },
                    ingestor,
                    repository);
                await using var host = new LocalDashboardHost(
                    repository,
                    collector,
                    settings,
                    new CodexProcessMonitor(),
                    webRoot);
                await host.StartAsync();
                using var client = new HttpClient();

                var unauthorized = await client.GetAsync(
                    new Uri(host.BaseUri!, "api/v1/analytics/token-flow"));
                Expect(
                    unauthorized.StatusCode == HttpStatusCode.Unauthorized,
                    "Advanced flow API accepted an unauthenticated request.");
                client.DefaultRequestHeaders.Add(
                    "X-TokenScope-Token",
                    ReadAccessToken(host));

                var flow = await client.GetAsync(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/analytics/token-flow?lastSeconds=60"
                        + "&bucketSeconds=5&groupBy=session"));
                flow.EnsureSuccessStatusCode();
                var flowJson = await flow.Content.ReadAsStringAsync();
                Expect(
                    flowJson.Contains("\"bucketSeconds\":5", StringComparison.Ordinal)
                    && flowJson.Contains("api-flow", StringComparison.Ordinal),
                    "Advanced flow API omitted five-second data.");

                var runway = await client.GetAsync(
                    new Uri(host.BaseUri!, "api/v1/analytics/runway"));
                runway.EnsureSuccessStatusCode();
                var runwayJson = await runway.Content.ReadAsStringAsync();
                Expect(
                    runwayJson.Contains("\"schemaVersion\":2", StringComparison.Ordinal)
                    && runwayJson.Contains("\"contractVersion\":2", StringComparison.Ordinal)
                    && runwayJson.Contains(
                        "\"source\":\"codex_otel_response_input_tokens\"",
                        StringComparison.Ordinal)
                    && runwayJson.Contains(
                        "\"slopeStability\":\"unknown\"",
                        StringComparison.Ordinal),
                    "Runway API omitted its v2 evidence contract.");

                await repository.InsertCodexOtelEventsAsync(new[] { 85_000, 10_000, 11_000 }
                    .Select((tokens, i) => new CodexOtelEvent
                    {
                        EventKey = $"context-api-{i}", Timestamp = now.AddMinutes(i - 3),
                        EventName = "codex.sse_event", EventKind = "response.completed",
                        ConversationId = "api-flow", ContextWindow = 100_000,
                        Usage = new TokenUsage(tokens, 0, 0, 0, 0, tokens)
                    }).ToArray());
                using var contextResponse = await client.GetAsync(new Uri(host.BaseUri!,
                    "api/v1/analytics/runway?sessionId=api-flow"));
                contextResponse.EnsureSuccessStatusCode();
                using var payload = JsonDocument.Parse(await contextResponse.Content.ReadAsStringAsync());
                using var forecastResponse = await client.GetAsync(new Uri(host.BaseUri!,
                    "api/v1/analytics/quota-forecast?provider=codex"));
                forecastResponse.EnsureSuccessStatusCode();
                using var forecastBody = JsonDocument.Parse(await forecastResponse.Content.ReadAsStringAsync());
                using var globalRunway = JsonDocument.Parse(runwayJson);
                var canonicalPace = forecastBody.RootElement.GetProperty("pace").GetRawText();
                foreach (var snapshot in new[] { globalRunway, payload })
                {
                    var activeQuota = snapshot.RootElement.GetProperty("quota");
                    var scopes = activeQuota.GetProperty("modes").EnumerateArray()
                        .ToDictionary(row => row.GetProperty("mode").GetString()!);
                    Expect(activeQuota.GetProperty("pace").GetRawText() == canonicalPace &&
                        scopes["recent"].GetProperty("horizonMinutes").GetInt32() == 60 &&
                        scopes["intermittent"].GetProperty("horizonMinutes").GetInt32() == 720,
                        "The authenticated runway endpoint mixed pace sources or changed the selected window.");
                }
                var context = payload.RootElement.GetProperty("context");
                Expect(context.GetProperty("sampleCount").GetInt32() == 2 &&
                    context.GetProperty("latest").GetProperty("remainingTokens").GetInt64() == 89_000 &&
                    context.GetProperty("coverageMinutes").GetDouble() == 1 &&
                    context.GetProperty("pairCount").GetInt32() == 1 &&
                    context.GetProperty("growthTokensPerMinute").GetDouble() == 1_000 &&
                    context.GetProperty("estimatedMinutesRemaining").ValueKind == JsonValueKind.Null &&
                    context.GetProperty("estimatedExhaustedAt").ValueKind == JsonValueKind.Null &&
                    context.GetProperty("interval").GetProperty("method").GetString() == "point_only" &&
                    context.GetProperty("reasonCode").GetString() == "one_elapsed_context_pair" &&
                    context.GetProperty("detail").GetString()!.Contains("m≥9", StringComparison.Ordinal),
                    "The authenticated endpoint lost its two-point, post-compaction runway.");
                var quotaHistory = await client.GetAsync(
                    new Uri(host.BaseUri!, "api/v1/quota/history?days=30"));
                quotaHistory.EnsureSuccessStatusCode();
                var quotaHistoryJson =
                    await quotaHistory.Content.ReadAsStringAsync();
                Expect(
                    quotaHistoryJson.Contains(
                        "\"windowName\":\"primary\"",
                        StringComparison.Ordinal)
                    && quotaHistoryJson.Contains(
                        "\"remainingPercent\":58",
                        StringComparison.Ordinal),
                    "Quota-history API omitted its authenticated observed sample.");

                var boundedTimeZone = await client.GetAsync(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/reports/usage?period=day"
                        + "&groupBy=session&tzOffsetMinutes=9999"));
                boundedTimeZone.EnsureSuccessStatusCode();
                var boundedTimeZoneJson =
                    await boundedTimeZone.Content.ReadAsStringAsync();
                Expect(
                    boundedTimeZoneJson.Contains(
                        "\"timeZone\":\"UTC+14:00\"",
                        StringComparison.Ordinal),
                    "Usage report API did not bound its fixed UTC offset.");

                var csv = await client.GetAsync(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/reports/usage?period=day"
                        + "&groupBy=session&format=csv"));
                csv.EnsureSuccessStatusCode();
                Expect(
                    csv.Content.Headers.ContentType?.MediaType == "text/csv"
                    && csv.Content.Headers.ContentDisposition?.FileName
                        ?.Contains("tokenscope-usage.csv", StringComparison.Ordinal)
                        == true,
                    "Usage report API did not return a named CSV attachment.");
                var csvBytes = await csv.Content.ReadAsByteArrayAsync();
                Expect(
                    csvBytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()),
                    "CSV download omitted its UTF-8 BOM.");
                // This fixture has a single session and no quoted dimensions.
                var exported = Encoding.UTF8.GetString(csvBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var header = exported[0].TrimEnd('\r').Split(',');
                var row = exported[^1].TrimEnd('\r').Split(',');
                Expect(exported.Length == 2 && header.Length == row.Length &&
                    row[Array.IndexOf(header, "total_tokens")] == "42" &&
                    row[Array.IndexOf(header, "sample_count")] == "1",
                    "The authenticated CSV lost the session's measured usage.");
            });
    }

    private static async Task WithRepositoryAsync(
        Func<TelemetryRepository, SettingsStore, string, Task> run)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-advanced-analytics-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new TelemetryRepository(
                Path.Combine(root, "analytics.db"));
            await repository.InitializeAsync();
            var settings = new SettingsStore(Path.Combine(root, "settings.json"));
            await run(repository, settings, root);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static SessionSnapshot CreateSession(
        string sessionId,
        string projectName,
        string projectPath,
        string model,
        DateTimeOffset observedAt)
    {
        return new SessionSnapshot
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = sessionId + ".jsonl",
            ProjectName = projectName,
            ProjectPath = projectPath,
            Model = model,
            StartedAt = observedAt.AddHours(-1),
            LastEventAt = observedAt,
            Coverage = "full_history",
            Provenance = ProvenanceGrade.LocalExact
        };
    }

    private static TokenSample Sample(
        string eventKey,
        string sessionId,
        DateTimeOffset timestamp,
        long total,
        long delta)
    {
        var totalUsage = new TokenUsage(
            total,
            total / 4,
            total / 10,
            total / 5,
            total / 20,
            total);
        var deltaUsage = new TokenUsage(
            delta,
            delta / 4,
            delta / 10,
            delta / 5,
            delta / 20,
            delta);
        return new TokenSample(
            eventKey,
            "codex",
            sessionId,
            timestamp,
            totalUsage,
            deltaUsage,
            IsBaseline: false,
            ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                "codex",
                sessionId,
                timestamp.UtcTicks),
            TokenOrdinal = timestamp.UtcTicks,
            SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(
                timestamp,
                totalUsage,
                deltaUsage,
                null)
        };
    }

    private static QuotaSampleEnvelopeV12 StrictQuotaEnvelope(
        string eventKey,
        string windowName,
        DateTimeOffset observedAt,
        double usedPercent,
        DateTimeOffset resetTarget,
        QuotaAccountScopeV12 scope,
        int windowMinutes = 300)
    {
        var sample = new QuotaSampleWrite(
            eventKey,
            "codex",
            SessionId: null,
            observedAt,
            new QuotaWindow(
                windowName,
                usedPercent,
                windowMinutes,
                resetTarget,
                "pro",
                ProvenanceGrade.OfficialLive)
            {
                Source = QuotaSources.CodexAppServerV2,
                FetchedAt = observedAt
            });
        return TelemetryRepository.CreateQuotaEnvelopeV12(sample, scope);
    }

    private static string ReadAccessToken(LocalDashboardHost host)
    {
        var tokenField = typeof(LocalDashboardHost).GetField(
            "_accessToken",
            BindingFlags.Instance | BindingFlags.NonPublic);
        return (string?)tokenField?.GetValue(host)
            ?? throw new InvalidOperationException(
                "Local API access token was not available.");
    }

    private static void ExpectUsageReportRowsConserve(
        UsageReportTotals global,
        UsageReportSnapshot report,
        string projection)
    {
        Expect(
            report.Totals == global
            && report.Rows.Sum(static row => row.InputTokens)
                == global.InputTokens
            && report.Rows.Sum(static row => row.CachedInputTokens)
                == global.CachedInputTokens
            && report.Rows.Sum(static row => row.CacheWriteInputTokens)
                == global.CacheWriteInputTokens
            && report.Rows.Sum(static row => row.OutputTokens)
                == global.OutputTokens
            && report.Rows.Sum(static row => row.ReasoningOutputTokens)
                == global.ReasoningOutputTokens
            && report.Rows.Sum(static row => row.TotalTokens)
                == global.TotalTokens
            && report.Rows.Sum(static row => row.SampleCount)
                == global.SampleCount
            && report.Rows.All(static row =>
                row.ExactTokenAttribution.ConservedExactTokens
                    == row.TotalTokens)
            && report.Rows.Sum(static row =>
                row.ExactTokenAttribution.DirectExactTokens)
                == global.ExactTokenAttribution.DirectExactTokens
            && report.Rows.Sum(static row =>
                row.ExactTokenAttribution.FamilyExactTokens)
                == global.ExactTokenAttribution.FamilyExactTokens
            && report.Rows.Sum(static row =>
                row.ExactTokenAttribution.InheritedExactTokens)
                == global.ExactTokenAttribution.InheritedExactTokens
            && report.Rows.Sum(static row =>
                row.ExactTokenAttribution.UnresolvedExactTokens)
                == global.ExactTokenAttribution.UnresolvedExactTokens
            && report.Totals.ExactTokenAttribution.ConservedExactTokens
                == report.Totals.TotalTokens,
            $"{projection} rows do not conserve the global exact totals.");
    }

    private static void ExpectManifestIdentity(
        ProjectIdentity? actual,
        ProjectIdentity expected,
        string expectedDisplayName,
        string surface)
    {
        Expect(
            actual is not null
            && actual.ProjectId == expected.ProjectId
            && actual.DisplayName == expectedDisplayName
            && actual.Source == ProjectIdentityResolver.ProjectManifestSource
            && actual.WorktreeId == expected.WorktreeId
            && actual.WorktreeDisplayName == expected.WorktreeDisplayName
            && actual.WorktreeDisplayAlias == "Research Workspace Alias"
            && actual.RepositoryId == expected.RepositoryId
            && actual.RepositoryDisplayName == expected.RepositoryDisplayName
            && actual.RepositoryDisplayAlias == "Research Repository Alias",
            $"{surface} lost one layer of nested manifest identity.");
    }

    /// <summary>
    /// Model evidence for fixture sessions: a per-event model observation in
    /// force before every fixture sample. Aggregations read the model in force
    /// at each sample, never the session's current model (C-03 / D-02).
    /// </summary>
    private static Task RecordModelEvidenceAsync(
        TelemetryRepository repository,
        params SessionSnapshot[] sessions) =>
        repository.RecordCodexServiceTiersAsync(
            "fixture-model-evidence.jsonl",
            0,
            0,
            sessions
                .Where(static session => !string.IsNullOrWhiteSpace(session.Model))
                .Select(static session => new CodexServiceTierEvent(
                    session.SessionId,
                    new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    string.Empty,
                    session.Model!.Trim().ToLowerInvariant()))
                .ToArray());

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
