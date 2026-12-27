using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// Presentation only. A competing explanation is never passed to the
/// regime detector, the paired integral, the LP or the calibration journal.
/// </summary>
internal static class QuotaChangeScenarios
{
    public static RulerChange Describe(QuotaRuler window, RulerChange decision, DateTimeOffset now,
        QuotaChanges? decisions)
    {
        if (decision is { Basis: "H2", State: "confirmed" })
        {
            if (decision.To is not null) return decision;
            var sum = window.Through(now);
            var detail = window.PairedStart(now) is { } start
                ? $"按回落后 {start:MM-dd HH:mm:ss} UTC 起的两端首跳配对，{sum.Units:G9} 单位 ÷ {sum.Points:G} 点。"
                : sum.Points > 0 ? "回落时已经处于某个刻度内，首段只给暂估，待下一次上涨核对。"
                : "回落后尚无可配对的上涨。";
            return decision with
            {
                To = sum.Points > 0 ? sum.Quantized() :
                    new Unavailable("no_closed_span", "回落已复读，但不能确定跨界调用已扣多少。"),
                Kind = "undetermined",
                Text = "已复读到同窗回落；跨界扣费时界或计权未核实，不能由读数比直接换算额度。" + detail
            };
        }

        if (window.High >= 100) return decision;
        var unresolvedRise = decision is { Basis: "H3", State: "undetermined" };
        var blockCandidate = decision is { Level: "L2", State: "candidate" or "composition" };
        if (!unresolvedRise && !blockCandidate && decision.State != "none") return decision;
        if (window.Last.Used < window.High && PendingFall(window, now) is { } fall)
        {
            var rise = unresolvedRise ? decision :
                (blockCandidate ? decisions?.At(now, basis: "H3")?.Change : null) ?? PendingRise(window);
            var display = blockCandidate ? fall with { L2Candidate = decision } : fall;
            return rise is { Basis: "H3", State: "undetermined" } ? display with
            {
                RelatedChange = rise with { RelatedChange = null },
                Text = fall.Text + " 此前的上涨仍未判定：" + rise.Text
            } : display;
        }
        return unresolvedRise || blockCandidate ? decision : PendingRise(window) ?? decision;
    }

    // A corroborated reading fall may still have no measurable scale.
    // Keep its conditional carry separate from To and the primary estimate.
    public static ForecastValue? EntryContrast(QuotaRuler? previous, QuotaRuler? current, RulerChange change)
    {
        if (change is not { State: "confirmed", Basis: "H2", Kind: "undetermined", From: Estimate prior } ||
            previous is null || current is null || current.PairedStart(current.Last.At) is not null ||
            previous.Jumps.Count == 0) return null;
        var high = previous.Readings.Last(r => Math.Floor(r.Used) == previous.High);
        return Carry(current, prior, previous.Jumps[^1].To, high, current.First, previous);
    }

    public static RulerChange WithPace(RulerChange change, ForecastPace pace, ForecastValue remaining,
        ForecastValue? entry)
    {
        // An unresolved fall has two different remaining budgets. Its
        // comparison is built after the price and model scenarios exist.
        if (change is { Basis: "H2", State: "conflict" }) return change;
        if (change.Kind != "undetermined" || change.Basis is not ("H2" or "H3") ||
            remaining is not Estimate { Value: > 0 } left) return change;
        string Alternative(ForecastValue? value, string label)
        {
            if (value is not Estimate { Value: > 0 } scale) return "";
            string Rate(WallPace wall, string duration)
            {
                if (wall.UnitsPerHour is not > 0) return "";
                var rate = wall.UnitsPerHour.Value / scale.Value;
                return $"；{duration} {rate:G4} 点/小时、约 {left.Value / rate:G4} 小时";
            }
            return $" {label}（同按剩余 {left.Value:G} 点）{scale.Value:G7} 单位/点" +
                Rate(pace.Wall60m, "60 分钟") + Rate(pace.Wall24h, "24 小时") + "。";
        }
        return change with { Text = change.Text +
            Alternative(change.From, "沿用原标尺") + Alternative(entry ?? change.To,
                entry is null ? "按调整情景" : "若累计消耗保留，按跨界可能扣费范围换算") };
    }

