using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal static class QuotaModelProjection
{
    public static ModelCost[] Costs(IEnumerable<PricedCall> calls) =>
        calls.GroupBy(c => c.Call.Model).Select(g => new ModelCost(g.Key,
            g.Sum(c => c.Call.Tokens), g.Count(), Total(g, c => c.Included), Total(g, c => c.Paid),
            Total(g, c => c.Api), CodexRateLedger.ApiUrl, CodexRateLedger.CheckedOn)).ToArray();

    private static double? Total(IEnumerable<PricedCall> calls, Func<PricedCall, double?> price)
    {
        double sum = 0;
        foreach (var call in calls)
        {
            if (price(call) is not { } cost) return null;
            sum += cost;
        }
        return sum;
    }

    private static object Units(double? value, IEnumerable<PricedCall> scope) =>
        value is { } units ? units : new Unavailable(scope.Any(c => c.Call.Tier == "unknown")
            ? "unknown_tier" : "unpriced", "套餐单位无法完整核对，已知 Token 仍照列。");

    // Use this model's actual calls, not its proportion of total Tokens.
    // Inverting units per point reverses the interval endpoints.
    private static ModelWallPace Pace(DateTimeOffset now, int hours, long tokens,
        PricedCall[] included, double? units, ForecastValue scale)
    {
        var rate = Units(units / hours, included);
        ForecastValue points = rate switch
        {
            Unavailable missing => missing,
            _ when included.Length == 0 => tokens == 0
                ? new Unavailable("idle", "本时段未见该模型的本机调用。")
                : new Unavailable("no_closed_span", "本时段的调用均在触顶后，不计入套餐。"),
            double u when scale is Estimate { Value: > 0 } s => new Estimate(u / s.Value,
                s.High is > 0 ? u / s.High.Value : 0, s.Low > 0 ? u / s.Low : null),
            _ => scale as Unavailable ?? new Unavailable("no_closed_span", "尚未从同窗读数得到正的每点标尺。")
        };
        return new(now.AddHours(-hours), now, tokens / (double)hours, rate, points,
            included.Where(c => c.Included is null).Sum(c => c.Call.Tokens),
            tokens - included.Sum(c => c.Call.Tokens));
    }

    public static ForecastModel[] Build(PricedCall[] calls, QuotaRuler? window, DateTimeOffset now,
        string plan, ForecastValue level, ForecastValue triple, ForecastWindow meter, ForecastPace pace,
        string rulerBasis, ForecastValue tail, ForecastValue tripleTail, QuotaCalibrationFit test, RulerChange change,
        Func<PricedCall, bool> inPlan, ForecastValue? entry) =>
        Rows(calls, window, now, level, inPlan, (id, own, recent, profile) =>
            Model(id, own, recent, profile, window, plan, now, level, triple, meter, pace,
                rulerBasis, tail, tripleTail, test, change, entry));

    // Share only the observed counters and ledger arithmetic with the offline model.
    // Capacity is calculated independently of these historical rows.
    public static ForecastModel[] Ledger(PricedCall[] calls, QuotaRuler? window, DateTimeOffset now,
        string plan, Func<PricedCall, bool> inPlan, Unavailable notProjected) =>
        Rows(calls, window, now, notProjected, inPlan, (id, own, recent, profile) =>
        {
            var (mix, composition, price, _, units) = Facts(id, own, profile, plan, now);
            var tier = new TierComparison(notProjected, notProjected);
            var reasons = new List<string>();
            if (mix.Unknown > 0) reasons.Add("unknown_tier");
            if (id == "(unknown)") reasons.Add("unknown_model");
            if (price.FreshPerM is null) reasons.Add("unpriced");
            ForecastValue cost = profile.Length == 0 ? new Unavailable("idle", "没有本机计价记录。") : units.HasValue
                ? Estimate.Exact(1e6 * units.Value / profile.Sum(c => c.Call.Tokens))
                : new Unavailable(mix.Unknown > 0 ? "unknown_tier" : "unpriced", "本机调用缺档位或适用费率。");
            return new(id, Label(id), recent, mix, composition, price, cost, notProjected, notProjected,
                notProjected, tier, tier, [], "ledger", profile.Length == 0 ? "标准价卡" : own ? "本窗实账" : "近 7 天实账",
                reasons, notProjected, notProjected);
        }, CodexCapacityMeter.Models(now, plan));

    private static ForecastModel[] Rows(PricedCall[] calls, QuotaRuler? window, DateTimeOffset now,
        ForecastValue level, Func<PricedCall, bool> inPlan,
        Func<string, bool, ModelRecent, PricedCall[], ForecastModel> row, IEnumerable<string>? always = null)
    {
        var recent = calls.Where(c => c.Call.At > now.AddHours(-24)).ToLookup(c => c.Call.Model);
        var total = recent.Sum(g => g.Sum(c => c.Call.Tokens));
        var priced = recent.SelectMany(x => x).Where(inPlan).ToArray();
        static double? Effective(PricedCall c) => c.Included;
        var totalUnits = Total(priced, Effective);
        var current = (window?.Calls ?? []).ToLookup(c => c.Call.Model);
        var history = calls.Where(c => c.Call.At > now.AddDays(-7)).ToLookup(c => c.Call.Model);
        return current.Select(g => g.Key).Union(history.Select(g => g.Key)).Union(always ?? [])
            .Select(id =>
            {
                var own = current.Contains(id);
                var profile = (own ? current[id] : history[id]).ToArray();
                var last = recent[id];
                var tokens = last.Sum(c => c.Call.Tokens);
                var included = last.Where(inPlan).ToArray();
                var unit = Total(included, Effective);
                var from = now.AddHours(-1);
                var hourTokens = last.Where(c => c.Call.At > from).Sum(c => c.Call.Tokens);
                var hourPlan = included.Where(c => c.Call.At > from).ToArray();
                var active = new ModelRecent(24, tokens, last.Count(),
                    last.Where(c => c.Call.Subagent).Sum(c => c.Call.Tokens), total == 0 ? 0 : tokens / (double)total,
                    Units(unit, included), totalUnits == 0 ? new Unavailable("idle", "近 24 小时未见套餐用量。")
                        : Units(unit / totalUnits, priced),
                    Pace(now, 1, hourTokens, hourPlan, Total(hourPlan, Effective), level),
                    Pace(now, 24, tokens, included, unit, level));
                return row(id, own, active, profile);
            })
            .OrderByDescending(m => m.Recent.Tokens).ThenBy(m => m.ModelId, StringComparer.Ordinal).ToArray();
    }

    private static (TierMix, ModelComposition, ModelPrice, double?, double?) Facts(
        string id, bool own, PricedCall[] profile, string plan, DateTimeOffset now)
    {
        var tokens = (double)profile.Sum(c => c.Call.Tokens);
        double Share(string tier) => tokens > 0 ? profile.Where(c => c.Call.Tier == tier).Sum(c => c.Call.Tokens) / tokens : 0;
        var mix = new TierMix(Share("standard"), Share("fast"), Share("ultrafast"), Share("unknown"));
        var composition = new ModelComposition(profile.Sum(c => c.Call.Input - c.Call.Cached),
            profile.Sum(c => c.Call.Cached), profile.Sum(c => c.Call.Output), profile.Sum(c => c.Call.Reasoning),
            profile.Length == 0 ? "no_calls" : own ? "current_window" : "own_history");
        var standard = CodexRateLedger.Quote(id, now, plan, "standard");
        var rates = standard.Credits;
        var baseUnits = Total(profile, c => c.Standard);
        var cardUnits = Total(profile, c => c.Included);
        var paid = Total(profile, c => c.Paid);
        var price = new ModelPrice(rates is null ? "unpriced" : standard.Version,
            rates is null ? "unpriced" : "official",
            rates?.InputPerMillion, rates?.CachedInputPerMillion, rates?.OutputPerMillion,
            baseUnits > 0 ? cardUnits / baseUnits : null, baseUnits > 0 ? paid / baseUnits : null,
            CodexRateLedger.CreditsUrl);
        return (mix, composition, price, baseUnits, cardUnits);
    }

    private static ForecastModel Model(string id, bool own, ModelRecent recent, PricedCall[] profile,
        QuotaRuler? window, string plan, DateTimeOffset now, ForecastValue level, ForecastValue triple,
        ForecastWindow meter, ForecastPace pace, string rulerBasis, ForecastValue tail, ForecastValue tripleTail,
        QuotaCalibrationFit test, RulerChange change, ForecastValue? entry)
    {
        var (mix, composition, price, baseUnits, units) = Facts(id, own, profile, plan, now);
        var rates = CodexRateLedger.Quote(id, now, plan, "standard").Credits;
        var fast = CodexRateLedger.Quote(id, now, plan, "fast").IncludedMultiplier;
        var throughput = pace.Wall60m.TokensPerHour;
        var tokens = (double)profile.Sum(c => c.Call.Tokens);

        var reasons = new List<string>();
        var basis = rulerBasis switch
        {
            "current_window" => "window_ruler",
            "previous_window" => "previous_ruler",
            _ => "rate_card_only"
        };
        var text = rulerBasis switch
        {
            "hard_change" => "按官方跳变换算",
            "current_window" => "本窗标尺",
            "previous_window" => "上窗标尺",
            _ => "尚无可计价的闭合跨度"
        };
        basis += own ? "_x_own_profile" : "_x_own_history";
        text += own ? " × 本模型本窗构成" : " × 本模型近 7 日构成";
        if (profile.Length == 1) reasons.Add("one_call");
        if (mix.Unknown > 0) reasons.Add("unknown_tier");
        if (id == "(unknown)") reasons.Add("unknown_model");

        var left = meter.LocalReserve?.RemainingPoints ?? meter.RemainingPoints;
        ForecastValue Remaining(ForecastValue perPoint, Estimate? alternative = null) =>
            left is Estimate { High: 0 } ? Estimate.Exact(0) : (alternative ?? left).Times(perPoint);
        ForecastValue Hours(ForecastValue remaining) => remaining is Unavailable || remaining is Estimate { High: 0 }
            ? remaining : throughput > 0 ? remaining.Scale(1 / throughput)
            : new Unavailable("idle", "近 60 分钟没有本机调用；恢复后按账户 Token 速度换算。");
        TierComparison Compare(double? cost)
        {
            ForecastValue per = cost > 0 ? level.Scale(tokens / cost.Value)
                : new Unavailable("unpriced", "未核定此档的每百万 Token 单价。");
            return new(per, Remaining(cost > 0 ? tail.Scale(tokens / cost.Value) : per));
        }
        var standardOnly = Compare(baseUnits);
        var fastOnly = Compare(baseUnits * (double?)fast);
        ForecastValue intensity, point;
        if (units > 0 && rates is not null)
        {
            intensity = Estimate.Exact(1e6 * units.Value / tokens);
            point = level.Scale(tokens / units.Value);
        }
        else if (baseUnits > 0 && mix.Unknown > 0 && rates is not null)
        {
            // Only the unknown calls vary. No imputed speed enters the ruler.
            var ultra = CodexRateLedger.Quote(id, now, plan, "ultrafast").IncludedMultiplier;
            var max = (double)(ultra ?? fast ?? 1m);
            var known = profile.Sum(c => c.Included ?? 0);
            var unresolved = profile.Where(c => c.Included is null).Sum(c => c.Standard!.Value);
            var low = (known + unresolved) / tokens;
            var high = (known + max * unresolved) / tokens;
            intensity = new Estimate(low * 1e6, low * 1e6, high * 1e6);
            point = level is Estimate s
                ? new Estimate(s.Value / low, s.Low / high, s.High / low) : level;
            basis = "unknown_tier_scenario";
            text += "；未知档按标准情景，范围含已公布的更快档位";
        }
        else
        {
            reasons.Add("unpriced");
            intensity = new Unavailable("unpriced", "无适用价目；每点 Token = 100 万 × 标尺 ÷ 每百万 Token 套餐单位。");
            point = intensity;
            basis = "unpriced";
            text = "缺少可用单价，实际用量照列；联合模型保留无上界的未知价值。";
        }
        var longPoint = intensity is Estimate q && tail is Estimate longScale
            ? new Estimate(longScale.Value * 1e6 / q.Value, longScale.Low * 1e6 / q.High!.Value,
                longScale.High * 1e6 / q.Low) : point;
        var remaining = Remaining(longPoint);
        var hours = Hours(remaining);
        var scenarios = new List<ForecastScenario>();
        void Add(string key, string title, ForecastValue per, ForecastValue balance, ForecastValue? duration = null)
        {
            var h = duration ?? Hours(balance);
            scenarios.Add(new(key, title, per, balance, h, QuotaForecastV2Service.ResetOrder(h, pace.ResetInHours)));
        }

        if (meter.LocalReserve is not null)
        {
            text = text.TrimEnd('。') + "；按同账户本机用量预留，未确认结算。";
            Add("reported_balance", "未预留 · 按官方最近读数", point, meter.RemainingPoints.Times(longPoint));
        }
        if (id == CodexRateLedger.Astra63)
        {
            reasons.Add("plan_scenarios");
            text += "；套餐折算分两种情景";
            Add("card", "卡价同价", point, remaining);
            ForecastValue alternative = units > 0 ? triple.Scale(3 * tokens / units.Value)
                : new Unavailable("unknown_tier", "需确认速度档，才能重算 3× 情景。");
            Add("included_3x", "套餐 3× 情景", alternative,
                Remaining(units > 0 ? tripleTail.Scale(3 * tokens / units.Value) : alternative,
                    meter.LocalReserve?.TripleRemainingPoints));
        }
        if (units > 0)
        {
            void Alternative(string name, string title, ForecastValue? scale)
            {
                if (scale is null) return;
                var per = scale.Scale(tokens / units.Value);
                Add(name, title, per, Remaining(per));
            }
            if (change.State is "candidate" or "composition" || change is { Level: "L2", State: "undetermined" })
                Alternative("recent_scale", "按近段标尺", change.To);
            if (change.State == "confirmed")
            {
                Alternative("unchanged", change.Basis == "H2" ? "沿用原标尺（同一剩余读数）" : "若未调整", change.From);
                Alternative("recent_scale", "若累计消耗保留，按跨界可能扣费范围换算", entry);
            }
            if (change is { Basis: "H2", State: "conflict" })
            {
                Alternative("unchanged", "固定最近读数余量换尺试算（非旧制已核余量）", change.From);
                Alternative("recent_scale", "若同窗回落有效，按新标尺情景", change.To);
                if (change.L2Candidate is { } candidate)
                    Alternative("l2_candidate_scale", "两块统计候选 · 按近段标尺试算", candidate.To);
            }
            if ((change.RelatedChange ?? change) is { Basis: "H3", State: "undetermined" } rise)
            {
                var trial = change.RelatedChange is null ? "" : "（按相同最近读数余量试算）";
                Alternative("external", "若为外部用量或延后结算，沿用原标尺" + trial, rise.From);
                Alternative("capacity_drop", "若原累计消耗保留且额度下调" + trial, rise.To);
            }
        }
        if (throughput == 0 && remaining is Estimate && pace.Idle is { LastActiveRate: > 0 } idle)
            Add("resume", "恢复到最近活跃一小时的速度", point, remaining, remaining.Scale(1 / idle.LastActiveRate));

        object compositionRange = new Unavailable("no_closed_span", "本窗没有可换算的活跃小时。");
        if (own && level is Estimate calibrated)
        {
            var hourly = profile.GroupBy(c => c.Call.At.UtcTicks / TimeSpan.TicksPerHour)
                .Where(g => g.All(c => c.Included > 0))
                .Select(g => calibrated.Value * g.Sum(c => c.Call.Tokens) / g.Sum(c => c.Included!.Value)).ToArray();
            if (RatioBand.From(hourly) is { } band)
                compositionRange = new CompositionRange(band.Low, band.High, hourly.Length);
        }
        if (test.Source == "previous_regime" && point is Estimate current)
        {
            var borrowed = test.Training.SelectMany(w =>
                w.Composition?.GetValueOrDefault(id) ?? []).ToArray();
            if (RatioBand.From(borrowed) is { } history)
            {
                compositionRange = new CompositionRange(current.Value * history.Low,
                    current.Value * history.High, borrowed.Length);
                text += "；构成敏感性沿用上一制度";
                reasons.Add("previous_regime");
            }
        }
        return new(id, Label(id), recent, mix, composition, price, intensity, point, remaining, hours,
            standardOnly, fastOnly, scenarios, basis, text, reasons, compositionRange,
            new Unavailable("no_closed_span", "本模型尚无可定义的正参考比值。"));
    }

    private static string Label(string id)
    {
        var label = id == "(unknown)" ? "模型未归属" : id;
        if (id.StartsWith("gpt-", StringComparison.Ordinal) && id.LastIndexOf('-') > 3 && !id.EndsWith('-'))
        {
            var i = id.LastIndexOf('-');
            label = $"GPT-{id[4..i]} {char.ToUpperInvariant(id[i + 1])}{id[(i + 2)..]}";
        }
        return label;
    }
}
