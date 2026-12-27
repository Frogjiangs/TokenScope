using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>
/// Causal replay and live calibration share one implementation. A crossing
/// freezes the forecast before any newly matured label can affect training.
/// </summary>
internal sealed class QuotaCalibration
{
    private readonly CalibrationArchive _archive;
    private readonly string _stream;
    private readonly string _scope;
    private readonly string _mode;
    private readonly bool _approved;
    private readonly DateTimeOffset _now;
    private readonly QuotaWallActivity _activity;
    public QuotaCalibrationFit Fit { get; private set; }
    public ForecastQuality Quality { get; }
    private readonly string _clock;
    private readonly List<(DateTimeOffset At, TimeSpan Lag)> _lagHistory = [];
    private FrozenMeter[] _prior = [];
    public FrozenMeter[] Prior => _prior;
    public ForecastValidation Validation { get; }

    public QuotaCalibration(CalibrationArchive data, QuotaBacktest replay, string scope,
        string limit, string slot, string mode, DateTimeOffset now, bool approved, QuotaWallActivity activity,
        string clock = "verified")
    {
        _archive = data;
        _activity = activity;
        _now = now;
        _clock = clock;
        _stream = $"{scope}:{limit}:{slot}";
        _scope = scope;
        _mode = mode;
        _approved = approved;
        var initial = replay.Tracks.FirstOrDefault().Window;
        var opening = initial?.First.At ?? now;
        var older = new QuotaWindowEvidenceIndex(data, _stream, data.Live ? now : opening).Windows.LastOrDefault(x => x.End < opening);
        var regime = older?.Regime ?? $"{_stream}:initial";
        Fit = new(data, _stream, regime, initial?.First.At ?? now, _approved);
        foreach (var (w, changes) in replay.Tracks)
        {
            var imposed = changes.Events.FirstOrDefault(e =>
                e.Change is { State: "confirmed", Basis: "H1" or "H2" });
            if (imposed is not null) regime = $"{_stream}:{imposed.Change.At!.Value.UtcTicks}";
            var next = replay.Tracks.FirstOrDefault(x => x.Window.First.At > w.First.At).Window;
            var closed = next is not null || w.Reset <= now || w.High == 100;
            var to = next is null ? now : next.First.At;
            if (w.Reset < to) to = w.Reset;
            if (w.High == 100) to = w.Jumps.LastOrDefault()?.To ?? w.First.At;
            var timeline = replay.Clocks[w];
            var index = timeline.Index;
            var prices = timeline.Prices;
            var start = w.First.At;
            foreach (var sw in QuotaBacktest.RegimeSwitches(changes))
            {
                var boundary = sw.Change.At!.Value;
                Measure(w, changes, index, timeline, prices, regime, start, boundary, null, false);
                regime = $"{_stream}:{boundary.UtcTicks}";
                start = boundary;
            }
            DateTimeOffset? closedAt = closed ? timeline.Close(to, next) : null;
            var priorCuts = !data.Live && closedAt > to
                ? timeline.EarlierClosures(to, next, closedAt.Value, replay.Tracks.Select(t => t.Window)) : null;
            Measure(w, changes, index, timeline, prices, regime, start, to, closedAt, true, priorCuts);
            _lagHistory.AddRange(w.Meter.Lags.Select(l => (timeline.Through(l.At), l.Lag)));
        }
        var evidence = new QuotaWindowEvidenceIndex(data, _stream, now);
        var windows = evidence.Windows.Where(x => x.Regime == regime).ToArray();
        var targets = VisibleTargets(data, _stream, now, evidence).Where(x => x.Regime == regime).ToArray();
        var scores = targets.Where(s => s.Withdrawal is null).ToArray();
        var nextScores = scores.Where(x => x.Horizon == "next10").ToArray();
        var endScores = scores.Where(x => x.Horizon == "toWindowEnd").ToArray();
        var pointLabels = nextScores.Where(s => s.ActualHigh.HasValue).ToArray();
        var nextHits = QuotaCalibrationFit.Coverage(nextScores);
        var endHits = QuotaCalibrationFit.Coverage(endScores);
        var byWindow = scores.ToLookup(x => x.Window);
        var journal = VisibleJournal(data, _stream, now, evidence).Where(x => x.Regime == regime)
            .ToLookup(x => evidence.Resolve(x.Regime, x.Window));
        var trend = windows.Select(x => Trend(x.Reset, byWindow[x.Window], journal[x.Window])).ToArray();
        var active = Fit.Evidence.Values.Where(x => x.Status == "promoted").OrderBy(x => x.ModelId).ToArray();
        var candidates = Fit.Evidence.Values.Where(x => x.Status == "candidate").OrderBy(x => x.ModelId).ToArray();
        Quality = new(regime, CalibrationArchive.Version, windows.Length, Fit.Source,
            trend, nextHits, endHits, active, candidates, QuotaCalibrationFit.Drift(trend))
        {
            ScoringClock = data.ScoringClock, RevisedTargets = scores.Count(s => s.Revision > 0),
            WithdrawnTargets = targets.Length - scores.Length
        };
        var tokenErrors = pointLabels.Select(x => x.TokenError).OfType<double>().ToArray();
        Validation = new(pointLabels.Length == 0 ? null : pointLabels.Average(x => Math.Abs(x.SignedError) * x.Points),
            pointLabels.Length == 0 ? null : pointLabels.Average(x => Math.Abs(x.SignedError)) * 100,
            nextScores.Select(x => x.Window).Distinct().Count(), nextScores.Length, nextHits,
            Fit.Training.LastOrDefault()?.End, Fit.Next.Describe(nextHits), Fit.Tail.Describe(endHits),
            tokenErrors.Length == 0 ? null : 100 * tokenErrors.Average(Math.Abs));
    }

