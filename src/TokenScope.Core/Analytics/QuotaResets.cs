namespace TokenScope.Core.Analytics;

/// <summary>Tells which readings of a pool are the first after a reset. One rule for every provider and every page.</summary>
internal static class QuotaResets
{
    // The same reset is reported a few seconds apart.
    private static readonly TimeSpan Moved = TimeSpan.FromMinutes(10);
    // A provider can fill a round up before it ends, as Claude did on 2026-12-21. One low reading alone is not that.
    private const double Filled = 5;
    private static readonly TimeSpan StaysDown = TimeSpan.FromMinutes(20);

    /// <summary>One answer per reading of one pool, oldest first. Nothing is known of what was before the first one.</summary>
    public static bool[] Mark(IReadOnlyList<(DateTimeOffset At, double? Used, DateTimeOffset? ResetAt)> readings)
    {
        var marks = new bool[readings.Count];
        // When the round ends, whether its reset has been counted, and whether nothing of it was used yet.
        DateTimeOffset? end = null;
        bool counted = false, unused = false;
        double most = 0;
        for (var i = 0; i < marks.Length; i++)
        {
            var (at, used, resetAt) = readings[i];
            // Without a value it is no reading, and an older reset time belongs to a round that is over.
            if (used is null || end - resetAt >= Moved) continue;
            bool next = resetAt - end >= Moved;
            bool over = at >= end && (next || resetAt is null || at >= resetAt);
            // OpenAI and Google move the reset time of an unused window on with every reading: it has not begun.
            bool turned = !counted && (over || next && !unused);
            marks[i] = turned || !next && !over && FilledUp(i);
            counted = !next && (counted || turned);
            most = marks[i] || next ? used.Value : Math.Max(most, used.Value);
            if (end is null || resetAt > end) end = resetAt;
            unused = most == 0;
        }
        return marks;

        bool FilledUp(int from)
        {
            // So shortly before the end it is the end itself, read by a clock that is a little behind.
            if (most - readings[from].Used < Filled || end - readings[from].At < StaysDown) return false;
            for (var i = from + 1; i < readings.Count; i++)
            {
                if (readings[i].Used is not { } later) continue;
                if (most - later < Filled) return false;
                if (readings[i].At - readings[from].At >= StaysDown) return true;
            }
            return false;
        }
    }
}
