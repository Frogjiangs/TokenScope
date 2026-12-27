using TokenScope.Core.Analytics.Joint;
using TokenScope.Core.Domain;
using Band = TokenScope.Core.ClaudeCode.Forecast.ClaudeBand;

namespace TokenScope.Core.ClaudeCode.Forecast;

internal sealed record ClaudeProfile(string Model, ClaudeCharge[] Rows, ClaudeCharge[] Witnesses,
    string? Pool, bool Historical, Band Cost, ClaudeTokenParts Low, ClaudeTokenParts High);

internal sealed record ClaudePoolTargets(Band Coefficient, Band Units, Band Tokens, Band Left, Band Hour, Band Day)
{
    public static ClaudePoolTargets Hull(ClaudePoolTargets[] all) => new(
        Band.Hull(all.Select(x => x.Coefficient)), Band.Hull(all.Select(x => x.Units)),
        Band.Hull(all.Select(x => x.Tokens)), Band.Hull(all.Select(x => x.Left)),
        Band.Hull(all.Select(x => x.Hour)), Band.Hull(all.Select(x => x.Day)));

    public JointMixTargets Wire(ClaudeMeterView meter)
    {
        if (!meter.Pool.Active)
        {
            var no = Band.NoWindow.Wire("point");
            return new(no, no, no, no, no, no);
        }
        static string[] Columns(ClaudeVelocity v) => v.Rows.Select(x => x.Column).Distinct().Order(StringComparer.Ordinal).ToArray();
        var models = meter.Mix.Keys.ToArray();
        string[] sources = [meter.Pool.Source];
        return new(Coefficient.Joint(models, sources), Units.Joint(models, sources), Tokens.Joint(models, sources),
            Left.Joint(models, sources), Hour.Joint(Columns(meter.Hour), sources), Day.Joint(Columns(meter.Day), sources));
    }
}

internal sealed record ClaudeVelocity(ClaudeDebit[] Rows, double Hours, Band Tokens, Band Dollars,
    Band Rate, Band Eta, double Known, double Confirmed, long Unpriced, int Unknown);
internal sealed record ClaudeMeterView(ClaudePool Pool, Band Left, Band Scale, ClaudeVelocity Hour,
    ClaudeVelocity Day, Dictionary<string, double> Mix, ClaudePoolTargets Physical, ClaudePoolTargets Card, string CardStatus);

internal sealed record ClaudeModelBands(Band Tokens, Band Remaining, Band Hours)
{
    public static ClaudeModelBands Hull(ClaudeModelBands[] all) => new(Band.Hull(all.Select(x => x.Tokens)),
        Band.Hull(all.Select(x => x.Remaining)), Band.Hull(all.Select(x => x.Hours)));
    public JointModelTargets Wire(string model, string[] pointSources, string[] sources) => new(Tokens.Joint([model], pointSources),
        Remaining.Joint([model], sources), Hours.Joint([model], sources));
}
internal sealed record ClaudeModelPool(ClaudeMeterView Meter, Band Beta, Band Ratio, Band Scale, Band Dollars,
    ClaudeModelBands Physical, ClaudeModelBands Card, ClaudeModelBands Report);
internal sealed record ClaudeModelPlan(ClaudeProfile Profile, ClaudeModelPool[] Pools, ClaudeModelPool? Anchor,
    ClaudeForecastBinding Binding, Band Load, Band Equivalent, ClaudeModelBands Physical, ClaudeModelBands Card,
    ClaudeModelBands Report, string CardStatus);
internal sealed record ClaudeWorld(string Id, ClaudeMeterView[] Meters, ClaudeModelPlan[] Plans,
    ClaudeForecastBinding Hour, ClaudeForecastBinding Day);

internal static class ClaudeProjection
{
    internal static ClaudeTokenParts Parts(IEnumerable<ClaudeCharge> rows)
    {
        long i = 0, o = 0, w = 0, h = 0, c = 0;
        foreach (var item in rows)
        {
            var r = item.Raw.Parts;
            i += r.FreshInput;
            o += r.Output;
            w += r.CacheWrite5m;
            h += r.CacheWrite1h;
            c += r.CachedInput;
        }
        return new(i, o, w, h, c);
    }