    private static bool IsOrigin(string trigger) => trigger is "open" or "jump" or "jump_hour";

    private static IEnumerable<FrozenProjection> VisibleJournal(CalibrationArchive data,
        string stream, DateTimeOffset through, QuotaWindowEvidenceIndex evidence, bool originsOnly = false)
    {
        // A clock-only entry can win a tie with a crossing in an overlapping
        // capture. Resolve every entry at candidate instants, not just jumps.
        var instants = originsOnly ? data.Journal.Values.Where(x => x.Stream == stream && x.VisibleAt <= through &&
            IsOrigin(x.Trigger)).Select(x => x.At.UtcTicks).ToHashSet() : null;
        return data.Journal.Values.Where(x => x.Stream == stream && x.VisibleAt <= through &&
                (instants is null || instants.Contains(x.At.UtcTicks)) &&
                evidence.Contains(x.Regime, x.Window, x.At, x.At, data.Live && x.RecordedAt.HasValue))
            .OrderBy(x => x.At).ThenByDescending(x => evidence.Resolve(x.Regime, x.Window) == x.Window)
            .ThenBy(x => x.Window, StringComparer.Ordinal)
            .DistinctBy(x => (x.Regime, Window: evidence.Resolve(x.Regime, x.Window), x.At));
    }

    // Start from the first crossing, not the labels: older append-only archives
    // also contain labels starting partway through the same integer plateau.
    internal static IEnumerable<ForwardScore> OriginScores(CalibrationArchive data, string stream, DateTimeOffset through,
        QuotaWindowEvidenceIndex? evidence = null) =>
        VisibleTargets(data, stream, through, evidence ?? new QuotaWindowEvidenceIndex(data, stream, through))
            .Where(s => s.Withdrawal is null);

    private static IEnumerable<ForwardScore> VisibleTargets(CalibrationArchive data, string stream,
        DateTimeOffset through, QuotaWindowEvidenceIndex evidence)
    {
        bool Visible(FrozenProjection log, ForwardScore score) =>
            score.Stream == stream && score.Window == log.Window && score.Regime == log.Regime &&
            score.At == log.At && score.End > log.VisibleAt && score.VisibleAt <= through &&
            (score.Horizon != "toWindowEnd" || evidence.Windows.Any(s => s.Regime == log.Regime &&
                s.Window == evidence.Resolve(log.Regime, log.Window))) &&
            evidence.Contains(log.Regime, log.Window, log.At, score.End, data.Live && log.RecordedAt.HasValue);
        var origins = VisibleJournal(data, stream, through, evidence, originsOnly: true).Where(x => IsOrigin(x.Trigger))
            .DistinctBy(x => (x.Regime, Window: evidence.Resolve(x.Regime, x.Window), x.Used));
        foreach (var log in origins)
        {
            var window = evidence.Resolve(log.Regime, log.Window);
            if (data.ScoreAt($"score:{log.Id}:next10", through) is { } next && Visible(log, next))
                yield return next.Window == window ? next : next with { Window = window };
            if (data.ScoreAt($"score:{log.Id}:toWindowEnd", through) is { } tail && Visible(log, tail))
                yield return tail.Window == window ? tail : tail with { Window = window };
        }
    }

