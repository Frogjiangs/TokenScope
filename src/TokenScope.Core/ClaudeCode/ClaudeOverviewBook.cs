using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// The Claude ledger as the overview uses it, kept from one read to the next: every response by conversation
/// and day, and how much a conversation had used at each response that T3 names. A new response costs what it
/// takes to read that response, however long the ledger is.
/// <para>
/// The ledger itself says what to read again: the rows after the last ones seen, and what is entered in
/// <see cref="ClaudeLedgerCorrections"/>. A response named there is read together with all others of its
/// conversation and instant, so that nothing has to be known about what the row said before.
/// </para>
/// <para>
/// Everything is read from the start when an entry names nothing, when the schema version moved (a compacted,
/// migrated or restored database, a trigger taken away) and when a last row is not the one it was.
/// </para>
/// </summary>
/// <remarks>Not for two callers at once: the host reads it behind its Claude ledger gate.</remarks>
internal sealed class ClaudeOverviewBook(string path) : IDisposable
{
    /// <summary>From here on reading everything in one go is no slower.</summary>
    internal const int MostFollowed = 2_000;

    private const string Facts =
        "model, is_sidechain, input_tokens, cache_read_tokens, cache_write_5m_tokens, cache_write_1h_tokens, output_tokens";

    private readonly record struct Instant(string Session, DateTimeOffset At);

    private sealed record Response(string Key, OverviewNativeRow? Native, DeepSeekReading? DeepSeek);

    // The response a turn of T3 ends with. Those of one instant are told apart by their order.
    private readonly record struct Answer(DateTimeOffset At, int Order);

    private sealed class Book
    {
        public long Correction;
        public (long Row, string Key, Instant Instant) Newest = (long.MinValue, "", default);
        public (long Row, string? Name, string Key) Line = (long.MinValue, null, "");
        public readonly Marks Keys = new();
        public readonly Marks Lines = new();
        // Conversations and models are a few thousand words on hundreds of thousands of rows.
        public readonly SqliteReadText Words = new();
        // Responses dated later than the overview reaches.
        public readonly HashSet<Instant> Ahead = [];
        // By conversation, then by the line T3 names.
        public readonly Dictionary<string, Dictionary<string, Answer>> Answers = new(StringComparer.Ordinal);
        // Lines T3 names whose response is not there yet or does not count, by the key of that response.
        public readonly Dictionary<string, HashSet<string>> Waiting = new(StringComparer.Ordinal);
        public OverviewUsage Usage = OverviewUsage.None(DateTimeOffset.MinValue);
        public DeepSeekReading[] DeepSeek = [];
        public OverviewLedger Ledger = OverviewLedger.Missing;

        public bool Reaches(DateTimeOffset at) => Usage.Days().Last >= at || DeepSeek.Any(row => row.At >= at);

        public bool Shows(Instant instant, List<Response> responses) =>
            Usage.Days().Of(instant.Session).Where(row => row.At == instant.At)
                .SequenceEqual(responses.Select(response => response.Native).OfType<OverviewNativeRow>())
            && DeepSeek.Where(row => row.At == instant.At && row.Session == instant.Session)
                .SequenceEqual(responses.Select(response => response.DeepSeek).OfType<DeepSeekReading>());
    }

    /// <summary>Four bytes for each row: enough to find a text again without keeping it.</summary>
    internal sealed class Marks
    {
        private readonly List<int> _marks = [];
        private long _first;

        /// <summary>False when the row numbers are too far apart to keep a place for each.</summary>
        public bool Add(long row, int mark)
        {
            if (_marks.Count == 0) _first = row;
            var gap = row - _first - _marks.Count;
            if (gap is < 0 or > 100_000) return false;
            for (; gap > 0; gap--) _marks.Add(0);
            _marks.Add(mark);
            return true;
        }

        public bool Has(int mark) => CollectionsMarshal.AsSpan(_marks).Contains(mark);

