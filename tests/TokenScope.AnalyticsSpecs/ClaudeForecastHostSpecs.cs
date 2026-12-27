using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;
using static ClaudeForecastNativeSpecs;

public static class ClaudeForecastHostSpecs
{
    private static JsonElement FiveHour(JsonElement card) => card.GetProperty("pools").EnumerateArray()
        .Single(p => p.GetProperty("limitScope").GetString() == "five_hour");

    public static Task IntegratedCapacityAsync() =>
        T3CodeSpecs.WithFixtureAsync(async host =>
    {
        var f = await Source.CreateAsync();
        await f.ApplyAsync(11);
        await f.ApplyAsync(20);
        await f.WriteMeterAsync();
        await using var native = new ClaudeCodeCollector(f.Store, [f.Projects]);
        await native.ScanAsync();
        await f.Signals.RunOnceAsync();
        host.Host.AttachClaudeQuotaSignals(f.Signals);
        host.Host.AttachClaudeCode(f.Store, native, f.Desktop);
        host.Authorize();
        async Task<JsonElement> Fetch(string query)
        {
            using var response = await host.Client.GetAsync(new Uri(host.Host.BaseUri!, "api/v1/" + query));
            Require(response.IsSuccessStatusCode, "The integrated Claude route failed.");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.Clone();
        }

        var original = await Fetch("claude/overview?account=" + f.Account);
        var id = original.GetProperty("accountModels")[0].GetProperty("identityMap");
        var request = "analytics/quota-forecast?provider=claude&account=";
        var card = await Fetch(request + f.Account);
        var result = await Fetch(request + "all");
        var combined = result.GetProperty("accounts").EnumerateArray().Single();
        Require(card.GetProperty("provider").GetString() == "claude"
            && card.GetProperty("methodVersion").GetString() == "claude.capacity.v1"
            && card.GetProperty("schemaVersion").GetInt32() == 3
            && card.GetProperty("mode").GetString() == "as_of"
            && card.GetProperty("generatedAt").GetDateTimeOffset() == card.GetProperty("recordedThrough").GetDateTimeOffset()
            && id.GetProperty("status").GetString() == "verified"
            && card.GetProperty("account").GetProperty("accountKey").GetString() == id.GetProperty("accountKey").GetString()
            && card.GetProperty("account").GetProperty("orgKey").GetString() == id.GetProperty("orgKey").GetString()
            && combined.GetProperty("account").GetRawText() == card.GetProperty("account").GetRawText()
            && combined.GetProperty("pools").GetRawText() == card.GetProperty("pools").GetRawText(),
            "The native identity or the pools differ between the overview and the single/all-account routes.");
        // With one enterprise login the school alias, sent percent-encoded, is that login.
        var school = await Fetch(request + Uri.EscapeDataString("学校"));
        Require(school.TryGetProperty("account", out var schoolAccount)
                && schoolAccount.GetRawText() == card.GetProperty("account").GetRawText()
                && school.GetProperty("pools").GetRawText() == card.GetProperty("pools").GetRawText(),
            "The only enterprise login was not selected by its school alias through the HTTP route.");
        var active = FiveHour(card);
        Require(active.GetProperty("capacityState").GetString() == "active"
            && active.GetProperty("usedPercent").GetDouble() == 5.1
            && active.GetProperty("remainingPercent").GetDouble() == 94.9
            && active.GetProperty("resetsAt").GetDateTimeOffset() == f.At.AddHours(2)
            && original.GetProperty("rolling24HoursExact").GetProperty("totals").GetProperty("totalTokens").GetInt64() == 34
            && !card.TryGetProperty("quality", out _) && !card.TryGetProperty("models", out _)
            && !result.GetRawText().Contains(f.Account) && !result.GetRawText().Contains(f.Actor)
            && !result.GetRawText().Contains(f.Organization) && !result.GetRawText().Contains("private-message-key"),
            "The capacity route lost a pool, duplicated a charge, leaked an identity or projected future usage.");
        f.WriteSnapshot(f.Actor, f.Organization, f.At.AddMinutes(1), 6.5);
        await f.Signals.RunOnceAsync();
        var refreshed = FiveHour(await Fetch(request + f.Account));
        Require(refreshed.GetProperty("usedPercent").GetDouble() == 6.5
            && refreshed.GetProperty("remainingPercent").GetDouble() == 93.5,
            "A new reading did not replace the previous account reading.");
        Require(await f.CountAsync(
            "SELECT COUNT(*) FROM sqlite_schema WHERE name='claude_quota_forecast_journal';") == 0,
            "Reading capacity created a personal forecast journal in a fresh store.");
    });

