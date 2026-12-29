using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>Project each business quantity separately. Centers of different objectives are not a vector.</summary>
internal sealed class CodexJointProjection
{
    private readonly JointFit _fit;
    private readonly FrozenMeter[] _meters;
    private readonly string _reference;
    private readonly string[] _keys;

    public CodexJointProjection(IEnumerable<FrozenMeter> closed, FrozenMeter current)
    {
        // The owner has already selected only visible, closed windows in
        // this physical pool and regime. Their reset timestamps can overlap.
        _meters = [.. closed.Where(w => w.Source.Key != current.Source.Key), current];
        _keys = _meters.Select(x => x.Source.Key).ToArray();
        _reference = _meters.SelectMany(m => m.Usage).FirstOrDefault(x => x.Low > 0)?.Model ?? "(unobserved)";
        _fit = Solve();
    }

    private JointFit Solve()
    {
        // Exact elimination for unclocked accounts. If a window has no
        // guaranteed charged call and every positive lower reading can see
        // some positive expense, *any strictly positive direction* works:
        // set opening/offsets/gaps to zero and choose a sufficiently large
        // independent scale. Older windows then exclude no closed projection
        // endpoint, including the equal-cost scenario. This is not a marginal
        // intersection. If even one test fails we keep the joint system.
        if (_meters.Length > 1 && _meters.All(FreeDirection))
        {
            var names = _meters.SelectMany(m => m.Usage).Select(u => u.Model).Distinct()
                .ToDictionary(m => m, _ => 1d);
            return JointEstimator.Solve([_meters[^1].Expand(_reference)], names);
        }
        // A certified infeasible subset also rejects its full superset.
        // This checks the clock hypothesis, never declares a regime change.
        foreach (var meter in _meters)
        {
            if (meter.Source.Clock is not ("immediate" or "p95")) continue;
            var horizon = meter.Source.Clock == "p95" ? TimeSpan.FromSeconds(meter.LagP95!.Value) : TimeSpan.Zero;
            foreach (var family in meter.Readings.GroupBy(r => r.Family))
            {
                var rows = family.OrderBy(r => r.At).ToArray();
                var start = 0;
                JointReading? earlier = null;
                foreach (var later in rows)
                {
                    while (start < rows.Length && rows[start].At + horizon <= later.At)
                    {
                        var r = rows[start++];
                        if (r.Censor != "upper" && (earlier is null || r.Percent > earlier.Percent)) earlier = r;
                    }
                    if (earlier is null || earlier.Percent - later.Percent <= 1 || later.Censor == "lower") continue;
                    var subset = meter.Expand(_reference) with { Readings = [earlier, later] };
                    var witness = JointEstimator.Solve(subset);
                    if (witness is { Status: "infeasible", Proof.Status: "infeasible" }) return witness;
                }
            }
        }
        return JointEstimator.Solve(_meters.Select(m => m.Expand(_reference)).ToArray());
    }

    internal static bool FreeDirection(FrozenMeter meter)
    {
        if (meter.Source.Clock != "no_watermark" || meter.Usage.Any(u => u.Latest <= meter.Source.To))
            return false;
        var first = meter.Usage.Where(u => u.High is null or > 0).Select(u => u.Earliest)
            .DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        return meter.Readings.All(r => r.Percent == 0 || r.Censor == "upper" || r.Latest >= first);
    }

    internal static JointConflictRow[] Conflicts(IEnumerable<JointConstraint> rows, string[] keys) =>
        rows.Select(r => new JointConflictRow(r.Segment, r.Side, r.Reading?.At, r.Models, keys)).ToArray();

    internal static QuotaForecastV2 NoMeter(QuotaForecastV2 result)
    {
        var unknown = new Unavailable("no_official_readings", "没有可归入同一窗口的官方读数。");
        var target = new JointMixTargets(unknown, unknown, unknown, unknown, unknown, unknown);
        var model = new JointModelTargets(unknown, unknown, unknown);
        var pending = new JointRulerView("unresolved", "joint_c1", "(unobserved)", "unresolved",
            "unresolved", target, target, new Dictionary<string, double>(), [], 0, 0, 0, 0,
            new Unavailable("observations_missing", "尚无跳变配对。"), [], unknown.Detail);
        return result with
        {
            Ruler = result.Ruler with { Joint = pending },
            Models = result.Models.Select(m => m with
            {
                Joint = new("unresolved", unknown, unknown, unknown, model, model, 0, 0, unknown.Detail),
                KDiagnostic = unknown
            }).ToArray()
        };
    }