        /// <summary>The rows it can be in. Two texts may have the same mark, so each has to be looked at.</summary>
        public List<long> Find(int mark)
        {
            var rows = new List<long>();
            var marks = CollectionsMarshal.AsSpan(_marks);
            for (int next = 0, at; (at = marks[next..].IndexOf(mark)) >= 0; next += at + 1) rows.Add(_first + next + at);
            return rows;
        }
    }

    // One state of the database. Every question is prepared once.
    internal sealed class Pass(SqliteConnection db, SqliteTransaction transaction, CancellationToken token) : IDisposable
    {
        private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);

        public CancellationToken Token => token;
        public SqliteConnection Database => db;
        public SqliteTransaction Transaction => transaction;

        public SqliteCommand Command(string sql, params object[] values)
        {
            if (!_commands.TryGetValue(sql, out var command))
            {
                _commands.Add(sql, command = db.CreateCommand());
                command.Transaction = transaction;
                command.CommandText = sql;
                for (var n = 1; n <= values.Length; n++) command.Parameters.Add(new SqliteParameter { ParameterName = "$" + n });
            }
            for (var n = 0; n < values.Length; n++) command.Parameters[n].Value = values[n];
            return command;
        }

        public Task<SqliteDataReader> AskAsync(string sql, params object[] values) => Command(sql, values).ExecuteReaderAsync(token);

        public async Task<long> NumberAsync(string sql) => (long)(await Command(sql).ExecuteScalarAsync(token))!;

