using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Hosting;
using TokenScope.Core.Monitoring;

// The overview shows no Token conversion until its estimates arrive. The Claude part of them walks
// weeks of history, so a glance must not be the one that pays for it every five minutes.
internal static class HeroKeptFiguresSpecs
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private const string Known = "aaaaaaaaaa", Unread = "bbbbbbbbbb";

    private static async Task WithLedgerAsync(Func<SqliteConnection, Task> run)
    {
        var path = Path.Combine(Path.GetTempPath(), "tokenscope-kept-" + Guid.NewGuid().ToString("N") + ".db");
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        try
        {
            await using (var db = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                await db.OpenAsync();
                await RunAsync(db, """
                    CREATE TABLE cc_messages (message_key TEXT PRIMARY KEY, observed_at TEXT, model TEXT, input_tokens INTEGER,
                        output_tokens INTEGER, cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER, cache_read_tokens INTEGER, speed TEXT);
                    CREATE TABLE cc_message_attribution (message_key TEXT PRIMARY KEY, account TEXT);
                    CREATE TABLE cc_attribution_decisions (decision_id INTEGER PRIMARY KEY AUTOINCREMENT, message_key TEXT, account TEXT);
                    CREATE TABLE cc_quota_readings (account_hash TEXT, limit_scope TEXT, observed_at TEXT, used_percent REAL, resets_at TEXT, is_active INTEGER);
                    """);
                await run(db);
            }
        }
        finally
        {
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            // The background read closes its own connection a moment after it has stored the figure.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Delete(path);
                    break;
                }
                catch (IOException) when (attempt < 100)
                {
                    await Task.Delay(20);
                }
            }
        }
    }

    private static async Task RunAsync(SqliteConnection db, string sql, params (string Name, object Value)[] values)
    {
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    // One account with a hundred Tokens of input, on a ledger of its own. A million of them cost $4, of output $20, from
    // the cache $0.20, so the price tells which messages it was read from.
    private static Task WithHistoryAsync(Func<Func<string, Task>, Func<string, Task<decimal>>, Task> run) =>
        WithLedgerAsync(async db =>
        {
            var at = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
            Task WriteAsync(string sql) => RunAsync(db, sql, ("$recent", ClaudeCodeStore.Format(at.AddHours(-5))));
            async Task<decimal> PriceAsync(string account) =>
                Math.Round((await OverviewHeroEstimates.ReadAccountModelRatesKeptAsync(db, [account], at, default))[account]
                    .Values.Single() * 1_000_000m, 2);

            await WriteAsync("""
                INSERT INTO cc_messages VALUES ('a1',$recent,'claude-opus-5-5',100,0,0,0,0,NULL);
                INSERT INTO cc_message_attribution VALUES ('a1','aaaaaaaaaa001122');
                """);
            Check(await PriceAsync(Known) == 4m, "The first request did not read the account.");
            await WriteAsync("""
                INSERT INTO cc_messages VALUES
                    ('a2',$recent,'claude-opus-5-5',0,50,0,0,0,NULL),
                    ('b1',$recent,'claude-opus-5-5',0,0,0,0,7,NULL);
                INSERT INTO cc_message_attribution VALUES ('a2','aaaaaaaaaa001122'),('b1','bbbbbbbbbb001122');
                """);
            await run(WriteAsync, PriceAsync);
        });

    private static long Renewals(RuntimeOperationMetrics metrics) => metrics.Snapshot().Operations
        .Where(static item => item.Operation == "overview.hero.renew").Sum(static item => item.Count);

    public static Task AgedRatesAnswerAtOnceAsync() => WithHistoryAsync(async (run, price) =>
    {
        Check(await price(Known) == 4m, "A figure a moment old was read again.");

        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(6));
        Check(await price(Known) == 4m, "The glance waited for a new walk through the history.");
        Check(await price(Unread) == 0.2m,
            "An account that was never read must get its own figure, not wait or borrow one.");
        var waiting = Stopwatch.StartNew();
        while (await price(Known) != 9.33m)
        {
            Check(waiting.Elapsed < TimeSpan.FromSeconds(10), "The aged figure was never replaced.");
            await Task.Delay(10);
        }

        // Once the history cannot be read any more, the last figure must not stand in for it for ever.
        await run("ALTER TABLE cc_messages RENAME TO cc_messages_away;");
        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(6));
        Check(await price(Known) == 9.33m, "The glance waited for a new walk through the history.");
        waiting.Restart();
        for (var told = false; !told; await Task.Delay(10))
        {
            Check(waiting.Elapsed < TimeSpan.FromSeconds(10), "An unreadable history kept answering with its last figure.");
            try { await price(Known); }
            catch (SqliteException) { told = true; }
        }

        await run("ALTER TABLE cc_messages_away RENAME TO cc_messages;");
        Check(await price(Known) == 9.33m, "A history that can be read again was not.");
    });

    // The page is closed for hours at a time. What it starts from is renewed meanwhile, for a day.
    public static Task RenewedWhileNobodyLooksAsync() => WithHistoryAsync(async (run, price) =>
    {
        var metrics = new RuntimeOperationMetrics();
        long Reads() => Renewals(metrics);
        Task RenewAsync() => OverviewHeroEstimates.RenewKeptClaudeFiguresAsync(metrics, default);

        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(10));
        await RenewAsync();
        Check(Reads() == 0, "A figure of ten minutes was read again behind an idle page.");
        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(10));
        await RenewAsync();
        Check(Reads() == 1, "The figure of the last visit was not renewed once.");
        await RenewAsync();
        Check(Reads() == 1, "A figure that had just been renewed was read again.");
        Check(await price(Known) == 9.33m, "The next glance still started from the figure of the last visit.");

        await run("UPDATE cc_messages SET input_tokens = 200 WHERE message_key = 'a1';");
        for (var hour = 0; hour < 25; hour++) OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromHours(1));
        await RenewAsync();
        Check(Reads() == 1, "The history was still read for a page that had not been opened in a day.");
        Check(await price(Known) == 9.33m, "The first glance after a day waited for the whole walk.");

        // That glance had the figure replaced behind it. The pass is over when the host can renew the figure by itself again.
        for (var waiting = Stopwatch.StartNew(); Reads() == 1; await Task.Delay(10))
        {
            Check(waiting.Elapsed < TimeSpan.FromSeconds(10), "The figure was never renewed again after the page was opened.");
            await price(Known);
            OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromHours(1));
            await RenewAsync();
        }

        // The renewal meets an unreadable history without ending the loop that called it.
        Check(await price(Known) == 7.2m, "The next glance did not start from the renewed figure.");
        await run("DROP TABLE cc_message_attribution;");
        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromHours(1));
        await RenewAsync();
        var told = false;
        try { await price(Known); }
        catch (SqliteException) { told = true; }
        Check(told, "A history that could not be renewed kept answering with its last figure.");
    });

    // A round follows from the readings of an account and the usage between them. The host looks for a
    // new reading before a kept round counts as aged, and walks the history only if there is one.
    public static Task CalibrationFollowsReadingsAsync() => WithLedgerAsync(async db =>
    {
        var now = DateTimeOffset.UtcNow;
        var metrics = new RuntimeOperationMetrics();
        Task ReadingAsync(TimeSpan ago, double used) => RunAsync(db,
            "INSERT INTO cc_quota_readings VALUES ('aaaaaaaaaa','weekly_all',$at,$used,$reset,1);",
            ("$at", ClaudeCodeStore.Format(now - ago)), ("$used", used), ("$reset", ClaudeCodeStore.Format(now.AddDays(3))));
        Task UsageAsync(string key, TimeSpan ago) => RunAsync(db, """
            INSERT INTO cc_messages VALUES ($key,$at,$model,0,1000000,0,0,0,NULL);
            INSERT INTO cc_message_attribution VALUES ($key,'aaaaaaaaaa001122');
            """, ("$key", key), ("$at", ClaudeCodeStore.Format(now - ago)), ("$model", ClaudeModelPricing.CurrentOpus));
        async Task<decimal> RoundAsync() => (await OverviewHeroEstimates.CalibrateClaudePoolUsdKeptAsync(
            db, Known, "weekly", "weekly_all", 60, default)).StandardRoundUsd ?? 0;
        async Task LaterAsync(double minutes)
        {
            OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(minutes));
            await OverviewHeroEstimates.RenewKeptClaudeFiguresAsync(metrics, default);
        }

        await ReadingAsync(TimeSpan.FromMinutes(60), 10);
        await UsageAsync("m1", TimeSpan.FromMinutes(45));
        await ReadingAsync(TimeSpan.FromMinutes(30), 20);
        var first = await RoundAsync();
        Check(first > 0, "Ten points and their usage gave no round.");

        await LaterAsync(4);
        Check(Renewals(metrics) == 0, "The history was walked again although no reading had been added.");
        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(3));
        var aged = OverviewHeroEstimates.AgedFiguresServed;
        Check(await RoundAsync() == first && OverviewHeroEstimates.AgedFiguresServed == aged,
            "A round the host had just found current was handed out as aged.");

        await UsageAsync("m2", TimeSpan.FromMinutes(20));
        await UsageAsync("m3", TimeSpan.FromMinutes(10));
        await ReadingAsync(TimeSpan.FromSeconds(10), 40);
        await LaterAsync(1);
        Check(Renewals(metrics) == 0, "A reading was used while its last responses could still be on their way.");
        await ReadingAsync(TimeSpan.FromSeconds(100), 30);
        await LaterAsync(4);
        var second = await RoundAsync();
        Check(Renewals(metrics) == 1 && second != first, "A new reading did not renew the round behind an idle page.");

        // Usage can reach the ledger late, without a new reading.
        await UsageAsync("m4", TimeSpan.FromMinutes(40));
        await LaterAsync(4);
        Check(Renewals(metrics) == 1, "The history was walked again although no reading had been added.");
        for (var i = 0; i < 3; i++) await LaterAsync(4);
        Check(Renewals(metrics) == 2 && await RoundAsync() != second, "Usage that was stored late never reached the round.");

        await RunAsync(db, "DROP TABLE cc_quota_readings;");
        await LaterAsync(4);
        var told = false;
        try { await RoundAsync(); }
        catch (SqliteException) { told = true; }
        Check(told, "A history that could not be checked kept answering with its last round.");
    });

    // After a start the answer of the last run comes first, as it was made: with its own percentage and time.
    public static async Task SavedFiguresAnswerTheFirstGlanceAsync()
    {
        var source = await ClaudeForecastNativeSpecs.Source.CreateAsync();
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        try
        {
            await source.Signals.RunOnceAsync();
            var status = new ClaudeCodeCollectorStatus("watching", [], 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, null);
            var view = await ClaudeSchemeBService.ProjectAsync(source.Store, status, source.Signals, DateTimeOffset.UtcNow, default,
                overviewDays: 1, includeHistory: false);
            var live = view.Accounts.First(a => OverviewHeroEstimates.SelectClaudeWindow(a.Pools, DateTimeOffset.UtcNow)?.ResetAt is not null);
            var pool = OverviewHeroEstimates.SelectClaudeWindow(live.Pools, DateTimeOffset.UtcNow)!;
            var made = pool.ObservedAt.AddMinutes(-20);
            var percent = Math.Min(100, pool.RemainingPercent!.Value + 5);

            string Folder(string name, DateTimeOffset reset)
            {
                var folder = Directory.CreateDirectory(Path.Combine(source.Root, name)).FullName;
                var account = new HeroAnthropicAccount(live.Slot, pool.Scope, "saved", percent, made, reset, 350m, 500m,
                    [new(ClaudeModelPricing.CurrentOpus, "Opus 5.6", "saved", percent, reset, 700, 1000, 500_000m, 350m, 500m)]);
                File.WriteAllText(Path.Combine(folder, "hero-calibration-cache.json"), JsonSerializer.Serialize(new
                {
                    AnthropicScopes = new Dictionary<string, string> { [live.Slot] = live.ScopeKey! },
                    AnthropicBySlot = new Dictionary<string, HeroAnthropicAccount> { [live.Slot] = account }
                }));
                return folder;
            }
            async Task<(bool Saved, bool Refreshing, JsonElement Account)> AskAsync(string folder)
            {
                var answer = JsonSerializer.SerializeToElement(
                    await OverviewHeroEstimates.BuildAsync(DateTimeOffset.UtcNow, null, null, null, null, folder, source.Store, status,
                        source.Signals, null, new SnapshotRevisionTracker("saved"), OverviewT3.Missing, default),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                var account = answer.GetProperty("anthropic").GetProperty("accounts").EnumerateArray()
                    .Single(a => a.GetProperty("slot").GetString() == live.Slot);
                return (account.TryGetProperty("saved", out var mark) && mark.GetBoolean(),
                    answer.TryGetProperty("refreshing", out var more) && more.GetBoolean(), account);
            }

            var same = Folder("same-round", pool.ResetAt!.Value);
            var first = await AskAsync(same);
            Check(first is { Saved: true, Refreshing: true }
                && first.Account.GetProperty("remainingPercent").GetDouble() == percent
                && first.Account.GetProperty("observedAt").GetDateTimeOffset() == made
                && first.Account.GetProperty("models")[0].GetProperty("leftTokens").GetInt64() == 700,
                $"The saved answer did not come first with its own percentage and time: {first}.");
            Check(File.ReadAllText(Path.Combine(same, "hero-calibration-cache.json")).Contains("\"saved\"", StringComparison.Ordinal),
                "Handing out the saved answer wrote it again.");
            var waiting = Stopwatch.StartNew();
            while ((await AskAsync(same)).Saved)
            {
                Check(waiting.Elapsed < TimeSpan.FromSeconds(20), "The saved answer was never replaced.");
                await Task.Delay(20);
            }

            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            Check(!(await AskAsync(Folder("other-round", pool.ResetAt!.Value.AddDays(7)))).Saved, "A round took the answer of another one.");

            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            var broken = Folder("broken", pool.ResetAt!.Value);
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source.Store.DatabasePath, Pooling = false }.ToString()))
            {
                await db.OpenAsync();
                await RunAsync(db, "ALTER TABLE cc_message_attribution RENAME TO gone;");
            }
            waiting.Restart();
            for (var told = false; !told; await Task.Delay(20))
            {
                Check(waiting.Elapsed < TimeSpan.FromSeconds(20), "An unreadable ledger kept answering with the saved figure.");
                try { Check((await AskAsync(broken)).Saved, "An unreadable ledger gave a figure of its own."); }
                catch (SqliteException) { told = true; }
            }
        }
        finally
        {
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(source.Root, recursive: true); break; }
                catch (IOException) when (attempt < 100) { await Task.Delay(20); }
            }
        }
    }

    // The page comes back for the new figure within the same glance only if the answer says there will be one.
    public static async Task AgedAnswerSaysSoAsync()
    {
        var source = await ClaudeForecastNativeSpecs.Source.CreateAsync();
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        try
        {
            await source.Signals.RunOnceAsync();
            var revisions = new SnapshotRevisionTracker("kept");
            async Task<bool> RefreshingAsync()
            {
                var now = DateTimeOffset.UtcNow;
                var answer = JsonSerializer.SerializeToElement(
                    await OverviewHeroEstimates.BuildAsync(now, null, null, null, null, null, source.Store,
                        new ClaudeCodeCollectorStatus("watching", [], 1, now, now, 0, null), source.Signals, null,
                        revisions, OverviewT3.Missing, default),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Check(answer.GetProperty("anthropic").GetProperty("accounts").EnumerateArray()
                        .Any(static a => a.GetProperty("remainingPercent").ValueKind == JsonValueKind.Number),
                    "The fixture has no live Claude account, so nothing was converted.");
                return answer.TryGetProperty("refreshing", out var mark) && mark.GetBoolean();
            }

            Check(!await RefreshingAsync(), "A figure read for this very request was announced as aged.");
            Check(!await RefreshingAsync(), "A figure a moment old was announced as aged.");
            OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(6));
            Check(await RefreshingAsync(), "An aged figure was handed out as if it were the latest.");
            var waiting = Stopwatch.StartNew();
            while (await RefreshingAsync())
            {
                Check(waiting.Elapsed < TimeSpan.FromSeconds(20), "The aged figure was never replaced.");
                await Task.Delay(20);
            }
        }
        finally
        {
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(source.Root, recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 100)
                {
                    await Task.Delay(20);
                }
            }
        }
    }
}
