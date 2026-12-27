using System.Text;
using System.Text.Json;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;
using static ClaudeForecastNativeSpecs;

// Signing in to another account rewrites the login file in steps. For a moment it holds the new account beside the plan of
// the one before, and both copies carry the same fetch time.
public static class ClaudePlanSwitchSpecs
{
    private static int _writeBump;

    private static void WriteFileFresh(string path, string content)
    {
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(++_writeBump));
    }

    private static void WriteProfileFile(string path, string actor, string org, string plan, string tier,
        DateTimeOffset fetched, bool? extraUsage = null)
    {
        var oauth = new Dictionary<string, object?>
        {
            ["accountUuid"] = actor,
            ["organizationUuid"] = org,
            ["organizationType"] = plan,
            ["organizationRateLimitTier"] = tier,
            ["profileFetchedAt"] = fetched.ToUnixTimeMilliseconds()
        };
        if (extraUsage.HasValue) oauth["hasExtraUsageEnabled"] = extraUsage.Value;
        WriteFileFresh(path, JsonSerializer.Serialize(new { oauthAccount = oauth }));
    }

    private static void WriteFullConfigFile(string path, string actor, string org, string plan, string tier,
        DateTimeOffset fetched, DateTimeOffset usageAt, double percent, DateTimeOffset resetAt, bool? extraUsage = null)
    {
        var oauth = new Dictionary<string, object?>
        {
            ["accountUuid"] = actor,
            ["organizationUuid"] = org,
            ["organizationType"] = plan,
            ["organizationRateLimitTier"] = tier,
            ["profileFetchedAt"] = fetched.ToUnixTimeMilliseconds()
        };
        if (extraUsage.HasValue) oauth["hasExtraUsageEnabled"] = extraUsage.Value;
        WriteFileFresh(path, JsonSerializer.Serialize(new
        {
            oauthAccount = oauth,
            cachedUsageUtilization = new
            {
                accountUuid = actor,
                fetchedAtMs = usageAt.ToUnixTimeMilliseconds(),
                utilization = new
                {
                    limits = new object[]
                    {
                        new { kind = "session", is_active = true, percent_precise = percent, resets_at = resetAt.ToString("O") },
                        new { kind = "weekly_all", is_active = false, percent_precise = 0, resets_at = resetAt.AddDays(4).ToString("O") }
                    }
                }
            }
        }));
    }

    private static void AppendS1Event(string home, string instance, DateTimeOffset at, double fraction, DateTimeOffset resetAt)
    {
        var logs = Directory.CreateDirectory(Path.Combine(home, "userdata", "logs", "provider")).FullName;
        var logFile = Path.Combine(logs, $"events.{instance}.log");
        var stamp = ClaudeQuotaSignalKeys.Format(at);
        var reset = resetAt.ToUnixTimeSeconds();
        var line = $"[{stamp}] NTIVE: " + JsonSerializer.Serialize(new
        {
            provider = "claudeAgent",
            protocol = "claude-agent-sdk.query",
            kind = "protocol",
            providerSessionId = $"provider-session:provider-instance:{instance}:thread:t%3Ax:session",
            @event = new
            {
                direction = "incoming",
                stage = "decoded",
                payload = new
                {
                    type = "rate_limit_event",
                    session_id = "session",
                    uuid = Guid.NewGuid(),
                    written_at = stamp,
                    rate_limit_info = new
                    {
                        status = "allowed",
                        rateLimitType = "five_hour",
                        resetsAt = reset,
                        unifiedWindows = new
                        {
                            five_hour = new { utilization = fraction, resetsAt = reset, status = "allowed" }
                        }
                    }
                }
            }
        });
        File.AppendAllLines(logFile, [line]);
    }

    private static (ClaudeQuotaSignalCollector Signals, string HomeFile) WithHome(Source f)
    {
        var homeDir = Directory.CreateDirectory(Path.Combine(f.Root, "home")).FullName;
        var homeFile = Path.Combine(homeDir, ".claude.json");
        var signals = new ClaudeQuotaSignalCollector(f.Signals.Store,
            f.Options with { DefaultConfigDirectory = homeDir, DefaultClaudeJsonPath = homeFile });
        return (signals, homeFile);
    }

    private static async Task<ClaudeNativePool> SessionPoolAsync(ClaudeQuotaSignalCollector signals, string account) =>
        ((ClaudeCapacityCard)await ClaudeQuotaSignalStore.ReadCapacityAsync(
            signals, account, default, TimeProvider.System)).Pools.Single(p => p.LimitScope == "five_hour");

    private static async Task<(ClaudeSnapshot Snapshot, ClaudeForecastRun Run)> ReadForecastAsync(
        ClaudeQuotaSignalStore store, DateTimeOffset t, DateTimeOffset k, bool live)
    {
        var input = await store.ReadForecastInputAsync(t, k, live, default);
        return (new ClaudeSnapshot(input, default), new ClaudeForecastEngine().Evaluate(input));
    }

    public static async Task HalfWrittenLoginAsync()
    {
        var f = await Source.CreateAsync();
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(f.Root, "home")).FullName, ".claude.json");
        var signals = new ClaudeQuotaSignalCollector(f.Signals.Store,
            f.Options with { DefaultConfigDirectory = Path.GetDirectoryName(file), DefaultClaudeJsonPath = file });
        async Task<ClaudeNativePool> Session() => ((ClaudeCapacityCard)await ClaudeQuotaSignalStore.ReadCapacityAsync(
            signals, f.Account, default, TimeProvider.System)).Pools.Single(p => p.LimitScope == "five_hour");
        async Task Home(string plan, string tier, DateTimeOffset fetched)
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new { oauthAccount = new
            {
                accountUuid = f.Actor, organizationUuid = f.Organization, organizationType = plan,
                organizationRateLimitTier = tier, profileFetchedAt = fetched.ToUnixTimeMilliseconds()
            } }));
            await signals.RunOnceAsync();
        }
        async Task Use(double percent)
        {
            f.WriteSnapshot(f.Actor, f.Organization, DateTimeOffset.UtcNow, percent);
            await signals.RunOnceAsync();
        }

        await signals.RunOnceAsync();
        Require(await Session() is { CapacityState: "active", RemainingPercent: 94.9 }, "No balance before the switch.");
        var fetched = DateTimeOffset.UtcNow;
        await Home("claude_max", "other_tier", fetched);
        await Use(6);
        Require(await Session() is { CapacityState: "plan_unverified", UsedPercent: 6, RemainingPercent: null },
            "A login file with another plan confirmed the balance.");
        await Home("claude_enterprise", "fixture_tier", fetched);
        Require(await Session() is { CapacityState: "plan_unverified", RemainingPercent: null },
            "The complete file vouched for a reading made before it.");
        await Use(7);
        Require(await Session() is { CapacityState: "active", UsedPercent: 7, RemainingPercent: 93 },
            "The half-written copy still hid the balance after the complete file had been read.");

        var now = DateTimeOffset.UtcNow;
        var seen = new ClaudeSnapshot(await signals.Store.ReadForecastInputAsync(now, now, true, default), default);
        ClaudeObservation? At(double percent) => seen.Observations.SingleOrDefault(o => o.Fact.Percent == percent);
        Require(At(6) is null && At(7)?.Actor is { Plan: "claude_enterprise", Tier: "fixture_tier" } actor
            && actor.Regime == At(5.1)!.Actor.Regime,
            "The forecast lost the plan of the later readings, or took them for another plan.");

        await Home("claude_max", "other_tier", DateTimeOffset.UtcNow);
        Require(await Session() is { CapacityState: "plan_unverified", RemainingPercent: null },
            "A later fetch with another plan no longer counted.");
    }

    public static async Task S1BeforeBetweenAfterAsync()
    {
        var f = await Source.CreateAsync();
        var (signals, homeFile) = WithHome(f);
        await signals.RunOnceAsync();
        var resetAt = f.At.AddHours(2);

        await Task.Delay(25);
        AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.14, resetAt);
        await signals.RunOnceAsync();
        Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", Source: ClaudeQuotaSources.T3ProviderLog, UsedPercent: 14, RemainingPercent: 86 },
            "S1 before switch did not stay active.");

        await Task.Delay(25);
        var fetched = DateTimeOffset.UtcNow;
        WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched);
        await signals.RunOnceAsync();
        await Task.Delay(25);
        AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.15, resetAt);
        await signals.RunOnceAsync();
        Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 15, RemainingPercent: null },
            "S1 between half-written and complete steps should be plan_unverified.");

        await Task.Delay(25);
        WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
        await signals.RunOnceAsync();
        Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 15, RemainingPercent: null },
            "Complete profile retroactively confirmed an S1 reading taken before it.");

        await Task.Delay(25);
        AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.16, resetAt);
        await signals.RunOnceAsync();
        Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", Source: ClaudeQuotaSources.T3ProviderLog, UsedPercent: 16, RemainingPercent: 84 },
            "New S1 after two-step completion did not recover active state.");

        // Second consecutive two-step switch at a newer fetch timestamp verifies chronological prior-plan propagation.
        await Task.Delay(25);
        var fetched2 = DateTimeOffset.UtcNow;
        WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched2);
        await signals.RunOnceAsync();
        await Task.Delay(25);
        WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched2);
        await signals.RunOnceAsync();
        await Task.Delay(25);
        AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.17, resetAt);
        await signals.RunOnceAsync();
        Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", UsedPercent: 17, RemainingPercent: 83 },
            "Second consecutive two-step switch did not recover active state.");

        var now = DateTimeOffset.UtcNow;
        var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
        var baseRegime = snap.Observations.First(o => o.Fact.Percent == 5.1).Actor.Regime;
        ClaudeObservation? Obs(double pct) => snap.Observations.LastOrDefault(o => o.Fact.Percent == pct);
        Require(Obs(14) is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } } o14 && o14.Actor.Regime == baseRegime,
            "S1 before switch lost regime.");
        Require(Obs(15) is null, "S1 between steps entered forecast.");
        Require(Obs(16) is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } } o16 && o16.Actor.Regime == baseRegime,
            "S1 after first two-step switch lost plan or regime.");
        Require(Obs(17) is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } } o17 && o17.Actor.Regime == baseRegime,
            "S1 after second two-step switch lost plan or regime.");
        var card = run.Envelope.Accounts.Single().Account;
        Require(card is { Plan: "claude_enterprise", RateLimitTier: "fixture_tier" } && card.Regime == baseRegime,
            "Forecast engine card lost enterprise plan or regime.");
    }

    public static async Task RightThenWrongStaysUnverifiedAsync()
    {
        // Case A (P2): cross-directory right (home) -> wrong (t3:fixture) while t3:fixture is wrong.
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.22, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 22, RemainingPercent: null },
                "Cross-directory right-then-wrong exposed wrong plan as active.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.All(o => o.Fact.Percent != 22),
                "Cross-directory right-then-wrong accepted S1 under wrong plan.");
            Require(snap.People.Single().Actor.Plan is null && run.Envelope.Accounts.Single().Account.Plan is null,
                "Cross-directory right-then-wrong switched forecast to wrong plan.");
        }

        // Case B: single-directory right -> wrong (both in home, prior plan exists).
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.23, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 23, RemainingPercent: null },
                "Single-directory right-then-wrong confirmed balance.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.All(o => o.Fact.Percent != 23)
                && snap.People.Single().Actor.Plan is null && run.Envelope.Accounts.Single().Account.Plan is null,
                "Single-directory right-then-wrong let wrong plan supersede prior-matching plan.");
        }

        // Case C: cross-directory wrong (home) -> right (t3:fixture) at same fetch must NOT replace across directories.
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.25, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 25, RemainingPercent: null },
                "Cross-directory replacement should not confirm balance when home still holds conflicting plan.");
            var now = DateTimeOffset.UtcNow;
            var (snap, _) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.All(o => o.Fact.Percent != 25) && snap.People.Single().Actor.Plan is null,
                "Cross-directory replacement should stay ambiguous in forecast.");
        }

        // Case D: brand-new account with NO prior plan (prev == null), single-directory right -> wrong while live file is wrong.
        {
            var root = Path.Combine(Path.GetTempPath(), "claude-plan-noprev", Guid.NewGuid().ToString("N"));
            var folder = Directory.CreateDirectory(Path.Combine(root, "instance")).FullName;
            var home = Directory.CreateDirectory(Path.Combine(root, "t3")).FullName;
            Directory.CreateDirectory(Path.Combine(home, "userdata"));
            Directory.CreateDirectory(Path.Combine(folder, "projects"));
            var actor = Guid.NewGuid().ToString();
            var org = Guid.NewGuid().ToString();
            var account = ClaudeQuotaSignalKeys.Digest(actor);
            await File.WriteAllTextAsync(Path.Combine(home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new { providerInstances = new { fixture = new { driver = "claudeAgent", config = new { homePath = folder } } } }));
            var store = new ClaudeCodeStore(Path.Combine(root, "data", "claude-code.db"));
            await store.InitializeAsync();
            var signals = new ClaudeQuotaSignalCollector(new ClaudeQuotaSignalStore(store.DatabasePath),
                new ClaudeQuotaSignalOptions { T3Homes = [home] });
            var fetched = DateTimeOffset.UtcNow.AddMinutes(-2);
            var resetAt = DateTimeOffset.UtcNow.AddHours(2);

            WriteFullConfigFile(Path.Combine(folder, ".claude.json"), actor, org, "claude_enterprise", "fixture_tier", fetched, fetched, 5.0, resetAt);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(Path.Combine(folder, ".claude.json"), actor, org, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(home, "fixture", DateTimeOffset.UtcNow, 0.27, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, account) is { CapacityState: "plan_unverified", UsedPercent: 27, RemainingPercent: null },
                "Brand-new account without prior plan exposed wrong plan as active.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.All(o => o.Fact.Percent != 27)
                && snap.People.Single().Actor.Plan is null && run.Envelope.Accounts.Single().Account.Plan is null,
                "Brand-new account without prior plan emitted wrong plan in forecast.");
        }
    }

    public static async Task ThreeStepFlipAsync()
    {
        // Case A (P3): A -> B -> A with identical fieldsJson (INSERT OR IGNORE drops 3rd write).
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);

            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.24, resetAt);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 24, RemainingPercent: null },
                "P3 S1 should stay plan_unverified.");
            var now = DateTimeOffset.UtcNow;
            var (snap1, run1) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap1.Observations.All(o => o.Fact.Percent != 24)
                && snap1.People.Single().Actor.Plan is null && run1.Envelope.Accounts.Single().Account.Plan is null,
                "P3 S1 misattributed enterprise account to claude_max or changed regime.");

            await Task.Delay(25);
            f.WriteSnapshot(f.Actor, f.Organization, DateTimeOffset.UtcNow, 26);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 26, RemainingPercent: null },
                "P3 S2 should stay plan_unverified.");
            var now2 = DateTimeOffset.UtcNow;
            var (snap2, run2) = await ReadForecastAsync(signals.Store, now2, now2, true);
            Require(snap2.Observations.All(o => o.Fact.Percent != 26)
                && snap2.People.Single().Actor.Plan is null && run2.Envelope.Accounts.Single().Account.Plan is null,
                "P3 S2 kept wrong claude_max plan in forecast.");
        }

        // Case B (P4): A(extra=false) -> B(extra=false) -> A(extra=true) with distinct ProfileKeys.
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched, extraUsage: false);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.11, resetAt);
            await signals.RunOnceAsync();
            await Task.Delay(25);

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched, extraUsage: false);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.12, resetAt);
            await signals.RunOnceAsync();
            await Task.Delay(25);

            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched, extraUsage: true);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.13, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", UsedPercent: 13, RemainingPercent: 87 },
                "P4 did not recover active state after 3rd distinct profile.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            var baseRegime = snap.Observations.First(o => o.Fact.Percent == 5.1).Actor.Regime;
            Require(snap.Observations.All(o => o.Fact.Percent != 11) && snap.Observations.All(o => o.Fact.Percent != 12),
                "P4 intermediate readings should stay conservatively excluded.");
            var obs13 = snap.Observations.SingleOrDefault(o => o.Fact.Percent == 13);
            Require(obs13 is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } }
                && obs13.Actor.Regime == baseRegime
                && run.Envelope.Accounts.Single().Account is { Plan: "claude_enterprise", RateLimitTier: "fixture_tier" } card
                && card.Regime == baseRegime,
                "P4 final S1 reading did not recover enterprise plan and original regime.");
        }
    }

    public static async Task TwoDirectoriesInvertedOrderAsync()
    {
        // Case A (P6): t3:fixture already has good profile at t0, then home writes max -> enterprise at same t0.
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteFullConfigFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization,
                "claude_enterprise", "fixture_tier", fetched, fetched, 8, resetAt);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.31, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 31, RemainingPercent: null },
                "P6 should keep capacity pool plan_unverified.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.All(o => o.Fact.Percent != 31)
                && snap.People.Single().Actor.Plan is null && run.Envelope.Accounts.Single().Account.Plan is null,
                "P6 misclassified healthy T3 S1 as claude_max or changed regime.");
        }

        // Case B (P7): two T3 instances on same account, cross-instance completion must not produce active in SamePlan.
        {
            var f = await Source.CreateAsync();
            var inst2Dir = Directory.CreateDirectory(Path.Combine(f.Root, "instance2")).FullName;
            await File.WriteAllTextAsync(Path.Combine(f.Home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new
                {
                    providerInstances = new
                    {
                        fixture = new { driver = "claudeAgent", config = new { homePath = f.Folder } },
                        inst2 = new { driver = "claudeAgent", config = new { homePath = inst2Dir } }
                    }
                }));
            var resetAt = f.At.AddHours(2);
            WriteFullConfigFile(Path.Combine(inst2Dir, ".claude.json"), f.Actor, f.Organization,
                "claude_enterprise", "fixture_tier", f.At.AddMinutes(-100), f.At.AddMinutes(-1), 5.0, resetAt);
            await f.Signals.RunOnceAsync();
            await Task.Delay(25);

            var fetched = DateTimeOffset.UtcNow;
            WriteFullConfigFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization,
                "claude_max", "other_tier", fetched, DateTimeOffset.UtcNow, 6.0, resetAt);
            await f.Signals.RunOnceAsync();
            await Task.Delay(25);
            WriteFullConfigFile(Path.Combine(inst2Dir, ".claude.json"), f.Actor, f.Organization,
                "claude_enterprise", "fixture_tier", fetched, DateTimeOffset.UtcNow, 6.2, resetAt);
            await f.Signals.RunOnceAsync();
            await Task.Delay(25);
            WriteFullConfigFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization,
                "claude_enterprise", "fixture_tier", fetched, DateTimeOffset.UtcNow, 6.5, resetAt);
            await f.Signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.35, resetAt);
            await f.Signals.RunOnceAsync();

            Require(await SessionPoolAsync(f.Signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 35, RemainingPercent: null },
                "P7 cross-instance replacement should stay plan_unverified instead of diverging from forecast.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(f.Signals.Store, now, now, true);
            Require(snap.People.Length == 0 && run.Envelope.Accounts.Count == 0,
                "P7 forecast should stay conservatively unlinked when instances disagree.");
        }

        // Case C (P5): two conflicting profiles ingested in the exact same pass (equal ingested_at).
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            var homeBackups = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(homeFile)!, "backups")).FullName;
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;

            WriteProfileFile(Path.Combine(homeBackups, ".claude.json.backup.1"), f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.30, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 30, RemainingPercent: null },
                "P5 equal ingested_at must remain plan_unverified.");
            var now = DateTimeOffset.UtcNow;
            var (snap, _) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.All(o => o.Fact.Percent != 30) && snap.People.Single().Actor.Plan is null,
                "P5 equal ingested_at must remain ambiguous in forecast.");
        }
    }

    public static async Task AccountSwitchAndReturnAsync()
    {
        // Case A (P8): switch A -> B -> half-written return to A -> complete return to A.
        {
            var f = await Source.CreateAsync();
            var signals = f.Signals;
            var resetA = f.At.AddHours(2);
            await signals.RunOnceAsync();
            var actorB = Guid.NewGuid().ToString();
            var orgB = Guid.NewGuid().ToString();
            var acctB = ClaudeQuotaSignalKeys.Digest(actorB);
            var resetB = f.At.AddHours(3);

            await Task.Delay(25);
            var tB = DateTimeOffset.UtcNow;
            WriteFullConfigFile(Path.Combine(f.Folder, ".claude.json"), actorB, orgB, "claude_max", "max_tier", tB, tB, 40, resetB);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, acctB) is { CapacityState: "active", UsedPercent: 40, RemainingPercent: 60 },
                "Account B did not become active.");
            Require(await ClaudeQuotaSignalStore.ReadCapacityAsync(signals, f.Account, default, TimeProvider.System) is ClaudeUnavailable { ReasonCode: "missing_account" },
                "Account A leaked while B was active.");

            await Task.Delay(25);
            var tBack = DateTimeOffset.UtcNow;
            WriteFullConfigFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization, "claude_max", "max_tier", tBack, tBack, 9, resetA);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            WriteProfileFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization, "claude_enterprise", "fixture_tier", tBack);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 9, RemainingPercent: null },
                "Return step 2 vouched for reading taken before completion.");

            await Task.Delay(25);
            var tAfter = DateTimeOffset.UtcNow;
            WriteFullConfigFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization, "claude_enterprise", "fixture_tier", tBack, tAfter, 10, resetA);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", UsedPercent: 10, RemainingPercent: 90 },
                "Return to A did not recover active balance after new reading.");
            Require(await ClaudeQuotaSignalStore.ReadCapacityAsync(signals, acctB, default, TimeProvider.System) is ClaudeUnavailable { ReasonCode: "missing_account" },
                "Account B leaked after returning to A.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            Require(snap.Observations.LastOrDefault(o => o.Fact.Percent == 10)?.Actor is { Plan: "claude_enterprise", Tier: "fixture_tier" }
                && run.Envelope.Accounts.Single().Account is { Plan: "claude_enterprise", RateLimitTier: "fixture_tier" },
                "Forecast did not recover enterprise plan after return to A.");
        }

        // Case B (P1): real plan upgrade with a newer profileFetchedAt.
        {
            var f = await Source.CreateAsync();
            var signals = f.Signals;
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);

            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.20, resetAt);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", UsedPercent: 20, RemainingPercent: 80 },
                "P1 pre-upgrade S1 was not active.");

            await Task.Delay(25);
            WriteProfileFile(Path.Combine(f.Folder, ".claude.json"), f.Actor, f.Organization, "claude_max", "max_tier", DateTimeOffset.UtcNow);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "plan_unverified", UsedPercent: 20, RemainingPercent: null },
                "P1 old S1 should become plan_unverified after real plan change.");

            await Task.Delay(25);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.25, resetAt);
            await signals.RunOnceAsync();
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", UsedPercent: 25, RemainingPercent: 75 },
                "P1 post-upgrade S1 did not become active.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            var baseRegime = snap.Observations.First(o => o.Fact.Percent == 5.1).Actor.Regime;
            var o20 = snap.Observations.Single(o => o.Fact.Percent == 20);
            var o25 = snap.Observations.Single(o => o.Fact.Percent == 25);
            Require(o20.Actor is { Plan: "claude_enterprise", Tier: "fixture_tier" } && o20.Actor.Regime == baseRegime
                && o25.Actor is { Plan: "claude_max", Tier: "max_tier" } && o25.Actor.Regime != baseRegime
                && run.Envelope.Accounts.Single().Account is { Plan: "claude_max", RateLimitTier: "max_tier" } card
                && card.Regime == o25.Actor.Regime,
                "P1 real plan upgrade did not split regime cleanly.");
        }
    }

    public static async Task ReplayIncrementalAndSameBatchResolveAsync()
    {
        // Case A (P10): Live=false replay cutoff (K before p2, K after p2, and K between p2.ingested_at and d2.recorded_at).
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);

            await Task.Delay(25);
            var fetched = DateTimeOffset.UtcNow;
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            var tE1 = DateTimeOffset.UtcNow;
            AppendS1Event(f.Home, "fixture", tE1, 0.18, resetAt);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            var kBeforeP2 = DateTimeOffset.UtcNow;

            await Task.Delay(25);
            WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetched);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            var tE2 = DateTimeOffset.UtcNow;
            AppendS1Event(f.Home, "fixture", tE2, 0.19, resetAt);
            await signals.RunOnceAsync();
            await Task.Delay(25);
            var kAfterP2 = DateTimeOffset.UtcNow;

            var (snapEarly, _) = await ReadForecastAsync(signals.Store, tE1, kBeforeP2, false);
            var baseRegime = snapEarly.Observations.First(o => o.Fact.Percent == 5.1).Actor.Regime;
            var early18 = snapEarly.Observations.SingleOrDefault(o => o.Fact.Percent == 18);
            Require(early18 is { Fact.Source: "S1", Actor: { Plan: "claude_max", Tier: "other_tier" } } && early18.Actor.Regime != baseRegime,
                "P10 replay at K < p2 leaked future profile.");

            var (snapMid, _) = await ReadForecastAsync(signals.Store, tE1, kAfterP2, false);
            Require(snapMid.Observations.All(o => o.Fact.Percent != 18) && snapMid.People.Single().Actor.Plan is null,
                "P10 replay at T=E1, K>p2 prematurely confirmed E1.");

            var (snapLate, _) = await ReadForecastAsync(signals.Store, tE2, kAfterP2, false);
            var late19 = snapLate.Observations.SingleOrDefault(o => o.Fact.Percent == 19);
            Require(late19 is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } } && late19.Actor.Regime == baseRegime,
                "P10 replay at T=E2, K>p2 did not recover enterprise plan and original regime.");

            // Check K between p2.ingested_at and d2.recorded_at has zero future leakage and preserves monotonic Visible.
            await Task.Delay(25);
            var fetchedGap = DateTimeOffset.UtcNow;
            var ids = new ClaudeQuotaIdentities();
            var p1Gap = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                oauthAccount = new
                {
                    accountUuid = f.Actor, organizationUuid = f.Organization,
                    organizationType = "claude_max", organizationRateLimitTier = "other_tier",
                    profileFetchedAt = fetchedGap.ToUnixTimeMilliseconds()
                }
            })), ids)!;
            var p2Gap = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                oauthAccount = new
                {
                    accountUuid = f.Actor, organizationUuid = f.Organization,
                    organizationType = "claude_enterprise", organizationRateLimitTier = "fixture_tier",
                    profileFetchedAt = fetchedGap.ToUnixTimeMilliseconds()
                }
            })), ids)!;
            await signals.Store.InsertAsync([ClaudeQuotaSignalRecords.FromProfile(p1Gap, "home", DateTimeOffset.UtcNow)!]);
            await signals.RunOnceAsync();
            await Task.Delay(30);
            var t2Ingested = DateTimeOffset.UtcNow;
            await signals.Store.InsertAsync([ClaudeQuotaSignalRecords.FromProfile(p2Gap, "home", t2Ingested)!]);
            await Task.Delay(30);
            var tMid = DateTimeOffset.UtcNow;
            AppendS1Event(f.Home, "fixture", tMid, 0.20, resetAt);
            var kBeforeDecision = DateTimeOffset.UtcNow;
            await Task.Delay(30);
            await signals.RunOnceAsync();
            await Task.Delay(15);
            var kAfterDecision = DateTimeOffset.UtcNow;

            var (snapUndecided, _) = await ReadForecastAsync(signals.Store, tMid, kBeforeDecision, false);
            Require(snapUndecided.People.Single().Actor.Plan == "claude_max"
                && snapUndecided.Observations.All(o => o.Fact.Percent != 20),
                "Undecided p2 leaked into replay when K < d2.recorded_at.");
            var (snapDecided, _) = await ReadForecastAsync(signals.Store, tMid, kAfterDecision, false);
            var obs20 = snapDecided.Observations.SingleOrDefault(o => o.Fact.Percent == 20);
            Require(obs20 is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } }
                && obs20.Actor.Regime == baseRegime && obs20.Visible >= kBeforeDecision,
                "Replay at T between p2.ingested_at and d2.recorded_at failed to match SamePlan or broke Visible monotonicity.");
            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", UsedPercent: 20, RemainingPercent: 80 },
                "SamePlan disagreed with forecast for reading between p2.ingested_at and d2.recorded_at.");
        }

        // Case B (P11): RecordedUsage incremental (ClaudePageBook) vs full ReadUsageAsync strict parity.
        {
            var f = await Source.CreateAsync();
            var (signals, homeFile) = WithHome(f);
            var book = new ClaudePageBook(f.Store.DatabasePath, logins: () => signals.Store.ForecastBindings);
            try
            {
                await f.ApplyAsync(17);
                await signals.RunOnceAsync();
                var resetAt = f.At.AddHours(2);

                async Task<ClaudeQuotaSignalStore.UsageEvidence> CheckParityAsync(string stage)
                {
                    await Task.Delay(25);
                    var now = DateTimeOffset.UtcNow;
                    using var lease = await book.OpenAsync(now, null, default);
                    var kept = lease?.Usage?.At(now);
                    var full = await signals.Store.ReadUsageAsync(signals.Store.ForecastBindings!, now, default);
                    Require(kept is not null && JsonSerializer.Serialize(kept) == JsonSerializer.Serialize(full),
                        $"P11 RecordedUsage incremental diverged from full ReadUsageAsync at {stage}.");
                    return full;
                }

                await CheckParityAsync("initial");
                var fetchedRecent = DateTimeOffset.UtcNow;
                WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetchedRecent);
                await signals.RunOnceAsync();
                await Task.Delay(25);
                AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.21, resetAt);
                await signals.RunOnceAsync();
                await CheckParityAsync("recent_after_p1_and_E1");

                WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetchedRecent);
                await signals.RunOnceAsync();
                await CheckParityAsync("recent_after_p2_before_E2");

                await Task.Delay(25);
                AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.22, resetAt);
                await signals.RunOnceAsync();
                var recentRecovered = await CheckParityAsync("recent_after_p2_and_E2");
                Require(recentRecovered.Observations.Any(o => o.Fact.Percent == 22 && o.Actor.Plan == "claude_enterprise"),
                    "P11 did not recover E2 under enterprise plan.");

                var fetchedOld = DateTimeOffset.UtcNow.AddHours(-30);
                WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_max", "other_tier", fetchedOld);
                await signals.RunOnceAsync();
                await CheckParityAsync("old_after_p1");

                await Task.Delay(25);
                WriteProfileFile(homeFile, f.Actor, f.Organization, "claude_enterprise", "fixture_tier", fetchedOld);
                await signals.RunOnceAsync();
                await Task.Delay(25);
                AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.23, resetAt);
                await signals.RunOnceAsync();
                await CheckParityAsync("old_after_p2_and_E3");
            }
            finally
            {
                await book.CloseAsync();
            }
        }

        // Case C (P12): delayed ResolveAsync assigns identical d.recorded_at to both p1 and p2 while o1.ingested_at < o2.ingested_at.
        {
            var f = await Source.CreateAsync();
            var signals = f.Signals;
            await signals.RunOnceAsync();
            var resetAt = f.At.AddHours(2);
            var fetched = DateTimeOffset.UtcNow;
            var ids = new ClaudeQuotaIdentities();
            var snap1 = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                oauthAccount = new
                {
                    accountUuid = f.Actor, organizationUuid = f.Organization,
                    organizationType = "claude_max", organizationRateLimitTier = "other_tier",
                    profileFetchedAt = fetched.ToUnixTimeMilliseconds()
                }
            })), ids)!;
            var snap2 = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                oauthAccount = new
                {
                    accountUuid = f.Actor, organizationUuid = f.Organization,
                    organizationType = "claude_enterprise", organizationRateLimitTier = "fixture_tier",
                    profileFetchedAt = fetched.ToUnixTimeMilliseconds()
                }
            })), ids)!;

            var t1 = DateTimeOffset.UtcNow;
            await signals.Store.InsertAsync([ClaudeQuotaSignalRecords.FromProfile(snap1, "home", t1)!]);
            await Task.Delay(40);
            var t2 = DateTimeOffset.UtcNow;
            await signals.Store.InsertAsync([ClaudeQuotaSignalRecords.FromProfile(snap2, "home", t2)!]);
            await Task.Delay(40);
            await signals.RunOnceAsync();
            await Task.Delay(40);
            AppendS1Event(f.Home, "fixture", DateTimeOffset.UtcNow, 0.44, resetAt);
            await signals.RunOnceAsync();

            Require(await SessionPoolAsync(signals, f.Account) is { CapacityState: "active", Source: ClaudeQuotaSources.T3ProviderLog, UsedPercent: 44, RemainingPercent: 56 },
                "P12 capacity pool did not recover active state.");
            var now = DateTimeOffset.UtcNow;
            var (snap, run) = await ReadForecastAsync(signals.Store, now, now, true);
            var baseRegime = snap.Observations.First(o => o.Fact.Percent == 5.1).Actor.Regime;
            var obs44 = snap.Observations.SingleOrDefault(o => o.Fact.Percent == 44);
            Require(obs44 is { Fact.Source: "S1", Actor: { Plan: "claude_enterprise", Tier: "fixture_tier" } }
                && obs44.Actor.Regime == baseRegime
                && snap.People.Single().Actor is { Plan: "claude_enterprise", Tier: "fixture_tier" } p
                && p.Regime == baseRegime
                && run.Envelope.Accounts.Single().Account is { Plan: "claude_enterprise", RateLimitTier: "fixture_tier" } card
                && card.Regime == baseRegime,
                "P12 same-batch ResolveAsync split forecast from capacity pool.");
        }
    }
}