    private static CalibrationTrend Trend(DateTimeOffset reset, IEnumerable<ForwardScore> scores,
        IEnumerable<FrozenProjection> journal)
    {
        var next = scores.Where(s => s.Horizon == "next10").ToArray();
        var finite = next.Where(s => s.ActualHigh.HasValue).ToArray();
        object Error(IEnumerable<double?> errors, bool signed = false)
        {
            var values = errors.OfType<double>().ToArray();
            return values.Length == 0
                ? new Unavailable("no_closed_span", "本窗尚无该目标的已闭合前推检验。")
                : values.Average(v => signed ? v : Math.Abs(v)) * 100;
        }
        // A clock forecast can change during a plateau. Compare only its elapsed
        // time against the crossing's observed target, without adding a score.
        IEnumerable<double?> ClockErrors()
        {
            var targets = finite.ToDictionary(x => x.At);
            ForwardScore? target = null;
            double used = 0;
            foreach (var log in journal)
            {
                if (IsOrigin(log.Trigger))
                {
                    used = log.Used;
                    target = targets.GetValueOrDefault(log.At);
                    yield return target?.HourError;
                }
                else if (log.Trigger == "hour" && target is not null && log.Used == used && log.VisibleAt < target.End)
                    yield return ClockError(log, target.Points, (target.End - log.At).TotalHours);
            }
        }
        return new(reset, Error(finite.Select(x => (double?)x.SignedError)), Error(finite.Select(x => x.TokenError)),
            Error(ClockErrors()), Error(finite.Select(x => (double?)x.SignedError), true),
            QuotaCalibrationFit.Coverage(next), QuotaCalibrationFit.Coverage(scores.Where(x => x.Horizon == "toWindowEnd")));
    }

    private void Measure(QuotaRuler w, QuotaChanges changes, WindowIndex index, QuotaScoreClock timeline,
        QuotaCardCoverage prices, string regime, DateTimeOffset start, DateTimeOffset end,
        DateTimeOffset? closedAt, bool includeEnd, IEnumerable<DateTimeOffset>? priorCuts = null)
    {
        var key = $"{w.Key(_scope)}:{regime}";
        var fit = new QuotaCalibrationFit(_archive, _stream, regime, _archive.Live ? _now : start, _approved, key);
        Fit = fit;
        _prior = fit.Training.Where(s => s.Regime == regime && s.Meter is not null && s.End <= start)
            .Select(s => s.Meter!).ToArray();
        foreach (var block in w.Blocks.Where(b => b.From >= start && b.To <= end && b.Clean))
            SaveSpan(w, index, prices, regime, key, "block", block.From, block.To, timeline.Through(block.To));

        var first = w.Readings.FirstOrDefault(r => r.At >= start);
        if (first is null) return;
        if (_archive.Live)
        {
            // A calculation is not proof that a historical prediction was issued.
            // Only the published journal can supply an online scoring origin.
            foreach (var log in _archive.Journal.Values.Where(x => x.Stream == _stream && x.Window == key &&
                         x.RecordedAt.HasValue && x.At >= start && x.At < end))
                Grade(w, timeline, log, end, closedAt);
            if (includeEnd && closedAt is null && end == _now)
                IssueCurrent(w, changes, index, timeline, prices, regime, key, first);
        }
        else
        {
            var logs = Replay(w, changes, index, timeline, prices, regime, key, start, end, includeEnd).ToArray();
            if (priorCuts is not null)
            {
                var windowId = QuotaWindowEvidenceIndex.WindowId(key);
                foreach (var known in priorCuts)
                {
                    if (_archive.Spans.TryGetValue(windowId, out var stored) && stored.VisibleAt >= known) continue;
                    if (timeline.Prefix(end, known) is not { } prior || prior.First.At > end) continue;
                    var before = new QuotaScoreClock(prior);
                    foreach (var log in logs) Grade(prior, before, log, end, known);
                    SaveSpan(prior, before.Index, before.Prices, regime, key, "window", start, end, known);
                }
            }
            foreach (var log in logs) Grade(w, timeline, log, end, closedAt);
        }
        if (closedAt is null) return;
        // There is only one end-of-window row even if the last plateau
        // contains hundreds of identical snapshots.
        var actualEnd = _archive.Live ? _now : closedAt.Value;
        SaveSpan(w, index, prices, regime, key, "window", start, end, closedAt.Value);
        var after = new QuotaCalibrationFit(_archive, _stream, regime, actualEnd, _approved);
        Fit = after;
        if (_archive.Live && !_archive.Scores.Values.Any(s => s.Window == key && _archive.Pending.Contains(s.Id)))
            return;
        foreach (var model in fit.Evidence.Keys.Union(after.Evidence.Keys))
        {
            var before = fit.Evidence.GetValueOrDefault(model)?.Status ?? "card";
            var state = after.Evidence.GetValueOrDefault(model)?.Status ?? "card";
            if (before == state) continue;
            var proof = after.Evidence.GetValueOrDefault(model) ?? fit.Evidence[model];
            var id = $"decision:{key}:{model}";
            _archive.Remember(_archive.Events, id, new(id, _stream, regime, key, actualEnd, model,
                state == "card" ? before == "promoted" ? "demoted" : "withdrawn" : state, proof));
        }
    }

