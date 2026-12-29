using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal sealed partial class QuotaForecastV2Service
{
    private static readonly Unavailable NotProjected = new("capacity_only", "仅列已发生用量和套餐容量。");

    private static QuotaForecastV2 ProjectCapacity(List<QuotaRuler> windows, PricedCall[] calls, ForecastInput input,
        DateTimeOffset now, Options options, string? scope, string scopeKey, bool ambiguous, List<string> issues)
    {
        var tolerance = TimeSpan.FromSeconds(options.ResetToleranceSeconds);
        var raw = windows.LastOrDefault();
        var current = raw is not null && input.Unanchored is null
            ? AccountMeter(raw, scope, scopeKey, now) : raw;
        var hasSeparateObservation = current != raw;
        AddMeterNotes(current, input, now, issues);
        if (current is not null) issues.AddRange(current.ObservationNotes);
        var active = input.Unanchored is null ? current : null;
        var (credits, check) = ReadCredits(input.Balances, active, now, tolerance, ambiguous || hasSeparateObservation,
            scope, includeRunway: false);
        var window = MeterWindow(active, input, now, "observed", credits.State, scope, scopeKey, issues);
        if (input.Unanchored is { } missing) window = window with { Plan = missing.Plan };
        if (active is not null && window.Phase != "reset_pending")
        {
            window = window with { Unsettled = OpenUsage(active) };
            var simultaneous = active.Readings.Where(r => r.At == active.Last.At).Select(r => r.Used).Distinct().ToArray();
            if (simultaneous.Length > 1)
            {
                var detail = $"同刻官方读数冲突：{string.Join("、", simultaneous.Select(v => $"{v:G}%"))}。";
                issues.Add(detail);
                window = window with
                {
                    HasConflict = true, UsedPercent = null, RemainingPercent = null, Phase = "conflict",
                    RemainingPoints = new Unavailable("observations_missing", detail)
                };
            }
        }

        var accountWindow = window;
        if (hasSeparateObservation)
        {
            var echo = raw!.Readings.Last(IsUnverifiedReading);
            var source = echo.Source == "codex_rollout" ? "本地会话" : "应用服务";
            issues.Add("实测点速含同窗的未核账户读数；该读数不参与容量换算。");
            issues.Add($"{source} {echo.At:O} 报告已用 {echo.Used:G}%，账户未核实；" +
                $"容量按已核账户 {current!.Last.At:O} 的读数计算。");
            // Preserve both source clocks without changing the effective
            // observation time or extending the account's freshness.
            var sources = raw.Readings.GroupBy(r => r.Source)
                .Select(g => new SourceAge(g.Key, g.Max(r => r.At))).OrderByDescending(s => s.Source).ToArray();
            window = window with { Freshness = window.Freshness with { Sources = sources } };
        }
        var capacity = CodexCapacityMeter.MeasureWithHistory(active, window, now, windows);
        var display = capacity.Value with { CompletedUsage = CompletedUsage(active, windows) };
        var (account, diagnostics) = Accounting(active, accountWindow, issues, check, options.ResetToleranceSeconds);
        var activity = new QuotaWallActivity(calls, windows, now);
        // Rate observations include every same-window sample, even a later
        // unassigned poll. It must not extend the account's capacity clock.
        var observed = input.Unanchored is null ? raw : null;
        var pace = ObservedPace(activity, observed, window, now);
        var evidence = MeterEvidence(current, window, now);
        if (hasSeparateObservation)
        {
            evidence = evidence with
            {
                Recent = ObservedQuotaSlice.Read(raw!, now, 60),
                Intermittent = ObservedQuotaSlice.Read(raw!, now, 12 * 60)
            };
        }
        var models = QuotaModelProjection.Ledger(calls, active, now, window.Plan, activity.InPlan, NotProjected);
        var sum = active?.Sum ?? default;
        var paired = active?.PairedByModel(null) ?? [];
        var coverage = new Coverage(0, 0);
        var ruler = new ForecastRuler(capacity.Measured, capacity.Basis, capacity.Value.BasisText,
            sum.Points, sum.Units, paired.Sum(p => p.Tokens), paired, active?.Opening ?? 0, active?.Tail ?? 0,
            active?.Exclusions ?? [], active?.External ?? 0, null, "standard_price_bounds", coverage,
            new("L0", "none", null, null, null, null, "meter", "仅依据本窗官方读数。"));
        var history = windows.Select((w, i) => History(w, null, i + 1 < windows.Count
            ? windows[i + 1].First.At : null, tolerance, now)).OrderBy(h => h.ResetsAt).ToArray();
        var horizon = new Horizon(0, 0, null, 0, 0, "not_applicable");
        return new(now, account, window, ruler, history, models, pace,
            new(null, null, 0, 0, coverage, null, horizon, horizon, null), credits, diagnostics)
        {
            Capacity = display,
            Binding = new(window.WindowKey, window.WindowKey is null ? "none" : "latest", NotProjected,
                "unknown", "按当前窗口的最新官方读数，同刻优先主窗。"),
            Quality = new("meter", "codex-capacity-v1", 0, "official", [], coverage, coverage, [], [],
                new("not_applicable", 0, "none", "仅按本窗计量。")) { ScoringClock = "none" },
            Evidence = evidence
        };
    }

    // Descriptive history only: full observed windows, never a forecast input.
    private static CompletedQuotaUsage? CompletedUsage(QuotaRuler? active, IReadOnlyList<QuotaRuler> windows)
    {
        if (active?.Last is not { HasNativeAccountId: true, Account: { } owner, Window: "primary" } selected)
            return null;
        var totals = new List<long>(6);
        for (var i = windows.Count-2; i >= 0 && totals.Count < 6; i--)
        {
            var w = windows[i];
            if (w.Reset == active.Reset || w.First.Used != 0 || w.First.Plan != selected.Plan ||
                w.First.Minutes != selected.Minutes || w.First.Limit != selected.Limit ||
                w.First.Account != owner || !w.First.HasNativeAccountId || w.First.ClockAmbiguous) continue;
            var cap = w.Jumps.FirstOrDefault(j => j.Y == 100);
            if (cap is null || cap.To >= active.First.At || !w.Readings.Any(r =>
                r.At == cap.To && r.Used == 100 && r.HasNativeAccountId && r.Account == owner && !r.ClockAmbiguous)) continue;
            var resets = w.Readings.Where(r => r.Account == owner && r.HasNativeAccountId && !r.ClockAmbiguous)
                .Select(r => r.Reset).ToHashSet();
            var recorded = w.Jumps.Where(j => j.To <= cap.To).SelectMany(j => j.Parts)
                .Where(p => p.Account == owner && p.Reset is { } reset && resets.Contains(reset))
                .Sum(p => p.Tokens);
            if (recorded > 0) totals.Add(recorded);
        }
        if (totals.Count == 0) return null;
        totals.Sort();
        var middle = totals.Count / 2;
        return new(totals.Count, (totals[middle] + (decimal)totals[(totals.Count-1)/2]) / 2);
    }

    private static bool IsUnverifiedReading(ForecastReading r) =>
        r is { Source: "codex_app_server" or "codex_rollout", Account: null, HasNativeAccountId: false };

    // An unassigned session can repeat the verified value just as a poll
    // can. Only set that suffix aside, never grant it ownership or freshness.
    private static QuotaRuler AccountMeter(QuotaRuler raw, string? scope, string scopeKey, DateTimeOffset now)
    {
        if (scope is not { Length: 10 } || scope != scopeKey || !scope.All(char.IsAsciiHexDigitLower) ||
            raw.Reset <= now || !raw.Readings.Any(IsUnverifiedReading)) return raw;
        var native = raw.Readings.Where(r => r.HasNativeAccountId && r.Account == scope).ToArray();
        // It stays whose it was, at its own time, also when it becomes old before the ones that repeat it. If they took its
        // place until they were old too, the time shown would go forward and back again.
        if (native.LastOrDefault() is not { ClockAmbiguous: false } last) return raw;
        bool Separate(ForecastReading r) => IsUnverifiedReading(r) &&
            (r.Source == "codex_app_server" || r.At > last.At);
        if (!raw.Readings.Any(Separate)) return raw;
        var frames = native.Select(r => (r.At, r.Reset, r.Used)).ToHashSet();
        foreach (var row in raw.Readings)
        {
            if (!Separate(row)) continue;
            // A different reset, changed percentage, gap or non-mirrored
            // earlier measurement can carry independent information.
            if (row.ClockAmbiguous) return raw;
            if (frames.Contains((row.At, row.Reset, row.Used))) continue;
            if (row.At <= last.At || row.Break || row.ConfirmedReset ||
                row.Reset != last.Reset || row.Used != last.Used) return raw;
        }
        var retained = raw.Readings.Where(r => !Separate(r)).ToArray();
        if (retained[^1] != last) return raw;
        var meter = new QuotaRuler
        {
            Start = raw.Start, Reset = raw.Reset, ConfirmedAt = raw.ConfirmedAt, Readings = retained
        };
        meter.Calls.AddRange(raw.Calls);
        meter.Integrate(raw.GapTimes);
        return meter;
    }

    private static QuotaWindowEvidence MeterEvidence(QuotaRuler? current, ForecastWindow window, DateTimeOffset now)
    {
        if (current is null) return new();
        var evidence = QuotaWindowEvidence.Build([current], current, current, null, now);
        // Legacy fields used to express a hypothetical 100-point bill. Only
        // report the actual price of the aligned ledger, even on short spans.
        // A same-instant conflict keeps its clock, but is never labeled fresh.
        return evidence with
        {
            Reading = new(current.Last.At, current.Reset, current.Last.At + ReadingLifetime,
                window.Phase == "no_window" ? "unanchored" : window.HasConflict ? "conflict" : window.Freshness.State,
                window.AccountKeySource is null ? null : window.AccountKey, window.AccountKeySource),
            Credits = evidence.Credits * (decimal)evidence.Points / 100,
            ApiUsd = evidence.ApiUsd * (decimal)evidence.Points / 100
        };
    }

    private static CodexUnsettledUsage? OpenUsage(QuotaRuler current)
    {
        if (current.High >= 100) return null;
        var from = current.Jumps.LastOrDefault()?.To ?? current.First.At;
        var open = current.Calls.Where(c => c.Call.ChargeLatest is { } latest
            ? latest > from : c.Call.At > from).ToArray();
        if (open.Length == 0) return null;
        var unpriced = open.Where(c => c.Included is null).Sum(c => c.Call.Tokens);
        return new(open[0].Call.At < from ? open[0].Call.At : from, open[^1].Call.At,
            open.Length, open.Sum(c => c.Call.Tokens),
            unpriced == 0 ? open.Sum(c => c.Included) : null, unpriced);
    }

    private static ForecastPace ObservedPace(QuotaWallActivity activity, QuotaRuler? current,
        ForecastWindow window, DateTimeOffset now)
    {
        WallPace Wall(int hours)
        {
            var (all, plan) = activity.AsOfNow(now, hours);
            return new(plan.Units / hours, all.Tokens / (double)hours, NotProjected, now, "unknown")
            {
                PostLimitTokens = all.Tokens - plan.Tokens
            };
        }
        var trend = current is null ? default : ObservedQuotaSlice.Read(current, now, 24 * 60);
        var official = new OfficialTrend(trend.PointsPerHour, NotProjected, now, "unknown",
            trend.First, trend.Last, trend.CoverageMinutes > 0 ? trend.CoverageMinutes / 60 : null);
        return new(Wall(1), Wall(24), official, window.ResetsAt is { } reset
            ? Math.Max(0, (reset - now).TotalHours) : null, false, null);
    }

    private static CreditBurn ObservedPaidRates(PricedCall[] paid, DateTimeOffset since, DateTimeOffset now)
    {
        CreditPace Rate(int hours)
        {
            var from = now.AddHours(-hours);
            if (from < since) from = since;
            var rows = paid.Where(c => c.Call.At > from).ToArray();
            object rate = rows.Length == 0 ? new Unavailable("idle", "当前时段未记录付费调用。")
                : rows.Any(c => c.Paid is null) ? new Unavailable("unpriced", "付费调用缺档位或费率。")
                : rows.Sum(c => c.Paid!.Value) / (now - from).TotalHours;
            return new(rate, NotProjected, NotProjected);
        }
        return new(Rate(1), Rate(24), "触顶后本机调用按付费价卡核算，实际扣款以余额读数为准。", []);
    }
}
