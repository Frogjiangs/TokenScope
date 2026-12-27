using TokenScope.Core.Domain;
using Band = TokenScope.Core.ClaudeCode.Forecast.ClaudeBand;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed partial class ClaudeResponseBuilder
{
    private static string Label(string model)
    {
        var parts = model.Split('-');
        return parts.Length == 4 && parts[0] == "claude" && parts[1].Length != 0 &&
            int.TryParse(parts[2], out _) && int.TryParse(parts[3], out _)
            ? $"Claude {char.ToUpperInvariant(parts[1][0])}{parts[1][1..]} {parts[2]}.{parts[3]}" : model;
    }

    private static object TokenBounds(ClaudeTokenParts lo, ClaudeTokenParts hi) => new
    {
        freshInput = new { low = lo.FreshInput, high = hi.FreshInput },
        output = new { low = lo.Output, high = hi.Output },
        cacheWrite5m = new { low = lo.CacheWrite5m, high = hi.CacheWrite5m },
        cacheWrite1h = new { low = lo.CacheWrite1h, high = hi.CacheWrite1h },
        cachedInput = new { low = lo.CachedInput, high = hi.CachedInput }
    };

    private object Composition(ClaudeProfile profile, string basis)
    {
        var count = ClaudeProjection.Parts(profile.Rows);
        return new
        {
            count.FreshInput, count.Output, count.CacheWrite5m, count.CacheWrite1h, count.CachedInput,
            profileWindow = profile.Historical ? "own_history" : "current_window",
            profileWindowKey = profile.Historical ? null : profile.Pool,
            reasoning = Missing("推理已计入输出"), routeBasis = basis,
            sourceKeys = _main.Meters.Where(p => p.Pool.Key == profile.Pool).Select(p => p.Pool.Source).ToArray()
        };
    }

    private object Price(ClaudeProfile profile, string basis)
    {
        var rate = _snapshot.Rate(profile.Model, "standard", _snapshot.T);
        if (rate is null) return Missing("没有该模型的可见标准价卡", "unpriced");
        var fast = _snapshot.Rate(profile.Model, "fast", _snapshot.T);
        var versions = profile.Rows.GroupBy(x => x.Price?.Version)
            .Select(g => new { version = g.Key, tokenCount = g.Sum(x => x.Tokens),
                calls = g.Count(), knownUnits = g.Sum(x => x.Units ?? 0) }).ToArray();
        return new
        {
            rate.Version, rate.EffectiveAt, rate.RecordedAt, source = _snapshot.Input.Prices.Count == 0 ? "official" : "versioned",
            basisText = "按发生时间适用、截至取证时可见的 API 参考价；不等于订阅实收",
            freshPerM = rate.Fresh, outputPerM = rate.Output, cacheWrite5mPerM = rate.Write5m,
            cacheWrite1hPerM = rate.Write1h, cachedPerM = rate.Cached, includedMultiplier = 1, paidMultiplier = 1,
            fastMultiplier = fast is not null && rate.Fresh > 0 ? (object)(fast.Fresh / rate.Fresh) :
                Missing("缺已核的 Fast 单价", "unknown_tier"), unit = "USD/MTok", rate.Url,
            compositionVersions = versions, crossVersion = versions.Length > 1, compositionBasis = basis
        };
    }

    private object Recent(string model)
    {
        var all = _calls.Where(x => x.Account == Actor.Account && !x.Conflict &&
            x.At >= _snapshot.T.AddHours(-24) && x.At < _snapshot.T).ToArray();
        var rows = all.Where(x => x.Model == model).ToArray();
        var n = rows.Sum(x => x.Tokens);
        var total = all.Sum(x => x.Tokens);
        var cost = rows.Sum(x => x.Units ?? 0);
        var dollars = all.Sum(x => x.Units ?? 0);
        return new
        {
            hours = 24, tokens = n, calls = rows.Length, subagentTokens = rows.Where(r => r.Raw.Subagent).Sum(x => x.Tokens),
            share = total == 0 ? 0 : (double)n / total, knownUnits = cost,
            units = rows.Any(x => x.Units is null) ? (object)Missing("近 24h 明细缺价", "unpriced") : cost,
            unitShare = dollars > 0 && all.All(x => x.Units.HasValue) ? (object)(cost / dollars) : Missing("全量金额未核齐")
        };
    }

    private static object CompositionRange(ClaudeModelPlan model, string routeBasis)
    {
        var ruler = model.Anchor?.Meter.Pool.Slice.ReportRuler;
        if (ruler is null) return Band.NoPair.Wire("Token/point");
        var values = new List<double>();
        foreach (var g in model.Profile.Rows.GroupBy(x => x.At.ToUnixTimeSeconds() / 3600))
        {
            var units = g.Sum(x => x.Units ?? 0);
            if (units > 0 && g.All(x => x.Units.HasValue)) values.Add(g.Sum(x => x.Tokens) / (double)units * ruler.Value);
        }
        if (values.Count == 0) return Missing("没有完整小时构成");
        values.Sort();
        double At(double q)
        {
            var i = q * (values.Count - 1);
            return values[(int)i] + (i - (int)i) * (values[(int)Math.Ceiling(i)] - values[(int)i]);
        }
        return new { low = At(0.1), high = At(0.9), hours = values.Count, routeBasis };
    }

    private static ClaudeModelPool Matching(ClaudeModelPlan model, string key) =>
        model.Pools.First(x => x.Meter.Pool.Key == key);

    private static object[] PerPool(ClaudeModelPlan m, ClaudeModelPlan[] variants)
    {
        var model = m.Profile.Model;
        return m.Pools.Select(x =>
        {
            var p = x.Meter.Pool;
            var rows = variants.Length == 0 ? [x] : variants.Select(r => Matching(r, p.Key)).ToArray();
            var physical = ClaudeModelBands.Hull(rows.Select(r => r.Physical).ToArray());
            var card = ClaudeModelBands.Hull(rows.Select(r => r.Card).ToArray());
            var report = ClaudeModelBands.Hull(rows.Select(r => r.Report).ToArray());
            JointValue Target(Band q) => q.Joint([model], [p.Source]);
            string[] clocks = m.Anchor is { } a && a.Meter.Pool.Key != p.Key ? [p.Source, a.Meter.Pool.Source] : [p.Source];
            return (object)new
            {
                windowKey = p.Key, sourceKeys = new[] { p.Source }, pointUnit = Unit(p),
                pointsPerNativePercent = p.Last?.Factor, tokensPerPoint = Target(physical.Tokens),
                tokensPerNativePercent = p.Last is { } last ? (object)Target(physical.Tokens.Scale(last.Factor)) :
                    Band.NoWindow.Wire("Token/native%"),
                remainingTokens = Target(physical.Remaining), cardRemainingTokens = Target(card.Remaining),
                conditionalRemaining = report.Remaining.Wire("Token"),
                conditionalTokensPerPoint = report.Tokens.Wire("Token/point"),
                hours = physical.Hours.Joint([model], clocks), cardHours = card.Hours.Joint([model], clocks)
            };
        }).ToArray();
    }

    private object[] Scenarios(ClaudeModelPlan model, ClaudeModelPlan[] variants, bool summary = false)
    {
        var choices = variants.Length == 0 ? [model] : variants;
        var live = model.Pools.Where(x => x.Meter.Pool.Active).ToArray();
        var scoped = model.Pools.Where(x => x.Meter.Pool.Id.Scope is not null).ToArray();
        var weekly = live.FirstOrDefault(x => x.Meter.Pool.Id.LimitKind == "weekly_all");
        var shared = live.Where(x => x.Meter.Pool.Id.Scope is null).ToArray();
        var items = new List<object>();
        var all = summary && !_coupled && _byModel.TryGetValue(model.Profile.Model, out var peers) && peers.Length > 1 ? peers[1] : null;
        void Add(string id, string label, ClaudeModelPool? point, ClaudeModelPool[] members,
            Func<ClaudeModelPlan, Band> amount, Func<ClaudeModelPlan, Band>? pointScale = null)
        {
            var key = point?.Meter.Pool.Key;
            var left = Band.Hull(choices.Select(amount));
            var hours = Band.Hull(choices.Select(x => amount(x).Divide(x.Load)));
            var unit = key is null ? Band.NoPair : Band.Hull(choices.Select(x => pointScale?.Invoke(x) ?? Matching(x, key).Report.Tokens));
            var reset = members.Where(x => x.Meter.Pool.Active).Select(x =>
                (x.Meter.Pool.Id.Reset - _snapshot.T).TotalHours).DefaultIfEmpty(0).Min();
            items.Add(new
            {
                id, label, pointWindowKey = key, windowKeys = members.Select(x => x.Meter.Pool.Key).ToArray(),
                sourceKeys = members.Select(x => x.Meter.Pool.Source).ToArray(),
                tokensPerPoint = unit.Wire("Token/point"), remainingTokens = left.Wire("Token"), hours = hours.Wire("h"),
                metric = "wall60m", plan = model.Profile.Model, tier = "standard", projectedFrom = _snapshot.T,
                throughputWindowKey = model.Anchor?.Meter.Pool.Key, tokensPerHour = model.Load.Number("Token/h"),
                throughputBasis = model.Load.Center is null ? "route_envelope" : "confirmed_plan",
                allIncludedHours = all is null ? null : amount(all).Divide(all.Load).Wire("h"), resetOrder = hours.Order(reset)
            });
        }
        if (shared.Length != 0 && scoped.Length != 0)
        {
            Add("scoped_applies", "若专属池适用：按其独立标尺", scoped[0], model.Pools,
                x => Band.Min(x.Pools.Select(r => r.Report.Remaining).ToArray(), []));
            if (scoped.Any(x => x.Meter.Pool.Optional))
                Add("scoped_not_applicable", "若待证专属不适用", weekly ?? model.Anchor, live,
                    x => Band.Min(x.Pools.Where(r => r.Meter.Pool.Active).Select(r => r.Report.Remaining).ToArray(), []));
            if (weekly is not null && !scoped.Any(x => x.Meter.Pool.Spent))
                Add("scoped_same_scale", "仅假设专属与共享周同尺", weekly, model.Pools, x =>
                {
                    var week = Matching(x, weekly.Meter.Pool.Key);
                    var values = shared.Select(y => Matching(x, y.Meter.Pool.Key).Report.Remaining).ToList();
                    foreach (var special in scoped)
                    {
                        var p = special.Meter.Pool;
                        var same = Math.Abs((p.Id.Reset - week.Meter.Pool.Id.Reset).TotalSeconds) <= 180 &&
                            p.Slice.Phase is not ("stale" or "reset_pending");
                        values.Add(same ? special.Meter.Left.Times(week.Report.Tokens) : Band.NoWindow);
                    }
                    return Band.Min(values, []);
                });
        }
        var changed = live.Where(x => _changes[x.Meter.Pool.Key].Basis == "H3").ToArray();
        if (changed.Length > 0)
        {
            Band Reduced(ClaudeModelPool row, ClaudeModelPlan x) =>
                ClaudeChange.DropScale(row.Meter.Pool).Scale(1_000_000).Divide(x.Profile.Cost);
            Band Remaining(ClaudeModelPlan x)
            {
                var values = x.Pools.Where(row => row.Meter.Pool.Active)
                    .Select(row => _changes[row.Meter.Pool.Key].Basis == "H3"
                        ? Reduced(row, x).Times(row.Meter.Left) : row.Report.Remaining).ToArray();
                return Band.Min(values, x.Pools.Where(row => row.Meter.Pool.Optional).Select(_ => Band.Unknown).ToArray());
            }
            Add("external", "若为外用：官方余额已经扣减", model.Anchor, model.Pools, x => x.Report.Remaining);
            var affected = changed[0];
            Add("capacity_drop", "若容量下调：按同段独立本机耗点核算", affected, model.Pools,
                Remaining, x => Reduced(Matching(x, affected.Meter.Pool.Key), x));
        }
        return items.ToArray();
    }

    private object Model(ClaudeModelPlan m, ClaudeForecastBinding choice)
    {
        var name = m.Profile.Model;
        var peers = _byModel.GetValueOrDefault(name, []);
        var variants = _exact ? peers : [];
        var data = _exact ? variants : [m];
        var keys = m.Pools.Select(x => x.Meter.Pool.Source).ToArray();
        var point = m.Anchor?.Meter.Pool;
        var guard = ClaudeProjection.CardStatus(data.Select(x => x.CardStatus));
        var measured = ClaudeModelBands.Hull(data.Select(x => x.Physical).ToArray());
        var card = ClaudeModelBands.Hull(data.Select(x => x.Card).ToArray());
        var report = ClaudeModelBands.Hull(data.Select(x => x.Report).ToArray());
        var q = Band.Hull(data.Select(x => x.Profile.Cost));
        var speed = Band.Hull(data.Select(x => x.Load));
        var beta = Band.Hull(data.Select(x => x.Anchor?.Beta ?? Band.NoWindow));
        var ratio = Band.Hull(data.Select(x => x.Anchor?.Ratio ?? Band.NoWindow));
        var scale = Band.Hull(data.Select(x => x.Anchor?.Scale ?? Band.NoWindow));
        var equivalent = Band.Hull(data.Select(x => x.Equivalent));
        var sources = point is null ? Array.Empty<string>() : [point.Source];
        var column = point?.Slice.Fit?.Models.GetValueOrDefault(name);
        var coefficient = beta.Joint([name], sources);
        var tags = new List<string> { "joint_outer_bound" };
        if (m.Profile.Historical) tags.Add("borrowed_profile");
        if (m.Pools.Any(x => x.Meter.Pool.Optional)) tags.AddRange(["scoped_applicability_unknown", "s1_time_bracket"]);
        if (m.Pools.Any(x => x.Meter.Pool.External.Increments.Length != 0)) tags.Add("external_usage_present");
        var reason = point is null ? "no_window" : peers.Length == 0 ? "report_clock" : _exact ? "route_union" : "route_outer";
        var label = peers.Length > 0 ? UnionBasis : "confirmed";
        var basisText = CardText(guard) + (m.Profile.Historical ? "；自身历史构成" : "；本窗构成") +
            (peers.Length > 0 ? "；计费去向联动构成与吞吐，条件情景另列" : "");
        double Share(string tier) => m.Profile.Witnesses.Length == 0 ? 0 :
            m.Profile.Witnesses.Count(x => x.Raw.Tier == tier) / (double)m.Profile.Witnesses.Length;
        var low = ClaudeProjection.Components(data.Select(x => x.Profile.Low), true);
        var high = ClaudeProjection.Components(data.Select(x => x.Profile.High), false);
        return new
        {
            modelId = name, label = Label(name), recent = Recent(name),
            tierMix = new TierMix(Share("standard"), Share("fast"), Share("ultrafast"),
                Math.Max(0, 1 - Share("standard") - Share("fast") - Share("ultrafast"))),
            composition = Composition(m.Profile, label), componentBounds = TokenBounds(low, high),
            price = Price(m.Profile, label), unitsPerMillionTokens = q.Wire("USD/MTok"),
            tokensPerPoint = report.Tokens.Wire("Token/point"), remainingTokens = report.Remaining.Wire("Token"),
            hoursAtCurrentThroughput = report.Hours.Wire("h"),
            standardOnly = new { tokensPerPoint = report.Tokens.Wire("Token/point"), remainingTokens = report.Remaining.Wire("Token") },
            fastOnly = Missing("未来 Fast 路由未证实", "unknown_tier"), availablePoints = equivalent.Wire("point"),
            availablePointsWindowKey = point?.Id.Scope is null ? point?.Key : null,
            availablePointsUnit = point is not null && point.Id.Scope is null ? Unit(point) : null,
            basis = reason, basisText, reasonCodes = tags, compositionRange = CompositionRange(m, label),
            kDiagnostic = ratio.Inverse().Joint([name], sources),
            joint = new
            {
                identification = coefficient.Status, coefficient, ratio = ratio.Joint([name], sources, intervalOnly: true),
                unitsPerPoint = scale.Joint([name], sources), windowKey = point?.Key,
                targets = measured.Wire(name, sources, keys), card = card.Wire(name, sources, keys),
                constraintCount = column?.ConstraintCount ?? 0, shareRange = column?.ShareRange ?? 0,
                cardStatus = guard, detail = CardText(guard)
            },
            scenarios = Scenarios(m, variants, true), perPool = PerPool(m, variants),
            routeCoverage = _exact ? "enumerated" : peers.Length > 0 ? "analytic_outer" : "fixed",
            routeScenarios = peers.Select((peer, i) => new
            {
                basis = _branches[i].Id, price = Price(peer.Profile, _branches[i].Id),
                composition = Composition(peer.Profile, _branches[i].Id),
                unitsPerMillionTokens = peer.Profile.Cost.Wire("USD/MTok"),
                tokensPerPoint = peer.Report.Tokens.Wire("Token/point"),
                remainingTokens = peer.Report.Remaining.Wire("Token"), availablePoints = peer.Equivalent.Wire("point"),
                hoursAtCurrentThroughput = peer.Report.Hours.Wire("h"), tokensPerHour = peer.Load.Number("Token/h"),
                binding = peer.Binding, bindingLimit = peer.Binding.ResolvedWindowKey,
                pointWindowKey = peer.Anchor?.Meter.Pool.Key, throughputWindowKey = peer.Anchor?.Meter.Pool.Key,
                targets = peer.Physical.Wire(name, sources, keys), card = peer.Card.Wire(name, sources, keys), cardStatus = peer.CardStatus,
                perPool = PerPool(peer, []), scenarios = Scenarios(peer, [])
            }).ToArray(),
            binding = choice, bindingLimit = choice.ResolvedWindowKey, pointWindowKey = point?.Key,
            windowKeys = m.Pools.Select(x => x.Meter.Pool.Key).ToArray(), sourceKeys = keys, metric = "wall60m",
            plan = name, tier = "standard", projectedFrom = _snapshot.T, tokensPerHour = speed.Number("Token/h"),
            throughputWindowKey = point?.Key
        };
    }
}
