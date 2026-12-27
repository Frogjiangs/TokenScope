using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Calibration;
using TokenScope.Core.ClaudeCode.Forecast;

public static class ClaudeForecastNativeSpecs
{
    // For replaying already sanitized source controls in an independent ledger.
    // Only aggregate counts leave this fixture; it cannot issue live predictions.
    public static async Task<object> CheckProjectionAsync(ClaudeQuotaSignalCollector signals, DateTimeOffset cut)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var input = await signals.Store.ReadForecastInputAsync(cut, DateTimeOffset.UtcNow, false, default);
        var materialized = new ClaudeSnapshot(input, default);
        var native = materialized.Calls.Where(c => c.At >= cut.AddHours(-48) && c.At < cut).ToArray();
        var readAndProjectMs = started.ElapsedMilliseconds;
        var run = new ClaudeForecastEngine().Evaluate(input);
        var archive = new ClaudeCalibrationService(signals.Store.DatabasePath);
        var response = run.WithQuality(await archive.ProcessAsync(run)).Envelope;
        Require(response.Mode == "retrospective" && run.Pools.All(p => !p.Live)
            && response.Accounts.All(a => a.Quality.Next10.Tests == 0 && a.Quality.ToWindowEnd.Tests == 0
                && a.Quality.Promoted.Length == 0), "The replay created an online performance claim.");
        return new
        {
            measured = native.Length, unresolvedRoutes = native.Count(c => c.Payment == "unknown_route"),
            verifiedCurrent = materialized.People.Length, readAndProjectMs, engineAndCalibrationMs = started.ElapsedMilliseconds - readAndProjectMs,
            mode = response.Mode, cards = response.Accounts.Count, windows = run.Pools.Count,
            accounts = materialized.People.Select(person =>
            {
                var own = native.Where(c => person.Actor.Owns(c.Account, c.Org)).ToArray();
                var forecast = response.Accounts.Single(a => person.Actor.Owns(a.Account.AccountKey, a.Account.OrgKey));
                var view = JsonSerializer.SerializeToElement(forecast, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                var lastDay = own.Where(x => x.At >= cut.AddHours(-24)).ToArray();
                var reported = view.GetProperty("models").EnumerateArray()
                    .Sum(m => m.GetProperty("recent").GetProperty("tokens").GetInt64());
                Require(reported == lastDay.Sum(x => x.Tokens), "The forecast and 24-hour response set disagree.");
                return new { activeLogin = person.Actor.Regime is not null, messages = own.Length,
                    priced = own.Count(c => c.Price is not null), tokens = own.Sum(c => c.Tokens),
                    modelRows = forecast.Models.Count, recent24h = reported,
                    subagentTokens = own.Where(c => c.Raw.Subagent).Sum(c => c.Tokens) };
            }).ToArray()
        };
    }

