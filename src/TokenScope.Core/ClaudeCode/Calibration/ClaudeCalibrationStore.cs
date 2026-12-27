using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode.Calibration;

internal interface IClaudeRecord
{
    string Id { get; }
    string Stream { get; }
    string Regime { get; }
    string Window { get; }
}

internal enum ClaudeBook { Spans, Journal, Scores, Events }

internal sealed record ClaudeEntry<T>(long RowId, DateTimeOffset RecordedAt, T Value) where T : IClaudeRecord;

// Deliberately separate from the Codex archive: Claude has no replacement
// scores. The only version chain is a recomputed measurement span.
internal sealed class ClaudeCalibrationStore(string databasePath)
{
    internal const string Method = "claude-joint-c1-v036";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    // Length-safe tuple encoding, not a concatenation of possibly colliding
    // display labels. Inputs are metering surrogates, never native identities.
    internal static string Key(params object?[] fields) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields, Json))).ToLowerInvariant();

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string Table(ClaudeBook book) => book switch
    {
        ClaudeBook.Spans => "claude_quota_calibration_spans",
        ClaudeBook.Journal => "claude_quota_forecast_journal",
        ClaudeBook.Scores => "claude_quota_forecast_scores",
        ClaudeBook.Events => "claude_quota_calibration_events",
        _ => throw new ArgumentOutOfRangeException(nameof(book))
    };

    private readonly string _connection = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath), ForeignKeys = true, Pooling = false
    }.ToString();

    private volatile bool _initialized;

    internal async Task<Session> OpenAsync(bool retrospective, CancellationToken token)
    {
        var db = new SqliteConnection(_connection);
        try
        {
            await db.OpenAsync(token);
            await SqliteSession.ConfigureAsync(db, token);
            if (!_initialized)
            {
                using var tx = db.BeginTransaction();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                foreach (var book in Enum.GetValues<ClaudeBook>())
                {
                    var table = Table(book);
                    var immutable = book == ClaudeBook.Spans ? "" : "CHECK(supersedes IS NULL)";
                    cmd.CommandText = $"""
                        CREATE TABLE IF NOT EXISTS {table}(
                            id INTEGER PRIMARY KEY, provider TEXT NOT NULL CHECK(provider='claude'),
                            record_key TEXT NOT NULL, stream_key TEXT NOT NULL, regime_id TEXT NOT NULL,
                            window_key TEXT NOT NULL, method TEXT NOT NULL, event_at TEXT NOT NULL,
                            recorded_at TEXT NOT NULL, payload TEXT NOT NULL,
                            supersedes INTEGER REFERENCES {table}(id) {immutable}
                        );
                        CREATE INDEX IF NOT EXISTS ix_{table}_versions ON {table}(provider,method,record_key,id);
                        CREATE INDEX IF NOT EXISTS ix_{table}_clock
                            ON {table}(provider,stream_key,regime_id,event_at,recorded_at);
                        CREATE UNIQUE INDEX IF NOT EXISTS ix_{table}_initial
                            ON {table}(provider,method,record_key) WHERE supersedes IS NULL;
                        CREATE UNIQUE INDEX IF NOT EXISTS ix_{table}_child
                            ON {table}(supersedes) WHERE supersedes IS NOT NULL;
                        CREATE TRIGGER IF NOT EXISTS {table}_immutable_change BEFORE UPDATE ON {table}
                            BEGIN SELECT RAISE(ABORT,'{table} is append-only'); END;
                        CREATE TRIGGER IF NOT EXISTS {table}_immutable_remove BEFORE DELETE ON {table}
                            BEGIN SELECT RAISE(ABORT,'{table} is append-only'); END;
                        CREATE TRIGGER IF NOT EXISTS {table}_lineage BEFORE INSERT ON {table}
                        WHEN NEW.supersedes IS NOT NULL AND NOT EXISTS (
                            SELECT 1 FROM {table} p WHERE p.provider=NEW.provider AND p.method=NEW.method
                                AND p.record_key=NEW.record_key AND p.id=NEW.supersedes
                                AND p.stream_key=NEW.stream_key AND p.regime_id=NEW.regime_id
                                AND p.window_key=NEW.window_key AND p.recorded_at<=NEW.recorded_at)
                            BEGIN SELECT RAISE(ABORT,'unrelated calibration parent'); END;
                        CREATE TRIGGER IF NOT EXISTS {table}_immutable_insert BEFORE INSERT ON {table}
                        WHEN EXISTS (SELECT 1 FROM {table} WHERE id=NEW.id)
                          OR (NEW.supersedes IS NULL AND EXISTS (
                            SELECT 1 FROM {table} WHERE provider=NEW.provider AND method=NEW.method
                                AND record_key=NEW.record_key AND supersedes IS NULL))
                          OR (NEW.supersedes IS NOT NULL AND EXISTS (
                            SELECT 1 FROM {table} WHERE supersedes=NEW.supersedes))
                            BEGIN SELECT RAISE(ABORT,'{table} is append-only'); END;
                        """;
                    await cmd.ExecuteNonQueryAsync(token);
                }
                tx.Commit();
                _initialized = true;
            }
            return new(db, retrospective ? Method + ":retrospective" : Method);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal sealed class Session(SqliteConnection connection, string method) : IDisposable
    {
        public void Dispose() => connection.Dispose();

        // Filter on both clocks BEFORE selecting a revision. A late row
        // must never hide the entry available at an earlier origin.
        internal List<ClaudeEntry<T>> Read<T>(ClaudeBook book, string stream, DateTimeOffset through,
            DateTimeOffset known, CancellationToken token, bool history = false) where T : IClaudeRecord
        {
            var table = Table(book);
            using var cmd = connection.CreateCommand();
            var active = book != ClaudeBook.Spans || history ? "" : $"""
                AND NOT EXISTS (SELECT 1 FROM {table} newer WHERE newer.provider=e.provider
                     AND newer.method=e.method AND newer.record_key=e.record_key AND newer.supersedes=e.id
                     AND newer.event_at<=$through AND newer.recorded_at<=$known)
                """;
            cmd.CommandText = $"""
                SELECT id,recorded_at,payload FROM {table} e
                WHERE e.provider='claude' AND e.method=$method AND e.stream_key=$stream
                  AND e.event_at<=$through AND e.recorded_at<=$known {active}
                ORDER BY e.event_at,e.id
                """;
            cmd.Parameters.AddWithValue("$method", method);
            cmd.Parameters.AddWithValue("$stream", stream);
            cmd.Parameters.AddWithValue("$through", Time(through));
            cmd.Parameters.AddWithValue("$known", Time(known));
            var rows = new List<ClaudeEntry<T>>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                rows.Add(new(reader.GetInt64(0), reader.GetDateTimeOffset(1),
                    JsonSerializer.Deserialize<T>(reader.GetString(2), Json)!));
            }
            return rows;
        }

        // The transaction holds a write reservation only during the append,
        // never while solving a projection or running a bootstrap.
        internal int Append<T>(ClaudeBook book, IEnumerable<(T Item, DateTimeOffset At)> records,
            DateTimeOffset recordedAt, CancellationToken token) where T : IClaudeRecord
        {
            using var items = records.GetEnumerator();
            if (!items.MoveNext()) return 0;
            var table = Table(book);
            using var tx = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            var condition = book == ClaudeBook.Spans
                ? """
                  p.id IS NULL OR (p.recorded_at<=$known AND p.payload<>$json AND
                    json_extract(p.payload,'$.evidenceVersion') IS NOT json_extract($json,'$.evidenceVersion'))
                  """
                : "p.id IS NULL";
            cmd.CommandText = $"""
                WITH prior AS (
                    SELECT id,payload,recorded_at FROM {table}
                    WHERE provider='claude' AND method=$method AND record_key=$key ORDER BY id DESC LIMIT 1
                )
                INSERT INTO {table}(provider,record_key,stream_key,regime_id,window_key,
                    method,event_at,recorded_at,payload,supersedes)
                SELECT 'claude',$key,$stream,$regime,$window,$method,$at,$known,$json,p.id
                    FROM (SELECT 1) LEFT JOIN prior p ON 1 WHERE {condition}
                """;
            cmd.Parameters.AddWithValue("$method", method);
            cmd.Parameters.AddWithValue("$known", Time(recordedAt));
            foreach (var field in new[] { "$key", "$stream", "$regime", "$window", "$at", "$json" })
                cmd.Parameters.Add(field, SqliteType.Text);
            var count = 0;
            do
            {
                token.ThrowIfCancellationRequested();
                var (item, at) = items.Current;
                if (at > recordedAt) throw new InvalidOperationException("A calibration record cannot predate its event.");
                cmd.Parameters["$key"].Value = item.Id;
                cmd.Parameters["$stream"].Value = item.Stream;
                cmd.Parameters["$regime"].Value = item.Regime;
                cmd.Parameters["$window"].Value = item.Window;
                cmd.Parameters["$at"].Value = Time(at);
                cmd.Parameters["$json"].Value = JsonSerializer.Serialize(item, Json);
                count += cmd.ExecuteNonQuery();
            } while (items.MoveNext());
            tx.Commit();
            return count;
        }
    }
}