    private void IssueCurrent(QuotaRuler w, QuotaChanges changes, WindowIndex index, QuotaScoreClock timeline,
        QuotaCardCoverage prices, string regime, string key, ForecastReading first)
    {
        if (timeline.Confirmed > _now || w.Last.ClockAmbiguous) return;
        var crossing = w.Jumps.LastOrDefault(j => j.To > first.At && j.To <= _now);
        var row = crossing is null ? first : timeline.Crossing(crossing.To);
        var trigger = crossing is null ? "open" : "jump";
        var at = row?.At ?? _now;
        var id = $"forecast:{key}:{at.UtcTicks}";
        // On a plateau, don't issue a second prediction for the same crossing.
        // If calls have already accrued since it, only a clock snapshot is valid.
        if (row is null || row.Used != w.Last.Used || row.ClockAmbiguous || _archive.Journal.ContainsKey(id) ||
            w.Calls.Count != 0 && w.Calls[^1].Call.At > at)
        {
            var hour = _now.UtcTicks / TimeSpan.TicksPerHour;
            if (_archive.Journal.Values.Any(x => x.Window == key &&
                    (x.IssuedAt ?? x.At).UtcTicks / TimeSpan.TicksPerHour == hour)) return;
            row = w.Last;
            at = _now;
            trigger = "hour";
            id = $"forecast:{key}:{at.UtcTicks}";
        }
        if (_archive.Journal.ContainsKey(id)) return;
        var log = Freeze(w, changes, index, prices, regime, key, row, at, _now, trigger, id, null)
            with { AvailableAt = timeline.Through(row.At) };
        _archive.Remember(_archive.Journal, id, log);
    }

