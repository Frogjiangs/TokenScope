using TokenScope.Core.Domain;
using TokenScope.Core.Analytics.Joint;

namespace TokenScope.Core.Analytics;

internal sealed record ScaleChange(RulerChange Change, DateTimeOffset? Cut = null,
    DateTimeOffset? EvidenceStart = null, DateTimeOffset? BeforeCut = null);

/// <summary>Event-time decisions. Only the state known at the requested instant is visible.</summary>
internal sealed class QuotaChanges
{
    private readonly QuotaRuler _window;
    private readonly List<ScaleChange> _events = [];
    public IReadOnlyList<ScaleChange> Events => _events;
    public IEnumerable<ReversalEvidence> Reversals()
    {
        foreach (var e in _window.Retracted) yield return e;
        foreach (var e in _events.Where(e => e.Change is { Level: "L2", State: "revoked" }))
        {
            var confirmation = _events.Last(x => x.Change is { Level: "L2", State: "confirmed" }
                && x.Change.At < e.Change.At);
            yield return new("L2", confirmation.Change.At!.Value, e.Change.At!.Value, e.Change.Point!.Value,
                (Estimate)confirmation.Change.To!, (Estimate)e.Change.To!);
        }
    }
    public RatioBand? Thresholds { get; private set; }

    public QuotaChanges(QuotaRuler window, RatioBand? thresholds, string mode, QuotaRuler? previous)
    {
        _window = window;
        Thresholds = thresholds;
        if (previous is not null && (window.Rebased || previous.Reset > window.Reset ||
            previous.First.Plan != window.First.Plan || previous.First.Minutes != window.First.Minutes ||
            previous.First.Limit != window.First.Limit))
        {
            var old = previous.Through(window.First.At);
            var high = previous.Jumps.LastOrDefault(j => j.To <= window.First.At)?.Y ?? previous.First.Used;
            var at = window.ConfirmedAt ?? window.First.At;
            var initial = window.Rebased ? previous.BeforeFall() : old.Points > 0 ? old.Quantized() : null;
            var adjusted = initial is null ? null : window.Rebased ? Rebase(previous, window, initial, mode)
                : Rescale(initial, high, window.First.Used, mode);
            _events.Add(new(new("L1", "confirmed", initial, adjusted, at, window.First.Used,
                window.Rebased ? "H2" : "H1", adjusted is null
                    ? "额度制度已变化，等待本制度首个闭合跨度。"
                    : $"标尺已更新：{initial!.Value:F2} → {adjusted.Value:F2}，按变更前后读数换算。")));
        }
        foreach (var e in window.Retracted)
            _events.Add(new(new("L1", "revoked", e.Predicted, e.Observed, e.At, e.Point, "H2",
                "同源回落已回到旧高位，量化带互斥，已撤销回落判定。")));
        InspectDiscontinuities(mode);
        InspectBlocks();
        _events.Sort((a, b) => Nullable.Compare(a.Change.At, b.Change.At));
    }

    public ScaleChange? At(DateTimeOffset time, string? basis = null)
    {
        // Event replay keeps the physical cut. A consumer at a particular
        // origin may use the decision only once the evidence was available.
        for (var i = _events.Count - 1; i >= 0; i--)
        {
            var entry = _events[i];
            if (basis is not null && entry.Change.Basis != basis) continue;
            if (entry.Change.At is not { } at || at > time) continue;
            var known = entry.Change.Basis is "H1" or "H2" ? at : _window.Meter.KnownThrough(at);
            if (known <= time)
                return known == at ? entry : entry with { Change = entry.Change with { At = known } };
        }
        return null;
    }
    public DateTimeOffset? CutAt(DateTimeOffset time)
    {
        var e = At(time);
        if (e?.Cut is not { } cut) return null;
        return _window.Through(time, cut).Points > 0 ? cut : e.EvidenceStart;
    }

    internal static Estimate? Rebase(QuotaRuler previous, QuotaRuler current, Estimate prior, string mode)
    {
        var last = previous.Readings.Last(r => Math.Floor(r.Used) == previous.High);
        var before = previous.High;
        var after = current.First.Used;
        // Only *settled* through the high is the old opening. A response
        // issued before the high can still debit between the two snapshots.
        var through = QuotaEvidenceClock.First(last);
        var byLow = QuotaEvidenceClock.First(current.First);
        var additional = new List<PricedCall>();
        foreach (var c in previous.OpeningDebits.Concat(previous.Calls).Concat(current.Calls))
        {
            var call = c.Call;
            if (call.At > current.First.At) break;
            if (QuotaEvidenceClock.Seen(call) > current.ConfirmedAt) return null;
            var earliest = call.ChargeEarliest ?? call.At;
            if (call.ChargeLatest <= through || earliest > QuotaEvidenceClock.Last(current.First)) continue;
            if (earliest <= QuotaEvidenceClock.Last(last) || !(call.ChargeLatest <= byLow) ||
                c.Included is null) return null;
            additional.Add(c);
        }
        if (additional.Count == 0) return Rescale(prior, before, after, mode);
        if (after <= 0) return null;
        var vector = additional.GroupBy(c => c.Call.Model).ToDictionary(g => g.Key, g => g.Sum(c => c.Included!.Value));
        var source = previous.Meter.Freeze("prior", last.At);
        var fit = JointEstimator.Solve(source.Expand(vector.Keys.First()));
        if (!fit.IsFeasible || vector.Keys.Any(id => !fit.Models.ContainsKey(id))) return null;
        var extra = fit.Project(vector);
        if (extra.Value is not { } value || extra.Interval is not { } band) return null;
        var down = mode == "floor" ? 0 : .5;
        var up = 1 - down;
        return new(prior.Value * (before + value) / after,
            prior.Low * (before - down + band.Low) / (after + up),
            after > down ? prior.High * (before + up + band.High) / (after - down) : null);
    }