    internal static Band Balance(ClaudePool p)
    {
        if (p.Spent) return Band.Exact(0);
        if (p.Last is not { } r || p.Slice.Phase is "stale" or "reset_pending") return Band.NoWindow;
        return new(Math.Max(0, Math.Round(r.Capacity - r.High, 12)), Math.Max(0, Math.Round(r.Capacity - r.Low, 12)),
            r.Censored ? null : Math.Max(0, r.Capacity - r.Used), Detail: r.Censored ? "删失读数不能证明用尽" : "本池量化带");
    }

    private static Band ReportScale(ClaudePool p, bool outer)
    {
        if (!p.Active) return Band.NoWindow;
        if (!outer || !p.Slice.ReportConditional) return Band.From(p.Slice.ReportRuler);
        if (p.Excluded.Any(x => x.Reason == "unpriced")) return Band.Unknown;
        var byKey = p.Slice.Calls.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var ranges = p.Slice.Pairs.Select(x =>
        {
            var known = x.UsageKeys.Where(k => byKey[k].Required).Sum(k => byKey[k].Units ?? 0);
            return new Band((double)known / (x.Points + x.Error), x.Points > x.Error ?
                (double)x.Units / (x.Points - x.Error) : double.PositiveInfinity, Detail: "逐组计费去向与量化外包");
        }).ToArray();
        return ranges.Length > 0 ? Band.Hull(ranges) : Band.NoPair;
    }

    private static Band PriceRange(IEnumerable<(long Tokens, decimal? Units, bool Required)> rows)
    {
        decimal amount = 0;
        long tokens = 0;
        var optional = new List<(long Tokens, decimal Units)>();
        foreach (var r in rows)
        {
            if (r.Units is not { } dollars || r.Tokens == 0 && dollars != 0) return Band.Unknown;
            if (r.Tokens == 0) continue;
            if (!r.Required) optional.Add((r.Tokens, dollars));
            else
            {
                amount += dollars;
                tokens += r.Tokens;
            }
        }
        if (tokens == 0 && optional.Count == 0) return Band.Absent("没有可定价构成", "unpriced");
        // An extremal mean includes every optional observation on the improving
        // side of the mean. Check the two sorted prefix chains, not just 0/all.
        optional.Sort((a, b) => (a.Units * b.Tokens).CompareTo(b.Units * a.Tokens));
        double Edge(bool lower)
        {
            var u = amount;
            var n = tokens;
            decimal? best = n == 0 ? null : u / n;
            for (var i = 0; i < optional.Count; i++)
            {
                var next = optional[lower ? i : optional.Count - 1 - i];
                u += next.Units;
                n += next.Tokens;
                var value = u / n;
                if (!best.HasValue || (lower ? value < best : value > best)) best = value;
            }
            return (double)(best!.Value * 1_000_000m);
        }
        var lo = Edge(true);
        var hi = Edge(false);
        return new(lo, hi, lo == hi ? lo : null, Detail: "所有非空计费构成的价格外包");
    }

    private static bool Eligible(ClaudeCharge r, ClaudePool? pool)
    {
        if (r.Conflict || r.Owner is null) return false;
        return r.Claims.Any(c => c.Payment != "credits" && (pool is null ||
            ((c.Limits is null || c.Limits.Contains(pool.Id.LimitId, StringComparer.Ordinal))
             && (pool.Id.LimitKind != "five_hour" || c.Payment != "wrap_up"))));
    }

