using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed record ClaudeCluster(ClaudePoolId Id, ClaudeObservation[] Frames,
    ClaudeMeterEvidence[] Proof, string Source)
{
    public ClaudeObservation Last => Frames[^1];
    public bool Accepts(string model) => Id.Scope is null || Id.Members.Contains(model, StringComparer.Ordinal);
}

internal sealed record ClaudeExternalChange(string Key, string Channel, double Points, string Start,
    string End, bool Adjacent, string Decision);
internal sealed record ClaudeExternal(IReadOnlyDictionary<string, double> Rows, Dictionary<string, double> Deltas,
    ClaudeExternalChange[] Increments, bool Observed)
{
    public double Confirmed => Increments.Where(x => x.Decision == "external").Sum(x => x.Points);
    public double Pending => Increments.Where(x => x.Decision == "pending").Sum(x => x.Points);
}

internal sealed record ClaudeExcludedSpan(string Start, string End, DateTimeOffset From, DateTimeOffset To,
    double Points, string Reason);
internal sealed record ClaudePool(ClaudeCluster Cluster, ClaudePoolSlice Slice, ClaudeExternal External,
    ClaudeDebit[] Activity, ClaudeExcludedSpan[] Excluded)
{
    public ClaudePoolId Id => Cluster.Id;
    public ClaudeEndpoint? Last => Slice.Readings.LastOrDefault(x => x.Key == Cluster.Last.Fact.Key);
    public bool Active => Slice.Phase is "active" or "exhausted";
    public bool Spent => Slice.Phase == "exhausted";
    public string Key => Id.WindowKey;
    public string Source => Cluster.Source;
    public bool Optional => !Active && Id.Scope is not null && !Cluster.Last.Fact.NotApplicableVerified;
    public ClaudeDebit[] InHours(int hours) => Activity.Where(x => x.At >= Slice.T.AddHours(-hours) && x.At < Slice.T).ToArray();
}

internal static class ClaudePools
{
    private const string Five = ClaudeQuotaScopes.FiveHour;
    private const string Week = ClaudeQuotaScopes.WeeklyAll;
    private const string Scoped = ClaudeQuotaScopes.WeeklyScoped;
    internal static string? Reference(string[] observed) =>
        observed.Contains(ClaudeModelPricing.CurrentOpus) ? ClaudeModelPricing.CurrentOpus :
        observed.Contains("claude-opus-5-5") ? "claude-opus-5-5" : observed.FirstOrDefault();
    internal static string? Scope(ClaudeReadingFact r) => r.Kind != Scoped || string.IsNullOrWhiteSpace(r.Scope)
        ? null : r.Scope.Contains(':') ? r.Scope : "model:" + r.Scope;

