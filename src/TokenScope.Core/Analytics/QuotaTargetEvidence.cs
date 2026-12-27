using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// A label has one settled vector. The cursor also records visible occurrences
/// which can affect it but do not belong to any one jump. Never price those as
/// settled, and never interpret their disappearance as proof of exclusion.
/// </summary>
internal sealed class QuotaTargetEvidence
{
    private readonly QuotaRuler _window;
    private readonly RulerJump[] _span;
    private readonly ChargeBoundary _left;
    private readonly ChargeBoundary _right;
    public WindowIndex.UsageSlice Charged { get; }
    public DateTimeOffset KnownAt { get; private set; }
    public DateTimeOffset? ResolutionAt { get; private set; }
    public bool Complete { get; private set; }

    public QuotaTargetEvidence(QuotaRuler window, QuotaScoreClock timeline, RulerJump[] span, ForecastReading end)
    {
        _window = window;
        _span = span;
        _left = span[0].Boundary;
        _right = span[^1].Boundary;
        Charged = timeline.Index.Charged(span);
        Complete = Charged.Known && Charged.Tokens > 0 && Charged.Units > 0;
        KnownAt = timeline.LabelReady(span[0].From, end, Charged);
    }

    private IEnumerable<PricedCall> Assigned => _span.SelectMany(j => j.Debits);
    private IEnumerable<ForecastCall> Occurrences => _window.OpeningDebits.Concat(_window.Calls).Select(d => d.Call);

    // An observation changes the target history first. Only then can the
    // caller decide whether either horizon has a vote to withdraw or issue.
    public TargetDispute? Observe(CalibrationArchive archive, FrozenProjection log, DateTimeOffset now)
    {
        var end = _span[^1].To;
        var key = $"target:{log.Id}:{end.UtcTicks}";
        var state = archive.Targets.GetValueOrDefault(key);

        void Record(TargetDispute dispute, DebitWitness[]? witnesses, DateTimeOffset at, DateTimeOffset? meterAt = null)
        {
            state = new(key, log.Stream, log.Regime, log.Window, log.Id, end, (state?.Revision ?? -1) + 1,
                dispute, witnesses, at, archive.Live ? now : at, meterAt);
            archive.Remember(archive.Targets, key, state);
        }

        if (state is null && archive.Live && LegacyDispute(archive, log, end) is { } legacy)
        {
            Record(legacy, null, legacy.KnownAt);
            if (LegacyResolution(archive, log, end, legacy) is { } resolved)
                Record(legacy, resolved.Proof, resolved.At, resolved.At);
        }

        var pending = state is { Witnesses: null } ? state.Dispute : null;
        if (!Complete)
        {
            if (Counterevidence(pending) is { } fact)
            {
                // Re-reading an older, weaker version of the same occurrence
                // cannot invalidate its later affirmative resolution.
                if (state is { Witnesses: not null } && fact.KnownAt <= state.KnownAt &&
                    fact.Unresolved.All(d => state.Dispute.Unresolved.Contains(d))) return null;
                Record(fact, null, fact.KnownAt);
                pending = fact;
            }
            return pending;
        }
        if (state is null) return null;
        var witnesses = Resolve(state.Dispute);
        if (witnesses is null && pending is not null) return pending;
        if (state.MeterAt.HasValue && state.Witnesses is { Length: 0 } && witnesses is null)
        {
            Complete = false;
            return null;
        }
        if (witnesses is not null && (state.Witnesses is null || !witnesses.SequenceEqual(state.Witnesses)))
        {
            // A correction needs its own evidence clock. Neither an old
            // snapshot nor a refresh can supersede a later settlement.
            if (state.Witnesses is not null && KnownAt <= state.KnownAt)
            {
                Complete = false;
                return null;
            }
            KnownAt = CalibrationArchive.Latest(KnownAt, state.KnownAt, null);
            Record(state.Dispute, witnesses, KnownAt);
        }
        ResolutionAt = state.KnownAt;
        KnownAt = CalibrationArchive.Latest(KnownAt, ResolutionAt, null);
        return null;
    }

