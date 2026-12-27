using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeCodeStore
{
    private static async Task InitializeSideCallsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS cc_side_calls (
                call_key TEXT PRIMARY KEY,
                root_kind TEXT NOT NULL,
                session_key TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                plugin TEXT,
                source TEXT,
                model TEXT NOT NULL,
                recorded_at TEXT
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ix_cc_side_calls_native
                ON cc_side_calls (session_key, observed_at, COALESCE(plugin, ''));
            CREATE INDEX IF NOT EXISTS ix_cc_side_calls_observed ON cc_side_calls (observed_at);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "SELECT 1 FROM pragma_table_info('cc_side_calls') WHERE name='recorded_at';";
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
        {
            command.CommandText = "ALTER TABLE cc_side_calls ADD COLUMN recorded_at TEXT;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    internal async Task<int> SaveSideCallsAsync(
        IReadOnlyList<ClaudeSideCall> calls, CancellationToken cancellationToken)
    {
        if (calls.Count == 0) return 0;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT OR IGNORE INTO cc_side_calls (call_key, root_kind, session_key, observed_at, plugin, source, model, recorded_at)
            VALUES ($key, $root, $session, $at, $plugin, $source, $model, $recorded);
            """;
        int added = 0;
        var recorded = Format(DateTimeOffset.UtcNow);
        foreach (var call in calls)
        {
            insert.Parameters.Clear();
            AddParameter(insert, "$key", call.CallKey);
            AddParameter(insert, "$root", call.RootKind);
            AddParameter(insert, "$session", call.SessionKey);
            AddParameter(insert, "$at", Format(call.ObservedAt));
            AddParameter(insert, "$plugin", call.Plugin);
            AddParameter(insert, "$source", call.Source);
            AddParameter(insert, "$model", call.Model);
            AddParameter(insert, "$recorded", recorded);
            added += await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    /// <summary>
    /// Observed side-call attempts, separate from precise usage and without
    /// account attribution. Intended for detecting contaminated quota spans.
    /// </summary>
    public async Task<IReadOnlyList<ClaudeSideCall>> GetSideCallsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT call_key, root_kind, session_key, observed_at, plugin, source, model
            FROM cc_side_calls WHERE observed_at >= $from AND observed_at < $to
            ORDER BY observed_at, call_key;
            """;
        AddParameter(command, "$from", Format(from));
        AddParameter(command, "$to", Format(to));
        var calls = new List<ClaudeSideCall>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            calls.Add(new ClaudeSideCall(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                ParseTime(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6)));
        }
        return calls;
    }
}
