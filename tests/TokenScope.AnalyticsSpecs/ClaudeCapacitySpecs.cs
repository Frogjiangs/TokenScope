using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using static ClaudeForecastNativeSpecs;

public static class ClaudeCapacitySpecs
{
    private sealed class Clock(DateTimeOffset at) : TimeProvider
    {
        public DateTimeOffset At { get; set; } = at;
        public override DateTimeOffset GetUtcNow() => At;
    }

    // Isolated, synthetic SDK/config/ledger sources. No host or dashboard is needed.
    public static async Task ObjectiveAsync()
    {
        // Additional ledger rows must be seen even when the producer serializes
        // spaces after a separator. Only the real root determines ownership.
        const string owner = """{"type": "session-owner", "accountUuid": "11111111-1111-4111-8111-111111111111", "sessionId":"x"}""";
        const string call = """{"message": {"id":"test","model":"claude-opus-5-5","usage":{"input_tokens":1,"output_tokens":413136}}, "type" : "assistant", "sessionId":"x", "timestamp":"2026-12-12T00:00:00Z"}""";
        Require(ClaudeCodeTranscriptParser.Parse(owner, "") is { Kind: ClaudeTranscriptKind.SessionOwner, SessionId:"x" }
            && ClaudeCodeTranscriptParser.Parse(call, "") is { Kind: ClaudeTranscriptKind.Usage, InputTokens:1, OutputTokens:413136 }
            && ClaudeCodeTranscriptParser.Parse("""{"record":{"type": "assistant"},"type": "file-history-snapshot"}""", "") is null,
            "A JSON formatting difference hid a response or a nested type produced false usage.");
        var f = await Source.CreateAsync();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string Wire(object item) => JsonSerializer.Serialize(item, json);
        Task<object> Read(string scope) => ClaudeQuotaSignalStore.ReadCapacityAsync(f.Signals, scope, default, clock);
        Require(await Read(f.Account) is ClaudeUnavailable, "An uninitialized collector served capacity.");
        await f.Signals.RunOnceAsync();
        var before = (ClaudeCapacityCard)await Read(f.Account);
        var session = before.Pools.Single(x => x.LimitScope == "five_hour");
        Require(session is { FullPercent: 100, UsedPercent: 5.1, RemainingPercent: 94.9, CapacityState: "active" }
            && before.Pools.Count == 3 && before.Pools.Where(p => p != session)
                .All(p => p is { CapacityState: "inactive", RemainingPercent: null, Percent: 0 }),
            "The active session, zero or inactive pool was lost.");
        Require(!Wire(before).Contains(f.Account) && !Wire(before).Contains(f.Actor)
            && !Wire(before).Contains(f.Organization) && !Wire(before).Contains("quality")
            && before.MethodVersion == "claude.capacity.v1"
            && before.RecordedThrough == before.GeneratedAt, "Capacity disclosed a private identity or forecast.");
        Require(Wire(((ClaudeCapacityAccounts)await Read("all")).Accounts.Single()) == Wire(before)
            && Wire(await Read(f.Account[..16])) == Wire(before)
            && Wire(await Read("school")) == Wire(before)
            && await Read("unknown-alias") is ClaudeUnavailable,
            "The all/account split or unified B4 identity selection failed.");
        await f.Store.SetSettingAsync(ClaudeCodeAnalyticsService.DesktopAccountLabelsKey,
            JsonSerializer.Serialize(new Dictionary<string, string> { [f.Account] = "机构" }));
        await f.ApplyAsync(11);
        await f.ApplyAsync(900000);
        await f.Analytics.SetBudgetsAsync(75, 88, accountKey: f.Account);
        await f.Analytics.RecordFiveHourCalibrationAsync(93.2, f.At, accountKey: f.Account);
        await f.Analytics.RecordFiveHourCalibrationAsync(54, f.At.AddDays(-4), accountKey: f.Account);
        await f.Signals.RunOnceAsync();
        Require(Wire(await Read("school")) == Wire(before),
            "A change to the local ledger, budget or manual observations changed plan capacity.");
        var overview = await f.Analytics.GetOverviewAsync(clock.At, accountScope: f.Account);
        var row = overview.AccountModels.Single();
        Require(overview.Rolling48HoursExact?.Totals?.InputTokens == 900000
            && overview.Rolling24HoursExact?.Totals?.InputTokens == 900000
            && overview.Rolling1HoursExact?.Totals?.InputTokens == 900000
            && overview.Budgets == new ClaudeBudgets(75, 88) && overview.FiveHour.ReadingPercent == 93.2
            && overview.Limits.ManualReadings.Count == 2 && overview.FiveHour.CapacitySource == "budget"
            && overview.FiveHour.LimitHitAt is null && overview.Limits.FiveHourCapacityUsd is null
            && row.IdentityMap == before.Account && Wire(row.Quota!.Pools) == Wire(before.Pools),
            "Ledger, rates, reading or budget was lost, or the overview used a different pool.");
        foreach (var obsolete in new[] { "minutesToLimit", "projectedTokens", "projectedCostUsd",
            "projectedUsedPercent", "remainingTokens", "capacityTokens", "lastsUntilWindowEnd" })
            Require(!Wire(overview).Contains(obsolete), "Legacy projection in overview: " + obsolete);

        var shared = session with { LimitScope = "weekly_all", WindowKey = "weekly_all", Percent = 0 };
        var special = session with { LimitScope = "weekly_scoped", ScopeModel = "Synthetic", Percent = 100 };
        ClaudeNativePool Check(ClaudeNativePool pool) => ClaudeCapacityResponse.Measure(pool, before.Account, clock.At);
        Require(Check(shared) is { FullPercent: 100, RemainingPercent: 100 }
            && Check(special) is { FullPercent: 100, RemainingPercent: 0 }
            && Check(session with { Percent = null }) is { FullPercent: 100, RemainingPercent: null }
            && Check(session with { ResetsAt = null }).RemainingPercent is null
            && Check(session with { PlanConfirmed = false }).RemainingPercent is null
            && Check(session with { Percent = 36, WindowStatus = "rejected" }).RemainingPercent is null,
            "Zero, missing, plan-change or contradictory evidence became invented capacity.");
        // A successful provider reset can report an active, unused window before
        // the first charge starts its clock. A missing window alone proves nothing.
        var unused = session with { WindowKey = "limit:session", IsActive = true, Percent = 0, ResetsAt = null,
            Source = ClaudeQuotaSources.ClaudeConfigCache, WindowStatus = "normal", Rejected = false };
        var freshZero = Check(unused);
        Require(freshZero is { RemainingPercent: 100, ResetsAt: null, FullPercent: 100 },
            "A fresh, verified zero with no scheduled reset was hidden.");
        Require(ClaudeSchemeBService.Expires(ClaudeSchemeBService.ProjectPool("scope", freshZero, false))
            == unused.ObservedAt.AddMinutes(15), "An untimed reset must still age out.");
        foreach (var bad in new[] { unused with { IsActive = false }, unused with { IsActive = null },
            unused with { Percent = null }, unused with { Percent = 1 }, unused with { Rejected = true },
            unused with { ObservedAt = clock.At.AddSeconds(61) }, unused with { PlanConfirmed = false },
            unused with { ObservedAt = clock.At.AddMinutes(-15) }, unused with { CapacityState = "conflict" },
            unused with { Source = ClaudeQuotaSources.T3ProviderLog }, unused with { LimitScope = "weekly_scoped" } })
            Require(Check(bad).RemainingPercent is null, "An unconfirmed or stale reset became available.");
        clock.At = f.At.AddMinutes(16);
        Require(((ClaudeCapacityCard)await Read(f.Account)).Pools.Single(p => p.LimitScope == "five_hour")
            is { CapacityState: "stale", Percent: 5.1, RemainingPercent: null, LastObservedRemainingPercent: 94.9 },
            "A stale reading was lost or looked current.");
        clock.At = session.ResetsAt!.Value;
        Require(((ClaudeCapacityCard)await Read(f.Account)).Pools.Single(p => p.LimitScope == "five_hour")
            is { CapacityState: "reset_pending", FullPercent: null, RemainingPercent: null },
            "A previous cycle survived its reset.");

        foreach (var rejected in new[] { session with { PlanConfirmed = false },
            session with { Percent = 10, Rejected = true }, session with { ResetsAt = session.ObservedAt.AddHours(6) } })
        {
            var atReset = rejected.ResetsAt!.Value;
            var measured = ClaudeCapacityResponse.Measure(rejected, before.Account, atReset);
            var old = ClaudeSchemeBService.ProjectPool("scope", measured, false);
            Require(OverviewHeroEstimates.LatestClaudeObservation([old], atReset, null) is null,
                "A plan change, rejection or invalid clock became historical evidence after reset.");
        }

        clock.At = DateTimeOffset.UtcNow;
        f.WriteProfileOnly(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        await f.Signals.RunOnceAsync();
        Require(await Read(f.Account) is ClaudeUnavailable && await Read("school") is ClaudeUnavailable,
            "An old login or alias survived a profile switch.");
        f.WriteSnapshot(f.Actor, f.Organization, f.At.AddMinutes(5), 0);
        await f.Signals.RunOnceAsync();
        Require(((ClaudeCapacityCard)await Read(f.Account)).Pools.Single(p => p.LimitScope == "five_hour")
            is { Percent: 0, RemainingPercent: 100 }, "The verified new reading did not recover.");

        var second = Guid.NewGuid().ToString();
        var secondOrg = Guid.NewGuid().ToString();
        var secondKey = ClaudeQuotaSignalKeys.Digest(second);
        var folder = Path.Combine(f.Root, "second");
        Directory.CreateDirectory(Path.Combine(folder, "backups"));
        f.WriteSnapshot(second, secondOrg, f.At.AddHours(-2), 0, true, folder);
        f.WriteSnapshot(second, secondOrg, f.At, 100, false, folder);
        await File.WriteAllTextAsync(Path.Combine(f.Home, "userdata", "settings.json"),
            JsonSerializer.Serialize(new { providerInstances = new {
                fixture = new { driver = "claudeAgent", config = new { homePath = f.Folder } },
                alternate = new { driver = "claudeAgent", config = new { homePath = folder } }
            }}));
        await f.Signals.RunOnceAsync();
        var both = (ClaudeCapacityAccounts)await Read("all");
        var other = (ClaudeCapacityCard)await Read(secondKey);
        Require(both.Accounts.Count == 2 && other.Account.OrgKey == ClaudeQuotaSignalKeys.Hash(secondOrg)
            && both.Accounts.Single(x => x.Account == other.Account).Pools.Single(x => x.LimitScope == "five_hour")
                is { UsedPercent: 100, RemainingPercent: 0 }
            && both.Accounts.Single(x => x.Account == before.Account).Pools.Single(x => x.LimitScope == "five_hour")
                is { UsedPercent: 0, RemainingPercent: 100 },
            "Two accounts sharing the same reset contaminated each other.");
        await f.Store.SetSettingAsync(ClaudeCodeAnalyticsService.DesktopAccountLabelsKey,
            JsonSerializer.Serialize(new Dictionary<string, string> { [f.Account] = "school", [secondKey] = "机构" }));
        Require(await Read("school") is ClaudeUnavailable, "An ambiguous alias chose a previous account.");
        var config = Path.Combine(folder, ".claude.json");
        var previous = await File.ReadAllTextAsync(config);
        await File.WriteAllTextAsync(config, previous.Replace("fixture_tier", "different_plan_tier"));
        await f.Signals.RunOnceAsync();
        var changed = (ClaudeCapacityCard)await Read(secondKey);
        Require(changed.Pools.All(x => x.RemainingPercent is null)
            && changed.Account.Tier == "different_plan_tier", "An old reading survived a plan change.");
        foreach (var table in new[] { "claude_quota_forecast_journal", "claude_quota_forecast_scores",
            "claude_quota_calibration_events" })
            if (await f.CountAsync($"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{table}'") != 0)
                Require(await f.CountAsync($"SELECT COUNT(*) FROM {table}") == 0, "Live read wrote to " + table);
    }
}
