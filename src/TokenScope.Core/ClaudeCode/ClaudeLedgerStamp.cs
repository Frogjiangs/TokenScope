using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

// Quota receipts share this database with the overview, but do not change
// its messages or aliases. Keep ordinary appends on the same WAL page as
// their file checkpoint. The exceptional path also covers independent writers.
internal readonly record struct ClaudeLedgerStamp(long Schema, string Epoch, string FileVersions)
{
    private const string Key = "overview.ledger_epoch";
    private const string Rotate = "UPDATE cc_meta SET value=hex(randomblob(16)) WHERE key='" + Key + "'";
    private static readonly Dictionary<string, string> Definitions = BuildTriggers();

    private static Dictionary<string, string> BuildTriggers()
    {
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string name, string body) => definitions.Add(name, $"CREATE TRIGGER {name} {body}");
        foreach (var table in new[] { "cc_messages", "cc_record_uuids" })
        {
            foreach (var action in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var row = action == "DELETE" ? "OLD" : "NEW";
                // Repricing touches cost_usd without changing an overview fact.
                var changed = table == "cc_messages" && action == "UPDATE"
                    ? "WHEN (OLD.rowid,OLD.message_key,OLD.session_id,OLD.observed_at,OLD.model,OLD.is_sidechain,"
                        + "OLD.input_tokens,OLD.cache_read_tokens,OLD.cache_write_5m_tokens,OLD.cache_write_1h_tokens,OLD.output_tokens)"
                        + " IS NOT (NEW.rowid,NEW.message_key,NEW.session_id,NEW.observed_at,NEW.model,NEW.is_sidechain,"
                        + "NEW.input_tokens,NEW.cache_read_tokens,NEW.cache_write_5m_tokens,NEW.cache_write_1h_tokens,NEW.output_tokens) "
                    : "";
                // changes() here refers to the preceding UPDATE inside this
                // trigger. A first message can arrive before its cc_files row.
                Add($"cc_overview_{table}_{action}", $"AFTER {action} ON {table} "
                    + changed + $"BEGIN UPDATE cc_files SET ledger_revision=randomblob(16) WHERE path={row}.source_path; "
                    + $"{Rotate} AND changes()=0; END");
            }
        }

        // Give replacement rows a fresh identity even if REPLACE suppressed
        // the delete trigger. A new transcript needs only its own cursor page.
        Add("cc_overview_file_insert", "AFTER INSERT ON cc_files "
            + "BEGIN UPDATE cc_files SET ledger_revision=randomblob(16) WHERE rowid=NEW.rowid; END");
        Add("cc_overview_file_delete", $"AFTER DELETE ON cc_files BEGIN {Rotate}; END");
        Add("cc_overview_file_reset", "AFTER UPDATE ON cc_files "
            + "WHEN NEW.path IS NOT OLD.path OR NEW.rowid <> OLD.rowid "
            + "OR (NEW.ledger_revision IS NOT OLD.ledger_revision "
            + $"AND (typeof(NEW.ledger_revision)<>'blob' OR length(NEW.ledger_revision)<>16)) BEGIN {Rotate}; END");
        return definitions;
    }

    // Triggers on cc_messages can survive a lost cc_files table. SQLite
    // prepares their bodies even for cost-only updates, before testing WHEN.
    internal static async Task EnsureColumnAsync(SqliteConnection db, CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM pragma_table_info('cc_files') WHERE name='ledger_revision';";
        if (await command.ExecuteScalarAsync(token) is not null) return;
        command.CommandText = "ALTER TABLE cc_files ADD COLUMN ledger_revision BLOB;";
        await command.ExecuteNonQueryAsync(token);
    }

    internal static async Task EnsureAsync(SqliteConnection db, CancellationToken token)
    {
        using (var read = db.BeginTransaction(deferred: true))
        {
            var valid = await ReadEpochAsync(db, read, token) is not null;
            await read.CommitAsync(token);
            if (valid) return;
        }

        using var transaction = db.BeginTransaction();
        if (await ReadEpochAsync(db, transaction, token) is null)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            foreach (var (name, definition) in Definitions)
            {
                // Only these owned names can be replaced. A user may have
                // unrelated triggers sharing the same prefix.
                command.CommandText = $"DROP TRIGGER IF EXISTS {name}; {definition};";
                await command.ExecuteNonQueryAsync(token);
            }

            command.CommandText = $"""
                INSERT INTO cc_meta(key,value) VALUES ('{Key}',hex(randomblob(16)))
                ON CONFLICT(key) DO UPDATE SET value=excluded.value;
                """;
            await command.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
    }

    private static async Task<string?> ReadEpochAsync(
        SqliteConnection db, SqliteTransaction transaction, CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name,sql FROM sqlite_schema WHERE type='trigger' AND name GLOB 'cc_overview_*';";
        using (var rows = await command.ExecuteReaderAsync(token))
        {
            var count = 0;
            while (await rows.ReadAsync(token))
            {
                if (!Definitions.TryGetValue(rows.GetString(0), out var expected)) continue;
                if (rows.IsDBNull(1) || rows.GetString(1) != expected) return null;
                count++;
            }
            if (count != Definitions.Count) return null;
        }
        command.CommandText = $"SELECT value FROM cc_meta WHERE key='{Key}';";
        return await command.ExecuteScalarAsync(token) is string { Length: 32 } epoch ? epoch : null;
    }

    // Read under the same pinned snapshot as the ledger. An unavailable
    // proof falls back to rebuilding the ledger in that very transaction.
    internal static async Task<ClaudeLedgerStamp?> ReadAsync(
        SqliteConnection db, SqliteTransaction transaction, CancellationToken token)
    {
        try
        {
            var epoch = await ReadEpochAsync(db, transaction, token);
            if (epoch is null) return null;
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "PRAGMA main.schema_version;";
            var schema = (long)(await command.ExecuteScalarAsync(token))!;
            // Compare all file stamps in order. Untouched pre-upgrade rows
            // have no stamp until a message or an alias changes.
            command.CommandText = """
                SELECT COALESCE(group_concat(hex(ledger_revision),''),'')
                FROM (SELECT ledger_revision FROM cc_files WHERE ledger_revision IS NOT NULL ORDER BY rowid)
                HAVING COUNT(*) FILTER (WHERE typeof(ledger_revision)<>'blob' OR length(ledger_revision)<>16)=0;
                """;
            return await command.ExecuteScalarAsync(token) is string versions
                ? new ClaudeLedgerStamp(schema, epoch, versions) : null;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 1 or 18)
        {
            // Missing metadata or an oversized stamp list affects only reuse.
            token.ThrowIfCancellationRequested();
            return null;
        }
    }
}