    private static string[] Members(ClaudeForecastInput input, ClaudeReadingFact r, string? scope)
    {
        if (scope is null) return [];
        var names = r.ApplicableModels ?? input.Members.GetValueOrDefault(scope) ?? [];
        return names.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    internal static ClaudeCluster[] Clusters(ClaudeSnapshot snapshot, ClaudeActor actor)
    {
        var buckets = new Dictionary<(string Kind, string? Scope, DateTimeOffset Anchor), List<ClaudeObservation>>();
        var duplicate = snapshot.Observations.Where(x => actor.Same(x.Actor) && x.Fact.LimitIndex.HasValue)
            .GroupBy(x => (x.Fact.FrameKey, x.Fact.LimitIndex)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var obs in snapshot.Observations)
        {
            var r = obs.Fact;
            if (!actor.Same(obs.Actor) || r.Reset is not { } reset || r.Kind is not (Five or Week or Scoped)
                || duplicate.Contains((r.FrameKey, r.LimitIndex))) continue;
            var scope = Scope(r);
            if (r.Kind == Scoped && (scope is null || r.LimitIndex is null)) continue;
            var duration = TimeSpan.FromMinutes(r.Kind == Five ? 300 : 10080);
            if (r.At < reset - duration - TimeSpan.FromSeconds(180) || r.At >= reset.AddSeconds(180)) continue;
            var matching = buckets.Keys.Where(x => x.Kind == r.Kind && x.Scope == scope &&
                Math.Abs((x.Anchor - reset).TotalSeconds) <= 180).Take(2).ToArray();
            if (matching.Length > 1) continue;
            var key = matching.Length == 1 ? matching[0] : (r.Kind, scope, reset);
            if (!buckets.TryGetValue(key, out var rows)) buckets.Add(key, rows = []);
            rows.Add(obs);
        }
        var result = new List<ClaudeCluster>();
        foreach (var ((kind, scope, anchor), list) in buckets)
        {
            var rows = list.OrderBy(x => x.Fact.Latest ?? x.Fact.At).ThenBy(x => x.Fact.At)
                .ThenBy(x => ClaudeSnapshot.IsConfig(x.Fact.Source)).ThenBy(x => x.Fact.Key, StringComparer.Ordinal).ToArray();
            var last = rows[^1].Fact;
            var minutes = kind == Five ? 300 : 10080;
            var code = scope is null ? kind : kind + ":" + scope;
            var epoch = (long)Math.Round((anchor - DateTimeOffset.UnixEpoch).TotalSeconds);
            var key = FormattableString.Invariant($"{actor.Account}.{actor.Org}:{actor.Plan}:{kind}:{scope?.Replace(":", "%3A") ?? "all"}:{minutes}:{epoch}");
            var id = new ClaudePoolId(actor.Account, actor.Org, actor.Plan!, actor.Regime!, kind, scope, minutes,
                code, key, anchor.AddMinutes(-minutes), last.Reset!.Value, Members(snapshot.Input, last, scope));
            var proof = snapshot.Evidence.Where(x => actor.Owns(x.AccountKey, x.OrgKey) &&
                rows.Any(r => r.Fact.Instance == x.Instance) && (x.LimitId is null || x.LimitId == code)).ToArray();
            var source = FormattableString.Invariant($"{key}:{id.Regime}:{snapshot.T:O}:{snapshot.K:O}:v036");
            result.Add(new(id, rows, proof, source));
        }
        return result.OrderBy(x => x.Last.Fact.At).ThenBy(x => x.Id.LimitId, StringComparer.Ordinal).ToArray();
    }

    internal static (string Source, double Step, string Mode) Quantization(ClaudeReadingFact r)
    {
        var config = ClaudeSnapshot.IsConfig(r.Source);
        var step = r.Step ?? (config && r.Rounding is null or "precise" ? 0.1 : 1);
        var mode = r.Rounding switch
        {
            "round" or "ceil" or "floor" => r.Rounding,
            "precise" when config => "precise",
            null when config && step < 1 => "precise",
            _ => "unknown"
        };
        var source = config ? "S2" : ClaudeSnapshot.IsDesktop(r.Source) ? "S3" :
            r.Source is "S4" or ClaudeQuotaSources.TranscriptLimitEvent ? "S4" : "S1";
        return (source, step, mode);
    }

    private static ClaudeEndpoint? Read(ClaudeSnapshot snapshot, ClaudeCluster p, ClaudeObservation observation)
    {
        var r = observation.Fact;
        if (!Members(snapshot.Input, r, p.Id.Scope).SequenceEqual(p.Id.Members)) return null;
        var capacity = p.Id.Scope is null ? 100 : r.AllowanceWeekly;
        if (capacity is not > 0 or > 100) return null;
        var factor = capacity.Value / 100;
        var percent = r.Percent ?? (p.Id.Scope is not null ? r.UsedWeekly / factor : null);
        if (percent is null || !double.IsFinite(percent.Value) || percent < 0) return null;
        var (source, nativeStep, mode) = Quantization(r);
        if (!double.IsFinite(nativeStep) || nativeStep <= 0) return null;
        var step = nativeStep * factor;
        var value = factor * percent.Value;
        var precise = mode == "precise";
        if (r.UsedWeekly is { } share && p.Id.Scope is not null && Math.Abs(share - value) > step / 2 + 1e-12) return null;
        var rounding = precise ? "unknown" : mode;
        var half = precise || rounding == "round" ? step / 2 : step;
        var low = Math.Max(0, value - (rounding == "floor" ? 0 : half));
        var high = Math.Min(capacity.Value, value + (rounding == "ceil" ? 0 : half));
        var censored = percent >= 100 || r.Rejected;
        if (censored)
        {
            if (percent < 100 && r.Rejected) return null;
            low = Math.Min(low, capacity.Value - half);
            high = capacity.Value;
        }
        var evidence = p.Proof.Where(e => e.Target == r.Key).ToArray();
        var exact = false;
        var visible = observation.Visible;
        var confirmations = evidence.Where(e => e.Kind is "measurement" or "exhaustion" &&
            e.Source is not (null or "" or "S1" or "S2") && e.Source != r.Source).ToArray();
        foreach (var mark in confirmations)
        {
            var amount = mark.Kind == "exhaustion" ? capacity.Value : mark.Points;
            if (amount is not { } n || !double.IsFinite(n) || n < low - 1e-9 || n > high + 1e-9) return null;
            value = low = high = n;
            exact = true;
            censored = false;
            visible = ClaudeSnapshot.Max(visible, mark.RecordedAt);
        }
        var earliest = r.Earliest ?? p.Id.Start;
        var latest = r.Latest ?? r.At;
        if (earliest > latest || latest > r.At) return null;
        var effective = earliest == latest ? latest : r.At;
        // The same family governs the offset in the LP and which reported
        // endpoints can share one step of error. An independent measurement
        // can tighten an endpoint without changing its native quantizer.
        var family = FormattableString.Invariant(
            $"{source}:{p.Id.Regime}:{p.Id.LimitId}:{capacity.Value:R}:{nativeStep:R}:{mode}:{r.Family ?? "default"}");
        var absolute = precise || exact;
        var meter = new JointReading(r.At, (int)Math.Round(Math.Min(100, percent.Value) / nativeStep), source,
            absolute ? low : null, absolute ? high : null, family, rounding, step, earliest, latest, censored ? "lower" : "none");
        var water = evidence.Where(e => e.Kind is "watermark" or "restart" &&
            e.Through <= latest && latest <= e.At).Select(e => e.Key).ToArray();
        var closed = evidence.Where(e => e.Kind == "window_close" && e.At >= p.Id.Reset).Select(e => e.Key).ToArray();
        return new ClaudeEndpoint(r.Key, r.FrameKey, r.At, effective, visible, value, low, high, capacity.Value,
            factor, meter, censored, exact, r.IsActive == false ? percent > 0 : r.IsActive ?? source != "S2", exact && low == capacity.Value,
            false, water, closed) { Revision = r.Revision };
    }

    private static bool Applies(ClaudeDeclaration branch, ClaudePoolId id) =>
        (branch.Limits is null || branch.Limits.Contains(id.LimitId, StringComparer.Ordinal))
        && (branch.Payment == "plan" || branch.Payment == "wrap_up" && id.LimitKind != Five);

    private static ClaudeDebit? Debit(ClaudeCluster p, ClaudeCharge x,
        IReadOnlyDictionary<string, string>? assignment, (DateTimeOffset Through, DateTimeOffset At)[] marks)
    {
        if (!p.Accepts(x.Model) || x.Account is not null && x.Account != p.Id.AccountKey ||
            x.Org is not null && x.Org != p.Id.OrgKey) return null;
        var selected = assignment?.GetValueOrDefault(x.Key);
        var paths = x.Claims.Where(b => selected is null || selected == b.Id).ToArray();
        var branches = new ClaudeChargeBranch[paths.Length];
        var applied = 0;
        for (var i = 0; i < paths.Length; i++)
        {
            var b = paths[i];
            var include = Applies(b, p.Id);
            var lo = b.Earliest < x.At ? x.At : b.Earliest;
            var hi = b.Latest ?? p.Id.Reset;
            var bad = lo > hi;
            if (bad) (lo, hi) = (x.At, p.Id.Reset);
            if (include)
            {
                applied++;
                foreach (var w in marks)
                    if (x.At <= w.Through && lo <= w.At && w.At < hi) hi = w.At;
            }
            branches[i] = new(b.Id, b.Payment, b.Limits, b.Earliest, b.Latest ?? p.Id.Reset,
                include, include ? lo : null, include ? hi : null, bad && include);
        }
        if (applied == 0) return null;
        var sameEpoch = x.Owner?.Regime == p.Id.Regime && x.Owner.Plan == p.Id.Plan;
        // A regime goes on after a login file was read in steps. What was used under another one in between is a gap, not nothing.
        if (x.Owner?.Regime is not null && !sameEpoch && (x.At <= p.Frames[0].Fact.At || x.At >= p.Last.Fact.At)) return null;
        var route = x.Owner is null ? "unattributed" : !sameEpoch ? "unverified_epoch" :
            applied == paths.Length ? "plan" : x.Payment == "unknown_route" ? "unknown_route" : "route_conflict";
        return new ClaudeDebit(x.Key, x.At, x.Raw.RecordedAt!.Value, x.Visible, x.Raw.ChargeRevision,
            x.Decision?.Revision, x.Model, x.Raw.Tier, x.Column, x.Raw.Parts, x.Raw.Subagent, x.Price?.Version, x.Units,
            route, route == "plan", branches)
        { Price = x.Price, DecisionRule = x.Decision?.Rule, DecisionRecordedAt = x.Decision?.RecordedAt,
            OwnerKey = x.Raw.OwnerKey };
    }

    private static ClaudeExternal Channels(ClaudeCluster p, ClaudeEndpoint[] readings, List<ClaudeGap> gaps)
    {
        var facts = p.Frames.ToDictionary(x => x.Fact.Key, x => x.Fact, StringComparer.Ordinal);
        var frames = readings.Where(r => p.Id.LimitKind == Week && r.Reading.Source == "S2")
            .GroupBy(r => r.EffectiveAt).Select(g => g.Last()).OrderBy(r => r.EffectiveAt).ToArray();
        var previous = new Dictionary<string, (ClaudeEndpoint Reading, double Used, int Index)>();
        var changes = new List<ClaudeExternalChange>();
        var delta = new Dictionary<string, double>();
        IReadOnlyDictionary<string, double> rows = new Dictionary<string, double>();
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            delta.Clear();
            rows = facts[frame.Key].Channels ?? new Dictionary<string, double>();
            foreach (var (channel, used) in rows)
            {
                if (channel == "claude_code" || !double.IsFinite(used)) continue;
                if (previous.TryGetValue(channel, out var last))
                {
                    var d = used - last.Used;
                    if (d >= 0 && i == last.Index + 1) delta[channel] = d;
                    if (d > 0)
                    {
                        var key = string.Join('|', p.Id.WindowKey, p.Id.Regime, channel, last.Reading.FrameKey, frame.FrameKey);
                        var decision = p.Proof.Where(e => e.Kind == "channel" && e.Target == key)
                            .MaxBy(e => e.RecordedAt)?.State ?? "pending";
                        changes.Add(new(key, channel, d, last.Reading.FrameKey, frame.FrameKey, i == last.Index + 1, decision));
                        if (decision != "covered")
                        {
                            var from = last.Reading.Reading.Earliest!.Value;
                            var to = frame.Reading.Latest!.Value;
                            var confirmed = decision == "external" && from < to;
                            gaps.Add(new(key, confirmed ? "external" : "unverified_external",
                                from, to, true, confirmed ? d : null));
                        }
                    }
                }
                previous[channel] = (frame, used, i);
            }
        }
        return new(rows, delta, changes.ToArray(), previous.Count != 0);
    }

