using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;
using Cell = TokenScope.Core.Analytics.QuotaFallBoundary.Cell;

namespace TokenScope.Core.Analytics;

/// <summary>The current pool determines available units. Historical component
/// counts only determine the per-model exchange rate, never future usage.</summary>
internal static class CodexCapacityMeter
{
    // Keep the two headline rows even before a plan is reported. A quote is
    // a tariff, not proof that an account has access to every listed model.
    internal static IEnumerable<string> Models(DateTimeOffset at, string plan) =>
        new[] { CodexRateLedger.Astra63, "gpt-6.2-sol" }
            .Union(CodexRateLedger.StandardModels(at, plan), StringComparer.OrdinalIgnoreCase);
    internal sealed record Result(CodexCapacity Value, ForecastValue Measured, string Basis);
    // A sum of many calls: whole units, decimals only while it is small, and never a zero for something.
    internal static string Spent(decimal units) => units.ToString(units >= 100 ? "#,0" : units >= 1 ? "0.##" : "0.########",
        System.Globalization.CultureInfo.InvariantCulture);

    // The scale of a finished window, or that it has none.
    internal sealed record ClosedRate(Scale? Scale);
    internal static ClosedRate Rate(QuotaRuler window) => new(ClosedScale(window, out _));

    internal sealed record Scale(decimal Units, decimal Points, decimal LowRate, decimal? HighRate,
        bool Conditional, bool Variable)
    {
        public Estimate Reading => new((double)(Units / Points), (double)LowRate, (double?)HighRate);

        // Whole-token outer envelope. A single quantized step may have no
        // positive lower denominator and therefore no finite upper endpoint.
        public CodexTokenRange Convert(decimal low, decimal high, decimal minPrice, decimal maxPrice) =>
            new(decimal.Floor(1_000_000m * LowRate * low / maxPrice),
                HighRate is { } rate ? decimal.Floor(1_000_000m * rate * high / minPrice) : null);
    }

    internal static Result Measure(QuotaRuler? current, ForecastWindow window, DateTimeOffset now) =>
        MeasureWithHistory(current, window, now, []);