    public static async Task ReadNativeEvidenceAsync()
    {
        var fixture = await Source.CreateAsync();
        await fixture.ApplyAsync(11);
        await fixture.Signals.RunOnceAsync();
        var cutoff = DateTimeOffset.UtcNow;
        var first = await fixture.Signals.Store.ReadForecastInputAsync(cutoff, cutoff, true, default);
        var bridge = first.Bridges.Single();
        Require(bridge.NativeKey == fixture.Account && bridge.Verified && bridge.Scope != "school"
            && first.Links.Count >= 2 && first.Profiles.Single().Tier == "fixture_tier",
            "A plan name was used as an alias, or the native evidence lost a login/profile.");
        Require(first.Readings.Count == 6
            && first.Readings.Any(x => x.Kind == "five_hour" && x.Percent == 0 && !x.Quarantined)
            && first.Readings.Any(x => x is { Kind: "weekly_scoped", Scope: "model:Fixture",
                LimitIndex: 2, AllowanceWeekly: 50, UsedWeekly: 0, IsActive: false, Step: 0.1 })
            && first.Readings.All(r => r.ProofVisibleAt <= cutoff && r.Latest is null),
            "A zero or a scoped limit lost its raw index, or a collection clock became settlement proof.");
        var call = first.Calls.Single();
        Require(call.Parts is { FreshInput: 11, Output: 2, CacheWrite5m: 3, CacheWrite1h: 4, CachedInput: 5 }
            && call.AccountKey == bridge.AccountKey && call.OrgKey == bridge.OrgKey && call.Instance == bridge.Instance
            && call.OwnerKey is not null && call.ChargeRevision is not null && call.DecisionRevision is null
            && first.Decisions.Any(d => d.ChargeKey == call.Key && d.AccountKey == call.AccountKey)
            && call.Route is null && call.BilledLimits is null && call.SettledAt is null && first.Evidence.Count == 0,
            "A charge lost its event-time evidence or acquired a made-up routing/settlement claim.");
        await fixture.ApplyAsync(20);
        await fixture.ApplyAsync(18);
        await fixture.Store.SetSettingAsync(ClaudeCodeAnalyticsService.DesktopAccountLabelsKey,
            JsonSerializer.Serialize(new Dictionary<string, string> { [fixture.Account] = "school" }));
        var now = DateTimeOffset.UtcNow;
        var updated = await fixture.Signals.Store.ReadForecastInputAsync(now, now, true, default);
        var replay = await fixture.Signals.Store.ReadForecastInputAsync(cutoff, cutoff, false, default);
        Require(updated.Bridges.Single().Scope == "school" && updated.Calls.Count == 2
            && updated.Calls.MaxBy(x => x.ChargeRevision)!.Parts.FreshInput == 20
            && updated.Calls.All(x => x.Key == call.Key) && replay.Calls.Single() == call && !replay.Live,
            "A non-winning or late revision rewrote the earlier cut.");
        var projected = new ClaudeSnapshot(updated, default);
        var measured = projected.Calls.Single();
        Require(measured is { Tokens: 34, Payment: "unknown_route", Owner.Plan: "claude_enterprise" }
            && measured.Price?.RecordedAt == ClaudeModelPricing.ReferenceRecordedAt
            && measured.Price.EffectiveAt == ClaudeModelPricing.ReferenceEffectiveAt
            && measured.Units == ClaudeModelPricing.Estimate("claude-opus-5-5", 20, 2, 3, 4, 5)
            && measured.Claims.Length == 2 && measured.Claims.All(c => c.Latest is null),
            "The real Q input materializer duplicated a revision, lost its price clock or claimed a payment.");
        await fixture.WriteMeterAsync();
        await fixture.Signals.RunOnceAsync();
        var at = DateTimeOffset.UtcNow;
        var frames = await fixture.Signals.Store.ReadForecastInputAsync(at, at, true, default);
        Require(frames.Readings.Any(r => r is { Source: "S1", Step: 1, Percent: 0, Quarantined: false })
            && frames.Readings.Any(r => r is { Source: "S1", Percent: null })
            && frames.Calls.All(r => r.IsUsingOverage is null),
            "A zero, missing reading or unrelated session overage corrupted an individual charge.");
        var text = JsonSerializer.Serialize(updated.Calls);
        Require(!text.Contains(fixture.Root) && !text.Contains("private-message-key")
            && !text.Contains(fixture.Actor) && !text.Contains(fixture.Account),
            "A source identity crossed the local evidence boundary.");
        try
        {
            await fixture.Signals.Store.ReadForecastInputAsync(cutoff, cutoff.AddSeconds(1), true, default);
            throw new InvalidOperationException("A replay with future receipts was marked live.");
        }
        catch (ArgumentException) { }
    }

