using TokenScope.Core.ClaudeCode.Forecast;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudeCalibrationStore;

namespace TokenScope.Core.ClaudeCode.Calibration;

// The reason for withholding a target exists whether or not an earlier
// request happened to write a score. Store the metering version, not the
// polling timestamp or the number of times a page was opened.
internal sealed record ClaudeClaimVersion(string Key, long? FactRevision, DateTimeOffset RecordedAt,
    long? DecisionRevision, DateTimeOffset? DecisionRecordedAt, DateTimeOffset? PriceRecordedAt)
{
    internal static ClaudeClaimVersion Of(ClaudeDebit d) => new(d.Key, d.FactRevision, d.RecordedAt,
        d.DecisionRevision, d.DecisionRecordedAt, d.Price?.RecordedAt);

    internal bool Advances(ClaudeClaimVersion old, bool chargeOnly = false)
    {
        // A newer account decision alone cannot turn a rolled-back charge
        // payload into a new declaration.
        if (old.FactRevision.HasValue && !(FactRevision >= old.FactRevision) ||
            !(FactRevision > old.FactRevision) && RecordedAt < old.RecordedAt ||
            old.DecisionRevision.HasValue && !(DecisionRevision >= old.DecisionRevision)) return false;
        if (FactRevision > old.FactRevision || RecordedAt > old.RecordedAt) return true;
        return !chargeOnly && (DecisionRevision > old.DecisionRevision || DecisionRecordedAt > old.DecisionRecordedAt ||
            PriceRecordedAt > (old.PriceRecordedAt ?? old.RecordedAt));
    }
}

internal sealed record ClaudeEligibilityChange(string ForecastId, string Horizon, string? Previous,
    string Reason, string? EndKey, DateTimeOffset? Through, ClaudeClaimVersion[] Claims,
    string[] OtherKeys);

// All consumers, including replay over a rotated window, fold the same
// receipt history. A rule revocation is not a score eligibility transition.
internal sealed class ClaudeScoreEligibility
{
    private const string Prefix = "score:";
    private readonly Dictionary<string, ClaudeCalibrationEvent> _last = new(StringComparer.Ordinal);
    internal List<ClaudeCalibrationEvent> Changes { get; } = [];

    internal ClaudeScoreEligibility(IEnumerable<ClaudeCalibrationEvent> events, DateTimeOffset asOf)
    {
        foreach (var e in events.Where(e => e.At <= asOf && e.EffectiveAt <= asOf &&
                     e.RuleIdentity.StartsWith(Prefix, StringComparison.Ordinal)).OrderBy(e => e.At))
            _last[e.RuleIdentity[Prefix.Length..]] = e;
    }

    private static bool Held(ClaudeCalibrationEvent? e) => e?.State is "revoked" or "pending";

    internal static ClaudeScore[] Active(IEnumerable<ClaudeScore> scores, IEnumerable<ClaudeCalibrationEvent> events,
        DateTimeOffset asOf)
    {
        var states = new ClaudeScoreEligibility(events, asOf);
        return scores.Where(s => s.RecordedAt <= asOf && !Held(states._last.GetValueOrDefault(s.Id))).ToArray();
    }

    internal bool Admit(ClaudeOrigin origin, ClaudePoolSlice pool, string horizon, ClaudeTrial? trial,
        string id, ClaudeScore? original, ClaudeAssessment assessment)
    {
        var previous = _last.GetValueOrDefault(id);
        var hold = Held(previous) ? previous : null;
        var score = assessment.Score;
        var reason = score is null ? assessment.Status : "changed_truth";
        if (score is null || original is not null && !SameTarget(original, score))
        {
            if (reason is "unresolved_target" or "contaminated_truth" or "corrected_prefix" or
                "corrected_settlement" or "not_comparable" or "unknown_settlement" or "new_column" or
                "changed_truth" or "not_independent" or "reference_unavailable")
            {
                var failure = Failure(origin, pool, horizon, original, assessment, hold, reason);
                // No label yet isn't a permanent objection to its first
                // appearance. Record pending facts, not empty failed polls.
                if (original is null && failure.Claims.Length == 0 && failure.OtherKeys.Length == 0) return false;
                if (hold?.Eligibility is not { } last || last.Reason != reason ||
                    !last.Claims.SequenceEqual(failure.Claims) || !last.OtherKeys.SequenceEqual(failure.OtherKeys))
                    Add(original is null ? "pending" : "revoked", failure);
            }
            return false;
        }
        // If the same physical interval becomes a window-end label later,
        // it cannot sidestep a still-disputed next10 charge. The main score
        // is always re-evaluated first; candidate-only label checks stay local.
        if (horizon == "toWindowEnd" && _last.GetValueOrDefault(origin.ScoreKey("next10", null)) is { } main &&
            Held(main) && main.Eligibility is { } barrier && barrier.EndKey == score.EndKey &&
            barrier.Through == score.End) return false;
        if (hold is null) return true;

        // A clean re-evaluation is necessary, but not sufficient: dropping a
        // disputed row also makes N=P. Require a positive receipt for every
        // disputed key before admitting either an original or a first score.
        var dispute = hold.Eligibility ?? Legacy(hold, origin, horizon);
        if (dispute.Through is { } through && (through != score.End || dispute.EndKey != score.EndKey)) return false;
        var proof = new List<ClaudeClaimVersion>();
        foreach (var claim in dispute.Claims)
        {
            var row = pool.Calls.FirstOrDefault(x => x.Key == claim.Key);
            if (row is null) return false;
            var version = ClaudeClaimVersion.Of(row);
            if (!version.Advances(claim, dispute.Reason == "unresolved_target")) return false;
            proof.Add(version);
        }
        foreach (var key in dispute.OtherKeys)
            if (!pool.Evidence.Any(e => (e.Key == key || e.Target == key) && e.RecordedAt > hold.At &&
                (e.Kind == "independent_debit" && e.Key == score.TruthKey || e.State == "covered"))) return false;
        if (proof.Count == 0 && dispute.OtherKeys.Length == 0) return false;
        Add(original is null ? "qualified" : "restored", new(origin.Id, horizon, hold.Id, "confirmed",
            score.EndKey, score.End, proof.ToArray(), dispute.OtherKeys));
        return true;

        void Add(string state, ClaudeEligibilityChange decision)
        {
            var change = decision with { Previous = previous?.Id };
            var eventId = Key("eligibility", id, state, change);
            var e = new ClaudeCalibrationEvent(eventId, origin.Stream, origin.Regime, origin.Window, pool.K,
                trial?.Rule.Model ?? "mix", trial?.Rule.Tier ?? "mixed", state, Prefix + id, Method,
                trial?.AppliedK, trial?.AppliedK, pool.K, [], state == "pending" ? [] : [id],
                state == "revoked" ? id : null, null,
                [pool.SourceKey, change.Reason, ..change.Claims.Select(c => c.Key), ..change.OtherKeys])
                { Eligibility = change };
            Changes.Add(e);
            _last[id] = e;
        }
    }

