using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeCodeStore
{
    private ClaudeSideLedger? _side;

    /// <summary>What side calls used, for whoever counts Claude.</summary>
    internal ClaudeSideLedger Side => LazyInitializer.EnsureInitialized(ref _side, () => new ClaudeSideLedger(DatabasePath));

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
                recorded_at TEXT,
                ordinal INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_cc_side_calls_observed ON cc_side_calls (observed_at);
            CREATE TABLE IF NOT EXISTS cc_side_call_usage (
                call_key TEXT PRIMARY KEY,
                completed_at TEXT NOT NULL,
                answered INTEGER NOT NULL,
                input_tokens INTEGER,
                output_tokens INTEGER,
                cache_write_5m_tokens INTEGER,
                cache_write_1h_tokens INTEGER,
                cache_read_tokens INTEGER,
                web_search_requests INTEGER,
                speed TEXT,
                recorded_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cc_side_tool_uses (
                tool_use_id TEXT PRIMARY KEY,
                message_key TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                name TEXT NOT NULL,
                recorded_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_cc_side_tool_uses_observed ON cc_side_tool_uses (observed_at);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        foreach (var (column, definition) in new[] { ("recorded_at", "TEXT"), ("ordinal", "INTEGER NOT NULL DEFAULT 0") })
        {
            command.CommandText = $"SELECT 1 FROM pragma_table_info('cc_side_calls') WHERE name='{column}';";
            if (await command.ExecuteScalarAsync(cancellationToken) is not null) continue;
            command.CommandText = $"ALTER TABLE cc_side_calls ADD COLUMN {column} {definition};";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // Calls sent together share a millisecond. Versions up to r54 kept one of them, by an index of this name.
        // They create it only when no index has the name, so the name stays and they go on working with this file.
        command.CommandText = "SELECT sql FROM sqlite_schema WHERE type='index' AND name='ix_cc_side_calls_native';";
        if (await command.ExecuteScalarAsync(cancellationToken) is string native && native.Contains("ordinal", StringComparison.Ordinal))
            return;
        await using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText =
            """
            DROP INDEX IF EXISTS ix_cc_side_calls_native;
            CREATE UNIQUE INDEX ix_cc_side_calls_native
                ON cc_side_calls (session_key, observed_at, COALESCE(plugin, ''), ordinal);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task<int> SaveSideCallsAsync(
        IReadOnlyList<ClaudeSideCall> calls, CancellationToken cancellationToken,
        IReadOnlyList<ClaudeSideCallOutcome>? outcomes = null)
    {
        if (calls.Count == 0 && outcomes is not { Count: > 0 }) return 0;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT OR IGNORE INTO cc_side_calls (call_key, root_kind, session_key, observed_at, plugin, source, model, recorded_at, ordinal)
            VALUES ($key, $root, $session, $at, $plugin, $source, $model, $recorded, $ordinal);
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
            AddParameter(insert, "$ordinal", call.Ordinal);
            added += await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        // The copy of a conversation in another home has calls of its own keys, which the table refuses.
        insert.CommandText =
            """
            INSERT OR IGNORE INTO cc_side_call_usage (call_key, completed_at, answered, input_tokens, output_tokens,
                cache_write_5m_tokens, cache_write_1h_tokens, cache_read_tokens, web_search_requests, speed, recorded_at)
            SELECT $key, $at, $answered, $input, $output, $five, $hour, $read, $web, $speed, $recorded
            WHERE EXISTS (SELECT 1 FROM cc_side_calls WHERE call_key = $key);
            """;
        foreach (var outcome in outcomes ?? [])
        {
            insert.Parameters.Clear();
            AddParameter(insert, "$key", outcome.CallKey);
            AddParameter(insert, "$at", Format(outcome.CompletedAt));
            AddParameter(insert, "$answered", outcome.Answered ? 1 : 0);
            AddParameter(insert, "$input", outcome.Usage?.Input);
            AddParameter(insert, "$output", outcome.Usage?.Output);
            AddParameter(insert, "$five", outcome.Usage?.Write5m);
            AddParameter(insert, "$hour", outcome.Usage?.Write1h);
            AddParameter(insert, "$read", outcome.Usage?.CacheRead);
            AddParameter(insert, "$web", outcome.Usage?.Searches);
            AddParameter(insert, "$speed", outcome.Speed);
            AddParameter(insert, "$recorded", recorded);
            added += await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (added > 0) _revisions?.Advance(Hosting.SnapshotSource.Claude);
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
            SELECT call_key, root_kind, session_key, observed_at, plugin, source, model, ordinal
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
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6)) { Ordinal = reader.GetInt32(7) });
        }
        return calls;
    }
}

/// <summary>
/// What Claude Code used for one call of its own, or for several of a turn that cannot be told apart. The account is the
/// one of the ledger, null when nobody is known. Not <see cref="Timed"/>: only the end of the turn it was in is known.
/// </summary>
internal readonly record struct ClaudeSideRow(DateTimeOffset At, string SessionKey, string? Account, string Model, string Kind,
    bool Timed, ClaudeSideTokens Tokens);

/// <summary>What side calls used of an amount, and what for.</summary>
/// <param name="Since">Only from here on all of them are known, when the amount begins earlier.</param>
public sealed record ClaudeSideShare(long Tokens, decimal CostUsd, IReadOnlyList<ClaudeSidePart> Parts, DateTimeOffset? Since);

/// <param name="Kind">search, page, compact, keep_warm or other</param>
public sealed record ClaudeSidePart(string Kind, long Tokens, decimal CostUsd);

/// <summary>All side calls by time. It never changes.</summary>
/// <param name="since">When the first turn began whose report says what it used in all.</param>
internal sealed class ClaudeSideRows(ClaudeSideRow[] all, DateTimeOffset? since)
{
    public static readonly ClaudeSideRows Empty = new([], null);

    public ClaudeSideRow[] All => all;
    public DateTimeOffset? Since => since;

    public ArraySegment<ClaudeSideRow> Between(DateTimeOffset from, DateTimeOffset to) => Between(all, from, to);

    internal static ArraySegment<ClaudeSideRow> Between(ArraySegment<ClaudeSideRow> rows, DateTimeOffset from, DateTimeOffset to)
    {
        var first = Place(rows, from);
        return rows[first..Math.Max(first, Place(rows, to))];
    }

    // How many are earlier than this instant.
    private static int Place(ArraySegment<ClaudeSideRow> rows, DateTimeOffset at)
    {
        int low = 0, high = rows.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (rows[middle].At < at) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>Null when there is none among them.</summary>
    /// <param name="from">When the time they are of begins. Null stands for the first response.</param>
    public ClaudeSideShare? Share(IEnumerable<ClaudeSideRow> rows, DateTimeOffset? from)
    {
        var parts = rows.GroupBy(static row => row.Kind)
            .Select(static kind => new ClaudeSidePart(kind.Key, kind.Sum(static row => row.Tokens.Total), kind.Sum(static row => row.Tokens.Usd)))
            .OrderByDescending(static part => part.CostUsd).ThenBy(static part => part.Kind, StringComparer.Ordinal).ToArray();
        return parts.Length == 0 ? null : new(parts.Sum(static part => part.Tokens), parts.Sum(static part => part.CostUsd), parts,
            since is null || from >= since ? null : since);
    }
}

/// <summary>
/// The side calls of the whole ledger as <see cref="ClaudeSideBook"/> settles them, kept from one read to the next. All
/// pages take them from here, so they all count the same.
/// <para>
/// The first read is of everything. After that, the ends of the tables tell which conversations have something new, and only
/// those are settled again, from their first turn on. A response only matters when it falls into a turn that has been reported,
/// or is the first one after it. Any other change is one <see cref="ClaudePageBook"/> cannot follow either: all is read again.
/// </para>
/// </summary>
/// <remarks>
/// Whoever adds these to the responses reads the responses first. What was left over of a turn can turn out to be a response
/// that was stored late. Read in this order it is missing for a moment at worst, and never counted twice.
/// </remarks>
internal sealed class ClaudeSideLedger(string path)
{
    // With more of them, reading all is no slower.
    private const int MostFollowed = 200;
    private static readonly DateTimeOffset End = new(9000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A conversation whose turns are reported: until when, and whether a later response has been seen.</summary>
    private sealed record Reported(DateTimeOffset Through, bool Passed);

    private sealed class State(string? mark)
    {
        private readonly ClaudeTableTail
            _corrections = new(int.MaxValue, """
                SELECT list.id, IFNULL(list.message, ''), messages.session_id, messages.observed_at
                FROM cc_ledger_corrections AS list LEFT JOIN cc_messages AS messages ON messages.rowid = list.message
                """, "list.id"),
            _responses = new(int.MaxValue, "SELECT rowid, message_key, session_id, observed_at FROM cc_messages", "rowid"),
            _accounts = new(int.MaxValue, """
                SELECT list.decision_id, list.message_key, messages.session_id, messages.observed_at
                FROM cc_attribution_decisions AS list LEFT JOIN cc_messages AS messages ON messages.message_key = list.message_key
                """, "list.decision_id"),
            _asked = new(int.MaxValue, """
                SELECT list.rowid, list.tool_use_id, messages.session_id, list.observed_at
                FROM cc_side_tool_uses AS list LEFT JOIN cc_messages AS messages ON messages.message_key = list.message_key
                """, "list.rowid"),
            _turns = new(int.MaxValue, "SELECT rowid, result_id, session_id, observed_at FROM cc_turn_usage", "rowid"),
            _sent = new(int.MaxValue, "SELECT rowid, call_key, session_key FROM cc_side_calls", "rowid"),
            _came = new(int.MaxValue, """
                SELECT list.rowid, list.call_key, calls.session_key
                FROM cc_side_call_usage AS list LEFT JOIN cc_side_calls AS calls ON calls.call_key = list.call_key
                """, "list.rowid"),
            _owners = new(int.MaxValue, """
                SELECT list.id, list.event_key, calls.session_key
                FROM claude_signal_decisions AS list LEFT JOIN cc_side_calls AS calls ON calls.call_key = list.event_key
                """, "list.id");
        // By the short key, which the side calls have. A conversation may have been written with other capitals too.
        private readonly Dictionary<string, Reported> _reported = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _names = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _keys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _ledgerAccounts = new(StringComparer.Ordinal);
        // The ledger has no response of these yet.
        private readonly HashSet<string> _strangers = new(StringComparer.Ordinal);
        private Dictionary<string, ClaudeSideRow[]> _rows = [];

        /// <summary>Null when changes could go unnoticed. Then nothing is kept but the answer itself.</summary>
        public string? Mark => mark;
        public ClaudeSideRows Rows { get; private set; } = ClaudeSideRows.Empty;

        private string? Key(string session)
        {
            if (!_keys.TryGetValue(session, out var key)) _keys.Add(session, key = ClaudeQuotaSignalKeys.ShortHash(session));
            return key;
        }

        /// <returns>The conversations read.</returns>
        public async Task<int> BeginAsync(ClaudeOverviewBook.Pass pass)
        {
            if (mark is not null)
            {
                foreach (var table in new[] { _corrections, _responses, _accounts, _asked, _sent, _came, _owners }) await table.SkipAsync(pass);
                await _turns.ReadAsync(pass, row =>
                {
                    Ended(row);
                    return true;
                });
            }
            _rows = await SettleAsync(pass, null);
            await PublishAsync(pass);
            return _rows.Count;
        }

        /// <returns>The conversations read again, or null when that would not be enough.</returns>
        public async Task<int?> FollowAsync(ClaudeOverviewBook.Pass pass)
        {
            var again = new HashSet<string>(StringComparer.Ordinal);
            var assigned = false;
            bool Call(SqliteDataReader row)
            {
                if (!row.IsDBNull(2)) again.Add(row.GetString(2));
                return true;
            }
            bool Response(SqliteDataReader row)
            {
                if (row.IsDBNull(2) || Key(row.GetString(2)) is not { } key || !_reported.TryGetValue(key, out var turns)) return true;
                var later = ClaudeCodeStore.ParseTime(row.GetString(3)) > turns.Through;
                if (later && turns.Passed) return true;
                if (later) _reported[key] = turns with { Passed = true };
                again.Add(key);
                return true;
            }
            if (!await _turns.ReadAsync(pass, row =>
                {
                    if (Ended(row) is { } key) again.Add(key);
                    return true;
                })
                || !await _corrections.ReadAsync(pass, row => !row.IsDBNull(2) && Response(row))
                || !await _responses.ReadAsync(pass, Response) || !await _accounts.ReadAsync(pass, row => (assigned = true) && Response(row))
                || !await _asked.ReadAsync(pass, Response)
                || !await _sent.ReadAsync(pass, Call) || !await _came.ReadAsync(pass, Call) || !await _owners.ReadAsync(pass, Call)
                || again.Count > MostFollowed) return null;
            if (assigned)
                foreach (var account in _strangers)
                    if (await AccountAsync(pass, account) is not null) return null;
            if (again.Count == 0) return 0;

            var settled = await SettleAsync(pass, again);
            var changed = false;
            foreach (var key in again)
            {
                var rows = settled.GetValueOrDefault(key) ?? [];
                if (rows.AsSpan().SequenceEqual(_rows.GetValueOrDefault(key) ?? [])) continue;
                changed = true;
                if (rows.Length == 0) _rows.Remove(key);
                else _rows[key] = rows;
            }
            // Nobody has to look again at what is the same.
            if (changed) await PublishAsync(pass);
            return again.Count;
        }

        private string? Ended(SqliteDataReader row)
        {
            var session = row.GetString(2);
            if (Key(session) is not { } key) return null;
            var at = ClaudeCodeStore.ParseTime(row.GetString(3));
            if (!_reported.TryGetValue(key, out var turns) || at > turns.Through) _reported[key] = new(at, false);
            if (!_names.TryGetValue(key, out var names)) _names.Add(key, names = new(StringComparer.Ordinal));
            names.Add(session);
            return key;
        }

        private async Task<Dictionary<string, ClaudeSideRow[]>> SettleAsync(ClaudeOverviewBook.Pass pass, HashSet<string>? only)
        {
            var book = await ClaudeSideBook.ReadAsync(pass.Database, pass.Transaction, DateTimeOffset.UnixEpoch, End, DateTimeOffset.MaxValue,
                pass.Token, only is null ? null : [.. only, .. only.SelectMany(key => _names.GetValueOrDefault(key) ?? [])]);
            foreach (var account in book.Usage.Select(static used => used.Account).OfType<string>().Distinct())
                if (_ledgerAccounts.ContainsKey(account)) continue;
                else if (await AccountAsync(pass, account) is { } owner) _ledgerAccounts.Add(account, owner);
                else _strangers.Add(account);
            // In an order that does not depend on how the database came to them.
            return book.Usage.Where(static used => used.Tokens.Any && !DeepSeekUsage.IsModel(used.Model))
                .Select(used => new ClaudeSideRow(used.At, used.SessionKey,
                    used.Account is { } account ? _ledgerAccounts.GetValueOrDefault(account) : null, used.Model,
                    Kind(used), used.From == used.At, used.Tokens))
                .GroupBy(static row => row.SessionKey, StringComparer.Ordinal)
                .ToDictionary(static rows => rows.Key, static rows => rows.OrderBy(static row => row.At).ThenBy(static row => row.Kind, StringComparer.Ordinal)
                    .ThenBy(static row => row.Model, StringComparer.Ordinal).ThenBy(static row => row.Tokens.Total).ThenBy(static row => row.Tokens.Usd)
                    .ToArray(), StringComparer.Ordinal);
        }

        // The evidence of the quota names an account by the first digits of what the ledger has. Two that begin alike name nobody.
        private static async Task<string?> AccountAsync(ClaudeOverviewBook.Pass pass, string account)
        {
            await using var reader = await pass.AskAsync("""
                SELECT MIN(account), MAX(account) FROM cc_message_attribution WHERE account >= $1 AND account < $1 || 'g';
                """, account);
            return await reader.ReadAsync(pass.Token) && !reader.IsDBNull(0) && reader.GetString(0) == reader.GetString(1) ? reader.GetString(0) : null;
        }

        private static string Kind(ClaudeSideUsage used) => used.Plugin == "cache-keepwarm" ? "keep_warm" : used.Source switch
        {
            "WebSearch" => "search",
            "WebFetch" => "page",
            "compact" => "compact",
            _ => "other"
        };

        private async Task PublishAsync(ClaudeOverviewBook.Pass pass)
        {
            if (_rows.Count == 0)
            {
                Rows = ClaudeSideRows.Empty;
                return;
            }
            var since = await pass.Command("SELECT started_at FROM cc_turn_usage ORDER BY observed_at LIMIT 1;").ExecuteScalarAsync(pass.Token) as string;
            Rows = new([.. _rows.Values.SelectMany(static rows => rows).OrderBy(static row => row.At).ThenBy(static row => row.SessionKey, StringComparer.Ordinal)],
                since is null ? null : ClaudeCodeStore.ParseTime(since));
        }
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private State? _state;
    private long? _version;
    private ClaudeSideRows? _last;

    /// <summary>Whether the database stays open between two reads. Whoever says so also calls <see cref="Close"/>.</summary>
    internal bool Keep { get; set; }

    /// <summary>Reads of everything, reads of what is new, and the conversations these settled again.</summary>
    internal (int Built, int Followed, int Settled) Counts { get; private set; }

    /// <summary>All side calls there are now. The same object as before when nothing about them has changed.</summary>
    internal async Task<ClaudeSideRows> ReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        // Whoever asked may go away. What is read stays for the next one.
        token = default;
        try
        {
            var db = _connection ??= await ClaudeOverviewBook.ConnectAsync(path, token);
            await using var transaction = db.BeginTransaction(deferred: true);
            using var pass = new ClaudeOverviewBook.Pass(db, transaction, token);
            // From here on every question is answered by the same state of the database.
            await pass.NumberAsync("SELECT COUNT(*) FROM (SELECT 1 FROM sqlite_schema LIMIT 1);");
            var version = await pass.NumberAsync("PRAGMA main.data_version;");
            if (_state is null || version != _version)
            {
                var mark = await MarkAsync(pass);
                var followed = _state is { Mark: { } known } state && known == mark ? await state.FollowAsync(pass) : null;
                if (followed is { } again) Counts = Counts with { Followed = Counts.Followed + 1, Settled = Counts.Settled + again };
                else
                {
                    _state = null;
                    var next = new State(mark);
                    await next.BeginAsync(pass);
                    Counts = Counts with { Built = Counts.Built + 1 };
                    _state = next;
                }
            }
            await transaction.CommitAsync(token);
            _version = version;
            return _last = _state!.Rows;
        }
        catch (Exception error)
        {
            // Half an update is worse than none. What was there before is still the better answer for the moment.
            Release();
            if (error is SqliteException && _last is { } last) return last;
            throw;
        }
        finally
        {
            // Another connection counts the changes from one on again.
            if (!Keep)
            {
                _connection?.Dispose();
                (_connection, _version) = (null, null);
            }
            _gate.Release();
        }
    }

    // The same marks as those of the page. A ledger another version has written may be without some of the tables.
    private static async Task<string?> MarkAsync(ClaudeOverviewBook.Pass pass)
    {
        if (await pass.NumberAsync("""
            SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('cc_side_calls', 'cc_side_call_usage', 'cc_side_tool_uses',
                'cc_turn_usage', 'claude_signal_decisions', 'cc_attribution_decisions', 'cc_message_attribution', 'cc_messages');
            """) != 8) return null;
        await using var command = pass.Database.CreateCommand();
        command.Transaction = pass.Transaction;
        return await ClaudeLedgerCorrections.IsCompleteAsync(command, pass.Token) && await ClaudePageGuards.ReadAsync(command, pass.Token) is { } epoch
            ? $"{await pass.NumberAsync("PRAGMA main.schema_version;")} {epoch}" : null;
    }

    private void Release()
    {
        _connection?.Dispose();
        (_connection, _state, _version) = (null, null, null);
    }

    /// <summary>Lets go of the database, and of what was read from it: another one may take its place.</summary>
    internal void Close()
    {
        _gate.Wait();
        Release();
        (_last, Keep) = (null, false);
        _gate.Release();
    }
}