    internal static Result MeasureWithHistory(QuotaRuler? current, ForecastWindow window,
        DateTimeOffset now, IReadOnlyList<QuotaRuler> windows)
    {
        var last = current?.Last;
        var cell = last is null ? null : Cell.From(last);
        var invalid = window.Phase switch
        {
            "no_window" when window.ObservedAt is null => "尚未读到官方额度窗口。",
            "no_window" => "缺少重置时间，无法确认当前窗口。",
            "reset_pending" => "原窗口已重置，等待新窗读数。",
            _ when window.Freshness.State != "fresh" => "末次读数已过期，等待官方刷新。",
            _ when cell is null || last!.ClockAmbiguous || last.Censor == "upper" =>
                "最近读数时间或量化范围未核实。",
            _ when window.HasConflict || current!.Readings.Any(r => r.Used > last.Used) =>
                "同窗读数回落或冲突，等待核实。",
            _ => null
        };
        var exhausted = invalid is null && window.Phase is "exhausted" or "credits";
        var reason = invalid ?? "本窗尚无可核对计价的官方跳变。";
        var currentScale = invalid is null ? ClosedScale(current!, out reason) : null;
        var scale = currentScale;
        var fromHistory = false;
        Scale? combinedPrior = null;
        if (invalid is null && current is not null && (currentScale is null || currentScale.Points < 10))
        {
            var prior = HistoricalScale(current, windows);
            if (prior is not null)
            {
                if (currentScale is null)
                {
                    scale = prior;
                    fromHistory = true;
                }
                else
                {
                    var priorRate = prior.Units / prior.Points;
                    var consistent = priorRate >= currentScale.LowRate
                        && (currentScale.HighRate is null || priorRate <= currentScale.HighRate.Value);
                    if (consistent)
                    {
                        if (currentScale.Points < 5)
                        {
                            // A 1-4% integer jump (especially 0%->1% crossing the 0.5% rounding edge)
                            // has up to +/-50-100% quantization bias; hold the proven prior-round rate until >=5% used.
                            scale = prior;
                            fromHistory = true;
                        }
                        else
                        {
                            combinedPrior = prior;
                            var pooledHigh = currentScale.HighRate is { } ch && prior.HighRate is { } ph
                                ? Math.Min(ch, ph) : currentScale.HighRate ?? prior.HighRate;
                            var pooledLow = Math.Max(currentScale.LowRate, prior.LowRate);
                            scale = new(
                                currentScale.Units + prior.Units,
                                currentScale.Points + prior.Points,
                                pooledHigh is { } h && pooledLow > h ? currentScale.LowRate : pooledLow,
                                pooledHigh is { } h2 && pooledLow > h2 ? currentScale.HighRate : pooledHigh,
                                currentScale.Conditional || prior.Conditional,
                                currentScale.Variable || prior.Variable);
                        }
                    }
                }
            }
        }
        var supported = window.LimitId == "codex" && window.Plan is "pro" or "plus";
        if (invalid is null && !supported) reason = "当前套餐或额度池没有适用的标准档价卡。";
        var basis = scale is null || !supported ? "official_only"
            : fromHistory ? "historical_window" : combinedPrior is not null ? "combined_windows" : "current_window";
        ForecastValue measurement = scale is not null && supported ? scale.Reading :
            new Unavailable(invalid is not null ? "no_official_readings" : supported ? "no_closed_span" : "unpriced", reason);
        var text = reason;
        if (scale is not null && supported)
        {
            // A sample of so many points would read as the points that are left.
            var perPoint = $"额度每降 1 个百分点，约用 {Spent(scale.Units / scale.Points)} 个套餐单位";
            if (fromHistory)
                text = $"这一轮用得还少，先按上一轮取样：{perPoint}。";
            else
            {
                text = combinedPrior is not null
                    ? $"按两轮取样（本轮 {currentScale!.Points:G} 个百分点，上一轮 {combinedPrior.Points:G} 个百分点）：{perPoint}。"
                    : $"按本轮取样：{perPoint}。";
                text += scale.Conditional ? "前提是这段时间的扣费都来自本机这个账户。" : "这段时间的扣费已逐笔核对。";
                text += "读数取整的误差已算进范围；还没结算的用量和付费余额另外列出。";
            }
        }
        if (scale?.Variable == true) text += "各段的比例不一致，范围取各段合起来的上下界。";
        if (exhausted) text += "套餐已用满，剩余为零。";

        var models = Models(now, window.Plan).ToArray();
        var samples = scale is not null && supported && current is not null
            ? HistoricalComponents(current, windows, models) : null;
        CodexCapacityModel Row(string id)
        {
            var quote = CodexRateLedger.Quote(id, now, window.Plan, "standard");
            CodexTokenRange? left = exhausted ? new(0, 0) : null;
            if (!supported || quote.Credits is not { } card || quote.IncludedMultiplier is not > 0)
                return new(id, null, left, "此模型与套餐没有适用的标准档费率。") { HistoryMixReason = "缺少适用的标准档费率" };
            var min = Math.Min(card.InputPerMillion, Math.Min(card.CachedInputPerMillion, card.OutputPerMillion))
                * quote.IncludedMultiplier.Value;
            var max = Math.Max(card.InputPerMillion, Math.Max(card.CachedInputPerMillion, card.OutputPerMillion))
                * quote.IncludedMultiplier.Value;
            if (min <= 0) return new(id, null, left, "标准档单价缺项，无法换算。") { HistoryMixReason = "标准档单价缺项" };
            var tariff = $"标准档每百万 Token 为 {min:G} 至 {max:G} 个套餐单位。";
            if (scale is null || cell is null) return new(id, null, left, tariff) { HistoryMixReason = reason };
            var low = last!.Censor == "lower" ? 0 : 100 - cell.Value.Upper;
            var high = 100 - cell.Value.Lower;
            // Three denominations of one pool, not a predicted request mix.
            CapacityAtPrice At(decimal basePrice)
            {
                var price = basePrice * quote.IncludedMultiplier.Value;
                return new(price, scale.Convert(100, 100, price, price),
                    left ?? scale.Convert(low, high, price, price));
            }
            var prices = new CapacityByPrice(At(card.InputPerMillion), At(card.CachedInputPerMillion), At(card.OutputPerMillion));
            var mix = samples?.GetValueOrDefault(id)?.Convert(prices, scale, cell.Value, exhausted, quote);
            return new(id, scale.Convert(100, 100, min, max), left ?? scale.Convert(low, high, min, max), tariff)
            {
                ByPrice = prices,
                HistoryMix = mix,
                HistoryMixReason = mix is not null ? null : last.Window != "primary"
                    ? "次窗缺少逐笔归池依据" : last.HasNativeAccountId
                    ? "暂无该模型的已核历史构成" : "账户未核实，不能使用历史构成"
            };
        }

        return new(new(models.Select(Row).ToArray(), text), measurement, basis);
    }

