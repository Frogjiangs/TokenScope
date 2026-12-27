using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    internal string CalibrationFile => Path.Combine(Path.GetDirectoryName(_databasePath)!, "quota-calibration.db");

    // Separate clocks even when their physical window and forecast IDs coincide.
    private static string CalibrationMethod(bool live)
    {
        var method = live ? CalibrationArchive.Version : CalibrationArchive.Version + ":event";
        return ActiveCodexUsageLedgerGeneration == 1 ? method : $"{method}:ledger-{ActiveCodexUsageLedgerGeneration}";
    }

    private static readonly JsonSerializerOptions CalibrationJson = new(JsonSerializerDefaults.Web);

    internal async Task<string?> CalibrationMarkerAsync(CancellationToken token)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await connection.OpenAsync(token);
        await SqliteSession.ConfigureAsync(connection, token);
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT printf('%s|%s|%d|%g|%s', window_name, plan_type, window_minutes,
                           used_percent, strftime('%Y%m%d%H','now'))
            FROM quota_samples WHERE quality_epoch=$epoch AND provider='codex'
            ORDER BY observed_at DESC LIMIT 1
            """;
        AddParameter(query, "$epoch", CurrentQualityEpoch);
        return await query.ExecuteScalarAsync(token) as string;
    }

    internal async Task<CalibrationArchive> ReadCalibrationAsync(DateTimeOffset at, CancellationToken token, bool live = false)
    {
        var archive = new CalibrationArchive { Live = live };
        if (!File.Exists(CalibrationFile)) return archive;
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = CalibrationFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await db.OpenAsync(token);
        await SqliteSession.ConfigureAsync(db, token);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        AddParameter(cmd, "$method", CalibrationMethod(live));
        AddParameter(cmd, "$live", live ? 1 : 0);
        AddParameter(cmd, "$at", at.UtcDateTime.ToString("O"));
        var history = cmd.Parameters.Add("$history", SqliteType.Integer);

        async Task Read<T>(string table, Dictionary<string, T> rows) where T : ICalibrationEntry
        {
            // End is not the arrival time. Read predecessors before applying
            // the payload cutoff, otherwise a later correction can mask them.
            history.Value = typeof(T) == typeof(CalibrationSpan) || typeof(ICalibrationRevision).IsAssignableFrom(typeof(T)) ? 1 : 0;
            // Target facts share the append-only event log, never the
            // promotion or score collections. Keys partition both payloads.
            var partition = typeof(T) == typeof(TargetRecord) ? "AND e.record_key GLOB 'target:*'"
                : typeof(T) == typeof(PromotionEvent) ? "AND e.record_key NOT GLOB 'target:*'" : "";
            cmd.CommandText = $"""
                SELECT record_key, payload, recorded_at FROM {table} AS e
                WHERE e.provider='codex' AND e.method=$method AND e.event_at <= $at
                    {partition}
                    AND ($live=0 OR e.recorded_at <= $at)
                    AND ($history OR NOT EXISTS (SELECT 1 FROM {table} AS newer
                        WHERE newer.provider=e.provider AND newer.method=e.method
                            AND newer.supersedes=e.id AND newer.event_at <= $at
                            AND ($live=0 OR newer.recorded_at <= $at)))
                ORDER BY id
                """;
            using var r = await cmd.ExecuteReaderAsync(token);
            while (r.Read())
            {
                token.ThrowIfCancellationRequested();
                var id = r.GetString(0);
                var value = JsonSerializer.Deserialize<T>(r.GetString(1), CalibrationJson)!;
                if (live) value.RecordedAt = r.GetDateTimeOffset(2);
                if (value.VisibleAt > at) continue;
                archive.Restore(rows, id, value);
            }
        }
        await Read("quota_calibration_spans", archive.Spans);
        await Read("quota_forecast_journal", archive.Journal);
        await Read("quota_forecast_scores", archive.Scores);
        await Read("quota_calibration_events", archive.Events);
        await Read("quota_calibration_events", archive.Targets);
        return archive;
    }

    internal async Task SaveCalibrationAsync(CalibrationArchive data, CancellationToken token)
    {
        if (data.Pending.Count == 0) return;
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = CalibrationFile, Pooling = false
        }.ToString());
        await db.OpenAsync(token);
        await SqliteSession.ConfigureAsync(db, token);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        // Predictions and initial assessments stay immutable. A correction
        // references its predecessor and can never overwrite another version.
        async Task Write<T>(string table, Dictionary<string, T> rows,
            Func<T, (string Stream, string Regime, string Window, DateTimeOffset At)> info, bool supersedable = false)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = $"""
                CREATE TABLE IF NOT EXISTS {table} (
                    id INTEGER PRIMARY KEY,
                    provider TEXT NOT NULL DEFAULT 'codex',
                    record_key TEXT NOT NULL, stream_key TEXT NOT NULL,
                    regime_id TEXT NOT NULL, window_key TEXT NOT NULL, method TEXT NOT NULL,
                    event_at TEXT NOT NULL, recorded_at TEXT NOT NULL, payload TEXT NOT NULL,
                    supersedes INTEGER REFERENCES {table}(id)
                );
                CREATE INDEX IF NOT EXISTS ix_{table}_origin ON {table}(method,record_key,id);
                CREATE UNIQUE INDEX IF NOT EXISTS ix_{table}_child ON {table}(supersedes);
                CREATE TRIGGER IF NOT EXISTS {table}_immutable_change BEFORE UPDATE ON {table}
                BEGIN SELECT RAISE(ABORT,'{table} is append-only'); END;
                CREATE TRIGGER IF NOT EXISTS {table}_immutable_remove BEFORE DELETE ON {table}
                BEGIN SELECT RAISE(ABORT,'{table} is append-only'); END;
                """;
            await cmd.ExecuteNonQueryAsync(token);
            var revisioned = typeof(ICalibrationRevision).IsAssignableFrom(typeof(T));
            var append = revisioned
                ? "COALESCE(json_extract(p.payload,'$.revision'),-1) + 1 = json_extract($json,'$.revision')"
                : $"""
                  p.id IS NULL OR (p.payload <> $json AND NOT EXISTS (
                      SELECT 1 FROM {table} WHERE provider='codex' AND method=$method
                          AND record_key=$key AND payload=$json))
                  """;
            cmd.CommandText = supersedable || revisioned ? $"""
                WITH prior AS (
                    SELECT id,payload FROM {table} WHERE provider='codex' AND method=$method AND record_key=$key
                    ORDER BY id DESC LIMIT 1
                )
                INSERT INTO {table}(provider,record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,payload,supersedes)
                SELECT 'codex',$key,$stream,$regime,$window,$method,$event,$recorded,$json,p.id
                FROM (SELECT 1) LEFT JOIN prior p ON 1 WHERE {append}
                """ : $"""
                INSERT INTO {table}(provider,record_key,stream_key,regime_id,window_key,method,event_at,recorded_at,payload)
                SELECT 'codex',$key,$stream,$regime,$window,$method,$event,$recorded,$json
                WHERE NOT EXISTS (SELECT 1 FROM {table} WHERE provider='codex' AND method=$method AND record_key=$key)
                """;
            AddParameter(cmd, "$method", CalibrationMethod(data.Live));
            AddParameter(cmd, "$recorded", DateTime.UtcNow.ToString("O"));
            foreach (var name in new[] { "$key", "$stream", "$regime", "$window", "$event", "$json" })
                cmd.Parameters.Add(name, SqliteType.Text);
            // Serialize independent immutable payloads ahead of the writer.
            // Only this thread touches SQLite; insertion order, per-row
            // revision checks and the single commit remain unchanged.
            var pending = data.PendingRows(rows)
                .AsParallel().AsOrdered().WithDegreeOfParallelism(4).WithCancellation(token)
                .Select(pair => (pair.Key, Identity: info(pair.Value), Json: JsonSerializer.Serialize(pair.Value, CalibrationJson)));
            foreach (var (key, identity, json) in pending)
            {
                token.ThrowIfCancellationRequested();
                cmd.Parameters["$key"].Value = key;
                cmd.Parameters["$stream"].Value = identity.Stream;
                cmd.Parameters["$regime"].Value = identity.Regime;
                cmd.Parameters["$window"].Value = identity.Window;
                cmd.Parameters["$event"].Value = identity.At.UtcDateTime.ToString("O");
                cmd.Parameters["$json"].Value = json;
                cmd.ExecuteNonQuery();
            }
        }

        await Write("quota_calibration_spans", data.Spans, x => (x.Stream, x.Regime, x.Window, x.End), true);
        await Write("quota_forecast_journal", data.Journal, x => (x.Stream, x.Regime, x.Window, x.At));
        await Write("quota_forecast_scores", data.Scores, x => (x.Stream, x.Regime, x.Window, x.End));
        await Write("quota_calibration_events", data.Events, x => (x.Stream, x.Regime, x.Window, x.At));
        if (data.Targets.Count != 0)
            await Write("quota_calibration_events", data.Targets, x => (x.Stream, x.Regime, x.Window, x.End));
        tx.Commit();
        data.Committed();
    }
}