    private static ClaudeProfile Profile(ClaudeSnapshot snap, ClaudeActor actor, string model, ClaudePool? anchor,
        ClaudeCharge[] history, bool outer)
    {
        var current = anchor?.Slice.Calls.Where(r => r.Model == model).ToDictionary(x => x.Key, StringComparer.Ordinal)
            ?? new Dictionary<string, ClaudeDebit>();
        var allowed = history.Where(r => actor.Owns(r.Account, r.Org) && Eligible(r, anchor) &&
            (actor.Same(r.Owner) || r.Owner?.Regime is null)).ToArray();
        var until = anchor?.Id.LimitKind == "weekly_all" ? anchor.Id.Start : snap.T;
        ClaudeCharge[][] layers = [allowed.Where(r => current.ContainsKey(r.Key)).ToArray(),
            allowed.Where(r => until.AddDays(-7) <= r.At && r.At < until).ToArray(), allowed];
        var active = layers.FirstOrDefault(l => l.Length > 0) ?? [];
        var std = active.Where(r => r.Raw.Tier == "standard").ToArray();
        bool Required(ClaudeCharge x) => current.TryGetValue(x.Key, out var debit) ? debit.Required : x.Claims.Length == 1;
        var parts = Parts(std);
        var cost = parts.Total > 0 && std.All(r => r.Units.HasValue) ?
            Band.Exact((double)(std.Sum(r => r.Units!.Value) * 1_000_000m / parts.Total)) :
            Band.Absent("没有完整的标准档价卡构成", std.Length == 0 && active.Length != 0 ? "unknown_tier" : "unpriced");
        if (!outer) return new(model, std, active, anchor?.Key, current.Count == 0, cost, parts, parts);
        var spans = new List<Band>();
        var mins = new List<ClaudeTokenParts>();
        var maxes = new List<ClaudeTokenParts>();
        foreach (var layer in layers)
        {
            var rows = layer.Where(r => r.Raw.Tier == "standard").ToArray();
            if (rows.Length != 0)
            {
                spans.Add(PriceRange(rows.Select(r => (r.Tokens, r.Units, Required(r)))));
                mins.Add(Parts(rows.Where(Required)));
                maxes.Add(Parts(rows));
            }
            if (layer.Any(Required)) break;
        }
        if (spans.Count > 0) cost = Band.Hull(spans);
        return new(model, std, active, anchor?.Key, current.Count == 0, cost,
            Components(mins, true), Components(maxes, false));
    }

    internal static ClaudeTokenParts Components(IEnumerable<ClaudeTokenParts> rows, bool lower)
    {
        var source = rows.ToArray();
        long Extreme(Func<ClaudeTokenParts, long> field) => source.Length == 0 ? 0 : lower ? source.Min(field) : source.Max(field);
        return new(Extreme(x => x.FreshInput), Extreme(x => x.Output), Extreme(x => x.CacheWrite5m),
            Extreme(x => x.CacheWrite1h), Extreme(x => x.CachedInput));
    }

    private static Band Apply(ClaudePool p, Band scale, Band left, bool card = false)
    {
        if (scale.Empty) return scale;
        if (p.Spent && !(card && scale.Missing)) return Band.Exact(0);
        return left.Times(scale);
    }

    internal static ClaudeVelocity Velocity(ClaudePool p, ClaudeDebit[] calls, double hours, Band scale)
    {
        var tokens = calls.Sum(x => x.Parts.Total);
        var known = calls.Where(x => x.Required).ToArray();
        var confirmed = (double)known.Sum(x => x.Units ?? 0) / hours;
        var full = (double)calls.Sum(x => x.Units ?? 0) / hours;
        var uncertain = calls.Length - known.Length;
        var load = uncertain == 0 ? Band.Exact(tokens / hours) :
            new Band(known.Sum(x => x.Parts.Total) / hours, tokens / hours, Detail: "仅确认套餐至全部可能入池的吞吐");
        var dollars = calls.Any(x => x.Units is null)
            ? Band.Absent("仅有已知小计；完整速度含缺价调用", calls.Any(x => x.Tier is not ("standard" or "fast"))
                ? "unknown_tier" : "unpriced")
            : uncertain == 0 ? Band.Exact(full) : new Band(confirmed, full, Detail: "支付路径未定的价格范围");
        var speed = !p.Active ? Band.NoWindow : tokens == 0 ? Band.Idle : dollars.Divide(scale);
        var eta = p.Spent ? Band.Exact(0) : Balance(p).Divide(speed);
        return new(calls, hours, load, dollars, speed, eta, full, confirmed,
            calls.Where(x => x.Units is null).Sum(x => x.Parts.Total), uncertain);
    }

    private static Dictionary<string, double> Mix(IEnumerable<ClaudeDebit> rows, double divisor) =>
        rows.GroupBy(x => x.Column, StringComparer.Ordinal).ToDictionary(g => g.Key,
            g => (double)g.Sum(x => x.Units ?? 0) / divisor, StringComparer.Ordinal);