    // The most recent completed window with measured calls of this exact model.
    // Never average request ratios: a long response contributes its own token count.
    private sealed class Components(DateTimeOffset from)
    {
        private long _fresh, _cached, _output;
        private long? _writes = 0;
        private int _calls;
        private DateTimeOffset _through;

        public void Add(DebitPart part, DateTimeOffset through)
        {
            _fresh += part.Fresh;
            _cached += part.Cached;
            _writes += part.Writes; // one unusable counter leaves the sum unknown
            _output += part.Output; // reasoning is part of output
            _calls += part.Calls;
            _through = through;
        }

        public HistoricalTokenMix Convert(CapacityByPrice prices, Scale scale, Cell cell, bool exhausted, CodexQuote quote)
        {
            var total = _fresh + _cached + _output;
            var cost = _fresh * prices.Input.UnitsPerMillion + _cached * prices.Cached.UnitsPerMillion +
                _output * prices.Output.UnitsPerMillion;
            var price = cost / total;
            MixTokenEstimate Estimate(decimal points, decimal lower, decimal upper)
            {
                var range = scale.Convert(lower, upper, price, price);
                var value = decimal.Floor(1_000_000m * scale.Units * points / (scale.Points * price));
                return new(value, range.Low, range.High);
            }
            return new(_fresh, _cached, _output, total, _calls, from, _through, price,
                Estimate(100, 100, 100), exhausted ? new(0, 0, 0) :
                    Estimate(100 - cell.Value, cell.Reading.Censor == "lower" ? 0 : 100 - cell.Upper, 100 - cell.Lower))
            {
                StandardApiUsdPerMillion = _writes is { } writes
                    ? quote.ApiEquivalent(_fresh + _cached, _cached, writes, _output) * 1_000_000m / total
                    : null
            };
        }
    }

    private static Dictionary<string, Components> HistoricalComponents(QuotaRuler current,
        IReadOnlyList<QuotaRuler> windows, string[] models)
    {
        var result = new Dictionary<string, Components>(StringComparer.OrdinalIgnoreCase);
        var selected = current.Last;
        if (!selected.HasNativeAccountId || selected.Account is null || selected.Window != "primary") return result;
        var needed = new HashSet<string>(models, StringComparer.OrdinalIgnoreCase);
        for (var i = windows.Count - 2; i >= 0 && needed.Count > 0; i--)
        {
            var previous = windows[i];
            var first = previous.First;
            if (previous.Reset == current.Reset || previous.First.At >= current.First.At ||
                first.Window != selected.Window || first.Minutes != selected.Minutes ||
                first.Plan != selected.Plan || first.Limit != selected.Limit) continue;
            // A changed reset alone can be a correction to a still-open
            // window. A verified cap or explicit reset can end it early.
            if (previous.Reset > current.First.At)
            {
                var resetSeen = current.First is { ConfirmedReset: true, HasNativeAccountId: true, ClockAmbiguous: false }
                    && current.First.Account == selected.Account;
                if (previous.Last.At >= current.First.At || !resetSeen && !previous.Readings.Any(r =>
                    r.HasNativeAccountId && r.Account == selected.Account && !r.ClockAmbiguous && r.Used == 100))
                    continue;
            }
            var resets = previous.Readings.Where(r => r.HasNativeAccountId && r.Account == selected.Account &&
                !r.ClockAmbiguous && r.At < current.First.At).Select(r => r.Reset).ToHashSet();
            if (resets.Count == 0) continue;
            foreach (var jump in previous.Jumps)
            {
                // The crossing to 100% can include overage. No opening or
                // trailing calls, and no calls from the active window.
                if (jump.Y >= 100 || jump.To >= current.First.At) break;
                foreach (var part in jump.Parts)
                {
                    if (part.Account != selected.Account || part.Limit != selected.Limit ||
                        part.Reset is not { } reset || !resets.Contains(reset) ||
                        part.Last >= current.First.At || !needed.Contains(part.Model) || !part.Valid) continue;
                    if (!result.TryGetValue(part.Model, out var sample))
                        result.Add(part.Model, sample = new(jump.From));
                    sample.Add(part, jump.To);
                }
            }
            needed.ExceptWith(result.Keys);
        }
        return result;
    }

