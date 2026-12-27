using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal static partial class OverviewHeroEstimates
{
    // One owner's weekly readings, already filtered and ordered by time, as time-ordered and non-overlapping cycles
    // for the one-way jump sweep. Only consecutive steps of one cycle can be priced, and never across an instant
    // added to gaps. Every rule below either leaves a step unpriced or keeps the level; none discards the round.
    //  - An instant that cannot be read (conflict, unusable row, an older reset than this round's) is a gap and
    //    nothing more. The level before it stays the baseline, so a plateau read again after it is no fresh start.
    //    So is a single instant under another reset between two instants of the round it displaced. If that reset
    //    comes back, its round began with that first instant. Until that is settled, no later call counts for either.
    //  - Until its first call a window has not begun, and its end moves along with the clock. It is one round, unless
    //    the end that it named has passed.
    //  - The resets of a cycle stay within one tolerance band, not a chain of them. A later reset chained to the
    //    last one (creep or drift) opens a cycle of the same round that keeps the level, as a gap would. So does one
    //    that is not chained if the level goes on in a window that had begun well before the last reading of this one.
    //    Any other is a new round, and its first reading opens it, as before.
    //  - Two rounds can end within the tolerance of each other when the meter is reset soon after it began. A window
    //    that began after the last reading of this one is another round, however close the two ends are.
    //  - Under another plan the percentage means another amount. Its readings end the round, unless a single one
    //    stands between two of this plan that go on.
    //  - 100 is clipped. Only a corroborated fall starts a lower trend. Skip brief stale reports from a
    //    different session. Other drops leave a gap, as does the first step above the previous peak after
    //    a confirmed fall. A return to an earlier plateau alone cannot supply another charge.
    private static List<OpenAiQuotaCycle> OpenAiCycles(ForecastReading[] readings, string plan, List<DateTimeOffset> gaps)
    {
        var cycles = new List<OpenAiQuotaCycle>();
        var witnesses = new HashSet<string>(StringComparer.Ordinal);
        ForecastReading? pendingFall = null, lastLevel = null;
        // The round read now, the one before it while only one instant speaks for the new one, and a new one that
        // was named once before the older window came back.
        OpenAiQuotaCycle? cycle = null, displaced = null, waiting = null;
        double level = -1, peak = -1;   // the meter now, and the highest it read in this round
        bool fell = false;              // it fell after it last rose above peak
        double displacedLevel = -1, displacedPeak = -1, waitingLevel = -1;
        bool displacedFell = false, young = false;
        DateTimeOffset back = default, foreign = default;
        int round = 0, foreigners = 0, since = 0;
        bool Usable(ForecastReading r) => !r.Break && !r.ClockAmbiguous && r.Used is >= 0 and <= 100
            && r.Reset > r.At && string.Equals(r.Plan, plan, StringComparison.OrdinalIgnoreCase);
        bool OtherPlan(ForecastReading r) => KnownOpenAiPlan(r.Plan) is { } named && named != plan;
        static bool Fits(OpenAiQuotaCycle c, DateTimeOffset low, DateTimeOffset high) =>
            (high > c.MaxReset ? high : c.MaxReset) - (low < c.MinReset ? low : c.MinReset) <= OpenAiSameResetTolerance;
        // Unless the percentage falls, the end has to move by more than it ever did in this cycle. Otherwise a loose
        // clock would look like a new window.
        bool Replaces(OpenAiQuotaCycle c, ForecastReading r, DateTimeOffset reset) =>
            BeganAfter(c.LastAt, c.MaxReset, reset, r.Minutes) && (r.Used < level || reset - c.MaxReset > c.MaxReset - c.MinReset);
        for (int i = 0; i < readings.Length;)
        {
            // Resolve the entire instant before collapsing plateaus. A flat
            // observation is evidence too, even if it creates no new step.
            int start = i;
            var row = readings[i++];
            var valid = Usable(row);
            var elsewhere = OtherPlan(row);
            var minReset = row.Reset;
            var maxReset = row.Reset;
            while (i < readings.Length && readings[i].At == row.At)
            {
                var peer = readings[i++];
                if (!Usable(peer) || peer.Used != row.Used) valid = false;
                if (!OtherPlan(peer)) elsewhere = false;
                if (peer.Reset < minReset) minReset = peer.Reset;
                if (peer.Reset > maxReset) maxReset = peer.Reset;
            }
            if (!valid || !SameOpenAiReset(minReset, maxReset))
            {
                gaps.Add(row.At);
                if (elsewhere)
                {
                    foreign = row.At;
                    foreigners++;
                }
                continue;
            }
            if (young && cycle is not null && displaced is not null && Fits(displaced, minReset, maxReset)
                && (cycle.Round != displaced.Round ? Off(displaced, minReset) < Off(cycle, minReset) : !Fits(cycle, minReset, maxReset)))
            {
                gaps.Add(cycle.FirstAt);
                cycles.RemoveAt(cycles.Count - 1);
                (waiting, waitingLevel, back, since) = (cycle.Round != displaced.Round ? cycle : null, level, row.At, 0);
                (cycle, level, peak, fell) = (displaced, displacedLevel, displacedPeak, displacedFell);
                witnesses.Clear();
                pendingFall = lastLevel = null;
                displaced = null;
            }
            young = false;
            var otherPlan = foreigners > 1 || foreigners == 1 && (cycle is null || row.Used < level);
            foreigners = 0;
            if (cycle is not null)
            {
                // An older window that ended close to this one is still an older window.
                var before = cycles.Count > 1 ? cycles[^2] : null;
                if (before is not null && before.Round != cycle.Round && Off(before, minReset) < Off(cycle, minReset))
                {
                    gaps.Add(row.At);
                    continue;
                }
                if (!cycle.Begun && !otherPlan && minReset > cycle.MinReset && row.At < cycle.MaxReset)
                    (cycle.MinReset, cycle.MaxReset) = (minReset, maxReset);
                var next = otherPlan || Replaces(cycle, row, minReset);
                if (!next && Fits(cycle, minReset, maxReset))
                {
                    if (minReset < cycle.MinReset) cycle.MinReset = minReset;
                    if (maxReset > cycle.MaxReset) cycle.MaxReset = maxReset;
                    cycle.LastReset = maxReset;
                }
                else if (!next && minReset < cycle.MinReset)
                {
                    gaps.Add(row.At);
                    continue;
                }
                else
                {
                    (displaced, displacedLevel, displacedPeak, displacedFell) = (cycle, level, peak, fell);
                    var chained = SameOpenAiReset(cycle.LastReset, minReset) && SameOpenAiReset(cycle.LastReset, maxReset);
                    var goesOn = level > 0 && row.Used >= level && minReset.AddMinutes(-row.Minutes) < cycle.LastAt - OpenAiSameResetTolerance;
                    if (next || !chained && !goesOn)
                    {
                        level = peak = -1;
                        fell = false;
                        round++;
                    }
                    cycle = null;
                }
            }
            if (cycle is null)
            {
                young = true;
                if (waiting is not null && level < 0 && (Fits(waiting, minReset, maxReset) || !waiting.Begun && minReset > waiting.MinReset))
                {
                    // It was no mistake: what named the older window in between was late.
                    displaced!.Steps.RemoveAll(s => s.At >= waiting.FirstAt);
                    gaps.Add(back);
                    cycle = waiting;
                    cycle.Round = round;
                    if (!cycle.Begun && minReset > cycle.MinReset) (cycle.MinReset, cycle.MaxReset) = (minReset, maxReset);
                    if (minReset < cycle.MinReset) cycle.MinReset = minReset;
                    if (maxReset > cycle.MaxReset) cycle.MaxReset = maxReset;
                    cycle.LastReset = maxReset;
                    level = peak = waitingLevel;
                    young = false;
                }
                waiting = null;
                cycle ??= new OpenAiQuotaCycle { FirstAt = row.At, MinReset = minReset, MaxReset = maxReset, LastReset = maxReset, Round = round };
                if (otherPlan) cycle.After = foreign;
                cycles.Add(cycle);
                witnesses.Clear();
                pendingFall = lastLevel = null;
            }
            cycle.LastAt = row.At;
            // A session reports the meter with a call. A poll reads it at any time, and names a window that begins now
            // as long as there was no call.
            cycle.Begun |= row.Used > 0 || row.Source != "codex_app_server"
                || minReset.AddMinutes(-row.Minutes) < row.At.AddMinutes(-5);
            // Late words about an older window are few. If it is still read after that, the new one was a mistake.
            if (waiting is not null && ++since > 4) waiting = null;
            var used = row.Used;
            // Different sessions can receive the same meter value at
            // different times. A lower value from a session that has never
            // seen this plateau cannot move the start of a measured step
            // if the exact level returns within one corroboration interval.
            if (!fell && used < level && level < 100 && witnesses.Count > 0 &&
                ResumesPlateau(start, level, cycle, out var resume))
            {
                i = resume;
                continue;
            }
            if (used < level)
            {
                gaps.Add(row.At);
                // A reading below the high is not itself a new baseline.
                // Require corroboration from the pool or a session which saw
                // the high, as in QuotaRuler. A rebound alone is not a debit.
                var poll = row.Source == "codex_app_server";
                if (!poll && (string.IsNullOrEmpty(row.Session) || !witnesses.Contains(row.Session))) continue;
                if (level - used < 2)
                {
                    pendingFall = null;
                    continue;
                }
                var earliest = QuotaEvidenceClock.First(row);
                if (earliest is null && row.Latest.HasValue) continue;
                if (lastLevel is not null && (earliest <= QuotaEvidenceClock.Last(lastLevel) ||
                    row.SnapshotKey is not null && row.SnapshotKey == lastLevel.SnapshotKey)) continue;
                if (pendingFall is not { } trigger)
                {
                    pendingFall = row;
                    continue;
                }
                if (row.At <= trigger.At || earliest <= QuotaEvidenceClock.Last(trigger) ||
                    row.SnapshotKey is not null && row.SnapshotKey == trigger.SnapshotKey) continue;
                if (!poll && row.Session == trigger.Session &&
                    (earliest is null || earliest - QuotaEvidenceClock.Last(trigger) < TimeSpan.FromMinutes(1))) continue;
            }
            pendingFall = null;
            lastLevel = row;
            if (used != level) witnesses.Clear();
            for (int j = start; j < i; j++)
            {
                if (readings[j].Source == "codex_app_server") witnesses.Add("app_server");
                else if (readings[j].Session is { Length: > 0 } session) witnesses.Add(session);
            }
            if (used >= 100)
            {
                level = peak = 100;
                cycle.FullAt ??= row.At;
            }
            else if (used < level)
            {
                cycle.Steps.Add((row.At, used));
                level = used;
                fell = true;
            }
            else if (used > level)
            {
                if (fell && used > peak)
                {
                    gaps.Add(row.At);
                    fell = false;
                }
                cycle.Steps.Add((row.At, used));
                level = used;
                if (used > peak) peak = used;
            }
        }
        if (waiting is not null) cycles[^1].Until = waiting.FirstAt;
        return cycles;

        bool ResumesPlateau(int first, double plateau, OpenAiQuotaCycle current, out int resume)
        {
            resume = first;
            for (int j = first; j < readings.Length; j++)
            {
                var r = readings[j];
                if (r.At - readings[first].At >= TimeSpan.FromMinutes(1) ||
                    !Usable(r) || !Fits(current, r.Reset, r.Reset)) return false;
                if (r.Used >= plateau)
                {
                    if (j == first || r.Used != plateau || r.At == readings[j - 1].At) return false;
                    for (int other = j + 1; other < readings.Length && readings[other].At == r.At; other++)
                        if (!Usable(readings[other]) || readings[other].Used != plateau ||
                            !Fits(current, readings[other].Reset, readings[other].Reset)) return false;
                    resume = j;
                    return true;
                }
                if (r.Source != "codex_rollout" || string.IsNullOrEmpty(r.Session) ||
                    witnesses.Contains(r.Session)) return false;
            }
            return false;
        }
    }
}
