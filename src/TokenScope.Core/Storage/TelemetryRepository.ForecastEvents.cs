using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // Decision audit is append-only and physically separate from source facts.
    // Snapshot reads and offline replays never append. Repeated dashboard
    // fetches of a reconstructed reversal share a deterministic event key.
    internal async Task RecordForecastReversalsAsync(IReadOnlyList<AlarmReversal> rows, CancellationToken token)
    {
        var file = Path.Combine(Path.GetDirectoryName(_databasePath)!, "quota-forecast-events.db");
        if (rows.Count == 0 && !File.Exists(file)) return;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false
        }.ToString());
        await db.OpenAsync(token);
        await SqliteSession.ConfigureAsync(db, token);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS quota_forecast_change_events(
                window_key TEXT NOT NULL, observed_at TEXT NOT NULL, point REAL NOT NULL,
                confirmed_at TEXT NOT NULL, predicted_low REAL NOT NULL, predicted REAL NOT NULL, predicted_high REAL,
                observed_low REAL NOT NULL, observed REAL NOT NULL, observed_high REAL,
                rule TEXT NOT NULL, outcome TEXT NOT NULL,
                PRIMARY KEY (window_key,observed_at,rule,outcome)
            ) WITHOUT ROWID;
            CREATE TRIGGER IF NOT EXISTS quota_forecast_change_events_immutable_change
            BEFORE UPDATE ON quota_forecast_change_events
            BEGIN SELECT RAISE(ABORT,'quota_forecast_change_events is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS quota_forecast_change_events_immutable_remove
            BEFORE DELETE ON quota_forecast_change_events
            BEGIN SELECT RAISE(ABORT,'quota_forecast_change_events is append-only'); END;
            """;
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = """
            INSERT OR IGNORE INTO quota_forecast_change_events
            VALUES ($window,$at,$point,$confirmed,$pl,$pv,$ph,$ol,$ov,$oh,$rule,'false_alarm')
            """;
        foreach (var row in rows)
        {
            cmd.Parameters.Clear();
            AddParameter(cmd, "$window", row.WindowKey);
            var e = row.Evidence;
            AddParameter(cmd, "$at", e.At.UtcDateTime.ToString("O"));
            AddParameter(cmd, "$confirmed", e.ConfirmedAt.UtcDateTime.ToString("O"));
            AddParameter(cmd, "$point", e.Point);
            AddParameter(cmd, "$rule", e.Rule);
            AddParameter(cmd, "$pl", e.Predicted.Low);
            AddParameter(cmd, "$pv", e.Predicted.Value);
            AddParameter(cmd, "$ph", e.Predicted.High);
            AddParameter(cmd, "$ol", e.Observed.Low);
            AddParameter(cmd, "$ov", e.Observed.Value);
            AddParameter(cmd, "$oh", e.Observed.High);
            await cmd.ExecuteNonQueryAsync(token);
        }
        tx.Commit();
    }
}