    private IEnumerable<FrozenProjection> Replay(QuotaRuler w, QuotaChanges changes, WindowIndex index,
        QuotaScoreClock timeline, QuotaCardCoverage prices, string regime, string key,
        DateTimeOffset start, DateTimeOffset end, bool includeEnd)
    {
        var schedule = new SortedDictionary<DateTimeOffset, (ForecastReading Row, string Trigger)>();
        foreach (var (reading, trigger) in timeline.Replay(start, end)) schedule[reading.At] = (reading, trigger);
        var hour = new DateTimeOffset(start.UtcTicks - start.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
        var cursor = -1;
        for (hour = hour.AddHours(1); hour <= end; hour = hour.AddHours(1))
        {
            if (hour < timeline.Confirmed) continue;
            if (schedule.TryGetValue(hour, out var entry) && IsOrigin(entry.Trigger))
            {
                if (entry.Trigger == "jump") schedule[hour] = (entry.Row, "jump_hour");
                continue;
            }
            while (cursor + 1 < w.Readings.Length && w.Readings[cursor + 1].At <= hour) cursor++;
            var visible = cursor;
            while (visible >= 0 && QuotaScoreClock.Ready(w.Readings[visible]) > hour) visible--;
            if (visible >= 0 && w.Readings[visible].At >= start) schedule[hour] = (w.Readings[visible], "hour");
        }

        DateTimeOffset? previousOrigin = null;
        var origins = new List<(DateTimeOffset At, ForecastReading Row, string Trigger, string Id,
            DateTimeOffset? Previous, FrozenProjection? Existing, QuotaCalibrationFit Fit)>(schedule.Count);
        var updates = _archive.TrainingChanges(_stream, start, end);
        var update = 0;
        var fit = Fit;
        foreach (var (at, (row, trigger)) in schedule)
        {
            if (!includeEnd && at >= end) continue;
            var id = $"forecast:{key}:{at.UtcTicks}";
            _archive.Journal.TryGetValue(id, out var log);
            if (update < updates.Length && updates[update] <= at)
            {
                do update++; while (update < updates.Length && updates[update] <= at);
                fit = new QuotaCalibrationFit(_archive, _stream, regime, at, _approved, key);
            }
            origins.Add((at, row, trigger, id, timeline.RebuildDelta(previousOrigin, at) ? null : previousOrigin, log, fit));
            if (log is null ? NeedsMeter(trigger, row.Used) : log.Meter is not null) previousOrigin = at;
        }
        var frozen = new FrozenProjection?[origins.Count];
        _ = w.Meter;
        Parallel.For(0, origins.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var (at, row, trigger, id, previous, existing, originFit) = origins[i];
            if (existing is not null)
            {
                frozen[i] = existing;
                return;
            }
            var prefix = timeline.Prefix(at);
            if (prefix is null || trigger is "jump" or "jump_hour" &&
                !prefix.Jumps.Any(j => j.To == at && j.Y == row.Used)) return;
            var original = ReferenceEquals(prefix, w);
            frozen[i] = Freeze(prefix, original ? changes : new QuotaChanges(prefix, changes.Thresholds, _mode, null),
                original ? index : new WindowIndex(prefix), original ? prices : new QuotaCardCoverage(prefix),
                regime, key, row, at, at, trigger, id, previous, originFit);
        });
        for (var i = 0; i < origins.Count; i++)
        {
            if (frozen[i] is not { } log) continue;
            if (origins[i].Existing is null) _archive.Remember(_archive.Journal, log.Id, log);
            yield return log;
        }
        // The final display can use a newer prior than the original forecast.
        if (updates.Length != 0)
        {
            Fit = update == updates.Length ? fit : new(_archive, _stream, regime, end, _approved, key);
            _prior = Fit.Training.Where(s => s.Regime == regime && s.Meter is not null && s.End <= start)
                .Select(s => s.Meter!).ToArray();
        }
    }

    private void SaveSpan(QuotaRuler w, WindowIndex index, QuotaCardCoverage prices, string regime, string key,
        string kind, DateTimeOffset start, DateTimeOffset end, DateTimeOffset available)
    {
        var pairedStart = w.PairedStart(end, start) ?? start;
        var span = w.Jumps.Where(x => x.From >= pairedStart && x.To <= end).ToArray();
        var good = span.Where(j => j.Reason is null).ToArray();
        var tally = index.Parts(good);
        var sum = w.Through(end, start);
        var id = kind == "window" ? QuotaWindowEvidenceIndex.WindowId(key)
            : $"span:{key}:{kind}:{start.UtcTicks}";
        var flags = span.Select(j => j.Reason).OfType<string>().Distinct().Order().ToArray();
        Dictionary<string, double[]>? sensitivity = null;
        if (kind == "window")
        {
            sensitivity = [];
            foreach (var g in w.Calls.Where(c => c.Call.At >= start && c.Call.At <= end && c.Included > 0)
                         .GroupBy(c => c.Call.Model))
            {
                var average = g.Sum(c => c.Call.Tokens) / g.Sum(c => c.Included!.Value);
                sensitivity[g.Key] = g.GroupBy(c => c.Call.At.UtcTicks / TimeSpan.TicksPerHour)
                    .Select(h => h.Sum(c => c.Call.Tokens) / h.Sum(c => c.Included!.Value) / average).ToArray();
            }
        }
        _archive.Remember(_archive.Spans, id, new(id, _stream, regime, key, kind, _scope,
            w.First.Plan, w.First.Limit, w.Reset, start, end, span.FirstOrDefault()?.FromY ?? w.First.Used,
            span.LastOrDefault()?.Y ?? w.First.Used, sum.Points, sum.Units,
            sum.Points > 0 ? sum.Quantized() : null, tally, flags,
            CodexRateLedger.CardVersion, sensitivity, sum.Runs, sum.Calls,
            // The completed window covers events through end. Its revision
            // only becomes usable once the evidence for it has arrived.
            kind == "window" ? w.Meter.Freeze(key, available, start > w.First.At ? start : null,
                _clock, _lagHistory, effectiveEnd: end) : null)
        {
            AvailableAt = available, RecordedAt = _archive.Live ? _now : null, CardUnits = prices.Cost(good)
        });
    }

