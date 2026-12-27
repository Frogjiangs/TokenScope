using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

/// <summary>What a quota history shows of one reading, with the organization it was resolved to.</summary>
internal readonly record struct ClaudeHistoryReading(
    string Source, DateTimeOffset ObservedAt, DateTimeOffset? ResetsAt, string LimitScope, string WindowKey,
    double? UsedPercent, bool? IsActive, string? OrgHash, string? PlanType, string? RateLimitTier, bool Quarantined);

/// <summary>
/// Keeps the readings of the last days, so that a new one costs itself and not the whole range again.
/// <para>
/// The tables themselves prove that this is enough: their triggers refuse every UPDATE and DELETE, so all
/// that can be new are the rows after the last one seen. Whom a reading belongs to is not kept. That is
/// decided in memory, can change for an old reading, and is looked up every time.
/// </para>
/// <para>
/// Everything is read again when the schema version moved (a compacted or migrated database, a trigger taken
/// away), when the last row seen is no longer there (another copy of the database), and when a range begins
/// earlier than what is kept.
/// </para>
/// </summary>
public sealed partial class ClaudeQuotaSignalStore
{
    internal static readonly TimeSpan LongestKeptHistory = TimeSpan.FromDays(8);
    internal const int MostKeptHistoryReadings = 60_000;
    // What leaves the range is dropped now and then, not on every read.
    private static readonly TimeSpan HistorySlack = TimeSpan.FromHours(1);

    private sealed record HeldReading(string Key, string Observation, string Source, DateTimeOffset At, DateTimeOffset? Resets,
        string Scope, string Window, double? Used, bool? Active, string? Org, string? Plan, string? Tier);

    private sealed class HistoryBook
    {
        public required long Schema { get; init; }
        public required DateTimeOffset From { get; set; }
        public long LastRow { get; set; }
        public string? LastKey { get; set; }
        /// <summary>By time and then key, the order of every history.</summary>
        public List<HeldReading> Readings { get; } = [];
        /// <summary>Sources, scopes and organizations are a handful of words on thousands of readings.</summary>
        public SqliteReadText Words { get; } = new();
    }

    private static readonly Comparer<HeldReading> ByTimeAndKey = Comparer<HeldReading>.Create((a, b) =>
        a.At.CompareTo(b.At) is not 0 and var time ? time : string.CompareOrdinal(a.Key, b.Key));

    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private HistoryBook? _historyBook;
    private (TimeSpan Span, long Until) _historyReach;
    private long _historyRefusedUntil;
    private int _historyFollowed, _historyBuilt, _historyRowsRead;

    /// <summary>Off, every history is read in full. Specs compare the two.</summary>
    internal bool FollowHistory { get; set; } = true;

    /// <summary>Histories answered from the kept readings, whole ranges read for that, and rows read in all.</summary>
    internal (int Followed, int Built, int Rows) HistoryBookCounts =>
        (Volatile.Read(ref _historyFollowed), Volatile.Read(ref _historyBuilt), Volatile.Read(ref _historyRowsRead));

