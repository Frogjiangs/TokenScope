using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

/// <summary>
/// Keeps the quota readings of the last days, so that a new reading costs that reading and not the
/// whole range again.
/// <para>
/// The ledger itself proves what may be kept. Its triggers forbid changing or deleting a reading and a
/// decision about one, so rows are only ever added, and a pending reading is decided once. What is new
/// is therefore exactly: the rows after the last one seen, and the pending ones decided since. Both
/// name their time, and only the ten minutes around it are read again, by the same query as a full read.
/// </para>
/// <para>
/// Everything else is read in full: another schema (a compacted or migrated database, a changed
/// trigger), a last row or a last decision that is no longer there (a restored or replaced database),
/// readings of an older quality epoch (the one case the program rewrites in place), or a time this
/// reader would have to interpret.
/// </para>
/// </summary>
public sealed partial class TelemetryRepository
{
    internal const int MaximumFollowedQuotaDays = 8;
    internal const int MaximumFollowedQuotaRows = 120_000;
    private const int MaximumFollowedQuotaChanges = 5_000;
    private const int MaximumChangedQuotaBlocks = 64;
    private const long QuotaBlockTicks = 10 * TimeSpan.TicksPerMinute;
    private const string QuotaTimeFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";

    // They never fire in the program's own statements. Sample rows are kept forever, and the only
    // rewrite raises the quality epoch.
    private static readonly (string Name, string Definition)[] QuotaSampleGuards =
    [
        ("quota_samples_immutable_bu", """
            CREATE TRIGGER quota_samples_immutable_bu
            BEFORE UPDATE ON quota_samples
            WHEN NEW.quality_epoch <= OLD.quality_epoch
            BEGIN
                SELECT RAISE(ABORT, 'quota_sample_is_immutable');
            END
            """),
        ("quota_samples_immutable_bd", """
            CREATE TRIGGER quota_samples_immutable_bd
            BEFORE DELETE ON quota_samples
            BEGIN
                SELECT RAISE(ABORT, 'quota_sample_is_immutable');
            END
            """)
    ];

    private readonly SemaphoreSlim _quotaBookGate = new(1, 1);
    private QuotaHistoryBook? _quotaBook;
    private QuotaHistoryKinds _quotaBookKinds = new();
    private (int Days, long Until) _quotaBookReach;
    private long _quotaBookRefusedUntil;
    private int _quotaBookReads;
    private int _quotaBookBuilds;
    private int _quotaBookRowsRead;

    /// <summary>Off, every history is read in full. Specs compare the two.</summary>
    internal bool FollowQuotaHistory { get; set; } = true;

    /// <summary>Histories answered from the kept readings, whole ranges read for that, and rows read in all.</summary>
    internal (int Followed, int Built, int Rows) QuotaBookCounts =>
        (Volatile.Read(ref _quotaBookReads), Volatile.Read(ref _quotaBookBuilds), Volatile.Read(ref _quotaBookRowsRead));

    // 48 bytes. Only the reading shown for its minute keeps a point.
    private readonly record struct HeldQuotaReading(long At, long ResetsAt, double UsedPercent,
        QuotaHistoryKind Kind, int MinuteRank, QuotaHistoryPoint? Shown)
    {
        public QuotaHistoryRow Row => new(new(At, TimeSpan.Zero), UsedPercent,
            ResetsAt == 0 ? null : new DateTimeOffset(ResetsAt, TimeSpan.Zero), Kind, Shown);
    }

    // Readings of one window in ten minutes, in query order.
    private readonly record struct QuotaHistoryBlock(string Window, HeldQuotaReading[] Readings);

    // Never changed once published.
    private sealed class QuotaHistoryBook
    {
        public required long Schema { get; init; }
        public required long LastRow { get; init; }
        public required string? LastKey { get; init; }
        public required long From { get; init; }
        public required SortedList<long, QuotaHistoryBlock[]> Blocks { get; init; }
        public required Dictionary<string, long> Pending { get; init; }
        /// <summary>The decisions seen last. An older copy of this database has not made at least one of them.</summary>
        public required string[] LastDecided { get; init; }
    }

    private static async Task<bool> HasQuotaGuardsAsync(SqliteCommand command, CancellationToken token)
    {
        command.CommandText = """
            SELECT name, sql FROM sqlite_schema WHERE type = 'trigger'
              AND tbl_name IN ('quota_samples', 'quota_sample_admissions');
            """;
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (!reader.IsDBNull(1)) found[reader.GetString(0)] = reader.GetString(1).ReplaceLineEndings("\n");
        return found.ContainsKey("quota_samples_v12_pending_ai")
            && found.GetValueOrDefault("quota_admissions_terminal_bu", "").Contains("terminal_quota_admission_is_immutable", StringComparison.Ordinal)
            && found.GetValueOrDefault("quota_admissions_terminal_bd", "").Contains("terminal_quota_admission_is_immutable", StringComparison.Ordinal)
            && QuotaSampleGuards.All(guard => found.GetValueOrDefault(guard.Name) == guard.Definition.ReplaceLineEndings("\n"));
    }