    private static (ClaudeReportPair[], ClaudeExcludedSpan[]) Pair(ClaudeEndpoint[] readings, ClaudeDebit[] calls,
        List<ClaudeGap> gaps, IReadOnlyList<DateTimeOffset> restarts)
    {
        var ticks = readings.Where(r => r.Active).ToArray();
        var primary = ticks.Any(x => x.Reading.Source == "S1") ? "S1" : "S2";
        var pairs = new List<ClaudeReportPair>();
        var exclusions = new List<ClaudeExcludedSpan>();
        ClaudeEndpoint? first = null, last = null;
        void Close()
        {
            if (first is null || last is null || first == last) return;
            var a = first.EffectiveAt;
            var b = last.EffectiveAt;
            var members = calls.Where(x => x.At > a && x.At <= b).ToArray();
            var external = gaps.Where(g => g.Kind == "external" && g.Latest > a && g.Latest <= b).ToArray();
            var points = last.Used - first.Used - external.Sum(g => g.Points!.Value);
            if (members.Length == 0 || points <= 0) return;
            if (members.Any(x => x.Units is null))
            {
                exclusions.Add(new(first.Key, last.Key, a, b, points, "unpriced"));
                return;
            }
            pairs.Add(new(first.Key, last.Key, a, b, points, first.Exact && last.Exact ? 0 : first.Reading.Step!.Value,
                members.Sum(x => x.Units!.Value), members.Sum(x => x.Parts.Total),
                members.Select(x => x.Key).ToArray(), external.Select(g => g.Key).ToArray()));
        }
        var interrupted = false;
        foreach (var r in ticks)
        {
            // Auxiliary observations stay in the physical fit. They must not
            // let a report span bridge a switch away from and back to primary.
            if (r.Reading.Source != primary)
            {
                interrupted = true;
                continue;
            }
            if (r.Censored)
            {
                Close();
                first = last = null;
                continue;
            }
            if (last is not null && (interrupted || r.Reading.Family != last.Reading.Family ||
                gaps.Any(g => g.Kind != "external" && (g.OpenLower
                    ? g.Earliest < r.EffectiveAt && g.Latest > last.EffectiveAt
                    : g.Earliest > last.EffectiveAt && g.Earliest <= r.EffectiveAt)) ||
                restarts.Any(t => last.EffectiveAt < t && t <= r.EffectiveAt)))
            {
                Close();
                exclusions.Add(new(last.Key, r.Key, last.EffectiveAt, r.EffectiveAt, r.Used - last.Used, "gap_or_unit_change"));
                first = null;
            }
            interrupted = false;
            first ??= r;
            last = r;
        }
        Close();
        return (pairs.ToArray(), exclusions.ToArray());
    }