    // An unfamiliar thread has not witnessed the old high. Its lower value
    // is retained without treating it as a same-source H2 confirmation.
    private static RulerChange? PendingFall(QuotaRuler w, DateTimeOffset now)
    {
        var high = Array.FindLastIndex(w.Readings, r => r.Used >= w.High);
        if (high < 0) return null;
        var index = Array.FindIndex(w.Readings, high + 1,
            r => r.At > w.Readings[high].At && r.Used <= w.High - 2 && !r.ClockAmbiguous);
        if (index < 0) return null;
        var low = w.Readings[index];
        var prior = w.Through(w.Readings[high].At);
        var activity = w.Calls.Where(c => c.Call.At > w.Readings[high].At && c.Call.At <= now)
            .Select(c => (DateTimeOffset?)c.Call.At).FirstOrDefault();
        // A verified meter pair also bounds points when there is no
        // local price or recent response. Do not upgrade anonymous stale
        // values to a same-source trigger or a change event.
        var samePool = !string.IsNullOrWhiteSpace(low.Account) && low.Account == w.Readings[high].Account;
        if (!samePool && (prior.Points == 0 || activity is null)) return null;
        var seenAt = w.Meter.KnownThrough(low.At);
        if (activity > seenAt) seenAt = activity.Value;
        ForecastValue old = prior.Points > 0 ? prior.Quantized()
            : new Unavailable("no_closed_span", "高位前没有可配对的计价跨度。");
        var hypothesis = old is Estimate previous
            ? Carry(w, previous, w.Jumps.Last(j => j.To <= w.Readings[high].At).To, w.Readings[high], low)
            : old;
        var explanation = hypothesis is Unavailable missing ? missing.Detail :
            "若原累计消耗继续有效，跨界调用按可能已扣范围换算。";

        // Only a conditional contrast uses the new stream. Compare two
        // upward first crossings, not the arbitrary phase of the lower tick.
        var next = low;
        ForecastReading? start = null;
        for (var i = index + 1; i < w.Readings.Length; i++)
        {
            var r = w.Readings[i];
            if (QuotaEvidenceClock.Seen(r) > now || r.ClockAmbiguous || r.At <= next.At ||
                Math.Floor(r.Used) <= Math.Floor(next.Used) || r.Used >= w.High ||
                (r.Family ?? r.Source) != (low.Family ?? low.Source) || r.Rounding != low.Rounding ||
                (r.Step ?? 1) != (low.Step ?? 1)) continue;
            next = r;
            start ??= r;
        }
        if (start is not null && next.Used > start.Used &&
            !w.GapTimes.Any(t => t > start.At && t <= next.At))
        {
            var cursor = new QuotaChargeCursor(w);
            cursor.Through(start, out _);
            var calls = cursor.Through(next, out var overlap);
            if (!overlap && calls.Count > 0 && calls.All(c => c.Included > 0))
            {
                var units = calls.Sum(c => c.Included!.Value);
                var delta = Math.Floor(next.Used) - Math.Floor(start.Used);
                hypothesis = new RulerSum(units, delta, calls.Count, 0, 1).Quantized();
                explanation = $"若低读数有效，按后续 {Math.Floor(start.Used):G}→{Math.Floor(next.Used):G} 两次首跳的卡价情景：" +
                    $"{units:G9} 单位 ÷ {delta:G} 点。";
            }
        }
        return new("L1", "conflict", old, hypothesis, seenAt, low.Used, "H2",
            $"同窗 {w.High:G}→{low.Used:G}，尚无合格的同源回落确认，原标尺不切换。" +
            explanation) { Kind = "undetermined" };
    }

