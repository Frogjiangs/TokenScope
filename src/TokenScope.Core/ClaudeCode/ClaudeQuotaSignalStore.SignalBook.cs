using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeQuotaSignalStore
{
    /// <summary>
    /// The stored readings as <see cref="ResolveAsync"/> goes through them, kept from one pass to the next, so that a pass
    /// reads the new rows and not the whole history again. Whom a reading belongs to is not kept: every pass decides
    /// that anew for all of them.
    /// <para>
    /// The database itself says that the rows after the last ones seen are all there is to read: any other change of these
    /// tables replaces the epoch of <see cref="ClaudePageGuards"/>. Everything is read again when the epoch or the schema
    /// version moved (a compacted, migrated or restored database, a trigger taken away), when a last row is not the one
    /// it was (another copy of the database), when a new row belongs to an old reading, and after a pass that failed.
    /// Nothing is kept of a database without the guards.
    /// </para>
    /// </summary>
    private sealed class SignalBook(string? mark)
    {
        private readonly ClaudeTableTail _observations = new(0, """
            SELECT rowid, observation_key, source, instance, observed_at, account_hash, org_hash, session_key, source_record_id,
                   account_check, event_status, event_limit_type, plan_type, rate_limit_tier, ingested_at
            FROM cc_quota_observations
            """, "rowid");
        private readonly ClaudeTableTail _readings = new(0, """
            SELECT rowid, reading_key, observation_key, limit_scope, resets_at, window_key, scope_model, used_percent,
                   is_active, window_status, resets_at_raw, resolution_points, rounding
            FROM cc_quota_readings
            """, "rowid");
        private readonly ClaudeTableTail _sideCalls = new(0, "SELECT rowid, call_key, session_key, root_kind, observed_at FROM cc_side_calls", "rowid");
        private readonly ClaudeTableTail _links = new(0, """
            SELECT rowid, instance, at, account_key, org_key, action, evidence, rule_version FROM claude_instance_account_links
            """, "rowid", same: 7);
        // The events first and then the files, both in the order of observation; side calls as they were stored.
        private readonly List<Signal> _signals = [];
        private readonly List<Signal> _calls = [];
        // Sources, instances and sessions are a few thousand words on tens of thousands of readings.
        private readonly SqliteReadText _words = new();

        private static readonly Comparer<Signal> Order = Comparer<Signal>.Create((a, b) =>
        {
            var events = ClaudeQuotaSignalReader.IsReferenceSource(b.Source).CompareTo(ClaudeQuotaSignalReader.IsReferenceSource(a.Source));
            return events != 0 ? events : a.At.CompareTo(b.At) is not 0 and var time ? time : string.CompareOrdinal(a.Key, b.Key);
        });

        public string? Mark => mark;
        /// <summary>False when the rows after the last ones may not be all that can be new.</summary>
        public bool Keeps { get; private set; } = mark is not null;
        public List<Signal> Signals => [.. _signals, .. _calls];
        public Dictionary<string, List<Interval>> Timelines { get; private set; } = [];
        /// <summary>How many rows the last read has brought.</summary>
        public int Rows { get; private set; }

        /// <summary>The first time everything, then what is new. False when that cannot be told with certainty.</summary>
        public async Task<bool> ReadAsync(ClaudeOverviewBook.Pass pass, bool withSideCalls)
        {
            var first = _observations.Last == long.MinValue;
            var added = new Dictionary<string, Signal>(StringComparer.Ordinal);
            if (!await _observations.ReadAsync(pass, row =>
                {
                    var source = _words.Read(row, 2);
                    // Every writer stores this one form, whose text order is its time order.
                    Keeps &= SQLitePCL.raw.sqlite3_column_bytes(row.Handle, 4) == 24;
                    var key = row.GetString(1);
                    added[key] = new(key, source, Word(row, 3), SqliteReadText.Timestamp(row, 4), Word(row, 5), Word(row, 6), Word(row, 7),
                        NullableString(row, 8), Word(row, 9), Word(row, 10) == "rejected", Word(row, 11))
                    {
                        Plan = Word(row, 12),
                        Tier = Word(row, 13),
                        Recorded = source == ClaudeQuotaSources.ClaudeConfigProfile ? SqliteReadText.Timestamp(row, 14) : default
                    };
                    return true;
                })
                || !await _readings.ReadAsync(pass, row =>
                {
                    // A reading is stored together with its observation. One that comes later is not looked for here.
                    if (!added.TryGetValue(row.GetString(2), out var signal))
                    {
                        Keeps = false;
                        return first;
                    }
                    signal.Windows.Add(new(_words.Read(row, 3), row.IsDBNull(4) ? null : SqliteReadText.Timestamp(row, 4))
                    {
                        Key = _words.Read(row, 5),
                        ExactReset = ClaudeQuotaSignalKeys.ParseResets(NullableString(row, 10)),
                        Model = Word(row, 6),
                        Percent = row.IsDBNull(7) ? null : row.GetDouble(7),
                        Step = row.IsDBNull(11) ? null : row.GetDouble(11),
                        Rounding = Word(row, 12),
                        Active = row.IsDBNull(8) ? null : row.GetBoolean(8),
                        Status = Word(row, 9)
                    });
                    return true;
                })
                // Side calls stay in their native table. Only their time, session and root
                // label enter the attribution check; they never become quota observations.
                || withSideCalls && !await _sideCalls.ReadAsync(pass, row =>
                {
                    var root = _words.Read(row, 3);
                    _calls.Add(new(row.GetString(1), ClaudeQuotaSources.SideCall, root.StartsWith("t3:", StringComparison.Ordinal) ? root[3..] : null,
                        SqliteReadText.Timestamp(row, 4), null, null, Word(row, 2), null, null, false, null));
                    return true;
                })
                || !await _links.ReadAsync(pass, static _ => true)) return false;

            if (first)
            {
                _signals.AddRange(added.Values);
                _signals.Sort(Order);
            }
            else foreach (var signal in added.Values)
            {
                var place = _signals.BinarySearch(signal, Order);
                if (place >= 0) return false;
                _signals.Insert(~place, signal);
            }
            if (first || _links.New != 0) Timelines = await ReadIntervalsAsync(pass);
            Rows = _observations.New + _readings.New + _sideCalls.New + _links.New;
            return true;
        }

        private string? Word(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : _words.Read(row, column);
    }

    private SignalBook? _signalBook;

    /// <summary>Off, every pass reads all rows. Specs compare the two.</summary>
    internal bool KeepSignals { get; set; } = true;

    /// <summary>Whole histories read, passes that only read what was new, and rows of the latter.</summary>
    internal (int Built, int Followed, int Rows) SignalBookCounts { get; private set; }

    private async Task<(List<Signal> Signals, Dictionary<string, List<Interval>> Timelines)> ReadSignalsAsync(
        SqliteConnection connection, CancellationToken token)
    {
        await using var transaction = connection.BeginTransaction(deferred: true);
        using var pass = new ClaudeOverviewBook.Pass(connection, transaction, token);
        // From here on every question is answered by the same state of the database.
        var withSideCalls = await pass.NumberAsync("SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name='cc_side_calls';") != 0;
        string? mark = null;
        if (KeepSignals)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            if (await ClaudePageGuards.HasQuotaAsync(command, token) && await ClaudePageGuards.ReadAsync(command, token) is { } epoch)
                mark = $"{await pass.NumberAsync("PRAGMA main.schema_version;")} {epoch}";
        }

        // Half an update is never kept.
        var book = _signalBook;
        _signalBook = null;
        var (built, followed, rows) = SignalBookCounts;
        if (book is not null && mark is not null && book.Mark == mark && await book.ReadAsync(pass, withSideCalls))
            (followed, rows) = (followed + 1, rows + book.Rows);
        else
        {
            book = new(mark);
            if (!await book.ReadAsync(pass, withSideCalls)) throw new InvalidOperationException("The stored quota readings could not be read.");
            built++;
        }
        await transaction.CommitAsync(token);
        SignalBookCounts = (built, followed, rows);
        if (book.Keeps) _signalBook = book;
        return (book.Signals, book.Timelines);
    }
}
