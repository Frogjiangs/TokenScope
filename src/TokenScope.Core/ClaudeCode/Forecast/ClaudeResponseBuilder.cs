using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;
using Band = TokenScope.Core.ClaudeCode.Forecast.ClaudeBand;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed partial class ClaudeResponseBuilder
{
    private readonly ClaudeSnapshot _snapshot;
    private readonly ClaudePerson _person;
    private readonly ClaudeCharge[] _calls;
    private readonly ClaudePool[] _history;
    private readonly ClaudeWorld _main;
    private readonly ClaudeWorld[] _branches;
    private readonly bool _exact;
    private readonly bool _coupled;
    private readonly int _axes;
    private readonly Dictionary<string, ClaudeMeterView[]> _byPool;
    private readonly Dictionary<string, ClaudeModelPlan[]> _byModel;
    private readonly Dictionary<string, ClaudeForecastBinding> _binding;
    private readonly Dictionary<string, object> _paces = new(StringComparer.Ordinal);
    private readonly ClaudeMeterView? _ctx;
    private readonly ClaudeChange _change;
    private readonly Dictionary<string, ClaudeChange> _changes;
    private readonly Coverage _none = new(0, 0);
    private string UnionBasis => _coupled ? "eligible_union" : "all_unverified_included";
    private string Mode => _snapshot.K > _snapshot.T ? "retrospective" : "as_of";
    private ClaudeActor Actor => _person.Actor;
    private string[] Sources => _main.Meters.Select(x => x.Pool.Source).ToArray();
    private static Unavailable Missing(string detail, string code = "observations_missing") => new(code, detail);

    internal ClaudeResponseBuilder(ClaudeSnapshot snapshot, ClaudePerson person, ClaudeCharge[] calls,
        ClaudePool[] history, ClaudeWorld main, ClaudeWorld[] branches, bool exact, bool coupled, int axes)
    {
        _snapshot = snapshot;
        _person = person;
        _calls = calls;
        _history = history;
        _main = main;
        _branches = branches;
        _exact = exact;
        _coupled = coupled;
        _axes = axes;
        _byPool = branches.SelectMany(b => b.Meters).GroupBy(m => m.Pool.Key).ToDictionary(g => g.Key, g => g.ToArray());
        _byModel = branches.SelectMany(b => b.Plans).GroupBy(m => m.Profile.Model).ToDictionary(g => g.Key, g => g.ToArray());
        _binding = new(StringComparer.Ordinal)
        {
            ["wall60m"] = Combined(main.Hour, b => b.Hour),
            ["wall24h"] = Combined(main.Day, b => b.Day)
        };
        _ctx = main.Meters.FirstOrDefault(m => m.Pool.Key == _binding["wall60m"].WindowKey);
        _changes = main.Meters.ToDictionary(x => x.Pool.Key, x => ClaudeChange.Detect(x.Pool, history));
        _change = _ctx is null ? ClaudeChange.Detect(null, history) : _changes[_ctx.Pool.Key];
    }

    private ClaudeForecastBinding Combined(ClaudeForecastBinding raw, Func<ClaudeWorld, ClaudeForecastBinding> pick)
    {
        if (!_exact) return raw;
        var choices = _branches.Select(pick).ToArray();
        var result = ClaudeOrdering.Consensus(choices, raw);
        if (result.ResolvedWindowKey is not { } key)
        {
            var active = _main.Meters.Where(m => m.Pool.Active);
            var context = result.State == "reset_first" ? active.MinBy(m => m.Pool.Id.Reset) :
                active.Where(m => result.CandidateWindowKeys.Contains(m.Pool.Key))
                    .OrderBy(m => m.Pool.Slice.ReportRuler is null).ThenBy(m => m.Pool.Cluster.Last.Fact.At)
                    .ThenBy(m => m.Pool.Key, StringComparer.Ordinal).LastOrDefault();
            return result with { WindowKey = context?.Pool.Key };
        }
        var peers = _byPool[key];
        var times = Band.Hull(peers.Select(m => raw.Metric == "wall60m" ? m.Physical.Hour : m.Physical.Day));
        var columns = peers.SelectMany(m => (raw.Metric == "wall60m" ? m.Hour : m.Day).Rows)
            .Select(x => x.Column).Distinct().Order(StringComparer.Ordinal).ToArray();
        return result with { HoursToExhaustion = peers[0].Pool.Spent ? Estimate.Exact(0) :
            times.Joint(columns, [peers[0].Pool.Source]) };
    }

    private static string CardText(string state) => state switch
    {
        "compatible" => "卡价与当前观测带外包相容", "incompatible" => "不相容的卡价对照", _ => "等系数卡价相容性未决"
    };

    private static string Limit(ClaudePool p) => p.Id.LimitKind == "weekly_all" ? "seven_day" : p.Id.LimitKind;
    private static string Unit(ClaudePool p) => p.Id.LimitKind == "five_hour" ? "five_hour_point" : "weekly_point";

    private ClaudePoolTargets Targets(ClaudeMeterView meter, bool card)
    {
        if (!_exact) return card ? meter.Card : meter.Physical;
        return ClaudePoolTargets.Hull(_byPool[meter.Pool.Key].Select(x => card ? x.Card : x.Physical).ToArray());
    }

    private string Guard(ClaudeMeterView meter) => _exact ?
        ClaudeProjection.CardStatus(_byPool[meter.Pool.Key].Select(x => x.CardStatus)) : meter.CardStatus;
    private Band Scale(ClaudeMeterView meter) => _exact ?
        Band.Hull(_byPool[meter.Pool.Key].Select(x => x.Scale)) : meter.Scale;

    private object Rate(ClaudeMeterView meter, bool day, DateTimeOffset? resumeAt = null)
    {
        var p = meter.Pool;
        ClaudeVelocity WindowRate(ClaudeMeterView x)
        {
            if (resumeAt is not { } end) return day ? x.Day : x.Hour;
            var history = x.Pool.Activity.Length > 0 ? x.Pool.Activity : x.Pool.Slice.Calls;
            return ClaudeProjection.Velocity(x.Pool, history.Where(r => r.At > end.AddHours(-1) && r.At <= end).ToArray(),
                1, x.Scale);
        }
        var v = WindowRate(meter);
        var to = resumeAt ?? _snapshot.T;
        if (!p.Active)
        {
            var no = Band.NoWindow.Wire("point/h");
            return new { unitsPerHour = no, tokensPerHour = no, pointsPerHour = no, hoursToExhaustion = no,
                projectedFrom = _snapshot.T, resetOrder = "unknown", rateFrom = _snapshot.T.AddHours(-v.Hours), rateTo = _snapshot.T };
        }
        var reset = (p.Id.Reset - _snapshot.T).TotalHours;
        var peers = _byPool.GetValueOrDefault(p.Key, []).Select(WindowRate).ToArray();
        var eta = _exact ? Band.Hull(peers.Select(r => r.Eta)) : v.Eta;
        var rate = _exact ? Band.Hull(peers.Select(r => r.Rate)) : v.Rate;
        var order = eta.Order(reset);
        if (_exact && peers.Select(x => x.Eta.Order(reset)).Distinct().Count() > 1) order = "unknown";
        object? all = null;
        if (!_coupled && peers.Length > 1 && (v.Unknown > 0 || p.Slice.ReportConditional))
        {
            var hi = peers[1];
            // A resumed workload fixes the historic activity hour only, not the
            // charge routes in every previous calibration interval.
            if (resumeAt.HasValue)
                hi = ClaudeProjection.Velocity(p, hi.Rows, v.Hours, Scale(meter));
            all = new { tokensPerHour = hi.Tokens.Number("Token/h"), unitsPerHour = hi.Dollars.Number("USD/h"),
                scaleBasis = resumeAt.HasValue ? "report_range" : "all_unverified_included",
                pointsPerHour = hi.Rate.Wire("point/h"), hoursToExhaustion = hi.Eta.Wire("h"), resetOrder = hi.Eta.Order(reset) };
        }
        return new
        {
            rateFrom = to.AddHours(-v.Hours), rateTo = to, projectedFrom = _snapshot.T,
            balanceAt = p.Last?.EffectiveAt, unitsPerHour = v.Dollars.Missing ? v.Dollars.Wire("USD/h") : v.Known,
            tokensPerHour = v.Tokens.High, knownUnitsPerHour = v.Known, confirmedUnitsPerHour = v.Confirmed,
            calls = v.Rows.Length, unpricedTokens = v.Unpriced, unknownRouteCount = v.Unknown,
            basis = v.Unknown > 0 ? UnionBasis : "confirmed_plan",
            pointsPerHour = rate.Wire("point/h"), hoursToExhaustion = eta.Wire("h"), resetOrder = order, allIncluded = all,
            routeEnvelope = new { tokensPerHour = v.Tokens.Number("Token/h"), pointsPerHour = rate.Wire("point/h"),
                hoursToExhaustion = eta.Wire("h"), resetOrder = order }
        };
    }

    private object Pace(ClaudeMeterView m)
    {
        var p = m.Pool;
        if (_paces.TryGetValue(p.Key, out var old)) return old;
        var now = _snapshot.T;
        var reset = Math.Max(0, (p.Id.Reset - now).TotalHours);
        object trend = p.Active ? Missing("同池同份额没有正向趋势", "no_positive_trend") : Band.NoWindow.Wire("h");
        if (p.Active && p.Last is { Censored: false, Reading.Source: "S2" } last)
        {
            var first = p.Slice.Readings.FirstOrDefault(r => r.Active && !r.Censored && r.Reading.Family == last.Reading.Family &&
                r.EffectiveAt >= now.AddHours(-24) && r.EffectiveAt < last.EffectiveAt);
            if (first is not null && last.Used > first.Used)
            {
                var speed = (last.Used - first.Used) / (last.EffectiveAt - first.EffectiveAt).TotalHours;
                var duration = m.Left.Scale(1 / speed);
                trend = new { pointsPerHour = speed, hoursToExhaustion = duration.Number("h"), projectedFrom = now,
                    rateFrom = first.EffectiveAt, rateTo = last.EffectiveAt, balanceAt = last.EffectiveAt,
                    resetOrder = duration.Order(reset), basisText = "同池同份额 S2 报告点差" };
            }
        }
        object? idle = null;
        if (p.Active && m.Hour.Tokens.High == 0)
        {
            var prev = p.Activity.Length > 0 ? p.Activity : p.Slice.Calls;
            if (prev.Length == 0) idle = Band.Idle.Wire("h");
            else
            {
                var at = prev[^1].At;
                idle = new { lastActiveAt = at, resume = Rate(m, false, at) };
            }
        }
        var order = (_exact ? Band.Hull(_byPool[p.Key].Select(x => x.Hour.Eta)) : m.Hour.Eta).Order(reset);
        return _paces[p.Key] = new { resetInHours = reset, idle, officialTrend24h = trend,
            wall60m = Rate(m, false), wall24h = Rate(m, true),
            resetFirst = order is "reset_first" or "exhaust_first" ? (bool?)(order == "reset_first") : null };
    }

    private object Window(ClaudeMeterView m, bool full)
    {
        var p = m.Pool;
        var raw = p.Cluster.Last.Fact;
        var last = p.Last;
        var (source, step, mode) = ClaudePools.Quantization(raw);
        var ratioScale = source == "S1";
        var age = (long)(_snapshot.T - (raw.Latest ?? raw.At)).TotalSeconds;
        var data = new Dictionary<string, object?>
        {
            ["windowKey"] = p.Key, ["limitKind"] = p.Id.LimitKind, ["limitId"] = Limit(p),
            ["windowName"] = p.Id.Scope is null ? Limit(p) : "weekly_scoped:" + p.Id.Scope.Replace("model:", ""),
            ["scope"] = p.Id.Scope, ["meterId"] = p.Id.LimitId, ["windowMinutes"] = p.Id.WindowMinutes,
            ["accountKey"] = p.Id.AccountKey, ["orgKey"] = p.Id.OrgKey, ["plan"] = p.Id.Plan, ["regime"] = p.Id.Regime,
            ["phase"] = p.Slice.Phase, ["isActive"] = p.Active, ["reportedActive"] = raw.IsActive,
            ["applicability"] = p.Active ? "applies" : p.Optional ? "unknown" : raw.NotApplicableVerified ? "not_applicable" : "unknown",
            ["observedAt"] = last?.EffectiveAt ?? raw.At, ["fetchedAt"] = raw.At,
            ["resetsAt"] = p.Id.Reset, ["sourceKeys"] = new[] { p.Source },
            ["clusteredReset"] = (long)Math.Round((p.Id.Start.AddMinutes(p.Id.WindowMinutes) - DateTimeOffset.UnixEpoch).TotalSeconds),
            ["usedPercent"] = raw.Percent, ["rejected"] = raw.Rejected, ["censored"] = last?.Censored, ["remainingPoints"] = (p.Active ? m.Left : Band.NoWindow).Wire("point"),
            ["remainingPercent"] = p.Active && last is not null ? m.Left.Scale(1 / last.Factor).Number("native_percent") : Band.NoWindow.Wire("point"),
            ["pointUnit"] = Unit(p), ["pointsPerNativePercent"] = last?.Factor,
            ["quantization"] = new { mode, precision = ratioScale ? step / 100 : step,
                scale = ratioScale ? "0_1" : "0_100", text = mode == "precise" ? "原生精确读数" : "同族量化误差" },
            ["freshness"] = new { ageSeconds = age, state = p.Slice.Phase is "stale" or "reset_pending" ? "stale" : "fresh",
                sources = new[] { new { source = raw.Source, lastAt = raw.At } } }
        };
        if (p.Id.Scope is not null)
        {
            data["applicableModels"] = p.Id.Members;
            data["allowancePercentOfWeekly"] = raw.AllowanceWeekly;
            data["usedPercentOfWeekly"] = last?.Used;
            data["remainingPercentOfWeekly"] = m.Left.Wire("point");
        }
        if (full)
        {
            data["pace"] = Pace(m);
            data["rulerState"] = new
            {
                status = p.Slice.Fit?.Status ?? "unresolved", cardStatus = Guard(m), change = _changes[p.Key],
                unitsPerPoint = (p.Active ? Band.From(p.Slice.ReportRuler) : Band.NoWindow).Wire("USD/point"),
                pairedTokens = !p.Active ? Band.NoWindow.Wire("Token") : p.Slice.Pairs.Length > 0
                    ? (object)p.Slice.Pairs.Sum(x => x.Tokens) : Band.NoPair.Wire("Token"),
                targets = Targets(m, false).Wire(m), card = Targets(m, true).Wire(m),
                reportRange = Scale(m).Wire("USD/point"), basis = p.Slice.ReportConditional ? "report_clock_conditional" : "report_clock",
                routeAssumption = p.Slice.ReportConditional ? UnionBasis : null
            };
        }
        return data;
    }

    internal ClaudeFrozenDisplay? Display(ClaudePool pool)
    {
        var meter = _main.Meters.FirstOrDefault(m => m.Pool.Key == pool.Key);
        if (meter is null || !pool.Active) return null;
        var models = new List<ClaudeFrozenModel>();
        void Add(ClaudeWorld world, string label)
        {
            foreach (var m in world.Plans)
            {
                var x = m.Pools.FirstOrDefault(x => x.Meter.Pool.Key == pool.Key);
                if (x is null) continue;
                var est = m.Anchor?.Meter.Pool.Key == pool.Key ? m.Report : x.Report;
                var others = _byModel.GetValueOrDefault(m.Profile.Model, []);
                if (_exact && world == _main)
                    est = ClaudeModelBands.Hull(others.Select(z => z.Anchor?.Meter.Pool.Key == pool.Key ? z.Report :
                        z.Pools.First(t => t.Meter.Pool.Key == pool.Key).Report).ToArray());
                models.Add(new(m.Profile.Model, "standard", label, m.Profile.Cost.Center,
                    est.Tokens.Estimate, est.Remaining.Estimate, est.Hours.Estimate));
            }
        }
        Add(_main, "current");
        foreach (var world in _branches) Add(world, world.Id);
        var calls = pool.Slice.Calls;
        var units = calls.Sum(x => x.Units ?? 0);
        var tokens = calls.Sum(x => x.Parts.Total);
        var per = units > 0 && calls.All(x => x.Units.HasValue) && !pool.Slice.ReportConditional
            ? Scale(meter).Scale(tokens / (double)units) : Band.NoPair;
        var hour = _exact ? Band.Hull(_byPool[pool.Key].Select(x => x.Hour.Eta)) : meter.Hour.Eta;
        return new(meter.Hour.Dollars.Center, meter.Hour.Tokens.Center, pool.Slice.ReportRuler, per.Estimate,
            meter.Left.Times(per).Estimate, hour.Estimate, models.ToArray());
    }

    private object[] SourcesForView() => _main.Meters.OrderByDescending(m => m == _ctx).Select(m =>
    {
        var p = m.Pool;
        var s = p.Slice;
        var versions = s.Calls.Select(x => x.PriceVersion).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
        return (object)new
        {
            key = p.Source, windowKey = p.Key, from = p.Id.Start, to = _snapshot.T,
            readings = s.Current?.ReadingKeys.Length ?? 0, responses = s.Current?.UsageKeys.Length ?? 0,
            allReadings = p.Cluster.Frames.Length, allResponses = s.Calls.Length,
            priceVersion = versions.Length == 1 ? versions[0] : null, priceVersions = versions,
            activities = new { wall60m = new { rateFrom = _snapshot.T.AddHours(-1), rateTo = _snapshot.T, responses = m.Hour.Rows.Length },
                wall24h = new { rateFrom = _snapshot.T.AddHours(-24), rateTo = _snapshot.T, responses = m.Day.Rows.Length } },
            profiles = _main.Plans.Where(x => p.Cluster.Accepts(x.Profile.Model)).ToDictionary(x => x.Profile.Model,
                x => new { role = x.Profile.Historical ? "workload_only" : "window", responses = x.Profile.Rows.Length,
                    tokens = x.Profile.Rows.Sum(r => r.Tokens), originWindowKey = x.Profile.Pool }),
            clock = "snapshot_and_settlement_brackets", regime = s.Id.Regime, role = m == _ctx ? "selected" : "related",
            constraintThrough = s.Current?.Window.Readings.Max(r => r.Latest), externalCount = s.Current?.GapKeys.Length ?? 0
        };
    }).ToArray();

    private object Conflicts(ClaudePool p) => (p.Slice.Fit?.Conflict ?? []).Select(x => new
    {
        segment = x.Segment, side = x.Side, at = x.Reading?.At, models = x.Models, sourceKeys = new[] { p.Source },
        readingKeys = p.Slice.Readings.Where(r => r.Reading == x.Reading).Select(r => r.Key).ToArray()
    }).ToArray();

    private object External()
    {
        if (_ctx is null) return Band.NoWindow.Wire("point");
        var e = _ctx.Pool.External;
        var absent = Missing("没有同窗可比的渠道拆分");
        return new
        {
            rows = e.Rows.Select(k => new { key = k.Key, percent_of_limit = k.Value }).ToArray(),
            channelDeltas = e.Deltas.Count > 0 ? (object)e.Deltas : absent, increments = e.Increments,
            pendingPoints = e.Observed ? (object)e.Pending : absent, confirmedPoints = e.Observed ? (object)e.Confirmed : absent,
            externalPoints = ExternalPoints(e), text = e.Observed ? "同窗分渠道累计，不重复扣减" : "该池未提供渠道拆分"
        };
    }

    private static object ExternalPoints(ClaudeExternal e) => !e.Observed ? Missing("该池未报告渠道拆分") :
        e.Pending != 0 ? Missing("仍有未排除重合的增量") : e.Confirmed;

    private ClaudeForecastRuler Ruler()
    {
        var sources = SourcesForView();
        var no = Band.NoWindow.Wire("point");
        if (_ctx is null)
            return new(null, no, no, no, no, new { method = "joint_c1", sources, status = "unresolved",
                cardStatus = "unresolved", targets = no, card = no, detail = "没有当前有效池" }, "no_window", "没有当前池", _none) { ExternalPoints = no };
        var m = _ctx;
        var p = m.Pool;
        var s = p.Slice;
        var fit = s.Fit;
        var columns = s.Calls.Select(x => x.Column).Distinct().Order(StringComparer.Ordinal).ToArray();
        var guard = Guard(m);
        var joint = new
        {
            status = fit?.Status ?? "unresolved", method = "joint_c1", reference = s.Current?.Window.Reference ?? ClaudePools.Reference(columns),
            referenceStatus = fit?.ReferenceStatus ?? "unresolved", cardStatus = guard,
            targets = Targets(m, false).Wire(m), card = Targets(m, true).Wire(m),
            composition = m.Mix, compositionBasis = s.Calls.Any(x => !x.Required) ? UnionBasis : "confirmed",
            sources, constraintCount = fit?.ConstraintCount ?? 0, gapCount = s.Current?.GapKeys.Length ?? 0,
            clockConflicts = s.Calls.Count(x => x.Branches.Any(b => b.InvalidClock)),
            lagObservations = 0, maxLagSeconds = Missing("缺已核的延迟配对"), conflict = Conflicts(p),
            detail = fit?.Status == "infeasible" ? "物理约束空集" : CardText(guard)
        };
        var pairs = s.Pairs;
        var paired = pairs.SelectMany(x => x.UsageKeys).ToHashSet();
        var absent = Band.NoPair.Wire("USD");
        var early = s.Calls.Where(x => pairs.Length > 0 && x.At <= pairs[0].From).ToArray();
        var tail = s.Calls.Where(x => pairs.Length > 0 && x.At > pairs[^1].To).ToArray();
        object Amount(ClaudeDebit[] rows, bool subtotal) => pairs.Length == 0 ? absent :
            subtotal || rows.All(x => x.Units.HasValue) ? rows.Sum(x => x.Units ?? 0) :
            Missing("缺价金额只能列已核小计", rows.Any(x => x.Tier is not ("standard" or "fast")) ? "unknown_tier" : "unpriced");
        var report = Band.From(s.ReportRuler).Wire("USD/point");
        return new(p.Key, report, pairs.Length == 0 ? absent : pairs.Sum(x => x.Units),
            pairs.Length == 0 ? absent : pairs.Sum(x => x.Points), pairs.Length == 0 ? absent : pairs.Sum(x => x.Tokens),
            joint, s.ReportConditional ? "report_clock_conditional" : "report_clock",
            "R01 同池报告时刻条件值；" + CardText(guard), _none)
        {
            PairedFrom = pairs.Length == 0 ? absent : pairs[0].From, PairedTo = pairs.Length == 0 ? absent : pairs[^1].To,
            PairedTokensByModel = s.Calls.Where(x => paired.Contains(x.Key)).GroupBy(x => (x.Model, x.Tier))
                .Select(g => new PairedTokens(g.Key.Model, g.Key.Tier, g.Sum(x => x.Parts.Total))).ToArray(),
            OpeningOffsetUnits = Amount(early, false), KnownOpeningOffsetUnits = Amount(early, true),
            KnownOpenTailUnits = Amount(tail, true), OpenTailUnits = Amount(tail, false),
            OpenTailUnpricedTokens = pairs.Length == 0 ? absent : tail.Where(x => x.Units is null).Sum(x => x.Parts.Total),
            SourceKeys = [p.Source], ReportRange = Scale(m).Wire("USD/point"), ExcludedSpans = p.Excluded,
            ExternalPoints = ExternalPoints(p.External),
            ByModel = _main.Plans.Where(x => p.Cluster.Accepts(x.Profile.Model)).ToDictionary(x => x.Profile.Model, _ => report),
            RouteAssumption = s.ReportConditional ? UnionBasis : null, ChangeCandidate = _change.Candidate, Change = _change
        };
    }

    private object Diagnostics()
    {
        if (_ctx is null) return new { windowKey = (string?)null, responsesInWindow = Band.NoWindow.Wire("calls"),
            excludedUnattributedUsd = Band.NoWindow.Wire("USD"), usageThrough = _snapshot.T, quarantinedReadings = Band.NoWindow.Wire("readings") };
        var p = _ctx.Pool;
        var rows = p.Slice.Calls;
        var unassigned = p.Slice.Gaps.Where(x => x.Kind == "unattributed").Select(x => x.Key).ToHashSet();
        var s1 = p.Slice.Readings.LastOrDefault(x => x.Reading.Source == "S1");
        var s2 = p.Slice.Readings.Where(x => x.Reading.Source == "S2").ToArray();
        return new
        {
            windowKey = p.Key, sourceKeys = new[] { p.Source }, responsesInWindow = rows.Length,
            confirmedPlanResponses = rows.Count(r => r.Required), unverifiedRouteResponses = rows.Count(r => !r.Required),
            unknownTierTokens = rows.Where(r => r.Tier is not ("standard" or "fast")).Sum(r => r.Parts.Total),
            unpricedTokens = rows.Where(r => !r.Units.HasValue).Sum(r => r.Parts.Total), usageThrough = _snapshot.T,
            excludedUnattributedUsd = _calls.Where(x => unassigned.Contains(x.Key)).Sum(x => x.Units ?? 0),
            sourceGaps = p.Slice.Gaps.GroupBy(g => g.Kind).Select(g => new { reason = g.Key, count = g.Count(), at = g.Min(x => x.Earliest) }),
            quarantinedReadings = _snapshot.Quarantined.Count(x => Actor.Owns(x.AccountKey, x.OrgKey) &&
                x.Kind == p.Id.LimitKind && ClaudePools.Scope(x) == p.Id.Scope && x.Reset is { } reset &&
                Math.Abs((p.Id.Reset - reset).TotalSeconds) <= 180),
            computeMs = Missing("计算耗时由调用方独立测量"), fixtureNote = "按发生证据入池；计费去向待核时，参考金额只作条件对照",
            conflictWindows = p.Slice.Fit?.Conflict.Count > 0 ? new[] { p.Key } : [],
            s2Check = new { preciseSnapshots = s2.Count(x => x.Reading.PreciseLow.HasValue), s1At = s1?.At,
                s1Points = s1?.Used, s2At = s2.LastOrDefault()?.At, s2Points = s2.LastOrDefault()?.Used }
        };
    }

    private object Side()
    {
        var rows = _snapshot.Side.Where(x => Actor.Owns(x.AccountKey, x.OrgKey) &&
            x.At >= _snapshot.T.AddHours(-24) && x.At < _snapshot.T).ToArray();
        var warm = rows.Where(x => x.Kind == "keep-warm").ToArray();
        var ids = _ctx?.Pool.Slice.Gaps.Select(x => x.Key).ToHashSet() ?? [];
        var inside = _snapshot.Side.Where(x => ids.Contains(x.Key)).ToArray();
        static object Sum(IEnumerable<ClaudeSideFact> xs) => xs.All(x => x.EstimatedUsd.HasValue) ?
            xs.Sum(x => x.EstimatedUsd!.Value) : Missing("旁路没有已核的独立金额");
        return new { active = rows.Length + inside.Length > 0, calls24h = warm.Length,
            estimatedUsd24h = Sum(warm), byKind24h = rows.GroupBy(x => x.Kind).ToDictionary(g => g.Key,
                g => new { candidates = g.Count(), linked = g.Count(), estimatedUsd24h = Sum(g) }),
            byKindInWindow = inside.GroupBy(x => x.Kind).ToDictionary(g => g.Key, g => new { candidates = g.Count(), linked = g.Count() }),
            measuredPointsPerCall = Missing("没有独立结算计量"), text = "旁路独立估算，不并入套餐金额" };
    }

    internal ClaudeForecastAccount Render()
    {
        var plans = _main.Plans;
        ClaudeForecastBinding PlanBinding(ClaudeModelPlan m)
        {
            if (!_exact) return m.Binding;
            var peers = _byModel[m.Profile.Model];
            var result = ClaudeOrdering.Consensus(peers.Select(x => x.Binding).ToArray(), m.Binding);
            if (result.ResolvedWindowKey is not { } key) return result;
            var winner = Matching(m, key).Meter.Pool;
            var time = Band.Hull(peers.Select(x => Matching(x, key).Physical.Hours));
            string[] sources = m.Anchor is { } a && a.Meter.Pool.Key != key ? [winner.Source, a.Meter.Pool.Source] : [winner.Source];
            return result with { HoursToExhaustion = winner.Spent ? Estimate.Exact(0) :
                time.Joint([m.Profile.Model], sources) };
        }
        var bindings = plans.ToDictionary(m => m.Profile.Model, PlanBinding);
        var top = _binding["wall60m"] with { ByMetric = _binding, ByModel = bindings.ToDictionary(x => x.Key, x => x.Value.ResolvedWindowKey) };
        var p = _ctx?.Pool;
        var who = new ClaudeForecastIdentity(_person.Aliases[0], _person.Aliases, Actor.Account,
            Actor.Org, Actor.Plan, Actor.Tier, Actor.Regime, p is null ? null : Limit(p), Actor.Profile);
        var no = Band.NoWindow.Wire("point");
        var window = _ctx is null ? new { windowKey = (string?)null, phase = "no_window", isActive = false,
            remainingPoints = no, remainingPercent = no, limitId = (string?)null } : Window(_ctx, false);
        var pace = _ctx is null ? new { resetInHours = no, resetFirst = (bool?)null, idle = (object?)null,
            wall60m = no, wall24h = no, officialTrend24h = no } : Pace(_ctx);
        var history = _history.Where(x => p is not null && x.Id.LimitId == p.Id.LimitId && x.Slice.IsClosed &&
            x.Id.Regime == p.Id.Regime).OrderBy(x => x.Id.Reset).ToArray();
        var missing = Missing("没有本池本制度事前冻结的同钟成绩", "no_closed_span");
        var trend = history.Select(x => new ClaudeTrend(x.Id.Reset, missing, missing, missing, missing, _none, _none, x.Key)).ToArray();
        var quality = new ClaudeForecastQuality(Actor.Regime ?? "unknown", ClaudeForecastRun.Method, history.Length,
            "quantization", trend, _none, _none, [], [], new CalendarDrift("none", 0, "none", "未有同制度已核成绩"));
        var horizon = new { n = 0, k = 0, expectedCoverage = (double?)null, hits = 0, tests = 0, partial = 0, censored = 0, source = "quantization" };
        var validation = new { rollingMae = missing, rollingMape = missing, tokenMape = missing, nWindows = history.Length,
            nTests = 0, intervalHitRate = _none, calibrationAsOf = _snapshot.T, next10 = horizon, toWindowEnd = horizon };
        var paid = _calls.Where(x => x.Payment == "credits" && Actor.Owns(x.Account, x.Org) &&
            x.At >= _snapshot.T.AddHours(-24) && x.At < _snapshot.T).ToArray();
        var paidUnits = paid.Sum(x => x.Units ?? 0);
        var parts = ClaudeProjection.Parts(paid);
        var credits = new { hasCredits = (bool?)null, unlimited = (bool?)null, balance = (string?)null,
            lastChangedAt = (DateTimeOffset?)null, state = "unknown", burn = Missing("没有独立核验的余额流水"),
            verifiedUsage24h = new { calls = paid.Length, tokens = parts.Total,
                parts = new[] { parts.FreshInput, parts.Output, parts.CacheWrite5m, parts.CacheWrite1h, parts.CachedInput },
                subagentTokens = paid.Where(x => x.Raw.Subagent).Sum(x => x.Tokens),
                usd = paid.Any(x => x.Units is null) ? (object)Missing("付费金额有缺价调用", "unpriced") : paidUnits,
                knownUnits = paidUnits, unpricedTokens = paid.Where(x => !x.Units.HasValue).Sum(x => x.Tokens) } };
        return new(_snapshot.T, _snapshot.K, Mode, who, _main.Meters.Select(m => Window(m, true)).ToArray(),
            top, window, Ruler(), history.Select(x => (object)new { windowKey = x.Key, resetsAt = x.Id.Reset,
                accountKey = Actor.Account, orgKey = Actor.Org, plan = Actor.Plan, regime = Actor.Regime,
                unitsPerPoint = Band.From(x.Slice.ReportRuler).Number("USD/point"),
                points = x.Slice.Pairs.Length == 0 ? (object)Band.NoPair.Wire("point") : x.Slice.Pairs.Sum(g => g.Points),
                maxPercent = x.Cluster.Frames.Max(m => m.Fact.Percent), limitKind = x.Id.LimitKind, scope = x.Id.Scope,
                resetBasis = x.Cluster.Last.Fact.Source, notes = new[] { "本制度同池报告时刻对照" } }).ToArray(),
            plans.Select(m => Model(m, bindings[m.Profile.Model])).ToArray(), pace, validation, quality,
            credits, Side(), External(), Diagnostics())
        {
            RouteSupport = _axes == 0 ? null : new { method = _exact ? "enumerated" : "analytic_outer",
                choiceKeys = _axes, projectedBranches = _branches.Length, includesMixed = true, allBranchesListed = _exact,
                scenarioBasis = _coupled ? "joint_claims" : "payment",
                description = _exact ? "完整离散并集" : "计量与任意混合构成的外包，所列分支为条件情景" }
        };
    }
}
