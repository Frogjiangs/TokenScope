using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.Analytics;
using TokenScope.Core.T3Code;

internal static class AntigravityObservationSpecs
{
    private const string PrivateLabel = "PRIVATE_ACCOUNT_CANARY";
    private const string PrivateModel = "PRIVATE_MODEL_CANARY";
    private const string PrivatePath = "PRIVATE_PATH_CANARY";
    private const string PoolLabel = "Shared · Native pool";

    public static async Task RunAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("tokenscope-ag-spec-");
        try
        {
            await GoogleBalanceAsync(scratch.FullName);
            var first = Path.Combine(scratch.FullName, "t3-first");
            var second = Path.Combine(scratch.FullName, "t3-second");
            var database = Path.Combine(scratch.FullName, "observations");
            await Configure(first);
            await Configure(second);
            var tracker = new SnapshotRevisionTracker("ag-spec");
            var store = new AntigravityObservationStore(database, tracker);
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-12);
            var t1 = t0.AddMinutes(5);
            var t2 = t0.AddMinutes(10);
            var reset = t0.AddHours(5);
            var analytics = new T3CodeAnalyticsService([first, second]);
            var worker = new AntigravityObservationWorker(analytics, store);
            var slot = AntigravityObservationStore.SourceSlot(first);
            var slot2 = AntigravityObservationStore.SourceSlot(second);
            Expect(slot != slot2 && slot == AntigravityObservationStore.SourceSlot(first + Path.DirectorySeparatorChar),
                "Source slots must follow the normalized configured roots.");

            await using var app = WebApplication.CreateSlimBuilder().Build();
            using var publisher = new AntigravityObservationPublisher(store, tracker);
            AntigravityObservationPublisher.Map(app, () => publisher);

            var cold = await Get(app);
            Expect(cold.NoStore && cold.Status == 200 && cold.Json.GetProperty("instances").GetArrayLength() == 0
                && Text(cold.Json, "coverage") == "unavailable" && cold.Json.GetProperty("refreshPending").GetBoolean(),
                "Cold read must expose an unavailable, pending snapshot without polling on GET.");

            await Cache(first, t0,
                Window("short", PoolLabel, 300, 20, reset),
                Window("long", PoolLabel, 10080, 0, reset),
                Window("unknown-duration", PoolLabel, null, 100, null),
                Window("id-must-not-backfill", " ", 300, 15, reset),
                Window("same-label-neighbor", "Other", 300, null, reset),
                Window("duration-mismatch", "Wrong duration", 60, 10, reset),
                Window("bad-percent", "Invalid percent", 300, 101, reset));
            await Cache(second, t0, Window("short", PoolLabel, 300, 91, reset));
            await worker.PollAsync(default);
            using var db = store.Open(slot, SqliteOpenMode.ReadWrite);
            var afterFirst = tracker.Capture().InputRevisions.Ag;
            Expect(afterFirst == 1 && Scalar(db, "SELECT count(*) FROM ag_quota_observation;") == 4,
                "Invalid windows were retained or independent window lengths were merged.");
            await worker.PollAsync(default);
            Expect(tracker.Capture().InputRevisions.Ag == afterFirst && Scalar(db, "SELECT count(*) FROM ag_pool_binding;") == 4,
                "Replaying a cache advanced the revision or duplicated a binding.");

