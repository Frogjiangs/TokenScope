using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// WS-C (Dec-11 review): Claude roots as a union, cross-root de-duplication,
/// deep sub-agent folders, usage merging that never invents a tuple, and
/// evidence-only account attribution.
/// </summary>
internal static class ClaudeProvenanceSpecs
{
    private static readonly Guid SchoolAccount = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid SchoolOrganization = Guid.Parse("66666666-7777-4888-8999-aaaaaaaaaaaa");
    private static readonly Guid PersonalAccount = Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff");
    private static readonly Guid PersonalOrganization = Guid.Parse("12345678-9abc-4def-8123-456789abcdef");

    public static Task RootsAreAUnionAndInheritedConfigOnlyAddsAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var profile = Path.Combine(root, "profile");
            var t3Home = Path.Combine(root, "t3home");
            var school = Path.Combine(root, "school-claude");
            var personal = Path.Combine(profile, ".claude-t3-personal-1");
            var fromEnvironmentEntry = Path.Combine(root, "env-entry-claude");
            Directory.CreateDirectory(Path.Combine(t3Home, "userdata"));
            File.WriteAllText(Path.Combine(t3Home, "userdata", "settings.json"), JsonSerializer.Serialize(new
            {
                providerInstances = new Dictionary<string, object>
                {
                    ["claude-school"] = new { driver = "claudeAgent", enabled = true, config = new { homePath = school } },
                    ["claude-personal-1"] = new { driver = "claudeAgent", enabled = false, config = new { homePath = "~/.claude-t3-personal-1" } },
                    ["claude-env"] = new
                    {
                        driver = "claudeAgent",
                        environment = new[] { new { name = "CLAUDE_CONFIG_DIR", value = fromEnvironmentEntry, sensitive = false } }
                    },
                    ["claude-secret"] = new
                    {
                        driver = "claudeAgent",
                        environment = new[] { new { name = "CLAUDE_CONFIG_DIR", value = "", sensitive = true, valueRedacted = true } }
                    },
                    ["claudeAgent"] = new { driver = "claudeAgent", enabled = false },
                    ["codex"] = new { driver = "codex", enabled = true, config = new { homePath = Path.Combine(root, "codex") } }
                }
            }));
            var inherited = Path.Combine(root, "inherited");
            var configured = Path.Combine(root, "configured", "projects");
            var discovery = ClaudeProjectRootDiscovery.Discover(new ClaudeRootDiscoveryOptions
            {
                UserProfile = profile,
                T3Homes = [(t3Home, "test"), (Path.Combine(root, "absent-t3"), "test")],
                ConfiguredDirectories = [configured],
                InheritedClaudeConfigDir = inherited + ";" + school
            });

