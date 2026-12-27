using System.Buffers.Text;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TokenScope.Core.Storage;

// A scan contains hundreds of thousands of rows but only thousands of
// distinct session, page and model strings. Retain one exact spelling
// in this cursor only. Hash collisions are misses, never equality.
internal sealed class SqliteReadText
{
    private readonly Dictionary<int, (byte[] Bytes, string Text)> _values = [];

    internal static int ByteHash(ReadOnlySpan<byte> bytes)
    {
        var hash = new HashCode();
        hash.AddBytes(bytes);
        return hash.ToHashCode();
    }

    public string Read(ReadOnlySpan<byte> bytes)
    {
        var key = ByteHash(bytes);
        if (_values.TryGetValue(key, out var value) && bytes.SequenceEqual(value.Bytes))
            return value.Text;
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        _values[key] = (bytes.ToArray(), text);
        return text;
    }

    public string Read(SqliteDataReader row, int index, int maxEntries = int.MaxValue)
    {
        var bytes = SQLitePCL.raw.sqlite3_column_blob(row.Handle, index);
        var key = ByteHash(bytes);
        if (_values.TryGetValue(key, out var value) && bytes.SequenceEqual(value.Bytes))
            return value.Text;
        if (_values.Count >= maxEntries) return row.GetString(index);
        var copy = bytes.ToArray();
        var text = row.GetString(index);
        _values[key] = (copy, text);
        return text;
    }

    // Both local ledgers store UTC, with three or seven fractional digits.
    // Preserve all ticks and use the existing invariant parser for any
    // earlier format, including text with an explicit offset.
    public static DateTimeOffset Timestamp(SqliteDataReader row, int index)
    {
        return TryUtc(row, index, out var instant) ? instant :
            DateTimeOffset.Parse(row.GetString(index), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    public static bool TryUtc(SqliteDataReader row, int index, out DateTimeOffset result)
    {
        var bytes = SQLitePCL.raw.sqlite3_column_blob(row.Handle, index);
        if (bytes.Length == 24 && bytes[^1] == 'Z' && bytes[19] == '.')
        {
            Span<byte> expanded = stackalloc byte[28];
            bytes[..23].CopyTo(expanded);
            "0000Z"u8.CopyTo(expanded[23..]);
            return TryRead(expanded, out result);
        }
        result = default;
        return bytes.Length == 28 && bytes[^1] == 'Z' && TryRead(bytes, out result);

        static bool TryRead(ReadOnlySpan<byte> text, out DateTimeOffset result)
        {
            if (Utf8Parser.TryParse(text, out DateTime instant, out var n, 'O') && n == text.Length)
            {
                result = new DateTimeOffset(instant);
                return true;
            }
            result = default;
            return false;
        }
    }
}
