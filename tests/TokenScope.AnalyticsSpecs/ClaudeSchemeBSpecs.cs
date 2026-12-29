using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Hosting;
using static ClaudeForecastNativeSpecs;
using static TokenScope.Core.ClaudeCode.ClaudeQuotaScopes;

public static class ClaudeSchemeBSpecs
{
    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    public static async Task RunAsync()
    {
        var f = await Source.CreateAsync();
        try
        {
            await ExerciseAsync(f);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(f.Root, recursive: true);
        }
    }

    private static async Task ExerciseAsync(Source f)
    {
        var tracker = new SnapshotRevisionTracker("claude-test");
        f.Store.AttachRevisionTracker(tracker);
        f.Signals.Store.AttachRevisionTracker(tracker);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var personal = Guid.NewGuid().ToString();
        var org = Guid.NewGuid().ToString();
        var second = ClaudeQuotaSignalKeys.Digest(personal);
        var folder = Directory.CreateDirectory(Path.Combine(f.Root, "second")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "backups"));
        await File.WriteAllTextAsync(Path.Combine(f.Home, "userdata", "settings.json"),
            JsonSerializer.Serialize(new { providerInstances = new {
                fixture = new { driver = "claudeAgent", config = new { homePath = f.Folder } },
                alternate = new { driver = "claudeAgent", config = new { homePath = folder } }
            }}));

        void Write(string directory, string actor, string organization, string plan, int used)
        {
            var profile = new { accountUuid = actor, organizationUuid = organization, organizationType = plan,
                organizationRateLimitTier = "fixture_tier", profileFetchedAt = at.AddHours(-3).ToUnixTimeMilliseconds() };
            foreach (var backup in new[] { true, false })
            {
                var file = backup ? "backups/.claude.json.backup.1" : ".claude.json";
                var cached = new { accountUuid = actor, fetchedAtMs = at.AddMinutes(backup ? -90 : -2).ToUnixTimeMilliseconds(),
                    utilization = new { limits = new object[] {
                        new { kind = "session", is_active = true, percent_precise = used, resets_at = at.AddHours(2) },
                        new { kind = "weekly_all", is_active = true, percent_precise = used, resets_at = at.AddDays(3) },
                        new { kind = "weekly_scoped", is_active = true, percent_precise = 90, resets_at = at.AddDays(4),
                            scope = new { model = new { display_name = "Opus" } } }
                    }}};
                File.WriteAllText(Path.Combine(directory, file), JsonSerializer.Serialize(new
                    { oauthAccount = profile, cachedUsageUtilization = cached }));
            }
        }
        Write(f.Folder, f.Actor, f.Organization, "claude_enterprise", 20);
        Write(folder, personal, org, "claude_max", 65);

