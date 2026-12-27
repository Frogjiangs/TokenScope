using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudeCalibrationStore;
using static TokenScope.Core.ClaudeCode.Calibration.ClaudePartition;

namespace TokenScope.Core.ClaudeCode.Calibration;

// An approval must name the tested identity, stream and regime. v036 has
// no approvals. There is no environment switch that can enable all rules.
internal sealed record ClaudeApproval(string Stream, string Regime, string RuleIdentity,
    DateTimeOffset At, string EvidenceKey, string? Revokes = null);

internal sealed class ClaudeCalibrationService(string databasePath, TimeProvider? time = null,
    IReadOnlyList<ClaudeRule>? registered = null, IReadOnlyList<ClaudeApproval>? approvals = null)
{
    private readonly ClaudeCalibrationStore _store = new(databasePath);
    private DateTimeOffset Receipt() => (time ?? TimeProvider.System).GetUtcNow();

    private sealed record Series(ClaudePoolSlice[] Pools, ClaudeTrainingCatalog Training,
        List<ClaudeEntry<ClaudeSpan>> Spans, ClaudeOrigin[] Origins, ClaudeScore[] Scores,
        List<ClaudeCalibrationEvent> Events);

    internal async Task<IReadOnlyDictionary<string, ClaudeQualityUpdate>> ProcessAsync(
        ClaudeForecastRun run, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, ClaudeQualityUpdate>(StringComparer.Ordinal);
        if (run.Pools.Count == 0) return result;
        var t = run.Envelope.GeneratedAt;
        var k = run.Envelope.RecordedThrough;
        var live = t == k && run.Pools.All(p => p.Live) && run.Envelope.Mode != "retrospective";
        using var db = await _store.OpenAsync(!live, cancellationToken);
        var series = new List<Series>();
        foreach (var group in run.Pools.GroupBy(p => Stream(p.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pools = group.Where(p => p.T == t && p.K == k && ClaudeCalibrationSpans.Visible(p))
                .OrderBy(p => p.Id.Reset).ToArray();
            if (pools.Length == 0) continue;
            var receipt = Receipt();
            if (receipt < t || receipt < k) throw new InvalidOperationException("Future Claude evidence cutoff.");
            var spans = pools.SelectMany(ClaudeCalibrationSpans.Capture).ToArray();
            db.Append(ClaudeBook.Spans, spans.Select(s => (s, s.End)), receipt, cancellationToken);
            var stored = db.Read<ClaudeSpan>(ClaudeBook.Spans, group.Key, t, k, cancellationToken, history: true);
            var training = new ClaudeTrainingCatalog(stored);
            if (!live)
            {
                // A retrospective slice can report visible closed windows,
                // never a prediction issued before its evidence existed.
                series.Add(new(pools, training, stored, [], [], []));
                continue;
            }
            var origins = db.Read<ClaudeOrigin>(ClaudeBook.Journal, group.Key, t, k, cancellationToken)
                .Where(j => j.RecordedAt == j.Value.IssuedRecordedAt && j.Value.IssuedRecordedAt <= t)
                .Select(j => j.Value).ToArray();
            var prior = db.Read<ClaudeScore>(ClaudeBook.Scores, group.Key, t, k, cancellationToken)
                .Where(s => s.RecordedAt == s.Value.RecordedAt).Select(s => s.Value).ToArray();
            var events = db.Read<ClaudeCalibrationEvent>(ClaudeBook.Events, group.Key, t, k, cancellationToken)
                .Select(e => e.Value).ToList();
            var clock = new ClaudeClock(training);
            var actual = Reconcile(db, pools, origins, prior, events, clock, cancellationToken);
            foreach (var p in pools.Where(p => !p.IsClosed))
            {
                var existing = origins.Where(j => j.Window == p.WindowKey && j.Regime == p.Id.Regime).ToArray();
                var history = ClaudeQuality.FirstVisible(actual.Where(s => s.Regime == p.Id.Regime), t);
                var origin = clock.Freeze(p, existing, history, registered, receipt);
                if (origin is null) continue;
                var journal = origin with { IssuedRecordedAt = Receipt() };
                db.Append(ClaudeBook.Journal, new[] { (journal, journal.At) }, journal.IssuedRecordedAt, cancellationToken);
            }
            series.Add(new(pools, training, stored, origins, actual, events));
        }

        var issued = series.SelectMany(s => s.Origins).ToDictionary(j => j.Id);
        var closed = series.SelectMany(s => s.Training.Windows(null, t)).Select(e => e.Value.Window).ToHashSet();
        var votes = ClaudeQuality.Votes(series.SelectMany(s => s.Scores), issued, closed, t,
            registered?.Select(r => r.Identity).ToHashSet());
        foreach (var s in series)
        {
            var stream = Stream(s.Pools[0].Id);
            // A new reference price basis starts its own ballot. Old
            // receipts stay readable but cannot promote the new basis.
            var prices = s.Pools.GroupBy(p => p.Id.Regime)
                .ToDictionary(g => g.Key, g => ClaudeCalibrationSpans.Versions(g.Last().Calls));
            var ballots = votes.Where(v => v.Score.Stream == stream &&
                    prices.TryGetValue(v.Score.Regime, out var activePrices) &&
                    v.Origin.PriceVersion.SequenceEqual(activePrices))
                .GroupBy(v => (v.Score.Regime, v.Pair.RuleIdentity))
                .Select(g =>
                {
                    var model = g.First().Pair;
                    var blocks = s.Spans.Where(e => e.Value.Kind == "block" && e.Value.Regime == g.Key.Regime &&
                            closed.Contains(e.Value.Window) && e.Value.Parts.Any(p => p.Model == model.Model && p.Tier == model.Tier))
                        .Select(e => e.Value.Id).Distinct().Count();
                    return ClaudeQuality.Decide(g.ToArray(), blocks);
                }).ToArray();
            if (live) ApplyDecisions(db, s, ballots, t, cancellationToken);
            foreach (var p in s.Pools)
                result.Add(p.WindowKey, ClaudeQuality.Build(p, s.Training, s.Pools, s.Scores, ballots, s.Events));
        }
        return result;
    }

    private ClaudeScore[] Reconcile(Session db, ClaudePoolSlice[] pools, ClaudeOrigin[] issued, ClaudeScore[] prior,
        List<ClaudeCalibrationEvent> events, ClaudeClock clock, CancellationToken token)
    {
        var now = pools[0].T;
        var current = pools.ToDictionary(p => (p.WindowKey, p.Id.Regime));
        var eligibility = new ClaudeScoreEligibility(events, now);
        var saved = prior.ToDictionary(s => s.Id);
        var accepted = new List<ClaudeScore>();
        var append = new List<ClaudeScore>();
        var scoredAt = Receipt();
        foreach (var j in issued)
        {
            token.ThrowIfCancellationRequested();
            if (j.Ineligible is not null || j.FrozenAt >= now) continue;
            if (!current.TryGetValue((j.Window, j.Regime), out var pool))
            {
                // Retain an archived assessment if its raw window rotated
                // away. Never issue a new score without a current terminal.
                accepted.AddRange(prior.Where(s => s.ForecastId == j.Id));
                continue;
            }
            Assess("next10", null);
            Assess("toWindowEnd", null);
            foreach (var candidate in j.Candidates) Assess("next10", candidate);

            void Assess(string horizon, ClaudeTrial? candidate)
            {
                var id = j.ScoreKey(horizon, candidate);
                var evaluation = clock.Earn(j, pool, horizon, scoredAt, scoredAt, candidate);
                var previous = saved.GetValueOrDefault(id);
                if (!eligibility.Admit(j, pool, horizon, candidate, id, previous, evaluation)) return;
                if (previous is null) append.Add(evaluation.Score!);
                else accepted.Add(previous); // Never replace or re-date a receipt on restoration.
            }
        }
        var received = Receipt();
        var newRows = append.Select(s => s with { RecordedAt = received }).ToArray();
        db.Append(ClaudeBook.Scores, newRows.Select(s => (s, s.End)), received, token);
        db.Append(ClaudeBook.Events, eligibility.Changes.Select(e => (e, e.At)), received, token);
        if (received <= now)
        {
            accepted.AddRange(newRows);
            events.AddRange(eligibility.Changes);
        }
        return ClaudeScoreEligibility.Active(accepted, events, now);
    }

    private void ApplyDecisions(Session db, Series s, ClaudeBallot[] ballots, DateTimeOffset now, CancellationToken token)
    {
        var stream = Stream(s.Pools[0].Id);
        var available = s.Scores.Select(x => x.Id).ToHashSet();
        var actions = new List<ClaudeCalibrationEvent>();
        foreach (var pool in s.Pools.GroupBy(p => p.Id.Regime).Select(g => g.Last()))
        {
            var regime = pool.Id.Regime;
            var prior = s.Events.Where(e => e.Regime == regime && e.EffectiveAt <= now && e.Evidence is not null)
                .GroupBy(e => e.RuleIdentity).Select(g => g.OrderBy(e => e.At).Last()).ToDictionary(e => e.RuleIdentity);
            var authority = (approvals ?? []).Where(a => a.Stream == stream && a.Regime == regime && a.At <= now &&
                !string.IsNullOrWhiteSpace(a.EvidenceKey)).GroupBy(a => a.RuleIdentity)
                .ToDictionary(g => g.Key, g => g.OrderBy(a => a.At).Last());
            foreach (var current in prior.Values.Where(e => e.State == "promoted"))
            {
                authority.TryGetValue(current.RuleIdentity, out var approval);
                if (approval?.Revokes != current.Id && current.ScoreKeys.All(available.Contains)) continue;
                var sources = approval?.Revokes == current.Id ? [approval.EvidenceKey] :
                    current.ScoreKeys.Where(id => !available.Contains(id)).ToArray();
                actions.Add(current with
                {
                    Id = Record(pool.Id, now, current.RuleIdentity, "revoked"), Window = pool.WindowKey,
                    At = now, EffectiveAt = now, State = "revoked", OldK = current.NewK, NewK = null,
                    Revokes = current.Id, SourceKeys = sources
                });
            }
            foreach (var ballot in ballots.Where(b => b.Votes[0].Score.Regime == regime))
            {
                var rule = ballot.Votes[0].Trial.Rule;
                if (!authority.TryGetValue(rule.Identity, out var approval) || approval.Revokes is not null ||
                    actions.Any(e => e.RuleIdentity == rule.Identity && e.Regime == regime)) continue;
                prior.TryGetValue(rule.Identity, out var last);
                var enabled = last?.State == "promoted";
                if (enabled ? !ballot.Demote : !ballot.Promote) continue;
                if (last is { State: "revoked" } && approval.At <= last.At) continue;
                var state = enabled ? "demoted" : "promoted";
                var proof = ballot.Evidence with { Status = state, StatusText = enabled ? "已降级" : "已晋升" };
                actions.Add(new(Record(pool.Id, now, rule.Identity, state), stream, regime, pool.WindowKey,
                    now, rule.Model, rule.Tier, state, rule.Identity, rule.Version, last?.NewK,
                    enabled ? null : proof.K, now, ballot.Votes.Select(v => v.Trial.Training.SpanId).Distinct().ToArray(),
                    ballot.Votes.Select(v => v.Score.Id).ToArray(), null, proof, [approval.EvidenceKey]));
            }
        }
        var receipt = Receipt();
        db.Append(ClaudeBook.Events, actions.Select(e => (e, e.At)), receipt, token);
        if (receipt <= now) s.Events.AddRange(actions);
    }
}
