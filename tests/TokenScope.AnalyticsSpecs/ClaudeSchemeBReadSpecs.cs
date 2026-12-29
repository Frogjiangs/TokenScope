using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Storage;

/// <summary>
/// Item 4 regression guard:
/// 1. Claude Scheme B 48-hour usage query must start from cc_messages' time index
///    (CROSS JOIN + GROUP BY +m.message_key) both before and after ANALYZE, and
///    produce output identical to the unconstrained join for both accounts A and B
///    (with significantly different usage, sidechains, component splits, flow buckets,
///    and exact [at - 48h, at) boundaries).
/// 2. Controlled read-only SQLite connections in P1 (ClaudeSchemeBService,
///    TelemetryRepository observation status, and shared SqliteSession.ConfigureReadOnlyAsync
///    used by LedgerChange and OverviewHeroEstimates) must configure PRAGMA mmap_size.
/// </summary>
internal static class ClaudeSchemeBReadSpecs
{
    private const string AccountA = "aaaaaaaaaaaaaaaa";
    private const string AccountB = "bbbbbbbbbbbbbbbb";

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-scheme-b-read-");
        try
        {
            var claudePath = Path.Combine(root.FullName, "claude-code.db");
            await VerifySchemeBQueryPlanAndParityAsync(claudePath);
            await VerifyControlledReadOnlyMmapAsync(claudePath, Path.Combine(root.FullName, "tokenscope.db"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task VerifySchemeBQueryPlanAndParityAsync(string path)
    {
        await new ClaudeCodeStore(path).InitializeAsync();
        var at = new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero);

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
        await db.OpenAsync();
        await using (var setup = db.CreateCommand())
        {
            // Two accounts with significantly different usage (A: 35/msg, B: 595/msg)
            // over 20 days (960 messages), plus non-Claude rows, exact [at-48h, at)
            // boundary rows, sidechains, and diverse write-evidence cases for BOTH A and B.
            setup.CommandText = """
                WITH RECURSIVE hours(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM hours WHERE n < 959)
                INSERT INTO cc_messages(message_key,session_id,observed_at,model,is_sidechain,
                    input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,source_path)
                SELECT CASE WHEN n % 2 = 0 THEN 'm-a-' || n ELSE 'm-b-' || n END,
                       's',
                       strftime('%Y-%m-%dT%H:%M:%S.000Z', '2026-12-21 07:00:00', '-' || (n / 2 + 1) || ' hours'),
                       CASE WHEN n % 2 = 0 THEN CASE WHEN (n / 2) % 10 = 0 THEN 'claude-sonnet-4-6' ELSE 'claude-opus-5-6' END
                            ELSE CASE WHEN (n / 2) % 4 = 0 THEN 'claude-sonnet-4-6' ELSE 'claude-opus-5-6' END END,
                       CASE WHEN n % 2 = 0 THEN CASE WHEN (n / 2) % 6 = 0 THEN 1 ELSE 0 END
                            ELSE CASE WHEN (n / 2) % 4 = 0 THEN 1 ELSE 0 END END,
                       CASE WHEN n % 2 = 0 THEN 10 ELSE 120 END,
                       CASE WHEN n % 2 = 0 THEN  5 ELSE  65 END,
                       0, 0,
                       CASE WHEN n % 2 = 0 THEN 20 ELSE 410 END,
                       'f'
                FROM hours;

                INSERT INTO cc_messages(message_key,session_id,observed_at,model,is_sidechain,
                    input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,source_path)
                VALUES
                    -- Account A explicit boundary, DeepSeek filter, flow, sidechain, and evidence cases:
                    ('a-ds',           's', '2026-12-21T06:30:00.000Z', 'deepseek-chat',     0,  999,  999,  0,  0,   0, 'f'),
                    ('a-at-exact',     's', '2026-12-21T07:00:00.000Z', 'claude-opus-5-6',   0, 7777, 3333,  0,  0,   0, 'f'),
                    ('a-lower-exact',  's', '2026-12-19T07:00:00.000Z', 'claude-opus-5-6',   0,  111,   22,  0,  0,   0, 'f'),
                    ('a-before-lower', 's', '2026-12-19T06:59:59.999Z', 'claude-opus-5-6',   0, 5555,    0,  0,  0,   0, 'f'),
                    ('a-flow',         's', '2026-12-21T06:45:00.000Z', 'claude-opus-5-6',   0,   12,    8,  5,  7,  30, 'f'),
                    ('a-split-sc',     's', '2026-12-21T05:30:00.000Z', 'claude-sonnet-4-6', 1,   10,    5,  4,  6,  20, 'f'),
                    ('a-total',        's', '2026-12-21T04:30:00.000Z', 'claude-opus-5-6',   0,   10,    5,  4,  0,  20, 'f'),
                    ('a-conflict',     's', '2026-12-21T03:30:00.000Z', 'claude-opus-5-6',   0,   10,    5,  0,  0,  20, 'f'),
                    ('a-mismatch',     's', '2026-12-21T02:30:00.000Z', 'claude-opus-5-6',   0,   10,    5,  4,  6,  20, 'f'),
                    -- Account B explicit boundary, sidechain, flow, and split/total_only evidence cases:
                    ('b-at-exact',     's', '2026-12-21T07:00:00.000Z', 'claude-opus-5-6',   1, 8888, 4444,  0,  0,   0, 'f'),
                    ('b-lower-exact',  's', '2026-12-19T07:00:00.000Z', 'claude-sonnet-4-6', 0,  222,   33,  0,  0,   0, 'f'),
                    ('b-before-lower', 's', '2026-12-19T06:59:59.999Z', 'claude-sonnet-4-6', 0, 6666,    0,  0,  0,   0, 'f'),
                    ('b-flow-sc',      's', '2026-12-21T06:20:00.000Z', 'claude-sonnet-4-6', 1,  150,   70, 35, 45, 200, 'f'),
                    ('b-split-opus',   's', '2026-12-21T05:15:00.000Z', 'claude-opus-5-6',   0,  210,   90, 19, 29, 310, 'f'),
                    ('b-total-zero',   's', '2026-12-21T04:15:00.000Z', 'claude-opus-5-6',   1,   80,   20,  0,  0,  50, 'f');

                INSERT INTO cc_message_attribution(message_key,account,evidence,rules,updated_at)
                SELECT message_key,
                       CASE WHEN message_key LIKE 'm-a-%' OR message_key LIKE 'a-%'
                            THEN 'aaaaaaaaaaaaaaaa'
                            ELSE 'bbbbbbbbbbbbbbbb' END,
                       'spec', 'spec', observed_at
                FROM cc_messages;

                INSERT INTO cc_write_evidence_v1(message_key,split_kind,write_5m_tokens,write_1h_tokens,write_unsplit_tokens)
                VALUES
                    ('a-flow',       'split',      5,  7, 0),
                    ('a-split-sc',   'split',      4,  6, 0),
                    ('a-total',      'total_only', 0,  0, 4),
                    ('a-conflict',   'split',      0,  0, 0),
                    ('a-conflict',   'total_only', 0,  0, 0),
                    ('a-mismatch',   'split',     99, 99, 0),
                    ('b-flow-sc',    'split',     35, 45, 0),
                    ('b-split-opus', 'split',     19, 29, 0),
                    ('b-total-zero', 'total_only', 0,  0, 0);
                """;
            await setup.ExecuteNonQueryAsync();
        }

        // Compute full independent reference SchemeBUsage using the OLD unhinted SQL
        // (plain JOIN + plain GROUP BY m.message_key) for BOTH A and B.
        var referenceA = await ReadUnhintedReferenceUsageAsync(db, at, AccountA);
        var referenceB = await ReadUnhintedReferenceUsageAsync(db, at, AccountB);
        Check(referenceA.Exact == 2_039,
            $"Unexpected reference exact total for A: got {referenceA.Exact}, expected 2039.");
        Check(referenceB.Exact == 30_123,
            $"Unexpected reference exact total for B: got {referenceB.Exact}, expected 30123.");
        Check(referenceB.Exact > referenceA.Exact * 10,
            "Account B fixture must have significantly higher usage than Account A.");

        // Read 23 seconds later: the same minutes with the same amounts, and one more that has just begun.
        foreach (var (account, reference) in new[] { (AccountA, referenceA), (AccountB, referenceB) })
        {
            var later = at.AddSeconds(23.4);
            await using var tx = db.BeginTransaction(deferred: true);
            var usage = await ClaudeCodeStore.ReadSchemeBUsageAsync(db, tx, later, account, later, [], default);
            await tx.CommitAsync();
            Check(JsonSerializer.Serialize(usage.Flow) == JsonSerializer.Serialize((await ReadUnhintedReferenceUsageAsync(db, later, account)).Flow)
                && usage.Flow.Length == 61 && usage.Flow[^1].From == at && usage.Flow[^1].To == later
                && usage.Flow.Take(60).SequenceEqual(reference.Flow), $"The minutes of {account} moved with the time of reading.");
        }

        var beforeAnalyze = new Dictionary<string, ClaudeCodeStore.SchemeBUsage>(StringComparer.Ordinal);
        foreach (var analyzed in new[] { false, true })
        {
            if (analyzed)
            {
                await using var analyzeCmd = db.CreateCommand();
                analyzeCmd.CommandText = "ANALYZE;";
                await analyzeCmd.ExecuteNonQueryAsync();
            }

            foreach (var (account, reference) in new[] { (AccountA, referenceA), (AccountB, referenceB) })
            {
                string? statement = null;
                await using var tx = db.BeginTransaction(deferred: true);
                SQLitePCL.raw.sqlite3_trace(db.Handle!, (object _, string sql) =>
                {
                    if (sql.Contains("JOIN cc_write_evidence_v1", StringComparison.Ordinal)) statement = sql;
                }, null);
                var usage = await ClaudeCodeStore.ReadSchemeBUsageAsync(db, tx, at, account, at, [], default);
                SQLitePCL.raw.sqlite3_trace(db.Handle!, (SQLitePCL.strdelegate_trace)null!, null);
                await tx.CommitAsync();

                // Full bit-for-bit parity against the OLD unhinted SQL (exact, models, sidechains,
                // all 6 components, 60 flow buckets, unsplit flag, and reasons).
                var actualJson = JsonSerializer.Serialize(NormalizeReasonOrder(usage));
                var expectedJson = JsonSerializer.Serialize(NormalizeReasonOrder(reference));
                Check(actualJson == expectedJson,
                    $"Scheme B full output diverged from unhinted SQL reference (account={account}, analyzed={analyzed}).\n"
                    + $"actual:   {actualJson}\nexpected: {expectedJson}");

                if (account == AccountA)
                {
                    Check(usage.Flow[45].Exact == 62,
                        $"Account A minute 45 expected 62 tokens for a-flow, got {usage.Flow[45].Exact}.");
                    var opusA = usage.Models.Single(m => m.Model == "claude-opus-5-6");
                    var sonnetA = usage.Models.Single(m => m.Model == "claude-sonnet-4-6");
                    Check(opusA.Components.CacheWrite5m == 5
                        && opusA.Components.CacheWrite1h == 7
                        && opusA.Components.CacheWriteUnsplit == 14,
                        $"Account A opus write components mismatch: {opusA.Components}.");
                    Check(sonnetA.Components.CacheWrite5m == 4
                        && sonnetA.Components.CacheWrite1h == 6
                        && sonnetA.Subagent == 115,
                        $"Account A sonnet components/sidechain mismatch: subagent={sonnetA.Subagent}, components={sonnetA.Components}.");
                    Check(opusA.Subagent == 210,
                        $"Account A opus sidechain mismatch: expected 210, got {opusA.Subagent}.");
                    Check(usage.Reasons.Contains("legacy_ttl")
                        && usage.Reasons.Contains("missing_evidence")
                        && usage.Reasons.Contains("unsplit_write")
                        && usage.Reasons.Contains("ttl_conflict"),
                        "Account A missing expected evidence reasons: " + string.Join(", ", usage.Reasons));
                }
                else
                {
                    Check(usage.Flow[20].Exact == 500,
                        $"Account B minute 20 expected 500 tokens for b-flow-sc, got {usage.Flow[20].Exact}.");
                    var opusB = usage.Models.Single(m => m.Model == "claude-opus-5-6");
                    var sonnetB = usage.Models.Single(m => m.Model == "claude-sonnet-4-6");
                    Check(opusB.Components.CacheWrite5m == 19
                        && opusB.Components.CacheWrite1h == 29
                        && opusB.Components.CacheWriteUnsplit == 0
                        && opusB.Subagent == 150,
                        $"Account B opus components/sidechain mismatch: subagent={opusB.Subagent}, components={opusB.Components}.");
                    Check(sonnetB.Components.CacheWrite5m == 35
                        && sonnetB.Components.CacheWrite1h == 45
                        && sonnetB.Components.CacheWriteUnsplit == 0
                        && sonnetB.Subagent == 7_640,
                        $"Account B sonnet components/sidechain mismatch: subagent={sonnetB.Subagent}, components={sonnetB.Components}.");
                    Check(usage.Reasons.Contains("legacy_ttl")
                        && usage.Reasons.Contains("ttl_not_provided")
                        && !usage.Reasons.Contains("ttl_conflict"),
                        "Account B unexpected evidence reasons: " + string.Join(", ", usage.Reasons));
                }

                if (!beforeAnalyze.TryGetValue(account, out var first)) beforeAnalyze[account] = usage;
                else
                {
                    Check(JsonSerializer.Serialize(NormalizeReasonOrder(first)) == actualJson,
                        $"Scheme B output differed before vs after ANALYZE for {account}.");
                }

                Check(statement is not null, $"The Scheme B usage query did not run for {account}.");
                await using var explain = db.CreateCommand();
                explain.CommandText = "EXPLAIN QUERY PLAN " + statement;
                var plan = new List<string>();
                await using var reader = await explain.ExecuteReaderAsync();
                while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
                Check(plan.Count > 0 && plan[0].StartsWith("SEARCH m USING INDEX ix_cc_messages_time", StringComparison.Ordinal),
                    $"[account={account}, analyzed={analyzed}] Scheme B query did not start from ix_cc_messages_time: " + string.Join(" | ", plan));
            }
        }
    }

    private static async Task<ClaudeCodeStore.SchemeBUsage> ReadUnhintedReferenceUsageAsync(
        SqliteConnection db,
        DateTimeOffset at,
        string account16)
    {
        await using var cmd = db.CreateCommand();
        // Original unconstrained SQL (plain JOIN, plain GROUP BY m.message_key) for ground-truth parity.
        cmd.CommandText = $"""
            SELECT m.observed_at, m.model, m.is_sidechain, m.input_tokens, m.cache_read_tokens, m.output_tokens,
                   m.cache_write_5m_tokens, m.cache_write_1h_tokens, COUNT(e.split_kind), MIN(e.split_kind),
                   EXISTS(SELECT 1 FROM cc_write_evidence_v1 AS old WHERE old.message_key = m.message_key)
            FROM cc_messages AS m
            JOIN cc_message_attribution AS a ON a.message_key = m.message_key
            LEFT JOIN cc_write_evidence_v1 AS e ON e.message_key = m.message_key
              AND m.cache_write_5m_tokens = e.write_5m_tokens + e.write_unsplit_tokens
              AND m.cache_write_1h_tokens = e.write_1h_tokens
            WHERE a.account = $account16 AND m.observed_at >= $from AND m.observed_at < $to
              AND {DeepSeekUsage.ClaudeOnly("m.model")}
            GROUP BY m.message_key;
            """;
        cmd.Parameters.AddWithValue("$account16", account16);
        cmd.Parameters.AddWithValue("$from", at.AddHours(-48).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));

        var byModel = new Dictionary<string, RefTotals>(StringComparer.Ordinal);
        // The minutes of the clock that hold the last hour.
        var start = new DateTimeOffset(at.AddHours(-1).UtcTicks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var buckets = new long[start.AddHours(1) < at ? 61 : 60];
        await using var rows = await cmd.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var time = DateTimeOffset.Parse(
                rows.GetString(0),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            var model = rows.GetString(1);
            if (model is "unknown" or "<unknown>") model = "";
            if (!byModel.TryGetValue(model, out var totals)) byModel[model] = totals = new();

            var input = rows.GetInt64(3);
            var read = rows.GetInt64(4);
            var output = rows.GetInt64(5);
            var five = rows.GetInt64(6);
            var hour = rows.GetInt64(7);
            var matches = rows.GetInt64(8);
            var split = matches == 1 ? rows.GetString(9) : null;

            totals.Input += input;
            totals.Read += read;
            totals.Output += output;
            if (split == "split")
            {
                totals.Five += five;
                totals.Hour += hour;
            }
            else
            {
                totals.Unsplit += five + hour;
                totals.Reasons.Add(matches switch
                {
                    0 => rows.GetBoolean(10) ? "missing_evidence" : "legacy_ttl",
                    1 when split == "total_only" => five == 0 ? "ttl_not_provided" : "unsplit_write",
                    _ => "ttl_conflict"
                });
            }

            var count = input + read + output + five + hour;
            if (rows.GetBoolean(2)) totals.Subagent += count;
            if (time.ToLocalTime().Date == at.ToLocalTime().Date) totals.Today += count;
            if (time >= start && time < at)
            {
                var bucket = (int)((time - start).Ticks / TimeSpan.TicksPerMinute);
                buckets[bucket] += count;
            }
        }

        var flow = new ClaudeSchemeBMinute[buckets.Length];
        for (var i = 0; i < flow.Length; i++)
        {
            var from = start.AddMinutes(i);
            flow[i] = new(from, from.AddMinutes(1) < at ? from.AddMinutes(1) : at, buckets[i], null);
        }

        var models = byModel
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ClaudeSchemeBModel(
                pair.Key is "" or "unknown" or "<unknown>" ? null : pair.Key,
                pair.Value.Total,
                pair.Value.Subagent,
                new ClaudeSchemeBComponents(
                    pair.Value.Input,
                    pair.Value.Read,
                    pair.Value.Five,
                    pair.Value.Hour,
                    pair.Value.Unsplit,
                    pair.Value.Output),
                pair.Value.Reasons.ToArray()) { Today = pair.Value.Today })
            .ToArray();
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in models) reasons.UnionWith(m.Reasons);
        return new(models, flow, models.Sum(m => m.Exact ?? 0L), byModel.Values.Any(x => x.Unsplit > 0), reasons.ToArray());
    }