    private static bool NeedsMeter(string trigger, double used) => IsOrigin(trigger) && used < 100;

    private FrozenProjection Freeze(QuotaRuler w, QuotaChanges changes, WindowIndex index, QuotaCardCoverage prices,
        string regime, string key, ForecastReading row, DateTimeOffset at, DateTimeOffset issued,
        string trigger, string id, DateTimeOffset? previousOrigin, QuotaCalibrationFit? originFit = null)
    {
        var fit = originFit ?? Fit;
        var used = row.Used;
        var cut = changes.CutAt(issued);
        var sum = w.Through(at, cut);
        var pairedStart = w.PairedStart(at, cut);
        var paired = w.Jumps.Where(j => j.Reason is null && !(j.From < pairedStart) && j.To <= at).ToArray();
        var prefix = index.Exposure(paired);
        var history = index.Usage(null, issued);
        var (active, plan) = _activity.HourAt(issued);
        var speed = plan.Units;
        Estimate? level = null, remaining = null, raw = null, left = null, hours = null;
        var profiles = new List<ModelProjection>();
        var basis = "current_window";
        decimal? cardUnits = null;
        var cardPoints = sum.Points;
        var runs = sum.Runs;
        FrozenCardBand? nextBand = null, tailBand = null;
        if (sum.Points > 0)
        {
            level = sum.Quantized();
            cardUnits = prices.Cost(paired);
        }
        else if (changes.At(at)?.Change is { State: "confirmed", To: Estimate adjusted })
        {
            level = adjusted;
            basis = "hard_change";
        }
        else if (fit.Training.LastOrDefault(x => x.Regime == regime && x.Bounds is not null) is { } older)
        {
            level = older.Bounds;
            cardUnits = older.CardUnits;
            cardPoints = older.Points;
            runs = older.Runs;
            basis = "previous_window";
        }
        if (level is not null)
        {
            var points = QuotaForecastV2Service.RemainingPoints(100 - used, _mode);
            var physical = level;
            var tail = (basis == "previous_window" ? fit.Adjacent : fit.Tail).Apply(level);
            level = (basis == "previous_window" ? fit.Adjacent : fit.Next).Apply(level);
            nextBand = QuotaCardCoverage.Freeze(cardUnits, cardPoints, runs, physical, level);
            tailBand = QuotaCardCoverage.Freeze(cardUnits, cardPoints, runs, physical, tail, points);
            remaining = (Estimate)tail.Times(points);
            if (history.Known && history.Tokens > 0)
            {
                var conversion = history.Tokens / history.Units;
                raw = (Estimate)level.Scale(conversion);
                left = (Estimate)remaining.Scale(conversion);
            }
            if (speed > 0) hours = (Estimate)remaining.Scale(1 / speed.Value);
            foreach (var (model, mix) in history.Models)
            {
                if (mix.Units <= 0 || mix.Unknown != 0 || mix.Tokens == 0) continue;
                var q = mix.Units / mix.Tokens;
                var per = (Estimate)level.Scale(1 / q);
                var rem = (Estimate)remaining.Scale(1 / q);
                profiles.Add(new(model, q, per, rem,
                    active.Tokens > 0 ? (Estimate)rem.Scale(1d / active.Tokens) : null));
            }
        }
        else basis = "no_closed_span";
        var meter = NeedsMeter(trigger, used)
            ? w.Meter.Freeze(key, issued, cut, _clock, _lagHistory, previousOrigin) : null;
        return new(id, _stream, regime, key, at, used, trigger, basis, level, remaining,
            raw, left, hours, speed, active.Tokens, sum.Points, prefix, profiles.ToArray(), meter)
        {
            IssuedAt = issued, AvailableAt = QuotaScoreClock.Ready(row),
            Family = row.Family ?? row.Source, Step = row.Step ?? 1, Rounding = row.Rounding,
            PriceVersion = CodexRateLedger.CardVersion, NextBand = nextBand, TailBand = tailBand,
            PriorMeters = meter?.Source.Clock == "bracket" ? fit.Training
                .Where(s => s.Regime == regime && s.Meter is not null && s.End <= at)
                .Select(s => s.Meter!).ToArray() : null
        };
    }