            var initial = await Get(app);
            var instances = initial.Json.GetProperty("instances").EnumerateArray().ToArray();
            var rich = instances.Single(i => i.GetProperty("pools").GetArrayLength() == 4);
            var other = instances.Single(i => i.GetProperty("pools").GetArrayLength() == 1);
            var key = Text(rich, "instanceKey");
            Expect(key != Text(other, "instanceKey") && Percent(Pool(other, 18000)) == 91 && Percent(Pool(rich, 18000)) == 20,
                "Equal instance IDs in different roots were merged.");
            var richPools = rich.GetProperty("pools").EnumerateArray()
                .Where(p => Text(p, "poolName") == PoolLabel).ToArray();
            Expect(richPools.Length == 3 && richPools.All(p => Text(p, "groupName") == "Shared"
                && Text(p, "mappingSource") == "t3_cache_group_label"
                && p.GetProperty("fullTokens").ValueKind == JsonValueKind.Null
                && p.GetProperty("remainingTokens").ValueKind == JsonValueKind.Null),
                "Native window lengths and mapping metadata did not survive the HTTP projection.");
            Expect(Percent(Pool(rich, 604800)) == 0 && Percent(Pool(rich, null)) == 100
                && Text(Pool(rich, null).GetProperty("current"), "state") == "no_reset",
                "Zero, 100 and an unknown reset were conflated.");
            Expect(rich.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "ambiguous_pool")
                && !initial.Json.GetRawText().Contains("id-must-not-backfill", StringComparison.Ordinal),
                "A missing raw label was assigned a display fallback.");

            // Remove every invalid window: the three equal labels alone are not ambiguous.
            await Cache(first, t0, Window("short", PoolLabel, 300, 20, reset),
                Window("long", PoolLabel, 10080, 0, reset), Window("unknown-duration", PoolLabel, null, 100, null));
            await worker.PollAsync(default);
            var equal = (await Get(app, $"?instanceKey={key}")).Json.GetProperty("instances")[0];
            Expect(!equal.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "ambiguous_pool"),
                "Equal labels with distinct validated lengths were falsely quarantined.");
            Expect(tracker.Capture().InputRevisions.Ag == afterFirst, "Display-only change advanced the durable-input revision.");

            await Cache(first, t2, Window("short", PoolLabel, 300, 30, reset.AddSeconds(120)),
                Window("dup1", "Ambiguous", 300, 7, reset), Window("dup2", "Ambiguous", 300, 8, reset));
            await worker.PollAsync(default);
            var beforeLate = (await Get(app, $"?instanceKey={key}")).Json.GetProperty("instances")[0];
            Expect(beforeLate.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "ambiguous_pool")
                && beforeLate.GetProperty("pools").EnumerateArray().All(p => Text(p, "poolName") != "Ambiguous"),
                "A truly indistinguishable pair reached the ledger.");
            Expect(Text(Pool(beforeLate, 18000).GetProperty("transitions")[0], "kind") == "rise",
                "Exactly 120 seconds of reset jitter is not a reset change.");

            await Cache(first, t1, Window("short", PoolLabel, 300, 25, reset));
            await worker.PollAsync(default);
            var afterLate = (await Get(app, $"?instanceKey={key}")).Json.GetProperty("instances")[0];
            var chart = Pool(afterLate, 18000);
            var edges = chart.GetProperty("transitions").EnumerateArray().ToArray();
            Expect(edges.Length == 2 && edges.All(e => e.GetProperty("deltaPoints").GetDouble() == 5)
                && Percent(chart) == 30 && Scalar(db, "SELECT count(*) FROM ag_quota_transition;") == 3,
                "Late evidence did not replace the spanning edge in the read view while retaining the append-only facts.");

            await Cache(first, t1, Window("short", PoolLabel, 300, 26, reset));
            await worker.PollAsync(default);
            var conflict = Pool((await Get(app, $"?instanceKey={key}")).Json.GetProperty("instances")[0], 18000);
            var conflictPoint = conflict.GetProperty("history")[1];
            Expect(Text(conflictPoint, "state") == "conflict"
                && conflictPoint.GetProperty("usedPercent").ValueKind == JsonValueKind.Null
                && conflictPoint.GetProperty("resetAt").ValueKind == JsonValueKind.Null
                && conflict.GetProperty("transitions").GetArrayLength() == 2
                && conflict.GetProperty("transitions").EnumerateArray().All(e => Text(e, "kind") == "gap"),
                "Same-time contradictory observations did not split the projected history.");

            var t3 = t2.AddSeconds(30);
            using (var pinned = store.OpenSnapshot(tracker))
            {
                await Cache(first, t3, Window("short", PoolLabel, 300, 27, reset.AddSeconds(241)),
                    Window("same-label-neighbor", "Other", 300, 8, reset));
                await worker.PollAsync(default);
                var end = DateTimeOffset.UtcNow;
                var old = pinned.Project(end, t0, end, key, default, out var known);
                Expect(known && old.Instances.Single().Pools.Single(p => p.PoolName == PoolLabel && p.WindowSeconds == 18000)
                    .Current?.UsedPercent == 30 && pinned.Fence.InputRevisions.Ag < tracker.Capture().InputRevisions.Ag,
                    "A newer commit changed a pinned SQLite snapshot or reused its revision.");
                var pending = false;
                var accepted = tracker.TryPublish("ag-spec-pinned", pinned.Fence, (_, refresh) => pending = refresh);
                var newestFence = tracker.Capture();
                Expect(accepted && pending && tracker.TryPublish("ag-spec-pinned", newestFence, (_, _) => { })
                    && !tracker.TryPublish("ag-spec-pinned", pinned.Fence, (_, _) => { }),
                    "The fence failed to deliver an ahead-of-inputs refresh or allowed a later rollback.");
            }
            var narrow = await Get(app, $"?instanceKey={key}&from={UrlTime(t3)}&to={UrlTime(t3.AddSeconds(1))}");
            var latest = Pool(narrow.Json.GetProperty("instances")[0], 18000);
            var cut = latest.GetProperty("transitions").EnumerateArray().Single();
            Expect(Text(cut, "kind") == "reset_changed" && cut.GetProperty("deltaPoints").ValueKind == JsonValueKind.Null
                && latest.GetProperty("history").GetArrayLength() == 1
                && cut.GetProperty("from").GetDateTimeOffset() == t2,
                "121-second reset change or the edge crossing the lower query bound was dropped.");
            var beforeLatest = await Get(app, $"?instanceKey={key}&to={UrlTime(t2)}");
            Expect(Percent(Pool(beforeLatest.Json.GetProperty("instances")[0], 18000)) == 27,
                "A history range incorrectly changed the current point.");
            var same = await Get(app, $"?instanceKey={key}&to={UrlTime(t2)}");
            Expect(same.Json.GetProperty("snapshotSeq").GetInt64() == beforeLatest.Json.GetProperty("snapshotSeq").GetInt64(),
                "An unchanged cached response allocated a new sequence.");

            var overview = await LocalDashboardHost.ReadAntigravityOverviewAsync(
                store, tracker, DateTimeOffset.UtcNow, 1, default);
            Expect(overview.Balances.Count(b => b.Provider == "google" && b.UsedPercent == 27) == 1
                && overview.Balances.All(b => b.Model is null && b.Slot is null)
                && overview.Balances.Any(b => b.UsedPercent == 91)
                && overview.Lines.Select(line => line.ScopeKey).Distinct().Count() == 2
                && overview.RecordedThrough == t3,
                "Overview did not retain independent native quota pools and their durable watermark.");

            using (var aged = store.OpenSnapshot(tracker))
            {
                var staleAt = t3.AddMinutes(18);
                var stale = aged.Project(staleAt, t0, staleAt, key, default, out _).Instances.Single();
                var shortPool = stale.Pools.Single(p => p.PoolName == PoolLabel && p.WindowSeconds == 18000);
                var missingHistory = stale.Pools.Single(p => p.PoolName == "Other");
                Expect(shortPool.Current is null && shortPool.Reasons.Contains("stale")
                    && shortPool.History[^1].UsedPercent == 27
                    && missingHistory.History[0].State == "missing"
                    && missingHistory.Transitions.Single().Kind == "gap",
                    "Aged or missing points were filled in instead of retaining observed history and gaps.");
            }

            foreach (var invalid in new[] { "?extra=1", "?from=&from=x", "?from=2026-12-01",
                         "?instanceKey=" + new string('f', 64), $"?to={UrlTime(t2.AddDays(1))}",
                         $"?from={UrlTime(t2)}&to={UrlTime(t2)}", $"?from={UrlTime(t2.AddDays(-31))}&to={UrlTime(t2)}" })
            {
                var response = await Get(app, invalid);
                Expect(response.Status == 400 && Text(response.Json, "error") == "invalid_query",
                    "Malformed, unknown, or out-of-range query was accepted.");
            }

            var restarted = new SnapshotRevisionTracker();
            var restartedStore = new AntigravityObservationStore(database, restarted);
            await new AntigravityObservationWorker(analytics, restartedStore).PollAsync(default);
            Expect(restarted.Capture().InputRevisions.Ag == 0, "Restart replay inserted previously committed evidence.");
            var serialized = (await Get(app)).Json.GetRawText();
            Expect(!serialized.Contains(slot, StringComparison.Ordinal) && !serialized.Contains(slot2, StringComparison.Ordinal)
                && !serialized.Contains("sourceSlot", StringComparison.OrdinalIgnoreCase) && !ContainsCanary(serialized),
                "HTTP leaked a source slot or a private cache field.");
            // A8-APPEND-ONLY-NEGATIVE-TEST: writable, newly created temp_db; compare all three tables after every attempt.
            AssertAppendOnly(db,
                ("UPDATE ag_pool_binding SET status='missing'", "ag_pool_binding_bu"),
                ("DELETE FROM ag_pool_binding", "ag_pool_binding_bd"),
                ("INSERT OR REPLACE INTO ag_pool_binding SELECT * FROM ag_pool_binding", "ag_pool_binding_bd"),
                ("UPDATE ag_quota_observation SET checked_at=0", "ag_quota_observation_bu"),
                ("DELETE FROM ag_quota_observation", "ag_quota_observation_bd"),
                ("INSERT OR REPLACE INTO ag_quota_observation SELECT * FROM ag_quota_observation", "ag_quota_observation_bd"),
                ("UPDATE ag_quota_transition SET kind='flat'", "ag_quota_transition_bu"),
                ("DELETE FROM ag_quota_transition", "ag_quota_transition_bd"),
                ("INSERT OR REPLACE INTO ag_quota_transition SELECT * FROM ag_quota_transition", "ag_quota_transition_bd"));
            db.Close();
            foreach (var path in Directory.EnumerateFiles(database))
                Expect(!ContainsCanary(Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path))),
                    "A private cache field was persisted.");

            // B1 regression: when opening/reading the local observation DB fails,
            // keep the healthy instance, retain same-epoch cached history with current=null,
            // and never duplicate "read_failed" across repeated failed reads.
            db.Close();
            var dbFile = store.DatabasePath(slot);
            var dbBackup = await File.ReadAllBytesAsync(dbFile);
            try
            {
                await File.WriteAllTextAsync(dbFile, "corrupted-sqlite-header");
                // Advance Ag revision once so publisher misses cache and hits the broken DB twice.
                tracker.Advance(SnapshotSource.Ag);
                var readFail1 = (await Get(app, $"?instanceKey={key}")).Json;
                tracker.Advance(SnapshotSource.Ag);
                var readFail2 = (await Get(app, $"?instanceKey={key}")).Json;
                foreach (var rf in new[] { readFail1, readFail2 })
                {
                    Expect(rf.GetProperty("instances").GetArrayLength() == 1
                        && rf.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "read_failed")
                        && Text(rf, "coverage") == "partial",
                        "DB read failure dropped the healthy instance instead of reporting partial read_failed.");
                    var rfPool = Pool(rf.GetProperty("instances")[0], 18000);
                    var rfReasons = rfPool.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ToArray();
                    Expect(rfPool.GetProperty("current").ValueKind == JsonValueKind.Null
                        && rfPool.GetProperty("history").GetArrayLength() >= 2
                        && rfReasons.Count(r => r == "read_failed") == 1,
                        "DB read failure lost retained history or duplicated read_failed.");
                }
            }
            finally
            {
                await File.WriteAllBytesAsync(dbFile, dbBackup);
            }

            var revisions = tracker.Capture().InputRevisions.Ag;
            await File.WriteAllTextAsync(CachePath(first), "{");
            await worker.PollAsync(default);
            var recovery = (await Get(app, $"?instanceKey={key}")).Json;
            Expect(Text(recovery, "refreshState") == "failed"
                && Pool(recovery.GetProperty("instances")[0], 18000).GetProperty("current").ValueKind == JsonValueKind.Null
                && tracker.Capture().InputRevisions.Ag == revisions,
                "Malformed cache became a fresh observation or suppressed the refresh failure.");

            var scope = tracker.Capture().ScopeEpoch;
            await File.WriteAllTextAsync(Path.Combine(first, "userdata", "settings.json"), "{}");
            await worker.PollAsync(default);
            Expect(tracker.Capture().ScopeEpoch == scope + 1 && (await Get(app, $"?instanceKey={key}")).Status == 400,
                "A removed instance stayed visible across scope generations.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            var url = new Uri(fixture.Host.BaseUri!, AntigravityObservationPublisher.Route);
            using var denied = await fixture.Client.GetAsync(url);
            Expect(denied.StatusCode == HttpStatusCode.Unauthorized, "The observations route bypassed local dashboard authentication.");
            fixture.Authorize();
            using var response = await fixture.Client.GetAsync(url);
            Expect(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true,
                "The authenticated route did not start with the dashboard host or was cacheable.");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Expect(body.RootElement.GetProperty("instances").GetArrayLength() == 0
                && body.RootElement.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "no_cache"),
                "The dashboard read another configured source instead of the isolated no-cache fixture.");
        });
    }

    private static void AssertAppendOnly(SqliteConnection db, params (string Sql, string Trigger)[] mutations)
    {
        Expect(Scalar(db, "PRAGMA foreign_keys;") == 1 && Scalar(db, "PRAGMA recursive_triggers;") == 1,
            "Append-only checks require both PRAGMAs on the writable fixture.");
        Expect(Scalar(db, "SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND name LIKE 'ag_%';") == 6,
            "Exactly six Antigravity append-only triggers must be installed.");
        foreach (var (sql, trigger) in mutations)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            var before = ReadLedgerRows(db);
            try
            {
                command.ExecuteNonQuery();
                throw new Exception($"Append-only guard did not reject {trigger}.");
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode == 1811
                && error.Message.Contains(trigger + " append-only", StringComparison.Ordinal)) { }
            var after = ReadLedgerRows(db);
            Expect(before.Count == after.Count && before.Zip(after).All(p => p.First.SequenceEqual(p.Second)),
                "Rejected mutation changed append-only fixture rows.");
        }
    }

    private static List<object?[]> ReadLedgerRows(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT * FROM ag_pool_binding ORDER BY binding_id;
            SELECT * FROM ag_quota_observation ORDER BY observation_id;
            SELECT * FROM ag_quota_transition ORDER BY left_id,right_id;
            """;
        using var reader = command.ExecuteReader();
        var result = new List<object?[]>();
        do
        {
            while (reader.Read())
            {
                var rows = new object[reader.FieldCount];
                reader.GetValues(rows);
                result.Add(rows.Select(v => v is DBNull ? null : v).ToArray());
            }
        } while (reader.NextResult());
        return result;
    }

    private static long Scalar(SqliteConnection db, string query)
    {
        using var command = db.CreateCommand();
        command.CommandText = query;
        return (long)command.ExecuteScalar()!;
    }

    private static async Task<(int Status, bool NoStore, JsonElement Json)> Get(WebApplication app, string query = "")
    {
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == AntigravityObservationPublisher.Route);
        using var response = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = "GET";
        context.Request.Path = AntigravityObservationPublisher.Route;
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context);
        response.Position = 0;
        using var json = await JsonDocument.ParseAsync(response);
        return (context.Response.StatusCode, context.Response.Headers.CacheControl == "no-store", json.RootElement.Clone());
    }

    private static JsonElement Pool(JsonElement instance, int? seconds) => instance.GetProperty("pools")
        .EnumerateArray().Single(p => Text(p, "poolName") == PoolLabel
            && (p.GetProperty("windowSeconds").ValueKind == JsonValueKind.Null
                ? seconds is null : p.GetProperty("windowSeconds").GetInt32() == seconds));

    private static double Percent(JsonElement pool) => pool.GetProperty("current").GetProperty("usedPercent").GetDouble();
    private static string Text(JsonElement json, string key) => json.GetProperty(key).GetString()!;
    private static string UrlTime(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O", CultureInfo.InvariantCulture));
    private static bool ContainsCanary(string text) =>
        new[] { PrivateLabel, PrivateModel, PrivatePath }.Any(c => text.Contains(c, StringComparison.Ordinal));
    private static string CachePath(string root) => Path.Combine(root, "caches", "same-id.json");

    // A stale but still labelled historical group used to beat the live Session/Weekly readings.
    private static async Task GoogleBalanceAsync(string root)
    {
        string home = Path.Combine(root, "hero");
        await Configure(home);
        var at = DateTimeOffset.UtcNow;
        var revisions = new SnapshotRevisionTracker("hero");
        var store = new AntigravityObservationStore(Path.Combine(root, "hero-ledger"), revisions);
        var worker = new AntigravityObservationWorker(new T3CodeAnalyticsService([home],
            clock: () => at.AddSeconds(2)), store);
        async Task<HeroObservedWindow[]> Read(DateTimeOffset time) =>
            (await OverviewHeroEstimates.BuildAsync(time, null, null, null, null, home, null, null, null,
                store, revisions, OverviewT3.Missing, default)).Google.Windows;
        await Cache(home, at.AddHours(-6),
            Window("gemini-weekly", "Gemini Models · Weekly", 10080, 100, at.AddHours(-1)),
            Window("gemini-5h", "Gemini Models · 5-hour", 300, 91, null));
        await worker.PollAsync(default);
        await Cache(home, at.AddMinutes(-1),
            Window("other-weekly", "Claude and GPT weekly", 10080, 90, at.AddDays(1)),
            Window("gemini-weekly", "Weekly", 10080, 0.25, at.AddDays(6)),
            Window("gemini-5h", "Session", 300, 0, at.AddHours(4)));
        await worker.PollAsync(default);
        var history = await LocalDashboardHost.ReadAntigravityOverviewAsync(store, revisions, at, 1, default);
        Expect(history.Lines.Any(l => l.Pool is { GroupName: "Gemini Models", PoolName: "Weekly", WindowSeconds: 604800 })
            && history.Lines.Any(l => l.Pool is { GroupName: "Gemini Models", PoolName: "Session", WindowSeconds: 18000 })
            && history.Lines.Any(l => l.Pool is { PoolName: "Claude and GPT weekly", WindowSeconds: 604800 })
            && !ContainsCanary(JsonSerializer.Serialize(history.Lines)),
            "First-frame history must distinguish other vendors and durations without the observations request.");
        var now = await Read(at);
        Expect(now.Length == 2 && now.Single(w => w.WindowKind == "weekly") is { RemainingPercent: 99.75 } weekly
            && weekly.ResetsAt == at.AddDays(6) && weekly.ObservedAt == at.AddMinutes(-1)
            && now.Single(w => w.WindowKind == "5h").RemainingPercent == 100,
            "Live Gemini ID must beat old labels and the separate Claude/GPT pool.");
        Expect((await Read(at.AddMinutes(18))).SequenceEqual(now), "A reading that has only become old lost its worth, its percentage or its time.");
        Expect((await Read(at.AddHours(4))).Single().WindowKind == "weekly" && (await Read(at.AddDays(6))).Length == 0,
            "A reading was used after its round.");
        await Cache(home, at, Window("not-gemini", "Weekly", 10080, 4, at.AddDays(1)));
        await worker.PollAsync(default);
        Expect((await Read(at.AddSeconds(1))).Length == 0, "Unidentified Weekly must not be assigned to Gemini.");
        await Cache(home, at.AddSeconds(1), Window("gemini-weekly", "Weekly", 10080, 100, at.AddMinutes(1)));
        await worker.PollAsync(default);
        Expect((await Read(at.AddSeconds(2))).Single().RemainingPercent == 0, "A genuine zero was hidden.");
        Expect((await Read(at.AddMinutes(2))).Length == 0, "A reset cycle was carried forward.");

        // With the page closed a new T3 cache sample must reach the projection
        // before the old 60-second maintenance poll. Wait for evidence, not a fixed sleep.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await Cache(home, at.AddMilliseconds(1500), Window("gemini-weekly", "Weekly", 10080, 31, at.AddDays(7)));
        var run = worker.RunAsync(stop.Token);
        try
        {
            while (!stop.IsCancellationRequested && !(await Read(at.AddSeconds(3))).Any(w => w.RemainingPercent == 69))
                await Task.Delay(100);
            Expect(!stop.IsCancellationRequested, "Worker did not finish initial poll.");
            await Cache(home, at.AddSeconds(2), Window("gemini-weekly", "Weekly", 10080, 35, at.AddDays(7)));
            while (!stop.IsCancellationRequested && !(await Read(at.AddSeconds(3))).Any(w => w.RemainingPercent == 65))
                await Task.Delay(100);
            Expect(!stop.IsCancellationRequested, "Changed cache did not reach the background projection.");
        }
        finally { stop.Cancel(); await run; }
    }

    private static Task Configure(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "userdata"));
        Directory.CreateDirectory(Path.Combine(root, "caches"));
        return File.WriteAllTextAsync(Path.Combine(root, "userdata", "settings.json"),
            """{"providerInstances":{"same-id":{"driver":"antigravity","enabled":true}}}""");
    }

    private static Task Cache(string root, DateTimeOffset at, params object[] windows) =>
        File.WriteAllTextAsync(CachePath(root), JsonSerializer.Serialize(new
        {
            driver = "antigravity",
            instanceId = "same-id",
            auth = new { label = PrivateLabel, credential = PrivateLabel },
            models = new[] { PrivateModel },
            config = new { path = PrivatePath },
            usageLimits = new { checkedAt = at, windows }
        }));

    private static object Window(string id, string label, int? duration, double? used, DateTimeOffset? reset) =>
        new
        {
            id, label, kind = duration == 10080 ? "weekly" : "session",
            windowDurationMins = duration, usedPercent = used, resetsAt = reset
        };

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

