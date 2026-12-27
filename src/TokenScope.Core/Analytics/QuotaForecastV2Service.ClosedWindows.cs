using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal sealed partial class QuotaForecastV2Service
{
    /// <summary>
    /// One calculation from kept rows. It takes the finished windows of an earlier one, or none, and hands on those
    /// that the next one can take. A calculation that finds them changed leaves a reason and no result.
    /// </summary>
    internal sealed class ForecastCycle
    {
        public ClosedWindows? Closed { get; init; }
        // Published order of the series. Kept rows are in time order.
        public IReadOnlyList<(string? Account, string Limit, string Window)> Series { get; init; } = [];
        // Rows before this instant are final. Null: this read has settled nothing new.
        public DateTimeOffset? Cut { get; init; }
        public ClosedWindows? Next { get; private set; }
        public string? Refused { get; private set; }
        public string? Failed { get; private set; }

        public QuotaForecastV2? Refuse(string reason)
        {
            Refused = reason;
            return null;
        }

        /// <summary>Hand on what <paramref name="close"/> makes. If it fails, this result stands and the next read is a whole one.</summary>
        public void Finish(Func<ClosedWindows?> close)
        {
            try
            {
                Next = close() ?? Closed;
            }
            catch (Exception error)
            {
                (Next, Failed) = (null, error.GetType().Name);
            }
        }
    }

    /// <summary>
    /// The finished windows of one account, without their rows. A window takes part by its resets: every reading up
    /// to the highest reset of a closed window belongs to one of them, every later one to an open window.
    /// </summary>
    internal sealed class ClosedWindows
    {
        internal sealed class Line
        {
            public List<QuotaRuler> Windows { get; init; } = [];
            public Dictionary<int, DateTimeOffset> Resets { get; init; } = [];
            public Dictionary<int, DateTimeOffset> Latest { get; init; } = [];
            public HashSet<(string Plan, int Minutes)> Resumed { get; init; } = [];
            // Resets named by the calls before From, in order.
            public DateTimeOffset[] Paired { get; init; } = [];
            // The last week of those calls, as the pace and the model rows read them.
            public PricedCall[] Priced { get; init; } = [];
            // Later calls that still belong to a closed window.
            public (QuotaRuler Window, ForecastCall Call)[] Echo { get; init; } = [];
            // Readings that took the plan of their reset.
            public int Resolved { get; init; }
        }

        // Rows before From belong to closed windows only.
        public required DateTimeOffset From { get; init; }
        public required DateTimeOffset Cut { get; init; }
        public required TimeSpan Tolerance { get; init; }
        public required string? Scope { get; init; }
        public required string[] Accounts { get; init; }
        public required bool Anonymous { get; init; }
        public required DateTimeOffset[] Gaps { get; init; }
        public required Dictionary<(string Limit, string Window), Line> Lines { get; init; }

        private DateTimeOffset Last => Lines.Values.SelectMany(line => line.Windows).Select(w => w.Last.At)
            .DefaultIfEmpty(DateTimeOffset.MinValue).Max();

        /// <summary>The readings of open windows. Null if a closed window was given another one.</summary>
        public ForecastReading[]? Open(ForecastReading[] readings)
        {
            var open = new ForecastReading[readings.Length];
            var count = 0;
            (string Limit, string Window, int Minutes) current = default;
            DateTimeOffset? last = null;
            foreach (var row in readings)
            {
                if (row.Minutes != current.Minutes || row.Limit != current.Limit || row.Window != current.Window)
                {
                    current = (row.Limit, row.Window, row.Minutes);
                    last = Lines.TryGetValue((row.Limit, row.Window), out var line)
                        && line.Resets.TryGetValue(row.Minutes, out var reset) ? reset : null;
                }
                if (last is null || row.Reset - last > Tolerance) open[count++] = row;
                else if (row.Reset > last || row.At >= Cut) return null;
            }
            return open[..count];
        }

        /// <summary>Whether the given gaps, in order, leave every closed window as it was.</summary>
        public bool Holds(DateTimeOffset[] gaps)
        {
            var last = Last;
            var count = 0;
            while (count < gaps.Length && gaps[count] <= last) count++;
            return gaps.AsSpan(0, count).SequenceEqual(Gaps);
        }

        /// <summary>
        /// Whether these open windows follow the closed ones of their series: later in time, in an order that
        /// does not depend on the closed rows, and out of reach of every call that is no longer kept.
        /// </summary>
        public bool Precede(Line? line, List<QuotaRuler> windows)
        {
            for (var i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (w.Start < From || w.First.At < From || i > 0 && w.First.At == windows[i - 1].First.At) return false;
                if (line is null) continue;
                if (line.Resumed.Contains((w.First.Plan, w.First.Minutes)) || Claims(line.Paired, w)) return false;
            }
            return true;
        }

        private bool Claims(DateTimeOffset[] paired, QuotaRuler window)
        {
            if (window.First.Window != "primary" || paired.Length == 0) return false;
            var next = Array.BinarySearch(paired, window.Reset - Tolerance);
            if (next < 0) next = ~next;
            return next < paired.Length && paired[next] <= window.Reset + Tolerance;
        }

        internal sealed record Series((string Limit, string Window) Key, List<QuotaRuler> Windows,
            IEnumerable<ForecastReading> Readings, PricedCall[] Priced);

        /// <summary>
        /// Close every window that ended two hours ago and whose rows are all before the cut, as far as the open
        /// ones allow. Null if this account's windows cannot be told apart by time and reset alone.
        /// </summary>
        public static ClosedWindows? Extend(ClosedWindows? closed, List<Series> lines, DateTimeOffset now, DateTimeOffset cut,
            TimeSpan tolerance, string? scope, string[] accounts, Func<DateTimeOffset, bool> anonymousBefore,
            Func<DateTimeOffset, DateTimeOffset[]> gapsSince, ClosedPool? pool)
        {
            // The order of several accounts names one that has no usual key.
            if (accounts.Length > 1 && !(scope is { Length: >= 10 } && scope.All(Uri.IsHexDigit))) return null;
            var quiet = now - TimeSpan.FromHours(2);
            if (cut < quiet) quiet = cut;
            var open = new HashSet<QuotaRuler>(ReferenceEqualityComparer.Instance);
            foreach (var line in lines)
            {
                var ended = line.Windows[^1].Reset <= quiet && lines.Exists(other => other.Windows[^1].Reset > now);
                foreach (var w in line.Windows)
                    if (!w.Closed && (w == line.Windows[^1] && !ended || w.Last.At >= quiet
                            || w.Calls.Count > 0 && w.Calls[^1].Call.At >= cut || HasEvidenceClocks(w))) open.Add(w);
            }
            if (open.Count == 0) return null;

            // An open window keeps every earlier one open that a later row
            // could still join. Repeat until none is left.
            var resets = new Dictionary<QuotaRuler, (DateTimeOffset First, DateTimeOffset Last)>(ReferenceEqualityComparer.Instance);
            foreach (var w in lines.SelectMany(line => line.Windows))
                if (!w.Closed) resets.Add(w, (w.Readings.Min(r => r.Reset), w.Readings.Max(r => r.Reset)));
            DateTimeOffset from;
            for (var count = -1; ;)
            {
                from = open.Min(static w => w.Calls.Count > 0 && w.Calls[0].Call.At < Begin(w) ? w.Calls[0].Call.At : Begin(w))
                    - 2 * tolerance;
                if (from > cut) from = cut;
                if (from < closed?.From) from = closed.From;
                if (count == open.Count) break;
                count = open.Count;
                foreach (var line in lines)
                    foreach (var w in line.Windows)
                        if (!w.Closed && !open.Contains(w) && (w.Start >= from || w.First.At >= from || line.Windows.Exists(
                                other => open.Contains(other) && other.First.Minutes == w.First.Minutes
                                    && resets[other].First - resets[w].Last <= tolerance)))
                            open.Add(w);
            }

            var next = new Dictionary<(string Limit, string Window), Line>();
            foreach (var line in lines)
            {
                var earlier = closed?.Lines.GetValueOrDefault(line.Key) ?? new Line();
                var finished = line.Windows.Where(w => !w.Closed && !open.Contains(w)).ToList();
                var highest = new Dictionary<int, DateTimeOffset>(earlier.Resets);
                var latest = new Dictionary<int, DateTimeOffset>(earlier.Latest);
                foreach (var w in finished)
                {
                    var (minutes, reset) = (w.First.Minutes, resets[w].Last);
                    if (!highest.TryGetValue(minutes, out var top) || reset > top) highest[minutes] = reset;
                    if (!latest.TryGetValue(minutes, out var last) || w.Last.At > last) latest[minutes] = w.Last.At;
                }
                // A plan is filled in for a whole window or not at all.
                var resolved = finished.Count == 0 ? 0 : line.Readings.Count(r => r.Plan == "unknown"
                        && highest.TryGetValue(r.Minutes, out var last) && r.Reset <= last)
                    - finished.Where(w => w.First.Plan == "unknown").Sum(w => w.Readings.Length);
                var before = Array.FindIndex(line.Priced, c => c.Call.At >= from);
                if (before < 0) before = line.Priced.Length;
                var gone = new ArraySegment<PricedCall>(line.Priced, 0, before);
                var item = new Line
                {
                    Resets = highest, Latest = latest, Resolved = earlier.Resolved + resolved,
                    Windows = [.. earlier.Windows, .. finished.Select((w, i) =>
                        w.Close(i == finished.Count - 1 ? CodexCapacityMeter.Rate(w) : null))],
                    Resumed = [.. earlier.Resumed, .. finished.Where(w => w.Resumed).Select(w => (w.First.Plan, w.First.Minutes))],
                    Paired = line.Key.Window != "primary" ? [] : [.. earlier.Paired
                        .Concat(gone.Select(c => c.Call.PairedReset).OfType<DateTimeOffset>()).Distinct().Order()],
                    Priced = [.. earlier.Priced.Concat(gone).Where(c => c.Call.At > now.AddDays(-7))]
                };
                var windows = item.Windows.Concat(line.Windows.Where(open.Contains)).ToList();
                var echo = new List<(QuotaRuler, ForecastCall)>();
                var index = 0;
                foreach (var priced in new ArraySegment<PricedCall>(line.Priced, before, line.Priced.Length - before))
                {
                    var (w, member) = Owner(windows, priced.Call, ref index, tolerance, replay: false);
                    if (member && w.Closed) echo.Add((w, priced.Call));
                }
                next.Add(line.Key, new()
                {
                    Resets = item.Resets, Latest = item.Latest, Resolved = item.Resolved, Windows = item.Windows,
                    Resumed = item.Resumed, Paired = item.Paired, Priced = item.Priced, Echo = [.. echo]
                });
            }
            // A later reading is read again, and by then its account can be known.
            var anonymous = anonymousBefore(from);
            var result = new ClosedWindows
            {
                From = from, Cut = cut, Tolerance = tolerance, Scope = scope, Accounts = accounts, Anonymous = anonymous,
                Gaps = [], Lines = next
            };
            // The next calculation makes the same checks. Do not hand on what
            // it could not use.
            foreach (var line in lines)
                if (!result.Precede(next[line.Key], line.Windows.Where(open.Contains).ToList())) return closed;
            var lastAt = result.Last;
            // A closed window needs its complete form no longer.
            if (pool is not null)
                foreach (var (key, entry) in pool.Windows.ToArray())
                    if (!open.Contains(entry.Ruler)) pool.Windows.Remove(key);
            return new()
            {
                From = from, Cut = cut, Tolerance = tolerance, Scope = scope, Accounts = accounts, Anonymous = anonymous,
                Gaps = [.. gapsSince(from).TakeWhile(gap => gap <= lastAt)], Lines = next
            };
        }

        private static DateTimeOffset Begin(QuotaRuler w) => w.Start < w.First.At ? w.Start : w.First.At;

        // Settlement times and corrected clocks come from replays only. Their
        // windows need the calls themselves.
        private static bool HasEvidenceClocks(QuotaRuler w) =>
            Array.Exists(w.Readings, r => r.ClockAmbiguous || r.EffectiveAt.HasValue || r.Earliest.HasValue || r.Latest.HasValue)
            || w.Calls.Exists(c => c.Call.ChargeEarliest.HasValue || c.Call.ChargeLatest.HasValue)
            || w.OpeningDebits.Length > 0;
    }
}
