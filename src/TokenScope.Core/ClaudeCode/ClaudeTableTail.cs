using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// The rows of a table after the last one seen. The first column of the query is the row number, the second one the
/// key. A marked table remembers four bytes of every key.
/// </summary>
/// <param name="same">So many columns after the row number have to be the same when the last row is seen again.</param>
internal sealed class ClaudeTableTail(int most, string query, string number, int same = 1, bool marked = false)
{
    private readonly ClaudeOverviewBook.Marks? _marks = marked ? new() : null;
    private byte[] _row = [];
    private int _length;

    public long Last { get; private set; } = long.MinValue;
    /// <summary>What the last read has brought. The last row of the one before it, which is seen again, is not new.</summary>
    public int New { get; private set; }
    public int Rows { get; private set; }

    /// <summary>
    /// False when the last row is not the one it was, when <paramref name="take"/> says so, and when a key comes
    /// again: its row was replaced, and nothing tells of the old one. Nothing would tell of another row in the very
    /// place of the last one either, so <paramref name="last"/> is given that one each time.
    /// </summary>
    public async Task<bool> ReadAsync(ClaudeOverviewBook.Pass pass, Func<SqliteDataReader, bool> take,
        Func<SqliteDataReader, bool>? last = null)
    {
        var first = Last == long.MinValue;
        await using var reader = await pass.AskAsync($"{query} WHERE {number} >= $1 ORDER BY {number};", Last);
        if (!first && !(await reader.ReadAsync(pass.Token) && IsLast(reader) && last?.Invoke(reader) != false)) return false;
        for (New = 0; await reader.ReadAsync(pass.Token); New++)
            if (!first && marked && New >= most || !IsNew(reader, first) || !take(reader)) return false;
        Rows = first ? New : New + 1;
        return true;
    }

    /// <summary>Only what comes from now on. True when there is something already.</summary>
    public async Task<bool> SkipAsync(ClaudeOverviewBook.Pass pass, Func<SqliteDataReader, bool>? last = null)
    {
        await using var reader = await pass.AskAsync($"{query} ORDER BY {number} DESC LIMIT 1;");
        return await reader.ReadAsync(pass.Token) && IsNew(reader, true) && last?.Invoke(reader) != false;
    }

    private bool IsLast(SqliteDataReader reader)
    {
        if (reader.GetInt64(0) != Last) return false;
        var known = _row.AsSpan(0, _length);
        for (var column = 1; column <= same; column++)
        {
            var text = Text(reader, column);
            if (known.Length <= text.Length || !known.StartsWith(text) || known[text.Length] != End) return false;
            known = known[(text.Length + 1)..];
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool IsNew(SqliteDataReader reader, bool first)
    {
        (Last, _length) = (reader.GetInt64(0), 0);
        for (var column = 1; column <= same; column++)
        {
            var text = Text(reader, column);
            if (_row.Length <= _length + text.Length) Array.Resize(ref _row, 2 * (_length + text.Length) + 64);
            text.CopyTo(_row.AsSpan(_length));
            _row[_length + text.Length] = End;
            _length += text.Length + 1;
        }
        if (_marks is null) return true;
        var mark = SqliteReadText.ByteHash(Text(reader, 1));
        return (first || !_marks.Has(mark)) && _marks.Add(Last, mark);
    }

    // Stands in no text.
    private const byte End = 0xFF;

    private static ReadOnlySpan<byte> Text(SqliteDataReader reader, int column) => SQLitePCL.raw.sqlite3_column_blob(reader.Handle, column);
}