    // A measured fragment from a prior week cannot establish continuity of the
    // allowance. Only carry a scale from an observed opening through an observed
    // close. The new percentage still comes exclusively from this window.
    private static Scale? HistoricalScale(QuotaRuler current, IReadOnlyList<QuotaRuler> windows)
    {
        var selected = current.Last;
        if (windows.Count < 2 || selected.Window != "primary" || !selected.HasNativeAccountId ||
            string.IsNullOrWhiteSpace(selected.Account) || selected.ClockAmbiguous) return null;
        bool SameOwner(ForecastReading reading) =>
            reading.HasNativeAccountId && !reading.ClockAmbiguous && reading.Account == selected.Account &&
            reading.Window == selected.Window && reading.Minutes == selected.Minutes &&
            reading.Limit == selected.Limit && reading.Plan == selected.Plan;
        var previous = windows[^2];
        if (previous.Reset >= current.Reset || previous.Last.At >= current.First.At ||
            previous.First.Used != 0 || !SameOwner(previous.First) || !SameOwner(previous.Last)) return null;
        var observedThroughReset = previous.Reset <= current.First.At &&
            previous.Reset - previous.Last.At <= QuotaForecastV2Service.ReadingLifetime;
        if (previous.Last.Used != 100 && !observedThroughReset &&
            !(current.First.ConfirmedReset && SameOwner(current.First))) return null;
        if (previous.Readings.Any(r => r.At == previous.Last.At && r.Used != previous.Last.Used)) return null;
        return (previous.Rate ?? Rate(previous)).Scale is { Variable: false, HighRate: not null } prior ? prior : null;
    }

    // One quantizer has a common offset. Different sources may round
    // independently, so take the outer edges of both cells.
    private static (decimal Low, decimal High) Change(Cell a, Cell b)
    {
        var same = (a.Reading.Family ?? a.Reading.Source) == (b.Reading.Family ?? b.Reading.Source)
            && a.Step == b.Step && a.Reading.Rounding == b.Reading.Rounding;
        var delta = b.Value - a.Value;
        return (Math.Max(0, same ? delta - a.Step : b.Lower - a.Upper),
            same ? delta + a.Step : b.Upper - a.Lower);
    }