    private sealed class RefTotals
    {
        public long Input, Read, Five, Hour, Unsplit, Output, Subagent, Today;
        public long Total => Input + Read + Five + Hour + Unsplit + Output;
        public readonly HashSet<string> Reasons = new(StringComparer.Ordinal);
    }

    private static ClaudeCodeStore.SchemeBUsage NormalizeReasonOrder(ClaudeCodeStore.SchemeBUsage usage) =>
        usage with
        {
            Models = usage.Models
                .Select(m => m with { Reasons = m.Reasons.OrderBy(static r => r, StringComparer.Ordinal).ToArray() })
                .ToArray(),
            Reasons = usage.Reasons.OrderBy(static r => r, StringComparer.Ordinal).ToArray()
        };

    private static async Task VerifyControlledReadOnlyMmapAsync(string claudePath, string repoPath)
    {
        // 1. ClaudeSchemeBService.ProjectAsync uses a pooled Mode=ReadOnly connection configured via ConfigureReadOnlyAsync.
        SqliteConnection.ClearAllPools();
        var store = new ClaudeCodeStore(claudePath);
        var at = new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero);
        var ready = new ClaudeCodeCollectorStatus("watching", [], 1, at, at, 0, null);
        _ = await ClaudeSchemeBService.ProjectAsync(store, ready, signals: null, at, default);

