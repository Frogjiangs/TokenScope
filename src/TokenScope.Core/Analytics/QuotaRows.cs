using System.Numerics;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// Whole-history steps of the quota calculation without another chain of chunks,
/// regrown group arrays or three key arrays per step. Each returns the rows,
/// groups and order of the LINQ expression named beside it. Results belong to
/// one calculation and are never cached.
/// </summary>
internal static class QuotaRows
{
    // rows.Where(keep).ToArray(). The reader already applied the same clocks,
    // so almost every row stays: fill one array instead of joining chunks.
    public static T[] Keep<T>(IReadOnlyList<T> rows, Func<T, bool> keep)
    {
        var kept = new T[rows.Count];
        var count = 0;
        foreach (var row in rows)
            if (keep(row)) kept[count++] = row;
        return count == kept.Length ? kept : kept[..count];
    }

    // The rows from an instant on, of rows in time order.
    public static ForecastReading[] Since(IReadOnlyList<ForecastReading> rows, DateTimeOffset from)
    {
        int low = 0, high = rows.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (rows[middle].At < from) low = middle + 1;
            else high = middle;
        }
        var kept = new ForecastReading[rows.Count - low];
        for (var i = 0; i < kept.Length; i++) kept[i] = rows[low + i];
        return kept;
    }

    // rows.GroupBy(key). Groups follow their first row and keep that row's
    // key, including its offset. Rows keep input order. A run of one key is not
    // hashed again. A single group is the caller's array: never write to a group.
    public static List<(TKey Key, T[] Rows)> Partition<T, TKey>(T[] rows, Func<T, TKey> key)
        where TKey : struct, IEquatable<TKey>
    {
        var groups = new List<(TKey Key, T[] Rows)>();
        if (rows.Length == 0) return groups;
        var numbers = new Dictionary<TKey, int>();
        var keys = new List<TKey>();
        var sizes = new List<int>();
        // Allocated with the second group. Zero already means the first one.
        int[]? owner = null;
        TKey current = default;
        var number = -1;
        for (var i = 0; i < rows.Length; i++)
        {
            var next = key(rows[i]);
            if (number < 0 || !next.Equals(current))
            {
                current = next;
                if (!numbers.TryGetValue(next, out number))
                {
                    number = keys.Count;
                    numbers.Add(next, number);
                    keys.Add(next);
                    sizes.Add(0);
                }
            }
            sizes[number]++;
            if (number > 0) (owner ??= new int[rows.Length])[i] = number;
        }
        if (owner is null)
        {
            groups.Add((keys[0], rows));
            return groups;
        }
        for (var g = 0; g < keys.Count; g++) groups.Add((keys[g], new T[sizes[g]]));
        var filled = new int[keys.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            var g = owner[i];
            groups[g].Rows[filled[g]++] = rows[i];
        }
        return groups;
    }

    // rows.OrderBy(At.UtcTicks).ThenBy(Used).ThenBy(Seen).ToArray(), remaining
    // ties in input order. One integer holds the instant above the input position,
    // so only readings of the same instant compare their other fields.
    public static ForecastReading[] ByTime(ForecastReading[] rows)
    {
        if (rows.Length < 2) return rows;
        var keys = new long[rows.Length];
        long first = long.MaxValue, last = long.MinValue;
        for (var i = 0; i < rows.Length; i++)
        {
            var at = rows[i].At.UtcTicks;
            keys[i] = at;
            if (at < first) first = at;
            if (at > last) last = at;
        }
        var bits = BitOperations.Log2((uint)rows.Length) + 1;
        // 20 days at half a million rows. Beyond that, use the plain expression.
        if ((last - first) > (long.MaxValue >> bits))
            return rows.OrderBy(r => r.At.UtcTicks).ThenBy(r => r.Used).ThenBy(QuotaEvidenceClock.Seen).ToArray();
        for (var i = 0; i < keys.Length; i++) keys[i] = ((keys[i] - first) << bits) + i;
        Array.Sort(keys);
        var mask = (1L << bits) - 1;
        Comparison<long>? tied = null;
        for (int i = 0, end; i < keys.Length; i = end)
        {
            end = i + 1;
            while (end < keys.Length && (keys[end] >> bits) == (keys[i] >> bits)) end++;
            if (end - i > 1) keys.AsSpan(i, end - i).Sort(tied ??= Tied(rows, mask));
        }
        var ordered = new ForecastReading[rows.Length];
        for (var i = 0; i < ordered.Length; i++) ordered[i] = rows[keys[i] & mask];
        return ordered;
    }

    private static Comparison<long> Tied(ForecastReading[] rows, long mask) => (x, y) =>
    {
        var a = rows[x & mask];
        var b = rows[y & mask];
        var order = a.Used.CompareTo(b.Used);
        if (order == 0) order = QuotaEvidenceClock.Seen(a).CompareTo(QuotaEvidenceClock.Seen(b));
        return order != 0 ? order : x.CompareTo(y);
    };
}