    private static Scale? ClosedScale(QuotaRuler current, out string reason)
    {
        reason = "本窗尚无可核对计价的官方跳变。";
        var cut = current.PairedStart(current.Last.At);
        var byTime = current.Readings.ToLookup(r => r.At);
        decimal units = 0, points = 0, min = 0, max = 0;
        decimal minRate = 0, maxRate = decimal.MaxValue;
        decimal spanUnits = 0, commonLow = 0, commonHigh = decimal.MaxValue;
        var conditional = false;
        // Split already assigned each native reading to one account/plan/pool
        // and non-transitive reset cluster. Use the exact reset witnessed in
        // this span, not the cluster's moving mode or a wider time tolerance.
        var resets = current.Readings.Where(r =>
            r.Source == "codex_rollout" && r.HasNativeAccountId && r.Account == current.Last.Account &&
            !r.ClockAmbiguous && !r.ConfirmedReset && r.Window == "primary" &&
            r.Limit == current.Last.Limit && r.Plan == current.Last.Plan && r.Minutes == current.Last.Minutes)
            .ToLookup(r => r.Reset, r => r.At);

        Cell? pollStart = null;
        decimal pollUnits = 0;
        Cell? first = null, last = null;
        void Close()
        {
            pollStart = null;
            pollUnits = 0;
            if (first is not { } a || last is not { } b) return;
            var change = Change(a, b);
            // Close only at a genuine break. Within a run, intermediate
            // rounding errors cancel. Different runs constrain the same rate.
            commonLow = Math.Max(commonLow, spanUnits / change.High);
            if (change.Low > 0) commonHigh = Math.Min(commonHigh, spanUnits / change.Low);
            spanUnits = 0;
            points += b.Value - a.Value;
            min += change.Low;
            max += change.High;
            first = last = null;
        }

        foreach (var jump in current.Jumps)
        {
            // A clipped reading cannot tell us which charges crossed into
            // paid usage. It can still attest exhaustion independently.
            if (jump.From < cut || jump.Y >= 100) continue;
            // A model-dependent residual in the old ledger is not physical
            // evidence of a gap. Check the settled unit amounts themselves.
            if (jump.Reason is not null && !jump.Unexplained)
            {
                Close();
                reason = jump.Reason switch
                {
                    "unknown_tier" => "对应调用缺少速度档，无法核对套餐扣费。",
                    "unpriced_model" => "对应调用缺少适用费率。",
                    "no_local_usage" => "官方读数上涨，但本机没有可配对的调用。",
                    _ => "计量有缺口或扣费跨越读数边界。"
                };
                continue;
            }
            var start = byTime[jump.From].First(r => Math.Floor(r.Used) == jump.FromY);
            var end = byTime[jump.To].First(r => Math.Floor(r.Used) == jump.Y);
            if (byTime[jump.From].Any(r => r.Used != start.Used) || byTime[jump.To].Any(r => r.Used != end.Used) ||
                start.ClockAmbiguous || end.ClockAmbiguous || start.Censor is "lower" or "upper" ||
                end.Censor is "lower" or "upper" || Cell.From(start) is not { } a || Cell.From(end) is not { } b ||
                start.Account != end.Account || end.Account != current.Last.Account ||
                jump.Debits.Any(c => c.Call.Account != end.Account))
            {
                Close();
                reason = "同段账户、读数时界或量化范围无法核实。";
                continue;
            }
            // The cursor excludes crossing brackets. Without a settlement
            // clock, require a native account, reset and matching count event;
            // the result remains explicitly conditional, never a paid balance.
            var settled = jump.Debits.All(c => c.Call.ChargeLatest.HasValue);
            bool SameReset(ForecastCall call) => call.PairedReset == end.Reset ||
                call.PairedReset is { } reset && jump.To < reset && jump.To < end.Reset &&
                resets[reset].Any(at => at >= jump.From && at <= jump.To);
            if (!settled && (!start.HasNativeAccountId || !end.HasNativeAccountId || end.Account is null ||
                end.Window != "primary" || jump.Debits.Any(c => !SameReset(c.Call))))
            {
                Close();
                reason = "官方跳变与本机调用缺少同窗结算或原生配对证据。";
                continue;
            }
            var charge = jump.Debits.Sum(c => (decimal)c.Included!.Value);
            // Polls can be interior observations, not proof that a particular
            // response has settled. Only publish the continuous span once its
            // right endpoint is witnessed. Close() drops any unfinished tail.
            if (!settled && end.Source == "codex_app_server")
            {
                pollStart ??= a;
                pollUnits += charge;
                reason = "已记录官方轮询，等待同窗原生响应确认计量跨度。";
                continue;
            }
            if (!settled && !jump.Debits.Any(c => c.Call.At == end.At - (end.ResponseLag ?? TimeSpan.Zero)))
            {
                Close();
                reason = "缺少与官方跳变对应的响应时刻。";
                continue;
            }
            if (pollStart is { } opening)
            {
                if (!settled && end.Source == "codex_rollout")
                {
                    a = opening;
                    charge += pollUnits;
                    pollStart = null;
                    pollUnits = 0;
                }
                else Close();
            }
            if (settled)
            {
                var change = Change(a, b);
                minRate = Math.Max(minRate, charge / change.High);
                if (change.Low > 0) maxRate = Math.Min(maxRate, charge / change.Low);
            }
            conditional |= !settled;
            first ??= a;
            last = b;
            units += charge;
            spanUnits += charge;
        }
        Close();
        if (minRate > maxRate || max > 0 && units / max > maxRate || min > 0 && units / min < minRate)
        {
            reason = "同窗结算金额与官方跳变不支持同一把标尺。";
            return null;
        }
        if (units <= 0 || points <= 0) return null;
        // Do not force a constant-rate interval onto incompatible conditional
        // measurements. The pooled estimate and its original outer bounds remain.
        var variable = units / points < commonLow || units / points > commonHigh;
        return variable
            ? new(units, points, units / max, min > 0 ? units / min : null, conditional, true)
            : new(units, points, commonLow, commonHigh == decimal.MaxValue ? null : commonHigh, conditional, false);
    }
}
