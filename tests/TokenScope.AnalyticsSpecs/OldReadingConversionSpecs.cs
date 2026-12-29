using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Forecast.Adapters;
using TokenScope.Core.Hosting;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

// What the cards show in Tokens belongs to one reading of a limit. It stays with that reading while its round goes on,
// however old it gets, for each of the three providers.
public static partial class UnifiedForecastHostSpecs
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed partial class HostWorld
    {
        // One account of each provider, read for the last time two minutes before `at` (Google six).
        public static async Task<HostWorld> CreateDailyAsync(DateTimeOffset at)
        {
            var world = new HostWorld(at);
            await world.Repository.InitializeAsync();
            await world.SeedOpenAiWeekAsync();
            await world.SeedClaudePersonalAndSchoolAsync();
            // Two models that were always used in the same proportion cannot be told apart.
            await world.ChangeClaudeAsync($"UPDATE cc_messages SET model = '{ClaudeModelPricing.CurrentOpus}' WHERE model LIKE '%fable%'");
            await world.SeedGoogleT3DatabaseAndSettingsAsync();
            // The Tokens of Google are of one instance alone.
            var userdata = Path.Combine(world.Sources.T3Home, "userdata", "settings.json");
            await File.WriteAllTextAsync(userdata, (await File.ReadAllTextAsync(userdata)).Replace("\"ag-beta\":{\"driver\":\"antigravity\"", "\"ag-beta\":{\"driver\":\"codex\""));
            File.Delete(Path.Combine(world.Sources.T3Home, "caches", "ag-beta.json"));
            await world.Host.StartAsync();
            world.ConfigureAuthorizedClient();
            await world.StopBackgroundAgWorkerAsync(keepOverviewGoogleReader: true);
            for (int k = 0; k <= 4; k++)
                world.PollGoogle(at.AddMinutes(-30 + k * 6),
                [
                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", GoogleQuotaAdapter.FiveHourWindowSeconds), k * 10.0, at.AddHours(4)),
                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, at.AddDays(6))
                ]);
            await world.T3Analytics.RefreshOverviewTurnsAsync(world.Host._snapshotRevisions, default);
            return world;
        }

        public void PollGoogle(DateTimeOffset? at, AgCacheWindow[] windows, params string[] reasons) => AgStore.Apply(new AgCachePoll(
            [new AgCacheSource(AntigravityObservationStore.SourceSlot(Sources.T3Home), null, [new AgCacheInstance("ag-alpha", at, windows, reasons)])], []), default);

        // The other source of the same limit. It names no account.
        public Task ReadRolloutAsync(DateTimeOffset at, double used) => Repository.InsertQuotaSampleAsync(
            EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexLocalJsonl, "primary", Now.AddDays(5), at), "codex", null, at,
            new QuotaWindow("primary", used, 10080, Now.AddDays(5), "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexLocalJsonl, FetchedAt = at });

        public async Task ChangeClaudeAsync(string sql)
        {
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _claudeStore!.DatabasePath, Pooling = false }.ToString());
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        // A week of one account that only this limit applies to: nine readings from 0% to 32%, each after a call.
        private async Task SeedOpenAiWeekAsync()
        {
            const string session = "oa-week";
            var account = CodexRateLimitObservationExtractor.AccountScopeHash("openai-week-owner");
            DateTimeOffset start = Now.AddMinutes(-50), reset = Now.AddDays(5), at = start;
            await Repository.UpsertSessionAsync(new SessionSnapshot { SessionId = session, Provider = "codex", SourcePath = Path.Combine(Sources.CodexSessionsRoot, session + ".jsonl"),
                StartedAt = start, LastEventAt = Now.AddMinutes(-2), Coverage = "full_history" });
            await Repository.RecordCodexServiceTiersAsync(session, 0, 1, [new CodexServiceTierEvent(session, start, "standard", CodexRateLedger.Astra63)]);
            var each = new TokenUsage(28_500_000, 25_000_000, 1_000_000, 1_500_000, 500_000, 30_000_000);
            for (int step = 0; step <= 8; step++)
            {
                at = start.AddMinutes(step * 6);
                if (step > 0)
                {
                    var total = new TokenUsage(each.InputTokens * step, each.CachedInputTokens * step, each.CacheWriteInputTokens * step, each.OutputTokens * step,
                        each.ReasoningOutputTokens * step, each.ReportedTotalTokens * step);
                    await Repository.InsertTokenSampleAsync(new TokenSample($"oa-week-{step}", "codex", session, at, total, each, false, ProvenanceGrade.LocalExact)
                    {
                        LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", session, step), TokenOrdinal = step,
                        SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, total, each, null)
                    });
                }
                await ReadOpenAiAsync(account, at, step * 4, reset, session);
            }
        }

        private async Task ReadOpenAiAsync(string account, DateTimeOffset at, double used, DateTimeOffset reset, string session)
        {
            var key = Hash32($"oa-week-{account}-{at:O}");
            await Repository.InsertCodexRateLimitObservationsAsync([new CodexRateLimitObservation
            {
                SourceEventKey = key, EquivalenceKey = key, Source = CodexRateLimitObservationSources.CodexAppServer, ThreadId = session, OriginThreadId = session,
                CollectionItem = "rateLimitsByLimitId.codex", LimitId = "codex", PlanType = "pro", ObservedAt = at, ObservedAtRaw = at.UtcDateTime.ToString("O"),
                FetchedAt = at, IngestedAt = at, PrimaryUsedPercent = used, PrimaryWindowMinutes = 10080, PrimaryResetsAtUnix = reset.ToUnixTimeSeconds()
            }]);
            await Repository.InsertCodexRateLimitAccountLinksAsync([CodexRateLimitObservationExtractor.CreateAccountLink("observation", key, null, account,
                CodexRateLimitAccountEvidence.AppServerAccountHash, null, at, at)]);
            await Repository.InsertQuotaSampleAsync(EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset, at), "codex", null, at,
                new QuotaWindow("primary", used, 10080, reset, "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2, FetchedAt = at });
        }

        // The same steps as GET hero-estimates, at any moment.
        private (QuotaForecastV2 Snapshot, OpenAiPerModelCalibration? Fit)? _seed;
        private QuotaForecastV2Service? _service;
        public async Task<JsonElement> AskAsync(DateTimeOffset at, Func<QuotaWindowStatus, QuotaWindowStatus>? change = null)
        {
            var lead = await Repository.ReadOverviewLeadAsync(at, default);
            if (lead is not null && change is not null) lead = change(lead);
            var matched = _seed is null || lead is null || lead.ObservedAt > at ? null : LocalDashboardHost.MatchCapacityPreview(_seed.Value.Snapshot, lead, at);
            var hero = await OverviewHeroEstimates.BuildAsync(at, matched, _seed?.Snapshot.Window, _seed?.Snapshot.Capacity, lead,
                Repository.DatabaseDirectory, _claudeStore, _claudeCollector!.GetStatus(), _claudeSignals, AgStore, Host._snapshotRevisions,
                T3Analytics.OverviewTurns, default, agSteps: T3Analytics.AntigravityLedger.Steps, openAiFit: _seed?.Fit, googleThrough: T3Analytics.GoogleCallsThrough);
            // The background works it out once a minute, and whenever this found nothing.
            _seed = await (_service ??= new(Repository)).GetSnapshotWithHeroAsync(at, default);
            return JsonSerializer.SerializeToElement(hero, Web);
        }

        // What another start of the program has: the saved figures at most, and no forecast yet.
        public void ForgetForecast(bool saved = false)
        {
            _seed = null;
            var kept = (System.Collections.IDictionary)typeof(OverviewHeroEstimates).GetField("CacheByDir", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            kept.Remove(Repository.DatabaseDirectory);
            if (saved) File.Delete(SavedFigures);
        }

        public string SavedFigures => Path.Combine(Repository.DatabaseDirectory, "hero-calibration-cache.json");
        public Task PollOpenAiAsync(string owner, DateTimeOffset at, double used, DateTimeOffset reset) =>
            ReadOpenAiAsync(CodexRateLimitObservationExtractor.AccountScopeHash(owner), at, used, reset, "oa-week");

        // The program ends and begins again: another host on the same files, asked the way the page does.
        public async Task<JsonElement> RestartAndAskAsync()
        {
            await Host.StopAsync();
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            var saved = (System.Collections.IDictionary)typeof(OverviewHeroEstimates).GetField("CacheByDir", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            saved.Remove(Repository.DatabaseDirectory);
            await using var host = NewHost();
            host.AttachClaudeQuotaSignals(_claudeSignals!);
            host.AttachClaudeCode(_claudeStore!, _claudeCollector!, Sources.DesktopDataRoot);
            await host.StartAsync();
            using var client = new HttpClient { BaseAddress = host.BaseUri };
            client.DefaultRequestHeaders.Add("X-TokenScope-Token", host.GetDashboardUri().Fragment["#token=".Length..]);
            // The first answers after a start can lack a part that is still being read.
            for (int n = 0; ; n++)
            {
                using var reply = await client.GetAsync("api/v1/overview/hero-estimates");
                if (n == 10) reply.EnsureSuccessStatusCode();
                if (reply.StatusCode == HttpStatusCode.OK)
                {
                    using var answer = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
                    if (n == 10 || Limits.All(Worth(answer.RootElement).ContainsKey)) return answer.RootElement.Clone();
                }
                await Task.Delay(1000);
            }
        }
    }

    // What each limit is worth, with the percentage and the time that it was worked out from.
    private static SortedDictionary<string, string> Worth(JsonElement hero)
    {
        var worth = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Add(string name, JsonElement row, JsonElement quote)
        {
            if (quote.GetProperty("leftTokens") is { ValueKind: JsonValueKind.Number } left)
                worth[name] = $"{left} of {quote.GetProperty("roundTokens")} at {row.GetProperty("remainingPercent")}% {row.GetProperty("observedAt").GetDateTimeOffset():O}";
        }
        foreach (var m in hero.GetProperty("openai").GetProperty("models").EnumerateArray()) Add("openai", hero.GetProperty("openai"), m);
        foreach (var a in hero.GetProperty("anthropic").GetProperty("accounts").EnumerateArray())
            foreach (var m in a.GetProperty("models").EnumerateArray()) Add($"claude {a.GetProperty("windowScope").GetString()}", a, m);
        foreach (var w in hero.GetProperty("google").GetProperty("windows").EnumerateArray()) Add($"google {w.GetProperty("windowKind").GetString()}", w, w);
        return worth;
    }

    private static readonly string[] Limits = ["claude five_hour", "google 5h", "google weekly", "openai"];
    private static void Same(List<string> failures, string when, JsonElement answer, IReadOnlyDictionary<string, string> expected, params string[] limits)
    {
        var worth = Worth(answer);
        foreach (var limit in limits.Length > 0 ? limits : Limits)
            if (worth.GetValueOrDefault(limit) is var shown && (shown is null || shown != expected.GetValueOrDefault(limit)))
                failures.Add($"{limit}, {when}: {shown ?? "nothing"} instead of {expected.GetValueOrDefault(limit)}");
    }

    // The page keeps what it has been told while it is open. Opened again, or after a start of the service, it has the answer alone.
    public static async Task OldReadingKeepsItsWorthAsync()
    {
        var failures = new List<string>();
        foreach (var (age, name) in new[] { (TimeSpan.FromMinutes(18), "20 minutes old"), (TimeSpan.FromMinutes(178), "3 hours old") })
        {
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await using var world = await HostWorld.CreateDailyAsync(now - age);
            await world.AskAsync(world.Now);
            var fresh = Worth(await world.AskAsync(world.Now));
            Require(Limits.All(fresh.ContainsKey), "The fixture has no worth for " + string.Join(", ", Limits.Where(l => !fresh.ContainsKey(l))));
            await world.AskAsync(now);
            Same(failures, name + ", the page opened again", await world.AskAsync(now), fresh);
            Same(failures, name + ", the service started again", await world.RestartAndAskAsync(), fresh);
        }
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    // The newest reading names no account and repeats one that does. The older one becomes old first.
    public static async Task RepeatedReadingKeepsItsWorthAsync()
    {
        var failures = new List<string>();
        var begun = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        DateTimeOffset T(double minutes) => begun.AddMinutes(minutes);
        await using var world = await HostWorld.CreateDailyAsync(begun);
        await world.AskAsync(begun);
        var worth = Worth(await world.AskAsync(begun));
        Require(worth.ContainsKey("openai") && File.Exists(world.SavedFigures), "The fixture has no worth, or did not save it.");
        await world.AskAsync(begun);
        var saved = await File.ReadAllBytesAsync(world.SavedFigures);
        await world.ReadRolloutAsync(T(10), 32);
        var repeated = new Dictionary<string, string> { ["openai"] = worth["openai"].Replace($"{T(-2):O}", $"{T(10):O}") };
        double[] minutes = [11, 12.5, 13.5, 18, 24.5, 26, 40];
        foreach (var m in minutes)
        {
            world.ForgetForecast();
            Same(failures, $"{m} minutes on, right after a start", await world.AskAsync(T(m)), repeated, "openai");
            Same(failures, $"{m} minutes on, the page opened again", await world.AskAsync(T(m)), repeated, "openai");
        }
        if (!(await File.ReadAllBytesAsync(world.SavedFigures)).SequenceEqual(saved)) failures.Add("a reading without an account was saved");
        foreach (var m in minutes)
        {
            world.ForgetForecast(saved: true);
            await world.AskAsync(T(m));
            Same(failures, $"{m} minutes on, nothing was saved", await world.AskAsync(T(m)), repeated, "openai");
            // The other two providers save theirs in the same file.
            if (File.Exists(world.SavedFigures) && (await File.ReadAllTextAsync(world.SavedFigures)).Contains("\"OpenAiScope\":\"")) failures.Add($"{m} minutes on, a reading was saved under an account that it does not name");
        }

        // Another login. Its readings are repeated without a name as well, in the end with the very numbers of the first.
        var round = worth["openai"].Split(" at ")[0].Split(" of ")[1];
        async Task<string> Ask(double m) { await world.AskAsync(T(m)); return Worth(await world.AskAsync(T(m))).GetValueOrDefault("openai", "nothing"); }
        async Task NotOf(string what, params double[] at)
        {
            foreach (var m in at) if (await Ask(m) is var shown && shown.Contains(round)) failures.Add($"{what}, {m} minutes on: {shown}");
        }
        await world.PollOpenAiAsync("somebody-else", T(41), 10, begun.AddDays(6.2));
        await NotOf("another login", 42, 60);
        await world.PollOpenAiAsync("somebody-else", T(61), 32, begun.AddDays(5));
        await world.ReadRolloutAsync(T(65), 32);
        await NotOf("another login with the same numbers", 66, 77, 79, 90);
        await world.PollOpenAiAsync("openai-week-owner", T(91), 33, begun.AddDays(5));
        await world.ReadRolloutAsync(T(100), 33);
        foreach (var m in new double[] { 101, 107, 114, 120 })
            if (await Ask(m) is var shown && !(shown.Contains(round + " at 67%") && shown.Contains($"{T(100):O}"))) failures.Add($"back at the first login, {m} minutes on: {shown}");
        await world.ReadRolloutAsync(T(121), 3);
        foreach (var m in new double[] { 122, 137 }) if (await Ask(m) is var shown && shown != "nothing") failures.Add($"nobody's reading, {m} minutes on: {shown}");
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    // Its age alone never takes the worth away, and nothing but its age is forgiven.
    public static async Task OldReadingEndsWithItsRoundAsync()
    {
        var failures = new List<string>();
        var begun = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await using var world = await HostWorld.CreateDailyAsync(begun);
        var old = begun.AddMinutes(20);
        await world.AskAsync(old);
        var worth = Worth(await world.AskAsync(old));
        Require(Limits.All(worth.ContainsKey), "Only asked for when they were old, these have no worth: " + string.Join(", ", Limits.Where(l => !worth.ContainsKey(l))));
        Require(!File.Exists(Path.Combine(world.Repository.DatabaseDirectory, "hero-calibration-cache.json")), "An old reading was written to the disk again.");

        // The same OpenAI reading, but for one thing.
        foreach (var (what, change) in new (string, Func<QuotaWindowStatus, QuotaWindowStatus>)[]
        {
            ("another account", l => l with { AccountKey = "cccccccccc" }), ("another plan", l => l with { PlanType = "plus" }), ("no account", l => l with { AccountKey = null }),
            ("two sources that disagree", l => l with { HasConflict = true }), ("a newer reading that waits", l => l with { Waiting = new(old, 1, begun.AddDays(7)) }),
            ("the round after", l => l with { ResetsAt = l.ResetsAt!.Value.AddDays(7) }), ("no reset", l => l with { ResetsAt = null })
        })
            if (Worth(await world.AskAsync(old, change)).TryGetValue("openai", out var borrowed)) failures.Add($"OpenAI, {what}: {borrowed}");

        // Five hours on, the short rounds are over and the weeks are not.
        var later = Worth(await world.AskAsync(begun.AddHours(5)));
        if (!later.Keys.SequenceEqual(["claude weekly_all", "google weekly", "openai"]) || later["google weekly"] != worth["google weekly"] || later["openai"] != worth["openai"])
            failures.Add("after the short rounds: " + string.Join("; ", later));

        // Nothing could be read since, then the login was withdrawn.
        world.PollGoogle(null, [], "probe_failed");
        Same(failures, "a failed read", await world.AskAsync(begun.AddMinutes(2)), worth, "google 5h", "google weekly");
        world.PollGoogle(null, [], "not_ready");
        if (Worth(await world.AskAsync(old)).Keys.Any(k => k.StartsWith("google", StringComparison.Ordinal))) failures.Add("a Google login that is gone still has a worth");

        // The newest one names no account. Another source confirms it, or contradicts it.
        await world.ReadRolloutAsync(begun.AddMinutes(-1), 32);
        if (Worth(await world.AskAsync(old)).GetValueOrDefault("openai") != worth["openai"].Replace($"{begun.AddMinutes(-2):O}", $"{begun.AddMinutes(-1):O}"))
            failures.Add("a reading that another source confirmed lost its worth");
        await world.ReadRolloutAsync(begun, 50);
        if (Worth(await world.AskAsync(old)).ContainsKey("openai")) failures.Add("two sources that contradicted each other gave a worth");

        var over = Worth(await world.AskAsync(begun.AddDays(6.5)));
        if (over.Count > 0) failures.Add("after every round: " + string.Join("; ", over));

        // A Claude reading that is more than old.
        var pool = new ClaudeSchemeBPool("s", "five_hour", null, "native", begun.AddHours(-2), begun.AddHours(1), 20, null, null, "stale", []);
        ClaudeSchemeBPool? Old(params ClaudeSchemeBPool[] pools) => OverviewHeroEstimates.SelectClaudeWindow(pools, begun, old: true);
        Require(Old(pool) == pool && OverviewHeroEstimates.SelectClaudeWindow([pool], begun) is null, "An old Claude reading was not told from a current one.");
        foreach (var other in new[] { "conflict", "unverified", "plan_unverified", "inactive", "unknown_state", "invalid_window", "reset_pending", "no_reset" })
            if (Old(pool with { State = other }) is not null) failures.Add($"a Claude reading in the state {other} was taken as an old one");
        foreach (var doubted in new[] { pool with { ResetAt = begun }, pool with { ResetAt = null }, pool with { UsedPercent = null },
            pool with { ConversionReasons = [ClaudeQuotaSignalReader.ResetUnconfirmed] }, pool with { ConversionReasons = [ClaudeQuotaSignalReader.ResetUnexplained] } })
            if (Old(doubted) is not null) failures.Add($"a Claude reading that is in doubt was priced: {doubted}");
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
