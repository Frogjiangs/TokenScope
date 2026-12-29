using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Forecast;

public static partial class UnifiedForecastHostSpecs
{
    /// <summary>A whole percent from T3 after a finer snapshot of the same limit: the page keeps the finer number, and the
    /// background fit, which has both readings as they came, must not take the two for a contradiction.</summary>
    internal static async Task FinerReadingIsNoConflictAsync()
    {
        await using var world = await HostWorld.CreateClaudeFixtureAsync(0);
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
        async Task Shows(string stage, double left)
        {
            var (doc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (doc)
            {
                var pool = FindPool(doc.RootElement.GetProperty("pools"), "claude.personal.5h");
                var (raw, models) = (pool.GetProperty("remainingPercent").GetRawText(), pool.GetProperty("models").GetArrayLength());
                if (raw != left.ToString(System.Globalization.CultureInfo.InvariantCulture) || models == 0)
                    throw new InvalidOperationException($"{stage}: {raw} % left with {models} models instead of {left} % with models");
            }
        }

        await world.RefreshAsync("claude");
        await Shows("the first reading", 80);
        world.ArchivePersonalClaudeJson("backup.prev");
        world.WritePersonalClaudeSnapshotAndTouch(world.Now.AddMinutes(-4), world.PersonalOrg, world.ClaudeProfileFetchedAt,
            true, true, 20.3, world.ClaudeReset5h, true, true, 10, world.ClaudeReset7d, true, true, 12, world.ClaudeReset7d);
        await world.ClaudeSignals!.RunOnceAsync();
        await world.RefreshAsync("claude");
        await Shows("the finer snapshot", 79.7);

        var folder = Directory.CreateDirectory(Path.Combine(world.Sources.T3Home, "userdata", "logs", "provider")).FullName;
        var written = ClaudeQuotaSignalKeys.Format(world.Now.AddMinutes(-2));
        var resets = world.ClaudeReset5h.ToUnixTimeSeconds();
        File.WriteAllText(Path.Combine(folder, "events.thread-1.log"),
            $"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"protocol\":\"claude-agent-sdk.query\",\"kind\":\"protocol\","
            + "\"providerSessionId\":\"provider-session:provider-instance:claude-personal:thread:t%3Ax:cl-personal-sess\","
            + "\"event\":{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{\"type\":\"rate_limit_event\","
            + $"\"rate_limit_info\":{{\"status\":\"allowed\",\"resetsAt\":{resets},\"rateLimitType\":\"five_hour\","
            + $"\"unifiedWindows\":{{\"five_hour\":{{\"utilization\":0.20,\"resetsAt\":{resets},\"status\":\"allowed\"}}}}}},"
            + $"\"uuid\":\"event-1\",\"session_id\":\"cl-personal-sess\",\"written_at\":\"{written}\"}}}}}}\n");
        await world.ClaudeSignals.RunOnceAsync();
        var shown = world.ClaudeSignals.Store.CapturePools().Accounts.SelectMany(a => a.Pools)
            .Single(p => p.LimitScope == ClaudeQuotaScopes.FiveHour && p.ResetsAt == world.ClaudeReset5h);
        if (shown is not { Percent: 20.3, ReadPercent: 20 } || shown.ObservedAt != world.Now.AddMinutes(-2))
            throw new InvalidOperationException($"The event of 20 % is shown as {shown.Percent}, read as {shown.ReadPercent}, at {shown.ObservedAt:O}");
        await Shows("the whole percent before the fit", 79.7);
        await world.RefreshAsync("claude");
        await Shows("the whole percent after the fit", 79.7);

        // A true conflict at the same instant still withdraws both percent and models.
        File.AppendAllText(Path.Combine(folder, "events.thread-1.log"),
            $"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"protocol\":\"claude-agent-sdk.query\",\"kind\":\"protocol\","
            + "\"providerSessionId\":\"provider-session:provider-instance:claude-personal:thread:t%3Ax:cl-personal-sess\","
            + "\"event\":{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{\"type\":\"rate_limit_event\","
            + $"\"rate_limit_info\":{{\"status\":\"allowed\",\"resetsAt\":{resets},\"rateLimitType\":\"five_hour\","
            + $"\"unifiedWindows\":{{\"five_hour\":{{\"utilization\":0.25,\"resetsAt\":{resets},\"status\":\"allowed\"}}}}}},"
            + $"\"uuid\":\"event-conflict\",\"session_id\":\"cl-personal-sess\",\"written_at\":\"{written}\"}}}}}}\n");
        await world.ClaudeSignals.RunOnceAsync();
        await world.RefreshAsync("claude");
        var (conflictDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
        using (conflictDoc)
        {
            var pool = FindPool(conflictDoc.RootElement.GetProperty("pools"), "claude.personal.5h");
            var remKind = pool.GetProperty("remainingPercent").ValueKind;
            var reason = pool.GetProperty("unavailableReason").GetString();
            var models = pool.GetProperty("models").GetArrayLength();
            if (remKind != System.Text.Json.JsonValueKind.Null || reason != UnifiedForecastWireContract.ReasonUnmatched || models != 0)
                throw new InvalidOperationException($"true conflict was not withdrawn: rem={remKind}, reason={reason}, models={models}");
        }
    }
}