    private static double? ClockError(FrozenProjection log, double points, double hours) =>
        log.UnitsPerHour > 0 && hours > 0 ? log.UnitsPerPoint?.Value * points / log.UnitsPerHour / hours - 1 : null;

    private void Grade(QuotaRuler w, QuotaScoreClock timeline, FrozenProjection log, DateTimeOffset end,
        DateTimeOffset? closedAt)
    {
        if (!IsOrigin(log.Trigger) || log.Used >= 100 || log.UnitsPerPoint is null || log.VisibleAt > _now) return;
        var next = w.Jumps.FirstOrDefault(j => j.To > log.At &&
            j.Y >= log.Used + QuotaCalibrationFit.ForecastPoints && j.To <= end);
        var last = closedAt.HasValue ? w.Jumps.LastOrDefault(j => j.To <= end) : null;
        if (next is not null) Evaluate(next, true, last == next);
        if (last is not null && last != next && last.To > log.At && last.Y > log.Used)
            Evaluate(last, false, true);

        // One physical endpoint supplies exactly one observed vector. The
        // horizons differ only in the frozen forecast and their maturity.
        void Evaluate(RulerJump target, bool next10, bool tail)
        {
            if (target.To <= log.VisibleAt || timeline.Crossing(target.To) is not { } to) return;
            var index = timeline.Index;
            if (log.VisibleAt > log.At && index.Usage(log.At, log.VisibleAt).Tokens != 0) return;
            var span = w.Jumps.Where(j => j.To > log.At && j.To <= target.To).ToArray();
            if (span.Length == 0 || span[0].From != log.At || span[0].FromY != log.Used) return;
            var evidence = new QuotaTargetEvidence(w, timeline, span, to);
            var nextId = $"score:{log.Id}:next10";
            var tailId = $"score:{log.Id}:toWindowEnd";
            if (evidence.Observe(_archive, log, _now) is { } dispute)
            {
                if (next10) Withdraw(nextId, target.To, dispute, null);
                if (tail) Withdraw(tailId, target.To, dispute, closedAt);
                return;
            }
            // A smaller surviving subset is not a correction to a valid
            // assessment. Both horizons consume the same physical vector.
            bool LostRows(string id) => _archive.Scores.GetValueOrDefault(id) is { Withdrawal: null } prior &&
                prior.End == target.To && evidence.Charged.Tokens < prior.Tokens &&
                !(evidence.KnownAt > prior.TargetAvailableAt);
            if (!evidence.Complete || target.Y <= log.Used || LostRows(nextId) || LostRows(tailId)) return;
            var cost = timeline.Prices.Cost(span);
            if (next10) Score(log, target, to, evidence, cost, null);
            if (tail) Score(log, target, to, evidence, cost, closedAt);
        }
    }

    private void Withdraw(string id, DateTimeOffset end, TargetDispute withdrawal, DateTimeOffset? closedAt)
    {
        if (!_archive.Scores.TryGetValue(id, out var previous) || previous.End != end || previous.Withdrawal is not null) return;
        var mature = CalibrationArchive.Latest(withdrawal.KnownAt, closedAt, _archive.Live ? _now : null);
        if (mature > _now || previous.VisibleAt > mature) return;
        _archive.Remember(_archive.Scores, id, previous with
        {
            Revision = previous.Revision + 1, RecordedAt = null, MaturedAt = mature,
            TargetAvailableAt = withdrawal.KnownAt, Withdrawal = withdrawal,
            Outcome = "withdrawn", Hit = false, Pairs = [], Joint = null, HourError = null, TokenError = null
        });
    }

