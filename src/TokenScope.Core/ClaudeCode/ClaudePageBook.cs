using Microsoft.Data.Sqlite;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// Keeps a <see cref="ClaudePageLedger"/> in line with the database, so that a new response costs what it takes to read
/// that response and a request adds up what is in memory.
/// <para>
/// The database itself says what to read: the rows after the last ones seen, what <see cref="ClaudeLedgerCorrections"/>
/// names, and the decisions about accounts, which are only ever appended. Everything else changes the epoch of
/// <see cref="ClaudePageGuards"/>. Whenever that does not add up, all is read again; the first read is the same one,
/// from the first row on.
/// </para>
/// <para>
/// A ledger with something in it that has no place here is not kept, and <see cref="OpenAsync"/> returns null. Its
/// answers are calculated from all rows, as they were before there was this book.
/// </para>
/// <para>What the quota page of an account needs of the last day is kept beside it, see <see cref="ClaudeQuotaSignalStore.RecordedUsage"/>.</para>
/// </summary>
/// <param name="logins">The accounts signed in at present, for whom the usage of the last day is kept.</param>
/// <param name="most">So many new or changed rows are read one by one. With more, reading everything is no slower.</param>
/// <param name="apart">See <see cref="ClaudePageHistory"/>.</param>
internal sealed class ClaudePageBook(string path, RuntimeOperationMetrics? metrics = null,
    Func<ClaudeQuotaSignalStore.NativeBindings?>? logins = null, int most = 5_000, int apart = 4_096)
{
    // One day more than the page reaches back, for a clock that is set back a little.
    private static readonly TimeSpan Kept = ClaudeCodeAnalyticsService.LoadHorizon + TimeSpan.FromDays(1);

    private sealed class State(string mark, ClaudePageLedger ledger, int most)
    {
        private const string Decided = """
            SELECT decisions.decision_id, decisions.message_key || ' ' || decisions.decided_at || ' ' || decisions.rules || ' '
                   || decisions.evidence || quote(decisions.account), messages.rowid, decisions.decided_at,
                   IFNULL(attribution.decision_id, 0) >= decisions.decision_id
            FROM cc_attribution_decisions AS decisions
            LEFT JOIN cc_messages AS messages ON messages.message_key = decisions.message_key
            LEFT JOIN cc_message_attribution AS attribution ON attribution.message_key = decisions.message_key
            """;

        private readonly ClaudeTableTail _corrections = new(most, "SELECT id, IFNULL(message, ''), message FROM cc_ledger_corrections", "id");
        private readonly ClaudeTableTail _responses = new(most, ClaudePageLedger.Responses, "messages.rowid", marked: true);
        private readonly ClaudeTableTail _accounts = new(most, """
            SELECT attribution.rowid, attribution.message_key, messages.rowid, attribution.evidence || quote(attribution.account)
            FROM cc_message_attribution AS attribution
            LEFT JOIN cc_messages AS messages ON messages.message_key = attribution.message_key
            """, "attribution.rowid");
        private readonly ClaudeTableTail _decisions = new(most, Decided, "decisions.decision_id");
        private readonly ClaudeTableTail _owners = new(most, "SELECT rowid, path || '#' || seq, session_id, owner_account FROM cc_owner_segments",
            "rowid", same: 3, marked: true);
        private readonly ClaudeTableTail _desktop = new(most, "SELECT rowid, message_key, account_key FROM cc_desktop_message_accounts",
            "rowid", same: 2, marked: true);
        private readonly ClaudeTableTail _lines = new(most, "SELECT rowid, IFNULL(uuid, ''), message_key FROM cc_record_uuids", "rowid", same: 2);

        // What the last account row says.
        private string? _account;

        public string Mark => mark;
        public ClaudePageLedger Ledger => ledger;
        /// <summary>The responses the last follow has read, new ones and others.</summary>
        public IReadOnlyCollection<long> Changed { get; private set; } = [];
        public ClaudeQuotaSignalStore.RecordedUsage? Usage { get; set; }
        /// <summary>Those whose usage could not be read. It is not tried again for them.</summary>
        public ClaudeQuotaSignalStore.NativeBindings? Unusable { get; set; }
        /// <summary>What the last follow has read.</summary>
        public int Rows { get; private set; }

        /// <summary>
        /// An account is stored together with the decision for it. One that is still to come would not be told about.
        /// </summary>
        public static async Task<bool> IsSettledAsync(ClaudeOverviewBook.Pass pass)
        {
            await using var reader = await pass.AskAsync(Decided + " ORDER BY decisions.decision_id DESC;");
            string? latest = null;
            while (await reader.ReadAsync(pass.Token) && (latest ??= reader.GetString(3)) == reader.GetString(3))
                if (reader.GetInt64(4) == 0) return false;
            return true;
        }

        /// <summary>Everything there is. False when some of it has no place here.</summary>
        public async Task<bool> BeginAsync(ClaudeOverviewBook.Pass pass)
        {
            await _corrections.SkipAsync(pass);
            await _accounts.SkipAsync(pass, Says);
            await _decisions.SkipAsync(pass);
            ledger.HasLines = await _lines.SkipAsync(pass);
            if (!await FollowAsync(pass)) return false;
            ledger.Sort();
            return true;
        }

        /// <summary>What has changed since. False when that cannot be told with certainty.</summary>
        public async Task<bool> FollowAsync(ClaudeOverviewBook.Pass pass)
        {
            var known = _responses.Last;
            var again = new HashSet<long>();
            var fresh = new List<long>();
            bool Fresh(SqliteDataReader row)
            {
                if (known != long.MinValue) fresh.Add(row.GetInt64(0));
                return ledger.Add(row);
            }
            // An account whose response is not there stands for nothing yet.
            bool Account(SqliteDataReader row) => row.IsDBNull(2) || Again(row);
            // The last one may be about a response of long ago, which cannot be compared any more.
            bool Another(SqliteDataReader row) => _account == row.GetString(3) || Says(row) && Account(row);
            bool Again(SqliteDataReader row)
            {
                // What has just come is read as it is now.
                if (row.GetInt64(2) <= known) again.Add(row.GetInt64(2));
                return again.Count <= most;
            }

            if (!await _corrections.ReadAsync(pass, row => !row.IsDBNull(2) && Again(row))
                || !await _responses.ReadAsync(pass, Fresh, ledger.Replace)
                || !await _accounts.ReadAsync(pass, row => Says(row) && Account(row), Another)
                || !await _decisions.ReadAsync(pass, row => row.GetInt64(4) != 0 && Account(row))
                || !await _owners.ReadAsync(pass, ledger.AddOwner)
                || !await _desktop.ReadAsync(pass, ledger.AddDesktopKey)
                || !await _lines.ReadAsync(pass, ledger.AddLine)) return false;
            Rows = again.Count + new[] { _corrections, _responses, _accounts, _decisions, _owners, _desktop, _lines }.Sum(static table => table.Rows);
            foreach (var number in again)
            {
                await using var reader = await pass.AskAsync(ClaudePageLedger.Responses + " WHERE messages.rowid = $1;", number);
                if (!await reader.ReadAsync(pass.Token) || !ledger.Replace(reader)) return false;
            }
            if (known != long.MinValue) again.Add(known);
            again.UnionWith(fresh);
            Changed = again;
            return true;
        }

        private bool Says(SqliteDataReader row)
        {
            _account = row.GetString(3);
            return true;
        }
    }

    /// <summary>The ledger as it is now. Nobody else has it, and nothing in it changes, until this is disposed.</summary>
    internal sealed class Lease(ClaudePageLedger ledger, ClaudeQuotaSignalStore.RecordedUsage? usage, SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public ClaudePageLedger Ledger => ledger;
        public ClaudeQuotaSignalStore.RecordedUsage? Usage => usage;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource _closing = new();
    private SqliteConnection? _connection;
    private State? _state;
    private long _version;
    // The state of the ledger that could not be kept. Reading it once more would not help.
    private string? _unfit;

    /// <summary>
    /// Reads of the whole ledger, reads of what is new and the rows these found, answers that had to do without, and
    /// reads of all of the last day's usage.
    /// </summary>
    internal (int Built, int Followed, int Rows, int Unkept, int Usage) Counts { get; private set; }

    /// <summary>
    /// Null when the ledger cannot be kept. The turns are those of T3 that <see cref="ClaudePageLedger.Overlap"/> will be
    /// asked for.
    /// </summary>
    public async Task<Lease?> OpenAsync(DateTimeOffset now, IReadOnlyList<ClaudeT3TurnRef>? turns, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        State? state = null;
        try
        {
            // Whoever asked may go away. What is read stays for the next one.
            state = await ReadAsync(now, turns ?? [], _closing.Token);
        }
        catch (Exception exception)
        {
            // Half an update is worse than none. Reading all rows says what is wrong, as it always has.
            if (exception is SqliteException or OperationCanceledException) _unfit = null;
            Close();
        }
        if (state is not null) return new(state.Ledger, state.Usage, _gate);
        Counts = Counts with { Unkept = Counts.Unkept + 1 };
        metrics?.Measure("claude.page.unkept").Dispose();
        _gate.Release();
        return null;
    }

    private async Task<State?> ReadAsync(DateTimeOffset now, IReadOnlyList<ClaudeT3TurnRef> turns, CancellationToken token)
    {
        var (from, floor) = ((now - ClaudeCodeAnalyticsService.LoadHorizon).UtcTicks - TimeSpan.TicksPerMillisecond, (now - Kept).UtcTicks);
        var db = _connection ??= await ClaudeOverviewBook.ConnectAsync(path, token);
        await using var transaction = db.BeginTransaction(deferred: true);
        using var pass = new ClaudeOverviewBook.Pass(db, transaction, token);
        // From here on every question is answered by the same state of the database.
        await pass.NumberAsync("SELECT COUNT(*) FROM (SELECT 1 FROM sqlite_schema LIMIT 1);");
        var version = await pass.NumberAsync("PRAGMA main.data_version;");
        var known = _version;
        if (_state is null || version != known || from < _state.Ledger.Floor)
        {
            await using var command = db.CreateCommand();
            command.Transaction = transaction;
            var epoch = await ClaudeLedgerCorrections.IsCompleteAsync(command, token) ? await ClaudePageGuards.ReadAsync(command, token) : null;
            // Another schema version is a compacted, migrated or restored database, or a trigger taken away.
            var mark = epoch is null ? null : $"{await pass.NumberAsync("PRAGMA main.schema_version;")} {epoch}";
            if (_state is { } state)
            {
                using var measurement = metrics?.Measure("claude.page.follow");
                if (state.Mark != mark || from < state.Ledger.Floor || !await state.FollowAsync(pass)) _state = null;
                Counts = Counts with { Followed = Counts.Followed + 1, Rows = Counts.Rows + state.Rows };
            }
            if (_state is null)
            {
                if (mark is null || mark == _unfit || !await State.IsSettledAsync(pass)) return null;
                using var measurement = metrics?.Measure("claude.page.build");
                Counts = Counts with { Built = Counts.Built + 1 };
                var next = new State(mark, new(floor, await pass.NumberAsync("SELECT COALESCE(MAX(rowid), 0) FROM cc_messages;"), apart), most);
                _unfit = mark;
                if (!await next.BeginAsync(pass)) return null;
                (_state, _unfit) = (next, null);
            }
            _version = version;
        }
        await _state.Ledger.FindAsync(turns, line => pass.AskAsync("""
            SELECT links.message_key, messages.session_id, messages.observed_at, messages.is_sidechain, messages.model
            FROM cc_record_uuids AS links LEFT JOIN cc_messages AS messages ON messages.message_key = links.message_key
            WHERE links.uuid = $1;
            """, line), token);
        await FollowUsageAsync(pass, _state, version != known, now);
        await transaction.CommitAsync(token);
        _state.Ledger.Forget(floor);
        return _state;
    }

    private async Task FollowUsageAsync(ClaudeOverviewBook.Pass pass, State state, bool moved, DateTimeOffset now)
    {
        if (logins?.Invoke() is not { } bindings || ReferenceEquals(bindings, state.Unusable))
        {
            state.Usage = null;
            return;
        }
        try
        {
            if (state.Usage is { } known && known.IsFor(bindings, now))
            {
                if (!moved) return;
                var followed = await known.FollowAsync(pass, state.Changed, now);
                Counts = Counts with { Rows = Counts.Rows + known.Rows };
                if (followed) return;
            }
            Counts = Counts with { Usage = Counts.Usage + 1 };
            using var measurement = metrics?.Measure("claude.page.usage");
            state.Usage = await ClaudeQuotaSignalStore.RecordedUsage.ReadAsync(pass, bindings, now, most);
            if (state.Usage is null) state.Unusable = bindings;
        }
        catch (Exception error) when (error is not (SqliteException or OperationCanceledException))
        {
            // The ledger does not depend on it. The answer is as it was without this book.
            (state.Usage, state.Unusable) = (null, bindings);
        }
    }

    private void Close()
    {
        _connection?.Dispose();
        (_connection, _state) = (null, null);
    }

    /// <summary>Lets go of the database. Whoever asks after this has it read again.</summary>
    public async Task CloseAsync()
    {
        await Volatile.Read(ref _closing).CancelAsync();
        await _gate.WaitAsync();
        Close();
        Volatile.Write(ref _closing, new());
        _gate.Release();
    }
}
