using System.Text.Json;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;

internal static class ProviderExtensionSpecs
{
    public static async Task ClaudeTranscriptsReplayIdempotentlyAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-demo");
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000001";
            var subagentDir = Path.Combine(projectDir, sessionId, "subagents");
            Directory.CreateDirectory(subagentDir);
            var main = Path.Combine(projectDir, sessionId + ".jsonl");
            var start = DateTimeOffset.UtcNow.AddMinutes(-30);
            var lines = new List<string>
            {
                UserPrompt(sessionId, start, "prompt-1"),
                Assistant(sessionId, start.AddSeconds(5), "msg_1", "claude-opus-5-5", 2, 400, 1000, 20_000),
                // A second content block of the same API message repeats its usage.
                Assistant(sessionId, start.AddSeconds(6), "msg_1", "claude-opus-5-5", 2, 400, 1000, 20_000),
                Assistant(sessionId, start.AddSeconds(30), "msg_2", "claude-sonnet-5-5", 3, 200, 0, 30_000),
                JsonSerializer.Serialize(new { type = "custom-title", customTitle = "演示会话", sessionId })
            };
            await File.WriteAllLinesAsync(main, lines);
            await File.WriteAllLinesAsync(
                Path.Combine(subagentDir, "agent-a1.jsonl"),
                new[] { Assistant(sessionId, start.AddSeconds(40), "msg_3", "claude-haiku-5-5", 10, 50, 0, 1_000, sidechain: true) });

            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var first = await store.GetTotalsAsync();
            Expect(first.Messages == 3, $"Expected 3 API messages, got {first.Messages}.");
            Expect(
                first.OutputTokens == 650 && first.CacheReadTokens == 51_000,
                "Repeated content blocks were counted more than once.");
            var expectedCost = ClaudeModelPricing.Estimate(
                    "claude-opus-5-5", 2, 400, cacheWrite5mTokens: 0, cacheWrite1hTokens: 1000, cacheReadTokens: 20_000)!.Value
                + ClaudeModelPricing.Estimate(
                    "claude-sonnet-5-5", 3, 200, cacheWrite5mTokens: 0, cacheWrite1hTokens: 0, cacheReadTokens: 30_000)!.Value
                + ClaudeModelPricing.Estimate(
                    "claude-haiku-5-5", 10, 50, cacheWrite5mTokens: 0, cacheWrite1hTokens: 0, cacheReadTokens: 1_000)!.Value;
            Expect(
                Math.Abs(first.CostUsd - expectedCost) < 0.000001m,
                $"API-equivalent cost {first.CostUsd} differs from {expectedCost}.");

            await File.AppendAllLinesAsync(
                main,
                new[] { Assistant(sessionId, start.AddMinutes(2), "msg_4", "claude-opus-5-5", 1, 100, 0, 22_000) });
            Expect(await collector.ScanAsync() == 1, "Only the appended record should be read.");

            // Rewritten shorter (for example after a compaction): replay is
            // idempotent and nothing already counted is lost.
            await File.WriteAllLinesAsync(main, lines.Take(2));
            await collector.ScanAsync();
            var afterRewrite = await store.GetTotalsAsync();
            Expect(
                afterRewrite.Messages == 4 && afterRewrite.OutputTokens == 750,
                "A rewritten transcript double counted or dropped usage.");

            var analytics = Analytics(store, collector, root);
            var sessions = await analytics.GetSessionsAsync(10);
            var session = sessions.Sessions.Single();
            Expect(
                session.Title == "演示会话"
                && session.Prompts == 1
                && session.SubagentMessages == 1
                && session.Messages == 4,
                "Session metadata, prompt count or sub-agent attribution is wrong.");

