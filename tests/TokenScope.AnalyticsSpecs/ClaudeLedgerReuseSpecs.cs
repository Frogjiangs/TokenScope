using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Monitoring;
using TokenScope.Core.T3Code;

internal static class ClaudeLedgerReuseSpecs
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-claude-pass-");
        var path = Path.Combine(root.FullName, "fixture.db");
        var service = new T3CodeAnalyticsService([]);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Default, Pooling = true };
        try
        {
            var store = new ClaudeCodeStore(path);
            await store.InitializeAsync();
            var signals = new ClaudeQuotaSignalStore(path);
            await signals.InitializeAsync();
            var metrics = new RuntimeOperationMetrics();
            var at = DateTimeOffset.UtcNow;
            var status = new ClaudeCodeCollectorStatus("ready", [], 1, at, at, 2, null);
            service.AttachClaudeLedger(store, () => status);
            var record = new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "s", at.AddMinutes(-1))
            {
                MessageKey = "m1", RecordUuid = "u1", Model = "model", InputTokens = 10, OutputTokens = 2
            };
            var file = Path.Combine(root.FullName, "s.jsonl");
            await store.ApplyAsync(file, "s", "project", false,
                [record, record with { MessageKey = "m2", RecordUuid = "u2" }], 2, 2, at);
            var original = await service.ReadClaudePassAsync(at, metrics, default);
            Check(original.Rows.Length == 2 && original.Anchors.Count == 2 && original.Complete,
                "Missing message or alias baseline.");

            // A real quota cursor commits on another connection to the same database.
            await signals.InsertBatchAsync([], "spec.cursor", "next", default);
            status = status with { TranscriptScanPending = true };
            var cursor = await service.ReadClaudePassAsync(at, metrics, default);
            Check(ReferenceEquals(original.Usage, cursor.Usage)
                && ReferenceEquals(original.Usage.Days(), cursor.Usage.Days())
                && ReferenceEquals(original.Usage.Turns, cursor.Usage.Turns)
                && original.Rows.SequenceEqual(cursor.Rows)
                && original.Anchors.Count == cursor.Anchors.Count
                && original.Anchors.All(p => cursor.Anchors.GetValueOrDefault(p.Key) == p.Value),
                "Moving only the quota cursor rebuilt the entire Claude message ledger.");
            Check(!cursor.Complete, "Reusing message facts froze collector coverage.");

            using var peer = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false }.ToString());
            await peer.OpenAsync();
            async Task Change(string sql, string what)
            {
                using var command = peer.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
                await Compare(at, what);
            }

            async Task Compare(DateTimeOffset cutoff, string what)
            {
                var live = await service.ReadClaudePassAsync(cutoff, metrics, default);
                var full = await service.ReadOverviewClaudeAsync(cutoff, default);
                Check(live.Rows.SequenceEqual(full.Rows) && live.DeepSeek.SequenceEqual(full.DeepSeek)
                    && live.Anchors.Count == full.Anchors.Count && full.Anchors.All(p =>
                        live.Anchors.GetValueOrDefault(p.Key) == p.Value) && live.Complete == full.Complete,
                    $"Cached ledger diverged from a full pass after {what}.");
            }

            // Fail after the new source and the first message were written.
            // Neither can survive the failed batch.
            using (var fail = peer.CreateCommand())
            {
                fail.CommandText = "CREATE TRIGGER abort_link BEFORE INSERT ON cc_record_uuids "
                    + "WHEN NEW.uuid='abort' BEGIN SELECT RAISE(ABORT,'stop at link'); END;";
                await fail.ExecuteNonQueryAsync();
                var interrupted = Path.Combine(root.FullName, "interrupted.jsonl");
                try
                {
                    await store.ApplyAsync(interrupted, "new", "project", false,
                        [record with { SessionId = "new", RecordUuid = "abort", MessageKey = "lost" }], 4, 4, at);
                    throw new InvalidOperationException("Failure injection was not reached.");
                }
                catch (SqliteException failure) when (failure.SqliteErrorCode == 19
                    && failure.Message.Contains("stop at link", StringComparison.Ordinal)) { }
                fail.CommandText = "SELECT (SELECT COUNT(*) FROM cc_files WHERE session_id='new') "
                    + "+ (SELECT COUNT(*) FROM cc_messages WHERE message_key='lost')";
                Check(await fail.ExecuteScalarAsync() is 0L, "An interrupted first message leaked its cursor.");
                fail.CommandText = "DROP TRIGGER abort_link;";
                await fail.ExecuteNonQueryAsync();
            }
            await Compare(at, "failed first batch");
            async Task<string> Epoch()
            {
                using var query = peer.CreateCommand();
                query.CommandText = "SELECT value FROM cc_meta WHERE key='overview.ledger_epoch'";
                return (string)(await query.ExecuteScalarAsync())!;
            }

            var initialEpoch = await Epoch();
            var first = await service.ReadClaudePassAsync(at, metrics, default);
            await Change("UPDATE cc_messages SET cost_usd=13.7", "reprice only");
            var repriced = await service.ReadClaudePassAsync(at, metrics, default);
            Check(ReferenceEquals(first.Usage, repriced.Usage)
                && ReferenceEquals(first.Usage.Days(), repriced.Usage.Days())
                && ReferenceEquals(first.Usage.Turns, repriced.Usage.Turns)
                && first.Rows.SequenceEqual(repriced.Rows),
                "Repricing rebuilt message usage.");
            await Change("UPDATE cc_messages SET input_tokens=31 WHERE message_key='m1'", "in-place usage");
            Check(initialEpoch == await Epoch(), "An in-file change dirtied the shared metadata page.");
            await Change("UPDATE cc_record_uuids SET message_key='m2' WHERE uuid='u1'", "alias remap");
            await Change("UPDATE cc_messages SET model='deepseek-v4.1-flash:1214' WHERE message_key='m1'",
                "provider correction");
            await Change("DELETE FROM cc_record_uuids WHERE uuid='u1'", "deleting an earlier alias");
            await Change("INSERT INTO cc_record_uuids(rowid,uuid,message_key,source_path,first_seen_at) "
                + "VALUES(1,'restored','m2','source','now')", "filling a rowid gap");
            await Change("PRAGMA recursive_triggers=OFF; INSERT OR REPLACE INTO cc_record_uuids "
                + "(rowid,uuid,message_key,source_path,first_seen_at) VALUES(1,'renamed','m2','source','now')",
                "replacing without a delete notification");
            await Change("INSERT OR REPLACE INTO cc_record_uuids "
                + "(rowid,uuid,message_key,source_path,first_seen_at) VALUES(-1,'negative','m2','source','now')",
                "explicit negative rowid");
            await Change("BEGIN; UPDATE cc_messages SET output_tokens=777; ROLLBACK;", "rollback");
            await store.ApplyAsync(file, "s", "project", false,
                [record with { MessageKey = "m3", RecordUuid = "u3", Timestamp = at.AddMinutes(2) }], 3, 3, at);
            await Compare(at, "future append");
            await Compare(at.AddMinutes(3), "passing the future timestamp");
            await Compare(at.AddMinutes(-5), "moving back before the ledger");
            await Compare(at, "returning to the original time");
            await Change("UPDATE cc_files SET ledger_revision=NULL", "resetting the progress stamps");
            await Change("BEGIN; UPDATE cc_messages SET output_tokens=17 WHERE message_key='m2'; "
                + "UPDATE cc_files SET ledger_revision=NULL; COMMIT;", "restoring the same file stamps after a correction");
            await Change("BEGIN; UPDATE cc_messages SET output_tokens=18 WHERE message_key='m2'; "
                + "INSERT OR REPLACE INTO cc_files(path,size,last_write_at,offset,updated_at) "
                + "SELECT path,size,last_write_at,offset,updated_at FROM cc_files; COMMIT;",
                "replacing a cursor without recursive delete triggers");
            await Change("DELETE FROM cc_files", "a missing file cursor");
            await Change("UPDATE cc_messages SET output_tokens=19 WHERE message_key='m2'", "no matching source");
            await Change("DELETE FROM cc_record_uuids WHERE uuid='renamed'", "removing an orphan alias");

            // Even a trigger of the expected name is insufficient evidence
            // when its body was replaced. Both reads must see the changes.
            await Change("DROP TRIGGER cc_overview_cc_messages_UPDATE; "
                + "CREATE TRIGGER cc_overview_cc_messages_UPDATE AFTER UPDATE ON cc_messages "
                + "BEGIN SELECT 1; END;", "substituting a trigger");
            await Change("UPDATE cc_messages SET output_tokens=20 WHERE message_key='m2'", "a disabled trigger");
            await Change("UPDATE cc_meta SET value='old' WHERE key='overview.ledger_epoch'; "
                + "CREATE TRIGGER cc_overview_unrelated AFTER INSERT ON cc_sessions BEGIN SELECT 1; END;",
                "an invalid epoch and an unrelated trigger");
            await store.InitializeAsync();
            var restored = await service.ReadClaudePassAsync(at, metrics, default);
            await signals.InsertBatchAsync([], "spec.cursor", "repaired", default);
            var reused = await service.ReadClaudePassAsync(at, metrics, default);
            using (var check = peer.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name='cc_overview_unrelated'";
                Check(ReferenceEquals(restored.Usage, reused.Usage)
                    && ReferenceEquals(restored.Usage.Days(), reused.Usage.Days())
                    && ReferenceEquals(restored.Usage.Turns, reused.Usage.Turns)
                    && restored.Rows.SequenceEqual(reused.Rows)
                    && (await Epoch()).Length == 32
                    && await check.ExecuteScalarAsync() is 1L, "Initialization did not repair only its own proof.");
            }
            await Change("DROP TRIGGER cc_overview_cc_messages_UPDATE", "a missing trigger");
            await Change("UPDATE cc_messages SET output_tokens=21 WHERE message_key='m2'", "no trigger");
            await store.InitializeAsync();
            await Change("UPDATE cc_messages SET output_tokens=22 WHERE message_key='m2'", "restored tracking");
            await Change("DROP TABLE cc_meta", "loss of auxiliary metadata with readable usage");

            // File triggers disappear with their own table, but the message
            // triggers survive. Repricing prepares them before evaluating WHEN.
            await Change("DROP TABLE cc_files", "loss of the cursor table as well");
            await store.InitializeAsync();
            await Compare(at.AddMinutes(3), "recreating both tables before repricing");
            using (var gap = peer.CreateCommand())
            {
                gap.CommandText = """
                    DROP TABLE cc_files;
                    CREATE TABLE cc_files(path TEXT PRIMARY KEY,session_id TEXT,project_dir TEXT,
                        is_subagent INTEGER NOT NULL DEFAULT 0,size INTEGER NOT NULL,
                        last_write_at TEXT NOT NULL,offset INTEGER NOT NULL,updated_at TEXT NOT NULL);
                    DELETE FROM cc_meta WHERE key='pricing_source';
                    """;
                await gap.ExecuteNonQueryAsync();
            }
            await store.InitializeAsync();
            await store.InitializeAsync();
            await Compare(at.AddMinutes(3), "resuming after an interrupted legacy schema rebuild");
            var recovered = await service.ReadClaudePassAsync(at.AddMinutes(3), metrics, default);
            Check(recovered.Rows.Length + recovered.DeepSeek.Length == 3,
                "Recreating auxiliary tables discarded previously collected messages.");
        }
        finally
        {
            service.CloseClaudePass();
            using var pool = new SqliteConnection(connectionString.ToString());
            SqliteConnection.ClearPool(pool);
            root.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