        public void Dispose()
        {
            foreach (var command in _commands.Values) command.Dispose();
        }
    }

    private SqliteConnection? _connection;
    private long? _version;
    private long? _schema;
    private bool _provable;
    private DateTimeOffset _to;
    private Book? _book;
    // The turns of T3 seen last, how many of them name a line in a conversation, and how many conversations a line is named in.
    private OverviewTurn[]? _turns;
    private Dictionary<(string Session, string Line), int> _named = [];
    private Dictionary<string, int> _lines = new(StringComparer.Ordinal);

    internal string Path => path;

    /// <summary>Reads from the start, reads of what is new, and responses read for the latter.</summary>
    internal (int Built, int Followed, int Responses) Counts { get; private set; }

    /// <summary>
    /// All responses before <paramref name="to"/>. The turns say which lines are of interest; without them
    /// all are.
    /// </summary>
    internal async Task<OverviewLedger> ReadAsync(DateTimeOffset to, OverviewTurn[]? turns, RuntimeOperationMetrics metrics,
        CancellationToken token)
    {
        try
        {
            var db = _connection ??= await ConnectAsync(path, token);
            await using var transaction = db.BeginTransaction(deferred: true);
            using var pass = new Pass(db, transaction, token);
            // From here on every question is answered by the same state of the database.
            await pass.NumberAsync("SELECT COUNT(*) FROM (SELECT 1 FROM sqlite_schema LIMIT 1);");
            var version = await pass.NumberAsync("PRAGMA main.data_version;");
            var schema = await pass.NumberAsync("PRAGMA main.schema_version;");
            if (schema != _schema)
            {
                _book = null;
                await using var command = db.CreateCommand();
                command.Transaction = transaction;
                (_provable, _schema) = (await ClaudeLedgerCorrections.IsCompleteAsync(command, token), schema);
            }

            var (names, left) = Name(turns);
            if (_provable)
            {
                // Going back in time is the one thing the book cannot follow.
                if (_book is { } book && !(to < _to && book.Reaches(to)))
                {
                    var moved = version != _version;
                    var quiet = !moved && names.Count == 0 && left.Count == 0 && !book.Ahead.Any(instant => instant.At < to);
                    using (metrics.Measure(quiet ? "claude.ledger.hit" : "claude.ledger.follow"))
                        if (!quiet && !await FollowAsync(pass, book, moved, to, names, left)) _book = null;
                }
                else _book = null;
                if (_book is null)
                {
                    using var measurement = metrics.Measure("claude.ledger.miss");
                    _provable = (_book = await BuildAsync(pass, to)) is not null;
                }
            }

            OverviewLedger ledger;
            if (_book is { Ledger: var kept }) ledger = kept;
            else
            {
                using var measurement = metrics.Measure("claude.ledger.miss");
                ledger = await T3CodeAnalyticsService.ReadClaudeFactsAsync(db, transaction, ClaudeCodeStore.Format(to), token,
                    turns?.Where(turn => turn.Provider == "anthropic" && !string.IsNullOrWhiteSpace(turn.Session))
                        .Select(turn => turn.Session!).ToHashSet(StringComparer.Ordinal));
            }
            await transaction.CommitAsync(token);
            (_version, _to) = (version, to);
            return ledger;
        }
        catch
        {
            // Half an update is worse than none.
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        (_connection, _version, _schema, _provable, _book, _turns) = (null, null, null, false, null, null);
        (_named, _lines) = ([], new(StringComparer.Ordinal));
    }

    // Its own handle for as long as a book is kept: a data version only means something on one connection.
    internal static async Task<SqliteConnection> ConnectAsync(string path, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try
        {
            await connection.OpenAsync(token);
            await SqliteSession.ConfigureAsync(connection, token);
            await using var map = connection.CreateCommand();
            map.CommandText = "PRAGMA mmap_size=2147483648;";
            await map.ExecuteNonQueryAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // T3 names a response by the last line a turn wrote. Returns the lines it did not name before in some
    // conversation, and the names it has given up.
    private (HashSet<string> Names, List<(string Session, string Line)> Left) Name(OverviewTurn[]? turns)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var left = new List<(string Session, string Line)>();
        if (turns is null || _turns is null)
        {
            if (turns is null && _turns is null) return (names, left);
            _book = null;
            (_turns, _named, _lines) = (turns is null ? null : [], [], new(StringComparer.Ordinal));
            if (turns is null) return (names, left);
        }
        if (ReferenceEquals(turns, _turns)) return (names, left);

        var before = new Dictionary<(string Session, string Line), bool>();
        void Count(OverviewTurn turn, int by)
        {
            if (turn.Provider != "anthropic" || string.IsNullOrWhiteSpace(turn.Session) || string.IsNullOrWhiteSpace(turn.Turn)) return;
            ref var times = ref CollectionsMarshal.GetValueRefOrAddDefault(_named, (turn.Session, turn.Turn), out _);
            before.TryAdd((turn.Session, turn.Turn), times > 0);
            times += by;
        }
        var change = OverviewChange.Between(_turns!, turns);
        foreach (var turn in change?.Come ?? [.. turns]) Count(turn, 1);
        foreach (var turn in change?.Gone ?? [.. _turns!]) Count(turn, -1);
        foreach (var (name, was) in before)
        {
            var now = _named[name] > 0;
            if (!now) _named.Remove(name);
            if (now == was) continue;
            var conversations = _lines.GetValueOrDefault(name.Line) + (now ? 1 : -1);
            if (conversations == 0) _lines.Remove(name.Line);
            else _lines[name.Line] = conversations;
            if (now) names.Add(name.Line);
            else left.Add(name);
        }
        _turns = turns;
        return (names, left);
    }

    private bool IsNamed(string line) => _turns is null ? line.Length > 0 : _lines.ContainsKey(line);
    private bool IsNamed(string line, string session) => _turns is null || _named.ContainsKey((session, line));

    // Brings the book in line with this state of the ledger. False when that cannot be done with certainty.
    private async Task<bool> FollowAsync(Pass pass, Book book, bool moved, DateTimeOffset to, HashSet<string> names,
        List<(string Session, string Line)> left)
    {
        var instants = book.Ahead.Where(instant => instant.At < to).ToHashSet();
        if (moved && !await ReadNewsAsync(pass, book, instants, names)) return false;
        Counts = Counts with { Followed = Counts.Followed + 1 };

        var read = new Dictionary<Instant, List<Response>>();
        foreach (var instant in instants)
        {
            if (instant.At >= to)
            {
                book.Ahead.Add(instant);
                continue;
            }
            book.Ahead.Remove(instant);
            var responses = await ReadInstantAsync(pass, book, instant);
            Counts = Counts with { Responses = Counts.Responses + responses.Count };
            // The last response seen is looked at every time and is nearly always what it was.
            if (!book.Shows(instant, responses)) read.Add(instant, responses);
        }

        // What T3 names has to be found again where something changed, and where its response has now arrived.
        foreach (var (instant, responses) in read)
        {
            foreach (var response in responses)
                if (book.Waiting.Remove(response.Key, out var waiting)) names.UnionWith(waiting);
            if (book.Answers.TryGetValue(instant.Session, out var there))
                names.UnionWith(there.Where(answer => answer.Value.At == instant.At).Select(answer => answer.Key));
        }
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (session, line) in left)
            if (book.Answers.TryGetValue(session, out var answers) && answers.Remove(line)) touched.Add(session);
        foreach (var name in names)
            foreach (var (session, answers) in book.Answers)
                if (answers.Remove(name)) touched.Add(session);
        await SettleAsync(pass, book, to, read, false, names.SelectMany(name => book.Lines.Find(Mark(name))).Distinct().Order(), touched);
        return true;
    }

    // What the ledger has to tell since the last time: the instants to read again, and new lines T3 has named already.
    private async Task<bool> ReadNewsAsync(Pass pass, Book book, HashSet<Instant> instants, HashSet<string> names)
    {
        var corrected = new List<long>();
        await using (var reader = await pass.AskAsync("SELECT id, message FROM cc_ledger_corrections WHERE id > $1 ORDER BY id;", book.Correction))
            while (await reader.ReadAsync(pass.Token))
            {
                if (reader.IsDBNull(1) || corrected.Count == MostFollowed) return false;
                book.Correction = reader.GetInt64(0);
                corrected.Add(reader.GetInt64(1));
            }

        // From the last response seen, not after it: when that very row is replaced, nothing else shows it.
        var added = 0;
        var newest = book.Newest;
        var seen = newest.Row == long.MinValue;
        if (!seen) instants.Add(newest.Instant);
        await using (var reader = await pass.AskAsync(
            "SELECT rowid, message_key, session_id, observed_at FROM cc_messages WHERE rowid >= $1 ORDER BY rowid;", newest.Row))
            while (await reader.ReadAsync(pass.Token))
            {
                var row = reader.GetInt64(0);
                if (!IsTime(reader, 3, out var at)) return false;
                book.Newest = (row, reader.GetString(1), new(book.Words.Read(reader, 2), at));
                instants.Add(book.Newest.Instant);
                if (!seen)
                {
                    if (row != newest.Row || book.Newest.Key != newest.Key) return false;
                    seen = true;
                    continue;
                }
                // A response that had another row number before was replaced, and nothing says so of the old row.
                var mark = Mark(reader, 1);
                if (++added > MostFollowed || book.Keys.Has(mark) || !book.Keys.Add(row, mark)) return false;
            }
        if (!seen) return false;
        foreach (var row in corrected)
        {
            await using var reader = await pass.AskAsync("SELECT session_id, observed_at FROM cc_messages WHERE rowid = $1;", row);
            if (!await reader.ReadAsync(pass.Token) || !IsTime(reader, 1, out var at)) return false;
            instants.Add(new(book.Words.Read(reader, 0), at));
        }

        var line = book.Line;
        seen = line.Row == long.MinValue;
        await using (var reader = await pass.AskAsync(
            "SELECT rowid, uuid, message_key FROM cc_record_uuids WHERE rowid >= $1 ORDER BY rowid;", line.Row))
            while (await reader.ReadAsync(pass.Token))
            {
                book.Line = (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2));
                if (!seen)
                {
                    if (book.Line != line) return false;
                    seen = true;
                    continue;
                }
                if (++added > 4 * MostFollowed || !book.Lines.Add(book.Line.Row, Mark(reader, 1))) return false;
                if (book.Line.Name?.Trim() is { } name && IsNamed(name)) names.Add(name);
            }
        return seen;
    }

    // Null when the ledger holds something the book has no place for: another way of writing a time, or row
    // numbers far apart. Neither has ever been stored by this application.
    private async Task<Book?> BuildAsync(Pass pass, DateTimeOffset to)
    {
        Counts = Counts with { Built = Counts.Built + 1 };
        var book = new Book();
        book.Correction = await pass.NumberAsync("SELECT COALESCE(MAX(id), 0) FROM cc_ledger_corrections;");
        await using (var reader = await pass.AskAsync(
            "SELECT rowid, message_key, session_id, observed_at FROM cc_messages ORDER BY rowid DESC LIMIT 1;"))
            if (await reader.ReadAsync(pass.Token))
            {
                if (!IsTime(reader, 3, out var at)) return null;
                book.Newest = (reader.GetInt64(0), reader.GetString(1), new(book.Words.Read(reader, 2), at));
            }
        await using (var reader = await pass.AskAsync("SELECT rowid, uuid, message_key FROM cc_record_uuids ORDER BY rowid DESC LIMIT 1;"))
            if (await reader.ReadAsync(pass.Token))
                book.Line = (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2));

        var named = _turns is null ? null : _lines.Keys.Select(Mark).ToHashSet();
        var lines = new List<long>();
        await using (var reader = await pass.AskAsync("SELECT rowid, uuid FROM cc_record_uuids ORDER BY rowid;"))
            while (await reader.ReadAsync(pass.Token))
            {
                var (row, mark) = (reader.GetInt64(0), Mark(reader, 1));
                if (!book.Lines.Add(row, mark)) return null;
                if (named is null || named.Contains(mark)) lines.Add(row);
            }

        var sessions = new Dictionary<string, List<OverviewNativeRow>>(StringComparer.Ordinal);
        var deepSeek = new List<DeepSeekReading>();
        await using (var reader = await pass.AskAsync(
            $"SELECT rowid, message_key, session_id, observed_at, {Facts} FROM cc_messages ORDER BY rowid;"))
            while (await reader.ReadAsync(pass.Token))
            {
                if (!IsTime(reader, 3, out var at) || !book.Keys.Add(reader.GetInt64(0), Mark(reader, 1))) return null;
                var instant = new Instant(book.Words.Read(reader, 2), at);
                if (at >= to)
                {
                    book.Ahead.Add(instant);
                    continue;
                }
                var (native, other) = Read(reader, 4, instant, book.Words);
                if (other is not null) deepSeek.Add(other);
                if (native is null) continue;
                if (!sessions.TryGetValue(instant.Session, out var rows)) sessions.Add(instant.Session, rows = []);
                rows.Add(native);
            }

        // Responses of one instant count in the order of their keys.
        var tied = new HashSet<Instant>();
        foreach (var session in sessions.Keys.ToArray())
        {
            var rows = sessions[session] = InOrder(sessions[session]);
            for (var n = 1; n < rows.Count; n++) if (rows[n].At == rows[n - 1].At) tied.Add(new(session, rows[n].At));
        }
        book.DeepSeek = [.. deepSeek.OrderBy(row => row.At).ThenBy(row => row.Session, StringComparer.Ordinal)];
        for (var n = 1; n < book.DeepSeek.Length; n++)
            if (book.DeepSeek[n].At == book.DeepSeek[n - 1].At && book.DeepSeek[n].Session == book.DeepSeek[n - 1].Session)
                tied.Add(new(book.DeepSeek[n].Session, book.DeepSeek[n].At));
        book.Usage = book.Usage.Replace(sessions, new(StringComparer.Ordinal), DateTimeOffset.MinValue);
        var read = new Dictionary<Instant, List<Response>>();
        foreach (var instant in tied) read.Add(instant, await ReadInstantAsync(pass, book, instant));
        await SettleAsync(pass, book, to, read, true, lines, new(StringComparer.Ordinal));
        return book;
    }

    // Puts the instants just read in the place of what they were, and finds the responses these lines belong to.
    // Whoever has read every instant with more than one response says so.
    private async Task SettleAsync(Pass pass, Book book, DateTimeOffset to, Dictionary<Instant, List<Response>> read, bool everyTie,
        IEnumerable<long> lines, HashSet<string> touched)
    {
        // In the order of the rows: of two lines with the same name in a conversation the earlier one counts.
        foreach (var line in lines)
        {
            string? name;
            string key;
            await using (var reader = await pass.AskAsync("SELECT uuid, message_key FROM cc_record_uuids WHERE rowid = $1;", line))
            {
                if (!await reader.ReadAsync(pass.Token)) continue;
                (name, key) = (reader.IsDBNull(0) ? null : reader.GetString(0).Trim(), reader.GetString(1));
            }
            if (name is null || !IsNamed(name)) continue;
            Instant? place = null;
            await using (var reader = await pass.AskAsync(
                "SELECT session_id, observed_at, is_sidechain, model FROM cc_messages WHERE message_key = $1;", key))
                // Only main responses move a conversation on; side chains and other providers do not.
                if (await reader.ReadAsync(pass.Token) && !reader.GetBoolean(2) && !DeepSeekUsage.IsModel(reader.GetString(3)))
                    place = new(book.Words.Read(reader, 0), SqliteReadText.Timestamp(reader, 1));
            if (place is not { } instant || instant.At >= to || !IsNamed(name, instant.Session))
            {
                if (!book.Waiting.TryGetValue(key, out var waiting)) book.Waiting.Add(key, waiting = new(StringComparer.Ordinal));
                waiting.Add(name);
                continue;
            }
            if (!book.Answers.TryGetValue(instant.Session, out var answers))
                book.Answers.Add(instant.Session, answers = new(StringComparer.Ordinal));
            if (answers.ContainsKey(name)) continue;
            answers[name] = new(instant.At, await OrderAsync(pass, book, instant, key, read, everyTie));
            touched.Add(instant.Session);
        }
        if (read.Count == 0 && touched.Count == 0 && !ReferenceEquals(book.Ledger, OverviewLedger.Missing)) return;

        var sessions = new Dictionary<string, List<OverviewNativeRow>>(StringComparer.Ordinal);
        foreach (var instants in read.Keys.GroupBy(instant => instant.Session, instant => instant.At, StringComparer.Ordinal))
        {
            var again = instants.ToHashSet();
            sessions.Add(instants.Key, InOrder([.. book.Usage.Days().Of(instants.Key).Where(row => !again.Contains(row.At)),
                .. again.Order().SelectMany(at => read[new(instants.Key, at)]).Select(response => response.Native).OfType<OverviewNativeRow>()]));
        }
        if (read.Values.Any(responses => responses.Any(response => response.DeepSeek is not null))
            || book.DeepSeek.Any(row => read.ContainsKey(new(row.Session, row.At))))
            book.DeepSeek = [.. book.DeepSeek.Where(row => !read.ContainsKey(new(row.Session, row.At)))
                .Concat(read.Values.SelectMany(responses => responses.Select(response => response.DeepSeek).OfType<DeepSeekReading>()))
                .OrderBy(row => row.At).ThenBy(row => row.Session, StringComparer.Ordinal)];

        var turns = new Dictionary<string, Dictionary<string, OverviewAnchor>>(StringComparer.Ordinal);
        foreach (var session in sessions.Keys.Union(touched))
            if (book.Answers.TryGetValue(session, out var answers))
                turns.Add(session, Reach((IEnumerable<OverviewNativeRow>?)sessions.GetValueOrDefault(session) ?? book.Usage.Days().Of(session),
                    answers, book.Usage.Turns.GetValueOrDefault(session)));
        book.Usage = book.Usage.Replace(sessions, turns, DateTimeOffset.MinValue);
        book.Ledger = new(book.Usage) { DeepSeek = book.DeepSeek };
    }

    private static async Task<int> OrderAsync(Pass pass, Book book, Instant instant, string key, Dictionary<Instant, List<Response>> read,
        bool everyTie)
    {
        if (!read.TryGetValue(instant, out var responses))
        {
            if (everyTie || book.Usage.Days().Of(instant.Session).Count(row => row.At == instant.At && !row.Sidechain) == 1) return 0;
            responses = await ReadInstantAsync(pass, book, instant);
        }
        return responses.Where(response => response.Native is { Sidechain: false }).TakeWhile(response => response.Key != key).Count();
    }

    // How much the conversation had used with each of these answers. The same object as before when nothing moved.
    private static Dictionary<string, OverviewAnchor> Reach(IEnumerable<OverviewNativeRow> rows, Dictionary<string, Answer> answers,
        Dictionary<string, OverviewAnchor>? before)
    {
        var reached = new Dictionary<string, OverviewAnchor>(answers.Count, StringComparer.Ordinal);
        using var next = answers.OrderBy(answer => answer.Value.At).ThenBy(answer => answer.Value.Order).GetEnumerator();
        var more = next.MoveNext();
        var (tokens, last, order) = (0m, DateTimeOffset.MinValue, 0);
        foreach (var row in rows)
        {
            if (!more) break;
            if (row.Sidechain) continue;
            order = row.At == last ? order + 1 : 0;
            last = row.At;
            tokens += row.Tokens;
            for (; more && next.Current.Value == new Answer(last, order); more = next.MoveNext()) reached.Add(next.Current.Key, new(last, tokens));
        }
        return before is not null && before.Count == reached.Count && reached.All(answer => before.GetValueOrDefault(answer.Key) == answer.Value)
            ? before : reached;
    }

    // All responses of a conversation at one instant, by key.
    private static async Task<List<Response>> ReadInstantAsync(Pass pass, Book book, Instant instant)
    {
        var responses = new List<Response>();
        await using var reader = await pass.AskAsync(
            $"SELECT message_key, {Facts} FROM cc_messages WHERE observed_at = $1 AND session_id = $2 ORDER BY message_key;",
            ClaudeCodeStore.Format(instant.At), instant.Session);
        while (await reader.ReadAsync(pass.Token))
        {
            var (native, deepSeek) = Read(reader, 1, instant, book.Words);
            responses.Add(new(reader.GetString(0), native, deepSeek));
        }
        return responses;
    }

    private static (OverviewNativeRow? Native, DeepSeekReading? DeepSeek) Read(SqliteDataReader reader, int first, Instant instant, SqliteReadText words)
    {
        var model = words.Read(reader, first);
        var tokens = (decimal)reader.GetInt64(first + 2) + reader.GetInt64(first + 3) + reader.GetInt64(first + 4)
            + reader.GetInt64(first + 5) + reader.GetInt64(first + 6);
        if (!DeepSeekUsage.IsModel(model))
            return (new(instant.At, string.IsNullOrWhiteSpace(model) || model == "unknown" ? null : model, tokens,
                instant.Session, reader.GetBoolean(first + 1)), null);
        var (cached, output) = (reader.GetInt64(first + 3), reader.GetInt64(first + 6));
        return (null, new(instant.At, instant.Session, DeepSeekUsage.Label(model), tokens - cached - output, cached, output));
    }

    private static List<OverviewNativeRow> InOrder(List<OverviewNativeRow> rows)
    {
        for (var n = 1; n < rows.Count; n++)
            if (rows[n].At < rows[n - 1].At) return [.. rows.OrderBy(row => row.At)];
        return rows;
    }

    // The one form this application stores. Only in it is the order of the texts the order of the times.
    internal static bool IsTime(SqliteDataReader reader, int column, out DateTimeOffset at)
    {
        at = default;
        return SQLitePCL.raw.sqlite3_column_bytes(reader.Handle, column) == 24 && SqliteReadText.TryUtc(reader, column, out at);
    }

    private static int Mark(string text) => SqliteReadText.ByteHash(Encoding.UTF8.GetBytes(text));

    // Names are compared without the blanks around them, although none has been seen with any.
    private static int Mark(SqliteDataReader reader, int column)
    {
        var bytes = SQLitePCL.raw.sqlite3_column_blob(reader.Handle, column);
        return bytes.Length > 0 && (bytes[0] is <= 0x20 or >= 0x7f || bytes[^1] is <= 0x20 or >= 0x7f)
            ? Mark(reader.GetString(column).Trim()) : SqliteReadText.ByteHash(bytes);
    }
}