    // The archived engine is exercised separately. HTTP must never issue these forecasts.
    public static async Task IsolatedCaptureAsync()
    {
        var f = await Source.CreateAsync();
        await f.ApplyAsync(11);
        await f.ApplyAsync(20);
        await f.WriteMeterAsync();
        await using var native = new ClaudeCodeCollector(f.Store, [f.Projects]);
        await native.ScanAsync();
        await f.Signals.RunOnceAsync();
        var service = new ClaudeForecastService(f.Signals, native.GetStatus, new ClaudeForecastEngine(), true);
        await service.CaptureDueAsync(default);
        await service.CaptureDueAsync(default);
        Require(await f.CountAsync("SELECT COUNT(*) FROM claude_quota_forecast_journal;") == 1
            && await f.CountAsync("SELECT COUNT(*) FROM claude_quota_forecast_scores;") == 0,
            "Hourly capture was missed, duplicated, or treated as a mature score.");
        f.WriteSnapshot(f.Actor, f.Organization, f.At.AddMinutes(1), 6.5);
        await f.Signals.RunOnceAsync();
        service.Changed(true);
        await service.CaptureDueAsync(default);
        Require(await f.CountAsync("SELECT COUNT(*) FROM claude_quota_forecast_journal;") == 2
            && await f.CountAsync("SELECT COUNT(*) FROM claude_quota_calibration_events;") == 0,
            "A genuine change did not trigger a fresh capture, or it generated an approval.");
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset At { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => At;
    }

    // Count wakeups of the archived service independently of the HTTP route.
    private sealed class Probe : IClaudeForecastEngine
    {
        public int Calls { get; private set; }
        public bool LastLive { get; private set; }
        public ClaudeForecastRun Evaluate(ClaudeForecastInput input, CancellationToken cancel = default)
        {
            Calls++;
            LastLive = input.Live;
            var mode = input.RecordedThrough > input.GeneratedAt ? "retrospective" : "as_of";
            var missing = new ClaudeUnavailable("no_closed_span", "fixture");
            var coverage = new Coverage(0, 0);
            var accounts = input.Bridges.Select(b => new ClaudeForecastAccount(
                input.GeneratedAt, input.RecordedThrough, mode, new(b.Scope, [b.Scope],
                    b.AccountKey, b.OrgKey, "plan", "tier", "regime", null, null), [],
                new(null, "none", null, [], "metric", "plan", "tier", "basis", missing, "unknown"), missing,
                new(null, missing, missing, missing, missing, missing, "none", "fixture", coverage), [], [],
                missing, missing, new("regime", ClaudeForecastRun.Method, 0, "quantization", [], coverage,
                    coverage, [], [], new("unknown", 0, "none", "fixture")), missing, missing, missing, missing)).ToArray();
            return new ClaudeForecastRun(new ClaudeForecastEnvelope(input.GeneratedAt,
                input.RecordedThrough, mode, accounts, new Dictionary<string, object>()), []);
        }
    }

    public static Task RouteAndCacheAsync() => T3CodeSpecs.WithFixtureAsync(async host =>
    {
        var f = await Source.CreateAsync();
        var other = Guid.NewGuid().ToString();
        var otherOrg = Guid.NewGuid().ToString();
        var folder = Path.Combine(f.Root, "other");
        Directory.CreateDirectory(Path.Combine(folder, "backups"));
        Directory.CreateDirectory(Path.Combine(f.Desktop, "profile", "claude-code-sessions", other));
        f.WriteSnapshot(other, otherOrg, f.At.AddHours(-2), 0, true, folder);
        f.WriteSnapshot(other, otherOrg, f.At, 21, false, folder);
        await File.WriteAllTextAsync(Path.Combine(f.Home, "userdata", "settings.json"),
            JsonSerializer.Serialize(new { providerInstances = new {
                fixture = new { driver = "claudeAgent", config = new { homePath = f.Folder } },
                alternate = new { driver = "claudeAgent", config = new { homePath = folder } }
            }}));
        await using var native = new ClaudeCodeCollector(f.Store, [f.Projects]);
        await f.ApplyAsync(11);
        await native.ScanAsync();
        await f.Signals.RunOnceAsync();
        host.Host.AttachClaudeQuotaSignals(f.Signals);
        host.Host.AttachClaudeCode(f.Store, native, f.Desktop);
        var endpoint = new Uri(host.Host.BaseUri!, "api/v1/analytics/quota-forecast");
        Uri Url(string account) => new(endpoint, "?provider=claude&account=" + account);
        async Task<JsonElement> Fetch(Uri uri)
        {
            using var response = await host.Client.GetAsync(uri);
            Require(response.IsSuccessStatusCode, "Failed to read the authenticated API.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.Clone();
        }

        using var denied = await host.Client.GetAsync(Url("all"));
        Require(denied.StatusCode == HttpStatusCode.Unauthorized, "Missing dashboard authentication.");
        host.Authorize();
        foreach (var query in new[] { "", "?provider=unknown" })
        {
            using var unsupported = await host.Client.GetAsync(new Uri(endpoint, query));
            var message = await unsupported.Content.ReadAsStringAsync();
            Require(unsupported.StatusCode == HttpStatusCode.BadRequest
                && message.Contains("codex") && message.Contains("claude"), "Incorrect provider selection guidance.");
        }
        var all = await Fetch(Url("all"));
        var codex = await Fetch(new Uri(endpoint, "?provider=codex"));
        Require(codex.GetProperty("provider").GetString() == "codex",
            "The Claude request changed the provider of the Codex response.");
        var a = await Fetch(Url(f.Account));
        var b = await Fetch(Url(ClaudeQuotaSignalKeys.Digest(other)));
        string? Key(JsonElement card) => card.GetProperty("account").GetProperty("accountKey").GetString();
        Require(all.GetProperty("accounts").GetArrayLength() == 2 && all.GetProperty("mode").GetString() == "as_of"
            && Key(a) == ClaudeQuotaSignalKeys.Hash(f.Actor) && Key(b) == ClaudeQuotaSignalKeys.Hash(other)
            && FiveHour(a).GetProperty("remainingPercent").GetDouble() == 94.9
            && FiveHour(b).GetProperty("remainingPercent").GetDouble() == 79
            && !all.ToString().Contains(f.Account) && !all.TryGetProperty("pools", out _),
            "The native pools crossed account boundaries or exposed local identity.");
        // The combined view repeats each login's own card once and no private handle of either login.
        var entries = all.GetProperty("accounts").EnumerateArray().ToArray();
        var allText = all.GetRawText();
        Require(new[] { a, b }.All(single => entries.Count(entry => Key(entry) == Key(single)
                    && entry.GetProperty("account").GetRawText() == single.GetProperty("account").GetRawText()
                    && entry.GetProperty("pools").GetRawText() == single.GetProperty("pools").GetRawText()) == 1)
                && new[] { ClaudeQuotaSignalKeys.Digest(other), f.Actor, other, f.Organization, otherOrg,
                    "private-message-key", Path.GetFileName(f.Root) }
                    .All(secret => !allText.Contains(secret, StringComparison.OrdinalIgnoreCase)),
            "The combined view mixed the two logins' cards or exposed a private identity or local path.");
        foreach (var prefix in new[] { f.Account[..10], f.Account[..16] })
            Require(Key(await Fetch(Url(prefix))) == Key(a), "A unique account prefix lost its verified identity.");
        // Ten true digits and six false ones contradict the verified handle; the first ten must not decide.
        var forged = f.Account[..10] + new string(f.Account[10..16].Select(static c => c == '0' ? '1' : '0').ToArray());
        var contradicted = await Fetch(Url(forged));
        Require(contradicted.GetProperty("unavailable").GetBoolean()
                && contradicted.GetProperty("reasonCode").GetString() == "key_collision"
                && !contradicted.TryGetProperty("account", out _),
            "A sixteen-digit reference that contradicts the verified account was accepted by its first ten digits.");
        foreach (var unknown in new[] { "personal", "unassigned", f.Account[..9] })
            Require((await Fetch(Url(unknown))).GetProperty("reasonCode").GetString() == "missing_account",
                "An unknown or underspecified account was treated as a verified identity.");
        Require((await Fetch(Url("school"))).GetProperty("reasonCode").GetString() == "ambiguous_account",
            "Two enterprise logins were silently collapsed into one school account.");
        await f.Store.SetSettingAsync(ClaudeCodeAnalyticsService.DesktopAccountLabelsKey,
            JsonSerializer.Serialize(new Dictionary<string, string> { [f.Account] = "school" }));
        Require((await Fetch(Url("school"))).GetProperty("reasonCode").GetString() == "ambiguous_account"
            && Key(await Fetch(Url(f.Account))) == Key(a),
            "An ambiguous slot overrode a verified explicit account.");

        // Temporarily make only the disposable fixture's metadata unavailable. This exercises
        // the route's real database error path, including recovery with the same host and login.
        await f.ApplyAsync(21);
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = f.Store.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "ALTER TABLE cc_meta RENAME TO unavailable_fixture_meta";
            await command.ExecuteNonQueryAsync();
            try
            {
                using var failed = await host.Client.GetAsync(Url(f.Account));
                Require(failed.StatusCode == HttpStatusCode.ServiceUnavailable,
                    "A metadata read failure reused an old successful capacity response.");
                var independent = await Fetch(new Uri(endpoint, "?provider=codex"));
                Require(independent.GetProperty("generatedAt").GetDateTimeOffset() ==
                        codex.GetProperty("generatedAt").GetDateTimeOffset(),
                    "A Claude failure invalidated the independent Codex forecast cache.");
            }
            finally
            {
                command.CommandText = "ALTER TABLE unavailable_fixture_meta RENAME TO cc_meta";
                await command.ExecuteNonQueryAsync();
            }
        }
        var original = await Fetch(new Uri(host.Host.BaseUri!, "api/v1/claude/overview?account=" + f.Account));
        Require(original.GetProperty("rolling24HoursExact").GetProperty("totals").GetProperty("inputTokens").GetInt64() == 21
            && original.GetProperty("rolling48HoursExact").GetProperty("totals").GetProperty("inputTokens").GetInt64() == 21,
            "A forecast failure blocked the independently read native ledger.");
        var recovered = await Fetch(Url(f.Account));
        Require(Key(recovered) == Key(a) && FiveHour(recovered).GetProperty("remainingPercent").GetDouble() == 94.9,
            "A failed capacity request was cached after the evidence returned.");
        f.WriteSnapshot(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), f.At.AddMinutes(4), 9);
        await f.Signals.RunOnceAsync();
        Require((await Fetch(Url(f.Account))).GetProperty("unavailable").GetBoolean(),
            "The previous login survived as a cached active forecast.");
    });

