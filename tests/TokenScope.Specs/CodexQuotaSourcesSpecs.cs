using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using static CodexEarlyResetSpecs;

/// <summary>
/// The official poll and the rollouts both speak of one Codex window, seldom at the same moment. What was used in
/// between is no contradiction, a limit that is overdrawn is a limit that is used up, and finding out who has spoken
/// takes no longer in a big ledger. All times, numbers and accounts are made up.
/// </summary>
internal static class CodexQuotaSourcesSpecs
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RiseAsync()
    {
        await using var world = new World();
        var end = world.Now.AddDays(3);
        async Task Shows(double used, bool conflict, string what)
        {
            var window = await world.WindowAsync();
            Check(window.Used == used && window.Conflict == conflict, $"{what}: shown {window.Used}, conflict {window.Conflict}");
        }

        await world.PollAsync(-14, 30, end);
        await world.RolloutAsync(-13, 32, end);
        await Shows(32, false, "two points used since the last poll");
        await world.PollAsync(-12, 41.5, end);
        await Shows(41.5, false, "nine points used since the last rollout");
        // Codex names the end of one round a little differently every time.
        await world.RolloutAsync(-11, 60, end.AddSeconds(-90));
        await Shows(60, false, "the same round with its end named a minute and a half earlier");

        // Everything else that differs by more than a point still contradicts, also when it is higher.
        await world.PollAsync(-10, 45, end);
        await Shows(45, true, "less than before without a reset");
        await world.PollAsync(-9, 61, end);
        await Shows(61, false, "the sources agree again");
        await world.RolloutAsync(-9, 70, end);
        await Shows(61, true, "two readings of the very same moment");
        await world.RolloutAsync(-8, 75, end.AddHours(20));
        await Shows(75, true, "a round with another end");
        await world.RolloutAsync(-7, 76, end, length: 300);
        await Shows(76, true, "a window of another length");
        await world.RolloutAsync(-6, 77, end, plan: "plus");
        await Shows(77, true, "another plan");
        // Stored last, but read before the poll that says more: what is shown is not the newer of the two.
        await world.PollAsync(-4, 78, end);
        await Shows(78, true, "the poll after another plan");
        await world.RolloutAsync(-5, 64, end, fetched: -3);
        await Shows(64, true, "an older reading that arrived later");
        await world.RolloutAsync(-2, 79, end);
        await Shows(79, false, "the sources agree at last");
    }

    public static async Task AccountsAsync()
    {
        const string first = "00000000-0000-4000-8000-000000000001", second = "00000000-0000-4000-8000-000000000002";
        var folder = Directory.CreateTempSubdirectory("tokenscope-quota-rise-");
        try
        {
            var db = new TelemetryRepository(Path.Combine(folder.FullName, "live.db"));
            await db.InitializeAsync(runAccountingQualityDiagnostic: false);
            var now = DateTimeOffset.UtcNow;
            var minute = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60).AddMinutes(-9);
            var reset = minute.AddHours(2).ToUnixTimeSeconds();
            static string Key(string account) => CodexRateLimitObservationExtractor.AccountScopeHash(account);

            async Task Poll(int after, string account, int used)
            {
                var at = minute.AddMinutes(after).AddSeconds(1);
                var primary = new { usedPercent = used, windowDurationMins = 300, resetsAt = reset };
                var result = JsonSerializer.Serialize(new
                {
                    accountId = account, rateLimitsByLimitId = new { codex = new { planType = "pro", primary } },
                    rateLimits = new { limitId = "premium", planType = "pro", primary }
                });
                var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(result, at, now);
                var found = CodexAppServerQuotaClient.ParseRateLimitsResult(result, at) with
                {
                    AccountScopeHash = new string(account == first ? 'a' : 'b', 64),
                    AccountScopeProvenance = TelemetryRepository.AccountReadEmailScopeSourceV12,
                    RateLimitObservations = native.Observations, RateLimitAccountLinks = native.AccountLinks
                };
                await new CodexQuotaCollector(db, _ => Task.FromResult(found)).CollectOnceAsync();
            }

            // Each account works in a session of its own.
            async Task Rollout(int after, string account, int used)
            {
                var (thread, page) = account == first ? ("0199aaaa-0000-7000-8000-00000000000a", "0199dddd-0000-7000-8000-000000000001")
                    : ("0199bbbb-0000-7000-8000-00000000000b", "0199dddd-0000-7000-8000-000000000002");
                var context = new CodexRolloutContext
                    { LogicalJsonlPath = $@"C:\fixture\rollout-2026-12-01T00-00-00-{thread}.jsonl", ThreadId = thread, PageId = page };
                var line = JsonSerializer.Serialize(new
                {
                    timestamp = minute.AddMinutes(after), type = "event_msg", ordinal = 5 + after,
                    payload = new { type = "token_count", info = (object?)null, rate_limits = new
                        { limit_id = "codex", plan_type = "pro", primary = new { used_percent = used, window_minutes = 300, resets_at = reset } } }
                });
                var parsed = new CodexEventParser().Parse(context.LogicalJsonlPath, line, false)!;
                await db.InsertQuotaSampleAsync(parsed.EventKey, "codex", thread, parsed.Timestamp, parsed.PrimaryQuota!);
                await db.InsertCodexRateLimitObservationsAsync(
                    [CodexRateLimitObservationExtractor.ExtractFromRolloutLine(context, line, 6 + after, 100, now).Observation!]);
                await db.InsertCodexRateLimitAccountLinksAsync([CodexRateLimitObservationExtractor.CreateAccountLink("thread_page",
                    thread + "|" + page, null, Key(account), CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, null, null, now)]);
            }

            async Task Shows(int used, string? account, string what)
            {
                var window = (await db.GetQuotaWindowsAsync()).Single();
                Check(window.UsedPercent == used && window.HasConflict == account is null && window.AccountKey == (account is null ? null : Key(account)),
                    $"{what}: shown {window.UsedPercent}, conflict {window.HasConflict}, account named {window.AccountKey is not null}");
            }

            await Poll(0, first, 42);
            await Shows(42, first, "one reading");
            await Rollout(1, first, 47);
            await Shows(47, first, "the same account five points later");
            await Rollout(2, second, 49);
            await Shows(49, null, "another account, a little higher");
            await Poll(3, second, 53);
            await Shows(53, second, "both sources are with the other account");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }

    public static async Task OverdrawnAsync()
    {
        await using var world = new World();
        var end = world.Now.AddDays(3);
        await world.PollAsync(-12, 97, end);
        await world.RolloutAsync(-10, 101, end);
        Check(await world.WindowAsync() is { Used: 100, Conflict: false, Stale: false }, "101% was not read as a limit that is used up: " + await world.WindowAsync());
        await world.PollAsync(-9, 103, end);
        Check(await world.WindowAsync() is { Used: 100, Conflict: false, Stale: false }, "101% and 103% were said to differ: " + await world.WindowAsync());
        Check(await world.LeadAsync() == 100, "the overview left out a limit that is overdrawn");
        Check((await world.RawAsync()).Split('\n').Select(row => row.Split('|')[2]).SequenceEqual(["97.0", "101.0", "103.0"]),
            "the ledger lost what the sources had said: " + await world.RawAsync());

        await world.RolloutAsync(-8, 60, end);
        Check(await world.WindowAsync() is { Used: 60, Conflict: true }, "forty points less in the same round were believed");
        await world.RolloutAsync(-7, 102, end);
        Check(await world.WindowAsync() is { Used: 100, Conflict: false }, "the sources agree again");
        // What cannot be a percentage is no reading, and the other source goes on speaking.
        await world.RolloutAsync(-6, -3, end);
        Check(await world.WindowAsync() is { Used: 100, Conflict: false }, "less than nothing was taken for a reading");
        await world.RolloutAsync(-5, double.PositiveInfinity, end);
        Check(await world.WindowAsync() is { Used: 100, Conflict: false }, "an infinite percentage was taken for a reading");

        // One that still has to be confirmed is named by the same number that the page may show.
        await using var waiting = new World();
        await waiting.PollAsync(-9, 41, end);
        await waiting.PollAsync(-4, 102, end.AddHours(30));
        Check(await waiting.WindowAsync() is { Used: 41, LastGood: true, Waiting: 100 }, "an overdrawn reading that waits: " + await waiting.WindowAsync());

        // The reset records a full window while the original sample keeps the excess.
        await using var reset = new World();
        await reset.PollAsync(-9, 103, end);
        await reset.PollAsync(-4, 0, end.AddDays(3));
        await reset.PollAsync(-3, 1, end.AddDays(3));
        Check(await reset.ScalarAsync("""
            SELECT COUNT(*) FROM confirmed_quota_resets r
            JOIN quota_samples s ON s.event_key = r.before_event_key
            WHERE s.used_percent = 103 AND r.before_used_percent = 100 AND r.after_used_percent = 0
            """) == 1, "The reset after an overdrawn reading was lost or the original sample changed.");
    }

    /// <summary>The steps SQLite takes for one answer do not grow with the ledger, and every source of every window is found.</summary>
    public static async Task ManyReadingsAsync()
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-quota-sources-");
        try
        {
            string[] windows = ["monthly", "primary", "secondary"];
            // A source without a name is as old as the column.
            string[] sources = ["", QuotaSources.CodexAppServerV2, QuotaSources.CodexLocalJsonl, "later"];
            var few = await StepsAsync(folder.FullName, "few", windows, sources, 10, analyzed: false);
            foreach (var analyzed in new[] { false, true })
            {
                var many = await StepsAsync(folder.FullName, "many-" + analyzed, windows, sources, 1500, analyzed);
                Check(many <= few * 3 / 2, $"one answer takes {many} steps with 1,500 readings of each source and {few} with 10 (statistics: {analyzed})");
            }

            // Whichever source has the newest reading of a window, first or last by name, that is the one shown.
            for (var newest = 0; newest < sources.Length; newest++)
            {
                var db = await FilledAsync(folder.FullName, "order-" + newest, windows, sources, 3, newest);
                var shown = await db.GetQuotaWindowsAsync();
                var expected = sources[newest] is { Length: > 0 } name ? name : QuotaSources.CodexLocalJsonl;
                Check(shown.Select(w => w.WindowName).SequenceEqual(["primary", "secondary", "monthly"]) && shown.All(w => w.Source == expected && !w.IsStale),
                    $"the newest source is {expected}, shown: " + string.Join(", ", shown.Select(w => $"{w.WindowName} {w.Source}")));
                Check((await db.GetQuotaWindowsAsync("other")) is [{ WindowName: "alone", UsedPercent: 5 }], "another provider's readings were mixed in");
                Check((await db.GetQuotaWindowsAsync("nobody")).Count == 0, "a provider without readings has a window");
            }

            var empty = new TelemetryRepository(Path.Combine(folder.FullName, "empty.db"));
            await empty.InitializeAsync(runAccountingQualityDiagnostic: false);
            Check((await empty.GetQuotaWindowsAsync()).Count == 0, "an empty ledger has a window");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }

    // Every source has the same reading of every window every second, and the one asked for has one more.
    private static async Task<TelemetryRepository> FilledAsync(string folder, string name, string[] windows, string[] sources, int count, int newest)
    {
        var db = new TelemetryRepository(Path.Combine(folder, name + ".db"));
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DatabasePath, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < $count)
            INSERT INTO quota_samples (event_key, provider, session_id, observed_at, window_name, used_percent, window_minutes,
                resets_at, plan_type, provenance, source, fetched_at, quality_epoch)
            SELECT 'k-' || w.key || '-' || s.key || '-' || i, 'codex', NULL, strftime('%Y-%m-%dT%H:%M:%f', $at, '-' || i || ' seconds') || '0000Z',
                w.value, 40, 10080, $reset, 'pro', 'OfficialLive', s.value, strftime('%Y-%m-%dT%H:%M:%f', $at, '-' || i || ' seconds') || '0000Z', 1
            FROM n, json_each($windows) AS w, json_each($sources) AS s WHERE i > 0 OR s.key = $newest;
            INSERT INTO quota_samples (event_key, provider, session_id, observed_at, window_name, used_percent, window_minutes,
                resets_at, plan_type, provenance, source, fetched_at, quality_epoch)
            SELECT 'other', 'other', NULL, observed_at, 'alone', 5, 300, resets_at, 'pro', 'OfficialLive', 'elsewhere', fetched_at, 1
                FROM quota_samples WHERE event_key = 'k-0-0-1'
            UNION ALL SELECT 'older rules', 'codex', NULL, observed_at, 'gone', 5, 300, resets_at, 'pro', 'OfficialLive', 'elsewhere', fetched_at, 0
                FROM quota_samples WHERE event_key = 'k-0-0-1';
            UPDATE quota_sample_admissions SET admission_state = 'accepted', reason_code = 'legacy_current_v12', decided_at = created_at
            WHERE admission_state = 'pending';
            """;
        var now = DateTime.UtcNow;
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$newest", newest);
        command.Parameters.AddWithValue("$at", now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$reset", now.AddDays(3).ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$windows", JsonSerializer.Serialize(windows));
        command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(sources));
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return db;
    }

    private static async Task<int> StepsAsync(string folder, string name, string[] windows, string[] sources, int count, bool analyzed)
    {
        var db = await FilledAsync(folder, name, windows, sources, count, 0);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DatabasePath, Pooling = false }.ToString());
        await connection.OpenAsync();
        if (analyzed)
        {
            await using var analyze = connection.CreateCommand();
            analyze.CommandText = "ANALYZE;";
            await analyze.ExecuteNonQueryAsync();
        }
        var read = typeof(TelemetryRepository).GetMethod("ReadQuotaWindowStatusesAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var steps = 0;
        SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!, 1, _ => { steps++; return 0; }, null);
        var found = await (Task<IReadOnlyList<QuotaWindowStatus>>)read.Invoke(null, [connection, "codex", DateTimeOffset.UtcNow, CancellationToken.None, false])!;
        SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!, 0, null!, null);
        Check(found.Count == windows.Length && found.All(w => w.UsedPercent == 40), $"{name}: found {found.Count} windows");
        return steps;
    }
}
