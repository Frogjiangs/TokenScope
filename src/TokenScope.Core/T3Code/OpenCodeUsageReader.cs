using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;

namespace TokenScope.Core.T3Code;

// Called by the existing serialized T3 monitor, never by an HTTP request. Only
// sessions linked to the selected T3 turns are read. Neither prompts nor response
// bodies are selected. Replace a changed session atomically, never append totals.
internal sealed class OpenCodeUsageReader(string path, bool immutableWhenNoWal = false)
{
    private sealed record Stamp(long Updated, long LastSeq, long Input, long Output, long Cached, long Reasoning, long Written);
    private sealed record Session(Stamp Stamp, DeepSeekReading[] Rows);
    private Dictionary<string, Session> _sessions = [];
    private DeepSeekSource _published = DeepSeekSource.Empty;
    private SqliteFileSignature? _signature;
    private HashSet<string> _ids = [];
    private long _checked;
    private long _full;

    internal DeepSeekSource Read(HashSet<string> ids, CancellationToken token)
    {
        if (ids.Count == 0)
        {
            _sessions.Clear();
            _ids = ids;
            _signature = null;
            return _published = DeepSeekSource.Empty;
        }
        var now = Environment.TickCount64;
        var same = _ids.SetEquals(ids);
        if (same && now - _checked < 2000) return _published;
        var signature = SqliteFileSignature.Capture(path);
        if (same && signature is not null && signature == _signature && now - _checked < 300000)
            return _published;
        _checked = now;
        try
        {
            if (!File.Exists(path)) throw new FileNotFoundException();
            var immutable = immutableWhenNoWal && !File.Exists(path + "-wal") && !File.Exists(path + "-shm");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = immutable ? $"{new Uri(Path.GetFullPath(path)).AbsoluteUri}?immutable=1" : path,
                Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var tx = db.BeginTransaction(deferred: true);
            using var check = db.CreateCommand();
            check.Transaction = tx;
            // One metadata query. The correlated MAX uses the covering
            // (session_id, type, seq) index and never opens a message body.
            check.CommandText = """
                SELECT id,time_updated,(SELECT max(seq) FROM session_message
                    WHERE session_id=s.id AND type='assistant'),
                    tokens_input,tokens_output,tokens_cache_read,tokens_reasoning,tokens_cache_write
                FROM session_v2 s WHERE id IN (SELECT value FROM json_each($ids));
                """;
            check.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
            var stamps = new Dictionary<string, Stamp>();
            using (var header = check.ExecuteReader())
            {
                long Value(int i) => header.IsDBNull(i) ? -1 : header.GetInt64(i);
                while (header.Read())
                    stamps.Add(header.GetString(0), new(Value(1), Value(2), Value(3), Value(4), Value(5), Value(6), Value(7)));
            }
            using var read = db.CreateCommand();
            read.Transaction = tx;
            read.CommandText = """
                SELECT coalesce(json_extract(data,'$.time.completed'),time_updated),time_created,
                       json_extract(data,'$.model.id'),json_extract(data,'$.tokens.input'),
                       json_extract(data,'$.tokens.cache.read'),json_extract(data,'$.tokens.cache.write'),
                       json_extract(data,'$.tokens.output'),json_extract(data,'$.tokens.reasoning')
                FROM session_message WHERE session_id=$id AND type='assistant' AND json_valid(data)
                ORDER BY seq;
                """;
            var target = read.Parameters.Add("$id", SqliteType.Text);
            var next = new Dictionary<string, Session>();
            var full = _sessions.Count == 0 || now - _full > 3600000;
            foreach (var (id, stamp) in stamps)
            {
                token.ThrowIfCancellationRequested();
                _sessions.TryGetValue(id, out var old);
                if (!full && old?.Stamp == stamp)
                {
                    next[id] = old;
                    continue;
                }
                target.Value = id;
                using var rows = read.ExecuteReader();
                var facts = new List<DeepSeekReading>();
                while (rows.Read())
                {
                    if (rows.GetValue(2) is not string model || !DeepSeekUsage.IsModel(model)) continue;
                    decimal? Count(int i) => rows.GetValue(i) is long n && n >= 0 ? n : null;
                    var valid = rows.GetValue(0) is long and >= 0 and <= 253402300799999;
                    var ms = rows.GetValue(valid ? 0 : 1);
                    if (ms is not long timestamp || timestamp is < 0 or > 253402300799999) continue;
                    // OpenCode exposes reasoning separately; T3 includes it in output.
                    facts.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(timestamp), id,
                        DeepSeekUsage.Label(model), valid ? Count(3) + Count(5) : null, Count(4), Count(6) + Count(7)));
                }
                next[id] = old is not null && old.Stamp == stamp && facts.SequenceEqual(old.Rows)
                    ? old : new(stamp, facts.ToArray());
            }
            tx.Commit();
            if (full) _full = now;
            _signature = signature;
            _ids = ids;
            var complete = next.Count == ids.Count;
            var covered = next.Where(pair => pair.Value.Stamp.LastSeq >= 0).Select(pair => pair.Key).ToHashSet();
            var readings = next.Values.SelectMany(s => s.Rows);
            if (_published.Complete != complete || !_published.Covered.SetEquals(covered) ||
                !_published.Rows.SequenceEqual(readings))
                _published = new(readings.ToArray(), covered, complete);
            _sessions = next;
            return _published;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException
            or InvalidCastException or ArgumentOutOfRangeException or FormatException or OverflowException)
        {
            // Preserve known native readings during a transient lock; never add
            // their T3 copies as well. Remove detached sessions on scope changes.
            _signature = null;
            if (!same || _published.Complete)
                _published = new(_published.Rows.Where(r => ids.Contains(r.Session)).ToArray(),
                    _published.Covered.Where(ids.Contains).ToHashSet(), false);
            _ids = ids;
            return _published;
        }
    }
}
