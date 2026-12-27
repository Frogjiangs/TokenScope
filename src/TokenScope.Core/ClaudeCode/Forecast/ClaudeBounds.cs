using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode.Forecast;

// Internal endpoints may be infinite; no non-finite number crosses the HTTP boundary.
// A point in an observed/card scenario and a minimax point have different meanings.
internal readonly record struct ClaudeBand(double Low, double High, double? Center = null,
    string State = "bounded", string Detail = "计量与去向可行界", string Reason = "observations_missing")
{
    internal bool Missing => State is "unresolved" or "not_applicable" or "infeasible";
    internal bool Empty => State == "infeasible";
    internal double? Upper => double.IsFinite(High) ? High : null;
    internal Estimate? Estimate => !Missing && Center is { } n && double.IsFinite(n) ? new(n, Low, Upper) : null;
    internal static ClaudeBand Exact(double value) => new(value, value, value, value == 0 ? "zero" : "identified");
    internal static ClaudeBand Absent(string detail, string reason = "observations_missing", string state = "unresolved") =>
        new(0, double.PositiveInfinity, null, state, detail, reason);
    internal static ClaudeBand Unknown => new(0, double.PositiveInfinity, Detail: "本池尚无独立尺度");
    internal static ClaudeBand NoWindow => Absent("本池未生效或没有当前读数", "no_official_readings");
    internal static ClaudeBand Idle => Absent("该期限未观察到消耗", "idle");
    internal static ClaudeBand NoPair => Absent("缺本池同制度的有效报告配对", "no_closed_span");
    internal static ClaudeBand From(Estimate? x) => x is null ? NoPair : new(x.Low, x.High ?? double.PositiveInfinity, x.Value);
    internal static ClaudeBand Of(JointTarget? t, JointFit? fit, bool card = false)
    {
        if (fit?.Status == "infeasible" || t?.Status == "infeasible" || card && fit?.CardStatus == "incompatible")
            return Absent(card ? "不相容的卡价对照" : "物理约束空集", state: "infeasible");
        if (fit?.IsFeasible != true || card && !fit.CardCompatible || t?.Status == "unresolved")
            return Absent(card ? "等系数卡价相容性未决" : "本池没有可证的完整前缀");
        if (t?.Interval is not { } i) return Unknown;
        return double.IsFinite(i.Low) ? new(i.Low, i.High, null, t.Status) : Absent("无有限倒数");
    }

    internal object Wire(string unit)
    {
        if (Missing) return new Unavailable(Reason, Detail);
        if (Estimate is { } x) return x;
        return new { unavailable = true, reasonCode = Reason, detail = Detail, bounds = new JointBounds(Low, Upper), unit };
    }

    internal object Number(string unit) => !Missing && Center is { } n ? n : Wire(unit);

    internal JointValue Joint(string[] models, string[] sources, bool intervalOnly = false)
    {
        if (Missing)
            return new(State, Empty ? "infeasible" : "unresolved", null, null, null, null, models, sources, Detail);
        if (Low <= 0 || !double.IsFinite(High))
            return new(High == 0 ? "zero" : Low > 0 || Upper is null ? "unbounded" : "zero_lower",
                "bound_only", Low, Upper, null, null, models, sources, Detail);
        var value = Low / ((1 + Low / High) / 2);
        return new(State == "combined_only" ? State : !intervalOnly && High == Low ? "identified" : "bounded",
            "compromise", Low, High, value, (High - Low) / (High + Low), models, sources,
            Detail + "；区间内的相对误差折中");
    }

    private static double Multiply(double x, double y) => x == 0 || y == 0 ? 0 : x * y;
    internal ClaudeBand Times(ClaudeBand x)
    {
        if (Empty || x.Empty) return Empty ? this : x;
        if (Missing || x.Missing) return Missing ? this : x;
        if (High == 0 || x.High == 0) return Exact(0);
        return new(Multiply(Low, x.Low), Multiply(High, x.High), Center * x.Center,
            State == "combined_only" || x.State == "combined_only" ? "combined_only" : "bounded",
            Center is null ? Detail : x.Detail);
    }

    internal ClaudeBand Inverse()
    {
        if (Missing) return this;
        if (High == 0) return Idle;
        return new(1 / High, Low == 0 ? double.PositiveInfinity : 1 / Low, Center > 0 ? 1 / Center : null, State, Detail);
    }

    internal ClaudeBand Scale(double n) => Times(Exact(n));
    internal ClaudeBand Divide(ClaudeBand x) => High == 0 && !Missing ? Exact(0) : Times(x.Inverse());
    internal string Order(double reset) => Missing ? "unknown" : Low > reset ? "reset_first" :
        High < reset ? "exhaust_first" : "cross_reset";

    internal static ClaudeBand Hull(IEnumerable<ClaudeBand> values)
    {
        var all = values.Distinct().ToArray();
        if (all.Length == 0) return NoWindow;
        if (all.Length == 1) return all[0];
        var usable = all.Where(x => !x.Empty).ToArray();
        if (usable.Length == 0 || usable.All(x => x.Missing)) return usable.FirstOrDefault(all[0]);
        var l = usable.Where(x => !x.Missing || x.Reason != "idle").Min(x => x.Low);
        var h = usable.Max(x => x.High);
        return new(l, h, l == h ? l : null, Detail: "按同一计费键逐支重算的外包");
    }

    internal static ClaudeBand Min(IReadOnlyList<ClaudeBand> required, IReadOnlyList<ClaudeBand> optional)
    {
        if (required.Count == 0) return NoWindow;
        if (required.Any(x => x.Empty)) return required.First(x => x.Empty);
        if (required.Any(x => x.High == 0)) return Exact(0);
        if (required.All(x => x.Missing)) return required[0];
        var lo = required.Concat(optional).Min(x => x.Low);
        var hi = required.Min(x => x.High);
        var point = optional.Count == 0 && required.All(x => x.Estimate is not null) ? required.Min(x => x.Center) : null;
        return new(lo, hi, point, Detail: "各独立池换算后取小，适用性未证时取外包");
    }
}