    private string Detail => _fit.Status switch
    {
        "infeasible" => "已证约束不相容，原因未定；未将冲突归给单个模型。",
        "unresolved" => "数值或时界待核，不能据此判定改制。",
        _ when _meters[^1].Source.Clock == "no_watermark" =>
            "没有已结算到哪一笔的官方水位，按可能已扣与必已扣分别给界；按卡价的整窗预测另列。",
        _ => "逐响应按发生日计价，同制度各窗共用计权方向，尺度独立。"
    };

    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    private JointValue Value(JointInterval? band, IReadOnlyList<string> models, string status, string extra = "")
    {
        var lo = Finite(band?.Low);
        var hi = Finite(band?.High);
        if (lo is > 0 && hi is > 0 && hi >= lo)
        {
            var ratio = lo.Value / hi.Value;
            return new(status, "compromise", lo, hi, lo.Value / (.5 + .5 * ratio),
                (1 - ratio) / (1 + ratio), models, _keys, "区间内的相对误差折中。" + extra);
        }
        var state = status is "infeasible" or "unresolved" ? status : "bound_only";
        var detail = state != "bound_only" ? Detail :
            hi == 0 ? "此目标在当前证据下为零。" :
            lo is > 0 ? "仅能给出下界。" : hi.HasValue ? "正下界未确定，仅能给出上界。" :
            "未得到正下界或有限上界。";
        return new(status, state, lo, hi, null, null, models, _keys, detail + extra);
    }

    private JointValue AsValue(JointTarget t)
    {
        var target = Value(t.Interval, t.Models, t.Status);
        return target with { Value = t.Value, RelativeError = t.RelativeError, PointStatus = t.PointStatus };
    }

    private object Direction(string name, bool inverse)
    {
        if (_fit.ReferenceStatus != "positive" || !_fit.Models.TryGetValue(name, out var model) ||
            model.Ratio is not { } ratio)
            return new Unavailable("no_closed_span", "参考点耗尚未证实为正，不能作除数。");
        var band = inverse ? ratio.Reciprocal() : ratio;
        return Value(band, [name, _reference], !double.IsFinite(band.High) ? "unbounded"
            : band.Low == 0 ? "zero_lower" : band.Low == band.High ? "identified" : "bounded");
    }

    private object Project(Dictionary<string, double> amounts, bool card, bool reciprocal = false,
        double multiplier = 1)
    {
        if (!_fit.IsFeasible || card && !_fit.CardCompatible)
            return Value(null, amounts.Keys.ToArray(), card && _fit.CardStatus == "incompatible"
                ? "infeasible" : _fit.Status == "infeasible" ? "infeasible" : "unresolved");
        if (amounts.Count == 0 || amounts.Any(x => !_fit.Models.ContainsKey(x.Key)))
            return new Unavailable("no_closed_span", "此构成含窗内没有可约束价值列的模型。");
        return AsValue(card ? _fit.CardProject(amounts, reciprocal, multiplier)
            : _fit.Project(amounts, reciprocal, multiplier));
    }

    // The primary estimator's display preference is not a constraint on
    // the joint fit. A stale cumulative reading can bound today's remaining
    // amount from above, but not guarantee that any of it is still left.
    internal readonly record struct Budget(double Low, double High, string Detail);

    internal static Budget Remaining(ForecastReading last, DateTimeOffset now, bool fall)
    {
        if (last.ClockAmbiguous || last.Earliest > last.Latest || QuotaEvidenceClock.Last(last) > now ||
            QuotaEvidenceClock.Seen(last) > now || QuotaFallBoundary.Cell.From(last) is not { } cell)
            return new(0, 100, "最近读数时界或量化格无法核实，余量只受 0 至 100 点的物理范围约束。");

        var current = QuotaEvidenceClock.First(last) == now;
        var censored = last.Censor == "lower" || last.Censor == "auto" && last.Used >= 100;
        var low = current && !censored && !fall ? 100 - cell.Upper : 0;
        var high = last.Censor == "upper" ? 100 : 100 - cell.Lower;
        var basis = fall ? "回落尚未确认，最近读数只作上界，旧制度边界另列" :
            censored ? "最近读数只给已耗下界" :
            !current ? "最近读数未证实有效至当前，不能保证仍有余量" :
            last.Censor == "upper" ? "最近读数只给已耗上界" : "按当前读数的量化格";
        return new((double)low, (double)high, $"{basis}，余量按 {low:G} 至 {high:G} 点计算。");
    }