    private TargetDispute? Counterevidence(TargetDispute? prior)
    {
        var open = _left.PendingThrough(_right).ToArray();
        var assigned = Assigned.ToArray();
        var missing = assigned.Where(c => c.Included is null || c.Call.Tier == "unknown").ToArray();
        var gap = _window.GapEvidence.Where(g => g.At > _span[0].From && g.At <= _span[^1].To)
            .Select(g => (DateTimeOffset?)g.Seen).Max();
        var pendingAt = open.Select(d => (DateTimeOffset?)QuotaEvidenceClock.Seen(d.Call)).Max();
        // Losing rows alone (e.g. no_local_usage) is not counterevidence.
        if (gap is null && missing.Length == 0 && open.Length == 0) return null;

        var reason = open.Length != 0 ? "settlement_pending" :
            missing.Any(c => c.Call.Tier == "unknown") ? "unknown_tier" :
            missing.Length != 0 ? "unpriced_model" : "source_gap";
        var keys = open.Concat(missing).Select(d => (d.Call.At, d.Call.Tokens)).ToHashSet();
        var observed = assigned.Sum(d => d.Call.Tokens) + open.Sum(d => d.Call.Tokens);
        // Keep multiplicity even for simultaneous calls of equal size. A
        // single occurrence left by rotation cannot discharge two blockers.
        var blockers = Occurrences.Where(c => keys.Contains((c.At, c.Tokens)))
            .GroupBy(c => (c.At, c.Tokens)).Select(g => new PendingDebit(g.Key.At, g.Key.Tokens, g.Count()))
            .Concat(prior?.Unresolved ?? []).GroupBy(d => (d.At, d.Tokens)).Select(g => g.MaxBy(d => d.Count)!)
            .OrderBy(d => d.At).ThenBy(d => d.Tokens).ToArray();
        if (prior?.Reason == "settlement_pending") reason = prior.Reason;
        if (prior is not null && prior.Reason == reason && prior.Unresolved.SequenceEqual(blockers) &&
            prior.ObservedTokens >= observed) return null;
        var known = CalibrationArchive.Latest(KnownAt, gap, pendingAt, prior?.KnownAt);
        return new(reason, known, blockers, Math.Max(observed, prior?.ObservedTokens ?? 0));
    }

    private DebitWitness[]? Resolve(TargetDispute pending)
    {
        if (pending.Reason == "source_gap" && KnownAt <= pending.KnownAt) return null;
        if (pending.Reason == "settlement_pending" && _right.PossibleThrough is null) return null;
        var witnesses = new List<DebitWitness>();
        var assigned = Assigned.ToLookup(d => (d.Call.At, d.Call.Tokens));
        var occurrences = Occurrences.ToLookup(c => (c.At, c.Tokens));
        long outside = 0;
        foreach (var debit in pending.Unresolved)
        {
            var key = (debit.At, debit.Tokens);
            // Mere presence, even with a price, is not resolution. Count
            // only a confirmed member or a witness outside the same target.
            var inside = assigned[key].ToArray();
            var excluded = occurrences[key].Where(c => _left.Excludes(c, _right)).ToArray();
            if (inside.Length + excluded.Length < debit.Count) return null;
            foreach (var debitInSpan in inside)
            {
                var call = debitInSpan.Call;
                witnesses.Add(new(call.At, call.Tokens, QuotaEvidenceClock.Seen(call),
                    call.ChargeEarliest, call.ChargeLatest, false, debitInSpan.Included));
            }
            foreach (var call in excluded)
            {
                KnownAt = CalibrationArchive.Latest(KnownAt, QuotaEvidenceClock.Seen(call), null);
                witnesses.Add(new(call.At, call.Tokens, QuotaEvidenceClock.Seen(call),
                    call.ChargeEarliest, call.ChargeLatest, true, null));
            }
            outside += Math.Max(0, debit.Count - inside.Length) * debit.Tokens;
        }
        return Charged.Tokens + outside >= pending.ObservedTokens ? witnesses.ToArray() : null;
    }