internal sealed record ClaudeContender(ClaudePool Pool, ClaudeBand Hours, ClaudeBand? Tokens = null,
    ClaudeBand? Dollars = null);
internal static class ClaudeOrdering
{
    internal static ClaudeForecastBinding Select(ClaudeContender[] entries, string metric, string plan = "actual",
        string tier = "actual", bool positiveSharedRate = false, bool positiveSharedPrice = false)
    {
        static bool Known(ClaudeContender x) => x.Pool.Spent || x.Pool.Last is { Censored: false };
        static bool BeforeReset(ClaudeContender x) => x.Pool.Spent || Known(x) && !x.Hours.Missing &&
            x.Hours.High < x.Pool.Slice.Id.Reset.Subtract(x.Pool.Slice.T).TotalHours;
        static bool AfterReset(ClaudeContender x) => Known(x) && !x.Pool.Spent && !x.Hours.Missing &&
            x.Hours.Low > x.Pool.Id.Reset.Subtract(x.Pool.Slice.T).TotalHours;
        static bool Less(ClaudeBand? l, ClaudeBand? r) =>
            l is { Missing: false } x && r is { Missing: false } y && x.High < y.Low;
        bool First(ClaudeContender a, ClaudeContender b)
        {
            if (a.Pool.Spent) return !b.Pool.Spent;
            if (b.Pool.Spent || !Known(a) || !Known(b)) return false;
            if (Less(a.Hours, b.Hours)) return true;
            // Only the same model/tier/plan uses one common positive denominator.
            return plan != "actual" && positiveSharedRate &&
                (Less(a.Tokens, b.Tokens) || positiveSharedPrice && Less(a.Dollars, b.Dollars));
        }
        var live = entries.Where(x => x.Pool.Active && !AfterReset(x)).ToArray();
        var candidates = live.Where(x => !live.Any(z => z != x && First(z, x) &&
            (BeforeReset(z) || z.Pool.Id.Reset >= x.Pool.Id.Reset))).ToArray();
        var winner = candidates.FirstOrDefault(x => BeforeReset(x) && candidates.All(z => x == z || First(x, z)));
        var state = entries.Length == 0 ? "no_window" : live.Length == 0 ? "reset_first" :
            winner is not null ? "resolved" : "undetermined";
        var context = winner ?? (state == "reset_first" ? entries.MinBy(x => x.Pool.Id.Reset) :
            candidates.OrderBy(x => x.Pool.Slice.ReportRuler is null).ThenBy(x => x.Pool.Cluster.Last.Fact.At)
                .ThenBy(x => x.Pool.Key, StringComparer.Ordinal).LastOrDefault());
        return new(context?.Pool.Key, state, winner?.Pool.Key, candidates.Select(x => x.Pool.Key).Order(StringComparer.Ordinal).ToArray(),
            metric, plan, tier, state switch
            {
                "resolved" => "同一计划下已证最早用尽", "reset_first" => "所有有效池均先重置",
                "no_window" => "没有当前有效池", _ => "证据不齐、先后重叠或跨重置"
            }, winner is null ? new Unavailable("observations_missing", "未能确定唯一瓶颈") :
                winner.Pool.Spent ? Estimate.Exact(0) : winner.Hours.Joint([plan], [winner.Pool.Source]),
            winner is null ? state == "reset_first" ? state : "unknown" : "exhaust_first");
    }

    internal static ClaudeForecastBinding Consensus(ClaudeForecastBinding[] entries, ClaudeForecastBinding context)
    {
        if (entries.Length == 0) return context;
        var unanimous = entries.Select(b => (b.State, b.ResolvedWindowKey)).Distinct().Count() == 1;
        var first = entries[0];
        var resolved = unanimous ? first.ResolvedWindowKey : null;
        var state = unanimous ? first.State : "undetermined";
        return context with
        {
            State = state, ResolvedWindowKey = resolved, WindowKey = resolved ?? context.WindowKey,
            CandidateWindowKeys = entries.SelectMany(b => b.CandidateWindowKeys).Distinct().Order(StringComparer.Ordinal).ToArray(),
            Basis = unanimous ? first.Basis : "计费去向改变先后，不能确定唯一瓶颈",
            ResetOrder = unanimous ? first.ResetOrder : "unknown",
            HoursToExhaustion = resolved is not null ? context.HoursToExhaustion :
                new Unavailable("observations_missing", "未能确定唯一瓶颈")
        };
    }
}