    internal static ClaudeMeterView Measure(ClaudePool p, bool outer)
    {
        var scale = ReportScale(p, outer);
        var left = Balance(p);
        var hour = Velocity(p, p.InHours(1), 1, scale);
        var day = Velocity(p, p.InHours(24), 24, scale);
        var seg = p.Slice.Current;
        var keys = seg?.UsageKeys.ToHashSet(StringComparer.Ordinal);
        var rows = p.Slice.Calls.Where(x => keys?.Contains(x.Key) == true).ToArray();
        var total = (double)rows.Sum(x => x.Units ?? 0);
        var mix = total > 0 && rows.All(x => x.Units.HasValue) ? Mix(rows, total) : [];
        var fit = p.Slice.Fit;
        var cardState = rows.Any(x => x.Units is null) ? "unresolved" : fit?.CardStatus ?? "unresolved";
        Band Query(Dictionary<string, double> v, bool reciprocal, bool card)
        {
            if (!p.Active) return Band.NoWindow;
            if (fit?.IsFeasible != true || card && cardState == "incompatible") return Band.Of(null, fit, card);
            if (card && cardState != "compatible") return Band.Absent("等系数卡价相容性未决");
            if (v.Count == 0) return Band.Absent("没有完整计价构成");
            return Band.Of(card ? fit.CardProject(v, reciprocal) : fit.Project(v, reciprocal), fit, card);
        }
        Band Duration(ClaudeVelocity v, bool card)
        {
            if (v.Dollars.Missing || v.Tokens.High == 0)
            {
                var failure = fit?.Status == "infeasible" || card && cardState == "incompatible"
                    ? Band.Of(null, fit, card) : v.Dollars.Missing ? v.Dollars : Band.Idle;
                return Apply(p, failure, left, card);
            }
            var high = Query(Mix(v.Rows, v.Hours), true, card);
            if (v.Unknown != 0 && !high.Missing)
            {
                var fixedRows = v.Rows.Where(x => x.Required).ToArray();
                var low = fixedRows.Length == 0 ? Band.Unknown : Query(Mix(fixedRows, v.Hours), true, card);
                high = high with { High = low.High, State = "bounded", Detail = "全部可入与仅已证套餐两端" };
            }
            return Apply(p, high, left, card);
        }
        ClaudePoolTargets Targets(bool card)
        {
            var beta = Query(mix, false, card);
            var usd = beta.Inverse();
            var tokens = total > 0 ? usd.Scale(rows.Sum(x => x.Parts.Total) / total) : usd;
            if (outer && rows.Any(x => !x.Required) && !beta.Missing)
            {
                if (!card)
                {
                    var range = mix.Keys.Select(k => fit!.Models[k].Coefficient).ToArray();
                    beta = new(range.Min(x => x.Low), range.Max(x => x.High), Detail: "可入模型列的组合外包");
                    usd = beta.Inverse();
                }
                var price = PriceRange(rows.Select(x => (x.Parts.Total, x.Units, x.Required)));
                tokens = usd.Scale(1_000_000).Divide(price);
            }
            return new(beta, usd, tokens, Apply(p, tokens, left, card), Duration(hour, card), Duration(day, card));
        }
        return new(p, left, scale, hour, day, mix, Targets(false), Targets(true), cardState);
    }

    private static ClaudeModelPool Limit(ClaudeMeterView meter, ClaudeProfile profile, Band load)
    {
        var p = meter.Pool;
        var fit = p.Slice.Fit;
        var m = profile.Model;
        var data = fit?.Models.GetValueOrDefault(m);
        var beta = Band.Of(data?.CoefficientTarget, fit);
        var usd = Band.Of(data?.UnitsTarget, fit);
        var ratio = beta.Empty ? beta : data?.Ratio is { } r ? new Band(r.Low, r.High, Detail: "仅在正参考系数下定义") :
            Band.Absent("参考系数尚未证正");
        ClaudeModelBands Convert(Band value, bool card = false)
        {
            var token = !value.Empty && profile.Cost.Missing ? profile.Cost : value.Scale(1_000_000).Divide(profile.Cost);
            var amount = Apply(p, token, meter.Left, card);
            return new(token, amount, amount.Divide(load));
        }
        var cardUsd = meter.CardStatus == "unresolved" && !beta.Empty
            ? Band.Absent("等系数卡价相容性未决")
            : Band.Of(fit?.IsFeasible == true && fit.CardCompatible
                ? fit.CardProject(new Dictionary<string, double> { [m] = 1 }, true) : null, fit, true);
        return new(meter, beta, ratio, usd, Apply(p, usd, meter.Left),
            Convert(usd), Convert(cardUsd, true), Convert(p.Optional ? Band.NoPair : meter.Scale));
    }

