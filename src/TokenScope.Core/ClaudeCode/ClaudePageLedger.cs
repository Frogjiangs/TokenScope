using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TokenScope.Core.Analytics;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// The Claude ledger as the Claude page needs it, in memory: each response of the last weeks, what has been used since
/// the first one, in all and in each conversation, and which account a conversation belongs to.
/// <see cref="ClaudePageBook"/> keeps it in line with the database. Every answer is the one the queries of
/// <see cref="ClaudeCodeStore"/> give.
/// </summary>
internal sealed class ClaudePageLedger
{
    // The columns Read expects.
    internal const string Responses = """
        SELECT messages.rowid, messages.message_key, messages.session_id, messages.observed_at, messages.model,
               messages.is_sidechain, messages.input_tokens, messages.output_tokens, messages.cache_write_5m_tokens,
               messages.cache_write_1h_tokens, messages.cache_read_tokens, messages.cost_usd,
               attribution.account, attribution.evidence, messages.project_dir, messages.cwd
        FROM cc_messages AS messages LEFT JOIN cc_message_attribution AS attribution USING(message_key)
        """;

    // The response T3 names by the line it ended with. Null while there is none.
    private readonly record struct Answer(int Session, long At, bool DeepSeek);

    private readonly SqliteReadText _texts = new();
    // What the row before said in each column, and the number of that word. Most rows say the same.
    private readonly (byte[]? Text, int Word)[] _before = new (byte[]?, int)[16];
    private readonly ClaudePageNames _names;
    private readonly ClaudePageHistory _history;
    private readonly ClaudePageRows _rows;
    // Responses of another provider. They count nowhere, but tell what a line T3 names is, and whose cost a conversation has.
    private readonly Dictionary<int, ClaudePageRow> _others = [];
    private readonly List<bool> _deepSeek = [];
    private readonly Dictionary<string, Answer?> _answers = new(StringComparer.Ordinal);
    // Lines whose response has not been stored yet, by the key it will have.
    private readonly Dictionary<string, List<string>> _waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Session, string? Owner)> _owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _desktopKeys = new(StringComparer.Ordinal);
    private bool _spelledTwice;

    /// <param name="floor">Responses before this instant only count in what has been used in all.</param>
    /// <param name="expected">About how many rows the first read brings.</param>
    /// <param name="apart">How many of the newest responses can still change without another read of all.</param>
    public ClaudePageLedger(long floor, long expected, int apart)
    {
        Floor = floor;
        _names = new();
        _history = new(apart, _names.Folders);
        _rows = new(expected);
    }

    public long Floor { get; private set; }

    /// <summary>Whether lines of transcripts have been stored at all.</summary>
    public bool HasLines { get; set; }

    /// <summary>The first read is over.</summary>
    public void Sort() => _rows.Sort();

    public void Forget(long before)
    {
        Floor = Math.Max(Floor, before);
        _rows.DropBefore(Floor);
    }

    /// <summary>A response after all others.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool Add(SqliteDataReader reader)
    {
        if (!Read(reader, out var piece, out var counts)) return false;
        if (_waiting.Count > 0 && _waiting.Remove(reader.GetString(1), out var lines))
            foreach (var line in lines) _answers.Remove(line);
        if (!counts)
        {
            _others.Add(piece.Row.Row, piece.Row);
            return true;
        }
        _history.Add(piece);
        if (piece.Row.At >= Floor) _rows.Add(piece.Row);
        return true;
    }

    /// <summary>A response in the place of what it was. False when it can no longer be taken out of a sum.</summary>
    public bool Replace(SqliteDataReader reader)
    {
        if (!Read(reader, out var piece, out var counts)) return false;
        var row = piece.Row;
        if (_others.TryGetValue(row.Row, out var other) && other == row) return true;
        if (row.Row <= _history.SettledRow) return _rows.TryFind(row.At, row.Row, out var settled) && settled == row;
        ClaudePageRow? before = null;
        if (_history.TryFind(row.Row, out var known))
        {
            if (known == piece) return true;
            before = known.Row;
        }
        if (before is not { } old || !counts || (old.At, old.Session, old.Sidechain) != (row.At, row.Session, row.Sidechain))
        {
            // It may be the answer to another turn of T3 now, or to none.
            _answers.Clear();
            _waiting.Clear();
        }
        if (counts) _others.Remove(row.Row);
        else _others[row.Row] = row;
        _history.Replace(row.Row, counts ? piece : null);
        _rows.Replace(before?.At ?? row.At, row.Row, counts && row.At >= Floor ? row : null);
        return true;
    }

    // False for what there is no place for: another way of writing a time, or numbers of another size. Neither has ever
    // been stored by this application.
    // All rows are read right after the start. Without the attribute, here and where else a row passes through, half of them
    // would be read before the runtime has got around to compiling this for speed.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Read(SqliteDataReader reader, out ClaudePageHistory.Piece piece, out bool counts)
    {
        piece = default;
        counts = false;
        var row = reader.Handle!;
        var number = raw.sqlite3_column_int64(row, 0);
        if (number is < 0 or > int.MaxValue || !ClaudeOverviewBook.IsTime(reader, 3, out var at)) return false;
        long input = raw.sqlite3_column_int64(row, 6), output = raw.sqlite3_column_int64(row, 7), write5m = raw.sqlite3_column_int64(row, 8),
            write1h = raw.sqlite3_column_int64(row, 9), read = raw.sqlite3_column_int64(row, 10);
        if (input != (int)input || output != (int)output || write5m != (int)write5m || write1h != (int)write1h || read != (int)read) return false;

        var model = Word(reader, 4, _names.Models);
        var account = Word(reader, 12, _names.Accounts, ClaudeDesktopAccounts.Unassigned);
        var evidence = Word(reader, 13, _names.Evidence, ClaudeCodeStore.EvidencePending);
        if (model > short.MaxValue || account > short.MaxValue || evidence > byte.MaxValue) return false;
        for (var next = _deepSeek.Count; next <= model; next++)
        {
            // The database only trims blanks. It would not see the name behind another kind of space.
            var name = _names.Models[next];
            if (name.Trim() != name.Trim(' ')) return false;
            _deepSeek.Add(DeepSeekUsage.IsModel(name));
        }

        counts = !_deepSeek[model];
        var priced = raw.sqlite3_column_type(row, 11) != raw.SQLITE_NULL;
        var cost = priced ? raw.sqlite3_column_double(row, 11) : 0;
        piece = new(new ClaudePageRow
        {
            At = at.UtcTicks, Row = (int)number, Session = Word(reader, 2, _names.Sessions),
            Model = (short)model, Account = (short)account, Evidence = (byte)evidence, Sidechain = raw.sqlite3_column_int64(row, 5) != 0,
            Project = Word(reader, 14, _names.Folders), Folder = Word(reader, 15, _names.Folders),
            Input = (int)input, Output = (int)output, Write5m = (int)write5m, Write1h = (int)write1h, Read = (int)read,
            Priced = priced, Cost = (decimal)cost
        }, cost);
        return true;
    }

    // The number of a word. Where there is none, that of the other one, or -1.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int Word(SqliteDataReader reader, int column, ClaudePageWords words, string? none = null)
    {
        var text = raw.sqlite3_column_blob(reader.Handle, column);
        if (text.Length == 0 && reader.IsDBNull(column)) return none is null ? -1 : words.Number(none);
        ref var before = ref _before[column];
        if (before.Text is null || !text.SequenceEqual(before.Text)) before = (text.ToArray(), words.Number(_texts.Read(reader, column)));
        return before.Word;
    }

    /// <summary>row number, key, conversation, account</summary>
    public bool AddOwner(SqliteDataReader reader)
    {
        if (reader.IsDBNull(2)) return true;
        var (session, owner) = (_texts.Read(reader, 2), _texts.Read(reader, 3));
        if (_owners.TryAdd(session, (session, owner))) return true;
        var known = _owners[session];
        _spelledTwice |= known.Session != session;
        if (known.Owner != owner) _owners[session] = (known.Session, null);
        return true;
    }

    /// <summary>row number, key, account</summary>
    public bool AddDesktopKey(SqliteDataReader reader)
    {
        _desktopKeys.Add(_texts.Read(reader, 2));
        return true;
    }

    /// <summary>row number, line</summary>
    public bool AddLine(SqliteDataReader reader)
    {
        HasLines = true;
        if (_answers.Count > 0) _answers.Remove(reader.GetString(1));
        return true;
    }

    /// <summary>Finds the responses these turns of T3 name, as far as that has not been done.</summary>
    public async Task FindAsync(IReadOnlyList<ClaudeT3TurnRef> turns, Func<string, Task<SqliteDataReader>> ask, CancellationToken token)
    {
        foreach (var turn in turns)
        {
            if (turn.RecordUuid is not { } line || _answers.ContainsKey(line)) continue;
            Answer? answer = null;
            await using (var reader = await ask(line))
                if (await reader.ReadAsync(token))
                {
                    if (reader.IsDBNull(1))
                    {
                        var key = reader.GetString(0);
                        if (!_waiting.TryGetValue(key, out var lines)) _waiting.Add(key, lines = []);
                        lines.Add(line);
                    }
                    else if (reader.GetInt64(3) == 0)
                        answer = new(_names.Sessions.Number(reader.GetString(1)), ClaudeCodeStore.ParseTime(reader.GetString(2)).UtcTicks,
                            DeepSeekUsage.IsModel(reader.GetString(4)));
                }
            _answers.Add(line, answer);
        }
    }

    // The ledger keeps thousandths of a second, and its queries are asked with nothing finer.
    private static DateTimeOffset Stored(DateTimeOffset at) => new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);

    /// <summary>What <see cref="ClaudeCodeStore.GetMessagesAsync"/> reads. Null when that begins before the first response kept.</summary>
    public KeptClaudeRows? Rows(DateTimeOffset since, DateTimeOffset until, IReadOnlyDictionary<string, string> accountKeys) =>
        Stored(since).UtcTicks < Floor ? null : new KeptClaudeRows(_rows, _names, accountKeys).Between(Stored(since), Stored(until));

    /// <summary>What <see cref="ClaudeCodeStore.GetTotalsAsync"/> gives for the whole ledger.</summary>
    public ClaudeTotalsRow Totals(string? accountKey)
    {
        var part = _history.Of(ClaudeCodeStore.AccountFilter(accountKey) is { } account ? _names.Accounts.Find(account) : null);
        return new(part.Messages, part.Sessions.Count, part.Input, part.Output, part.Write, part.Read, part.Cost.Value,
            part.Messages == 0 ? null : new DateTimeOffset(part.First, TimeSpan.Zero),
            part.Messages == 0 ? null : new DateTimeOffset(part.Last, TimeSpan.Zero));
    }

    /// <summary>What <see cref="ClaudeCodeStore.GetAttributionBreakdownAsync"/> gives for all roots together.</summary>
    public IReadOnlyList<ClaudeAttributionBreakdownRow> Attribution() =>
        [.. _history.Parts()
            .Select(part => new ClaudeAttributionBreakdownRow(null, _names.Evidence[part.Evidence], _names.Accounts[part.Account],
                part.Messages, part.Tokens, part.Cost))
            .OrderBy(row => row.Evidence, ClaudePageWords.Bytes).ThenBy(row => row.Account, ClaudePageWords.Bytes)];

    /// <summary>What <see cref="ClaudeCodeStore.GetSessionAggregatesAsync"/> gives.</summary>
    public IReadOnlyList<ClaudeSessionAggregate> Sessions(string? accountKey)
    {
        var account = ClaudeCodeStore.AccountFilter(accountKey);
        var others = account is null ? _others.Values.Select(static row => row.Session).ToHashSet() : [];
        return [.. _history.Conversations(account is null ? null : _names.Accounts.Find(account))
            .Select(item => new ClaudeSessionAggregate(_names.Sessions[item.Session], item.Part.Messages, item.Part.Subagents,
                item.Part.Input, item.Part.Output, item.Part.Write, item.Part.Read, item.Part.Cost.Value,
                Listed(_names.Models, item.Part.Models), new(item.Part.First, TimeSpan.Zero), new(item.Part.Last, TimeSpan.Zero),
                item.Part.Project < 0 ? null : _names.Folders[item.Part.Project], item.Part.Folder < 0 ? null : _names.Folders[item.Part.Folder])
            {
                HasOtherProvider = others.Contains(item.Session),
                AccountHashes = Listed(_names.Accounts, item.Part.Accounts),
                AttributionEvidence = Listed(_names.Evidence, item.Part.Evidence)
            })
            .OrderBy(static row => row.SessionId, ClaudePageWords.Bytes)];

        // The database puts commas between them, and they are parted there.
        static string[] Listed(ClaudePageWords words, List<(int Name, long At, int Row)> names) => string.Join(',',
            names.OrderBy(static name => name.At).ThenBy(static name => name.Row).Select(name => words[name.Name]))
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// What <see cref="ClaudeCodeStore.GetSessionOwnersAsync"/> gives. Null when two conversations only differ in case:
    /// which of them counts there depends on their order.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SessionOwners() => _spelledTwice ? null
        : _owners.Values.Where(static row => row.Owner is not null)
            .ToDictionary(static row => row.Session, static row => row.Owner!, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> DesktopKeys => _desktopKeys;

    /// <summary>
    /// What <see cref="ClaudeCodeStore.ComputeT3OverlapAsync"/> gives for turns that were looked up and a time that
    /// <see cref="Rows"/> reaches.
    /// </summary>
    public ClaudeOverlapTokens? Overlap(IReadOnlyList<ClaudeT3TurnRef> turns, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(from.UtcTicks, Floor);
        if (!HasLines) return null;
        var asked = new bool[_names.Sessions.Count];
        foreach (var turn in turns)
            if (turn.RecordUuid is { } line && _answers[line] is { DeepSeek: false } answer) asked[answer.Session] = true;
        // By conversation: when each main response was written, and what had been used with it.
        var main = new List<(long At, long Tokens)>?[asked.Length];
        var window = (Tokens: 0L, SubagentTokens: 0L, MainMessages: 0L);
        foreach (ref readonly var row in _rows.All[_rows.Place(from.UtcTicks).._rows.Place(Math.Max(from.UtcTicks, to.UtcTicks))])
        {
            window.Tokens += row.Tokens;
            if (row.Sidechain) window.SubagentTokens += row.Tokens;
            else window.MainMessages++;
            if (row.Sidechain || !asked[row.Session]) continue;
            var rows = main[row.Session] ??= [];
            rows.Add((row.At, (rows.Count == 0 ? 0 : rows[^1].Tokens) + row.Tokens));
        }
        return ClaudeCodeStore.CompareWithT3(turns, from, to, window,
            line => _answers[line] is { } answer ? new(_names.Sessions[answer.Session], new(answer.At, TimeSpan.Zero), answer.DeepSeek) : null,
            (session, after, through) =>
            {
                if (main[_names.Sessions.Find(session)] is not { } rows) return default;
                var end = Until(rows, through.UtcTicks);
                var start = after is { } at ? Until(rows, at.UtcTicks) : 0;
                return end <= start ? default : (rows[end - 1].Tokens - (start == 0 ? 0 : rows[start - 1].Tokens), end - start);
            });

        static int Until(List<(long At, long Tokens)> rows, long at)
        {
            int low = 0, high = rows.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (rows[middle].At <= at) low = middle + 1;
                else high = middle;
            }
            return low;
        }
    }
}
