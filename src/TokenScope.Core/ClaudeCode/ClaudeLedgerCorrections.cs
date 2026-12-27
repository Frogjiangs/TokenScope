using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// What happened to the stored responses other than new ones at the end. A reader that keeps what it has
/// read follows two things: the end of the tables and the end of this list. A correction names the row it
/// changed. Whatever cannot be told by a row (one taken out, put in between, moved or given another key)
/// is entered as NULL: anything may have changed.
/// </summary>
/// <remarks>
/// A new response enters nothing here, so it does not cost another page. Of twenty thousand responses about
/// a hundred and fifty are completed after they were stored.
/// </remarks>
internal static class ClaudeLedgerCorrections
{
    private const string Table = "CREATE TABLE cc_ledger_corrections(id INTEGER PRIMARY KEY, message INTEGER)";
    private static readonly Dictionary<string, string> Triggers = BuildTriggers();

    private static Dictionary<string, string> BuildTriggers()
    {
        const string place = "rowid message_key session_id observed_at";
        const string usage = "model is_sidechain input_tokens cache_read_tokens cache_write_5m_tokens cache_write_1h_tokens output_tokens";
        const string anything = "BEGIN INSERT INTO cc_ledger_corrections(message) VALUES(NULL); END";
        static string Of(string row, string columns) => $"({string.Join(',', columns.Split(' ').Select(column => $"{row}.{column}"))})";
        static string Moved(string columns) => $"{Of("OLD", columns)} IS NOT {Of("NEW", columns)}";
        var triggers = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string name, string body) => triggers.Add($"cc_corrections_{name}", $"CREATE TRIGGER cc_corrections_{name} {body}");

        // SQLite numbers a new row after the last one. One that is not the last was put there on purpose.
        Add("message_insert", $"AFTER INSERT ON cc_messages WHEN NEW.rowid<(SELECT MAX(rowid) FROM cc_messages) {anything}");
        // Repricing changes cost_usd alone, which no reader of this list keeps.
        Add("message_update", $"AFTER UPDATE ON cc_messages WHEN {Moved(place + " " + usage)} "
            + $"BEGIN INSERT INTO cc_ledger_corrections(message) VALUES(CASE WHEN {Moved(place)} THEN NULL ELSE NEW.rowid END); END");
        Add("message_delete", $"AFTER DELETE ON cc_messages {anything}");
        Add("line_insert", $"AFTER INSERT ON cc_record_uuids WHEN NEW.rowid<(SELECT MAX(rowid) FROM cc_record_uuids) {anything}");
        Add("line_update", $"AFTER UPDATE ON cc_record_uuids WHEN {Moved("rowid uuid message_key")} {anything}");
        Add("line_delete", $"AFTER DELETE ON cc_record_uuids {anything}");
        foreach (var change in new[] { "UPDATE", "DELETE" })
            Add("kept_" + change.ToLowerInvariant(), $"BEFORE {change} ON cc_ledger_corrections "
                + "BEGIN SELECT RAISE(ABORT,'cc_ledger_corrections is append-only'); END");
        return triggers;
    }

    internal static async Task EnsureAsync(SqliteConnection db, CancellationToken token)
    {
        await using (var read = db.CreateCommand())
            if (await IsCompleteAsync(read, token)) return;

        await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync(token);
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (!await IsCompleteAsync(command, token))
        {
            command.CommandText = Table.Replace("TABLE", "TABLE IF NOT EXISTS", StringComparison.Ordinal);
            await command.ExecuteNonQueryAsync(token);
            foreach (var (name, definition) in Triggers)
            {
                command.CommandText = $"DROP TRIGGER IF EXISTS {name}; {definition};";
                await command.ExecuteNonQueryAsync(token);
            }

            // Nobody kept this list until now.
            command.CommandText = "INSERT INTO cc_ledger_corrections(message) VALUES(NULL);";
            await command.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
    }

    /// <summary>
    /// Whether the list can be relied on. That only changes together with the schema version, so a reader
    /// asks once for each.
    /// </summary>
    internal static async Task<bool> IsCompleteAsync(SqliteCommand command, CancellationToken token)
    {
        command.CommandText = "SELECT name, sql FROM sqlite_schema WHERE name = 'cc_ledger_corrections' OR name GLOB 'cc_corrections_*';";
        var found = 0;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var name = reader.GetString(0);
            var expected = name == "cc_ledger_corrections" ? Table : Triggers.GetValueOrDefault(name);
            if (expected is null) continue;
            if (reader.IsDBNull(1) || reader.GetString(1) != expected) return false;
            found++;
        }
        return found == Triggers.Count + 1;
    }
}