    internal static Estimate? Rescale(Estimate old, double before, double after, string mode)
    {
        if (before <= 0 || after <= 0) return null;
        var minus = mode == "floor" ? 0 : .5;
        var plus = 1 - minus;
        return new(old.Value * before / after,
            old.Low * Math.Max(0, before - minus) / Math.Min(100, after + plus),
            after > minus ? old.High * Math.Min(100, before + plus) / (after - minus) : null);
    }

    private void InspectDiscontinuities(string mode)
    {
        RulerJump? pending = null;
        Estimate? external = null, drop = null;
        DateTimeOffset? cut = null;
        foreach (var j in _window.Jumps)
        {
            if (j.Reason == "no_local_usage" || j.Unexplained)
            {
                var before = _window.Through(j.From, cut);
                if (before.Points == 0) continue;
                external = before.Quantized();
                drop = Rescale(external, j.FromY, j.Y, mode);
                pending = j;
                _events.Add(new(new("L1", "undetermined", external, drop, j.To, j.Y, "H3",
                    "外部用量或额度下调（未定）；保留两种情景。"), cut));
                continue;
            }
            if (pending is null || external is null || drop is null) continue;
            if (j.Reason is not null)
            {
                pending = null;
                continue;
            }
            // Test the two *frozen* hypotheses against the newly accumulated
            // clean evidence; a one-point interval has an open upper side.
            var observed = _window.Through(j.To, pending.To).Quantized();
            var lower = observed.Low * (Thresholds?.Low ?? 1);
            var upper = observed.High * (Thresholds?.High ?? 1);
            bool Feasible(double v) => v >= lower && (upper is null || v <= upper);
            if (Feasible(external.Value) == Feasible(drop.Value)) continue;
            var changed = Feasible(drop.Value);
            // A clipped 100% reading has no upper face. It cannot disprove
            // the old scale. Nor may an absent settlement watermark or a
            // free shared-rate explanation turn an external gap into a reset.
            if (j.Y >= 100) continue;
            var comparison = _window.Meter.Compare(pending.To, j.To, cut);
            if (changed && (comparison.Kind is not ("scale_compatible" or "capacity") ||
                comparison.Proof is not { Status: "infeasible", Separation.Count: > 0 } ||
                comparison.Alpha is not { } factor || factor.Low <= 1 && factor.High >= 1)) continue;
            if (!changed)
            {
                // Compatibility of the old scale is not proof of external
                // use while earlier calls can still settle after the plateau.
                if (comparison.Kind != "unchanged" || _window.Meter.JumpBounds(pending) is not { } pair ||
                    (pair.Start.EffectiveAt ?? pair.Start.Earliest) is not { } settledThrough ||
                    _window.OpeningDebits.Concat(_window.Calls).Any(c => c.Call.At <= pair.Start.At &&
                        (c.Call.ChargeLatest is null || c.Call.ChargeLatest > settledThrough))) continue;
            }
            var oldCut = cut;
            if (changed) cut = pending.To;
            _events.Add(new(new("L1", changed ? "confirmed" : "external", external,
                changed ? observed : external, j.To, j.Y, "H3", changed
                    ? "后续闭合跨度排除了原标尺，已按跃升之后的用量定标。"
                    : "后续闭合跨度排除了下调情景；无本机配对的上涨继续单列。")
            {
                Kind = comparison.Kind,
                Alpha = comparison.Alpha is { } a ? new(a.Low, double.IsFinite(a.High) ? a.High : null) : null,
                Conflict = CodexJointProjection.Conflicts(comparison.Conflict, [_window.Key("local")])
            }, cut, cut, oldCut));
            pending = null;
        }
    }

    internal static IEnumerable<double> Ratios(IEnumerable<RulerBlock> blocks)
    {
        var history = new List<double>();
        foreach (var b in blocks.Where(b => b.Clean))
        {
            if (history.Count >= 3) yield return b.Level / RatioBand.Median(history);
            history.Add(b.Level);
        }
    }

    private sealed record Shift(RulerBlock First, int Direction, double Baseline, RatioBand Bounds,
        Estimate Before, DateTimeOffset? OldCut, bool Confirmed);