    // A local call at the right endpoint is not evidence of a settled
    // charge. The observed interval and the earlier pricing interval have
    // different left endpoints. Charge every call in the latter exactly once.
    private static RulerChange? PendingRise(QuotaRuler w)
    {
        for (var i = w.Jumps.Count - 1; i >= 0; i--)
        {
            var j = w.Jumps[i];
            if (j.Points < 2 || j.Reason is not null || j.Y >= 100 || j.HasJointUpperBound) continue;
            var before = w.Through(j.From);
            if (before.Points == 0) continue;
            var prior = before.Quantized();
            if (w.Meter.JumpBounds(j) is not { } pair) continue;
            var (start, end, lower) = pair;
            var residual = lower - j.Units / prior.Low;
            if (residual < 1) continue;
            // These counts describe local activity, not charge membership.
            var inside = w.Calls.Count(c => c.Call.At > start.At && c.Call.At < end.At);
            var atEnd = w.Calls.Count(c => c.Call.At == end.At);
            var hypothesis = Carry(w, prior, j.From, start, end);
            return new("L1", "undetermined", prior, hypothesis, w.Meter.KnownThrough(end.At), end.Used, "H3",
                $"{start.Used:G}→{end.Used:G} 点，相隔 {(end.At - start.At).TotalHours:F4} 小时，" +
                $"两读数之间 {inside} 次本机调用，末端同刻 {atEnd} 次。" +
                $"若上一首跳前已结清，计入整个配对跨度的 {j.Units:G9} 单位并扣除取整，" +
                $"原标尺下仍有 {residual:F2} 点未解释。缺少确定结算范围，可能是此前扣费延后、外部消耗或额度下调，" +
                "主值保留整窗卡价情景，不把跃升归给外部。") { Kind = "undetermined" };
        }
        return null;
    }

    // Explicit card continuity hypothesis: assume that the paired prefix
    // explains the earlier high, then include each later local response in
    // [0, card] unless a hard bracket proves it settled. With no hard clock
    // this is a scenario, never an observed ratio or change certificate.
    private static ForecastValue Carry(QuotaRuler w, Estimate prior, DateTimeOffset crossing,
        ForecastReading from, ForecastReading to, QuotaRuler? previous = null)
    {
        // At an H2 split, the incoming carry is already a subset of the
        // old ledger. Consult the previous ledger or its carry, never both.
        var source = previous is null ? w.OpeningDebits.AsEnumerable()
            : previous.OpeningDebits.Concat(previous.Calls);
        var calls = source.Concat(w.Calls)
            .Where(c => c.Call.At <= to.At && (c.Call.ChargeEarliest ?? c.Call.At) <= QuotaEvidenceClock.Last(to) &&
                (c.Call.At > crossing || c.Call.ChargeLatest > crossing || c.Call.ChargeEarliest > crossing)).ToArray();
        if (calls.Any(c => !c.Included.HasValue) ||
            (previous?.GapTimes ?? []).Concat(w.GapTimes).Any(t => t > crossing && t <= to.At))
            return new Unavailable("no_closed_span", "跨界有未定价调用或采集缺口，不能换算延续情景。");
        var down = from.Step ?? 1;
        var up = to.Step ?? 1;
        if (from.Used <= down || to.Used <= up || prior.High is null)
            return new Unavailable("no_closed_span", "量化带包含零，不能推出有限的延续情景。");
        var guaranteed = calls.Where(c => (c.Call.ChargeEarliest ?? c.Call.At) > crossing &&
                c.Call.ChargeLatest <= QuotaEvidenceClock.First(to))
            .Sum(c => c.Included!.Value);
        var possible = calls.Sum(c => c.Included!.Value);
        var low = (prior.Low * (from.Used - down) + guaranteed) / (to.Used + up);
        var high = (prior.High.Value * (from.Used + down) + possible) / (to.Used - up);
        return new Estimate(2 * low / (1 + low / high), low, high);
    }
}