            var byConfig = discovery.Roots.ToDictionary(static r => r.ConfigDirectory, StringComparer.OrdinalIgnoreCase);
            var defaultHome = Path.Combine(profile, ".claude");
            Expect(byConfig.ContainsKey(defaultHome) && byConfig[defaultHome].IsDefaultHome,
                "~/.claude must always be followed, even when CLAUDE_CONFIG_DIR is inherited.");
            Expect(byConfig.ContainsKey(school) && byConfig[school].IsT3InstanceDirectory
                   && byConfig[school].Sources.Any(static s => s.Kind == ClaudeRootKinds.Environment),
                "The inherited CLAUDE_CONFIG_DIR must add to (and here coincide with) a T3 instance root.");
            Expect(byConfig.ContainsKey(personal) && byConfig[personal].Sources.Single().InstanceEnabled == false,
                "A disabled instance's directory (with ~ expanded) must still be followed for its history.");
            Expect(byConfig.ContainsKey(fromEnvironmentEntry),
                "An instance without homePath must use its CLAUDE_CONFIG_DIR environment entry, as T3 does.");
            Expect(byConfig.ContainsKey(inherited) && byConfig.ContainsKey(Path.Combine(root, "configured")),
                "Inherited and configured directories must be added.");
            Expect(byConfig[defaultHome].Sources.Any(static s => s.InstanceId == "claudeAgent"),
                "The default T3 instance resolves to ~/.claude and is recorded as one of its sources.");
            Expect(!byConfig.ContainsKey(Path.Combine(root, "codex")), "A Codex instance is not a Claude root.");
            var secret = discovery.T3Homes.Single(static h => h.Exists).ClaudeInstances.Single(static i => i.InstanceId == "claude-secret");
            Expect(secret.ConfigDirectory is null && secret.Issue is not null,
                "A redacted CLAUDE_CONFIG_DIR is reported, not guessed.");
            Expect(discovery.Roots.Select(static r => r.Key).Distinct().Count() == discovery.Roots.Count,
                "Root keys must be unique.");
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task CopiesAcrossRootsAreStoredOnceAndNeverRewriteAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(root, "first", "projects");
            var second = Path.Combine(root, "second", "projects");
            var at = DateTimeOffset.UtcNow.AddHours(-2);
            Write(Path.Combine(first, "proj", "s1.jsonl"),
                Assistant("s1", at, "msg_shared", 100, 5),
                Assistant("s1", at.AddSeconds(5), "msg_first_only", 10, 1));
            // The copy in the second root reports a different tuple for the same
            // response: it must not rewrite the row stored from the first root.
            Write(Path.Combine(second, "proj", "s1.jsonl"),
                Assistant("s1", at, "msg_shared", 100, 50));
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [first, second]);
            await collector.ScanAsync();
            var totals = await store.GetTotalsAsync();
            Expect(totals.Messages == 2 && totals.OutputTokens == 6,
                $"A response seen in two roots must be stored once from its first root (got {totals.Messages} rows, {totals.OutputTokens} output).");
            await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
            await connection.OpenAsync();
            Expect(Scalar(connection, "SELECT COUNT(*) FROM cc_message_sources WHERE message_key='msg_shared'") == 2,
                "Both places the response was seen must be kept as sources.");
            Expect(Scalar(connection, "SELECT COUNT(*) FROM cc_message_observations WHERE message_key='msg_shared'") == 2,
                "Both distinct usage tuples must be kept as observations.");
            var replay = await collector.RescanAllAsync();
            Expect(replay.NewMessages == 0 && replay.AddedTokens == 0, "Re-reading every root must add nothing.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task RepeatedEvidenceDoesNotRewriteSourcesAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var path = Path.Combine(projects, "proj", "s1.jsonl");
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            Write(path, Owner("s1", SchoolAccount, SchoolOrganization), Assistant("s1", at, "msg_1", 100, 5));
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [projects]);
            await collector.ScanAsync();
            await using var db = new SqliteConnection($"Data Source={store.DatabasePath}");
            await db.OpenAsync();
            using var watch = db.CreateCommand();
            watch.CommandText = """
                CREATE TABLE changes_seen(name TEXT);
                CREATE TABLE progress_seen(name TEXT);
                CREATE TRIGGER session_progress AFTER UPDATE OF updated_at ON cc_sessions
                    BEGIN INSERT INTO progress_seen VALUES ('session'); END;
                CREATE TRIGGER file_progress AFTER UPDATE OF updated_at ON cc_files
                    BEGIN INSERT INTO progress_seen VALUES ('file'); END;
                CREATE TRIGGER source_update AFTER UPDATE ON cc_message_sources
                    BEGIN INSERT INTO changes_seen VALUES ('source'); END;
                CREATE TRIGGER segment_update AFTER UPDATE ON cc_owner_segments
                    BEGIN INSERT INTO changes_seen VALUES ('segment'); END;
                """;
            watch.ExecuteNonQuery();
            File.AppendAllLines(path, [Assistant("s1", at, "msg_1", 100, 5),
                Assistant("s1", at, "msg_1", 100, 12), Assistant("s1", at, "msg_1", 90, 15)]);
            await collector.ScanAsync();
            await collector.RescanAllAsync();
            Expect(Scalar(db, "SELECT COUNT(*) FROM cc_owner_segments WHERE starts_at IS NOT NULL") == 1
                   && Scalar(db, "SELECT COUNT(*) FROM cc_message_observations") == 3
                   && Scalar(db, "SELECT COUNT(*) FROM cc_message_observations WHERE accepted=0 AND output_tokens=15") == 1
                   && (await store.GetTotalsAsync()).OutputTokens == 12,
                "A replay lost the owner boundary or the later usage tuple.");
            var sources = Scalar(db, "SELECT COUNT(*) FROM changes_seen WHERE name='source'");
            var segments = Scalar(db, "SELECT COUNT(*) FROM changes_seen WHERE name='segment'");
            Expect(sources == 0 && segments == 0,
                $"Unchanged provenance was rewritten: {sources} source updates, {segments} segment updates.");

            var sessionUpdates = Scalar(db, "SELECT COUNT(*) FROM progress_seen WHERE name='session'");
            var fileUpdates = Scalar(db, "SELECT COUNT(*) FROM progress_seen WHERE name='file'");
            Expect(sessionUpdates == 0 && fileUpdates == 1,
                $"A longer transcript and its replay wrote {sessionUpdates} sessions and {fileUpdates} file cursors.");
            Expect(Scalar(db, "SELECT COUNT(*) FROM cc_files WHERE offset=size AND size=" + new FileInfo(path).Length) == 1,
                "The growing transcript failed to advance to EOF.");

            // A replay under a different owner must still record the contradiction.
            var later = at.AddMinutes(5);
            Write(path, Owner("s1", PersonalAccount, PersonalOrganization), Assistant("s1", later, "msg_1", 100, 12));
            await collector.RescanAllAsync();
            var account = ClaudeCodeTranscriptParser.OwnerHash(PersonalAccount.ToString());
            var org = ClaudeCodeTranscriptParser.OwnerHash(PersonalOrganization.ToString());
            Expect(Scalar(db, "SELECT COUNT(*) FROM cc_message_sources WHERE owner_conflict=1") == 1
                   && Scalar(db, $"SELECT COUNT(*) FROM cc_owner_segments WHERE owner_account='{account}' "
                       + $"AND owner_organization='{org}' AND starts_at='{ClaudeCodeStore.Format(later)}'") == 1,
                "Changing the owner must record the contradiction and move the segment start.");
            Expect(Scalar(db, "SELECT COUNT(*) FROM progress_seen WHERE name='session'") == 1
                   && Scalar(db, "SELECT COUNT(*) FROM progress_seen WHERE name='file'") == 2
                   && Scalar(db, $"SELECT COUNT(*) FROM cc_sessions WHERE last_at='{ClaudeCodeStore.Format(later)}'") == 1,
                "A later observation failed to update the session or the replacement cursor.");
            var changes = Scalar(db, "SELECT COUNT(*) FROM changes_seen");
            await collector.RescanAllAsync();
            Expect(changes > 0 && Scalar(db, "SELECT COUNT(*) FROM changes_seen") == changes,
                "Replaying an established conflict rewrote its evidence.");
            Expect(Scalar(db, "SELECT COUNT(*) FROM progress_seen") == 3,
                "A stable conflict replay rewrote the session or cursor.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task StreamingMergeNeverInventsATupleAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            var path = Path.Combine(projects, "proj", "s1.jsonl");
            // (input 100, output 5) then (90, 10): neither covers the other.
            Write(path,
                Assistant("s1", at, "msg_a", 100, 5),
                Assistant("s1", at, "msg_a", 90, 10));
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [projects]);
            await collector.ScanAsync();
            var row = (await store.GetMessagesAsync(at.AddMinutes(-1), at.AddMinutes(1))).Single();
            Expect(row.InputTokens == 100 && row.OutputTokens == 5,
                $"Disagreeing copies must not be combined into ({row.InputTokens}, {row.OutputTokens}); the first stays.");
            await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await connection.OpenAsync();
                Expect(Scalar(connection, "SELECT COUNT(*) FROM cc_message_observations WHERE message_key='msg_a'") == 2,
                    "Both tuples must remain as observed facts.");
            }

            // A later copy that covers the stored tuple in every counter
            // completes the row, with that tuple's own cost.
            File.AppendAllText(path, Assistant("s1", at, "msg_a", 100, 12) + "\n");
            await collector.ScanAsync();
            row = (await store.GetMessagesAsync(at.AddMinutes(-1), at.AddMinutes(1))).Single();
            var expected = ClaudeModelPricing.Estimate("claude-opus-5-5", 100, 12, 0, 0, 0);
            Expect(row.InputTokens == 100 && row.OutputTokens == 12 && row.CostUsd is { } cost
                   && Math.Abs(cost - expected!.Value) < 0.0000001m,
                "A covering copy must complete the row to exactly that copy and its cost.");

            // Written while the response was still running: the whole prompt as input and no output yet. The last copy
            // has less input, because the rest is in the cache.
            File.AppendAllText(path, Assistant("s1", at, "msg_b", 65_460, 0) + "\n" + Assistant("s1", at, "msg_b", 3_467, 4_106) + "\n");
            await collector.ScanAsync();
            async Task<(long Input, long Output, bool Priced)> B(ClaudeCodeStore from)
            {
                var b = (await from.GetMessagesAsync(at.AddMinutes(-1), at.AddMinutes(1))).Single(r => r.MessageKey == "msg_b");
                return (b.InputTokens, b.OutputTokens, b.CostUsd == ClaudeModelPricing.Estimate("claude-opus-5-5", 3_467, 4_106, 0, 0, 0));
            }
            Expect(await B(store) == (3_467, 4_106, true), $"The finished copy must replace the unfinished one: {await B(store)}.");
            // An unfinished copy that comes later changes nothing.
            File.AppendAllText(path, Assistant("s1", at, "msg_b", 70_000, 0) + "\n");
            await collector.ScanAsync();
            Expect(await B(store) == (3_467, 4_106, true), $"An unfinished copy took the place of a finished one: {await B(store)}.");

            // What an earlier version kept is repaired once, from the copies it had read.
            await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var old = connection.CreateCommand();
                old.CommandText = "UPDATE cc_messages SET input_tokens=65460, output_tokens=0, cost_usd=1 WHERE message_key='msg_b'; DELETE FROM cc_meta WHERE key='finished_copies';";
                await old.ExecuteNonQueryAsync();
            }
            File.Delete(path);
            var again = new ClaudeCodeStore(store.DatabasePath);
            await again.InitializeAsync();
            Expect(await B(again) == (3_467, 4_106, true), $"The stored unfinished copy was not repaired: {await B(again)}.");
            Expect((await again.GetMessagesAsync(at.AddMinutes(-1), at.AddMinutes(1))).Single(r => r.MessageKey == "msg_a").OutputTokens == 12,
                "The repair touched a response that was complete.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // A ledger of r51 kept a response at its unfinished copy and marked the finished one as not taken. After the update it has
    // to say the same as one that this version wrote from the same copies: in the row, and in what each copy counts for.
    public static async Task FinishedCopiesOfAnOlderLedgerAsync()
    {
        var (repaired, late) = (0, 0);
        await RandomSeeds.RunAsync("finished copies of an older ledger", 60, async seed =>
        {
            var random = new Random(seed);
            var root = CreateTemporaryDirectory();
            try
            {
                string[] roots = [Path.Combine(root, "one"), Path.Combine(root, "two")];
                string[] files = [Path.Combine(roots[0], "p", "s1.jsonl"), Path.Combine(roots[0], "q", "s1.jsonl"), Path.Combine(roots[1], "p", "s1.jsonl")];
                foreach (var folder in roots) Directory.CreateDirectory(folder);
                var at = DateTimeOffset.UtcNow.AddHours(-1);
                var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
                await store.InitializeAsync();
                await using var collector = new ClaudeCodeCollector(store, roots);
                // The first copy decides which root may complete the row.
                List<(int File, long Input, long Output)> copies = [(0, 60_000 + random.Next(100), 0)];
                for (var n = random.Next(1, 5); n > 0; n--)
                    copies.Add((random.Next(6) switch { 0 => 2, 1 => 1, _ => 0 }, random.Next(3) == 0 ? 60_000 + random.Next(400) : 3_000 + random.Next(400),
                        random.Next(3) == 0 ? 0 : random.Next(1, 500)));
                copies = [.. copies.DistinctBy(c => c)];
                foreach (var (file, input, output) in copies)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(files[file])!);
                    File.AppendAllText(files[file], Assistant("s1", at, "msg", input, output) + "\n");
                    await collector.ScanAsync();
                }

                await using var db = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
                await db.OpenAsync();
                async Task<string> ReadAsync()
                {
                    await using var read = db.CreateCommand();
                    read.CommandText = """
                        SELECT (SELECT input_tokens||'/'||output_tokens||'/'||ROUND(cost_usd,9) FROM cc_messages)||' '||
                               (SELECT GROUP_CONCAT(input_tokens||'/'||output_tokens||'='||accepted,' ') FROM (SELECT * FROM cc_message_observations ORDER BY rowid));
                        """;
                    return (string)(await read.ExecuteScalarAsync())!;
                }
                var written = await ReadAsync();

                // What r51 made of them: a copy is taken when no counter of it is smaller.
                var (kept, marks) = (copies[0], new List<int> { 1 });
                foreach (var copy in copies.Skip(1))
                {
                    var covers = copy.File != 2 && copy.Input >= kept.Input && copy.Output >= kept.Output && (copy.Input, copy.Output) != (kept.Input, kept.Output);
                    if (covers) kept = copy;
                    marks.Add(covers ? 1 : 0);
                }
                if (kept.Output != 0) return;
                await using (var old = db.CreateCommand())
                {
                    old.CommandText = $"UPDATE cc_messages SET input_tokens={kept.Input}, output_tokens=0, cost_usd=1; DELETE FROM cc_meta WHERE key='finished_copies';"
                        + string.Concat(copies.Zip(marks, (c, mark) => $"UPDATE cc_message_observations SET accepted={mark} WHERE input_tokens={c.Input} AND output_tokens={c.Output} AND source_path LIKE '%{(c.File == 2 ? "two" : "one")}_{(c.File == 1 ? "q" : "p")}_s1.jsonl';"));
                    await old.ExecuteNonQueryAsync();
                }
                if (!copies.Any(c => c.File != 2 && c.Output > 0)) return;
                await new ClaudeCodeStore(store.DatabasePath).InitializeAsync();
                var after = await ReadAsync();
                Expect(after == written, $"seed {seed}: {string.Join(", ", copies)} became {after}, but this version writes {written}.");
                Interlocked.Increment(ref repaired);
                if (marks.Skip(1).Contains(1)) Interlocked.Increment(ref late);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, recursive: true);
            }
        });
        Expect(repaired >= 20 && late >= 3, $"Only {repaired} older ledgers were repaired, {late} with a later unfinished copy.");
        Console.WriteLine($"PASS finished copies of an older ledger ({repaired} repaired, {late} with a later unfinished copy)");
    }

    public static async Task WorkflowAgentsFiveLevelsDownAreReadAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var projects = Path.Combine(root, "projects");
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            Write(Path.Combine(projects, "proj", "s1.jsonl"), Assistant("s1", at, "msg_main", 1, 1));
            Write(Path.Combine(projects, "proj", "s1", "subagents", "workflows", "wf_1", "agent-x.jsonl"),
                Assistant("s1", at.AddSeconds(1), "msg_workflow", 2, 3, sidechain: true));
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [projects]);
            await collector.ScanAsync();
            var rows = await store.GetMessagesAsync(at.AddMinutes(-1), at.AddMinutes(1));
            Expect(rows.Count == 2 && rows.Single(static r => r.MessageKey == "msg_workflow").IsSidechain,
                "A workflow agent five folders below projects must be read as sub-agent usage of its session.");
            Expect(collector.GetStatus().Roots.Single().DeepDirectoriesSkipped == 0, "Nothing may be skipped at this depth.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // The original outer scans visited sources and desktop rows in rowid order,
    // then instance-directory groups in key order. None matches the batch order.
    private static async Task CheckCandidateOrderAsync(string root)
    {
        var store = new ClaudeCodeStore(Path.Combine(root, "candidate-order.db"));
        await store.InitializeAsync();
        using var passes = new ClaudeScanPasses(store.DatabasePath, null);
        await store.RefreshAttributionPassAsync(passes, new(true), 10, default);

        async Task OnAttributionConnection(Func<SqliteCommand, Task> run)
        {
            await passes.Attribution.RunAsync(_ => false, async (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                await run(cmd);
                return ("fixture", new ClaudeAttributionRefreshResult(0, 0, false), false);
            }, default);
        }

        string? decisionSql = null;
        await OnAttributionConnection(async cmd =>
        {
            cmd.CommandText = """
                INSERT INTO temp.attribution_candidate VALUES
                    ('k','same','owner','z'), ('k','same','owner','a');
                ANALYZE temp.attribution_candidate;
                INSERT INTO cc_attribution_dirty VALUES ('m'),('z'),('a'),('p'),('c'),('k');
                INSERT INTO cc_messages (message_key,session_id,observed_at,model,input_tokens,output_tokens,
                    cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,source_path)
                SELECT message_key,'s','2026-12-02','test',1,1,0,0,0,'root' || $sep || message_key
                FROM cc_attribution_dirty;

                INSERT INTO cc_message_sources (message_key,source_path,observed_at,owner_account,
                    owner_seq,owner_conflict,parent_path,origin,first_seen_at) VALUES
                    ('k','z','2026-12-02','same',2,0,NULL,'test','2026-12-02'),
                    ('k','a','2026-12-02','same',1,0,NULL,'test','2026-12-02'),
                    ('c','z','2026-12-02',NULL,0,1,NULL,'test','2026-12-02'),
                    ('c','a','2026-12-02',NULL,0,1,NULL,'test','2026-12-02'),
                    ('p','z','2026-12-02',NULL,0,0,'parent-z','test','2026-12-02'),
                    ('p','a','2026-12-02',NULL,0,0,'parent-a','test','2026-12-02');
                INSERT INTO cc_owner_segments (path,seq,owner_account,starts_at,recorded_at) VALUES
                    ('parent-z',1,'older','2026-12-01','2026-12-01'),
                    ('parent-z',2,'same','2026-12-01','2026-12-01'),
                    ('parent-a',1,'same','2026-12-01','2026-12-01');

                INSERT INTO cc_desktop_account_evidence VALUES
                    ('z','same','dz','2026-12-01','2026-12-03'),
                    ('a','same','da','2026-12-01','2026-12-03'),
                    ('m','same','dm','2026-12-01','2026-12-03');
                INSERT INTO cc_desktop_message_accounts VALUES ('z','same'),('a','same'),('m','same');
                INSERT INTO cc_instance_roots (root_path,identity_account,identity_principals,first_start_at,
                    first_seen_at,last_seen_at) VALUES ('root','same',1,'2026-12-01','2026-12-01','2026-12-02');
                INSERT INTO cc_message_sources (message_key,source_path,root_path,observed_at,origin,first_seen_at)
                SELECT message_key,source_path,'root',observed_at,'test',observed_at
                FROM cc_messages WHERE message_key IN ('a','m','z') ORDER BY message_key DESC;
                """;
            cmd.Parameters.AddWithValue("$sep", Path.DirectorySeparatorChar.ToString());
            await cmd.ExecuteNonQueryAsync();

            // Capture the actual aggregation statement, not a parallel copy of the query.
            SQLitePCL.raw.sqlite3_trace(cmd.Connection!.Handle!, (object _, string sql) =>
            {
                if (sql.Contains("INSERT INTO temp.attribution_decision ", StringComparison.Ordinal))
                    decisionSql = sql;
            }, null);
        });

        var result = await store.RefreshAttributionPassAsync(passes, new(true), 10, default);
        Expect(result.Processed == 6 && result.Remaining == 0, "Unexpected attribution batch.");
        await OnAttributionConnection(async cmd =>
        {
            SQLitePCL.raw.sqlite3_trace(cmd.Connection!.Handle!, (SQLitePCL.strdelegate_trace)null!, null);
            Expect(decisionSql is not null, "The candidate aggregation did not run.");
            cmd.CommandText = "PRAGMA automatic_index;";
            Expect(await cmd.ExecuteScalarAsync() is 1L, "Automatic indexes should remain enabled.");
            cmd.CommandText = "EXPLAIN QUERY PLAN " + decisionSql;
            var plan = new List<string>();
            await using (var query = await cmd.ExecuteReaderAsync())
                while (await query.ReadAsync()) plan.Add(query.GetString(3));
            Expect(plan.Contains("SCAN candidate LEFT-JOIN"),
                "Expected the order-sensitive candidate scan; got " + string.Join("; ", plan));

            const string instance = "instance-dir:root@2026-12-01";
            (string Key, string Account, string Evidence, string Input)[] expected =
            [
                ("k", "same", "session-owner", "session-owner:z#2"),
                ("k", "same", "session-owner", "session-owner:a#1"),
                ("c", "~conflict", "session-owner", "session-owner-conflict:z"),
                ("c", "~conflict", "session-owner", "session-owner-conflict:a"),
                ("p", "same", "session-owner-parent", "session-owner-parent:parent-z#2"),
                ("p", "same", "session-owner-parent", "session-owner-parent:parent-a#1"),
                ("z", "same", "desktop", "desktop:dz"),
                ("a", "same", "desktop", "desktop:da"),
                ("m", "same", "desktop", "desktop:dm"),
                ("a", "same", "instance-dir", instance),
                ("m", "same", "instance-dir", instance),
                ("z", "same", "instance-dir", instance)
            ];
            cmd.CommandText = "SELECT rowid, message_key, account, evidence, input FROM temp.attribution_candidate ORDER BY rowid;";
            await using (var rows = await cmd.ExecuteReaderAsync())
            {
                for (var index = 0; index < expected.Length; index++)
                {
                    Expect(await rows.ReadAsync() && rows.GetInt64(0) == index + 1
                        && (rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)) == expected[index],
                        $"Candidate row {index + 1} changed.");
                }
                Expect(!await rows.ReadAsync(), "Unexpected extra candidate.");
            }

            foreach (var group in expected.GroupBy(row => row.Key))
            {
                cmd.CommandText = "SELECT inputs FROM cc_attribution_decisions WHERE message_key = $key;";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$key", group.Key);
                Expect(await cmd.ExecuteScalarAsync() as string == string.Join(",", group.Select(row => row.Input)),
                    $"Decision input order changed for {group.Key}.");
            }
        });
    }

    public static async Task SessionOwnerAppliesFromItsPositionAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            await CheckCandidateOrderAsync(root);
            var projects = Path.Combine(root, "projects");
            var at = DateTimeOffset.UtcNow.AddHours(-3);
            Write(Path.Combine(projects, "proj", "s1.jsonl"),
                Assistant("s1", at, "msg_before_owner", 1, 1),
                Owner("s1", SchoolAccount, SchoolOrganization),
                Prompt("s1", at.AddMinutes(10), "p1"),
                Assistant("s1", at.AddMinutes(11), "msg_after_owner", 1, 2));
            Write(Path.Combine(projects, "proj", "s1", "subagents", "agent-a.jsonl"),
                Assistant("s1", at.AddMinutes(1), "msg_sub_before_run", 1, 3, sidechain: true),
                Assistant("s1", at.AddMinutes(12), "msg_sub_in_run", 1, 4, sidechain: true));
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [projects]);
            await collector.ScanAsync();
            var evidence = await EvidenceByMessageAsync(store);
            var school = ClaudeCodeTranscriptParser.OwnerHash(SchoolAccount.ToString())!;
            Expect(evidence["msg_before_owner"] == ("none", null),
                "A line above the first session-owner record has no owner evidence.");
            Expect(evidence["msg_after_owner"] == ("session-owner", school),
                "A line below a session-owner record belongs to that owner.");
            Expect(evidence["msg_sub_in_run"] == ("session-owner-parent", school),
                "A sub-agent response inside the owner's run takes the parent session's owner.");
            Expect(evidence["msg_sub_before_run"] == ("none", null),
                "A sub-agent response before the owner's run started has no owner evidence.");
            // Negative test on a writable temporary database created by this fixture.
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = store.DatabasePath,
                Mode = SqliteOpenMode.ReadWrite
            }.ToString());
            await connection.OpenAsync();
            var before = ReadDecisionAccounts(connection);
            Expect(before.Count >= 4 && before.Any(row => row.Account == school),
                "Every decision must be logged, including the assigned account.");
            const int sqliteConstraintTrigger = 1811; // SQLITE_CONSTRAINT_TRIGGER
            var refused = false;
            try
            {
                await using var tamper = connection.CreateCommand();
                tamper.CommandText = "UPDATE cc_attribution_decisions SET account = NULL;";
                await tamper.ExecuteNonQueryAsync();
            }
            catch (SqliteException exception) when (exception.SqliteExtendedErrorCode == sqliteConstraintTrigger
                && exception.Message.Contains("cc_attribution_decisions is append-only", StringComparison.Ordinal))
            {
                refused = true;
            }

            Expect(refused, "The decision log's append-only trigger must refuse the update.");
            var after = ReadDecisionAccounts(connection);
            Expect(after.Count == before.Count, "The refused update changed the decision count.");
            Expect(after.SequenceEqual(before), "The refused update changed a stored decision account.");
            var text = StoredText(store.DatabasePath);
            Expect(!text.Contains(SchoolAccount.ToString(), StringComparison.OrdinalIgnoreCase),
                "The account UUID itself must never be stored.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task ReplayedSessionAsync()
    {
        // Migration must use the owner in effect at each occurrence, not
        // the set of sessions that appear anywhere in the file.
        var review = new LegacyOwnerCheck();
        var a = new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, "next", null)
            { OwnerAccount = "first" };
        var b = a with { OwnerAccount = "second" };
        var same = new ClaudeTranscriptRecord(ClaudeTranscriptKind.SessionOwner, "prior", null)
            { OwnerAccount = "native" };
        var old = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "prior", DateTimeOffset.UtcNow)
            { MessageKey = "old" };
        var disputed = old with { MessageKey = "disputed" };
        review.Add("old", "prior", "first");
        review.Add("disputed", "prior", "first");
        review.Inspect([a, old, disputed, b], 100, false);
        review.Inspect([old, disputed], 200, false);
        Expect(review.VerifiedCopies().Length == 0, "An incomplete prefix resolved a conflict.");
        review.Inspect([same, disputed], 300, true);
        Expect(review.VerifiedCopies().SequenceEqual(["old"]),
            "A later matching owner was applied outside its actual run.");

        foreach (var copyFirst in new[] { true, false })
        {
            var root = CreateTemporaryDirectory();
            try
            {
                var at = DateTimeOffset.UtcNow.AddHours(-1);
                var home = Path.Combine(root, "original", "projects");
                var other = Path.Combine(root, "resume", "projects");
                var school = ClaudeCodeTranscriptParser.OwnerHash(SchoolAccount.ToString());
                var personal = ClaudeCodeTranscriptParser.OwnerHash(PersonalAccount.ToString());
                var replay = Assistant("prior", at, "msg_replay", 100, 7);
                var shared = Assistant("prior", at, "msg_conflict", 29, 2);
                void Original() => Write(Path.Combine(home, "project", "prior.jsonl"),
                    Owner("prior", SchoolAccount, SchoolOrganization), replay, shared);
                void Copy() => Write(Path.Combine(other, "project", "next.jsonl"),
                    Owner("next", PersonalAccount, PersonalOrganization), replay,
                    Assistant("next", at.AddMinutes(2), "msg_new", 25, 3));
                if (copyFirst) Copy(); else Original();
                var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
                await store.InitializeAsync();
                await using var collector = new ClaudeCodeCollector(store, [home, other]);
                await collector.ScanAsync();
                var first = await EvidenceByMessageAsync(store);
                Expect(first["msg_replay"].Account == (copyFirst ? null : school),
                    "A new session claimed a replay before the original owner was seen.");
                if (copyFirst) Original(); else Copy();
                Write(Path.Combine(other, "project", "prior.jsonl"),
                    Owner("prior", PersonalAccount, PersonalOrganization), shared);
                await collector.ScanAsync();
                var evidence = await EvidenceByMessageAsync(store);
                Expect(evidence["msg_replay"] == ("session-owner", school)
                    && evidence["msg_new"] == ("session-owner", personal)
                    && evidence["msg_conflict"] == ("conflict", null),
                    "The source session lost a response, the new owner lost new work, or a real conflict was assigned.");
                await using var db = new SqliteConnection($"Data Source={store.DatabasePath}");
                await db.OpenAsync();
                var decisions = ReadDecisionAccounts(db);
                await collector.RescanAllAsync();
                Expect(Scalar(db, "SELECT COUNT(*) FROM cc_messages") == 3 &&
                    Scalar(db, "SELECT COUNT(*) FROM cc_message_sources") == 5 &&
                    ReadDecisionAccounts(db).SequenceEqual(decisions),
                    "Rereading attributed copies changed evidence or generated another decision.");
                var resume = Path.Combine(other, "project", "next.jsonl");
                var originalDecision = Scalar(db, "SELECT decision_id FROM cc_message_attribution WHERE message_key='msg_replay'");
                // Keep the next owner across an incremental read. Neither
                // copy belongs to this run, even after an account switch.
                File.AppendAllLines(resume, [Owner("next", SchoolAccount, SchoolOrganization)]);
                await collector.ScanAsync();
                File.AppendAllLines(resume, [replay, Assistant("next", at.AddMinutes(3), "msg_changed", 7, 3)]);
                await collector.ScanAsync();
                var after = await EvidenceByMessageAsync(store);
                Expect(after["msg_replay"] == ("session-owner", school)
                    && after["msg_new"] == ("session-owner", personal)
                    && after["msg_changed"] == ("session-owner", school)
                    && Scalar(db, "SELECT decision_id FROM cc_message_attribution WHERE message_key='msg_replay'") == originalDecision,
                    "Two foreign owners in one file manufactured an account conflict.");
                Expect(Scalar(db, "SELECT COUNT(*) FROM cc_message_sources WHERE message_key='msg_replay' AND owner_conflict<>0") == 0,
                    "Foreign owners were compared before checking the response's native session.");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, recursive: true);
            }
        }
    }

    public static async Task InstanceDirectoryAttributionKeepsItsGuardsAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var profile = Path.Combine(root, "profile");
            var defaultProjects = Path.Combine(profile, ".claude", "projects");
            var instance = Path.Combine(root, "t3-personal");
            var instanceProjects = Path.Combine(instance, "projects");
            var t3Home = Path.Combine(root, "t3home");
            Directory.CreateDirectory(Path.Combine(t3Home, "userdata"));
            File.WriteAllText(Path.Combine(t3Home, "userdata", "settings.json"), JsonSerializer.Serialize(new
            {
                providerInstances = new Dictionary<string, object>
                {
                    ["claude-personal-1"] = new { driver = "claudeAgent", config = new { homePath = instance } }
                }
            }));
            var firstStart = DateTimeOffset.UtcNow.AddDays(-3);
            Directory.CreateDirectory(instance);
            File.WriteAllText(Path.Combine(instance, ".claude.json"), JsonSerializer.Serialize(new
            {
                firstStartTime = firstStart.ToString("O"),
                oauthAccount = new
                {
                    accountUuid = PersonalAccount.ToString(),
                    organizationUuid = PersonalOrganization.ToString(),
                    organizationType = "claude_max",
                    emailAddress = "someone@example.invalid",
                    displayName = "Someone"
                }
            }));

            var original = firstStart.AddDays(-5);
            // A session from ~/.claude copied into the instance directory: never
            // attributed by the directory (it was not first seen there).
            Write(Path.Combine(defaultProjects, "proj", "old.jsonl"), Assistant("old", original, "msg_copied", 1, 1));
            Write(Path.Combine(instanceProjects, "proj", "old.jsonl"),
                Assistant("old", original, "msg_copied", 1, 1),
                Assistant("old", original.AddMinutes(1), "msg_copy_only_here", 1, 1));
            // Responses produced in the instance directory after it was first used.
            Write(Path.Combine(instanceProjects, "proj", "cli.jsonl"),
                Assistant("cli", firstStart.AddHours(1), "msg_instance_only", 1, 5));
            // An owner record naming another account than the directory's.
            Write(Path.Combine(instanceProjects, "proj", "other.jsonl"),
                Owner("other", SchoolAccount, SchoolOrganization),
                Prompt("other", firstStart.AddHours(2), "p-other"),
                Assistant("other", firstStart.AddHours(2).AddSeconds(5), "msg_owner_disagrees", 1, 7));

            var options = new ClaudeRootDiscoveryOptions { UserProfile = profile, T3Homes = [(t3Home, "test")] };
            var instanceRule = true;
            var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, new ClaudeCodeCollectorOptions
            {
                Discover = () => ClaudeProjectRootDiscovery.Discover(options),
                Attribution = () => new ClaudeAttributionOptions(instanceRule)
            });
            await collector.ScanAsync();
            var personal = ClaudeCodeTranscriptParser.OwnerHash(PersonalAccount.ToString())!;
            var evidence = await EvidenceByMessageAsync(store);
            // Two identities (directory = personal, owner record = school) make
            // the directory ambiguous: no directory attribution at all.
            Expect(evidence["msg_instance_only"] == ("none", null),
                "A directory whose identities disagree must not attribute anything.");
            Expect(evidence["msg_owner_disagrees"].Evidence == "session-owner",
                "The transcript's own owner record still applies.");

            // Remove the disagreeing session: the directory has one identity.
            SqliteConnection.ClearAllPools();
            store = new ClaudeCodeStore(Path.Combine(root, "claude-code-2.db"));
            await store.InitializeAsync();
            File.Delete(Path.Combine(instanceProjects, "proj", "other.jsonl"));
            await using var second = new ClaudeCodeCollector(store, new ClaudeCodeCollectorOptions
            {
                Discover = () => ClaudeProjectRootDiscovery.Discover(options),
                Attribution = () => new ClaudeAttributionOptions(instanceRule)
            });
            await second.ScanAsync();
            evidence = await EvidenceByMessageAsync(store);
            Expect(evidence["msg_instance_only"] == ("instance-dir", personal),
                "A response only ever seen in the instance directory after it was first used takes its account.");
            Expect(evidence["msg_copied"] == ("none", null),
                "A copy of a ~/.claude response must not be attributed by the directory it was copied into.");
            Expect(evidence["msg_copy_only_here"] == ("none", null),
                "A response older than the directory's first use must not be attributed by the directory.");

            var when = firstStart.AddHours(3);
            var replay = Assistant("prior", when, "msg_old_copy", 100, 3);
            var recent = Assistant("prior", when.AddMinutes(18), "msg_new_copy", 40, 3);
            Write(Path.Combine(instanceProjects, "proj", "resume.jsonl"),
                Prompt("resume", when.AddMinutes(20), "floor"), Owner("resume", PersonalAccount, PersonalOrganization),
                replay, recent, Assistant("resume", when.AddMinutes(21), "msg_local", 20, 3));
            await second.ScanAsync();
            evidence = await EvidenceByMessageAsync(store);
            Expect(evidence["msg_old_copy"] == ("none", null) && evidence["msg_new_copy"] == ("none", null)
                && evidence["msg_local"].Account == personal,
                "The instance directory claimed a rejected response from another session.");
            Write(Path.Combine(defaultProjects, "proj", "prior.jsonl"),
                Owner("prior", SchoolAccount, SchoolOrganization), replay, recent);
            await second.ScanAsync();
            evidence = await EvidenceByMessageAsync(store);
            var originalOwner = ClaudeCodeTranscriptParser.OwnerHash(SchoolAccount.ToString());
            Expect(evidence["msg_old_copy"] == ("session-owner", originalOwner) &&
                evidence["msg_new_copy"] == ("session-owner", originalOwner),
                "The originals did not recover both replayed responses.");

            instanceRule = false;
            second.RequestRefresh();
            await second.ScanAsync();
            evidence = await EvidenceByMessageAsync(store);
            Expect(evidence["msg_instance_only"] == ("none", null), "Switching the rule off must withdraw it.");
            var mapping = second.GetStatus().Roots.Single(static r => r.IsT3InstanceDirectory).InstanceMapping;
            Expect(mapping is { State: "sole-principal", IdentityOrganizationType: "claude_max" }
                   && mapping.MappedAccount == personal,
                "Diagnostics must show the directory's mapping and plan type.");
            var bytes = StoredText(store.DatabasePath);
            Expect(!bytes.Contains("someone@example.invalid", StringComparison.Ordinal)
                   && !bytes.Contains(PersonalAccount.ToString(), StringComparison.OrdinalIgnoreCase),
                "Neither the e-mail nor the account UUID may be stored.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static Task OverageWeeklyLimitIsUnifiedAndKeepsItsTypeAsync()
    {
        var at = DateTimeOffset.UtcNow;
        var line = JsonSerializer.Serialize(new
        {
            type = "assistant",
            isApiErrorMessage = true,
            message = new { id = "msg_limit", model = "<synthetic>", content = new[] { new { type = "text", text = "limit" } } },
            apiErrorParams = new { rate_limit_info = new { rateLimitType = "seven_day_overage_included", resetsAt = at.AddDays(2).ToUnixTimeSeconds() } },
            timestamp = at.ToString("O"),
            sessionId = "s1"
        });
        var record = ClaudeCodeTranscriptParser.Parse(line, "s1");
        Expect(record is { Kind: ClaudeTranscriptKind.LimitHit, LimitKind: "weekly", LimitType: "seven_day_overage_included" },
            "seven_day_overage_included must count as the weekly limit and keep its original type.");
        Expect(ClaudeCodeTranscriptParser.NormalizeLimitKind("seven_day_overage_included") == "weekly",
            "Stored rows with the old kind must read as weekly.");
        return Task.CompletedTask;
    }

    private static async Task<Dictionary<string, (string Evidence, string? Account)>> EvidenceByMessageAsync(ClaudeCodeStore store)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.message_key, COALESCE(a.evidence, 'pending'), a.account
            FROM cc_messages m LEFT JOIN cc_message_attribution a USING(message_key);
            """;
        var result = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        }

        return result;
    }

    private static List<(long DecisionId, string? Account)> ReadDecisionAccounts(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT decision_id, account FROM cc_attribution_decisions ORDER BY decision_id;";
        using var reader = command.ExecuteReader();
        var rows = new List<(long DecisionId, string? Account)>();
        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
    }

    private static string StoredText(string databasePath)
    {
        var text = new StringBuilder();
        foreach (var path in new[] { databasePath, databasePath + "-wal" })
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.Latin1);
                text.Append(reader.ReadToEnd());
            }
        }

        return text.ToString();
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Write(string path, params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    private static string Owner(string sessionId, Guid account, Guid organization) =>
        JsonSerializer.Serialize(new
        {
            type = "session-owner",
            accountUuid = account.ToString(),
            organizationUuid = organization.ToString(),
            sessionId
        });

    private static string Prompt(string sessionId, DateTimeOffset at, string uuid) =>
        JsonSerializer.Serialize(new
        {
            parentUuid = (string?)null,
            isSidechain = false,
            type = "user",
            message = new { role = "user", content = "hello" },
            uuid,
            timestamp = at.ToString("O"),
            sessionId,
            entrypoint = "t3-code"
        });

    private static string Assistant(
        string sessionId,
        DateTimeOffset at,
        string messageId,
        long input,
        long output,
        bool sidechain = false) =>
        JsonSerializer.Serialize(new
        {
            parentUuid = "parent",
            isSidechain = sidechain,
            message = new
            {
                model = "claude-opus-5-5",
                id = messageId,
                type = "message",
                role = "assistant",
                content = new[] { new { type = "text", text = "ok" } },
                usage = new
                {
                    input_tokens = input,
                    cache_creation_input_tokens = 0,
                    cache_read_input_tokens = 0,
                    output_tokens = output
                }
            },
            requestId = "req_" + messageId,
            type = "assistant",
            uuid = Guid.NewGuid().ToString(),
            timestamp = at.ToString("O"),
            sessionId,
            entrypoint = "t3-code"
        });

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-claude-provenance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
