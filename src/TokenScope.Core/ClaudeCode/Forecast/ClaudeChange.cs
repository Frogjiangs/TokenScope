using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed record ClaudeChange(string Level, string Basis, string State, string Kind, bool Candidate,
    DateTimeOffset? At, JointBounds? Alpha, string[] AffectedModels, string Text)
{
    private static readonly ClaudeChange None = new("L0", "reset", "none", "undetermined", false,
        null, null, [], "没有已证的制度切换。");

    public static ClaudeChange Detect(ClaudePool? p, ClaudePool[] history)
    {
        if (p is null || !p.Active) return None;
        var slice = p.Slice;
        if (p.External.Pending > 0)
            return new("L1", "H3", "external", "undetermined", true, p.Last?.EffectiveAt, null, [],
                "外用尚未排除与本机重合，余额不再扣减。");
        var rows = slice.Readings.Where(r => r.Active && !r.Censored).OrderBy(r => r.EffectiveAt).ToArray();
        var hard = p.Cluster.Proof.Where(x => x.Kind == "metadata" && x.State == "subscription" &&
            x.Source is not null && rows.Any(r => r.Key == x.Target)).ToArray();
        if (hard.Length > 0 && rows.Select(r => r.Capacity).Distinct().Count() > 1)
            return new("L1", "H1", "metadata", "undetermined", true, hard[^1].At, null, [], "已证套餐分配发生变化，需按新份额独立计量。");

        var highs = new Dictionary<string, ClaudeEndpoint>();
        for (var i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            var source = r.Reading.Family ?? r.Reading.Source;
            if (!highs.TryGetValue(source, out var prior) || r.Used >= prior.Used)
            {
                highs[source] = r;
                continue;
            }
            if (prior.Used - r.Used < 2 || prior.Capacity != r.Capacity || prior.EffectiveAt >= r.EffectiveAt) continue;
            var low = rows.Skip(i + 1).TakeWhile(x => x.Used < prior.Used)
                .Where(x => x.Used <= prior.Used - 2 && x.EffectiveAt > r.EffectiveAt &&
                    x.FrameKey != r.FrameKey && x.Capacity == r.Capacity).ToArray();
            bool Confirmed(ClaudeEndpoint x) =>
                x.Reading.Source == "S2" ||
                x.Reading.Family != source && highs.Values.Any(h => h.Reading.Family == x.Reading.Family && h.Used >= prior.Used) ||
                x.Reading.Family == source && (x.EffectiveAt - r.EffectiveAt).TotalSeconds >= 60;
            var confirmation = low.FirstOrDefault(Confirmed);
            if (rows.Skip(i + 1).Any(x => x.Used >= prior.Used))
            {
                if (confirmation is null) continue;
                var recovery = rows.FirstOrDefault(x => x.EffectiveAt > confirmation.EffectiveAt && x.Used >= prior.Used);
                if (recovery is null) return None;
                var actual = slice.Settlement(confirmation.EffectiveAt, recovery.EffectiveAt);
                if (confirmation.Proven && recovery.Proven && actual.Exact && actual.Calls.Length == 0 &&
                    recovery.Low > confirmation.High)
                    return new("L0", "H2", "revoked", "unchanged", false, recovery.EffectiveAt, null, [],
                        "高位已恢复，结算集合为空且读数带不交，撤销本次切换候选。");
                return None;
            }
            if (confirmation is null || r.Used <= 0 || prior.Low <= 0)
                return new("L1", "H2", "candidate", "undetermined", true, r.EffectiveAt, null, [],
                    "同源发生回落；等待独立读数及重置证据。");
            var independent = Evidence(p, r.Key);
            var delta = slice.Settlement(prior.EffectiveAt, r.EffectiveAt);
            var known = prior.Proven && r.Proven && delta.Exact && independent.AlternativesExcluded;
            JointBounds? alpha = null;
            if (known && OldPoints(p, prior, delta) is { } increment)
                alpha = new(r.Low / (prior.High + increment.High), r.High / (prior.Low + increment.Low));
            var classified = known ? Diagnose(p, prior.EffectiveAt, independent with { Corroborated = true }) : null;
            return new("L1", "H2", "confirmed", classified?.Kind ?? "undetermined", true, r.EffectiveAt,
                alpha ?? Bounds(classified), classified?.Models.ToArray() ?? [],
                known ? "同池累计读数持续回落，倍率按新旧点耗比较。" : "回落已有佐证，容量与重置仍需区分。");
        }
        if (slice.Current is not { } seg) return None;
        if (slice.Fit?.Status == "infeasible" && rows.Length > 1)
        {
            var last = rows[^1];
            var before = rows[^2];
            var target = slice.Settlement(before.EffectiveAt, last.EffectiveAt);
            if (before.Proven && last.Proven && target.Exact && last.Low > before.High)
            {
                if (OldPoints(p, before, target) is { } possible && possible.High < last.Low - before.High)
                {
                    var change = Diagnose(p, before.EffectiveAt, Evidence(p, last.Key));
                    return new("L1", "H3", "external", change?.Kind ?? "undetermined", true, last.EffectiveAt,
                        Bounds(change), change?.Models.ToArray() ?? [], "跳升超过旧尺度可解释上界；外用与容量变化分列。");
                }
            }
        }
        var previous = history.LastOrDefault(x => x.Id.LimitId == p.Id.LimitId && x.Slice.IsClosed &&
            x.Id.Regime == p.Id.Regime && x.Slice.Current is not null);
        if (previous?.Slice.Current is { } old && old.Window.Reference == seg.Window.Reference &&
            hard.Length > 0 && Clean(previous) && Clean(p))
        {
            var change = JointEstimator.Diagnose(old.Window, seg.Window, Evidence(p, hard[^1].Target));
            return new("L1", "H1", "metadata", change.Kind, change.Kind != "unchanged", hard[^1].At,
                Bounds(change), change.Models.ToArray(), "按同制度独立窗口核对尺度与计权变化。");
        }
        return None;
    }

    // Project the actual concurrent target on the old feasible set. A missing
    // price or an unproved boundary cannot be turned into a zero-cost jump.
    private static JointInterval? OldPoints(ClaudePool p, ClaudeEndpoint before, ClaudeTargetSet target)
    {
        if (!target.Exact || !before.Proven || p.Slice.Current is not { } seg ||
            !seg.ReadingKeys.Contains(before.Key)) return null;
        if (target.Calls.Length == 0) return new(0, 0);
        if (!target.Scorable) return null;
        var end = before.EffectiveAt;
        var prefix = seg.Window with
        {
            Readings = seg.Window.Readings.Where(r => r.Latest <= end).ToArray(),
            Usage = seg.Window.Usage.Where(u => u.Earliest <= end).ToArray(),
            GapEvidence = seg.Window.GapEvidence?.Where(g => g.Earliest <= end).ToArray()
        };
        var fit = JointEstimator.Solve([prefix], seg.Normalization);
        return fit.IsFeasible && target.Vector.Keys.All(fit.Models.ContainsKey)
            ? fit.Project(target.Vector).Interval : null;
    }

    // H3 is a conditional explanation, not an estimator of the local charge.
    // Require an independent point total for every contributing model/tier.
    internal static ClaudeBand DropScale(ClaudePool p)
    {
        var missing = ClaudeBand.Absent("缺同段独立本机耗点或旧尺度");
        var pending = p.External.Increments.Where(x => x.Decision == "pending").ToArray();
        var pairs = pending.Select(x => (x.Start, x.End)).Distinct().ToArray();
        if (pairs.Length > 1) return missing;
        var rows = p.Slice.Readings.Where(r => r.Active && r.Proven).OrderBy(r => r.EffectiveAt).ToArray();
        var b = pairs.Length == 1 ? rows.LastOrDefault(x => x.FrameKey == pairs[0].End) : rows.LastOrDefault();
        if (b is null || b.Low <= 0) return missing;
        var a = rows.LastOrDefault(x => x.EffectiveAt < b.EffectiveAt && x.Reading.Family == b.Reading.Family &&
            (pairs.Length == 0 || x.FrameKey == pairs[0].Start));
        if (a is null || a.High >= b.Low) return missing;
        var target = p.Slice.Settlement(a.EffectiveAt, b.EffectiveAt);
        if (target.Pending.Length != 0 || target.Calls.Length == 0 || target.Calls.Any(x => !x.Confirmed) ||
            target.Contamination.Except(pending.Select(x => x.Key)).Any()) return missing;
        double total = 0, error = 0;
        foreach (var g in target.Calls.GroupBy(x => (x.Model, x.Tier)))
        {
            var keys = g.Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();
            var witnesses = p.Slice.Evidence.Where(e => e.Kind == "independent_debit" && e.LimitId == p.Id.LimitId &&
                e.Start == a.EffectiveAt && e.End == b.EffectiveAt && e.Model == g.Key.Model && e.Tier == g.Key.Tier &&
                !string.IsNullOrWhiteSpace(e.Source) && e.Points > 0 && e.Resolution >= 0 &&
                keys.SequenceEqual(e.UsageKeys.Order(StringComparer.Ordinal)))
                .Select(x => (Points: x.Points!.Value, x.Resolution)).Distinct().ToArray();
            if (witnesses.Length != 1) return missing;
            total += witnesses[0].Points;
            error += witnesses[0].Resolution;
        }
        if (a.High + total + error >= b.Low || total <= error ||
            ClaudePools.BeforeChange(p, a.EffectiveAt) is not { } previous) return missing;
        var ratio = new ClaudeBand((a.Low + total - error) / b.High, (a.High + total + error) / b.Low,
            (a.Used + total) / b.Used, Detail: "独立本机耗点与前后读数给出的容量缩放情景");
        return ClaudeBand.From(previous).Times(ratio);
    }

    private static bool Clean(ClaudePool p) => p.Slice.Gaps.Length == 0 && p.Slice.Calls.All(x => x.Confirmed) &&
        p.Slice.Readings.Where(x => x.Active).All(x => x.Proven);
    private static JointChangeEvidence Evidence(ClaudePool p, string key)
    {
        bool Has(string kind) => p.Cluster.Proof.Any(x => x.Kind == kind && x.Target == key && x.Source is not null);
        return new(Has("corroboration"), Has("alternatives_excluded"), Has("capacity_confirmed"));
    }
    private static JointBounds? Bounds(JointChange? c) => c?.Alpha is { } r ?
        new(r.Low, double.IsFinite(r.High) ? r.High : null) : null;
    private static JointChange? Diagnose(ClaudePool p, DateTimeOffset cut, JointChangeEvidence e) =>
        Clean(p) && p.Slice.Current is { } seg ? JointEstimator.Diagnose(seg.Window, cut, e) : null;
}