    /// <summary>The newest <paramref name="limit"/> readings of each account in [from, to), newest first.</summary>
    internal async Task<Dictionary<string, List<ClaudeHistoryReading>>> ReadHistoryAsync(
        SqliteConnection connection, SqliteTransaction transaction, string? school, string? personal,
        DateTimeOffset from, DateTimeOffset to, int limit,
        IReadOnlyDictionary<string, ClaudeSignalResolution> resolutions, CancellationToken token)
    {
        var rows = new Dictionary<string, List<ClaudeHistoryReading>>(StringComparer.Ordinal);
        if (school is not null) rows[school] = [];
        if (personal is not null) rows[personal] = [];
        if (rows.Count == 0) return rows;
        if (FollowHistory && to - from <= LongestKeptHistory
            && string.Equals(connection.DataSource, DatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            await _historyGate.WaitAsync(token);
            try
            {
                if (await FollowAsync(connection, transaction, from, to, token) is { } book)
                {
                    Select(book.Readings, rows, from, to, limit, resolutions);
                    return rows;
                }
            }
            finally { _historyGate.Release(); }
        }
        foreach (var (account, full) in await ReadHistoriesAsync(connection, transaction, school, personal, from, to, limit, resolutions, token))
            rows[account] = full.ConvertAll(r => new ClaudeHistoryReading(r.Source, r.ObservedAt, r.ResetsAt, r.LimitScope,
                r.WindowKey, r.UsedPercent, r.IsActive, r.OrgHash, r.PlanType, r.RateLimitTier, r.QuarantineReason is not null));
        return rows;
    }

    private static void Select(List<HeldReading> readings, Dictionary<string, List<ClaudeHistoryReading>> accounts,
        DateTimeOffset from, DateTimeOffset to, int limit, IReadOnlyDictionary<string, ClaudeSignalResolution> resolutions)
    {
        // Times are stored in whole milliseconds and the range is compared in the same form.
        (from, to, limit) = (WholeMilliseconds(from), WholeMilliseconds(to), Math.Max(1, limit));
        var open = accounts.Count;
        for (var n = readings.Count - 1; n >= 0 && open > 0 && readings[n].At >= from; n--)
        {
            var reading = readings[n];
            // A reading that is not resolved yet belongs to nobody.
            if (reading.At >= to || resolutions.GetValueOrDefault(reading.Observation) is not { Account: { } account } decision
                || !accounts.TryGetValue(account, out var rows) || rows.Count >= limit) continue;
            rows.Add(new(reading.Source, reading.At, reading.Resets, reading.Scope, reading.Window, reading.Used, reading.Active,
                decision.Org ?? reading.Org, reading.Plan, reading.Tier, decision.Reason is not null));
            if (rows.Count == limit) open--;
        }
    }

    private static DateTimeOffset WholeMilliseconds(DateTimeOffset at) =>
        new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);

    // Null when the kept readings cannot answer; the caller then reads the range in full.
    private async Task<HistoryBook?> FollowAsync(SqliteConnection connection, SqliteTransaction transaction,
        DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        var clock = Environment.TickCount64;
        if (clock < _historyRefusedUntil) return null;
        // A longer range asked for a moment ago is asked for again soon.
        if (to - from >= _historyReach.Span || clock >= _historyReach.Until) _historyReach = (to - from, clock + 15 * 60_000);
        var keep = WholeMilliseconds(to - _historyReach.Span - HistorySlack);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var held = _historyBook;
        command.CommandText = """
            SELECT (SELECT schema_version FROM pragma_schema_version),
                   (SELECT rowid FROM cc_quota_readings ORDER BY rowid DESC LIMIT 1),
                   (SELECT reading_key FROM cc_quota_readings ORDER BY rowid DESC LIMIT 1),
                   (SELECT reading_key FROM cc_quota_readings WHERE rowid = $last);
            """;
        command.Parameters.AddWithValue("$last", held?.LastRow ?? 0);
        long schema, last;
        string? lastKey, heldKey;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            await reader.ReadAsync(token);
            schema = reader.GetInt64(0);
            last = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
            lastKey = NullableString(reader, 2);
            heldKey = NullableString(reader, 3);
        }
        command.Parameters.Clear();

        var follows = held is not null;
        if (held is null || held.Schema != schema || heldKey != held.LastKey || WholeMilliseconds(from) < held.From)
        {
            (_historyBook, follows) = (null, false);
            if (!await IsAppendOnlyAsync(command, token)) return Refuse();
            held = new() { Schema = schema, From = keep };
        }

