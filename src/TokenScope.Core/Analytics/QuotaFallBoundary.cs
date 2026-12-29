using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// A-24 is a readout of two hypotheses, not a detector. Keep reported
/// percentages, estimates per point, bindings and frozen scores untouched.
/// </summary>
internal static class QuotaFallBoundary
{
    private static Unavailable Missing(string detail) => new("observations_missing", detail);

    // All values here are percentage points, including the source's step.
    // Unlike the display preference, unknown rounding has both outer faces.
    internal readonly record struct Cell(ForecastReading Reading, decimal Value, decimal Step)
    {
        public decimal Lower => Math.Max(0, Value - (Reading.Rounding switch
        {
            "floor" => 0, "round" => Step / 2, _ => Step
        }));

        public decimal Upper => Math.Min(100, Value + (Reading.Rounding switch
        {
            "ceil" => 0, "round" => Step / 2, _ => Step
        }));

        public static Cell? From(ForecastReading r)
        {
            if (!double.IsFinite(r.Used) || r.Used is < 0 or > 100 ||
                r.Rounding is not ("unknown" or "floor" or "ceil" or "round") ||
                r.Step is { } delta && (!double.IsFinite(delta) || delta <= 0 || delta > 100)) return null;
            var used = (decimal)r.Used;
            decimal step;
            if (r.Step is { } explicitStep) step = (decimal)explicitStep;
            else
            {
                var digits = (decimal.GetBits(used)[3] >> 16) & 0xff;
                step = new decimal(1, 0, 0, false, (byte)digits);
            }
            return step > 0 && used % step == 0 ? new(r, used, step) : null;
        }
    }

    public static QuotaForecastV2 Attach(QuotaForecastV2 snapshot, QuotaRuler window)
    {
        var change = snapshot.Ruler.Change;
        if (change is not { Basis: "H2", State: "conflict" } ||
            snapshot.Window.Phase is not ("active" or "stale") ||
            window.Last.Used >= 100 || window.High >= 100) return snapshot;

        var latest = window.Last;
        var now = snapshot.GeneratedAt;
        // The caller has already partitioned reset clusters. Untagged history
        // does not prove the two readings were drawn from one account.
        bool SamePool(ForecastReading r) => !string.IsNullOrWhiteSpace(latest.Account) &&
            r.Account == latest.Account && r.Limit == latest.Limit && r.Plan == latest.Plan &&
            r.Minutes == latest.Minutes && r.Window == latest.Window && QuotaEvidenceClock.Seen(r) <= now;
        var high = window.Readings.MaxBy(r => r.Used)!;
        var pool = window.Readings.Where(SamePool).ToArray();
        var missingPool = !pool.Any(r => r.Used == high.Used)
            ? Missing("高位和最近读数缺少同一账户、同一额度池的证据。") : null;
        bool ValidClock(ForecastReading r) => !r.ClockAmbiguous && !(r.Earliest > r.Latest) &&
            !(r.EffectiveAt > now) && !(r.Latest > now) && !(r.Earliest > r.At);
        var usable = pool.Where(ValidClock).Select(Cell.From).OfType<Cell>().ToArray();
        // A missing high must never fall through to the low reading itself.
        var highCell = usable.Where(c => c.Reading.Used == high.Used && c.Reading.Censor != "upper")
            .OrderByDescending(c => c.Lower).FirstOrDefault();
        if (highCell.Reading is not null) high = highCell.Reading;
        var gap = missingPool ?? (highCell.Reading is null || !ValidClock(latest)
            ? Missing("高位的量化下端或快照时序无法核实。") : null);
        object lower = (object?)gap ?? (double)highCell.Lower;
        var incompatible = false;
        var lag = gap ?? RequiredLag(usable, out incompatible);
        // The observed high stays a fact even if a separately documented
        // snapshot order rules out the stable-regime hypothesis.
        if (incompatible) gap = (Unavailable)lag;

        object limit = (object?)gap ?? (double)(100 - highCell.Lower);
        var low = Cell.From(latest);
        ForecastValue remaining = low is { } cell && latest.Censor is "none" or "auto" && ValidClock(latest)
            ? new Estimate(100 - latest.Used, (double)(100 - cell.Upper), (double)(100 - cell.Lower))
            : Missing("最近读数没有可核对的双侧量化范围。");
        var oldUnits = Upper(limit, change.From);
        var lowUnits = missingPool ?? remaining.Times(change.To ?? Missing("没有低位有效时的每点标尺。"));
        var pace = snapshot.Pace;
        var oldPool = new OldPoolLimit(limit, UpperHours(oldUnits, pace.Wall60m, false),
            UpperHours(oldUnits, pace.Wall24h, false));
        var lowPool = new LowPoolEstimate(remaining, Hours(lowUnits, pace.Wall60m, false),
            Hours(lowUnits, pace.Wall24h, false));
        const string explanation = "主表剩余和时长按最近读数试算，不是旧制度的已核余量。";
        var detail = explanation + Describe(high, latest, oldPool, lowPool, lag);
        var boundary = new FallBoundary(high.Used, high.At.ToUniversalTime(), lower, lag, oldPool, lowPool, detail);
        return snapshot with
        {
            Ruler = snapshot.Ruler with
            {
                Change = change with { Boundary = boundary, Text = change.Text + " " + detail },
                BasisText = snapshot.Ruler.BasisText + " " + explanation
            },
            Models = snapshot.Models.Select(m => Model(m, boundary, pace, missingPool, explanation)).ToArray()
        };
    }