    private void InspectBlocks()
    {
        var blocks = new List<RulerBlock>();
        var discontinuities = _events.Where(e => e.Change.Basis == "H3").ToArray();
        Shift? candidate = null;
        DateTimeOffset? cut = null;
        var i = 0;
        foreach (var b in _window.Blocks)
        {
            while (i < discontinuities.Length && discontinuities[i].Change.At <= b.To)
            {
                cut = discontinuities[i++].Cut;
                blocks.Clear();
                candidate = null;
            }
            if (!b.Clean)
            {
                if (candidate?.Confirmed != true) candidate = null;
                blocks.Clear();
                continue;
            }
            if (candidate is { } shift)
            {
                var direction = Side(b.Level / shift.Baseline, shift.Bounds);
                if (shift.Confirmed)
                {
                    // Exactly the next eligible block may retract the switch.
                    if (direction == 0)
                    {
                        cut = shift.OldCut;
                        _events.Add(new(new("L2", "revoked",
                            _window.Through(b.From, shift.First.From).Quantized(),
                            _window.Through(b.To, cut).Quantized(), b.To, b.Point, "reversal",
                            "下一合格块回到旧带，已撤销切换并记录误报。"), cut));
                    }
                    candidate = null;
                    blocks.Add(b);
                    continue;
                }
                if (direction == shift.Direction)
                {
                    Confirm(shift, b, "regular_path");
                    continue;
                }
                Mark(shift, b, "none", "候选没有持续，继续按原标尺计算。");
                candidate = null;
            }
            // Five-point blocks control decisions only, never availability.
            if (blocks.Count >= 4)
            {
                var baseline = blocks.SkipLast(1).ToArray();
                var bounds = Thresholds ?? RatioBand.From(Ratios(baseline), .05);
                var level = RatioBand.Median(baseline.Select(x => x.Level));
                var first = blocks[^1];
                if (bounds is { } band && Side(b.Level / level, band) is var direction &&
                    direction != 0 && Side(first.Level / level, band) == direction)
                {
                    var old = _window.Through(first.From, cut);
                    if (old.Points == 0) continue;
                    var prior = old.Quantized();
                    var shiftNow = new Shift(first, direction, level, band, prior, cut, false);
                    var ratio = (first.Level + b.Level) / (2 * level);
                    bool Disjoint(RulerBlock x) => x.High < prior.Low || x.Low > prior.High;
                    if ((ratio < .65 || ratio > 1.55) && Disjoint(first) && Disjoint(b))
                    {
                        Confirm(shiftNow, b, "fast_path");
                        continue;
                    }
                    Mark(shiftNow, b, "candidate", "连续两个 5 点块越界，尚需核验联合计量与时界。");
                    candidate = shiftNow;
                }
            }
            blocks.Add(b);
        }

        void Mark(Shift shift, RulerBlock b, string state, string text)
        {
            _events.Add(new(new("L2", state, shift.Before,
                _window.Through(b.To, shift.First.From).Quantized(), b.To, b.Point, "blocks", text), cut));
        }

        void Confirm(Shift shift, RulerBlock b, string basis)
        {
            var recent = _window.Through(b.To, shift.First.From).Quantized();
            var assessment = _window.Meter.Compare(shift.First.From, b.To, shift.OldCut);
            var scale = assessment.Kind is "capacity" or "scale_compatible" &&
                assessment.Alpha is { } range && (range.Low > 1 || range.High < 1);
            var confirmed = (scale || assessment.Kind == "relative") &&
                assessment.Proof is { Status: "infeasible", Separation.Count: > 0 };
            var state = confirmed ? "confirmed" : assessment.Kind == "unchanged" ? "none" : "undetermined";
            var text = assessment.Kind switch
            {
                "unchanged" => "原方向及原尺度仍与联合读数相容，保留标尺。",
                "scale_compatible" when confirmed => "变化与公共缩放相容，不能单凭百分比指认总额变化。",
                "capacity" when confirmed => "有独立的总额调整证据。",
                "relative" when confirmed => "同一价卡下的相对计权已不相容。",
                _ => "冲突原因未定，时界或其他解释尚未排除，保留原标尺。"
            };
            var change = new RulerChange("L2", state, shift.Before, recent, b.To, b.Point,
                confirmed ? basis : "joint_review", text)
            {
                Kind = assessment.Kind,
                Alpha = assessment.Alpha is { } a ? new(a.Low, double.IsFinite(a.High) ? a.High : null) : null,
                AffectedModels = assessment.Models.ToArray(),
                Conflict = CodexJointProjection.Conflicts(assessment.Conflict, [_window.Key("local")])
            };
            if (!confirmed)
            {
                _events.Add(new(change, cut));
                candidate = null;
                blocks.Add(b);
                return;
            }
            _events.Add(new(change, b.To, shift.First.From, shift.OldCut));
            cut = b.To;
            candidate = shift with { Confirmed = true };
            blocks.Clear();
        }
    }

    private static int Side(double ratio, RatioBand band) =>
        ratio < band.Low ? -1 : ratio > band.High ? 1 : 0;
}