    internal static string CardStatus(IEnumerable<string> values)
    {
        var options = values.Distinct().ToArray();
        return options.Length == 1 ? options[0] : "unresolved";
    }

    private static ClaudeModelPlan Model(ClaudeSnapshot snap, ClaudeActor who, string model,
        ClaudeCharge[] calls, ClaudeMeterView[] meters, bool outer)
    {
        // An unnamed membership set is not evidence of non-applicability. Keep the
        // two conditional outcomes without routing any real usage by a display label.
        var applicable = meters.Where(x => x.Pool.Cluster.Accepts(model) ||
            x.Pool.Optional && x.Pool.Id.Members.Length == 0).ToArray();
        var active = applicable.Where(x => x.Pool.Active)
            .OrderBy(x => x.Pool.Id.LimitKind switch { "weekly_all" => 0, "five_hour" => 1, _ => 2 })
            .ThenBy(x => x.Pool.Key, StringComparer.Ordinal).ToArray();
        var anchor = active.FirstOrDefault();
        var profile = Profile(snap, who, model, anchor?.Pool, calls, outer);
        var load = anchor?.Hour.Tokens ?? Band.NoWindow;
        var required = active.Select(x => Limit(x, profile, load)).ToArray();
        var optional = applicable.Where(x => x.Pool.Optional).Select(x => Limit(x, profile, load)).ToArray();
        var bounds = required.Select(x => new ClaudeContender(x.Meter.Pool, x.Physical.Hours,
            x.Physical.Remaining, x.Dollars)).ToArray();
        var choice = ClaudeOrdering.Select(bounds, "wall60m", model, "standard",
            load is { Missing: false, Low: > 0, Upper: not null },
            profile.Cost is { Missing: false, Low: > 0, Upper: not null });
        if (optional.Length > 0 && !required.Any(x => x.Meter.Pool.Spent))
            choice = choice with { State = active.Length > 0 ? "undetermined" : "no_window", ResolvedWindowKey = null,
                Basis = "仍有未证适用的专属池", ResetOrder = "unknown", HoursToExhaustion = Band.NoWindow.Wire("h") };
        ClaudeModelBands Aggregate(Func<ClaudeModelPool, ClaudeModelBands> pick)
        {
            var point = required.Length == 0 ? Band.NoWindow : pick(required[0]).Tokens;
            var left = Band.Min(required.Select(x => pick(x).Remaining).ToArray(),
                optional.Select(x => pick(x).Remaining).ToArray());
            return new(point, left, left.Divide(load));
        }
        var equiv = anchor is null || anchor.Pool.Id.Scope is not null ? Band.NoWindow :
            Band.Min(required.Select(x => x.Meter == anchor ? anchor.Left :
                   Apply(x.Meter.Pool, x.Meter.Scale, x.Meter.Left).Divide(anchor.Scale)).ToArray(),
                optional.Select(_ => Band.Unknown).ToArray());
        var guard = required.Any(x => x.Meter.CardStatus == "incompatible") ? "incompatible" :
            optional.Length != 0 ? "unresolved" : CardStatus(required.Select(x => x.Meter.CardStatus));
        return new(profile, [.. required, .. optional], required.FirstOrDefault(), choice, load, equiv,
            Aggregate(x => x.Physical), Aggregate(x => x.Card), Aggregate(x => x.Report), guard);
    }

    internal static ClaudeWorld World(ClaudeSnapshot snap, ClaudeActor actor, string[] models,
        ClaudePool[] pools, ClaudeCharge[] calls, string label, bool outer)
    {
        var meters = pools.Select(p => Measure(p, outer)).ToArray();
        var active = meters.Where(x => x.Pool.Active).ToArray();
        var history = calls.Where(x => x.Account == actor.Account && !x.Conflict).ToLookup(r => r.Model);
        var plans = models.Select(m => Model(snap, actor, m, history[m].ToArray(), meters, outer)).ToArray();
        return new(label, meters, plans,
            ClaudeOrdering.Select(active.Select(x => new ClaudeContender(x.Pool, x.Physical.Hour)).ToArray(), "wall60m"),
            ClaudeOrdering.Select(active.Select(x => new ClaudeContender(x.Pool, x.Physical.Day)).ToArray(), "wall24h"));
    }
}