    // Within one quantizer h - q > step forces e_low < e_high even for
    // closed rounding bands. e_high <= t_high; therefore the low snapshot
    // MUST be strictly older than t_low - t_high. Equal edges do not count.
    // Earlier record highs suffice; repeated low plateaus are all examined.
    private static object RequiredLag(IEnumerable<Cell> cells, out bool incompatible)
    {
        incompatible = false;
        var fronts = new Dictionary<(string Family, string Mode, decimal Step), List<Cell>>();
        RequiredSnapshotAge? strongest = null;
        foreach (var cell in cells)
        {
            var r = cell.Reading;
            var key = (r.Family ?? r.Source, r.Rounding, cell.Step);
            if (!fronts.TryGetValue(key, out var highs)) fronts[key] = highs = [];
            if (r.Censor != "lower")
            {
                var lo = 0;
                var hi = highs.Count;
                while (lo < hi)
                {
                    var mid = lo + (hi - lo) / 2;
                    if (highs[mid].Value > cell.Value + cell.Step) hi = mid;
                    else lo = mid + 1;
                }
                if (lo < highs.Count)
                {
                    var h = highs[lo].Reading;
                    if ((r.EffectiveAt ?? r.Earliest) >= (h.EffectiveAt ?? h.Latest ?? h.At))
                    {
                        incompatible = true;
                        return Missing("低位有效时间不早于高位，旧制度稳定与这对读数不相容，仍需同源确认。");
                    }
                    var seconds = (r.At - h.At).TotalSeconds;
                    if (seconds > (strongest?.GreaterThanSeconds ?? 0))
                        strongest = new(seconds, h.Used, h.At.ToUniversalTime(), r.Used, r.At.ToUniversalTime());
                }
            }
            if (r.Censor != "upper" && (highs.Count == 0 || highs[^1].Value < cell.Value)) highs.Add(cell);
        }
        return (object?)strongest ?? Missing("未找到同一量化族、刻度带严格分离的先高后低读数。");
    }

    private static object Upper(object limit, ForecastValue? perPoint)
    {
        if (limit is Unavailable) return limit;
        if (perPoint is Unavailable missing) return missing;
        return perPoint is Estimate { Value: > 0 } rate ? (double)limit * rate.Value
            : Missing("缺少注明条件的每点换算值。");
    }

    private static ForecastValue Hours(ForecastValue amount, WallPace wall, bool tokens)
    {
        if (amount is Unavailable) return amount;
        var rate = tokens ? wall.TokensPerHour : wall.UnitsPerHour;
        if (rate > 0) return amount.Scale(1 / rate.Value);
        if (!tokens && wall.UnitsPerHour is null && wall.HoursToExhaustion is Unavailable reason) return reason;
        return wall.TokensPerHour == 0 ? new Unavailable("idle", "该时段无本机调用，不能外推同速时长。")
            : new Unavailable("unpriced", "该时段没有可核对的正套餐单位速率。");
    }

    private static object UpperHours(object budget, WallPace wall, bool tokens)
    {
        if (budget is not double value) return budget;
        var result = Hours(Estimate.Exact(value), wall, tokens);
        return result is Estimate e ? e.Value : result;
    }