    private static ClaudeEligibilityChange Legacy(ClaudeCalibrationEvent e, ClaudeOrigin origin, string horizon) =>
        new(origin.Id, horizon, null, e.SourceKeys.ElementAtOrDefault(1) ?? "unknown", null, null,
            e.SourceKeys.Skip(2).Select(k => new ClaudeClaimVersion(k, null, e.At, null, null, null)).ToArray(), []);

    private static ClaudeEligibilityChange Failure(ClaudeOrigin j, ClaudePoolSlice pool, string horizon,
        ClaudeScore? original, ClaudeAssessment assessment, ClaudeCalibrationEvent? hold, string reason)
    {
        var prior = hold is null ? null : hold.Eligibility ?? Legacy(hold, j, horizon);
        var claims = (prior?.Claims ?? []).ToDictionary(c => c.Key, StringComparer.Ordinal);
        var other = (prior?.OtherKeys ?? []).ToHashSet(StringComparer.Ordinal);
        var target = assessment.Settlement;
        var terminal = assessment.Terminal;
        IEnumerable<string> keys = reason switch
        {
            "unresolved_target" => target!.Pending,
            "not_comparable" => target!.Calls.Where(c => !c.Confirmed || c.PriceVersion is null ||
                !j.PriceVersion.Contains(c.PriceVersion)).Select(c => c.Key),
            "new_column" => target!.Calls.Where(c => !j.Pack.Segments[^1].Normalization.ContainsKey(c.Column))
                .Select(c => c.Key),
            "corrected_prefix" or "corrected_settlement" => ChangedPrefix(j, pool),
            "changed_truth" => ChangedTarget(original!, target!),
            "unknown_settlement" => original?.UsageKeys ?? [],
            _ => []
        };
        foreach (var key in keys)
        {
            var row = pool.Calls.FirstOrDefault(c => c.Key == key);
            if (row is null && claims.ContainsKey(key)) continue;
            var version = row is null ? new ClaudeClaimVersion(key, null, pool.K, null, null, null)
                : ClaudeClaimVersion.Of(row);
            if (!claims.TryGetValue(key, out var seen) || version.Advances(seen)) claims[key] = version;
        }
        if (target is not null) other.UnionWith(target.Contamination);
        if (reason == "not_independent" && original is not null) other.Add(original.TruthKey);
        return new(j.Id, horizon, null, reason, prior?.EndKey ?? terminal?.Key,
            prior?.Through ?? terminal?.EffectiveAt, claims.Values.OrderBy(c => c.Key, StringComparer.Ordinal).ToArray(),
            other.Order(StringComparer.Ordinal).ToArray());
    }

    private static IEnumerable<string> ChangedTarget(ClaudeScore original, ClaudeTargetSet actual)
    {
        var delta = original.UsageKeys.ToHashSet(StringComparer.Ordinal);
        delta.SymmetricExceptWith(actual.Necessary);
        return delta.Count > 0 ? delta : actual.Calls.Where(c => c.VisibleAt > original.RecordedAt).Select(c => c.Key);
    }

    private static IEnumerable<string> ChangedPrefix(ClaudeOrigin origin, ClaudePoolSlice pool)
    {
        var start = origin.Pack.Responses.ToDictionary(c => c.Key);
        var current = pool.Calls.ToDictionary(c => c.Key);
        foreach (var key in origin.Prefix!.UsageKeys.Union(pool.Prefix(origin.FrozenAt, origin.ReadingKeys)?.UsageKeys ?? []))
            if (!start.TryGetValue(key, out var before) || !current.TryGetValue(key, out var now) ||
                before.Parts != now.Parts || before.Units != now.Units || before.PriceVersion != now.PriceVersion ||
                before.Column != now.Column || before.Route != now.Route || before.At != now.At ||
                before.SettledBy(origin.FrozenAt) != now.SettledBy(origin.FrozenAt))
                yield return key;
    }

    private static bool SameTarget(ClaudeScore a, ClaudeScore b) =>
        a.ForecastId == b.ForecastId && a.Horizon == b.Horizon && a.RuleIdentity == b.RuleIdentity &&
        a.TargetKey == b.TargetKey && a.TruthKey == b.TruthKey && a.ActualBasis == b.ActualBasis &&
        a.TruthInterval == b.TruthInterval && a.End == b.End && a.Outcome == b.Outcome &&
        a.UsageKeys.SequenceEqual(b.UsageKeys) && Key(a.Pairs) == Key(b.Pairs);
}