    public static async Task ReplayedOwnerAsync()
    {
        var fixture = await Source.CreateAsync();
        var path = Path.Combine(fixture.Projects, "resume.jsonl");
        var header = new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, "resume", null)
        {
            OwnerAccount = ClaudeCodeTranscriptParser.OwnerHash(fixture.Actor),
            OwnerOrganization = ClaudeCodeTranscriptParser.OwnerHash(fixture.Organization)
        };
        var replay = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "session", fixture.At.AddMinutes(-10))
        {
            MessageKey = "private-message-key", Model = "claude-opus-5-5", Speed = "standard",
            InputTokens = 11, OutputTokens = 2, CacheReadTokens = 5, CacheWrite5mTokens = 3, CacheWrite1hTokens = 4
        };
        async Task<ClaudeForecastInput> Read()
        {
            await fixture.Store.RefreshAttributionAsync(new(true), 100, default);
            await fixture.Signals.RunOnceAsync();
            var t = DateTimeOffset.UtcNow;
            return await fixture.Signals.Store.ReadForecastInputAsync(t, t, true, default);
        }
        await fixture.Store.ApplyAsync(path, "resume", "fixture", false,
            [new(ClaudeTranscriptKind.Prompt, "resume", fixture.At), header, replay], 100, 100,
            fixture.At, new(fixture.Projects, null, true), default);
        var pending = await Read();
        Require(pending.Calls.Single() is { AccountKey: null, OwnerKey: null },
            "The active instance claimed a foreign response without its native owner.");
        await fixture.ApplyAsync(11);
        var bound = await Read();
        var real = bound.Calls.Single();
        Require(real.AccountKey == bound.Bridges.Single().AccountKey && real.OwnerKey is not null,
            "A matching original did not recover the native account and its proof.");
        await fixture.Store.ApplyAsync(path, "resume", "fixture", false,
            [header with { OwnerAccount = ClaudeCodeTranscriptParser.OwnerHash(Guid.NewGuid().ToString()) }, replay],
            200, 200, fixture.At, new(fixture.Projects, null, false), default);
        var again = await Read();
        Require(again.Calls.Single() == real && again.Decisions.SequenceEqual(bound.Decisions),
            "A second foreign copy changed the original pool or its attribution clock.");
    }

    public static async Task StorageAndBridgesAsync()
    {
        var fixture = await Source.CreateAsync();
        var native = fixture.Analytics;
        var before = await native.GetOverviewAsync(accountScope: fixture.Account);
        Require(before.AccountModels.Single().IdentityMap?.Status == "unlinked",
            "An unresolved profile was linked before the evidence pass.");
        await fixture.Signals.RunOnceAsync();
        var result = await native.GetOverviewAsync(accountScope: fixture.Account);
        var row = result.AccountModels.Single();
        Require(row.IdentityMap is { Status: "verified", AccountKey.Length: 10, OrgKey.Length: 10 } identity
            && identity.AccountKey == ClaudeQuotaSignalKeys.Hash(fixture.Actor)
            && identity.OrgKey == ClaudeQuotaSignalKeys.Hash(fixture.Organization)
            && !JsonSerializer.Serialize(identity).Contains(fixture.Account, StringComparison.Ordinal),
            "The native full-scope bridge failed or leaked a complete identity.");
        var proofs = await fixture.CountAsync("SELECT COUNT(*) FROM claude_signal_decisions");
        Require(proofs >= 3, "Missing observation decisions.");
        await new ClaudeQuotaSignalCollector(fixture.Signals.Store, fixture.Options).RunOnceAsync();
        Require(proofs == await fixture.CountAsync("SELECT COUNT(*) FROM claude_signal_decisions"),
            "Restart re-issued identical observation decisions.");

        await fixture.ApplyAsync(11);
        await fixture.ApplyAsync(17);
        await fixture.ApplyAsync(14);
        Require(await fixture.CountAsync("SELECT COUNT(*) FROM cc_message_observations WHERE accepted=1") == 2
            && await fixture.CountAsync("SELECT COUNT(*) FROM cc_message_observations WHERE accepted=0") == 1
            && (await fixture.Store.GetTotalsAsync()).InputTokens == 17,
            "An incomplete replay acquired an accepted metering version.");
        var side = new ClaudeSideCall("attempt", "t3:fixture", "1111111111",
            fixture.At, "cache-keepwarm", "test", "claude-opus-5-5");
        await fixture.Store.SaveSideCallsAsync([side], default);
        await fixture.Store.SaveSideCallsAsync([side], default);
        Require(await fixture.CountAsync("SELECT COUNT(recorded_at) FROM cc_side_calls") == 1,
            "A repeated side call changed its recording clock.");
        var nextActor = Guid.NewGuid().ToString();
        var nextOrg = Guid.NewGuid().ToString();
        fixture.WriteProfileOnly(nextActor, nextOrg);
        await fixture.Signals.RunOnceAsync();
        var between = await native.GetOverviewAsync(accountScope: fixture.Account);
        Require(between.AccountModels.Single().IdentityMap?.Status == "unlinked",
            "Switching OAuth before a new usage frame left the previous bridge active.");
        fixture.WriteSnapshot(nextActor, nextOrg, fixture.At.AddMinutes(5), 6.3);
        await fixture.Signals.RunOnceAsync();
        var rebound = fixture.Signals.Store.ForecastBindings!.ForScope(ClaudeQuotaSignalKeys.Digest(nextActor));
        Require(rebound.Status == "verified" && rebound.OrgKey == ClaudeQuotaSignalKeys.Hash(nextOrg),
            "The new login did not recover its bridge when matching usage arrived.");
        var switched = await native.GetOverviewAsync(accountScope: fixture.Account);
        Require(switched.AccountModels.Single(r => r.AccountKey == fixture.Account).IdentityMap?.Status == "unlinked"
            && switched.Rolling48HoursExact?.Totals?.InputTokens == 17,
            "The previous full key retained an active bridge or lost its native historical use after a switch.");
    }

    internal static void Require(bool success, string cause)
    {
        if (!success) throw new InvalidOperationException(cause);
    }

    internal sealed class Source
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "claude-g10", Guid.NewGuid().ToString("N"));
        public string Desktop => Path.Combine(Root, "desktop");
        public string Folder => Path.Combine(Root, "instance");
        public string Projects => Path.Combine(Folder, "projects");
        public string Home => Path.Combine(Root, "t3");
        public string Actor { get; } = Guid.NewGuid().ToString();
        public string Organization { get; } = Guid.NewGuid().ToString();
        public string Account => ClaudeQuotaSignalKeys.Digest(Actor);
        public DateTimeOffset At { get; } = DateTimeOffset.UtcNow.AddMinutes(-12);
        public ClaudeCodeStore Store { get; }
        public ClaudeQuotaSignalOptions Options { get; }
        public ClaudeQuotaSignalCollector Signals { get; }
        public ClaudeCodeAnalyticsService Analytics => new(
            Store, () => new ClaudeCodeCollectorStatus("ready", [], 0, At, At, 0, null), Desktop)
            { QuotaSource = () => Signals };

        private Source()
        {
            Store = new ClaudeCodeStore(Path.Combine(Root, "data", "claude-code.db"));
            Options = new ClaudeQuotaSignalOptions { T3Homes = [Home] };
            Signals = new ClaudeQuotaSignalCollector(new ClaudeQuotaSignalStore(Store.DatabasePath), Options);
        }

        public static async Task<Source> CreateAsync()
        {
            var f = new Source();
            Directory.CreateDirectory(Path.Combine(f.Home, "userdata"));
            Directory.CreateDirectory(Path.Combine(f.Desktop, "profile", "claude-code-sessions", f.Actor));
            Directory.CreateDirectory(Path.Combine(f.Folder, "backups"));
            Directory.CreateDirectory(f.Projects);
            await File.WriteAllTextAsync(Path.Combine(f.Home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new { providerInstances = new { fixture =
                    new { driver = "claudeAgent", config = new { homePath = f.Folder } } } }));
            f.WriteSnapshot(f.Actor, f.Organization, f.At.AddHours(-2), 0, backup: true);
            f.WriteSnapshot(f.Actor, f.Organization, f.At, 5.1);
            await f.Store.InitializeAsync();
            await f.Store.SyncInstanceRootsAsync([new ClaudeInstanceRootObservation(f.Projects, f.Folder,
                ["fixture"], new ClaudeConfigIdentity(ClaudeCodeTranscriptParser.OwnerHash(f.Actor),
                    ClaudeCodeTranscriptParser.OwnerHash(f.Organization), "claude_enterprise", f.At.AddHours(-2), 1, null))],
                default);
            return f;
        }

        private object Profile(string actor, string organization) => new
        {
            accountUuid = actor, organizationUuid = organization,
            organizationType = "claude_enterprise", organizationRateLimitTier = "fixture_tier",
            profileFetchedAt = At.AddMinutes(-100).ToUnixTimeMilliseconds()
        };

        public void WriteProfileOnly(string actor, string organization)
        {
            File.WriteAllText(Path.Combine(Folder, ".claude.json"), JsonSerializer.Serialize(new
            {
                oauthAccount = Profile(actor, organization),
                cachedUsageUtilization = (object?)null
            }));
        }

        public void WriteSnapshot(string actor, string organization, DateTimeOffset at, double percent,
            bool backup = false, string? folder = null)
        {
            var path = Path.Combine(folder ?? Folder, backup ? "backups/.claude.json.backup.1" : ".claude.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                oauthAccount = Profile(actor, organization),
                cachedUsageUtilization = new { accountUuid = actor, fetchedAtMs = at.ToUnixTimeMilliseconds(),
                    utilization = new { limits = new object[] {
                        new { kind = "session", is_active = true, percent_precise = percent,
                            resets_at = At.AddHours(2).ToString("O") },
                        new { kind = "weekly_all", is_active = false, percent_precise = 0,
                            resets_at = At.AddDays(4).ToString("O") },
                        new { kind = "weekly_scoped", is_active = false, percent_precise = 0,
                            resets_at = At.AddDays(4).ToString("O"), scope = new { model = new { display_name = "Fixture" } } }
                    }, weekly_scoped_shares = new[] { new { limit_index = 2, allowance_percent_of_weekly = 50,
                        used_percent_of_weekly = 0 } } } }
            }));
        }

        public async Task WriteMeterAsync()
        {
            var logs = Directory.CreateDirectory(Path.Combine(Home, "userdata", "logs", "provider")).FullName;
            string Line(int minute, double? fraction)
            {
                var stamp = ClaudeQuotaSignalKeys.Format(At.AddMinutes(minute));
                var reset = At.AddHours(2).ToUnixTimeSeconds();
                return $"[{stamp}] NTIVE: " + JsonSerializer.Serialize(new
                {
                    provider = "claudeAgent", protocol = "claude-agent-sdk.query", kind = "protocol",
                    providerSessionId = "provider-session:provider-instance:fixture:thread:t%3Ax:session",
                    @event = new { direction = "incoming", stage = "decoded", payload = new
                    {
                        type = "rate_limit_event", session_id = "session", uuid = Guid.NewGuid(), written_at = stamp,
                        rate_limit_info = new { status = "allowed", rateLimitType = "five_hour", resetsAt = reset,
                            isUsingOverage = true, unifiedWindows = new { five_hour = new
                                { utilization = fraction, resetsAt = reset, status = "allowed" } } }
                    } }
                });
            }
            await File.WriteAllLinesAsync(Path.Combine(logs, "events.fixture.log"),
                [Line(-30, 0), Line(-25, null), Line(-3, 0.05)]);
        }

        public async Task ApplyAsync(long input)
        {
            var owner = new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, "session", null)
            {
                OwnerAccount = ClaudeCodeTranscriptParser.OwnerHash(Actor),
                OwnerOrganization = ClaudeCodeTranscriptParser.OwnerHash(Organization)
            };
            var response = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "session", At.AddMinutes(-10))
            {
                MessageKey = "private-message-key", Model = "claude-opus-5-5", Speed = "standard",
                InputTokens = input, OutputTokens = 2, CacheReadTokens = 5,
                CacheWrite5mTokens = 3, CacheWrite1hTokens = 4
            };
            await Store.ApplyAsync(Path.Combine(Projects, "session.jsonl"), "session", "fixture", false,
                [owner, response], 100, 100, At, new ClaudeReadContext(Projects, null, true), default);
            await Store.RefreshAttributionAsync(new ClaudeAttributionOptions(false), 100, default);
        }

        public async Task<long> CountAsync(string statement)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Store.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
    }
}