    private static ForecastModel Model(ForecastModel model, FallBoundary boundary, ForecastPace pace,
        Unavailable? missingPool, string explanation)
    {
        var scenarios = model.Scenarios.ToArray();
        var old = scenarios.FirstOrDefault(x => x.Id == "unchanged");
        var low = scenarios.FirstOrDefault(x => x.Id == "recent_scale");
        var priceGap = model.TierMix.Unknown > 0
            ? new Unavailable("unknown_tier", "模型构成中有未知速度档。")
            : new Unavailable("unpriced", "模型缺少可核对的同口径价格。");
        var upper = Upper(boundary.Old.RemainingPointsUpper, old?.TokensPerPoint ?? priceGap);
        var balance = missingPool ?? boundary.Low.RemainingPoints.Times(low?.TokensPerPoint ?? priceGap);
        var oldModel = new OldModelLimit(upper, UpperHours(upper, pace.Wall60m, true),
            UpperHours(upper, pace.Wall24h, true));
        var lowModel = new LowModelEstimate(balance, Hours(balance, pace.Wall60m, true),
            Hours(balance, pace.Wall24h, true));
        for (var i = 0; i < scenarios.Length; i++)
        {
            if (scenarios[i].Id == "recent_scale")
                scenarios[i] = missingPool is not null
                    ? scenarios[i] with { Label = "固定最近读数余量换尺试算（同池未核实）" }
                    : scenarios[i] with
                    {
                        RemainingTokens = balance, Hours = lowModel.Hours60m,
                        ResetOrder = QuotaForecastV2Service.ResetOrder(lowModel.Hours60m, pace.ResetInHours)
                    };
        }
        return model with
        {
            Scenarios = scenarios, Boundary = new(oldModel, lowModel), BasisText = model.BasisText + " " + explanation
        };
    }

    private static string Describe(ForecastReading high, ForecastReading latest, OldPoolLimit old,
        LowPoolEstimate low, object lag)
    {
        static string UpperTime(double hours)
        {
            var hundredths = Math.Ceiling(hours * 100);
            // A floating multiply can land exactly on the preceding integer.
            if (hundredths / 100 < hours) hundredths++;
            return FormattableString.Invariant($"至多 {hundredths / 100:F2} 小时");
        }
        string Time(object value) => value switch
        {
            double h => UpperTime(h),
            Estimate e => $"约 {e.Value:F2} 小时",
            Unavailable u => "：" + u.Detail.TrimEnd('。'),
            _ => throw new InvalidOperationException()
        };
        string Clocks(object one, object day) => one is Unavailable u && u.Equals(day)
            ? $"60 分钟和 24 小时速度均无法换算：{u.Detail}"
            : $"按 60 分钟速度{Time(one)}，按 24 小时速度{Time(day)}。";
        var first = old.RemainingPointsUpper is double limit
            ? $"同池曾报 {high.Used:G}%，若旧制度稳定且累计不回退，至多余 {limit:G} 点；固定原标尺，" +
              Clocks(old.Hours60mUpper, old.Hours24hUpper)
            : ((Unavailable)old.RemainingPointsUpper).Detail;
        var second = low.RemainingPoints is Estimate reading
            ? $"若最近读数 {latest.Used:G}% 有效，按余 {reading.Value:G} 点和低位标尺试算，" +
              Clocks(low.Hours60m, low.Hours24h)
            : ((Unavailable)low.RemainingPoints).Detail;
        if (lag is not RequiredSnapshotAge age)
            return first + second + (old.RemainingPointsUpper is double ? ((Unavailable)lag).Detail : "");
        // The necessary age is a strict LOWER bound. Truncate a
        // sub-millisecond tail using ticks, never round it upward.
        var d = age.LowAt - age.HighAt;
        var seconds = d.Seconds + d.Milliseconds / 1000m;
        return first + second +
            FormattableString.Invariant($"旧制度要求至少一条额度快照滞后超过 {d.Ticks / TimeSpan.TicksPerHour} 小时 {d.Minutes} 分 {seconds:0.###} 秒") +
            $"（{age.HighAt:MM-dd HH:mm:ss.FFFFFFF} 报 {age.HighPercent:G}%，{age.LowAt:MM-dd HH:mm:ss.FFFFFFF} 报 {age.LowPercent:G}%，UTC）。" +
            "这是必要下界，不是结算时限，也不证明已改制。";
    }
}