        await using (var claudeRead = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.GetFullPath(claudePath), Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            await claudeRead.OpenAsync();
            await AssertReadOnlyMmapAndTempStoreAsync(claudeRead, "ClaudeSchemeBService pooled read-only connection");
        }

        // 2. TelemetryRepository.GetCodexRateLimitObservationStatsAsync uses a pooled Mode=ReadOnly connection.
        var repo = new TelemetryRepository(repoPath);
        await repo.InitializeAsync(runAccountingQualityDiagnostic: false);
        await repo.EnsureCodexRateLimitObservationSchemaAsync();
        SqliteConnection.ClearAllPools();
        var stats = await repo.GetCodexRateLimitObservationStatsAsync();
        Check(stats.TableExists, "Expected observation schema to exist.");

        await using (var repoRead = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(repoPath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString()))
        {
            await repoRead.OpenAsync();
            await AssertReadOnlyMmapAndTempStoreAsync(repoRead, "TelemetryRepository observation status pooled read-only connection");
        }

        // 3. Verify the shared SqliteSession.ConfigureReadOnlyAsync helper directly on a non-pooled
        //    ReadOnly connection (covering TelemetryRepository.LedgerChange and OverviewHeroEstimates)
        //    and exercise GetCodexLedgerChangeAsync end-to-end.
        await using (var nonPooled = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(repoPath),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await nonPooled.OpenAsync();
            var configureReadOnly = typeof(SqliteSession).GetMethod(
                "ConfigureReadOnlyAsync",
                BindingFlags.Static | BindingFlags.NonPublic);
            Check(configureReadOnly is not null, "Missing shared SqliteSession.ConfigureReadOnlyAsync helper.");
            var configureTask = (Task)configureReadOnly!.Invoke(null, [nonPooled, CancellationToken.None])!;
            await configureTask;
            await AssertReadOnlyMmapAndTempStoreAsync(nonPooled, "SqliteSession.ConfigureReadOnlyAsync non-pooled read-only connection");
        }

        var ledgerChange = await repo.GetCodexLedgerChangeAsync(at);
        Check(ledgerChange.Lifetime.ActiveTokens >= 0, "Expected GetCodexLedgerChangeAsync to succeed.");
    }

    private static async Task AssertReadOnlyMmapAndTempStoreAsync(SqliteConnection connection, string label)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA mmap_size;";
        var mmap = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        Check(mmap >= 1L << 30, $"{label} did not enable mmap_size (observed {mmap}).");
        cmd.CommandText = "PRAGMA temp_store;";
        var tempStore = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        Check(tempStore == 2, $"{label} did not enable temp_store=MEMORY (observed {tempStore}).");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