    private static double Product(double rate, double points, double divisor, bool upper) =>
        (Q.From(rate) * Q.From(points) / Q.From(divisor)).Outward(upper);

    private object ProjectBudget(object value, Budget amount, double divisor = 1)
    {
        if (value is not JointValue q) return value;
        if (q.Status is "infeasible" or "unresolved") return q;
        if (amount.High == 0) return Value(new(0, 0), q.Models, "zero", amount.Detail);
        if (q.Low is null && q.High is null) return q;
        var lo = Product(q.Low ?? 0, amount.Low, divisor, false);
        var hi = q.High is { } h ? Product(h, amount.High, divisor, true) : double.PositiveInfinity;
        var status = !double.IsFinite(hi) ? "unbounded" : lo == 0 ? "zero_lower" :
            q.Status == "combined_only" ? q.Status : lo == hi ? "identified" : "bounded";
        return Value(new(lo, hi), q.Models, status, amount.Detail + "余量与速率分开传播，按外包展示。");
    }

    private static Unavailable NoClock() => new("idle", "该时段没有正向速度。");

    public QuotaForecastV2 Attach(QuotaForecastV2 snapshot, QuotaRuler window, PricedCall[] calls)
    {
        var current = _meters[^1];
        var now = snapshot.GeneratedAt;
        var left = Remaining(window.Last, now, window.Last.Used < window.High);
        // Keep a reset or missing-window fact, never the conditional
        // estimator's numeric endpoints, on all paths including both clocks.
        object Scale(object value, Budget budget, double divisor = 1) =>
            snapshot.Window.RemainingPoints is Unavailable gap ? gap : ProjectBudget(value, budget, divisor);
        var throughput = snapshot.Pace.Wall60m.TokensPerHour;
        var history = window.Calls.Where(c => c.Call.At <= current.Source.To).ToArray();
        var composition = history.Where(c => c.Included > 0).GroupBy(c => c.Call.Model)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Included!.Value));
        var total = composition.Values.Sum();
        var tokens = history.Sum(c => c.Call.Tokens);
        var known = total > 0 && history.All(c => c.Included.HasValue);
        var shares = known ? composition.ToDictionary(p => p.Key, p => p.Value / total) : [];
        object Missing(PricedCall[] items) => items.Length == 0
            ? new Unavailable("no_closed_span", "此窗还没有正向用量。")
            : new Unavailable(items.Any(c => c.Call.Tier == "unknown") ? "unknown_tier" : "unpriced",
                "本窗包含不确定价值，无法唯一指定当前价值份额。");

        object Hours(bool card, int hours)
        {
            var pace = calls.Where(c => c.Call.At > now.AddHours(-hours) && c.Call.At <= now).ToArray();
            if (pace.Length == 0) return NoClock();
            if (pace.Any(c => c.Included is null)) return Missing(pace);
            var velocity = pace.GroupBy(c => c.Call.Model)
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Included!.Value) / hours);
            return Scale(Project(velocity, card, true), left);
        }
        JointMixTargets Mix(bool card)
        {
            var coefficient = known ? Project(shares, card) : Missing(history);
            var units = known ? Project(shares, card, true) : Missing(history);
            var per = known ? Project(composition, card, true, tokens) : Missing(history);
            return new(coefficient, units, per, Scale(per, left), Hours(card, 1), Hours(card, 24));
        }

        ForecastModel Row(ForecastModel m)
        {
            var name = m.ModelId;
            var raw = history.Where(c => c.Call.Model == name).ToArray();
            var target = _fit.Models.GetValueOrDefault(name);
            var coef = target is null ? Value(null, [name], _fit.IsFeasible ? "unresolved" : _fit.Status)
                : AsValue(target.CoefficientTarget);
            var units = target is null ? coef : AsValue(target.UnitsTarget);
            JointModelTargets Model(bool card)
            {
                object per;
                if (raw.Length == 0)
                    per = new Unavailable("no_closed_span", "本模型尚无本窗构成，历史构成另列。");
                else if (m.UnitsPerMillionTokens is not Estimate { High: { } high, Low: > 0 } q)
                    per = Missing(raw);
                else
                {
                    per = Project(new() { [name] = q.Low }, card, true, 1e6);
                    if (q.Low != high && per is JointValue { Low: { } lower } v)
                        per = Value(new(Product(lower, q.Low, high, false), v.High ?? double.PositiveInfinity),
                            [name], v.High is null ? "unbounded" : lower == 0 ? "zero_lower" : "bounded",
                            "档位变化按全部可能价值外包。");
                }
                var remaining = Scale(per, left);
                return new(per, remaining, throughput > 0 ? Scale(per, left, throughput) : NoClock());
            }
            var cardText = _fit.CardStatus switch
            {
                "incompatible" => "；卡价与当前观测带不相容，仅作对照",
                "compatible" => "；卡价与当前观测带相容",
                _ => "；卡价相容性待核"
            };
            var values = Model(false);
            if (snapshot.Quality.Promoted.Any(p => p.ModelId == name) &&
                values.TokensPerPoint is JointValue { Value: { } v, Low: { } l, High: { } h } &&
                snapshot.Window.RemainingPoints is Estimate { Low: > 0, High: { } top } trial)
            {
                // Promotion certifies the unit estimate. Retain its existing
                // conditional trial at the reported balance even when the
                // current physical remainder is only bounded above. Never
                // write that trial back to either set of joint targets.
                var rl = l * trial.Low;
                var rh = h * top;
                var trialTokens = new Estimate(rl / (.5 + .5 * (rl / rh)), rl, rh);
                var card = new ForecastScenario("card", "按整窗卡价", m.TokensPerPoint, m.RemainingTokens,
                    m.HoursAtCurrentThroughput, QuotaForecastV2Service.ResetOrder(m.HoursAtCurrentThroughput,
                        snapshot.Pace.ResetInHours));
                m = m with
                {
                    TokensPerPoint = new Estimate(v, l, h), RemainingTokens = trialTokens,
                    HoursAtCurrentThroughput = throughput > 0 ? trialTokens.Scale(1 / throughput) : m.HoursAtCurrentThroughput,
                    Basis = "joint_target_calibrated", BasisText = "每点按同原点配对通过的联合投影；剩余和时长按最近读数试算，当前余量界另列。",
                    Scenarios = m.Scenarios.Any(x => x.Id == "card") ? m.Scenarios : [.. m.Scenarios, card]
                };
            }
            return m with
            {
                Joint = new(target?.Status ?? coef.Status, coef, Direction(name, false), units, values,
                    Model(true), target?.ConstraintCount ?? 0, target?.ShareRange ?? 0,
                    "混合池只观测总点；单项按冻结的模型构成投影。" + Detail),
                KDiagnostic = Direction(name, true),
                BasisText = m.BasisText + cardText
            };
        }
        var joint = new JointRulerView(_fit.Status, "joint_c1", _reference, _fit.ReferenceStatus,
            _fit.CardStatus, Mix(false), Mix(true), shares, _meters.Select(x => x.Source).ToArray(),
            _fit.ConstraintCount, _meters.Sum(m => m.Gaps.Length), _meters.Sum(m => m.ClockConflicts),
            current.LagCount, current.LagMax is { } max ? max
                : new Unavailable("observations_missing", "没有响应与跳变原生配对。"),
            Conflicts(_fit.Conflict, _keys), Detail);
        return snapshot with
        {
            Ruler = snapshot.Ruler with { Joint = joint, BasisText = snapshot.Ruler.BasisText + " " + Detail },
            Models = snapshot.Models.Select(Row).ToArray()
        };
    }

    public static string Outcome(double? low, double? high, double actualLow, double? actualHigh)
    {
        if (low is null) return "unresolved";
        if (high < actualLow || low > actualHigh) return "miss";
        return low <= actualLow && (high is null || high >= actualHigh) ? "hit" : "partial";
    }

    public JointScore Score(Dictionary<string, double> amounts, double actualLow, double? actualHigh,
        double card, double points, List<PairedError>? pairs)
    {
        var value = Project(amounts, false) as JointValue;
        if (value is null) return new("unresolved", "unresolved", null, null, null, null, "unresolved");
        if (pairs is not null && value.Value is { } prediction && _fit.ReferenceStatus == "positive")
            foreach (var name in amounts.Keys)
                if (Direction(name, true) is JointValue { Value: { } k, Low: { } lo, High: { } hi })
                    pairs.Add(new(name, Math.Abs(card / points - 1) * 100,
                        Math.Abs(prediction / points - 1) * 100, 100 / points, k, lo, hi));
        return new(value.Status, value.PointStatus, value.Low, value.High, value.Value, value.RelativeError,
            Outcome(value.Low, value.High, actualLow, actualHigh));
    }
}
