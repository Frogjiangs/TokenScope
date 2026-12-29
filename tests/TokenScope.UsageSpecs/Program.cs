using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

if (args is ["--ledger-assessment", var database, var until, var output])
{
    await CodexLedgerAssessment.RunAsync(database, DateTimeOffset.Parse(until), output);
    return 0;
}

var allSpecs = new List<(string Name, Func<Task> Run)>
{
    ("24-hour project and model attribution excludes baselines from exact deltas",
        TwentyFourHourAttributionAsync),
    ("168-hour analytics expands the exact-delta window and clamps boundaries",
        OneHundredSixtyEightHourAndBoundsAsync),
    ("tool and sub-agent activity are separated with observed ID semantics",
        ToolAndSubAgentSeparationAsync),
    ("today subagent trace reconciles local boundaries, parents, responses and unresolved rows",
        TodaySubagentSpecs.RunAsync),
    ("forecast meter visibility keeps independent missing resets and separates replay from live",
        ForecastMeterVisibilitySpecs.RunAsync),
    ("forecast meter scan keeps source key order, duplicate winners and gaps in every layout and range",
        ForecastMeterScanSpecs.NativeOrderAsync),
    ("forecast call ranges list the calls of one scan in its order",
        ForecastMeterScanSpecs.CallOrderAsync),
    ("forecast call ranges share the response ledger between two connections",
        ForecastMeterScanSpecs.CallBalanceAsync),
    ("forecast from kept rows equals a whole read after every batch of random histories",
        ForecastIncrementalSpecs.RandomHistoriesAsync),
    ("forecast from kept rows gives way to every change of a settled row",
        ForecastIncrementalSpecs.EveryChangeAsync),
    ("forecast of a model from an old round stays the same when that round is two weeks old, and after a start",
        ForecastIncrementalSpecs.OldRoundAsync),
    ("forecast rows that a refresh does not read again are never rewritten by the program",
        ForecastIncrementalSpecs.AppendOnlyAsync),
    ("fork sessions do not inflate root counts or cumulative provider/project totals",
        ForksDoNotInflateRootAggregatesAsync),
    ("historical ghosts do not inflate content children or usage dimensions",
        HistoricalGhostAnalyticsSpecs.RunAsync),
    ("linked Git worktrees aggregate only through one reliable repository identity",
        LinkedWorktreesAggregateByRepositoryAsync),
    ("derived attribution read model rebuilds, conserves, and falls back safely",
        DerivedAttributionReadModelSpecs.RunAsync),
    ("the sum of hidden tasks equals the rows every other page counts, in random ledgers",
        HiddenUsageSumSpecs.RandomLedgersAsync),
    ("canonical metering keeps observations, event ownership, and evidence fail-closed",
        CanonicalMeteringContractSpecs.RunAsync),
    ("authenticated local usage API returns the bounded no-store contract",
        UsageApiContractAsync),
    ("a page that idles does not make the service forget what the last forecast covered",
        IdleReturnAsync),
    ("per-response ledger checkpoint advances, source identity changes and atomic retry",
        CodexResponseLedgerSpecs.CheckpointWritesAsync),
    ("per-response ledger: served model, frozen turn settings, compaction, copied prefix, idempotent sweeps, decomposition",
        CodexResponseLedgerSpecs.RunAsync),
    ("mixed-turn coverage: S11 counter-only append survives the next native turn and reopen",
        CodexResponseLedgerSpecs.MixedTurnAppendAsync),
    ("mixed-turn coverage: late native response replaces a standalone counter",
        CodexResponseLedgerSpecs.MixedTurnLateResponseAsync),
    ("mixed-turn coverage: replay, missing context, other source, ordinal gap and reset stay excluded",
        CodexResponseLedgerSpecs.MixedTurnExclusionsAsync),
    ("unfiltered burn follows the active ledger across response and legacy boundaries",
        CodexResponseLedgerSpecs.BurnWindowsFollowLedgerAsync),
    ("model dimensions follow the model in force at each sample, not the session's current model (E-04)",
        CodexResponseLedgerSpecs.RunModelSwitchAsync),
    ("per-response ledger cold-file tiering: full and hot sweeps follow the loop rules",
        CodexResponseLedgerSpecs.ColdFileTieringAsync),
    ("per-response ledger coverage: a long compaction and a file of zero bytes are no gaps, a lost line is one",
        CodexResponseLedgerSpecs.CoverageNamesOnlyRealGapsAsync)
};

// Apply --part=k/n after matching spec names.
if (!SpecSelection.TrySelect(allSpecs, args, "TokenScope.Usage", out var specs))
{
    return 2;
}

var failures = new List<string>();
foreach (var spec in specs)
{
    try
    {
        await spec.Run();
        Console.WriteLine($"PASS {spec.Name}");
    }
    catch (Exception exception)
    {
        failures.Add(spec.Name + ": " + exception.Message);
        Console.WriteLine($"FAIL {spec.Name}");
        Console.WriteLine(exception);
    }
}

Console.WriteLine($"RESULT total={specs.Count} passed={specs.Count - failures.Count} failed={failures.Count}");
return failures.Count == 0 ? 0 : 1;