        var added = last > held.LastRow ? await ReadHistoryRowsAsync(command, held, token) : [];
        if (added is null) return Refuse();
        // Half an update is never kept. Up to here a cancelled read has changed nothing.
        _historyBook = null;
        added.Sort(ByTimeAndKey);
        foreach (var reading in added)
        {
            if (held.Readings.Count == 0 || ByTimeAndKey.Compare(held.Readings[^1], reading) < 0) held.Readings.Add(reading);
            else held.Readings.Insert(~held.Readings.BinarySearch(reading, ByTimeAndKey), reading);
        }
        (held.LastRow, held.LastKey) = (last, lastKey);
        if (keep - held.From > HistorySlack)
        {
            var gone = held.Readings.FindIndex(reading => reading.At >= keep);
            held.Readings.RemoveRange(0, gone < 0 ? held.Readings.Count : gone);
            held.From = keep;
        }
        if (held.Readings.Count > MostKeptHistoryReadings) return Refuse();
        if (follows) Interlocked.Increment(ref _historyFollowed);
        else Interlocked.Increment(ref _historyBuilt);
        return _historyBook = held;

        // Not worth trying again for every packet.
        HistoryBook? Refuse()
        {
            _historyBook = null;
            _historyRefusedUntil = Environment.TickCount64 + 10 * 60_000;
            return null;
        }
    }

    private static async Task<bool> IsAppendOnlyAsync(SqliteCommand command, CancellationToken token)
    {
        command.CommandText = "SELECT name, sql FROM sqlite_schema WHERE type='trigger' AND tbl_name IN ('cc_quota_readings','cc_quota_observations');";
        var triggers = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) triggers[reader.GetString(0)] = Regex.Replace(NullableString(reader, 1) ?? "", @"\s+", " ");
        return (from table in new[] { "cc_quota_readings", "cc_quota_observations" }
                from change in new[] { "UPDATE", "DELETE" }
                let name = $"{table}_append_only_{change.ToLowerInvariant()}"
                select triggers.GetValueOrDefault(name)
                    == $"CREATE TRIGGER {name} BEFORE {change} ON {table} BEGIN SELECT RAISE(ABORT, '{table} is append-only'); END").All(same => same);
    }

    // The rows after the last one seen that are inside the kept range. Null when their order or their
    // observation would have to be guessed.
    private async Task<List<HeldReading>?> ReadHistoryRowsAsync(SqliteCommand command, HistoryBook held, CancellationToken token)
    {
        // The first time, the narrow index names the rows, which are then read in table order.
        command.CommandText = $"""
            SELECT r.reading_key, r.observation_key, r.source, r.observed_at, r.resets_at, r.limit_scope, r.window_key,
                   r.used_percent, r.is_active, o.org_hash, o.plan_type, o.rate_limit_tier, o.observation_key IS NULL
            FROM cc_quota_readings r LEFT JOIN cc_quota_observations o ON o.observation_key = r.observation_key
            WHERE {(held.LastRow == 0 ? "r.rowid IN (SELECT rowid FROM cc_quota_readings WHERE observed_at >= $from)"
                : "r.rowid > $last AND r.observed_at >= $from")};
            """;
        command.Parameters.AddWithValue("$from", ClaudeQuotaSignalKeys.Format(held.From));
        if (held.LastRow != 0) command.Parameters.AddWithValue("$last", held.LastRow);
        var rows = new List<HeldReading>();
        var observation = "";
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                Interlocked.Increment(ref _historyRowsRead);
                // Every writer stores this one form, whose text order is its time order.
                if (reader.GetInt64(12) != 0 || SQLitePCL.raw.sqlite3_column_bytes(reader.Handle, 3) != 24
                    || !SqliteReadText.TryUtc(reader, 3, out var at)) return null;
                string? Word(int column) => reader.IsDBNull(column) ? null : held.Words.Read(reader, column, 4_096);
                var key = reader.GetString(1);
                if (key != observation) observation = key;
                rows.Add(new(reader.GetString(0), observation, Word(2)!, at,
                    reader.IsDBNull(4) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(4)), Word(5)!, Word(6)!,
                    reader.IsDBNull(7) ? null : reader.GetDouble(7), reader.IsDBNull(8) ? null : reader.GetInt64(8) != 0,
                    Word(9), Word(10), Word(11)));
            }
        command.Parameters.Clear();
        return rows;
    }
}