    private void Score(FrozenProjection log, RulerJump target, ForecastReading to,
        QuotaTargetEvidence evidence, decimal cost, DateTimeOffset? closedAt)
    {
        var future = evidence.Charged;
        var available = evidence.KnownAt;
        var toEnd = closedAt.HasValue;
        var horizon = toEnd ? "toWindowEnd" : "next10";
        var id = $"score:{log.Id}:{horizon}";
        var mature = CalibrationArchive.Latest(available, closedAt, _archive.Live ? _now : null);
        if (mature > _now) return;
        var points = target.Y - log.Used;
        var actual = future.Units;
        var (actualLow, actualHigh) = QuotaCardCoverage.Label(log.Family, log.Rounding, log.Step, to, points);
        var previous = _archive.Scores.GetValueOrDefault(id);
        if (previous is not null)
        {
            // Never revise just because we polled again. Compare the realized
            // per-model quantities, not object identity or wall-clock time.
            if (previous.VisibleAt > mature) return;
            // An old C3 score can carry the correct amount but predate
            // the witness that ruled an occurrence out of this target.
            if (previous.Withdrawal is null && !(evidence.ResolutionAt > previous.TargetAvailableAt) &&
                previous.End == target.To && previous.Points == points && previous.ActualLow == actualLow &&
                previous.ActualHigh == actualHigh && previous.FutureUnits.Count == future.Models.Count &&
                future.Models.All(m => previous.FutureTokens.GetValueOrDefault(m.Key) == m.Value.Tokens &&
                    previous.FutureUnits.GetValueOrDefault(m.Key) == m.Value.Units)) return;
        }
        var unit = log.UnitsPerPoint!;
        var ratio = actual / points / unit.Value;
        var prediction = toEnd ? log.RemainingUnits! : unit;
        var factor = toEnd ? 100 - log.Used : 1;
        var outcome = QuotaCardCoverage.Outcome(cost, factor, prediction,
            toEnd ? log.TailBand : log.NextBand, actualLow, actualHigh);
        var hours = (target.To - (log.IssuedAt ?? log.At)).TotalHours;
        var tokenError = log.TokensPerPoint?.Value * points / future.Tokens - 1;
        var timeError = ClockError(log, points, hours);
        var pairs = new List<PairedError>();
        // A mixture label is a total, not one observed target per model.
        // Model IDs below merely stratify the same mixed conditional test.
        var amounts = future.Models.ToDictionary(x => x.Key, x => x.Value.Units);
        var fixedOrigin = actualHigh.HasValue && !toEnd && log.Points > 0 &&
            log.Trigger.Contains("jump", StringComparison.Ordinal) && log.Used % 10 == 0;
        JointScore? joint = null;
        if (log.Meter is { } snapshot)
        {
            // If there is no proven upper clock, every beta can increase
            // together. No positive consumption vector has a finite maximum.
            // Retain the frozen rows for endpoint replay without fitting an
            // arbitrary upper endpoint in the live journal.
            if (snapshot.Source.Clock is "no_watermark" or "no_delay_observation")
                joint = new("unbounded", "bound_only", null, null, null, null, "unresolved");
            else
                joint = new CodexJointProjection(log.PriorMeters ?? _prior, snapshot).Score(amounts, actualLow,
                    actualHigh, actual / unit.Value, points, fixedOrigin ? pairs : null);
        }
        _archive.Remember(_archive.Scores, id, new(id, _stream, log.Regime, log.Window, horizon,
            log.At, target.To, points, actual, future.Tokens, hours, ratio, ratio - 1,
            tokenError, timeError, outcome == "hit", pairs.ToArray())
        {
            Revision = previous is null ? 0 : previous.Revision + 1, TargetAvailableAt = available, MaturedAt = mature,
            Outcome = outcome, FutureUnits = amounts, Joint = joint, ActualLow = actualLow, ActualHigh = actualHigh,
            FutureTokens = future.Models.ToDictionary(x => x.Key, x => x.Value.Tokens)
        });
    }
}
