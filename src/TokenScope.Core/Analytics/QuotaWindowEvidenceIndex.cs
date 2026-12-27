using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// Physical identity excludes the time the collector happened to find its first
/// observation. Historical span IDs include that time, so they are NOT window IDs.
/// Resolve explicit revisions at the origin before comparing overlapping captures.
/// </summary>
internal sealed class QuotaWindowEvidenceIndex
{
    private readonly Dictionary<(string Regime, string Window), CalibrationSpan> _byWindow = [];
    public CalibrationSpan[] Windows { get; }

    public QuotaWindowEvidenceIndex(CalibrationArchive archive, string stream, DateTimeOffset through)
    {
        var exact = archive.SpansAt(through).Where(s => s.Stream == stream && s.Kind == "window")
            .GroupBy(s => (s.Regime, s.Window)).Select(Choose);
        var resolved = new List<CalibrationSpan>();
        foreach (var group in exact.GroupBy(s => (s.Account, s.Plan, s.Limit, s.Regime, Pool: Pool(s))))
        {
            // A backfill can also change the *first* reset second. Only
            // overlap inside the same slot/duration and a non-chaining reset
            // cluster corroborates that two such keys denote the same window.
            var captures = group.OrderBy(s => s.Reset).ThenBy(s => s.Start).ToArray();
            for (int i = 0, end; i < captures.Length; i = end)
            {
                var first = captures[i];
                end = i + 1;
                while (end < captures.Length && captures[end].Reset - first.Reset <= archive.ResetTolerance &&
                       captures[end].Start < first.End && captures[end].End > first.Start) end++;
                var members = captures[i..end];
                var choice = Choose(members);
                resolved.Add(choice);
                foreach (var member in members) _byWindow[(member.Regime, member.Window)] = choice;
            }
        }
        Windows = resolved.OrderBy(s => s.End).ThenBy(s => s.Start)
            .ThenBy(s => s.Window, StringComparer.Ordinal).ToArray();
    }

    // Strip only the reset-second suffix from a recognized physical key;
    // opaque legacy keys must still compare by exact identity.
    private static string Pool(CalibrationSpan s)
    {
        var suffix = ":" + s.Regime;
        if (!s.Window.EndsWith(suffix, StringComparison.Ordinal)) return s.Window;
        var key = s.Window[..^suffix.Length];
        var cut = key.LastIndexOf(':');
        return cut > 0 && long.TryParse(key[(cut + 1)..], out _) ? key[..cut] : s.Window;
    }

    public string Resolve(string regime, string window) =>
        _byWindow.TryGetValue((regime, window), out var s) ? s.Window : window;

    // Prefer direct paired evidence, then the wider observed meter range,
    // then wider time coverage. A zero-point partial capture cannot replace
    // a paired full capture by arriving later. Do not add overlapping totals.
    internal static CalibrationSpan Choose(IEnumerable<CalibrationSpan> rows) => rows
        .OrderByDescending(s => s.Points)
        .ThenByDescending(s => s.After - s.Before)
        .ThenByDescending(s => s.End - s.Start)
        .ThenByDescending(s => s.Calls)
        .ThenBy(s => s.Runs)
        .ThenBy(s => s.Start)
        .ThenByDescending(s => s.Id == WindowId(s.Window))
        .ThenBy(s => s.Id, StringComparer.Ordinal).First();

    public static string WindowId(string window) => $"span:{window}:window";

    // Start is the first surviving observation, not a proven reset. A
    // signed origin can predate that observation after source rotation.
    public bool Contains(string regime, string window, DateTimeOffset from, DateTimeOffset to, bool signed = false) =>
        !_byWindow.TryGetValue((regime, window), out var span) || (signed || from >= span.Start) && to <= span.End;
}