            // Each model row carries only its own messages' tokens at its own card
            // price, and the rows add up to the headline totals.
            static decimal Price(string model, long input, long output, long write1h, long read) =>
                ClaudeModelPricing.Estimate(model, input, output, 0, write1h, read)!.Value;
            (string Model, long Messages, long Input, long Output, long Write, long Read, decimal Cost)[] perModel =
            [
                ("claude-opus-5-5", 2, 3, 500, 1_000, 42_000,
                    Price("claude-opus-5-5", 2, 400, 1_000, 20_000) + Price("claude-opus-5-5", 1, 100, 0, 22_000)),
                ("claude-sonnet-5-5", 1, 3, 200, 0, 30_000, Price("claude-sonnet-5-5", 3, 200, 0, 30_000)),
                ("claude-haiku-5-5", 1, 10, 50, 0, 1_000, Price("claude-haiku-5-5", 10, 50, 0, 1_000))
            ];
            var overview = await analytics.GetOverviewAsync(start.AddMinutes(10));
            var lifetime = overview.Periods.Single(static period => period.Key == "lifetime").Totals;
            Expect(
                overview.Models.Count == perModel.Length
                && perModel.All(expected =>
                    overview.Models.SingleOrDefault(row => row.Model == expected.Model)?.Totals is { } totals
                    && totals.Messages == expected.Messages
                    && totals.InputTokens == expected.Input
                    && totals.OutputTokens == expected.Output
                    && totals.CacheWriteTokens == expected.Write
                    && totals.CacheReadTokens == expected.Read
                    && Math.Abs(totals.CostUsd - expected.Cost) < 0.000001m)
                && overview.Models.Sum(static row => row.Totals.TotalTokens) == lifetime.TotalTokens
                && Math.Abs(overview.Models.Sum(static row => row.Totals.CostUsd) - lifetime.CostUsd) < 0.000001m,
                "A model's tokens or API-equivalent cost went to another model or the models do not add up to the total.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task ClaudeModelsSeparateAccountsAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var profile = Path.Combine(root, "desktop", "profile");
            var accounts = Path.Combine(profile, "claude-code-sessions");
            var personal = Guid.NewGuid();
            var school = Guid.NewGuid();
            var personalOrg = Path.Combine(accounts, personal.ToString(), Guid.NewGuid().ToString());
            var schoolOrg = Path.Combine(accounts, school.ToString(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(personalOrg);
            Directory.CreateDirectory(schoolOrg);
            var personalSession = Guid.NewGuid();
            var sharedSession = Guid.NewGuid();
            var schoolSession = Guid.NewGuid();
            await File.WriteAllTextAsync(Path.Combine(profile, "config.json"),
                JsonSerializer.Serialize(new { lastKnownAccountUuid = personal }));
            await File.WriteAllTextAsync(Path.Combine(personalOrg, "desktop-session.json"),
                JsonSerializer.Serialize(new { cliSessionId = personalSession, priorCliSessionIds = new[] { sharedSession } }));
            await File.WriteAllTextAsync(Path.Combine(schoolOrg, "ongoing-session.json"),
                JsonSerializer.Serialize(new { cliSessionId = schoolSession }));
            await File.WriteAllTextAsync(Path.Combine(schoolOrg, "shared-session.json"),
                JsonSerializer.Serialize(new { cliSessionId = sharedSession }));

            var projects = Path.Combine(root, "projects");
            var project = Path.Combine(projects, "C--work-demo");
            Directory.CreateDirectory(project);
            var at = DateTimeOffset.UtcNow.AddMinutes(-10);
            foreach (var (session, model, tokens) in new[]
            {
                (personalSession, "claude-fable-5-2", 100L),
                (schoolSession, "claude-opus-5-5", 200L),
                (sharedSession, "claude-sonnet-5-5", 300L)
            })
                await File.WriteAllTextAsync(Path.Combine(project, session + ".jsonl"),
                    Assistant(session.ToString(), at, session.ToString(), model, 0, tokens, 0, 0) + "\n");

            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [projects], Path.Combine(root, "desktop"));
            await collector.ScanAsync();
            var analytics = new ClaudeCodeAnalyticsService(store, collector.GetStatus, Path.Combine(root, "desktop"));
            var beforeEvidence = await analytics.GetOverviewAsync();
            Expect(beforeEvidence.AccountModels.Single(account => account.AccountKey == "unassigned").Totals.TotalTokens == 600,
                "A Desktop registry entry alone must not assign a response.");
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await connection.OpenAsync();
                foreach (var (id, account) in new[] { (personalSession, personal), (schoolSession, school) })
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        INSERT INTO cc_desktop_account_evidence VALUES
                            ($id,$account,'desktop-response-anchor',$from,$to);
                        """;
                    command.Parameters.AddWithValue("$id", id.ToString("D"));
                    command.Parameters.AddWithValue("$account", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.ASCII.GetBytes(account.ToString("D")))).ToLowerInvariant());
                    command.Parameters.AddWithValue("$from", at.AddSeconds(-1).ToString("O"));
                    command.Parameters.AddWithValue("$to", at.AddSeconds(1).ToString("O"));
                    await command.ExecuteNonQueryAsync();
                }
            }
            await collector.ScanAsync();
            var result = await analytics.GetOverviewAsync();
            var active = result.AccountModels.Single(account => account.IsCurrent);
            var unmatched = result.AccountModels.Single(account => account.AccountKey == "unassigned");
            Expect(active.Models.Single().Model == "claude-fable-5-2"
                && active.Totals.TotalTokens == 100
                && unmatched.Totals.TotalTokens == 300
                && result.AccountModels.Sum(account => account.Totals.TotalTokens) == 600
                && result.Models.Sum(model => model.Totals.TotalTokens) == 600,
                "A shared transcript leaked into the active account or a source was lost from the all-device total.");
            await File.WriteAllTextAsync(Path.Combine(profile, "plan-usage-history.json"), JsonSerializer.Serialize(new
            {
                samples = new[]
                {
                    new { t = at.ToUnixTimeMilliseconds(), org = Path.GetFileName(personalOrg), u = new { fh = 23, sd = 3 } },
                    new { t = at.AddMinutes(1).ToUnixTimeMilliseconds(), org = Path.GetFileName(schoolOrg), u = new { fh = 98, sd = 7 } },
                }
            }));
            await analytics.SetBudgetsAsync(50m, null, accountKey: active.AccountKey);
            var scoped = await analytics.GetOverviewAsync(accountScope: "current");
            var timeline = await analytics.GetTimelineAsync(24, 5, accountScope: scoped.AccountScope);
            var sessionList = await analytics.GetSessionsAsync(10, accountScope: scoped.AccountScope);
            Expect(scoped.AccountScope == active.AccountKey
                && scoped.Periods.Single(p => p.Key == "lifetime").Totals.TotalTokens == 100
                && scoped.Models.Single().Totals.TotalTokens == 100
                && scoped.Budgets.FiveHourUsd == 50
                && scoped.DesktopQuota is { FiveHourPercent: 23, SevenDayPercent: 3 }
                && timeline.Series.Single().TotalTokens == 100
                && sessionList.Sessions.Single().Totals.TotalTokens == 100,
                "Different parts of the dashboard loaded different accounts.");

            await File.WriteAllTextAsync(Path.Combine(schoolOrg, "resumed-personal-session.json"),
                JsonSerializer.Serialize(new { cliSessionId = personalSession }));
            await File.WriteAllTextAsync(Path.Combine(profile, "config.json"),
                JsonSerializer.Serialize(new { lastKnownAccountUuid = school }));
            await File.AppendAllTextAsync(Path.Combine(project, personalSession + ".jsonl"),
                Assistant(personalSession.ToString(), at.AddMinutes(1), "resumed-usage", "claude-opus-5-5", 0, 400, 0, 0) + "\n");
            await collector.ScanAsync();
            var replay = await collector.RescanAllAsync();

            var reopened = new ClaudeCodeStore(store.DatabasePath);
            await reopened.InitializeAsync();
            var restarted = new ClaudeCodeAnalyticsService(reopened, collector.GetStatus, Path.Combine(root, "desktop"));
            var switched = await restarted.GetOverviewAsync();
            var switchedCurrent = await restarted.GetOverviewAsync(accountScope: "current");
            Expect(switched.AccountModels.Single(account => account.IsCurrent).Totals.TotalTokens == 200
                && switched.AccountModels.Single(account => account.AccountKey == active.AccountKey).Totals.TotalTokens == 100
                && switched.AccountModels.Single(account => account.AccountKey == "unassigned").Totals.TotalTokens == 700
                && switched.Models.Sum(model => model.Totals.TotalTokens) == 1000
                && replay.AddedTokens == 0
                && switchedCurrent.Models.Single().Totals.TotalTokens == 200
                && switchedCurrent.Budgets.FiveHourUsd == null
                && switchedCurrent.DesktopQuota is { FiveHourPercent: 98 },
                "Switching the sign-in and resuming a transcript moved historical usage between accounts.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // Limit notices establish when a request was refused. A local budget supplies its own dollar limit.
    public static async Task ClaudeSeparatesBudgetsFromNoticesAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-limits");
            Directory.CreateDirectory(projectDir);
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000002";
            var now = new DateTimeOffset(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
            // An earlier window was refused; the current one has not been.
            var first = now.AddHours(-7);
            var lines = new List<string>
            {
                Assistant(sessionId, first, "msg_x", "claude-opus-5-5", 4, 8_000, 20_000, 420_000),
                Assistant(sessionId, now.AddMinutes(-9), "msg_a", "claude-opus-5-5", 2, 2_000, 10_000, 100_000),
                Assistant(sessionId, now.AddMinutes(-8), "msg_b", "claude-opus-5-5", 2, 2_000, 0, 110_000),
                JsonSerializer.Serialize(new
                {
                    parentUuid = "p",
                    isSidechain = false,
                    message = new
                    {
                        id = "msg_limit",
                        model = "<synthetic>",
                        role = "assistant",
                        content = new[] { new { type = "text", text = "Claude AI usage limit reached|1893456000" } },
                        usage = new { input_tokens = 0, output_tokens = 0 }
                    },
                    isApiErrorMessage = true,
                    type = "assistant",
                    uuid = "u-limit",
                    timestamp = first.AddSeconds(45).ToString("O"),
                    sessionId
                })
            };
            await File.WriteAllLinesAsync(Path.Combine(projectDir, sessionId + ".jsonl"), lines);
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var analytics = Analytics(store, collector, root);

            var recorded = await analytics.GetOverviewAsync(now);
            var blockCost = recorded.ActiveBlock?.CostUsd ?? 0;
            var hitWindow = recorded.RecentBlocks.Single(static block => block.LimitHitAt is not null);
            Expect(
                recorded.Limits is { FiveHourHits: 1, FiveHourCapacityUsd: null, Basis: "recorded_only" }
                && recorded.Limits.LastHitResetsAt == DateTimeOffset.FromUnixTimeSeconds(1893456000)
                && recorded.Limits.FiveHourSamples is [{ Source: "limit_hit", Percent: 100 } sample]
                && sample.UsedUsd == hitWindow.CostUsd && sample.ObservedAt == first.AddSeconds(45)
                && !hitWindow.IsActive && blockCost > 0
                && recorded.FiveHour is { CapacitySource: null, LimitHitAt: null, UsedPercent: null, RemainingUsd: null },
                "A previous refusal was lost or treated as the current budget.");

            await analytics.SetBudgetsAsync(blockCost * 4, null);
            var budgeted = await analytics.GetOverviewAsync(now);
            Expect(
                budgeted.FiveHour is { CapacitySource: "budget", UsedPercent: 25, MinutesToLimit: null,
                    LimitAt: null, LastsUntilWindowEnd: null, Models.Count: 0 }
                && budgeted.FiveHour.CapacityUsd == blockCost * 4
                && budgeted.FiveHour.RemainingUsd == blockCost * 3
                && budgeted.ActiveBlock?.Models.Single().Model == "claude-opus-5-5",
                "A local budget lost its measured balance or generated a personal forecast.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Four windows: one whose official reset (recorded twice, by two
    /// sessions) starts it before the first local request, one inferred from
    /// its first request, one whose reset is only in the notice text, and an
    /// active one with separate local usage and manual percentage readings.
    /// </summary>
    public static async Task ClaudeWindowsFollowOfficialResetsAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-windows");
            Directory.CreateDirectory(projectDir);
            const string first = "8d9c1a2b-0000-4000-8000-000000000011";
            const string second = "8d9c1a2b-0000-4000-8000-000000000012";
            var day = new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
            var officialReset = day.AddHours(17).AddMinutes(20);
            // Output-only Opus 5.5 usage: one million output tokens is $20.
            string Spend(string session, DateTimeOffset at, string id, double dollars) =>
                Assistant(session, at, id, "claude-opus-5-5", 0, (long)(dollars / 20 * 1_000_000), 0, 0);
            await File.WriteAllLinesAsync(Path.Combine(projectDir, first + ".jsonl"), new[]
            {
                Spend(first, day.AddHours(12).AddMinutes(36).AddSeconds(39), "w1", 20),
                Spend(first, day.AddHours(13).AddMinutes(30), "w2", 20),
                Spend(first, day.AddHours(15), "w3", 20),
                Spend(first, day.AddHours(16).AddMinutes(30), "w4", 30),
                LimitNotice(first, day.AddHours(16).AddMinutes(40), "You've hit your session limit · resets 5:20pm (UTC)", officialReset),
                Spend(first, day.AddHours(20).AddMinutes(47).AddSeconds(10), "w5", 10),
                Spend(first, day.AddHours(21).AddMinutes(30), "w6", 10),
                Spend(first, day.AddHours(30).AddMinutes(5), "w7", 40),
                Spend(first, day.AddHours(31), "w8", 30),
                Spend(first, day.AddHours(31).AddMinutes(45), "w9", 30),
                LimitNotice(first, day.AddHours(31).AddMinutes(50), "You've hit your session limit · resets 11:00am (UTC)", null),
                Spend(first, day.AddHours(36).AddMinutes(3), "w10", 9),
                Spend(first, day.AddHours(36).AddMinutes(50), "w11", 9)
            });
            await File.WriteAllLinesAsync(Path.Combine(projectDir, second + ".jsonl"), new[]
            {
                LimitNotice(second, day.AddHours(16).AddMinutes(43), "You've hit your session limit · resets 5:20pm (UTC)", officialReset)
            });

            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var events = await store.GetLimitEventsAsync();
            Expect(
                events.Count == 3
                && events.All(static limit => limit.Kind == "five_hour")
                && events[0].ResetsAt == officialReset
                && events[2].ResetsAt == day.AddHours(35),
                "Limit notices did not keep their window type and reset time.");

            var analytics = Analytics(store, collector, root);
            await analytics.RecordFiveHourCalibrationAsync(80, day.AddHours(31).AddMinutes(30));
            var now = day.AddHours(37);
            var overview = await analytics.GetOverviewAsync(now);
            var blocks = overview.RecentBlocks.Reverse().ToArray();
            Expect(blocks.Length == 4, $"Expected 4 windows, got {blocks.Length}.");
            Expect(
                blocks[0].Start == officialReset.AddHours(-5) && blocks[0].End == officialReset
                && blocks[0].OfficialBounds && blocks[0].LimitHitAt == day.AddHours(16).AddMinutes(40),
                $"The official reset did not set the first window: {blocks[0].Start:O}-{blocks[0].End:O}.");
            Expect(
                blocks[1].Start == day.AddHours(20).AddMinutes(40) && !blocks[1].OfficialBounds,
                $"An inferred window must start at the first request rounded down to ten minutes, got {blocks[1].Start:O}.");
            Expect(
                blocks[2].Start == day.AddHours(30) && blocks[2].End == day.AddHours(35) && blocks[2].OfficialBounds,
                "The reset printed in a notice did not set its window.");
            Expect(blocks[3].IsActive && blocks[3].Start == day.AddHours(36), "The current window is wrong.");

            var limits = overview.Limits;
            Expect(
                limits.FiveHourHits == 2
                && limits.CacheReadWeight == 1
                && limits.OfficialPercentSamples == 1
                && limits.Basis == "recorded_only"
                && limits is { FiveHourCapacityUsd: null, FiveHourCapacityLowUsd: null, FiveHourCapacityHighUsd: null }
                && limits.FiveHourSamples is [
                    { Source: "limit_hit", UsedUsd: 100m, Percent: 100 },
                    { Source: "official_percent", UsedUsd: 70m, Percent: 80 },
                    { Source: "limit_hit", UsedUsd: 90m, Percent: 100 }],
                "Repeated refusals changed the count or the recorded spend at a reading.");

            // Recent spend is $9 over 15 minutes. Activity spans 47 minutes and cost $18.
            var five = overview.FiveHour;
            Expect(
                five is { CapacitySource: null, UsedPercent: null, UsedTokens: 900_000, UsedUsd: 18m,
                    CapacityTokens: null, RemainingTokens: null, CostPerHour: 36m,
                    WindowCostPerHour: > 22.97m and < 22.99m, RecentMinutes: 15, MinutesToLimit: null,
                    LastsUntilWindowEnd: null, ProjectedUsedPercent: null, LimitHitAt: null },
                $"Five-hour usage or pace is wrong: {five.UsedUsd}, {five.CostPerHour}/{five.WindowCostPerHour}.");
            Expect(!overview.Weekly.Observed, "A plan without weekly notices must not report a weekly limit.");

            await analytics.RecordFiveHourCalibrationAsync(null);
            var cleared = await analytics.GetOverviewAsync(now);
            Expect(
                cleared.Limits is { OfficialPercentSamples: 0, ManualReadings.Count: 0, FiveHourHits: 2,
                    FiveHourSamples.Count: 2, FiveHourCapacityUsd: null },
                "Clearing a manual reading changed the recorded refusals or created a budget.");

            var readingAt = day.AddHours(36).AddMinutes(20);
            await analytics.RecordFiveHourCalibrationAsync(12, readingAt);
            var anchored = await analytics.GetOverviewAsync(now);
            Expect(
                anchored.Limits.FiveHourCapacityUsd is null
                && anchored.Limits.FiveHourSamples[0] is { Source: "official_percent", Percent: 12, UsedUsd: 9m }
                && anchored.FiveHour.ReadingAt == readingAt
                && anchored.FiveHour is { ReadingPercent: 12, UsedUsd: 18m, UsedPercent: null, MinutesToLimit: null }
                && anchored.ActiveBlock is { CapacityPercent: null },
                "The manual percentage was lost or extrapolated using later local spend.");

            // A notice stored before reset times were read is repaired from its text.
            var legacy = new ClaudeCodeStore(Path.Combine(root, "legacy.db"));
            await legacy.InitializeAsync();
            var noticeAt = day.AddHours(16).AddMinutes(40);
            await legacy.ApplyAsync(
                Path.Combine(root, "legacy.jsonl"),
                "legacy",
                "C--work-legacy",
                false,
                new[]
                {
                    new ClaudeTranscriptRecord(ClaudeTranscriptKind.LimitHit, "legacy", noticeAt)
                    {
                        MessageKey = "legacy-limit",
                        Text = "You've hit your session limit · resets 5:30pm (UTC)",
                        LimitKind = "five_hour"
                    }
                },
                10,
                10,
                noticeAt);
            await legacy.InitializeAsync();
            Expect(
                (await legacy.GetLimitEventsAsync()).Single().ResetsAt == day.AddHours(17).AddMinutes(30),
                "A stored notice without a reset time was not repaired from its text.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The request time opens a window. A refusal remains a dated event across rescans.
    /// </summary>
    public static async Task ClaudeWindowsOpenWhenTheRequestWasSentAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-prompts");
            Directory.CreateDirectory(projectDir);
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000021";
            var day = new DateTimeOffset(2026, 10, 21, 0, 0, 0, TimeSpan.Zero);
            string Spend(DateTimeOffset at, string id, double dollars) =>
                Assistant(sessionId, at, id, "claude-opus-5-5", 0, (long)(dollars / 20 * 1_000_000), 0, 0);
            var path = Path.Combine(projectDir, sessionId + ".jsonl");
            await File.WriteAllLinesAsync(path, new[]
            {
                UserPrompt(sessionId, day.AddHours(20).AddMinutes(39).AddSeconds(40), "p1"),
                Spend(day.AddHours(20).AddMinutes(41).AddSeconds(10), "a1", 10),
                // Typed inside the first window; its reply only lands after
                // the window closed, so the prompt does not date the next one.
                UserPrompt(sessionId, day.AddHours(25).AddMinutes(28), "p2"),
                Spend(day.AddHours(25).AddMinutes(31), "a2", 10),
                // A prompt long before the next reply (a local command, say).
                UserPrompt(sessionId, day.AddHours(31).AddMinutes(5), "p3"),
                Spend(day.AddHours(31).AddMinutes(32), "a3", 10),
                Spend(day.AddHours(31).AddMinutes(50), "a4", 30),
                // No reset time: the window stays inferred.
                LimitNotice(sessionId, day.AddHours(31).AddMinutes(55), "You've hit your session limit", null)
            });

            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var analytics = Analytics(store, collector, root);
            var now = day.AddHours(32);
            var overview = await analytics.GetOverviewAsync(now);
            var blocks = overview.RecentBlocks.Reverse().ToArray();
            Expect(blocks.Length == 3, $"Expected 3 windows, got {blocks.Length}.");
            Expect(
                blocks[0].Start == day.AddHours(20).AddMinutes(30),
                $"The prompt did not date the request that opened the window: {blocks[0].Start:O}.");
            Expect(
                blocks[1].Start == day.AddHours(25).AddMinutes(30),
                $"A prompt from the previous window opened the next one: {blocks[1].Start:O}.");
            Expect(
                blocks[2].Start == day.AddHours(31).AddMinutes(30)
                && blocks[2].End == day.AddHours(36).AddMinutes(30)
                && blocks[2].IsActive,
                $"A prompt long before the reply dated it: {blocks[2].Start:O}-{blocks[2].End:O}.");

            var five = overview.FiveHour;
            Expect(
                five.LimitHitAt == day.AddHours(31).AddMinutes(55)
                && five is { UsedUsd: 40m, UsedPercent: null, RemainingUsd: null, MinutesToLimit: null,
                    LastsUntilWindowEnd: null, ProjectedUsedPercent: null }
                && overview.Limits.FiveHourSamples.Any(s => s.Source == "limit_hit" && s.ObservedAt == five.LimitHitAt),
                $"A refusal was lost or used to invent a budget: used={five.UsedPercent}, hit={five.LimitHitAt:O}.");

            var window = await analytics.GetTimelineAsync(5, 15, currentWindow: true, generatedAt: now);
            Expect(
                window.Mode == "window"
                && window.Start == blocks[2].Start
                && window.End == blocks[2].End
                && window.BucketMinutes == 5
                && window.Series.Single().Points.Sum(static point => point.CostUsd) is > 39.99m and < 40.01m,
                $"The current-window timeline did not span the window: {window.Start:O}-{window.End:O}, bucket {window.BucketMinutes}.");
            var rolling = await analytics.GetTimelineAsync(24, 15, generatedAt: now);
            Expect(
                rolling.Mode == "rolling"
                && rolling.End == now
                && rolling.Windows.Count == 3
                && rolling.Windows[0].Start == blocks[0].Start
                && rolling.Windows[^1].IsActive
                && rolling.Windows[^1].LimitHitAt == day.AddHours(31).AddMinutes(55),
                $"The rolling timeline did not list the windows it overlaps: {rolling.Windows.Count}.");

            var before = await store.GetTotalsAsync();
            var rescan = await collector.RescanAllAsync();
            var after = await store.GetTotalsAsync();
            Expect(
                rescan.Files == 1
                && rescan.BytesRead == new FileInfo(path).Length
                && rescan.RecordsRead > 0
                && rescan.NewMessages == 0
                && rescan.AddedTokens == 0
                && after.Messages == before.Messages
                && after.CostUsd == before.CostUsd,
                $"A full rescan did not re-read everything exactly once: files={rescan.Files}, bytes={rescan.BytesRead}, new={rescan.NewMessages}.");
            await File.AppendAllLinesAsync(path, new[] { Spend(day.AddHours(31).AddMinutes(58), "a5", 1) });
            var appended = await collector.RescanAllAsync();
            Expect(
                appended.NewMessages == 1 && appended.AddedCostUsd is > 0.99m and < 1.01m,
                $"A full rescan did not report what it added: new={appended.NewMessages}, cost={appended.AddedCostUsd}.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>"24 hours" are 24 hours. The first bar covers what is left of its quarter of an hour.</summary>
    public static async Task ClaudeTimelineCountsItsHoursAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-hours");
            Directory.CreateDirectory(projectDir);
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000054";
            var now = new DateTimeOffset(2026, 10, 21, 7, 29, 10, 250, TimeSpan.Zero);
            // Two before the 24 hours, one of them in the same quarter of an hour; the first moment itself counts.
            (DateTimeOffset At, long Output)[] spent = [(now.AddHours(-24).AddMinutes(-20), 1), (now.AddHours(-24).AddMinutes(-9), 10), (now.AddHours(-24).AddMilliseconds(-1), 100),
                (now.AddHours(-24), 1_000), (now.AddHours(-23).AddMinutes(-59), 10_000), (now.AddMinutes(-3), 100_000)];
            await File.WriteAllLinesAsync(Path.Combine(projectDir, sessionId + ".jsonl"),
                spent.Select((row, n) => Assistant(sessionId, row.At, "h" + n, "claude-opus-5-5", 0, row.Output, 0, 0)));
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var analytics = Analytics(store, collector, root);
            foreach (var bucket in new[] { 15, 60, 7 })
            {
                var day = await analytics.GetTimelineAsync(24, bucket, generatedAt: now);
                var only = day.Series.Single();
                Expect(only.TotalTokens == 111_000 && only.Points.Sum(static point => point.TotalTokens) == 111_000,
                    $"24 hours in steps of {bucket} minutes hold {only.TotalTokens} Token instead of 111000.");
                Expect(day.Start == now.AddHours(-24) && day.End == now, $"The 24 hours run from {day.Start:O} to {day.End:O}.");
                Expect(only.Points.All(point => point.BucketStart.UtcTicks % TimeSpan.FromMinutes(bucket).Ticks == 0), "A bar left the grid.");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A transcript longer than one 32 MiB read is read to its end in one
    /// pass: a line cut by the read size is not a line still being written.
    /// </summary>
    public static async Task ClaudeCollectorReadsPastOneChunkAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-large");
            Directory.CreateDirectory(projectDir);
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000031";
            var at = new DateTimeOffset(2026, 10, 23, 8, 0, 0, TimeSpan.Zero);
            var path = Path.Combine(projectDir, sessionId + ".jsonl");
            await using (var writer = new StreamWriter(path))
            {
                await writer.WriteLineAsync(Assistant(sessionId, at, "first", "claude-opus-5-5", 1, 10, 0, 100));
                // Bookkeeping records the parser skips, 1 KiB each, past 32 MiB.
                var filler = JsonSerializer.Serialize(new { type = "file-history-snapshot", padding = new string('x', 1000) });
                for (var index = 0; index < 34_000; index++)
                {
                    await writer.WriteLineAsync(filler);
                }

                await writer.WriteLineAsync(Assistant(sessionId, at.AddMinutes(5), "last", "claude-opus-5-5", 1, 10, 0, 100));
            }

            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var totals = await store.GetTotalsAsync();
            Expect(
                new FileInfo(path).Length > 33L * 1024 * 1024 && totals.Messages == 2,
                $"One pass stopped at the read size: {totals.Messages} of 2 messages.");
            var states = await store.GetFileStatesAsync();
            Expect(
                states[path].Offset == new FileInfo(path).Length,
                "The stored offset did not reach the end of the transcript.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The summary a compaction writes and the marker of an interrupted reply
    /// are user lines but not prompts; a store whose prompts were counted by
    /// the older rule forgets them and reads every transcript once more.
    /// </summary>
    public static async Task ClaudePromptsExcludeCompactionAndInterruptsAsync()
    {
        const string sessionId = "8d9c1a2b-0000-4000-8000-000000000041";
        var at = new DateTimeOffset(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);
        var summary = JsonSerializer.Serialize(new
        {
            parentUuid = "p",
            isSidechain = false,
            type = "user",
            isCompactSummary = true,
            message = new { role = "user", content = "This session is being continued from a previous conversation that ran out of context." },
            uuid = "summary-1",
            timestamp = at.ToString("O"),
            sessionId
        });
        var interrupt = JsonSerializer.Serialize(new
        {
            parentUuid = "p",
            isSidechain = false,
            type = "user",
            message = new { role = "user", content = new[] { new { type = "text", text = "[Request interrupted by user]" } } },
            uuid = "interrupt-1",
            timestamp = at.ToString("O"),
            sessionId
        });
        Expect(
            ClaudeCodeTranscriptParser.Parse(summary, sessionId) is null
            && ClaudeCodeTranscriptParser.Parse(interrupt, sessionId) is null
            && ClaudeCodeTranscriptParser.Parse(UserPrompt(sessionId, at, "real-1"), sessionId)?.Kind == ClaudeTranscriptKind.Prompt,
            "A compaction summary or an interrupt marker was read as a prompt.");

        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-prompt-rules");
            Directory.CreateDirectory(projectDir);
            var path = Path.Combine(projectDir, sessionId + ".jsonl");
            await File.WriteAllLinesAsync(path, new[]
            {
                UserPrompt(sessionId, at, "real-1"),
                Assistant(sessionId, at.AddSeconds(20), "m1", "claude-opus-5-5", 1, 10, 0, 100),
                summary,
                interrupt
            });
            var databasePath = Path.Combine(root, "claude-code.db");
            var store = new ClaudeCodeStore(databasePath);
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            // An older build stored the summary as a prompt and had no rules version.
            await store.ApplyAsync(
                path,
                sessionId,
                "C--work-prompt-rules",
                false,
                new[] { new ClaudeTranscriptRecord(ClaudeTranscriptKind.Prompt, sessionId, at) { MessageKey = "summary-1" } },
                new FileInfo(path).Length,
                new FileInfo(path).Length,
                at);
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM cc_meta WHERE key = 'prompt_rules';";
                await command.ExecuteNonQueryAsync();
            }

            Expect((await store.GetPromptCountsAsync())[sessionId] == 2, "The legacy prompt was not set up.");
            await store.InitializeAsync();
            Expect(
                (await store.GetPromptCountsAsync()).Count == 0
                && (await store.GetFileStatesAsync())[path].Offset == 0,
                "Changed prompt rules did not reset the stored prompts and offsets.");
            await collector.ScanAsync();
            var totals = await store.GetTotalsAsync();
            Expect(
                (await store.GetPromptCountsAsync())[sessionId] == 1 && totals.Messages == 1,
                "The replay after the rule change miscounted prompts or usage.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The current budget and the seven-day ledger use their own measured token mix.
    /// </summary>
    public static async Task ClaudeBudgetsKeepTheWindowMixAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-mix");
            Directory.CreateDirectory(projectDir);
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000051";
            var now = new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
            await File.WriteAllLinesAsync(Path.Combine(projectDir, sessionId + ".jsonl"), new[]
            {
                // Earlier in the week: output only, few tokens per dollar.
                Assistant(sessionId, now.AddDays(-2), "week", "claude-opus-5-5", 0, 1_000_000, 0, 0),
                // The current window: almost all cache reads, many tokens per dollar.
                Assistant(sessionId, now.AddMinutes(-10), "window", "claude-opus-5-5", 0, 0, 0, 20_000_000)
            });
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var analytics = Analytics(store, collector, root);
            await analytics.SetBudgetsAsync(100m, null);
            var overview = await analytics.GetOverviewAsync(now);
            Expect(
                overview.FiveHour is { UsedUsd: 4m, UsedTokens: 20_000_000, UsedPercent: 4, RemainingUsd: 96m,
                    Models.Count: 0, RemainingTokens: null, CapacityTokens: null, MinutesToLimit: null }
                && overview.ActiveBlock?.Models is [{ Model: "claude-opus-5-5", CostUsd: 4m, TotalTokens: 20_000_000 }]
                && overview.Weekly is { UsedUsd: 24m, UsedTokens: 21_000_000, RemainingTokens: null },
                "A previous output-only window changed the current cache-read budget or created a token projection.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Cache reads and output are charged at their own card prices in every window.
    /// </summary>
    public static async Task ClaudeCapacityCountsCacheReadsAtApiPriceAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var projectDir = Path.Combine(projects, "C--work-weight");
            Directory.CreateDirectory(projectDir);
            const string sessionId = "8d9c1a2b-0000-4000-8000-000000000061";
            var day = new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero);
            // Opus 5.5: output $20 and cache reads $0.20 per million tokens,
            // so a dollar buys 50 000 output or 5 000 000 cache-read tokens.
            string Spend(DateTimeOffset at, string id, int output, int cacheReads) =>
                Assistant(sessionId, at, id, "claude-opus-5-5", 0, output * 50_000L, 0, cacheReads * 5_000_000L);
            var lines = new List<string>();
            // Windows that hit the limit at different shares of cache reads:
            // $60, $70, $80 and $55 at API price.
            (int Output, int CacheReads)[] windows = [(40, 20), (30, 40), (20, 60), (45, 10)];
            for (var index = 0; index < windows.Length; index++)
            {
                var start = day.AddHours(index * 8);
                lines.Add(Spend(start.AddMinutes(1), $"w{index}", windows[index].Output, windows[index].CacheReads));
                lines.Add(LimitNotice(sessionId, start.AddMinutes(30), "You've hit your session limit", null));
            }

            var now = day.AddHours(40);
            lines.Add(Spend(now.AddMinutes(-20), "active", 10, 20));
            await File.WriteAllLinesAsync(Path.Combine(projectDir, sessionId + ".jsonl"), lines);

            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeCodeCollector(store, new[] { projects });
            await collector.ScanAsync();
            var analytics = Analytics(store, collector, root);
            var overview = await analytics.GetOverviewAsync(now);
            var limits = overview.Limits;
            Expect(
                limits is { FiveHourHits: 4, FiveHourCapacityUsd: null, Basis: "recorded_only" }
                && overview.FiveHour is { UsedUsd: 30m, UsedPercent: null }
                && limits.FiveHourSamples.All(s => s.CapacityUsd is null)
                && limits.FiveHourSamples.OrderBy(s => s.ObservedAt).Select(s => s.UsedUsd)
                    .SequenceEqual(new[] { 60m, 70m, 80m, 55m }),
                "Cache read costs were reweighted or turned into an inferred capacity.");
            var past = overview.RecentBlocks.Where(static block => !block.IsActive)
                .OrderBy(static block => block.Start).ToArray();
            Expect(past.All(b => b.CapacityPercent is null) &&
                past.Select(b => b.CostUsd).SequenceEqual(new[] { 60m, 70m, 80m, 55m }),
                "Recorded window costs and the limit samples disagree.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static Task ClaudeLimitResetTextParsesAsync()
    {
        var at = new DateTimeOffset(2026, 10, 28, 17, 26, 0, TimeSpan.Zero);
        Expect(
            ClaudeCodeTranscriptParser.ResetFromText("You've hit your session limit · resets 7:10pm (UTC)", at)
            == new DateTimeOffset(2026, 10, 28, 19, 10, 0, TimeSpan.Zero),
            "A same-day reset time was not read.");
        Expect(
            ClaudeCodeTranscriptParser.ResetFromText("You've hit your session limit · resets 7:10pm (UTC)", at.AddHours(3))
            == new DateTimeOffset(2026, 10, 29, 19, 10, 0, TimeSpan.Zero),
            "A reset time already past today must mean tomorrow.");
        Expect(
            ClaudeCodeTranscriptParser.ResetFromText("You've hit your weekly limit · resets Oct 30, 9am (UTC)", at)
            == new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero),
            "A dated reset was not read.");
        Expect(
            ClaudeCodeTranscriptParser.ResetFromText("Claude AI usage limit reached|1893456000", at)
            == DateTimeOffset.FromUnixTimeSeconds(1893456000),
            "The epoch form was not read.");
        Expect(
            ClaudeCodeTranscriptParser.ResetFromText("Something went wrong", at) is null,
            "Text without a reset produced one.");
        TimeZoneInfo? shanghai = null;
        try
        {
            shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        }
        catch (TimeZoneNotFoundException)
        {
            // Without ICU the zone falls back to the local one; nothing to compare.
        }

        if (shanghai is not null)
        {
            Expect(
                ClaudeCodeTranscriptParser.ResetFromText(
                    "You've hit your session limit · resets 1:30am (Asia/Shanghai)",
                    new DateTimeOffset(2026, 10, 26, 16, 40, 41, TimeSpan.Zero))
                == new DateTimeOffset(2026, 10, 26, 17, 30, 0, TimeSpan.Zero),
                "A reset in the notice's own time zone was not converted.");
        }

        return Task.CompletedTask;
    }

    private static string LimitNotice(
        string sessionId,
        DateTimeOffset at,
        string text,
        DateTimeOffset? resetsAt)
    {
        var line = new Dictionary<string, object?>
        {
            ["parentUuid"] = "parent",
            ["isSidechain"] = false,
            ["type"] = "assistant",
            ["uuid"] = Guid.NewGuid().ToString(),
            ["timestamp"] = at.ToString("O"),
            ["message"] = new
            {
                id = Guid.NewGuid().ToString(),
                model = "<synthetic>",
                role = "assistant",
                type = "message",
                usage = new { input_tokens = 0, output_tokens = 0 },
                content = new[] { new { type = "text", text } }
            },
            ["error"] = "rate_limit",
            ["isApiErrorMessage"] = true,
            ["sessionId"] = sessionId
        };
        if (resetsAt is { } reset)
        {
            var limits = new
            {
                status = "rejected",
                resetsAt = reset.ToUnixTimeSeconds(),
                rateLimitType = "five_hour",
                overageStatus = "rejected",
                isUsingOverage = false
            };
            line["apiError"] = "usage_limit_reached";
            line["apiErrorParams"] = new { rate_limit_info = limits };
            line["quotaLimits"] = limits;
        }

        return JsonSerializer.Serialize(line);
    }

    public static Task ClaudeModelIdsNormalizeForPricingAsync()
    {
        Expect(
            ClaudeModelPricing.NormalizeModel("claude-sonnet-4-5-20250929") == "claude-sonnet-4-5"
            && ClaudeModelPricing.NormalizeModel("anthropic.claude-opus-5-5") == "claude-opus-5-5"
            && ClaudeModelPricing.NormalizeModel("claude-opus-5-5[1m]") == "claude-opus-5-5",
            "Model ids were not normalized for pricing.");
        Expect(
            ClaudeModelPricing.Estimate("claude-unknown-9", 1, 1, 1, 1, 1) is null,
            "An unknown model borrowed a price.");
        var standard = ClaudeModelPricing.Estimate("claude-opus-5-5", 1_000_000, 0, 0, 0, 0)!.Value;
        var fast = ClaudeModelPricing.Estimate("claude-opus-5-5", 1_000_000, 0, 0, 0, 0, "fast")!.Value;
        Expect(standard == 4m && fast == 8m, "Opus fast mode is not billed at twice the standard rate.");
        Expect(
            ClaudeModelPricing.Estimate("claude-fable-5-2", 1_000_000, 1_000_000, 1_000_000, 1_000_000, 1_000_000) == 74.2m
            && ClaudeModelPricing.Estimate("claude-mythos-5-2", 1_000_000, 1_000_000, 1_000_000, 1_000_000, 1_000_000) == 74.2m,
            "Fable 5.2 standard input, output, and cache categories were not priced at the published rates.");
        Expect(
            ClaudeModelPricing.Estimate("claude-fable-5-2", 1_000_000, 0, 0, 0, 0, "fast") == 16m
            && ClaudeModelPricing.Estimate("claude-fable-5-2", 0, 1_000_000, 0, 0, 0, "fast") == 80m
            && ClaudeModelPricing.Estimate("claude-fable-5-2", 0, 0, 1_000_000, 0, 0, "fast") == 20m
            && ClaudeModelPricing.Estimate("claude-fable-5-2", 0, 0, 0, 1_000_000, 0, "fast") == 32m
            && ClaudeModelPricing.Estimate("claude-fable-5-2", 0, 0, 0, 0, 1_000_000, "fast") == 0.4m,
            "Fable 5.2 Fast pricing did not stack the published prompt-cache multipliers.");
        Expect(
            ClaudeModelPricing.Estimate("anthropic.claude-fable-5-2-20261119", 1_000_000, 0, 0, 0, 0) == 8m
            && ClaudeModelPricing.Estimate("claude-fable-5-1", 1_000_000, 0, 0, 0, 0, "fast") == 10m
            && ClaudeModelPricing.Estimate("claude-fable-5-3", 1, 1, 1, 1, 1) is null,
            "Fable 5.2 pricing changed an earlier model or guessed an unknown successor's price.");
        Expect(
            ClaudeCodeAnalyticsService.ModelLabel("claude-opus-5-5") == "Opus 5.5"
            && ClaudeCodeAnalyticsService.ModelLabel("claude-3-5-haiku-20241022") == "Haiku 3.5",
            "Model labels are not readable.");
        return Task.CompletedTask;
    }

    private static string UserPrompt(string sessionId, DateTimeOffset at, string uuid) =>
        JsonSerializer.Serialize(new
        {
            parentUuid = (string?)null,
            isSidechain = false,
            type = "user",
            message = new { role = "user", content = "hello" },
            uuid,
            timestamp = at.ToString("O"),
            cwd = @"C:\work\demo",
            sessionId,
            version = "2.1.308",
            entrypoint = "claude-desktop"
        });

    private static string Assistant(
        string sessionId,
        DateTimeOffset at,
        string messageId,
        string model,
        long input,
        long output,
        long cacheWrite1h,
        long cacheRead,
        bool sidechain = false) =>
        JsonSerializer.Serialize(new
        {
            parentUuid = "parent",
            isSidechain = sidechain,
            message = new
            {
                model,
                id = messageId,
                type = "message",
                role = "assistant",
                content = new[] { new { type = "text", text = "ok" } },
                usage = new
                {
                    input_tokens = input,
                    cache_creation_input_tokens = cacheWrite1h,
                    cache_read_input_tokens = cacheRead,
                    output_tokens = output,
                    cache_creation = new
                    {
                        ephemeral_1h_input_tokens = cacheWrite1h,
                        ephemeral_5m_input_tokens = 0
                    },
                    service_tier = "standard",
                    speed = "standard"
                }
            },
            requestId = "req_" + messageId,
            type = "assistant",
            uuid = Guid.NewGuid().ToString(),
            timestamp = at.ToString("O"),
            cwd = @"C:\work\demo",
            sessionId,
            version = "2.1.308",
            entrypoint = "claude-desktop"
        });

    // Without a root the service reads this machine's Claude Desktop folder
    // (%LOCALAPPDATA%\Claude-Data). These fixtures have no Desktop data: they
    // get an absent folder inside their own temporary directory.
    private static ClaudeCodeAnalyticsService Analytics(
        ClaudeCodeStore store, ClaudeCodeCollector collector, string root) =>
        new(store, collector.GetStatus, Path.Combine(root, "desktop"));

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-provider-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