    private static Estimate? Scale(ClaudeReportPair[] pairs)
    {
        var value = (double)pairs.Sum(x => x.Units);
        var delta = pairs.Sum(x => x.Points);
        var err = pairs.Sum(x => x.Error);
        return delta > 0 && value > 0 ?
            new Estimate(value / delta, value / (delta + err), delta > err ? value / (delta - err) : null) : null;
    }

    internal static Estimate? BeforeChange(ClaudePool p, DateTimeOffset through)
    {
        var slice = p.Slice;
        var prefix = slice.Readings.Where(x => x.EffectiveAt <= through).ToArray();
        var restarts = prefix.Where(x => slice.Segments.Any(z => z.RestartKey is not null &&
            x.WatermarkKeys.Contains(z.RestartKey))).Select(x => x.EffectiveAt).ToArray();
        var (pairs, _) = Pair(prefix, slice.Calls, slice.Gaps.ToList(), restarts);
        return Scale(pairs);
    }

    private static ClaudeSegment[] Segments(ClaudeCluster p, ClaudeEndpoint[] readings, ClaudeDebit[] calls,
        List<ClaudeGap> gaps, IReadOnlyList<(DateTimeOffset From, ClaudeMeterEvidence? Proof)> starts, string[] columns)
    {
        var result = new List<ClaudeSegment>();
        foreach (var (from, proof) in starts)
        {
            var stop = gaps.Where(g => g.Kind != "external" && g.Earliest >= from)
                .Select(g => (DateTimeOffset?)g.Earliest).Min();
            var points = readings.Where(r => r.Active && r.Reading.Latest >= from &&
                (stop is null || r.Reading.Latest < stop)).ToArray();
            if (points.Length == 0) continue;
            var through = points.Max(x => x.Reading.Latest!.Value);
            var active = calls.Where(x => x.MaySettleBy(through) &&
                (proof is null || x.Branches.Any(b => b.Applies && b.To > from))).ToArray();
            if (active.Length == 0 && proof is null && points.Length == 1) continue;
            var usage = active.Select(x => new JointUsage(x.At, x.Column,
                x.Required && x.Units is { } cost ? (double)cost : 0,
                x.Units is { } high ? (double)high : double.PositiveInfinity, x.Parts.Total,
                x.Branches.Where(b => b.Applies).Min(b => b.FromAt), x.Branches.Where(b => b.Applies).Max(b => b.To))).ToArray();
            var increments = gaps.Where(g => g.Kind == "external" && g.Earliest < through &&
                (proof is null || g.Latest > from)).ToArray();
            var external = increments.Select(g => new JointGap(g.Latest, g.Key, g.Points!.Value, g.Points.Value,
                points.Select(r => r.Reading.Latest!.Value).Where(t => t > g.Earliest && t <= g.Latest)
                    .DefaultIfEmpty(g.Latest).Min(), g.Latest)).ToArray();
            var observed = usage.Select(x => x.Model).Distinct().Order(StringComparer.Ordinal).ToArray();
            var reference = Reference(observed) ?? p.Id.Members.FirstOrDefault() ?? columns.FirstOrDefault();
            if (reference is null) continue;
            var norm = columns.Concat(observed).Append(reference).Distinct()
                .Order(StringComparer.Ordinal).ToDictionary(x => x, _ => 1d, StringComparer.Ordinal);
            JointInterval? opening = proof is { OpeningLow: { } lo, OpeningHigh: { } hi } ? new(lo, hi) : null;
            var window = new JointWindow(reference, points.Select(x => x.Reading).ToArray(), usage, [],
                ResetAt: p.Id.Start, Opening: opening, GapEvidence: external);
            result.Add(new(p.Source, points.Select(x => x.Key).ToArray(), active.Select(x => x.Key).ToArray(),
                increments.Select(g => g.Key).ToArray(), window, norm, proof?.Key));
        }
        return result.ToArray();
    }