static async Task TwentyFourHourAttributionAsync()
{
    await WithFixtureAsync(
        async (repository, _, root) =>
        {
            var snapshot = await repository.GetUsageAnalyticsAsync(hours: 24, limit: 12);
            Expect(snapshot.WindowHours == 24, "The selected window was not retained.");
            Expect(snapshot.DimensionLimit == 12, "The selected dimension limit was not retained.");
            Expect(
                snapshot.AttributionPolicy.IndexedTokenTotal.Contains(
                    "all-time non-baseline exact deltas",
                    StringComparison.Ordinal)
                && snapshot.AttributionPolicy.IndexedTokenTotal.Contains(
                    "fork cumulative snapshots are excluded",
                    StringComparison.Ordinal)
                ,
                "Exact indexed-total semantics are not explicit.");
            Expect(
                snapshot.AttributionPolicy.ObservedDistinctCallIds.Contains(
                    "not a unique-agent count",
                    StringComparison.Ordinal),
                "Sub-agent observed-ID limitations are not explicit.");

            var alpha = snapshot.Projects.Single(item => item.Label == "alpha");
            Expect(alpha.AttributedIndexedTokens == 350, "Alpha lifetime exact total is wrong.");
            Expect(alpha.PeriodExactDeltaTokens == 150, "Alpha 24-hour exact delta is wrong.");
            Expect(alpha.SessionCount == 2, "Alpha session count is wrong.");
            Expect(alpha.ActiveSessionCount == 1, "Alpha active-session count is wrong.");
            Expect(
                alpha.Key.StartsWith("p1:", StringComparison.Ordinal)
                && alpha.Project?.ProjectId == alpha.Key
                && alpha.Project.DisplayName == "alpha"
                && alpha.Project.Source == ProjectIdentityResolver.ObservedCwdSource
                && alpha.Project.Confidence == ProjectIdentityResolver.LowConfidence,
                "Project usage dimensions do not expose the unified low-confidence identity.");

            var beta = snapshot.Projects.Single(item => item.Label == "beta");
            Expect(beta.AttributedIndexedTokens == 300, "Beta lifetime exact total is wrong.");
            Expect(beta.PeriodExactDeltaTokens == 300, "Beta 24-hour exact delta is wrong.");

            var old = snapshot.Projects.Single(item => item.Label == "old");
            Expect(old.AttributedIndexedTokens == 400, "Old project lifetime exact total is wrong.");
            Expect(old.PeriodExactDeltaTokens == 0, "Out-of-window exact delta leaked into 24 hours.");

            var modelA = snapshot.Models.Single(item => item.Label == "gpt-a");
            Expect(modelA.AttributedIndexedTokens == 600, "Model A lifetime exact total is wrong.");
            Expect(modelA.PeriodExactDeltaTokens == 400, "Model A 24-hour exact delta is wrong.");

            var exactTotal = snapshot.Projects.Sum(item => item.PeriodExactDeltaTokens);
            Expect(exactTotal == 450, "A baseline or out-of-window sample entered exact totals.");

            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.Combine(root, "usage.db")}");
            await connection.OpenAsync();
            await using var indexCommand = connection.CreateCommand();
            indexCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'index' AND name = 'ix_tool_events_quality_time'
                  AND (SELECT group_concat(name, ',' ORDER BY seqno)
                       FROM pragma_index_info('ix_tool_events_quality_time')) = 'quality_epoch,provider,observed_at';
                """;
            Expect(
                Convert.ToInt64(await indexCommand.ExecuteScalarAsync()) == 1,
                "The activity index must cover the active epoch, provider and observation time.");
        });
}

static async Task OneHundredSixtyEightHourAndBoundsAsync()
{
    await WithFixtureAsync(
        async (repository, _, _) =>
        {
            var snapshot = await repository.GetUsageAnalyticsAsync(hours: 168, limit: 12);
            var alpha = snapshot.Projects.Single(item => item.Label == "alpha");
            var old = snapshot.Projects.Single(item => item.Label == "old");
            Expect(alpha.PeriodExactDeltaTokens == 350, "Alpha 168-hour exact delta is wrong.");
            Expect(old.PeriodExactDeltaTokens == 400, "Old project's 168-hour delta is missing.");
            var modelA = snapshot.Models.Single(item => item.Label == "gpt-a");
            Expect(modelA.PeriodExactDeltaTokens == 600, "Model A 168-hour exact delta is wrong.");

            var lowerBound = await repository.GetUsageAnalyticsAsync(hours: -5, limit: -2);
            Expect(lowerBound.WindowHours == 1, "Hours lower bound was not clamped.");
            Expect(lowerBound.DimensionLimit == 1, "Limit lower bound was not clamped.");
            Expect(lowerBound.Projects.Count <= 1 && lowerBound.Models.Count <= 1,
                "Lower result limit was not enforced.");

            var upperBound = await repository.GetUsageAnalyticsAsync(
                hours: int.MaxValue,
                limit: int.MaxValue);
            Expect(
                upperBound.WindowHours == TelemetryRepository.MaximumUsageAnalyticsHours,
                "Hours upper bound was not clamped.");
            Expect(
                upperBound.DimensionLimit == TelemetryRepository.MaximumUsageAnalyticsLimit,
                "Limit upper bound was not clamped.");

            var lifetime = await repository.GetUsageAnalyticsAsync(hours: 0, limit: 12);
            Expect(lifetime.Lifetime && lifetime.WindowHours == 0,
                "Zero hours did not select the explicit lifetime contract.");
            Expect(lifetime.Projects[0].Label == "old"
                && lifetime.Projects[0].PeriodExactDeltaTokens == 400,
                "Lifetime projects were not sorted by lifetime exact tokens.");
        });
}

static async Task ToolAndSubAgentSeparationAsync()
{
    await WithFixtureAsync(
        async (repository, _, _) =>
        {
            var snapshot = await repository.GetUsageAnalyticsAsync(hours: 24, limit: 12);
            var exec = snapshot.Tools.Single(item => item.Name == "exec_command");
            Expect(exec.EventCount == 2, "Tool event count is wrong.");
            Expect(exec.ObservedDistinctCallIds == 1, "Tool distinct non-empty call IDs are wrong.");
            Expect(exec.SessionCount == 2, "Tool session count is wrong.");
            Expect(exec.ProjectCount == 1, "Tool project count is wrong.");
            Expect(
                snapshot.Tools.All(
                    item => !string.Equals(
                        item.Namespace,
                        "collaboration",
                        StringComparison.OrdinalIgnoreCase)
                        && !item.Name.StartsWith("sub_agent:", StringComparison.OrdinalIgnoreCase)),
                "Sub-agent activity leaked into regular tools.");

            var spawn = snapshot.SubAgents.Single(item => item.Name == "spawn_agent");
            Expect(spawn.EventCount == 2, "Sub-agent activity event count is wrong.");
            Expect(
                spawn.ObservedDistinctCallIds == 1,
                "Observed sub-agent call/thread IDs were not deduplicated.");
            Expect(spawn.SessionCount == 2, "Sub-agent activity session count is wrong.");
            Expect(spawn.ProjectCount == 2, "Sub-agent activity project count is wrong.");
            Expect(
                snapshot.SubAgents.Any(item => item.Name == "sub_agent:handoff"),
                "The sub_agent:* fallback classifier was not applied.");
        });
}

static async Task ForksDoNotInflateRootAggregatesAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-fork-aggregate-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "usage.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        const string rootSessionId = "aggregate-root";
        const int forkCount = 64;
        await repository.UpsertSessionAsync(
            CreateSession(
                rootSessionId,
                "fork-project",
                @"C:\work\fork-project",
                "gpt-root",
                1_000,
                now) with
            {
                SessionKind = "root"
            });
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "aggregate-root-delta",
                rootSessionId,
                now.AddMinutes(-2),
                total: 1_000,
                delta: 100));

        long rawCumulativeSnapshots = 1_000;
        for (var index = 0; index < forkCount; index++)
        {
            var childId = $"aggregate-child-{index:D3}";
            var childTotal = 900 + index;
            rawCumulativeSnapshots += childTotal;
            await repository.UpsertSessionAsync(
                CreateSession(
                    childId,
                    "fork-project",
                    @"C:\work\fork-project",
                    "gpt-child",
                    childTotal,
                    now.AddSeconds(-index)) with
                {
                    ParentSessionId = rootSessionId,
                    SessionKind = "fork",
                    AgentNickname = $"worker-{index:D3}",
                    AgentRole = "worker",
                    AgentPath = $"/root/worker_{index:D3}",
                    AgentDepth = 1,
                    ThreadSource = "sub_agent"
                });
            await repository.InsertTokenSampleAsync(
                CreateSample(
                    $"aggregate-child-delta-{index:D3}",
                    childId,
                    now.AddMinutes(-1),
                    total: childTotal,
                    delta: 2));
        }

        var analytics = await repository.GetUsageAnalyticsAsync(hours: 24, limit: 12);
        var project = analytics.Projects.Single(item => item.Label == "fork-project");
        Expect(
            project.AttributedIndexedTokens == 100 + (forkCount * 2),
            "Project lifetime exact total used inherited fork snapshots.");
        Expect(
            project.PeriodExactDeltaTokens == 100 + (forkCount * 2),
            "Project exact deltas omitted or duplicated root/fork work.");
        Expect(
            project.SessionCount == 1,
            "Project root session count was inflated by child fork rows.");

        var overview = await repository.GetOverviewAsync(sessionLimit: 100, historyHours: 24);
        Expect(
            overview.Codex.IndexedSessions == 1
            && overview.Codex.ActiveSessionCount == 1,
            "Provider root counts were inflated by fork sessions.");
        Expect(
            overview.Codex.ChildSessionCount == forkCount
            && overview.Codex.ActiveChildSessionCount == forkCount,
            "Provider child counts did not remain a separate dimension.");
        Expect(
            overview.Codex.TotalIndexedTokens == 100 + (forkCount * 2),
            "Provider indexed total used inherited child snapshots.");
        Expect(
            overview.Codex.CumulativeSnapshotTokens == rawCumulativeSnapshots,
            "Raw cumulative snapshot diagnostics did not preserve the auditable total.");
        Expect(
            overview.Codex.ExactDeltaTokensToday == 100 + (forkCount * 2),
            "Provider exact delta did not include each accepted event once.");

        var sessions = await repository.GetSessionsAsync(100);
        var rootSession = sessions.Single(item => item.SessionId == rootSessionId);
        Expect(
            rootSession.ExactDeltaTokens == 100
            && rootSession.ChildSessionCount == forkCount,
            "Root session exact delta/child count was not computed independently.");
        Expect(
            sessions.Where(item => item.SessionKind == "fork")
                .All(item => item.ExactDeltaTokens == 2 && item.ChildSessionCount == 0),
            "A child session exposed inherited cumulative usage as exact usage.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

static async Task LinkedWorktreesAggregateByRepositoryAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-linked-worktree-usage",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var commonRepository = Path.Combine(root, "shared-repository");
        var commonGitDirectory = Path.Combine(commonRepository, ".git");
        var worktreeA = Path.Combine(root, "feature-a");
        var worktreeB = Path.Combine(root, "feature-b");
        var worktreeGitA = Path.Combine(commonGitDirectory, "worktrees", "a");
        var worktreeGitB = Path.Combine(commonGitDirectory, "worktrees", "b");
        Directory.CreateDirectory(worktreeGitA);
        Directory.CreateDirectory(worktreeGitB);
        Directory.CreateDirectory(Path.Combine(worktreeA, "src"));
        Directory.CreateDirectory(Path.Combine(worktreeB, "src"));
        await File.WriteAllTextAsync(
            Path.Combine(worktreeA, ".git"),
            $"gitdir: {worktreeGitA}");
        await File.WriteAllTextAsync(
            Path.Combine(worktreeB, ".git"),
            $"gitdir: {worktreeGitB}");
        await File.WriteAllTextAsync(
            Path.Combine(worktreeGitA, "commondir"),
            "../..");
        await File.WriteAllTextAsync(
            Path.Combine(worktreeGitB, "commondir"),
            "../..");

        var repository = new TelemetryRepository(Path.Combine(root, "usage.db"));
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertSessionAsync(
            CreateSession(
                "linked-session-a",
                "feature-a",
                Path.Combine(worktreeA, "src"),
                "gpt-a",
                110,
                now));
        await repository.UpsertSessionAsync(
            CreateSession(
                "linked-session-b",
                "feature-b",
                Path.Combine(worktreeB, "src"),
                "gpt-a",
                220,
                now.AddMinutes(-1)));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "linked-sample-a",
                "linked-session-a",
                now,
                total: 110,
                delta: 110));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "linked-sample-b",
                "linked-session-b",
                now,
                total: 220,
                delta: 220));

        var worktreeIdentityA = ProjectIdentityResolver.Resolve(
            Path.Combine(worktreeA, "src"),
            "linked-session-a",
            "feature-a");
        var worktreeIdentityB = ProjectIdentityResolver.Resolve(
            Path.Combine(worktreeB, "src"),
            "linked-session-b",
            "feature-b");
        Expect(
            worktreeIdentityA.ProjectId != worktreeIdentityB.ProjectId
            && worktreeIdentityA.RepositoryId is not null
            && worktreeIdentityA.RepositoryId == worktreeIdentityB.RepositoryId,
            "The linked-worktree fixture did not establish distinct worktrees with one repository.");

        var snapshot = await repository.GetUsageAnalyticsAsync(hours: 24, limit: 12);
        var repositoryProject = snapshot.Projects.Single(
            item => item.Key == worktreeIdentityA.RepositoryId);
        Expect(
            repositoryProject.Label == "shared-repository"
            && repositoryProject.AttributedIndexedTokens == 330
            && repositoryProject.PeriodExactDeltaTokens == 330
            && repositoryProject.SessionCount == 2
            && repositoryProject.Project is
                {
                    WorktreeId: null
                } aggregatedProject
            && aggregatedProject.RepositoryId == worktreeIdentityA.RepositoryId,
            "Linked worktrees were not conservatively aggregated by reliable repository identity.");
        Expect(
            snapshot.Projects.Sum(item => item.PeriodExactDeltaTokens) == 330
            && snapshot.Projects.All(
                item => item.Key != worktreeIdentityA.ProjectId
                    && item.Key != worktreeIdentityB.ProjectId),
            "Repository aggregation duplicated or dropped exact Token totals.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

static async Task UsageApiContractAsync()
{
    await WithFixtureAsync(
        async (repository, settings, root) =>
        {
            await repository.RebuildDerivedReadModelsAsync();
            await using (var projectionDamage =
                         new Microsoft.Data.Sqlite.SqliteConnection(
                             $"Data Source={Path.Combine(root, "usage.db")}"))
            {
                await projectionDamage.OpenAsync();
                await using var deleteProjection =
                    projectionDamage.CreateCommand();
                deleteProjection.CommandText =
                    """
                    DELETE FROM session_attribution_read_model
                    WHERE provider = 'codex'
                      AND session_id = 'session-alpha-active';
                    """;
                Expect(
                    await deleteProjection.ExecuteNonQueryAsync() == 1,
                    "The incomplete projection fixture was not created.");
            }

            var sessionsRoot = Path.Combine(root, "sessions");
            var webRoot = Path.Combine(root, "web");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(webRoot);
            var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false
                },
                ingestor,
                repository);
            await settings.SaveAsync(
                settings.Current with { HistoryBackfillEnabled = true });
            var manualRuns = 0;
            Func<CancellationToken, Task<HistoryBackfillBatchResult>>
                runManualBackfill = _ =>
                {
                    Interlocked.Increment(ref manualRuns);
                    return Task.FromResult(
                        new HistoryBackfillBatchResult(
                            HistoryBackfillBatchStatus.NoEligibleFiles,
                            BytesInspected: 0,
                            FilesTouched: 0,
                            FilesCompleted: 0,
                            TokenEvents: 0,
                            ExactSamplesWritten: 0,
                            ParseErrors: 0,
                            SkippedOversizedLines: 0,
                            CoveragePercent: 0,
                        NextSourcePath: null));
                };
            var runtimeMetrics = new RuntimeOperationMetrics();
            await using var host = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                runHistoryBackfillNow: runManualBackfill,
                runtimeMetrics: runtimeMetrics);
            await host.StartAsync();
            using var client = new HttpClient();
            var endpoint = new Uri(host.BaseUri!, "api/v1/analytics/usage?hours=168&limit=2");

            var changeEndpoint = new Uri(host.BaseUri!, "api/v1/codex/response-ledger/change");
            using var noToken = await client.GetAsync(changeEndpoint);
            Expect(noToken.StatusCode == HttpStatusCode.Unauthorized, "An unauthenticated ledger comparison was exposed.");
            var unauthorized = await client.GetAsync(endpoint);
            Expect(
                unauthorized.StatusCode == HttpStatusCode.Unauthorized,
                "Usage API accepted an unauthenticated request.");

            var tokenField = typeof(LocalDashboardHost).GetField(
                "_accessToken",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var accessToken = (string?)tokenField?.GetValue(host)
                ?? throw new InvalidOperationException("Local API access token was unavailable.");
            client.DefaultRequestHeaders.Add("X-TokenScope-Token", accessToken);
            var response = await client.GetAsync(endpoint);
            response.EnsureSuccessStatusCode();
            Expect(
                response.Headers.CacheControl?.NoStore == true,
                "Usage API response was cacheable.");
            var snapshot = await response.Content.ReadFromJsonAsync<UsageAnalyticsSnapshot>()
                ?? throw new InvalidOperationException("Usage API returned an empty JSON body.");
            Expect(snapshot.WindowHours == 168, "Usage API ignored the requested window.");
            Expect(snapshot.DimensionLimit == 2, "Usage API ignored the requested limit.");
            Expect(snapshot.Projects.Count == 2, "Usage API did not enforce its dimension limit.");
            Expect(snapshot.Tools.Count <= 2, "Usage API did not enforce the activity limit.");
            Expect(snapshot.Tools.Any(item => item.Name == "exec_command"),
                "Usage API omitted the highest-volume regular tool.");

            var backfillStatusResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/backfill/status"));
            backfillStatusResponse.EnsureSuccessStatusCode();
            using var backfillStatus = JsonDocument.Parse(
                await backfillStatusResponse.Content.ReadAsStringAsync());
            var backfillStatusRoot = backfillStatus.RootElement;
            Expect(
                backfillStatusRoot.GetProperty("manualAvailable").GetBoolean()
                    == true
                && backfillStatusRoot
                    .GetProperty("automaticSchedulerAvailable")
                    .GetBoolean() == false
                && backfillStatusRoot.GetProperty("executionState").GetString()
                    == "unavailable",
                "A manual callback was incorrectly advertised as an automatic scheduler.");
            var manualResponse = await client.PostAsync(
                new Uri(host.BaseUri!, "api/v1/history/backfill/run"),
                content: null);
            using var manualJson = JsonDocument.Parse(
                await manualResponse.Content.ReadAsStringAsync());
            Expect(
                manualResponse.StatusCode == HttpStatusCode.OK
                && manualJson.RootElement.GetProperty("status").GetString()
                    == "no_eligible_files"
                && Volatile.Read(ref manualRuns) == 1,
                "The independent manual callback was not available exactly once.");

            var liveResponseTask = client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/live"));
            var summaryResponseTask = client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/usage/summary"));
            await Task.WhenAll(liveResponseTask, summaryResponseTask);
            var liveResponse = await liveResponseTask;
            liveResponse.EnsureSuccessStatusCode();
            var live = await liveResponse.Content
                .ReadFromJsonAsync<DashboardLiveSnapshot>()
                ?? throw new InvalidOperationException(
                    "Live API returned an empty body.");
            var summaryResponse = await summaryResponseTask;
            summaryResponse.EnsureSuccessStatusCode();
            var recent = (await summaryResponse.Content.ReadFromJsonAsync<RecentReply>())!;
            Expect(recent.RecentLedger is { Scope: "local_all_accounts" } ledger
                && ledger.To == recent.GeneratedAt && ledger.From == ledger.To.AddHours(-24)
                && ledger.Models.Sum(m => m.Tokens) == 450 && ledger.Models.Sum(m => m.Calls) == 3,
                "The 24h direct ledger either waited for the forecast or included the 30h-old observation.");
            Expect(
                live.Codex is { TotalIndexedTokens: null, ExactDeltaTokensToday: null }
                && live.ActiveSessions.Count == 4
                && live.ActiveSessions.Any(
                    static session =>
                        session.SessionId == "session-alpha-active")
                && live.ActiveSessions.All(
                    static session => session.ExactDeltaTokens is null),
                "The live reading counted the ledger, or its sessions depended on an incomplete derived projection.");
            var totals = await repository.GetUsageSummaryAsync();
            using var changeResponse = await client.GetAsync(changeEndpoint);
            changeResponse.EnsureSuccessStatusCode();
            var change = (await changeResponse.Content.ReadFromJsonAsync<CodexLedgerChange>())!;
            Expect(changeResponse.Headers.CacheControl?.NoStore == true
                   && change.ActiveLedgerGeneration == TelemetryRepository.ActiveCodexUsageLedgerGeneration
                   && change.Lifetime.ActiveTokens == totals.Periods.Single(p => p.Key == "lifetime").Exact.ReportedTotalTokens
                   && change.Last7Days.ActiveTokens == totals.Periods.Single(p => p.Key == "7d").Exact.ReportedTotalTokens
                   && change.Lifetime.DeltaTokens == 0 && change.Last7Days.ResidualTokens == 0,
                "The change card did not expose the active totals from the same generation as the dashboard.");
            Expect(change.ActiveLedgerGeneration == 1
                ? change is { SwitchState: "not_switched", SwitchedAt: null }
                : change is { SwitchState: "switched", SwitchedAt: not null },
                "The card invented or omitted a serving transition.");
            await repository.RecordServingLedgerAsync(CancellationToken.None);
            var sameBuild = await repository.GetCodexLedgerChangeAsync();
            Expect(change.SwitchedAt == sameBuild.SwitchedAt, "Restarting the same generation moved the switch time.");

            var capacityResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/usage/capacity"));
            capacityResponse.EnsureSuccessStatusCode();
            var capacity = await capacityResponse.Content
                .ReadFromJsonAsync<UsageCapacityEstimateSnapshot>()
                ?? throw new InvalidOperationException(
                    "Usage capacity API returned an empty body.");
            var capacityGenerationField = typeof(LocalDashboardHost).GetField(
                "_usageCapacityInvalidationGeneration",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException(
                    "Usage-capacity generation field was unavailable.");
            var capacityCacheField = typeof(LocalDashboardHost).GetField(
                "_cachedUsageCapacity",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException(
                    "Usage-capacity cache field was unavailable.");
            var invalidateCapacityMethod = typeof(LocalDashboardHost).GetMethod(
                "InvalidateUsageCapacityCache",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException(
                    "Usage-capacity invalidation method was unavailable.");
            var publishCapacityMethod = typeof(LocalDashboardHost).GetMethod(
                "TryPublishUsageCapacity",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException(
                    "Usage-capacity publication method was unavailable.");
            var staleCapacityGeneration =
                (long)(capacityGenerationField.GetValue(host) ?? -1L);
            invalidateCapacityMethod.Invoke(host, [false]);
            var staleCapacityPublished =
                (bool)(publishCapacityMethod.Invoke(
                    host,
                    [staleCapacityGeneration, capacity]) ?? true);
            Expect(
                !staleCapacityPublished
                && capacityCacheField.GetValue(host) is null,
                "An invalidated in-flight capacity snapshot was republished.");
            var rebuiltCapacityResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/usage/capacity"));
            rebuiltCapacityResponse.EnsureSuccessStatusCode();
            Expect(
                runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.usage_capacity").Count == 2,
                "Capacity did not rebuild exactly once after invalidation.");

            var cachedResponse = await client.GetAsync(endpoint);
            cachedResponse.EnsureSuccessStatusCode();
            var cached = await cachedResponse.Content.ReadFromJsonAsync<UsageAnalyticsSnapshot>()
                ?? throw new InvalidOperationException("Cached usage API response was empty.");
            Expect(
                cached.GeneratedAt == snapshot.GeneratedAt,
                "Repeated usage API request did not use the 30-second endpoint cache.");

            var lifetimeResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/analytics/usage?hours=0&limit=2"));
            lifetimeResponse.EnsureSuccessStatusCode();
            var lifetime = await lifetimeResponse.Content.ReadFromJsonAsync<UsageAnalyticsSnapshot>()
                ?? throw new InvalidOperationException("Lifetime usage API response was empty.");
            Expect(lifetime.Lifetime && lifetime.WindowHours == 0,
                "Usage API did not retain the lifetime selection.");
            Expect(lifetime.Projects[0].Label == "old",
                "Usage API lifetime projects were not sorted by lifetime exact tokens.");

            var clampedResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/analytics/usage?hours=-9&limit=9999"));
            clampedResponse.EnsureSuccessStatusCode();
            var clamped = await clampedResponse.Content.ReadFromJsonAsync<UsageAnalyticsSnapshot>()
                ?? throw new InvalidOperationException("Clamped usage API response was empty.");
            Expect(clamped.WindowHours == 1, "Usage API did not clamp hours.");
            Expect(
                clamped.DimensionLimit == TelemetryRepository.MaximumUsageAnalyticsLimit,
                "Usage API did not clamp its limit.");

            var pageResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=2&sort=totalTokens&direction=desc&filter=session"));
            pageResponse.EnsureSuccessStatusCode();
            var page = await pageResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException("Session page API returned an empty body.");
            Expect(
                page.Total == 4
                && page.Items.Count == 2
                && page.Items[0].SessionId == "session-old"
                && page.Items[1].SessionId == "session-beta"
                && page.Items.All(
                    static session => session.ExactDeltaTokens is not null),
                "Session page API did not sort and paginate the full filtered catalog.");
            var catalogBuildsAfterFirst = runtimeMetrics.Snapshot().Operations
                .Single(
                    static item => item.Operation
                        == "dashboard.query.session_catalog").Count;
            var duplicateCatalogRequests = Enumerable.Range(0, 32)
                .Select(
                    _ => client.GetAsync(
                        new Uri(
                            host.BaseUri!,
                            "api/v1/sessions/page?limit=2&sort=totalTokens&direction=desc&filter=session")))
                .ToArray();
            var duplicateCatalogResponses =
                await Task.WhenAll(duplicateCatalogRequests);
            foreach (var duplicateCatalogResponse in duplicateCatalogResponses)
            {
                duplicateCatalogResponse.EnsureSuccessStatusCode();
                duplicateCatalogResponse.Dispose();
            }
            Expect(
                runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.session_catalog").Count
                    == catalogBuildsAfterFirst,
                "Concurrent same-key full catalogs bypassed the shared cache.");
            var coldCatalogUri = new Uri(
                host.BaseUri!,
                "api/v1/sessions/page?limit=3&sort=sessionId&direction=asc&filter=session");
            var coldCatalogRequests = Enumerable.Range(0, 32)
                .Select(_ => client.GetAsync(coldCatalogUri))
                .ToArray();
            var coldCatalogResponses = await Task.WhenAll(coldCatalogRequests);
            foreach (var coldCatalogResponse in coldCatalogResponses)
            {
                coldCatalogResponse.EnsureSuccessStatusCode();
                coldCatalogResponse.Dispose();
            }
            Expect(
                runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.session_catalog").Count
                    == catalogBuildsAfterFirst + 1,
                "Concurrent cold same-key catalogs launched more than one repository build.");
            var tokenAliasResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=4&sort=tokens&direction=desc&filter=session"));
            tokenAliasResponse.EnsureSuccessStatusCode();
            var tokenAliasPage =
                await tokenAliasResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException(
                    "Token-sort alias session page was empty.");
            Expect(
                tokenAliasPage.Sort == "exactDelta"
                && tokenAliasPage.Direction == "desc"
                && tokenAliasPage.Items.First().SessionId == "session-old",
                "The UI token-sort alias did not normalize to exactDelta ordering.");
            var historicalSwitchResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&includeHistoricalGhosts=true"));
            historicalSwitchResponse.EnsureSuccessStatusCode();
            var historicalSwitchPage =
                await historicalSwitchResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException(
                    "Historical-shell session page was empty.");
            Expect(
                historicalSwitchPage.Total == 4,
                "Session page API did not bind the reversible historical-shell switch.");

            var catalogBuildsBeforeTagMutation = runtimeMetrics.Snapshot()
                .Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.session_catalog").Count;
            var tagResponse = await client.PutAsJsonAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/codex/session-beta/tags"),
                new TagUpdate("focus"));
            Expect(
                tagResponse.StatusCode == HttpStatusCode.NoContent,
                "Session tag API did not accept a valid tag.");
            var invalidatedCatalogResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=2&sort=totalTokens&direction=desc&filter=session"));
            invalidatedCatalogResponse.EnsureSuccessStatusCode();
            var invalidatedCatalog = await invalidatedCatalogResponse.Content
                .ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException(
                    "Invalidated session catalog response was empty.");
            Expect(
                runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.session_catalog").Count
                    == catalogBuildsBeforeTagMutation + 1
                && invalidatedCatalog.Items.Any(
                    static item => item.SessionId == "session-beta"
                        && item.Tags.Contains("focus")),
                "A presentation mutation did not invalidate the shared catalog cache.");
            var taggedResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&sortTag=focus&sort=tag&direction=desc"));
            taggedResponse.EnsureSuccessStatusCode();
            var tagged = await taggedResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException("Tagged session page was empty.");
            Expect(
                tagged.Total == 4
                && tagged.Items.First().SessionId == "session-beta"
                && tagged.Items.First().Tags.Contains("focus"),
                "Tag-presence sorting filtered the catalog or did not put matches first.");

            var filteredTagResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&filterTag=focus&sort=sessionId&direction=asc"));
            filteredTagResponse.EnsureSuccessStatusCode();
            var filteredTag =
                await filteredTagResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException("Filtered tag page was empty.");
            Expect(
                filteredTag.Total == 1
                && filteredTag.Items.Single().SessionId == "session-beta",
                "Explicit tag filtering did not remain independent from tag sorting.");

            var legacyTagResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/sessions/page?limit=10&tag=focus"));
            legacyTagResponse.EnsureSuccessStatusCode();
            var legacyTag =
                await legacyTagResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException("Legacy tag page was empty.");
            Expect(
                legacyTag.Total == 1,
                "Legacy tag filter compatibility was not retained.");

            var tagIndexResponse = await client.GetAsync(
                new Uri(host.BaseUri!, "api/v1/tags"));
            tagIndexResponse.EnsureSuccessStatusCode();
            var tagIndex =
                await tagIndexResponse.Content.ReadFromJsonAsync<List<TagSummary>>()
                ?? throw new InvalidOperationException("Global tag index was empty.");
            Expect(
                tagIndex.Any(item =>
                    item.Tag == "focus"
                    && item.SessionCount == 1
                    && item.ProjectCount == 0),
                "Global tag index did not expose tags outside the current page.");

            var titleAliasResponse = await client.PutAsJsonAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/codex/session-beta/title"),
                new SessionTitleAliasUpdate("Pinned Beta"));
            Expect(
                titleAliasResponse.StatusCode == HttpStatusCode.NoContent,
                "Session title alias API did not accept a manual title.");
            var titledPageResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&filter=session-beta"));
            titledPageResponse.EnsureSuccessStatusCode();
            var titledPage =
                await titledPageResponse.Content.ReadFromJsonAsync<SessionCatalogPage>()
                ?? throw new InvalidOperationException("Titled session page was empty.");
            Expect(
                titledPage.Items.Single().DisplayTitle == "Pinned Beta"
                && titledPage.Items.Single().TitleProvenance == "manual_alias"
                && titledPage.Items.Single().PromptPreview is null,
                "Manual session title did not remain separate from prompt preview.");
            var clearTitleResponse = await client.PutAsJsonAsync(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/codex/session-beta/title"),
                new SessionTitleAliasUpdate(null));
            Expect(
                clearTitleResponse.StatusCode == HttpStatusCode.NoContent,
                "Session title alias API did not clear a manual title.");

            var betaProject = ProjectIdentityResolver.Resolve(
                Rooted("work", "beta"),
                "session-beta",
                "beta");
            var aliasResponse = await client.PutAsJsonAsync(
                new Uri(
                    host.BaseUri!,
                    $"api/v1/projects/{Uri.EscapeDataString(betaProject.ProjectId)}/alias"),
                new ProjectAliasUpdate("Beta Alias"));
            Expect(
                aliasResponse.StatusCode == HttpStatusCode.NoContent,
                "Project alias API did not accept a valid alias.");
            var projectResponse = await client.GetAsync(
                new Uri(
                    host.BaseUri!,
                    $"api/v1/sessions/page?limit=10&projectId={Uri.EscapeDataString(betaProject.ProjectId)}"));
            projectResponse.EnsureSuccessStatusCode();
            var projectJson = await projectResponse.Content.ReadAsStringAsync();
            var projectPage = JsonSerializer.Deserialize<SessionCatalogPage>(
                    projectJson,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidOperationException("Aliased project page was empty.");
            Expect(
                projectPage.Total == 1
                && projectPage.Items.Single().ProjectName == "Beta Alias"
                && projectPage.Items.Single().Project?.ProjectId
                    == betaProject.ProjectId
                && projectPage.Items.Single().Project?.DisplayAlias == "Beta Alias"
                && projectPage.Items.Single().Project?.WorktreeId is null
                && projectPage.Items.Single().Project?.WorktreeDisplayAlias is null
                && projectPage.Items.Single().Project?.RepositoryDisplayAlias is null
                && projectJson.Contains(
                    "\"worktreeDisplayAlias\":null",
                    StringComparison.Ordinal)
                && projectJson.Contains(
                    "\"repositoryDisplayAlias\":null",
                    StringComparison.Ordinal),
                "Project alias API did not round-trip through session presentation.");

            await repository.UpsertSessionAsync(
                CreateSession(
                    "ghost-child",
                    "ghost",
                    Rooted("work", "ghost"),
                    "gpt-ghost",
                    0,
                    DateTimeOffset.UtcNow.AddDays(-8)) with
                {
                    ParentSessionId = "ghost-parent",
                    SessionKind = "subagent",
                    Coverage = "fork_partial",
                    ThreadSource = "sub_agent"
                });

            await using (var lifecycleConnection =
                new Microsoft.Data.Sqlite.SqliteConnection(
                    $"Data Source={Path.Combine(root, "usage.db")}"))
            {
                await lifecycleConnection.OpenAsync();
                await using var lifecycle = lifecycleConnection.CreateCommand();
                lifecycle.CommandText =
                    """
                    UPDATE source_lifecycle
                    SET state = 'missing',
                        missing_since = $missing_since,
                        consecutive_missing_scans = 2
                    WHERE source_path IN (
                        'session-old.jsonl',
                        'ghost-child.jsonl'
                    ) COLLATE NOCASE;
                    """;
                lifecycle.Parameters.AddWithValue(
                    "$missing_since",
                    DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
                Expect(
                    await lifecycle.ExecuteNonQueryAsync() == 2,
                    "Session-scope fixture did not mark its historical source.");
            }
            var archivedSource = Path.Combine(
                root,
                ".codex",
                "archived_sessions",
                "session-old.jsonl");
            await repository.UpsertHistoryBackfillCheckpointAsync(
                new HistoryBackfillCheckpoint(
                    archivedSource,
                    ByteOffset: 128,
                    FileLength: 128,
                    LastWriteAt: DateTimeOffset.UtcNow.AddDays(-8),
                    State: "complete",
                    PendingReason: null,
                    SessionId: "session-old",
                    PreviousTotal: null,
                    SequenceTrusted: true,
                    TokenEvents: 1,
                    ExactSamples: 1,
                    ParseErrors: 0,
                    SkippedOversizedLines: 0,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    CompletedAt: DateTimeOffset.UtcNow,
                    NextTokenOrdinal: 1));

            var currentScope = await client.GetFromJsonAsync<SessionCatalogPage>(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&scope=current"));
            var historyScope = await client.GetFromJsonAsync<SessionCatalogPage>(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&scope=history"));
            var allScope = await client.GetFromJsonAsync<SessionCatalogPage>(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&scope=all"));
            var currentScopeSecond =
                await client.GetFromJsonAsync<SessionCatalogPage>(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/sessions/page?limit=1&offset=1&scope=current"));
            var allScopeSecondDescending =
                await client.GetFromJsonAsync<SessionCatalogPage>(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/sessions/page?limit=1&offset=1&scope=all"));
            var allScopeAscending =
                await client.GetFromJsonAsync<SessionCatalogPage>(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/sessions/page?limit=10&scope=all&direction=asc"));
            var allScopeSecondAscending =
                await client.GetFromJsonAsync<SessionCatalogPage>(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/sessions/page?limit=1&offset=1&scope=all&direction=asc"));
            var historyWithGhosts =
                await client.GetFromJsonAsync<SessionCatalogPage>(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/sessions/page?limit=10&scope=history&includeHistoricalGhosts=true"));
            var historyWithGhostsSecond =
                await client.GetFromJsonAsync<SessionCatalogPage>(
                    new Uri(
                        host.BaseUri!,
                        "api/v1/sessions/page?limit=1&offset=1&scope=history&includeHistoricalGhosts=true"));
            var allWithGhosts = await client.GetFromJsonAsync<SessionCatalogPage>(
                new Uri(
                    host.BaseUri!,
                    "api/v1/sessions/page?limit=10&scope=all&includeHistoricalGhosts=true"));
            Expect(
                currentScope is { Total: 3, Scope: "current" }
                && currentScope.Items.All(
                    static item => item.SourceScope == "active")
                && historyScope is { Total: 1, Scope: "history" }
                && historyScope.Items.Single().SessionId == "session-old"
                && historyScope.Items.Single().SourceScope == "archived"
                && allScope is { Total: 4, Scope: "all" }
                && currentScopeSecond is { Total: 3, Scope: "current" }
                && currentScopeSecond.Items.Single().SessionId
                    == currentScope.Items[1].SessionId
                && allScopeSecondDescending is { Total: 4, Scope: "all" }
                && allScopeSecondDescending.Items.Single().SessionId
                    == allScope.Items[1].SessionId
                && allScopeAscending is { Total: 4, Scope: "all" }
                && allScopeSecondAscending is { Total: 4, Scope: "all" }
                && allScopeSecondAscending.Items.Single().SessionId
                    == allScopeAscending.Items[1].SessionId
                && historyWithGhosts is { Total: 2, Scope: "history" }
                && historyWithGhosts.Items.Any(
                    static item => item.SessionId == "ghost-child"
                        && item.SourceScope == "missing")
                && historyWithGhostsSecond is { Total: 2, Scope: "history" }
                && historyWithGhostsSecond.Items.Single().SessionId
                    == historyWithGhosts.Items[1].SessionId
                && allWithGhosts is { Total: 5, Scope: "all" }
                && allWithGhosts.Items.Any(
                    static item => item.SessionId == "ghost-child"),
                "Current/history/all task scopes were not independent and reversible.");

            await repository.InsertTokenSampleAsync(
                CreateSample(
                    "sample-foreground-refresh",
                    "session-alpha-active",
                    DateTimeOffset.UtcNow.AddMilliseconds(-1),
                    total: 1_050,
                    delta: 50));
            var followed = await ReadApiAsync<RecentReply>(host, client, "usage/summary");
            Expect(followed.RecentLedger.Models.Sum(m => m.Tokens) == 500,
                "The recent ledger missed the newly indexed response.");

            await ForecastCommitVisibilityAsync(repository, client, host.BaseUri!, root, runtimeMetrics, collector);
        });
}

// Keep all consumers warm. A late append counts even if the displayed
// percentage has not moved; no sleeps, restart or explicit invalidation.
static async Task ForecastCommitVisibilityAsync(
    TelemetryRepository repository, HttpClient client, Uri root, string folder,
    RuntimeOperationMetrics metrics, CodexCollector collector)
{
    var now = DateTimeOffset.UtcNow;
    var checkpoint = new CodexRateLimitScanCheckpoint
    {
        SourcePath = Path.Combine(folder, "sessions", "usage.jsonl"),
        RootKind = "sessions", Format = "jsonl", State = "complete",
        LastWriteUtc = now, UpdatedAt = now
    };
    CodexRateLimitObservation Reading(char key, int minutes, double used)
    {
        var at = now.AddMinutes(-minutes);
        return new CodexRateLimitObservation
        {
            SourceEventKey = new string(key, 32), EquivalenceKey = new string(key, 32),
            Source = CodexRateLimitObservationSources.CodexJsonl, ThreadId = "session-alpha-active",
            ObservedAt = at, ObservedAtRaw = at.UtcDateTime.ToString("O"), IngestedAt = now,
            LimitId = "codex", PlanType = "pro", PrimaryWindowMinutes = 10080,
            PrimaryUsedPercent = used, PrimaryResetsAtUnix = now.AddDays(2).ToUnixTimeSeconds()
        };
    }

    Task<JsonElement> Get(string path) => client.GetFromJsonAsync<JsonElement>(new Uri(root, "api/v1/" + path));
    const string forecast = "analytics/quota-forecast?provider=codex";
    async Task<(DateTimeOffset At, double Tokens)> CheckAsync(double used, int minutes)
    {
        var rows = await Task.WhenAll(Get(forecast), Get("analytics/model-forecast"),
            Get("usage/capacity"), Get("analytics/runway"), Get(forecast));
        var at = rows[0].GetProperty("generatedAt").GetDateTimeOffset();
        var window = rows[0].GetProperty("window");
        var quota = rows[3].GetProperty("quota");
        var expected = now.AddMinutes(-minutes).ToUnixTimeMilliseconds();
        Expect(rows.Where((_, i) => i != 3).All(row => row.GetProperty("generatedAt").GetDateTimeOffset() == at)
            && window.GetProperty("observedAt").GetDateTimeOffset().ToUnixTimeMilliseconds() == expected
            && window.GetProperty("usedPercent").GetDouble() == used
            && rows[1].GetProperty("window").GetProperty("usedPercent").GetDouble() == used
            && rows[2].GetProperty("currentCycleUsedPercent").GetDouble() == used
            && rows[2].GetProperty("currentCycleReading").GetProperty("observedAt")
                .GetDateTimeOffset().ToUnixTimeMilliseconds() == expected
            && quota.GetProperty("usedPercent").GetDouble() == used
            && quota.GetProperty("pace").GetRawText() == rows[0].GetProperty("pace").GetRawText(),
            $"One of the four forecast routes reused stale input for {used}% at -{minutes} minutes.");
        return (at, rows[0].GetProperty("pace").GetProperty("wall60m").GetProperty("tokensPerHour").GetDouble());
    }

    await repository.PublishCodexRateLimitScanChunkAsync(
        [Reading('A', 20, 87), Reading('B', 10, 88)], [], checkpoint, default);
    var baseline = await CheckAsync(88, 10);
    var rawBefore = repository.OverviewUsageRevision;
    var additional = CreateSample("late-usage", "session-alpha-active", now.AddMinutes(-3), 1_171, 121);
    Expect(await repository.InsertTokenSampleAsync(additional), "Late sample was not inserted.");
    var rawAfter = repository.OverviewUsageRevision;
    Expect(rawAfter > rawBefore, "New usage failed to invalidate the overview ledger.");
    var appended = await CheckAsync(88, 10);
    Expect(appended.At > baseline.At && appended.Tokens == baseline.Tokens + 121,
        "A committed call with no new percentage did not refresh wall-clock throughput.");

    var next = Reading('C', 2, 88);
    var chunk = await repository.PublishCodexRateLimitScanChunkAsync([next], [], checkpoint, default);
    Expect(repository.OverviewUsageRevision == rawAfter,
        "A meter-only update needlessly invalidated the full overview usage ledger.");
    var observed = await CheckAsync(88, 2);
    Expect(observed.At > appended.At && observed.Tokens == appended.Tokens,
        "An independent meter scan must refresh the observation without counting the call twice.");
    await repository.PublishCodexRateLimitScanChunkAsync([next], [], chunk.Checkpoint, default);
    Expect(!await repository.InsertTokenSampleAsync(additional), "Replay inserted the same late call twice.");
    Expect(await CheckAsync(88, 2) == observed, "A duplicate or checkpoint-only write evicted the hot forecast.");

    const string filtered = "analytics/runway?sessionId=session-alpha-active";
    var scoped = await Get(filtered);
    Expect(scoped.GetProperty("quota").GetProperty("usedPercent").GetDouble() == 88,
        "Session runway lost the shared quota.");
    var before = metrics.Snapshot().Operations.Single(x => x.Operation == "dashboard.query.quota_forecast_v2").Count;
    await repository.InsertCodexRateLimitObservationsAsync([Reading('D', 1, 89)]);
    scoped = await Get(filtered);
    Expect(scoped.GetProperty("quota").GetProperty("usedPercent").GetDouble() == 89,
        "The filtered runway reused a prior observation after the meter commit.");
    await CheckAsync(89, 1);
    var after = metrics.Snapshot().Operations.Single(x => x.Operation == "dashboard.query.quota_forecast_v2").Count;
    Expect(after == before + 1, "Concurrent reads did not share the same cold computation.");
    var link = CodexRateLimitObservationExtractor.CreateAccountLink("observation", new string('D', 32), null,
        "abc123abcd", CodexRateLimitAccountEvidence.AppServerAccountHash, null, now, now);
    await repository.InsertCodexRateLimitAccountLinksAsync([link]);
    Expect(repository.OverviewUsageRevision == rawAfter, "An identity link caused another usage scan.");
    var linked = await Get(forecast);
    Expect(linked.GetProperty("window").GetProperty("accountKeySource").GetString() == "codex_account_id",
        "Late account evidence did not reach the cached forecast.");

    var path = checkpoint.SourcePath;
    var tier = new CodexServiceTierEvent("session-alpha-active", now.AddMinutes(-4), "fast", "gpt-a");
    await repository.RecordCodexServiceTiersAsync(path, 0, 128, [tier]);
    var repriced = await CheckAsync(89, 1);
    Expect(repriced.At > linked.GetProperty("generatedAt").GetDateTimeOffset(),
        "Late execution evidence did not refresh the model projection.");
    await repository.RecordCodexServiceTiersAsync(path, 0, 128, [tier]);
    Expect(await CheckAsync(89, 1) == repriced, "Replaying unchanged tiers evicted the hot projection.");
    var modelRevision = repository.OverviewUsageRevision;
    var pricedRevision = repository.ForecastInputRevision;
    await repository.RecordCodexServiceTiersAsync(path, 128, 140,
        [new("session-alpha-active", now.AddMinutes(-2), "standard")]);
    Expect(repository.OverviewUsageRevision == modelRevision && repository.ForecastInputRevision > pricedRevision,
        "A tariff-only event must refresh pricing but not re-read usage.");
    var afterTariff = await CheckAsync(89, 1);
    Expect(afterTariff.At > repriced.At, "A new tariff did not reach the live forecast.");

    var poll = new CodexQuotaCollector(repository,
        _ => Task.FromResult(new CodexQuotaFetchResult("degraded", "no_windows", [], DateTimeOffset.UtcNow, null)),
        notifyDataChanged: collector.NotifyExternalDataChanged);
    foreach (var url in new[] { "analytics/runway", filtered })
    {
        var initial = await Get(url);
        await poll.CollectOnceAsync();
        var again = await Get(url);
        Expect(initial.GetProperty("generatedAt").GetDateTimeOffset() == again.GetProperty("generatedAt").GetDateTimeOffset(),
            "A diagnostic-only notification evicted a runway projection.");
    }
    await repository.InsertCodexOtelEventsAsync([new CodexOtelEvent
    {
        EventKey = "scoped-context", EventName = "codex.sse_event", EventKind = "response.completed",
        Timestamp = now, ConversationId = "session-alpha-active", ContextWindow = 1000, Usage = Usage(321)
    }]);
    var context = (await Get(filtered)).GetProperty("context");
    Expect(context.GetProperty("currentContextTokens").GetInt64() == Usage(321).InputTokens,
        "A fresh context observation was hidden behind the runway cache.");

    var tracker = new CodexResponseLedgerTracker(path);
    async Task Save(CodexResponseLedgerBatch batch) =>
        await repository.ApplyCodexResponseLedgerBatchAsync(tracker, batch, 0, now.UtcDateTime, false);
    const string session = "session-alpha-active";
    foreach (var turn in new[] { "unreferenced-1", "unreferenced-2" })
    {
        await Save(new() { TurnContexts = { new(turn, session, "gpt-a", null, now, path, 1) } });
        Expect(await CheckAsync(89, 1) == afterTariff,
            "An unreferenced turn context evicted the full forecast.");
    }

    // Two count events in the same millisecond need exact event instants.
    var countAt = DateTimeOffset.FromUnixTimeMilliseconds(now.AddSeconds(-8).ToUnixTimeMilliseconds());
    var precise = countAt.AddTicks(1234);
    foreach (var (key,at,used) in new[] { ('E',countAt,90), ('F',precise,91) })
    {
        var reading = Reading(key, 0, used) with
        {
            ObservedAt = at, ObservedAtRaw = at.UtcDateTime.ToString("O"), OriginThreadId = session
        };
        await repository.InsertCodexRateLimitObservationsAsync([reading]);
        var response = new CodexResponseLedgerEntry("codex", new string(key,64), key.ToString(),
            session, null, key.ToString(), null, at.AddSeconds(-3), path, 1, 100, Usage(120),
            null, null, null, "root", null, null, null);
        await Save(new() { Responses = { response }, Pairs = { new("codex", key.ToString(), session, at, 2, path) } });
    }
    var evidence = await repository.ReadQuotaForecastAsync(DateTimeOffset.UtcNow, default);
    foreach (var (at,used) in new[] { (countAt,90), (precise,91) })
        Expect(evidence.Readings.Single(r => r.At == at && r.Used == used).ResponseLag == TimeSpan.FromSeconds(3),
            "Sub-millisecond token_count lost its exact response pair.");
    var revision = repository.ForecastInputRevision;
    var overviewRevision = repository.OverviewUsageRevision;
    await Save(new() { TurnContexts = { new("F", session, "gpt-b", null, now, path, 3) } });
    Expect(repository.ForecastInputRevision > revision, "A late turn resolving an existing response was ignored.");
    Expect(repository.OverviewUsageRevision > overviewRevision,
        "A late model attribution did not invalidate overview history.");
    await Save(new() { Responses = { new("codex", new string('9',64), "another", session, null,
        null, null, precise.AddSeconds(-2), path, 4, 101, Usage(42), null, null, null, "root", null, null, null) },
        Pairs = { new("codex", "another", session, precise, 5, path) } });
    evidence = await repository.ReadQuotaForecastAsync(DateTimeOffset.UtcNow, default);
    Expect(evidence.Readings.Single(r => r.At == precise && r.Used == 91).ResponseLag is null,
        "A second exact pair must make the response delay ambiguous.");

    // A warm-up has nobody looking at it, so it takes the forecast at hand even when usage has moved
    // on. The page itself still never receives anything older than the last commit.
    async Task<(DateTimeOffset At, long Computed)> AskAsync(bool prewarm)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, "api/v1/" + forecast));
        if (prewarm) request.Headers.Add("X-TokenScope-Prewarm", "1");
        using var reply = await client.SendAsync(request);
        reply.EnsureSuccessStatusCode();
        var body = await reply.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("generatedAt").GetDateTimeOffset(),
            metrics.Snapshot().Operations.Single(x => x.Operation == "dashboard.query.quota_forecast_v2").Count);
    }
    var settled = await AskAsync(prewarm: false);
    Expect(await repository.InsertTokenSampleAsync(
        CreateSample("prewarm-usage", session, now.AddMinutes(-1), 1_292, 121)), "New usage was not inserted.");
    Expect(await AskAsync(prewarm: true) == settled, "A warm-up computed a forecast that nobody had asked for.");
    var opened = await AskAsync(prewarm: false);
    Expect(opened.At > settled.At && opened.Computed == settled.Computed + 1,
        "The page accepted a forecast older than the last commit.");
}

// The forecast snapshot is dropped when the page idles, the seed the overview shows is not. Its input is still
// covered, so the minute loop has no missing forecast to make up for.
static Task IdleReturnAsync() => WithIdlingHostAsync(async (host, client) =>
{
    long Covered() => (long)HostField("_releasedForecastRevision").GetValue(host)!;
    await ReadApiAsync<JsonElement>(host, client, "analytics/quota-forecast?provider=codex");
    await ReadApiAsync<DashboardLiveSnapshot>(host, client, "live");
    await UntilAsync(
        () => Covered() >= 0,
        "The idle release forgot which input the last forecast had covered.");
    typeof(LocalDashboardHost)
        .GetMethod("InvalidateTokenUsageCaches", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(host, null);
    Expect(Covered() == -1, "A real invalidation still counted the old forecast as current.");
});

static FieldInfo HostField(string name) =>
    typeof(LocalDashboardHost).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Missing host field: " + name);

static async Task UntilAsync(Func<bool> condition, string message)
{
    for (var attempt = 0; !condition(); attempt++)
    {
        Expect(attempt < 500, message);
        await Task.Delay(10);
    }
}

static async Task<T> ReadApiAsync<T>(LocalDashboardHost host, HttpClient client, string path) =>
    await client.GetFromJsonAsync<T>(new Uri(host.BaseUri!, "api/v1/" + path))
    ?? throw new InvalidOperationException("Empty reply: " + path);

static async Task WithIdlingHostAsync(
    Func<LocalDashboardHost, HttpClient, Task> run)
{
    await WithFixtureAsync(
        async (repository, settings, root) =>
        {
            var sessionsRoot = Path.Combine(root, "sessions");
            var webRoot = Path.Combine(root, "web");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(webRoot);
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false
                },
                new TelemetryIngestor(new CodexEventParser(), repository),
                repository);
            await using var host = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                dashboardIdleResourceReleaseDelay: TimeSpan.FromMilliseconds(250));
            await host.StartAsync();
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add(
                "X-TokenScope-Token",
                host.GetDashboardUri().Fragment["#token=".Length..]);
            await run(host, client);
        });
}

static async Task WithFixtureAsync(
    Func<TelemetryRepository, SettingsStore, string, Task> run)
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-usage-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "usage.db"));
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertSessionAsync(
            CreateSession(
                "session-alpha-active",
                "alpha",
                Rooted("work", "alpha"),
                "gpt-a",
                1_000,
                now));
        await repository.UpsertSessionAsync(
            CreateSession(
                "session-alpha-old",
                "alpha",
                Respelled(Rooted("work", "alpha")) + "/.",
                "gpt-b",
                2_000,
                now.AddHours(-2)));
        await repository.UpsertSessionAsync(
            CreateSession(
                "session-beta",
                "beta",
                Rooted("work", "beta"),
                "gpt-a",
                3_000,
                now.AddHours(-1)));
        await repository.UpsertSessionAsync(
            CreateSession(
                "session-old",
                "old",
                Rooted("work", "old"),
                "gpt-old",
                4_000,
                now.AddHours(-200)));

        // Model evidence in force for each session's samples (per-event
        // observations; analytics never read the session's current model).
        await repository.GetCodexResponseUsageAsync(now.AddDays(-1), now);
        var databasePath = Path.Combine(root, "usage.db");
        await CodexResponseLedgerSpecs.RecordModelEventAsync(databasePath, "session-alpha-active", now.AddHours(-48), "gpt-a");
        await CodexResponseLedgerSpecs.RecordModelEventAsync(databasePath, "session-alpha-old", now.AddHours(-48), "gpt-b");
        await CodexResponseLedgerSpecs.RecordModelEventAsync(databasePath, "session-beta", now.AddHours(-48), "gpt-a");
        await CodexResponseLedgerSpecs.RecordModelEventAsync(databasePath, "session-old", now.AddHours(-300), "gpt-old");

        await repository.InsertTokenSampleAsync(
            CreateSample(
                "sample-baseline",
                "session-alpha-active",
                now.AddHours(-1),
                total: 900,
                delta: null,
                isBaseline: true));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "sample-alpha-24",
                "session-alpha-active",
                now.AddHours(-2),
                total: 1_000,
                delta: 100));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "sample-alpha-168",
                "session-alpha-active",
                now.AddHours(-30),
                total: 800,
                delta: 200));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "sample-alpha-b",
                "session-alpha-old",
                now.AddHours(-5),
                total: 2_000,
                delta: 50));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "sample-beta",
                "session-beta",
                now.AddHours(-20),
                total: 3_000,
                delta: 300));
        await repository.InsertTokenSampleAsync(
            CreateSample(
                "sample-old",
                "session-old",
                now.AddHours(-100),
                total: 4_000,
                delta: 400));

        await InsertToolAsync(
            repository,
            "tool-exec-a",
            "session-alpha-active",
            now.AddHours(-2),
            "exec_command",
            "functions",
            "call-shared",
            Rooted("work", "alpha"));
        await InsertToolAsync(
            repository,
            "tool-exec-b",
            "session-alpha-old",
            now.AddHours(-1),
            "exec_command",
            "functions",
            "call-shared",
            Rooted("work", "alpha"));
        await InsertToolAsync(
            repository,
            "tool-browser",
            "session-beta",
            now.AddHours(-3),
            "browser",
            null,
            null,
            Rooted("work", "beta"));
        await InsertToolAsync(
            repository,
            "tool-archive",
            "session-old",
            now.AddHours(-30),
            "archive_tool",
            "functions",
            "archive-call",
            Rooted("work", "old"));
        await InsertToolAsync(
            repository,
            "agent-spawn-a",
            "session-alpha-active",
            now.AddHours(-4),
            "spawn_agent",
            "Collaboration",
            "agent-observed-1",
            Rooted("work", "alpha"));
        await InsertToolAsync(
            repository,
            "agent-spawn-b",
            "session-beta",
            now.AddHours(-3),
            "spawn_agent",
            "collaboration",
            "agent-observed-1",
            Rooted("work", "beta"));
        await InsertToolAsync(
            repository,
            "agent-fallback",
            "session-alpha-active",
            now.AddHours(-2),
            "sub_agent:handoff",
            null,
            "agent-observed-2",
            Rooted("work", "alpha"));

        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await settings.SaveAsync(settings.Current with { CaptureMessageContent = false });
        await run(repository, settings, root);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

// Absolute on every system: C:\work\a on Windows, /work/a elsewhere. Only the words count, nothing is created there.
static string Rooted(params string[] parts) =>
    Path.Combine([Path.GetPathRoot(Path.GetTempPath())!, .. parts]);

// The same folder as another program may write it: c:/work/a on Windows. Elsewhere case matters: //work//a.
static string Respelled(string path) =>
    OperatingSystem.IsWindows() ? path.ToLowerInvariant().Replace('\\', '/') : path.Replace("/", "//");

static SessionSnapshot CreateSession(
    string sessionId,
    string projectName,
    string projectPath,
    string model,
    long totalTokens,
    DateTimeOffset lastEventAt)
{
    return new SessionSnapshot
    {
        Provider = "codex",
        SessionId = sessionId,
        SourcePath = sessionId + ".jsonl",
        ProjectName = projectName,
        ProjectPath = projectPath,
        Model = model,
        StartedAt = lastEventAt.AddHours(-1),
        LastEventAt = lastEventAt,
        TotalUsage = Usage(totalTokens),
        Coverage = "test",
        Provenance = ProvenanceGrade.LocalExact,
        ThreadSource = "user"
    };
}

static TokenSample CreateSample(
    string eventKey,
    string sessionId,
    DateTimeOffset observedAt,
    long total,
    long? delta,
    bool isBaseline = false)
{
    var totalUsage = Usage(total);
    var deltaUsage = delta is null ? null : Usage(delta.Value);
    var tokenOrdinal = observedAt.UtcTicks;
    return new TokenSample(
        eventKey,
        "codex",
        sessionId,
        observedAt,
        totalUsage,
        deltaUsage,
        isBaseline,
        ProvenanceGrade.LocalExact)
    {
        LogicalEventKey = EventKeyFactory.CreateLogicalToken(
            "codex",
            sessionId,
            tokenOrdinal),
        TokenOrdinal = tokenOrdinal,
        SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(
            observedAt,
            totalUsage,
            deltaUsage,
            null)
    };
}

static async Task InsertToolAsync(
    TelemetryRepository repository,
    string eventKey,
    string sessionId,
    DateTimeOffset observedAt,
    string toolName,
    string? toolNamespace,
    string? callId,
    string projectPath)
{
    await repository.InsertToolObservationAsync(
        new ToolObservation(
            eventKey,
            "codex",
            sessionId,
            observedAt,
            toolName,
            toolNamespace,
            callId,
            null,
            projectPath));
}

static TokenUsage Usage(long total)
{
    return new TokenUsage(total, 0, 0, 0, 0, total);
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

sealed record RecentReply(DateTimeOffset GeneratedAt, RecentLedgerUsage RecentLedger);