    public static async Task BackgroundAndResetAsync()
    {
        var f = await Source.CreateAsync();
        await f.Signals.RunOnceAsync();
        var pending = true;
        var clock = new Clock(DateTimeOffset.UtcNow);
        var probe = new Probe();
        var service = new ClaudeForecastService(f.Signals, () =>
            new ClaudeCodeCollectorStatus("watching", [], 0, f.At, f.At, 0, null) { TranscriptScanPending = pending },
            probe, true, clock);
        await service.CaptureDueAsync(default);
        Require(probe.Calls == 0, "A pending transcript replay triggered live calibration.");
        pending = false;
        await service.CaptureDueAsync(default);
        await service.CaptureDueAsync(default);
        Require(probe.Calls == 1 && probe.LastLive, "Opening the hour requires one background call.");
        clock.At = clock.At.AddHours(1);
        await service.CaptureDueAsync(default);
        Require(probe.Calls == 2, "No hourly capture without a page open.");
        f.WriteSnapshot(f.Actor, f.Organization, f.At.AddMinutes(2), 6.2);
        await f.Signals.RunOnceAsync();
        service.Changed(true);
        await service.CaptureDueAsync(default);
        Require(probe.Calls == 3, "A changed meter was suppressed within the same hour.");
        clock.At = f.At.AddHours(2).AddSeconds(-2);
        await service.GetAsync("all", default);
        var before = probe.Calls;
        clock.At = clock.At.AddSeconds(3);
        await service.GetAsync("all", default);
        Require(probe.Calls == before + 1, "Snapshot remained live across its actual reset.");
    }
}