    internal static ClaudePool Build(ClaudeSnapshot snap, ClaudeCluster cluster, IReadOnlyList<ClaudeCharge> calls,
        string[] columns, IReadOnlyDictionary<string, string>? assignment, bool solve)
    {
        var id = cluster.Id;
        var frames = cluster.Frames.Select(o => Read(snap, cluster, o)).OfType<ClaudeEndpoint>().ToArray();
        var latest = frames.ToDictionary(x => x.Key, x => x.Reading.Latest!.Value);
        var marks = cluster.Proof.Where(x => x.Kind is "watermark" or "restart" && latest.ContainsKey(x.Target)
                    && x.Through <= latest[x.Target] && latest[x.Target] <= x.At)
            .Select(x => (x.Through!.Value, latest[x.Target])).ToArray();
        var rows = new List<ClaudeDebit>();
        var activity = new List<ClaudeDebit>();
        var gaps = new List<ClaudeGap>();
        var day = snap.T.AddHours(-24);
        foreach (var x in calls)
        {
            var inWindow = x.At >= id.Start && x.At < id.Reset && x.At <= snap.T;
            var inDay = x.At >= day && x.At < snap.T;
            if (!inWindow && !inDay) continue;
            var debit = Debit(cluster, x, assignment, marks);
            if (debit is null) continue;
            if (debit.Route is "unattributed" or "unverified_epoch")
            {
                if (inWindow) gaps.Add(new(debit.Key, debit.Route, debit.Branches.Where(b => b.Applies).Min(b => b.FromAt)!.Value,
                    debit.Branches.Where(b => b.Applies).Max(b => b.To)!.Value));
                continue;
            }
            if (inWindow) rows.Add(debit);
            if (inDay) activity.Add(debit);
        }
        foreach (var x in snap.Side.Where(x => x.AccountKey == id.AccountKey && x.OrgKey == id.OrgKey &&
            x.At >= id.Start && x.At < id.Reset && (x.Model is null || cluster.Accepts(x.Model))))
        {
            var to = marks.Where(m => m.Item1 >= x.At).Select(m => m.Item2).DefaultIfEmpty(id.Reset).Min();
            gaps.Add(new(x.Key, x.Kind, x.At, to));
        }
        var external = Channels(cluster, frames, gaps);
        var starts = new List<(DateTimeOffset From, ClaudeMeterEvidence? Proof)> { (id.Start, null) };
        foreach (var proof in cluster.Proof.Where(x => x.Kind == "restart" && x.OpeningLow >= 0 &&
            x.OpeningHigh >= x.OpeningLow && latest.ContainsKey(x.Target) && x.Through <= latest[x.Target] &&
            latest[x.Target] <= x.At).OrderBy(x => latest[x.Target]))
        {
            var before = gaps.Where(g => g.Kind != "external" && g.Earliest <= latest[proof.Target]).ToArray();
            if (before.Length > 0 && before.All(g => g.Earliest <= proof.Through)) starts.Add((latest[proof.Target], proof));
        }
        var db = rows.ToArray();
        frames = frames.Select(r => r with { Proven = r.Active && !r.Censored && r.WatermarkKeys.Length > 0 &&
            r.Reading.Earliest == r.Reading.Latest && !db.Any(x => x.Branches.Any(b => b.Applies &&
                b.FromAt <= r.EffectiveAt && r.EffectiveAt < b.To)) }).ToArray();
        var last = cluster.Last.Fact;
        var current = frames.LastOrDefault(x => x.Key == last.Key);
        var phase = snap.T >= id.Reset ? "reset_pending" :
            snap.T - (last.Latest ?? last.At) > TimeSpan.FromMinutes(15) ? "stale" :
            current is not { Active: true } || id.Scope is not null && id.Members.Length == 0
                ? "no_window" : current.Exhausted ? "exhausted" : "active";
        var (pairs, excluded) = Pair(frames, db, gaps, starts.Skip(1).Select(x => x.From).ToArray());
        var scale = Scale(pairs);
        var selected = pairs.SelectMany(x => x.UsageKeys).ToHashSet(StringComparer.Ordinal);
        var segments = Segments(cluster, frames, db, gaps, starts, columns);
        var slice = new ClaudePoolSlice(id, snap.T, snap.K, snap.Input.Live, phase, cluster.Source,
            frames, db, gaps.ToArray(), pairs, segments, cluster.Proof, scale)
        {
            ReportConditional = db.Any(x => !x.Required && selected.Contains(x.Key)),
            Fit = solve && phase is "active" or "exhausted" && segments.Length > 0 ? segments[^1].Solve() : null
        };
        return new(cluster, slice, external, activity.ToArray(), excluded);
    }
}