    private static async Task EnsureQuotaGuardsAsync(SqliteConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        if (await HasQuotaGuardsAsync(command, token)) return;
        try
        {
            await using var transaction = connection.BeginTransaction(deferred: false);
            command.Transaction = transaction;
            foreach (var (name, definition) in QuotaSampleGuards)
            {
                command.CommandText = $"DROP TRIGGER IF EXISTS {name}; {definition.ReplaceLineEndings("\n")};";
                await command.ExecuteNonQueryAsync(token);
            }
            await transaction.CommitAsync(token);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6 or 8)
        {
            // Somebody else is writing, or nobody may. Without them histories are read in full until the next start.
        }
    }

    // Null when the kept readings cannot answer; the caller then reads the range in full. The first
    // statement of the transaction runs inside the gate, so no caller ever sees an older snapshot than the book.
    private async Task<QuotaHistoryBook?> ReadQuotaBookAsync(SqliteConnection connection, SqliteTransaction transaction,
        int days, DateTimeOffset windowEnd, CancellationToken token)
    {
        if (!FollowQuotaHistory) return null;
        await _quotaBookGate.WaitAsync(token);
        try
        {
            var clock = Environment.TickCount64;
            if (clock < _quotaBookRefusedUntil) return null;
            // A longer range asked for a moment ago is asked for again soon.
            if (days >= _quotaBookReach.Days || clock >= _quotaBookReach.Until) _quotaBookReach = (days, clock + 15 * 60_000);
            var from = QuotaBlock(windowEnd.UtcTicks - _quotaBookReach.Days * TimeSpan.TicksPerDay);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var held = _quotaBook;
            command.CommandText = """
                SELECT (SELECT schema_version FROM pragma_schema_version),
                       (SELECT rowid FROM quota_samples ORDER BY rowid DESC LIMIT 1),
                       (SELECT event_key FROM quota_samples ORDER BY rowid DESC LIMIT 1),
                       (SELECT event_key FROM quota_samples WHERE rowid = $last),
                       EXISTS (SELECT 1 FROM quota_samples WHERE quality_epoch < $quality_epoch);
                """;
            AddParameter(command, "$last", held?.LastRow ?? 0);
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            long schema, last;
            string? lastKey, heldKey;
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                await reader.ReadAsync(token);
                if (reader.GetInt64(4) != 0) return null;
                schema = reader.GetInt64(0);
                last = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                lastKey = reader.IsDBNull(2) ? null : reader.GetString(2);
                heldKey = reader.IsDBNull(3) ? null : reader.GetString(3);
            }
            command.Parameters.Clear();

            QuotaHistoryBook? next = null;
            if (held is not null && held.Schema == schema && heldKey == held.LastKey)
                next = await FollowQuotaBookAsync(command, held, from, last, lastKey, token);
            if (next is null)
            {
                _quotaBook = null;
                command.Parameters.Clear();
                if (!await HasQuotaGuardsAsync(command, token)) return null;
                next = await BuildQuotaBookAsync(command, schema, from, last, lastKey, token);
                Interlocked.Increment(ref _quotaBookBuilds);
            }
            else Interlocked.Increment(ref _quotaBookReads);
            if (next.Blocks.Values.Sum(blocks => blocks.Sum(block => block.Readings.Length)) > MaximumFollowedQuotaRows)
                throw new UnfollowableQuotaException();
            return _quotaBook = next;
        }
        catch (UnfollowableQuotaException)
        {
            // Not worth trying again for every packet.
            _quotaBook = null;
            _quotaBookRefusedUntil = Environment.TickCount64 + 10 * 60_000;
            return null;
        }
        finally { _quotaBookGate.Release(); }
    }

    private sealed class UnfollowableQuotaException : Exception;

    private static long QuotaBlock(long ticks) => ticks - ticks % QuotaBlockTicks;

    private async Task<QuotaHistoryBook> BuildQuotaBookAsync(SqliteCommand command, long schema, long from,
        long last, string? lastKey, CancellationToken token)
    {
        var blocks = new SortedList<long, QuotaHistoryBlock[]>();
        _quotaBookKinds = new();
        await ReadQuotaBlocksAsync(command, blocks, from, null, token);
        command.CommandText = """
            SELECT samples.event_key, samples.observed_at FROM quota_samples AS samples
            WHERE samples.quality_epoch = $quality_epoch AND samples.provider = 'codex' AND samples.observed_at >= $from
              AND NOT EXISTS (SELECT 1 FROM quota_sample_admissions AS admissions
                  WHERE admissions.event_key = samples.event_key AND admissions.admission_state <> 'pending');
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$from", QuotaTime(from));
        var pending = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) pending[reader.GetString(0)] = QuotaTicks(reader, 1);
        command.Parameters.Clear();
        if (pending.Count > MaximumFollowedQuotaChanges) throw new UnfollowableQuotaException();
        // Decisions carry the time of the reading or the time they were made, so the latest are looked for by both.
        command.CommandText = """
            SELECT event_key FROM quota_sample_admissions WHERE admission_state <> 'pending'
              AND rowid IN (SELECT rowid FROM quota_sample_admissions ORDER BY rowid DESC LIMIT 32)
            UNION
            SELECT event_key FROM (SELECT event_key FROM quota_sample_admissions
                WHERE admission_state <> 'pending' ORDER BY decided_at DESC LIMIT 32);
            """;
        var decided = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) decided.Add(reader.GetString(0));
        return new() { Schema = schema, LastRow = last, LastKey = lastKey, From = from, Blocks = blocks, Pending = pending,
            LastDecided = [.. decided] };
    }

    // Null means the ledger does not prove that the kept readings are still its own.
    private async Task<QuotaHistoryBook?> FollowQuotaBookAsync(SqliteCommand command, QuotaHistoryBook held, long from,
        long last, string? lastKey, CancellationToken token)
    {
        // The range now reaches further back than what is kept.
        if (from < held.From) return null;
        var pending = new Dictionary<string, long>(held.Pending, StringComparer.Ordinal);
        var decided = new List<string>();
        var changed = new SortedSet<long>();
        if (pending.Count + held.LastDecided.Length > 0)
        {
            command.CommandText = """
                SELECT wanted.value, admissions.admission_state FROM json_each($keys) AS wanted
                LEFT JOIN quota_sample_admissions AS admissions ON admissions.event_key = wanted.value;
                """;
            AddParameter(command, "$keys", JsonSerializer.Serialize(pending.Keys.Concat(held.LastDecided)));
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                {
                    var key = reader.GetString(0);
                    if (reader.IsDBNull(1)) return null;
                    var state = reader.GetString(1);
                    if (pending.TryGetValue(key, out var at))
                    {
                        if (state == "pending") continue;
                        decided.Add(key);
                        if (state == "accepted") changed.Add(QuotaBlock(at));
                    }
                    else if (state == "pending") return null;
                }
            command.Parameters.Clear();
            foreach (var key in decided) pending.Remove(key);
        }
        if (last > held.LastRow)
        {
            command.CommandText = $"""
                SELECT samples.event_key, samples.observed_at, COALESCE(admissions.admission_state, 'pending')
                FROM quota_samples AS samples
                LEFT JOIN quota_sample_admissions AS admissions ON admissions.event_key = samples.event_key
                WHERE samples.rowid > $last AND samples.provider = 'codex' AND samples.quality_epoch = $quality_epoch
                LIMIT {MaximumFollowedQuotaChanges + 1};
                """;
            AddParameter(command, "$last", held.LastRow);
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            var count = 0;
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                {
                    if (++count > MaximumFollowedQuotaChanges) return null;
                    var key = reader.GetString(0);
                    var at = QuotaTicks(reader, 1);
                    var state = reader.GetString(2);
                    if (state == "pending") pending[key] = at;
                    else decided.Add(key);
                    if (state == "accepted") changed.Add(QuotaBlock(at));
                }
            command.Parameters.Clear();
        }

        // What left the range no longer matters.
        foreach (var key in pending.Where(entry => entry.Value < from).Select(entry => entry.Key).ToArray()) pending.Remove(key);
        changed.RemoveWhere(block => block < from);
        if (pending.Count > MaximumFollowedQuotaChanges || changed.Count > MaximumChangedQuotaBlocks) return null;
        var blocks = held.Blocks;
        if (changed.Count > 0 || from != held.From)
        {
            blocks = new SortedList<long, QuotaHistoryBlock[]>(held.Blocks);
            while (blocks.Count > 0 && blocks.GetKeyAtIndex(0) < from) blocks.RemoveAt(0);
            var ranges = new List<(long Start, long End)>();
            foreach (var block in changed)
                if (ranges.Count > 0 && ranges[^1].End == block) ranges[^1] = (ranges[^1].Start, block + QuotaBlockTicks);
                else ranges.Add((block, block + QuotaBlockTicks));
            foreach (var (start, end) in ranges) await ReadQuotaBlocksAsync(command, blocks, start, end, token);
        }
        return new()
        {
            Schema = held.Schema, LastRow = last, LastKey = lastKey, From = from, Blocks = blocks, Pending = pending,
            LastDecided = decided.Count > 0 ? [.. decided] : held.LastDecided
        };
    }

    // Replaces every block between the two times with what the ledger holds now.
    private async Task ReadQuotaBlocksAsync(SqliteCommand command, SortedList<long, QuotaHistoryBlock[]> blocks,
        long from, long? until, CancellationToken token)
    {
        command.CommandText = QuotaHistoryRowsSql(keyed: true, checkPolls: true);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$window_start", QuotaTime(from));
        AddParameter(command, "$window_end", until is { } end ? QuotaTime(end) : "9999-12-31T23:59:59.9999999Z");
        var found = new Dictionary<long, List<QuotaHistoryBlock>>();
        var readings = new List<HeldQuotaReading>();
        var (window, block) = ("", 0L);
        void Close()
        {
            if (readings.Count == 0) return;
            if (!found.TryGetValue(block, out var windows)) found[block] = windows = [];
            windows.Add(new(window, [.. readings]));
            readings.Clear();
        }
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                var at = QuotaTicks(reader, 0);
                // The query assigns the minute. Where that is not simply the minute written down, only a full read is right.
                if (!SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 13).SequenceEqual(SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 0)[..16]))
                    throw new UnfollowableQuotaException();
                var reset = reader.IsDBNull(3) ? 0 : QuotaTicks(reader, 3);
                var kind = _quotaBookKinds.Read(reader, new(at, TimeSpan.Zero),
                    reset == 0 ? null : new DateTimeOffset(reset, TimeSpan.Zero), pollColumn: 14);
                var rank = reader.GetInt32(11);
                var name = _quotaBookKinds.Text.Read(reader, 12);
                if (name != window || QuotaBlock(at) != block)
                {
                    Close();
                    (window, block) = (name, QuotaBlock(at));
                }
                var reading = new HeldQuotaReading(at, reset, reader.GetDouble(2), kind, rank, null);
                readings.Add(rank == 1 ? reading with { Shown = reading.Row.ToPoint() } : reading);
                Interlocked.Increment(ref _quotaBookRowsRead);
            }
        Close();
        command.Parameters.Clear();
        for (var n = blocks.Count - 1; n >= 0 && blocks.GetKeyAtIndex(n) >= from; n--)
            if (until is null || blocks.GetKeyAtIndex(n) < until) blocks.RemoveAt(n);
        foreach (var (start, windows) in found) blocks[start] = [.. windows];
    }

    private static string QuotaTime(long ticks) => new DateTime(ticks, DateTimeKind.Utc).ToString(QuotaTimeFormat, CultureInfo.InvariantCulture);

    // Every writer stores this one form, whose text order is its time order.
    private static long QuotaTicks(SqliteDataReader reader, int column) =>
        SQLitePCL.raw.sqlite3_column_bytes(reader.Handle, column) == 28 && SqliteReadText.TryUtc(reader, column, out var at)
            ? at.UtcTicks : throw new UnfollowableQuotaException();

    // The rows of a full read, in its order.
    private static void AddQuotaBook(QuotaHistoryAssembly assembly, QuotaHistoryBook book, DateTimeOffset windowStart, DateTimeOffset windowEnd)
    {
        var (start, end) = (windowStart.UtcTicks, windowEnd.UtcTicks);
        var first = QuotaBlock(start);
        // A minute cut by the range shows the best of what is left of it.
        var cut = new Dictionary<(long Minute, string Series, string Window), int>();
        static long Minute(long ticks) => ticks - ticks % TimeSpan.TicksPerMinute;
        static string Series(QuotaHistoryKind kind) => kind.SeriesKey ?? "legacy_pre_v12";
        bool Cut(long at) => Minute(at) == Minute(start) || Minute(at) == Minute(end);
        foreach (var edge in new[] { first, QuotaBlock(end) }.Distinct())
            foreach (var (window, readings) in book.Blocks.GetValueOrDefault(edge) ?? [])
                foreach (ref readonly var reading in readings.AsSpan())
                {
                    if (reading.At < start || reading.At >= end || !Cut(reading.At)) continue;
                    var key = (Minute(reading.At), Series(reading.Kind), window);
                    if (!cut.TryGetValue(key, out var best) || reading.MinuteRank < best) cut[key] = reading.MinuteRank;
                }

        foreach (var name in book.Blocks.Values.SelectMany(windows => windows.Select(window => window.Window))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            foreach (var (time, windows) in book.Blocks)
            {
                if (time < first || time >= end) continue;
                foreach (var (window, readings) in windows)
                {
                    if (window != name) continue;
                    foreach (ref readonly var reading in readings.AsSpan())
                    {
                        if (reading.At < start || reading.At >= end) continue;
                        assembly.Add(reading.Row, Cut(reading.At)
                            ? cut[(Minute(reading.At), Series(reading.Kind), window)] == reading.MinuteRank
                            : reading.MinuteRank == 1);
                    }
                }
            }
    }
}
