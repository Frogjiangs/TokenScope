using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// Changes of the Claude ledger that neither the end of a table nor <see cref="ClaudeLedgerCorrections"/>
/// shows to a reader that keeps what it has read. The collector makes none of them while it runs; repricing
/// at a start, a repair or another program does. Each one replaces the epoch, so the reader starts again.
/// <para>
/// One change the collector may make: a line read again says more about the file it stands in. That is about one
/// response, which is entered in the list of corrections and only read again.
/// </para>
/// </summary>
/// <remarks>One row for all of them: repricing touches every response, and must not enter as many lines.</remarks>
internal static class ClaudePageGuards
{
    internal const string Key = "page.ledger_epoch";
    private const string Changed = $"BEGIN UPDATE cc_meta SET value=hex(randomblob(16)) WHERE key='{Key}'; END";
    private static readonly Dictionary<string, string> Ledger = LedgerTriggers();
    // The quota evidence belongs to another store. That one refuses every change of a row, as long as nobody takes its triggers away.
    private static readonly Dictionary<string, string> Quota = new[] { "claude_instance_account_links", "cc_quota_observations",
        "cc_quota_readings", "claude_signal_decisions" }.SelectMany(static table => Of("quota_" + table, table)).ToDictionary(StringComparer.Ordinal);

    private static KeyValuePair<string, string> Trigger(string name, string when, string then = Changed) =>
        new($"cc_page_{name}", $"CREATE TRIGGER cc_page_{name} {when} {then}");

    // Whatever can happen to a table other than a row after the last one, and of the updates only these.
    private static KeyValuePair<string, string>[] Of(string name, string table, string? update = null) =>
    [
        // SQLite numbers a new row after the last one. One that is not the last was put there on purpose.
        Trigger(name + "_insert", $"AFTER INSERT ON {table} WHEN NEW.rowid<(SELECT MAX(rowid) FROM {table})"),
        Trigger(name + "_update", $"AFTER UPDATE ON {table}{(update is null ? "" : " WHEN " + update)}"),
        Trigger(name + "_delete", $"AFTER DELETE ON {table}")
    ];

    private static Dictionary<string, string> LedgerTriggers()
    {
        static string Row(string row, string columns) => $"({string.Join(',', columns.Split(' ').Select(column => $"{row}.{column}"))})";
        static string Moved(string columns) => $"{Row("OLD", columns)} IS NOT {Row("NEW", columns)}";
        return new KeyValuePair<string, string>[][]
        {
            [
                // What moves together with the counters is on the list of corrections.
                Trigger("cost", $"AFTER UPDATE ON cc_messages WHEN {Moved("cost_usd project_dir cwd speed web_search_requests source_path")} AND NOT ({
                    Moved("input_tokens cache_read_tokens cache_write_5m_tokens cache_write_1h_tokens output_tokens")})"),
                Trigger("source_again", $"AFTER UPDATE ON cc_message_sources WHEN {Moved("session_id parent_path "
                    + "owner_account owner_organization owner_seq owner_conflict owner_rejected first_seen_at")}",
                    "BEGIN INSERT INTO cc_ledger_corrections(message) SELECT rowid FROM cc_messages WHERE message_key=NEW.message_key; END")
            ],
            Of("source", "cc_message_sources", Moved("rowid message_key source_path")),
            // Another account comes with a decision made just now, which is appended. Nothing else tells of one without it.
            Of("account", "cc_message_attribution", $"{Moved("rowid message_key")} "
                + $"OR {Moved("account evidence")} AND NOT EXISTS (SELECT 1 FROM cc_attribution_decisions AS decision "
                + "WHERE decision.decision_id=NEW.decision_id AND decision.message_key=NEW.message_key "
                + "AND NEW.decision_id>IFNULL(OLD.decision_id,0) AND decision.decided_at=(SELECT latest.decided_at "
                + "FROM cc_attribution_decisions AS latest ORDER BY latest.decision_id DESC LIMIT 1))"),
            Of("decision", "cc_attribution_decisions"),
            // A segment is stored before it begins. Whoever waits for that looks for it.
            Of("owner", "cc_owner_segments", $"{Moved("rowid path seq root_path session_id owner_account "
                + "owner_organization recorded_at")} OR OLD.starts_at IS NOT NULL AND {Moved("starts_at")}"),
            Of("desktop", "cc_desktop_message_accounts", Moved("rowid message_key account_key")),
            Of("copy", "cc_message_observations"),
            Of("side", "cc_side_calls")
        }.SelectMany(static triggers => triggers).ToDictionary(StringComparer.Ordinal);
    }

    internal static Task EnsureAsync(SqliteConnection db, CancellationToken token) => EnsureAsync(db, Ledger, token);
    internal static Task EnsureQuotaAsync(SqliteConnection db, CancellationToken token) => EnsureAsync(db, Quota, token);

    private static async Task EnsureAsync(SqliteConnection db, Dictionary<string, string> triggers, CancellationToken token)
    {
        await using (var read = db.CreateCommand())
            if (await ReadAsync(read, triggers, token) is not null) return;

        await using var transaction = (SqliteTransaction)await db.BeginTransactionAsync(token);
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (await ReadAsync(command, triggers, token) is null)
        {
            foreach (var (name, definition) in triggers)
            {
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

    /// <summary>
    /// The epoch, or null when the guards are not all in place. Their definitions only change together with the
    /// schema version, so a reader asks for them once for each.
    /// </summary>
    internal static Task<string?> ReadAsync(SqliteCommand command, CancellationToken token) => ReadAsync(command, Ledger, token);
    internal static async Task<bool> HasQuotaAsync(SqliteCommand command, CancellationToken token) =>
        await ReadAsync(command, Quota, token) is not null;

    private static async Task<string?> ReadAsync(SqliteCommand command, Dictionary<string, string> triggers, CancellationToken token)
    {
        command.CommandText = "SELECT name, sql FROM sqlite_schema WHERE type='trigger' AND name GLOB 'cc_page_*';";
        var found = 0;
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                if (!triggers.TryGetValue(reader.GetString(0), out var expected)) continue;
                if (reader.IsDBNull(1) || reader.GetString(1) != expected) return null;
                found++;
            }
        if (found != triggers.Count) return null;
        command.CommandText = $"SELECT value FROM cc_meta WHERE key='{Key}';";
        return await command.ExecuteScalarAsync(token) as string;
    }
}
