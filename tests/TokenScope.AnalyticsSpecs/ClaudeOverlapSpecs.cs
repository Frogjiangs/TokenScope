using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.T3Code;

internal static class ClaudeOverlapSpecs
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-23T18:00:00Z");

    public static async Task BothPagesUseTheSameEvidenceAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(CheckSharedEvidenceAsync);
        await T3CodeSpecs.WithFixtureAsync(CheckOverviewApiAsync);
    }

    private static async Task CheckSharedEvidenceAsync(T3CodeSpecs.Fixture fixture)
    {
        var store = fixture.ClaudeStore;
        var from = Now.AddDays(-7);
        await ApplyAsync(store, fixture.Root, "s1",
            Usage("s1", "prior", from.AddMinutes(-3), 500),
            Usage("s1", "m1", from, 9, 2, 3),
            Usage("s1", "m2", from.AddMinutes(2), 10, 3, 8, 2),
            Usage("s1", "m3", from.AddMinutes(1), 41) with { IsSidechain = true },
            Usage("s1", "exclusive-end", Now, 999));
        await ApplyAsync(store, fixture.Root, "s3", Usage("s3", "outside-t3", from.AddHours(1), 29));

        await fixture.AddTurnAsync("prior", "line-prior", null, from.AddMinutes(-2), T3Usage(500, 0),
            nativeSessionId: "s1");
        await fixture.AddTurnAsync("matched", "line-m2", null, from.AddMinutes(3), T3Usage(32, 5),
            nativeSessionId: "s1");
        await fixture.AddTurnAsync("unmatched", "line-unseen", null, from.AddMinutes(4), T3Usage(48, 4),
            instance: "other", nativeSessionId: "s2");

        var home = Path.Combine(fixture.Root, "t3-home");
        var copyHome = Path.Combine(fixture.Root, "copy");
        Directory.CreateDirectory(Path.Combine(copyHome, "userdata"));
        File.Copy(fixture.DatabasePath, Path.Combine(copyHome, "userdata", "statev2.sqlite"));
        var reads = 0;
        var replayPending = false;
        ClaudeCodeCollectorStatus StatusWithReplay() => Status() with { TranscriptScanPending = replayPending };
        var claude = new ClaudeCodeAnalyticsService(store, StatusWithReplay, fixture.Root, ct =>
        {
            reads++;
            return T3ClaudeTurnReader.ReadAsync([home, copyHome], ct);
        });
        var native = await claude.GetOverviewAsync(Now);
        Expect(native.Overlap is { Scope: "main_and_subagents" }
               && native.Overlap.From == from && native.Overlap.To == Now,
            "Claude overview lost the rolling [from,to) window or the native scope.");

        var t3 = new T3CodeAnalyticsService([home], () => Now);
        t3.AttachClaudeLedger(store, StatusWithReplay);
        var t3Overview = await t3.GetOverviewAsync("7d");
        Expect(t3Overview.Overlap is { Scope: "main_agent", TimeZone: "UTC" }
               && t3Overview.Overlap.From == from && t3Overview.Overlap.To == Now,
            "T3 overlap does not use its overview window and main-agent scope.");

        var overlap = native.Overlap!.ClaudeTokens as ClaudeOverlapTokens;
        Expect(overlap is
            {
                Basis: "message_id", Confirmed: 37, T3Only: 52, NativeOnly: 70,
                MatchedTurns: 1, UnmatchedTurns: 1, NativeOnlySubagentTokens: 41, T3TokensOfMatchedTurns: 37
            }, "Expected the two native messages in the matched span, an unmatched T3 turn without adding cache twice,"
               + " and both the subagent and non-T3 session counted only on the native side.");
        Expect(t3Overview.Overlap!.ClaudeTokens is ClaudeOverlapTokens t3Tokens && overlap == t3Tokens,
            "The T3 page did not use the same observed turns and ledger span as the Claude page.");
        Expect(overlap is { AccountScope: "all", MainAgent: { NativeTokens: 66, NativeOnly: 29, T3Tokens: 89 } },
            "The main-agent balance must exclude the subagent on both pages.");
        var again = await claude.GetOverviewAsync(Now.AddHours(1));
        Expect(reads == 1 && again.Overlap!.To == Now.AddHours(1) && again.Overlap.From == from.AddHours(1),
            "The 60-second cache must reuse the turn read, not the computed window.");
        replayPending = true;
        Expect((await claude.GetOverviewAsync(Now)).Overlap!.ClaudeTokens is ClaudeUnavailable
               && (await t3.GetOverviewAsync("7d")).Overlap!.ClaudeTokens is ClaudeUnavailable,
            "A non-empty UUID map during replay is not evidence that unseen turns are T3-only.");
        replayPending = false;
        await CheckAlignedProjectionAsync(fixture, claude, t3);
    }

    private static async Task CheckAlignedProjectionAsync(T3CodeSpecs.Fixture fixture,
        ClaudeCodeAnalyticsService claude, T3CodeAnalyticsService t3)
    {
        const string zone = "America/New_York";
        var midnight = DateTimeOffset.Parse("2026-10-17T04:00:00Z");
        await ApplyAsync(fixture.ClaudeStore, fixture.Root, "calendar", Usage("calendar", "at-start", midnight, 42));
        await fixture.AddTurnAsync("at-start", "line-at-start", null, midnight, T3Usage(42, 0),
            nativeSessionId: "calendar", sourceThreadId: "calendar");
        var source = await t3.GetOverviewAsync("7d", tz: zone, supplier: "anthropic");
        var current = await claude.GetOverviewAsync(Now.AddMinutes(2), accountScope: "unassigned",
            tz: zone, range: "7d", overlapTo: source.EndsAt);
        Expect(current.Overlap is { WindowKind: "local_days", AccountScope: "all",
                   SelectedAccount: { AccountScope: "unassigned", Intersection.Unavailable: true } } local
               && local.From == midnight && local.From == source.StartsAt && local.To == source.EndsAt
               && local.ClaudeTokens is ClaudeOverlapTokens { Confirmed: 42 }
               && local.TimeZone == source.TimeZone && Equals(local.ClaudeTokens, source.Overlap!.ClaudeTokens)
               && current.Rolling48HoursExact?.To == Now.AddMinutes(2),
            "A local 7-day projection must follow the source clock without shifting the native usage clock.");

        var dst = DateTimeOffset.Parse("2026-11-03T18:00:00Z");
        var across = await claude.GetOverviewAsync(dst, tz: zone);
        Expect(across.Overlap!.From == DateTimeOffset.Parse("2026-10-28T04:00:00Z")
               && across.Rolling48HoursExact!.From == dst.AddHours(-48),
            "The midnight before the autumn change must not use today's offset.");

        await ApplyAsync(fixture.ClaudeStore, fixture.Root, "later",
            Usage("later", "partial", Now.AddMinutes(-5), 13));
        await fixture.AddTurnAsync("partial", "line-partial", null, Now.AddMinutes(-4), new
        {
            usageScope = "main_agent", usageStatus = "partial", inputTokens = 9, outputTokens = 4
        }, nativeSessionId: "later", sourceThreadId: "later");
        var updated = await claude.GetOverviewAsync(Now, tz: zone, range: "48h");
        Expect(updated.Overlap is { WindowKind: "rolling" } recent && recent.From == Now.AddHours(-48)
               && recent.ClaudeTokens is ClaudeOverlapTokens
               {
                   Confirmed: 0, MainAgent: { NativeTokens: 13, T3Tokens: 13 },
                   Unverified.T3MissingUsage: { Spans: 1, NativeTokens: 13, T3Tokens: 13, SpansWithoutUsage: 0 }
               },
            "An explicitly partial turn with two counters must never be confirmed, even on numerical equality.");
    }

    private static async Task CheckOverviewApiAsync(T3CodeSpecs.Fixture fixture)
    {
        var projects = Directory.CreateDirectory(Path.Combine(fixture.Root, "empty-projects")).FullName;
        await using var collector = new ClaudeCodeCollector(fixture.ClaudeStore, [projects]);
        await collector.ScanAsync();
        fixture.Host.AttachClaudeQuotaSignals(new ClaudeQuotaSignalCollector(
            new ClaudeQuotaSignalStore(fixture.ClaudeStore.DatabasePath), new ClaudeQuotaSignalOptions()));
        fixture.Host.AttachClaudeCode(fixture.ClaudeStore, collector, fixture.Root);
        fixture.Authorize();
        using var t3 = await fixture.GetAsync("7d&tz=America%2FNew_York&supplier=anthropic");
        var end = t3.RootElement.GetProperty("endsAt").GetString()!;
        var endpoint = new Uri(fixture.Host.BaseUri!, "api/v1/claude/overview");
        using var result = await fixture.Client.GetAsync(new Uri(endpoint,
            "?account=unassigned&tz=America%2FNew_York&range=7d&overlapTo=" + Uri.EscapeDataString(end)));
        result.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        var json = doc.RootElement;
        var exact = json.GetProperty("rolling48HoursExact");
        var day = json.GetProperty("rolling24HoursExact");
        var overlap = json.GetProperty("overlap");
        Expect(json.GetProperty("periods").GetArrayLength() == 5
               && day.GetProperty("to").GetDateTimeOffset() == exact.GetProperty("to").GetDateTimeOffset()
               && day.GetProperty("from").GetDateTimeOffset() == exact.GetProperty("from").GetDateTimeOffset().AddHours(24)
               && day.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 20
               && json.GetProperty("quotaSummary").GetProperty("replayPending").GetBoolean()
               && exact.GetProperty("accountScope").GetString() == "unassigned"
               && exact.GetProperty("to").GetDateTimeOffset() == json.GetProperty("generatedAt").GetDateTimeOffset()
               && exact.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 20
               && overlap.GetProperty("accountScope").GetString() == "all"
               && overlap.GetProperty("to").GetDateTimeOffset() == DateTimeOffset.Parse(end)
               && overlap.GetProperty("from").GetDateTimeOffset() == t3.RootElement.GetProperty("startsAt").GetDateTimeOffset()
               && overlap.GetProperty("selectedAccount").GetProperty("intersection").GetProperty("unavailable").GetBoolean(),
            "Native overview HTTP response lost scope, independent usage, or the T3 snapshot boundary.");
        using var invalid = await fixture.Client.GetAsync(new Uri(endpoint, "?tz=Not_A_Zone"));
        Expect(invalid.StatusCode == System.Net.HttpStatusCode.BadRequest, "Invalid time zone accepted as local.");
    }

    public static async Task OneSidedAndMissingEvidenceAreDifferentAsync()
    {
        await WithStoreAsync(CheckMissingEvidenceAsync);
        await WithStoreAsync(CheckRollingUsageAsync);
    }

    private static async Task CheckMissingEvidenceAsync(ClaudeCodeStore store, string root)
    {
        var from = Now.AddHours(-1);
        var turn = new ClaudeT3TurnRef("t3", "unknown-line", from, 90);
        var missing = await ClaudeT3Overlap.ReadAsync(store, [turn], from, Now, default);
        Expect(missing is ClaudeUnavailable { Unavailable: true, ReasonCode: "observations_missing" },
            "An unpopulated message-id map was presented as known zero overlap.");

        await ApplyAsync(store, root, "old", Usage("old", "older", from.AddMinutes(-1), 11));
        var t3Only = await ClaudeT3Overlap.ReadAsync(store, [turn], from, Now, default);
        Expect(t3Only is ClaudeOverlapTokens { Confirmed: 0, T3Only: 90, NativeOnly: 0, UnmatchedTurns: 1 },
            "An observed T3-only turn was not reported independently of the native ledger.");
        await ApplyAsync(store, root, "native", Usage("native", "native-only", from.AddSeconds(1), 75));
        var nativeOnly = await ClaudeT3Overlap.ReadAsync(store, [], from, Now, default);
        Expect(nativeOnly is ClaudeOverlapTokens { Confirmed: 0, T3Only: 0, NativeOnly: 75, UnmatchedTurns: 0 },
            "An observed empty T3 window was confused with a missing source.");
        var unreadable = await ClaudeT3Overlap.ReadAsync(store, null, from, Now, default);
        Expect(unreadable is ClaudeUnavailable { ReasonCode: "observations_missing" },
            "An unreadable T3 projection was treated as an empty projection.");
        var absent = await ClaudeT3Overlap.ReadAsync(store, [turn with { T3Tokens = null }], from, Now, default);
        Expect(absent is ClaudeOverlapTokens { MainAgent.T3Tokens: null, UnmatchedTurnsWithoutUsage: 1 },
            "An entirely unmetered T3 window was presented as a measured zero.");

        var reads = 0;
        var service = new ClaudeCodeAnalyticsService(store, Status, root, _ =>
            Task.FromResult<IReadOnlyList<ClaudeT3TurnRef>?>(++reads == 1 ? null : [turn]));
        var first = await service.GetOverviewAsync(Now);
        var recovered = await service.GetOverviewAsync(Now);
        Expect(first is { Rolling48HoursExact.Totals.TotalTokens: 86, Overlap.ClaudeTokens: ClaudeUnavailable }
               && recovered.Overlap!.ClaudeTokens is ClaudeOverlapTokens { T3Only: 90 },
            "A T3 read failure must not suppress native usage or be cached as evidence.");
    }

    private static async Task CheckRollingUsageAsync(ClaudeCodeStore store, string root)
    {
        var from = Now.AddHours(-48);
        var pending = false;
        var service = new ClaudeCodeAnalyticsService(store,
            () => Status() with { TranscriptScanPending = pending }, root);
        var empty = await service.GetOverviewAsync(Now);
        Expect(empty.Rolling48HoursExact is { Status: "empty", Totals: null },
            "An empty ledger should not invent measured tokens.");
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var school = Guid.NewGuid();
        var personal = Guid.NewGuid();
        var a = ClaudeCodeTranscriptParser.OwnerHash(school.ToString())!;
        var b = ClaudeCodeTranscriptParser.OwnerHash(personal.ToString())!;
        var config = Path.Combine(profile, "config.json");
        Task Current(Guid id) => File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { lastKnownAccountUuid = id }));
        foreach (var id in new[] { school, personal })
            Directory.CreateDirectory(Path.Combine(profile, "claude-code-sessions", id.ToString()));
        static ClaudeTranscriptRecord Owner(string session, string key) =>
            new(ClaudeTranscriptKind.SessionOwner, session, null) { OwnerAccount = key };

        // Opposite switches in two sessions: the total per account is identical,
        // but the per-model components and subagent ownership are not.
        var first = Usage("left", "start", from, 1, 2, 5, 3) with { CacheWrite1hTokens = 4 };
        await ApplyAsync(store, root, "left", Owner("left", a),
            Usage("left", "before", from.AddMilliseconds(-1), 900), first,
            Usage("left", "child", from.AddMinutes(1), 7) with { IsSidechain = true },
            Owner("left", b), Usage("left", "p2", from.AddHours(2), 18) with { Model = "claude-sonnet-5-5" });
        await ApplyAsync(store, root, "right", Owner("right", b),
            Usage("right", "p1", from.AddMinutes(1), 17), Owner("right", a),
            Usage("right", "s2", Now.AddMilliseconds(-1), 13) with { Model = "claude-sonnet-5-5" },
            Usage("right", "end", Now, 1000), Usage("right", "future", Now.AddSeconds(30), 2000));
        await ApplyAsync(store, root, "restored-copy", Owner("left", a), first);
        await ApplyAsync(store, root, "unknown", Usage("unknown", "no-owner", Now.AddHours(-24), 3));
        var before = await store.GetMessagesAsync(from.AddDays(-1), Now.AddDays(1));
        var undecided = await service.GetOverviewAsync(Now, accountScope: "unassigned");
        Expect(undecided.Rolling48HoursExact is { Totals: { TotalTokens: 73, Messages: 6 } },
            "Before an event-level attribution decision, every response stays unassigned.");
        await store.RefreshAttributionAsync(new ClaudeAttributionOptions(false), 100, default);
        await Current(school);
        var all = await service.GetOverviewAsync(Now);
        var local = all.Rolling48HoursExact!;
        Expect(all.Rolling24HoursExact is { Totals: { TotalTokens: 16, Messages: 2 },
                   Accounts.Count: 2, UnassignedTotals.TotalTokens: 3 } day
               && day.From == Now.AddHours(-24) && day.To == Now && day.GeneratedAt == local.GeneratedAt,
            "The 24-hour interval must use its own inclusive start but share the 48-hour exclusive end.");
        Expect(local.From == from && local.To == Now && local.GeneratedAt == all.GeneratedAt
               && local is { Status: "observed", AccountScope: "all", Accounts.Count: 3,
                   Totals: { Messages: 6, TotalTokens: 73, SubagentMessages: 1, SubagentTokens: 7 },
                   UnassignedTotals.TotalTokens: 3 }
               && local.Accounts.Sum(item => item.Totals.TotalTokens) == 73
               && local.Models.Sum(item => item.Totals.TotalTokens) == 73
               && all.Periods.Select(period => period.Key).SequenceEqual(["today", "yesterday", "7d", "30d", "lifetime"]),
            "Rolling use must count the start once, exclude the end and the future, and preserve all five periods.");
        var fullKey = all.AccountModels.Single(row => row.IsCurrent).AccountKey;
        await service.SetBudgetsAsync(41, 82, accountKey: fullKey);
        await service.RecordFiveHourCalibrationAsync(12.3, Now.AddMilliseconds(-1), accountKey: fullKey);
        var current = await service.GetOverviewAsync(Now, accountScope: "current", range: "48h");
        var named = await service.GetOverviewAsync(Now, accountScope: a);
        Expect(current.AccountScope == fullKey && named.AccountScope == fullKey && fullKey.Length == 64
               && current.Rolling24HoursExact is { Totals.TotalTokens: 13, Accounts.Count: 1 } today
               && today.AccountScope == fullKey && today.Models.Single().Model == "claude-sonnet-5-5"
               && current.Budgets == new ClaudeBudgets(41, 82) && current.FiveHour.ReadingPercent == 12.3
               && current.Rolling48HoursExact is { Status: "partial", Totals: { TotalTokens: 35, Messages: 3 },
                   Accounts.Count: 1, UnassignedTotals.TotalTokens: 3 } selected
               && selected.Accounts.Single().AccountKey == fullKey
               && selected.Models.Single(row => row.Model == "claude-opus-5-5").Totals
                  == new ClaudeExactTotals(2, 8, 2, 3, 4, 5, 1, 7)
               && selected.Totals == named.Rolling48HoursExact!.Totals
               && current.Overlap!.SelectedAccount is { Native.TotalTokens: 35, Intersection.Unavailable: true },
            "Organization evidence, calibration, cache components or 16-to-64 identity resolution changed.");
        await Current(personal);
        var other = await service.GetOverviewAsync(Now, accountScope: "current", range: "48h");
        Expect(other.AccountScope != fullKey && other.AccountScope.StartsWith(b, StringComparison.Ordinal)
               && other.Rolling24HoursExact is { Totals: null, Status: "partial" }
               && other.Rolling48HoursExact is { Totals: { TotalTokens: 35, Messages: 2, SubagentTokens: 0 } } switched
               && switched.Models.Single(row => row.Model == "claude-sonnet-5-5").Totals.TotalTokens == 18
               && other.Budgets.FiveHourUsd is null && other.FiveHour.ReadingPercent is null
               && other.Overlap!.SelectedAccount!.AccountScope == other.AccountScope,
            "Current-account switching reassigned historical responses or inherited another account's settings.");
        var unassigned = await service.GetOverviewAsync(Now, accountScope: "unassigned");
        var missing = await service.GetOverviewAsync(Now, accountScope: a[..10]);
        var invalidFull = await service.GetOverviewAsync(Now, accountScope: a + new string('0', 48));
        Expect(unassigned.Rolling48HoursExact is { Totals.TotalTokens: 3, Accounts.Count: 1 }
               && invalidFull.Rolling48HoursExact is { Status: "unavailable", Totals: null }
               && missing.Rolling48HoursExact is { Status: "unavailable", Totals: null },
            "An unresolved or abbreviated identity must not be treated as a named or all-device account.");
        pending = true;
        var scanning = await service.GetOverviewAsync(Now);
        Expect(scanning is { Rolling48HoursExact: { Status: "partial", Totals.TotalTokens: 73 },
                   Overlap.ClaudeTokens: ClaudeUnavailable }, "Replay must retain the observed lower bound.");
        var after = await store.GetMessagesAsync(from.AddDays(-1), Now.AddDays(1));
        Expect(before.Select(row => row with { AccountHash = null, AttributionEvidence = null })
                .SequenceEqual(after.Select(row => row with { AccountHash = null, AttributionEvidence = null })),
            "Attribution or reading changed the original response ledger.");
        var legacy = JsonSerializer.SerializeToNode(all, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        legacy.Remove("rolling48HoursExact");
        legacy.Remove("rolling24HoursExact");
        legacy.Remove("quotaSummary");
        foreach (var row in legacy["accountModels"]!.AsArray()) row!.AsObject().Remove("quota");
        Expect(legacy.Deserialize<ClaudeCodeOverview>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            is { Rolling48HoursExact: null, Rolling24HoursExact: null, QuotaSummary: null, Periods.Count: 5 },
            "Existing JSON now requires a new usage or quota field.");
        pending = false;
        await ApplyAsync(store, root, "zero", Usage("zero", "measured", Now.AddHours(52), 0));
        Expect((await service.GetOverviewAsync(Now.AddHours(53))).Rolling48HoursExact
                is { Status: "observed", Totals: { Messages: 1, TotalTokens: 0 } },
            "A measured zero should not be confused with an empty interval.");
    }

    public static Task LinkedSpansRequireFullAgreementAsync() => WithStoreAsync(async (store, root) =>
    {
        var start = Now.AddHours(-1);
        await ApplyAsync(store, root, "s1",
            Usage("s1", "exact", start, 40),
            Usage("s1", "mismatch", start.AddMinutes(1), 100),
            Usage("s1", "missing", start.AddMinutes(2), 60),
            Usage("s1", "near", start.AddMinutes(3), 1000),
            Usage("s1", "partial", start.AddMinutes(4), 35),
            Usage("s1", "native-only", start.AddMinutes(5), 20));

        var result = await ClaudeT3Overlap.ReadAsync(store,
            [
                new("s1", "line-exact", start.AddSeconds(1), 40),
                new("s1", "line-mismatch", start.AddMinutes(1).AddSeconds(1), 76),
                new("s1", "line-missing", start.AddMinutes(2).AddSeconds(1), null),
                new("s1", "line-near", start.AddMinutes(3).AddSeconds(1), 1009),
                new("s1", "line-partial", start.AddMinutes(4).AddSeconds(1), 35) { UsageIsPartial = true },
                new("t3-only", "line-unseen", start.AddMinutes(5).AddSeconds(1), 29)
            ], start, Now, default);
        Expect(result is ClaudeOverlapTokens
            {
                Confirmed: 40, NativeOnly: 20, T3Only: 29, MatchedTurns: 5, UnmatchedTurns: 1,
                Unverified:
                {
                    T3MissingUsage: { Spans: 2, NativeTokens: 95 },
                    Mismatched: { Spans: 2, NativeTokens: 1100, T3Tokens: 1085, Threshold: "1%", AboveThresholdSpans: 1 }
                }
            },
            "A linked span with missing or unequal counters must stay unverified, including a difference under 1%.");
        Expect(result is ClaudeOverlapTokens
               {
                   MainAgent: { NativeTokens: 1255, NativeOnly: 20, T3Tokens: 1189, NativeMessages: 6,
                       NativeOnlyMessages: 1, ConfirmedMessages: 1 },
                   Unverified.T3MissingUsage: { T3Tokens: 35, SpansWithoutUsage: 1, NativeMessages: 2 }
               }, "Partially known T3 use or the main-agent counts disappeared from the balance.");
        var edge = await ClaudeT3Overlap.ReadAsync(store, [], start.AddTicks(1), start.AddMinutes(1).AddTicks(1), default);
        Expect(edge is ClaudeOverlapTokens { MainAgent: { NativeTokens: 100, NativeMessages: 1 } },
            "Ledger milliseconds were incorrectly compared to a sub-millisecond projection boundary.");
    });

    public static Task RefusalLedgerDoesNotChangeAsync() => WithStoreAsync(async (store, root) =>
    {
        var legacy = new ClaudeTranscriptRecord(ClaudeTranscriptKind.LimitHit, "s", Now)
        {
            MessageKey = "legacy", LimitKind = "weekly",
            Text = "You've hit your usage limit |" + Now.AddHours(3).ToUnixTimeSeconds()
        };
        await ApplyAsync(store, root, "s", legacy);
        await store.InitializeAsync();
        Expect((await store.GetLimitEventsAsync()).Single().ResetsAt == Now.AddHours(3),
            "A stored notice lost the reset available in its own text.");

        var structured = legacy with { LimitType = "seven_day_overage_included", LimitResetsAt = Now.AddDays(2) };
        await ApplyAsync(store, root, "s", structured);
        await ApplyAsync(store, root, "s", structured with { LimitResetsAt = Now.AddDays(3) });
        var current = (await store.GetLimitEventsAsync()).Single();
        Expect(current.Kind == "weekly" && current.LimitType == "seven_day_overage_included"
               && current.ResetsAt == Now.AddDays(2),
            "The first structured reset and raw weekly type must be visible without overwriting the original event.");

        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM cc_limit_events
            WHERE event_key = 'legacy' AND resets_at IS NULL AND limit_type IS NULL;
            """;
        Expect(Convert.ToInt32(await command.ExecuteScalarAsync()) == 1,
            "A legacy exact-ledger row was modified on replay.");
    });

    public static Task SideCallsStaySeparateAsync() => WithStoreAsync(async (store, root) =>
    {
        var projects = new[] { Path.Combine(root, "original"), Path.Combine(root, "copy") };
        var files = projects.Select(project =>
            Path.Combine(project, "p", "fixture-side-session", "subagents", "model-calls", "calls.jsonl.record")).ToArray();
        var attempt = SideCall(Now, "cache-keepwarm", "claude-opus-5-5");
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, attempt + "\n" + SideCall(Now.AddSeconds(1), "cache-keepwarm", null) + "\n");
        }
        await using var collector = new ClaudeCodeCollector(store, projects);
        await collector.ScanAsync();
        var calls = await store.GetSideCallsAsync(Now.AddMinutes(-1), Now.AddMinutes(1));
        Expect(calls.Count == 1 && calls[0] is { SessionKey.Length: 10, Plugin: "cache-keepwarm", Model: "claude-opus-5-5" },
            "One attempt should survive its copied log and its later empty sent row.");

        await File.AppendAllTextAsync(files[0], SideCall(Now.AddSeconds(2), null, "claude-sonnet-5-5"));
        await collector.ScanAsync();
        Expect((await store.GetSideCallsAsync(Now, Now.AddMinutes(1))).Count == 1,
            "The side-call scan saved an incomplete trailing line.");
        await File.AppendAllTextAsync(files[0], "\n");
        await collector.ScanAsync();
        await collector.RescanAllAsync();
        calls = await store.GetSideCallsAsync(Now, Now.AddMinutes(1));
        Expect(calls.Count == 2 && calls[1] is { Plugin: null, Model: "claude-sonnet-5-5" },
            "A valid appended tool attempt with no plugin must be observed once.");
        Expect((await store.GetTotalsAsync()).Messages == 0, "Side calls leaked into the exact usage ledger.");
    });

    private static object T3Usage(long input, long output) => new
    {
        usageScope = "main_agent", usageStatus = "complete",
        inputTokens = input, outputTokens = output, cachedInputTokens = input / 2, cacheCreationTokens = input / 4
    };

    private static ClaudeTranscriptRecord Usage(string session, string message, DateTimeOffset at,
        long input, long output = 0, long read = 0, long write = 0) =>
        new(ClaudeTranscriptKind.Usage, session, at)
        {
            MessageKey = message, RecordUuid = "line-" + message, Model = "claude-opus-5-5",
            InputTokens = input, OutputTokens = output, CacheReadTokens = read, CacheWrite5mTokens = write
        };

    private static string SideCall(DateTimeOffset at, string? plugin, string? model) =>
        JsonSerializer.Serialize(new
        {
            type = "attachment", sessionId = "fixture-side-session", timestamp = at,
            attachment = new { type = "model_call", plugin, source = "fixture", sent = new { model } }
        });

    private static Task ApplyAsync(ClaudeCodeStore store, string root, string session, params ClaudeTranscriptRecord[] records) =>
        store.ApplyAsync(Path.Combine(root, session + ".jsonl"), session, "p", false, records, 1, 1, Now);

    private static ClaudeCodeCollectorStatus Status() => new("ready", [], 0, Now, Now, 0, null);

    private static async Task WithStoreAsync(Func<ClaudeCodeStore, string, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-claude-overlap", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await test(store, root);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Expect(bool check, string message)
    {
        if (!check) throw new InvalidOperationException(message);
    }
}