        ClaudeTranscriptRecord Usage(string key, string fields, DateTimeOffset? when = null, string model = "claude-opus-5-5") =>
            ClaudeCodeTranscriptParser.Parse("""{"type":"assistant","timestamp":""" + JsonSerializer.Serialize(when ?? at.AddMinutes(-4))
                + ""","message":{"id":""" + JsonSerializer.Serialize(key) + ""","model":""" + JsonSerializer.Serialize(model)
                + ""","usage":{"input_tokens":3,"output_tokens":1,"cache_read_input_tokens":4,""" + fields + "}}}", "session")!;
        const string split = """
            "cache_creation_input_tokens":12,"cache_creation":{"ephemeral_5m_input_tokens":5,"ephemeral_1h_input_tokens":7}
            """;
        const string grown = """
            "cache_creation":{"ephemeral_5m_input_tokens":8,"ephemeral_1h_input_tokens":9}
            """;
        const string total = """
            "cache_creation_input_tokens":12
            """;
        const string mismatch = """
            "cache_creation_input_tokens":12,"cache_creation":{"ephemeral_5m_input_tokens":5,"ephemeral_1h_input_tokens":8}
            """;
        var owner = new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, "session", null)
        {
            OwnerAccount = f.Account[..16], OwnerOrganization = ClaudeCodeTranscriptParser.OwnerHash(f.Organization)
        };
        Task Apply(params ClaudeTranscriptRecord[] records) => f.Store.ApplyAsync(Path.Combine(f.Projects, "session.jsonl"),
            "session", "fixture", false, [owner, .. records], 100, 100, at,
            new ClaudeReadContext(f.Projects, null, true), default);
        Task Attribute() => f.Store.RefreshAttributionAsync(new ClaudeAttributionOptions(false), 100, default);
        var ready = new ClaudeCodeCollectorStatus("watching", [], 1, at, at, 0, null);
        Task<ClaudeSchemeBSnapshot> Read(ClaudeCodeCollectorStatus? status = null, DateTimeOffset? time = null) =>
            ClaudeSchemeBService.ProjectAsync(f.Store, status ?? ready, f.Signals, time ?? at, default);

        var first = Usage("stream", split);
        await Apply(first);
        Check(tracker.Capture().InputRevisions.Claude == 1 && await f.CountAsync(
            "SELECT COUNT(*) FROM cc_write_evidence_v1 WHERE write_5m_tokens=5 AND write_1h_tokens=7") == 1,
            "Evidence was lost before attribution.");
        Check((await Read()).Unassigned48h == 20, "Unassigned usage vanished without a binding.");
        await Attribute();
        foreach (var key in new[] { f.Account, f.Account[..16] })
            Check((await f.Analytics.GetTimelineAsync(1, 1, generatedAt: at, accountScope: key)).Series.Single().TotalTokens == 20,
                "A native hash required an initial quota poll.");
        await f.Signals.RunOnceAsync();
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = f.Store.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            await using var tx = db.BeginTransaction(deferred: true);
            var directoryView = f.Signals.Store.CapturePools().Decisions;
            var accounts = new[] { f.Account[..10], second[..10] };
            var swapped = directoryView.ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                Account = pair.Value.Account == accounts[0] ? accounts[1] :
                    pair.Value.Account == accounts[1] ? accounts[0] : null
            });
            foreach (var days in new[] { 1, 14 })
            foreach (var bound in new[] { 1, 2001 })
            {
                var from = at.AddDays(-days);
                var both = await ClaudeQuotaSignalStore.ReadHistoriesAsync(db, tx, accounts[0], accounts[1],
                    from, at, bound, swapped, default);
                foreach (var account in accounts)
                {
                    var expected = await ClaudeQuotaSignalStore.GetReadingsAsync(db, tx,
                        new(account, From: from, To: at, Limit: bound), swapped, true, default);
                    Check(expected.Count > 0 && both[account].SequenceEqual(expected)
                        && both[account].All(r => r.AccountHash == account),
                        "The shared history crossed a resolved account, its limit, or the stable ordering.");
                }
            }
            var isolated = swapped.ToDictionary(pair => pair.Key, pair => pair.Value with
                { Account = pair.Value.Account == accounts[0] ? "third" : null });
            var otherOnly = await ClaudeQuotaSignalStore.ReadHistoriesAsync(db, tx, accounts[0], accounts[1],
                at.AddDays(-1), at, 2001, isolated, default);
            Check(otherOnly.Count == 2 && otherOnly.Values.All(rows => rows.Count == 0),
                "An unrelated or unresolved reading leaked into a visible history.");
            var none = await ClaudeQuotaSignalStore.ReadHistoriesAsync(db, tx, null, null,
                at.AddDays(-1), at, 10, swapped, default);
            Check(none.Count == 0, "Unresolved identities must not read a combined history.");
            var cutoff = at.AddMinutes(-2);
            var left = await ClaudeQuotaSignalStore.ReadHistoriesAsync(db, tx, accounts[0], null,
                cutoff.AddDays(-1), cutoff, 2001, swapped, default);
            var right = await ClaudeQuotaSignalStore.ReadHistoriesAsync(db, tx, null, accounts[0],
                cutoff, cutoff.AddDays(1), 2001, swapped, default);
            Check(left.Count == 1 && right.Count == 1 && left[accounts[0]].All(r => r.ObservedAt < cutoff)
                && right[accounts[0]].Any(r => r.ObservedAt == cutoff), "The cutoff must belong to the later slice.");
        }
        var initial = await Read();
        var school = initial.Accounts[0];
        var other = initial.Accounts[1];
        Check(school.Slot == "school" && school.AccountKey == f.Account[..16] && other.Slot == "personal"
            && other.AccountKey == second[..16], "The side-by-side account bindings disagree.");
        Check(school.Models48h.Single().Components == new ClaudeSchemeBComponents(3, 4, 5, 7, 0, 1)
            && school.Exact48h == 20 && other.Exact48h == 0 && other.Models48h.Length == 0,
            "Delayed attribution lost a write split or leaked it to another account.");
        Check(school.Flow.Length is 60 or 61 && school.Flow.Count(x => x.Exact == 0) == school.Flow.Length - 1
            && school.Flow.Single(x => x.From <= at.AddMinutes(-4) && at.AddMinutes(-4) < x.To).Exact == 20 && school.Flow[^1].To == at, "Minute cut or confirmed zeros changed.");
        Check((await Read(ready with { LastScanAt = at.AddMinutes(-2) })).Accounts[0].Flow[^1]
            is { Exact: null, Gap: "collector_lag" }, "Missing flow was filled with zero.");
        Check(school.Pools.Single(p => p.Scope == FiveHour).RemainingPercent == 80
            && other.Pools.Single(p => p.Scope == FiveHour).RemainingPercent == 35
            && school.Pools.Single(p => p.Scope == WeeklyScoped).RemainingPercent == 10,
            "Account percentages or the model-only weekly constraint were merged.");
        Check(school.Bottlenecks.Single(x => x.Family == "opus") is { RemainingPercent: 10, LimitingPoolKeys.Length: 1 }
            && school.Bottlenecks.Where(x => x.Family != "opus").All(x => x is
                { RemainingPercent: 80, LimitingPoolKeys.Length: 2, ApplicablePoolKeys.Length: 2 })
            && ClaudeSchemeBService.Bottlenecks(school.Pools.Where(x => x.Scope != WeeklyAll).ToArray())
                .All(x => x is { RemainingPercent: null, LimitingPoolKeys.Length: 0, Gap: "pool_unavailable" }),
            "The minimum, tie set or necessary-pool gap is wrong.");
        // Every limit runs out by its own reading. The answer as a whole is due again with the first of them.
        Check(school.Pools.Concat(other.Pools).All(p => p.ValidUntil == ClaudeSchemeBService.Expires(p))
            && school.Pools.Concat(other.Pools).Min(p => p.ValidUntil) == initial.ValidUntil, "The answer and its limits disagree about their time.");
        Check(initial.ValidUntil == at.AddMinutes(13) && school.History.Length >= 3
            && school.History.SequenceEqual(school.History.OrderBy(x => x.ObservedAt)), "Invalid expiration or history order.");
        var chart = LocalDashboardHost.ProjectClaudeOverviewQuota(initial);
        Check(chart.Lines.Any(l => l.Pool is { Slot: "school", Scope: FiveHour })
            && chart.Lines.Any(l => l.Pool is { Slot: "personal", Scope: FiveHour })
            && chart.Lines.Any(l => l.Pool is { Slot: "school", Scope: WeeklyScoped, Model: not null })
            && chart.Lines.All(l => l.Pool?.Slot ==
                initial.Accounts.Single(a => a.ScopeKey == l.ScopeKey).Slot),
            "History must carry its own slot, scope and model on the first frame.");
        var withoutCurrent = LocalDashboardHost.ProjectClaudeOverviewQuota(initial with
            { Accounts = [school with { Pools = [] }] });
        Check(withoutCurrent.Lines.Any(l => l.Pool is { Slot: "school", Scope: WeeklyScoped, Model: null }),
            "A retired pool lost its historical scope.");
        var stale = await Read(time: at.AddMinutes(14));
        Check(stale.Accounts.SelectMany(x => x.Pools).All(x => x is { State: "stale", FullPercent: null, RemainingPercent: null })
            && stale.ValidUntil is null, "Stale percentages were published as live.");
        Check(stale.Accounts[0].Bottlenecks.Single(x => x.Family == "opus") is
                { RemainingPercent: null, LastRemainingPercent: 10, Gap: "stale", LimitingPoolKeys.Length: 1 }
            && stale.Accounts[0].Bottlenecks.Where(x => x.Family != "opus").All(x => x is
                { RemainingPercent: null, LastRemainingPercent: 80, Gap: "stale", LimitingPoolKeys.Length: 2 })
            && school.Bottlenecks.All(x => x.LastRemainingPercent is null), "The last bottleneck was lost or passed for the current one.");

        var labels = await f.Signals.Store.GetAccountLabelsAsync();
        var directory = new ClaudeAccountAliasResolver(f.Signals.Store.ForecastBindings, labels);
        var views = ClaudeQuotaSignalReader.Accounts(f.Signals.GetStatus().Configs, await f.Signals.Store.GetCountsAsync(), labels);
        foreach (var alias in new[] { " SCHOOL ", "机构", f.Account, f.Account[..16], f.Account[..10] })
        {
            Check(directory.Resolve(alias) == new ClaudeAccountSelection(f.Account, f.Account[..16], f.Account[..10], "school", null)
                && ClaudeQuotaSignalReader.ResolveAccount(alias, views) == (f.Account[..10], null)
                && (await f.Analytics.GetTimelineAsync(1, 1, generatedAt: at, accountScope: alias)).Series.Single().TotalTokens == 20
                && await ClaudeQuotaSignalStore.ReadCapacityAsync(f.Signals, alias, default) is ClaudeCapacityCard card
                && card.Account.AccountKey == f.Account[..10], "Selectors disagree across readers.");
        }
        Check(directory.Resolve("个人").Account64 == second && directory.Resolve("no-such-account").Gap == "missing_account",
            "Named account lookup guessed a principal.");
        var invalid = new ClaudeAccountAliasResolver(f.Signals.Store.ForecastBindings,
            new Dictionary<string, string> { [f.Account] = "个人" });
        Check(invalid.Resolve("school").Gap == "ambiguous_account" && invalid.Resolve("personal").Account64 is null,
            "A label conflict picked one slot.");
        var ids = new ClaudeQuotaIdentities();
        ids.Register(ClaudeIdentityKind.Account, f.Account);
        ids.Register(ClaudeIdentityKind.Account, f.Account[..10] + new string('0', 54));
        var collision = new ClaudeAccountAliasResolver(new(ids.Freeze(), [], null), new Dictionary<string, string>());
        Check(collision.Resolve(f.Account).Gap == "key_collision" && collision.Resolve(f.Account[..10]).Account16 is null,
            "A colliding account key survived.");
        var revision = tracker.Capture();
        await Apply(first);
        await Attribute();
        await f.Signals.RunOnceAsync();
        Check(tracker.Capture() == revision, "Unchanged ledger or signal replay advanced the revision.");

        try
        {
            await Apply(first with { MessageKey = "rollback" }, first with { MessageKey = "broken", Model = null });
            throw new InvalidOperationException("Expected an invalid ledger row to abort the transaction.");
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 1299) { }
        Check(tracker.Capture() == revision && await f.CountAsync(
            "SELECT COUNT(*) FROM cc_write_evidence_v1 WHERE message_key='rollback'") == 0,
            "Rollback left evidence or advanced the revision.");

        var bigger = Usage("stream", grown);
        await Apply(bigger, bigger, first);
        var updated = (await Read()).Accounts[0];
        Check(updated.Models48h.Single().Components == new ClaudeSchemeBComponents(3, 4, 8, 9, 0, 1)
            && updated.Exact48h == 25 && await f.CountAsync("SELECT COUNT(*) FROM cc_write_evidence_v1") == 2,
            "Streaming growth rewrote old evidence or selected a stale tuple.");
        await GuardAsync(f);
        await Apply(Usage("sum", total, at.AddHours(-48), "total-only"), Usage("bad", mismatch, model: "conflict"),
            Usage("future", split, at, "future"), Usage("outside", split, at.AddHours(-48).AddMilliseconds(-1), "outside"));
        await Attribute();
        var cut = (await Read()).Accounts[0];
        Check(cut.Exact48h == 65 && cut.Models48h.Length == 3
            && cut.Models48h.Where(x => x.Model is "total-only" or "conflict").All(x => x.Exact == 20
                && x.Components == new ClaudeSchemeBComponents(3, 4, 0, 0, 12, 1))
            && cut.Models48h.Single(x => x.Model == "conflict").Reasons.Contains("ttl_conflict"),
            "Unsplit write was counted twice or half-open range changed.");
        await f.Analytics.SetBudgetsAsync(90000, 100000, accountKey: f.Account);
        var after = await Read();
        Check(after.Accounts.SelectMany(x => x.Pools).All(x => x is { FullTokens: null, RemainingTokens: null }
            && x.ConversionReasons.Contains("missing_subscription_weights"))
            && after.Accounts[0].Pools.All(x => x.ConversionReasons.Contains("unsplit_write")),
            "A dollar budget or a price escaped as subscription capacity.");
        await Apply(Usage("sum", mismatch, at.AddHours(-48), "total-only"),
            Usage("unknown", split, model: "") with { IsSidechain = true });
        await Attribute();
        var ambiguous = (await Read()).Accounts[0];
        Check(ambiguous.Models48h.Single(x => x.Model == "total-only") is
                { Exact: 20, Components.CacheWriteUnsplit: 12 } sum && sum.Reasons.Contains("ttl_conflict")
            && ambiguous.Models48h.Single(x => x.Model is null) is { Exact: 20, Subagent: 20 },
            "Two matching write classifications multiplied usage or an unknown subagent disappeared.");
        var malformed = Usage("invalid", "\"cache_creation\":{\"ephemeral_5m_input_tokens\":5}");
        Check(malformed.Kind == ClaudeTranscriptKind.InvalidUsage, "A missing TTL counter was silently zeroed.");
        await Apply(malformed);
        Check((await Read()).Reasons.Contains("invalid_usage"), "Quarantined usage was hidden.");
        await LegacyAsync(f, at);
        await HttpAsync(f);
        await HistoryAsync(f, at);
        await PublicationAsync(initial);
        var path = Path.Combine(f.Folder, ".claude.json");
        var before = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, before.Replace("fixture_tier", "new_tier"));
        await f.Signals.RunOnceAsync();
        var changedPlan = (await Read()).Accounts[0];
        Check(changedPlan.ScopeKey != school.ScopeKey && changedPlan.Pools.All(p => p.RemainingPercent is null),
            "Changing tier reused an old pool.");
        f.WriteProfileOnly(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        await f.Signals.RunOnceAsync();
        var disconnected = await Read();
        Check(disconnected.Accounts[0] is { ScopeKey: null, AccountKey: null, Exact48h: null, Pools.Length: 0 }
            && disconnected.Accounts[1].AccountKey == second[..16] && disconnected.OtherAssigned48h > 0,
            "Unbinding borrowed another account or dropped the old machine facts.");
    }

    private static async Task LegacyAsync(Source f, DateTimeOffset at)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = f.Store.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        await db.OpenAsync();
        await ClaudeCodeStore.EnableWriteGuardsAsync(db, default);
        await using var tx = db.BeginTransaction();
        await using var seed = db.CreateCommand();
        seed.Transaction = tx;
        seed.CommandText = """
            INSERT INTO cc_messages (message_key,session_id,observed_at,model,input_tokens,output_tokens,
                cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,source_path,cost_usd)
            VALUES ('legacy','fixture',$at,'legacy-model',3,1,12,0,4,'fixture',98765);
            INSERT INTO cc_message_attribution(message_key,account,evidence,rules,updated_at)
            VALUES ('legacy',$account,'fixture','fixture',$at);
            """;
        seed.Parameters.AddWithValue("$at", ClaudeCodeStore.Format(at.AddMinutes(-5)));
        seed.Parameters.AddWithValue("$account", f.Account[..16]);
        await seed.ExecuteNonQueryAsync();
        var usage = await ClaudeCodeStore.ReadSchemeBUsageAsync(db, tx, at, f.Account[..16], at, [], default);
        var row = usage.Models.Single(x => x.Model == "legacy-model");
        Check(row.Exact == 20 && row.Components == new ClaudeSchemeBComponents(3, 4, 0, 0, 12, 1)
            && row.Reasons.Contains("legacy_ttl"), "A legacy compatibility column became proof of TTL.");
        await tx.RollbackAsync();
    }

    private static Task HttpAsync(Source f) => T3CodeSpecs.WithFixtureAsync(async fixture =>
    {
        await using var collector = new ClaudeCodeCollector(f.Store, [f.Projects]);
        fixture.Host.AttachClaudeQuotaSignals(f.Signals);
        fixture.Host.AttachClaudeCode(f.Store, collector, f.Desktop);
        var root = new Uri(fixture.Host.BaseUri!, "api/v1/claude/");
        async Task<HttpResponseMessage> Get(string path) => await fixture.Client.GetAsync(new Uri(root, path));
        using var denied = await Get("scheme-b");
        Check(denied.StatusCode == HttpStatusCode.Unauthorized, "Scheme B bypassed local authentication.");
        fixture.Authorize();
        using var bad = await Get("scheme-b?account=school");
        Check(bad.StatusCode == HttpStatusCode.BadRequest
            && (await bad.Content.ReadAsStringAsync()).Contains("invalid_query"), "Unexpected Scheme B parameters were accepted.");
        using var ok = await Get("scheme-b");
        var wire = await ok.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(wire);
        var rootJson = doc.RootElement;
        foreach (var headerKey in new[] { "schemaVersion", "bootId", "scopeEpoch", "snapshotSeq",
            "inputRevisions", "asOf", "validUntil", "coverage", "refreshState", "refreshPending", "reasons" })
            Check(rootJson.TryGetProperty(headerKey, out _), "Scheme B missing frozen Header key: " + headerKey);
        Check(ok.IsSuccessStatusCode && ok.Headers.CacheControl?.NoStore == true
            && rootJson.GetProperty("stage").GetString() == "A" && rootJson.GetProperty("schemaVersion").GetInt32() == 1
            && rootJson.GetProperty("snapshotSeq").GetInt64() > 0 && !rootJson.TryGetProperty("remainingPercent", out _)
            && rootJson.GetProperty("accounts")[0].GetProperty("alias").GetString() == "school"
            && rootJson.GetProperty("accounts")[0].GetProperty("accountKey").GetString() == f.Account[..16]
            && rootJson.GetProperty("accounts")[0].GetProperty("pools")[0].GetProperty("fullTokens").ValueKind == JsonValueKind.Null
            && !wire.Contains(f.Account) && !wire.Contains(f.Actor) && !wire.Contains(f.Root),
            "Scheme B header, account, privacy or null-capacity contract failed.");
        foreach (var route in new[] { "timeline?hours=1&bucketMinutes=1", "quota-signals?limit=2000" })
        {
            using var missing = await Get(route + "&account=missing");
            Check(missing.StatusCode == HttpStatusCode.BadRequest &&
                (await missing.Content.ReadAsStringAsync()).Contains("missing_account"), "Unresolved account broadened a query.");
            using var school = await Get(route + "&account=school");
            using var result = JsonDocument.Parse(await school.Content.ReadAsStringAsync());
            Check(school.IsSuccessStatusCode && result.RootElement.GetProperty(route.StartsWith("timeline") ? "series" : "rows")
                .GetArrayLength() > 0, "A legacy endpoint lost the canonical account.");
        }
    });

    private static async Task GuardAsync(Source f)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = f.Store.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        await db.OpenAsync();
        await ClaudeCodeStore.EnableWriteGuardsAsync(db, default);
        await using var command = db.CreateCommand();
        async Task Reject(string sql, string trigger)
        {
            command.CommandText = sql;
            try { await command.ExecuteNonQueryAsync(); }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 1811
                && ex.Message.Contains(trigger + " append-only", StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException("No trigger abort: " + trigger);
        }
        await Reject("UPDATE cc_write_evidence_v1 SET write_5m_tokens=6 WHERE message_key='stream';", "cc_write_evidence_v1_bu");
        await Reject("DELETE FROM cc_write_evidence_v1 WHERE message_key='stream';", "cc_write_evidence_v1_bd");
        await Reject("INSERT OR REPLACE INTO cc_write_evidence_v1 VALUES ('stream','split',5,7,0);", "cc_write_evidence_v1_bd");
        command.CommandText = """
            SELECT COUNT(*)=2 AND SUM(write_5m_tokens=5 AND write_1h_tokens=7)=1
                AND SUM(write_5m_tokens=8 AND write_1h_tokens=9)=1 FROM cc_write_evidence_v1;
            """;
        Check(await command.ExecuteScalarAsync() is 1L, "Append-only rejection changed the adopted evidence.");
    }

    private static async Task HistoryAsync(Source f, DateTimeOffset at)
    {
        var raw = await File.ReadAllBytesAsync(Path.Combine(f.Folder, ".claude.json"));
        var record = ClaudeQuotaSignalRecords.FromConfigSnapshot(ClaudeQuotaSignalParsers.ParseClaudeConfig(raw)!,
            "t3:fixture", null, at)!;
        var records = Enumerable.Range(0, 2001).Select(i =>
        {
            var stamp = at.AddHours(-1).AddSeconds(i);
            var key = "fixture-" + i;
            return new ClaudeQuotaRecord(record.Observation with { ObservationKey = key, ObservedAt = stamp },
                [record.Readings[0] with { ReadingKey = key, ObservationKey = key, ObservedAt = stamp }]);
        }).ToArray();
        await f.Signals.Store.InsertAsync(records);
        await f.Signals.RunOnceAsync();
        var view = await ClaudeSchemeBService.ProjectAsync(f.Store, new("ready", [], 1, at, at, 0, null), f.Signals, at, default);
        Check(view.Accounts[0] is { HistoryTruncated: true, History.Length: 2000 } school
            && school.History[0].ObservedAt >= at.AddHours(-1).AddSeconds(1)
            && school.History[^1].ObservedAt == at.AddMinutes(-2), "The oldest rather than newest history was kept.");

        // B1 regression: LastScanAt < at (e.g. 45s earlier between 60s idle watcher ticks) with a "missing"
        // non-existent root must still count as caught up (no false collector_lag).
        var missingRoot = new ClaudeRootStatus("fixture-missing", Path.Combine(f.Root, "missing-cfg"),
            Path.Combine(f.Root, "missing-projects"), [], false, "missing", 0, 0, 0, 0, 0, 0, null);
        var idleCaughtUp = await ClaudeSchemeBService.ProjectAsync(f.Store,
            new("watching", [], 1, at.AddSeconds(-45), at.AddSeconds(-45), 0, null) { Roots = [missingRoot] },
            f.Signals, at, default);
        Check(!idleCaughtUp.Accounts[0].Reasons.Contains("collector_lag")
            && idleCaughtUp.Accounts[0] is { Exact48h: not null, Partial48h: false },
            "Idle watching collector with LastScanAt < at or missing root falsely reported collector_lag.");
        var unread = await ClaudeSchemeBService.ProjectAsync(f.Store,
            new("watching", [], 1, at, at, 0, null) { Roots = [missingRoot with { State = "unreadable" }] }, f.Signals, at, default);
        Check(unread.Accounts[0] is { Exact48h: not null, Partial48h: true }, "A count without the logs of one folder was shown as the whole.");

        // B2 regression: inactive weekly_all (is_active=false) + surface weekly_oauth_apps must NOT
        // wipe out active five_hour bottlenecks across all 4 model families.
        var fiveHourPool = new ClaudeSchemeBPool("pk-5h", FiveHour, null, "t3", at, at.AddHours(5), 20, 100, 80, "active", ["unproven_transition"]);
        var inactiveWeekly = new ClaudeSchemeBPool("pk-wa", WeeklyAll, null, "t3", at, null, null, null, null, "inactive", ["unproven_transition"]);
        var surfaceOauth = new ClaudeSchemeBPool("pk-oa", "weekly_oauth_apps", null, "t3", at, at.AddDays(7), 10, 100, 90, "active", ["unproven_transition"]);
        var b2 = ClaudeSchemeBService.Bottlenecks([fiveHourPool, inactiveWeekly, surfaceOauth]);
        Check(b2.All(x => x.Gap is null && x.RemainingPercent == 80 && x.LimitingPoolKeys.SequenceEqual(["pk-5h"])),
            "Inactive weekly_all or surface weekly_oauth_apps falsely zeroed out active model bottlenecks.");

        // One limit whose reading grew old may be the tighter one. Conflicting readings say nothing about it.
        var weekly = new ClaudeSchemeBPool("pk-wa", WeeklyAll, null, "t3", at.AddMinutes(-20), at.AddDays(3), 95, null, null, "stale", []);
        Check(ClaudeSchemeBService.Bottlenecks([fiveHourPool, weekly]).All(x => x is
                { RemainingPercent: null, LastRemainingPercent: 5, Gap: "stale" } && x.LimitingPoolKeys.SequenceEqual(["pk-wa"]))
            && ClaudeSchemeBService.Bottlenecks([fiveHourPool, weekly with { State = "conflict" }]).All(x => x is
                { RemainingPercent: null, LastRemainingPercent: null, Gap: "pool_unavailable", LimitingPoolKeys.Length: 0 }), "An old weekly limit was dropped from the last bottleneck.");
        // A session that ended leaves the running week as the last known limit, or its own last reading if that was tighter.
        var ended = fiveHourPool with { State = "reset_pending", ResetAt = at.AddMinutes(-2), RemainingPercent = null };
        var running = weekly with { State = "active", RemainingPercent = 5 };
        Check(ClaudeSchemeBService.Bottlenecks([ended, running]).All(x => x is
                { RemainingPercent: null, LastRemainingPercent: 5, Gap: "stale" } && x.LimitingPoolKeys.SequenceEqual(["pk-wa"]))
            && ClaudeSchemeBService.Bottlenecks([ended with { UsedPercent = 97 }, running]).All(x => x is
                { RemainingPercent: null, LastRemainingPercent: 3 } && x.LimitingPoolKeys.SequenceEqual(["pk-5h"])), "The end of a session took the last limit away.");
        Check(weekly.ValidUntil is null && fiveHourPool.ValidUntil == at.AddMinutes(15)
            && (fiveHourPool with { ObservedAt = at.AddMinutes(-9) }).ValidUntil == at.AddMinutes(6)
            && (fiveHourPool with { ResetAt = at.AddMinutes(4) }).ValidUntil == at.AddMinutes(4), "A limit took over the time of another reading.");

        // M1 regression: JSON null cache_creation must NOT trigger ttl_conflict or record quarantine.
        const string nullCreationLine = """{"type":"assistant","sessionId":"s-null","timestamp":"2026-12-13T10:00:00Z","message":{"id":"m-null","model":"claude-opus-5-5","usage":{"input_tokens":5,"output_tokens":3,"cache_creation_input_tokens":12,"cache_creation":null}}}""";
        var parsedNull = ClaudeCodeTranscriptParser.Parse(nullCreationLine, "");
        Check(parsedNull is { Kind: ClaudeTranscriptKind.Usage, WriteSplitKind: "total_only", CacheWrite5mTokens: 12, CacheWrite1hTokens: 0 },
            "JSON null cache_creation falsely flagged ttl_conflict or invalidated the message.");
    }

    private static async Task PublicationAsync(ClaudeSchemeBSnapshot initial)
    {
        var tracker = new SnapshotRevisionTracker("test");
        int builds = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ClaudeSchemeBService(tracker, async (at, _) =>
        {
            if (Interlocked.Increment(ref builds) == 1)
            {
                first.SetResult();
                await release.Task;
            }
            return initial with { AsOf = at };
        }, default);
        var read = service.ReadAsync(default);
        await first.Task;
        var concurrent = service.ReadAsync(default);
        tracker.Advance(SnapshotSource.Claude);
        release.SetResult();
        var old = await read;
        Check(old == await concurrent && old.RefreshPending && old.InputRevisions.Claude == 0, "Publication relabeled old input.");
        var current = await service.ReadAsync(default);
        Check(current.SnapshotSeq > old.SnapshotSeq && current.InputRevisions.Claude == 1 && !current.RefreshPending
            && builds == 2 && current == await service.ReadAsync(default), "Single flight did not converge or cache.");

        // A limit runs out while the answer is built: the answer goes out with it. Then the ledger cannot be read:
        // the last answer stays, however old, and says so.
        var clock = new Clock(initial.ValidUntil!.Value.AddSeconds(-1));
        var failing = false;
        builds = 0;
        var generations = new SnapshotRevisionTracker("late");
        var late = new ClaudeSchemeBService(generations, (at, _) =>
        {
            builds++;
            if (failing) throw new IOException("The ledger is held.");
            clock.Now = clock.Now.AddSeconds(2);
            return Task.FromResult(initial with { AsOf = at });
        }, default, clock);
        var ranOut = await late.ReadAsync(default);
        Check(builds == 1 && ranOut.ValidUntil < clock.Now && ranOut.Accounts == initial.Accounts, "An answer was built anew because one limit ran out meanwhile.");
        failing = true;
        clock.Now = clock.Now.AddHours(1);
        var kept = await late.ReadAsync(default);
        Check(kept is { RefreshState: "failed", RefreshPending: false } && kept.Reasons.Contains("refresh_failed")
            && kept.Accounts == initial.Accounts, "A failed refresh emptied the answer.");

        // The account changes while the ledger still cannot be read. The answer of the one before must not go out under
        // the new generation: every page takes that generation for the account that is signed in now.
        generations.Advance(SnapshotSource.Claude, scopeChanged: true);
        var changed = await late.ReadAsync(default);
        Check(changed is { RefreshState: "failed", ScopeEpoch: 1 }
            && changed.Accounts.All(x => x is { ScopeKey: null, Pools.Length: 0, Exact48h: null }), "The numbers of the account before were kept for the next one.");
        // One second later: until then the same answer serves every page.
        failing = false;
        clock.Now = clock.Now.AddSeconds(1);
        var recovered = await late.ReadAsync(default);
        Check(recovered is { RefreshState: "ready", ScopeEpoch: 1 } && !recovered.Reasons.Contains("refresh_failed")
            && recovered.Accounts == initial.Accounts && recovered.AsOf > kept.AsOf, "The answer stayed failed after the ledger could be read again.");
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