    // Before target events, C3 could store the only copy of an ungraded
    // dispute in the closed meter. Recover individual occurrences, not a
    // window-wide veto. A grouped column is not an occurrence identifier.
    private static TargetDispute? LegacyDispute(CalibrationArchive archive, FrozenProjection log, DateTimeOffset end)
    {
        foreach (var horizon in new[] { "next10", "toWindowEnd" })
            if (archive.Scores.GetValueOrDefault($"score:{log.Id}:{horizon}") is { Withdrawal: { } prior } score &&
                score.End == end) return prior;
        foreach (var span in archive.SpanVersions(QuotaWindowEvidenceIndex.WindowId(log.Window)))
        {
            if (span.Stream != log.Stream || span.Regime != log.Regime || span.Start > log.At || span.End < end ||
                span.Quality.Length == 0 || span.Meter is not { } meter || meter.Source.Responses != meter.Usage.Length)
                continue;
            var left = meter.Readings.FirstOrDefault(r => r.At == log.At);
            var right = meter.Readings.FirstOrDefault(r => r.At == end);
            if (left is null || right is null) continue;
            var hard = meter.Source.Clock == "bracket";
            var possible = meter.Usage.Where(u => hard
                ? u.Latest > left.Earliest && u.Earliest <= right.Latest
                : u.At > log.At && u.At <= end).ToArray();
            bool Open(FrozenUsage u) => hard && (u.Earliest <= left.Latest || u.Latest > right.Earliest);
            var uncertain = possible.Where(u => Open(u) || u.High != u.Low).ToArray();
            if (uncertain.Length == 0) continue;
            var keys = uncertain.Select(u => (u.At, u.Tokens)).ToHashSet();
            var disputed = meter.Usage.Where(u => keys.Contains((u.At, u.Tokens)))
                .GroupBy(u => (u.At, u.Tokens)).Select(g => new PendingDebit(g.Key.At, g.Key.Tokens, g.Count()))
                .OrderBy(d => d.At).ThenBy(d => d.Tokens).ToArray();
            // Old meters have a closure clock, not per-call receipt times.
            return new(uncertain.Any(Open) ? "settlement_pending" : "unpriced_model",
                span.VisibleAt, disputed, possible.Sum(u => u.Tokens));
        }
        return null;
    }

    // A pre-upgrade archive can already contain a later solved window.
    // Do not resurrect an earlier dispute just because today's query lost
    // its witness. Never split a grouped meter into invented debit rows.
    private static (DateTimeOffset At, DebitWitness[] Proof)? LegacyResolution(
        CalibrationArchive archive, FrozenProjection log, DateTimeOffset end, TargetDispute dispute)
    {
        if (dispute.Unresolved.Length == 0) return null;
        foreach (var span in archive.SpanVersions(QuotaWindowEvidenceIndex.WindowId(log.Window)).Reverse())
        {
            if (span.VisibleAt <= dispute.KnownAt || span.Meter is not { } meter ||
                meter.Source.Clock != "bracket" || span.Stream != log.Stream || span.Regime != log.Regime) continue;
            var left = meter.Readings.FirstOrDefault(r => r.At == log.At);
            var right = meter.Readings.FirstOrDefault(r => r.At == end);
            if (left is null || right is null) continue;
            bool Outside(FrozenUsage u) => u.Latest <= left.Earliest || u.Earliest > right.Latest;
            bool Inside(FrozenUsage u) => u.Earliest > left.Latest && u.Latest <= right.Earliest && u.High == u.Low;
            if (meter.Source.Responses != meter.Usage.Length)
            {
                // Equal-incidence columns retain the exact target total.
                // This can corroborate an existing assessment only, not
                // prove the membership or price of an individual debit.
                var tokens = meter.Usage.Where(Inside).Sum(u => u.Tokens);
                if (tokens < dispute.ObservedTokens || !meter.Usage.All(u => Inside(u) || Outside(u))) continue;
                foreach (var horizon in new[] { "next10", "toWindowEnd" })
                    if (archive.Scores.GetValueOrDefault($"score:{log.Id}:{horizon}") is { Withdrawal: null } s &&
                        s.End == end && s.Tokens == tokens && s.TargetAvailableAt >= span.AvailableAt)
                        return (span.AvailableAt ?? span.End, []);
                continue;
            }
            var proof = new List<DebitWitness>();
            foreach (var debit in dispute.Unresolved)
            {
                var matches = meter.Usage.Where(u => u.At == debit.At && u.Tokens == debit.Tokens &&
                    (Outside(u) || Inside(u))).ToArray();
                if (matches.Length != debit.Count) break;
                foreach (var u in matches)
                    proof.Add(new(u.At, u.Tokens, span.AvailableAt ?? span.End,
                        u.Earliest, u.Latest, Outside(u), Outside(u) ? null : u.Low));
            }
            if (proof.Count == dispute.Unresolved.Sum(d => d.Count))
                return (span.AvailableAt ?? span.End, proof.ToArray());
        }
        return null;
    }
}
