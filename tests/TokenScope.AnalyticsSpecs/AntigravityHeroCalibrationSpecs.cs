using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

// Regression specs for OverviewHeroEstimates.CalibrateAntigravityWindows (Antigravity hero 5h / weekly capacity and
// Gemini 4 Neon API-reference USD), OverviewHeroEstimates.FitOpenAiPerModelCalibration (OpenAI per-model rounds), the
// AntigravityTranscriptLedger reader and the Google Token Flow built from its per-step native rows.
// All fixtures are synthetic: capacity = Gemini tokens / (net used-percent delta / 100) per reset cycle; an OpenAI
// jump is one whole 1% tick paired with the Astra / Sol spend logged locally between the two ticks; transcripts are
// written under a temporary brain root that is deleted afterwards.
internal static class AntigravityHeroCalibrationSpecs
{
    private const string Gemini = "gemini-4-neon-xhigh", Opus = "claude-opus-5-5";
    private static readonly DateTimeOffset Base = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyList<AgCalibrationSample> None = [];

    // True OpenAI $ per 1% tick (Astra round $2,300, Sol round $950) and the blended API $/1M handed to the fit.
    private const decimal AstraPerPoint = 23.00m, SolPerPoint = 9.50m, AstraUsdPerM = 0.483m, SolUsdPerM = 0.290m;
    // Zero-mean +/-2% tick quantization: the spend logged between two ticks is never exactly one true 1% worth.
    private static readonly decimal[] TickJitter = [0.98m, 1.01m, 1.00m, 0.99m, 1.02m];

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void RequireRange(long? value, double low, double high, string what) =>
        Require(value is { } v && v >= low && v <= high,
            $"{what}: expected [{low:E3}, {high:E3}], got {(value is { } x ? x.ToString("E3") : "null")}.");

    private static string Usd(decimal? value) => value is { } v ? "$" + v.ToString("F2") : "null";

    private static void RequireUsd(decimal? value, decimal low, decimal high, string what) =>
        Require(value is { } v && v >= low && v <= high, $"{what}: expected [${low:F2}, ${high:F2}], got {Usd(value)}.");

    private static void RequireSameUsd(decimal? actual, decimal? expected, string what) =>
        Require(actual is { } a && expected is { } e && Math.Abs(a - e) <= 0.005m * Math.Abs(e),
            $"{what}: expected {Usd(expected)} (+/-0.5%), got {Usd(actual)}.");

    private static OpenAiQuotaJump Jump(decimal astraUsd, decimal solUsd, DateTimeOffset at) =>
        new(1.0, astraUsd * 25m, solUsd * 25m, 0m, at);

    // The original synthetic ticks describe a standard tier with 25 units
    // per API dollar. Real samples use both schedules from their own card.
    private static OpenAiPriceSample StandardMix(decimal usdPerMillion) =>
        new(usdPerMillion * 25m, usdPerMillion, 1_000_000);

    // n whole 1% ticks, 10 min apart: tick k spends astraFrom + astraStep * k on Astra and tops up with Sol to exactly 1%
    // at the true rates (Astra / 23 + Sol / 9.5 = 1), then both scale by the tick-quantization factor. No other models.
    private static IEnumerable<OpenAiQuotaJump> Ticks(int n, decimal astraFrom, decimal astraStep, DateTimeOffset from, int phase = 0)
    {
        for (var k = 0; k < n; k++)
        {
            var astra = astraFrom + astraStep * k;
            var sol = SolPerPoint * (1m - astra / AstraPerPoint);
            var f = TickJitter[(k + phase) % TickJitter.Length];
            yield return Jump(astra * f, sol * f, from.AddMinutes(10 * k));
        }
    }

    public static async Task RunAllAsync()
    {
        SameInstantConflictIsNeverAStepEnd();
        ApiDollarsFollowCompositionWhilePlanUnitsSetTheRound();
        FixedRatiosDoNotInventModelPrices();
        PriceAndTokenSamplesSwitchTogether();
        await CacheNeedsOwnerAsync();
        OpenAiFitStaysWithinOneNativeAccount();
        await BothPagesUseTheSameModelQuoteAsync();
        BounceBacksDoNotCrushWeeklyCapacity();
        PollingLagTurnsAreCapturedByWholeCycle();
        NonGeminiTurnsAreExcluded();
        ExternalUsageCycleIsRejectedAsDownwardOutlier();
        WeeklyResetCarriesForwardThroughFiveHourRatio();
        GoogleGeminiOfficialApiUsdMatchesMix();
        OpenAiPerModelSeparationIsolatesAstraFromSol();
        OpenAiHuberOutlierResistanceAndFallback();
        AntigravityTranscriptLedgerIncrementalAndExact();
        OverviewGoogleNativeLedgerDeduplicatesAndPreservesMinuteWaveform();
        await ClaudeRatesStayPerAccountAsync();
        await ClaudeOpusWindowNeedsItsOwnEvidenceAsync();
        await OpenAiSavedFiguresStayInTheirRoundAsync();
    }

    // One native owner's weekly round: reading k at Base + 10k min, the call of tick k one minute before it.
    private static DateTimeOffset TickAt(int k) => Base.AddMinutes(10 * k);

    private static ForecastReading OwnerReading(string owner, int k, double used, DateTimeOffset reset) =>
        new(TickAt(k), TickAt(k), reset, used, "codex_rollout", owner, HasNativeAccountId: true);

    private static ForecastCall OwnerCall(string owner, int k, string model, string tier, long input, long writes,
        DateTimeOffset reset) =>
        new(TickAt(k).AddMinutes(-1), model, tier, input, 0, 0, 0, input, CacheWrite: writes, Account: owner,
            PairedReset: reset) { HasNativeAccountId = true };

    private static ForecastWindow OwnerWeek(string owner, DateTimeOffset seen, DateTimeOffset reset, double used) =>
        new("primary", 10080, "codex", seen, seen, reset, used, 100 - used, new Estimate(100 - used, 99 - used, 101 - used),
            new("round", ""), "active", new(60, "fresh", []))
            { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = owner, WindowKey = "week-" + owner };

    // Same-instant readings that disagree (t7 reads a flat 40 next to a rise to 42, the 42 twice) leave the meter unknown
    // at t7 whatever order the store returns them in, so t7 must act exactly like a meter gap: no priced step may start
    // or end there. Oracle: the same input without any t7 row and with an explicit gap at t7. Exact duplicates elsewhere
    // (t10 read twice) stay one reading, and the clean steps after the conflict keep counting: Astra costs $16 a point
    // before t7 and $20 after, so the oracle blends both to ~$1,822 (banning everything after a conflict leaves ~$1,600).
    // Today [40, 42, 42] misses the conflict (false +2 jump t6 -> t7, then t7 -> t8 from 42) and [42, 40, 42] restarts
    // a cycle at t7 = 42 (t7 -> t8 priced); only [42, 42, 40] matches the oracle.
    private static void SameInstantConflictIsNeverAStepEnd()
    {
        const string owner = "owner-conflict";
        var reset = Base.AddDays(5);
        var at = TickAt(14).AddMinutes(1);
        var window = OwnerWeek(owner, TickAt(14), reset, used: 49);
        var calls = Enumerable.Range(1, 14).Select(k => OwnerCall(owner, k, CodexRateLedger.Astra63, "standard",
            k <= 7 ? 2_000_000 : 2_500_000, 0, reset)).ToArray();
        ForecastReading[] Clean(int t10Copies) =>
        [
            .. Enumerable.Range(0, 7).Select(k => OwnerReading(owner, k, 34 + k, reset)),
            .. Enumerable.Range(8, 7).SelectMany(k => Enumerable.Repeat(OwnerReading(owner, k, 35 + k, reset),
                k == 10 ? t10Copies : 1))
        ];
        OpenAiPerModelCalibration? Fit(IReadOnlyList<ForecastReading> readings, IReadOnlyList<DateTimeOffset> gaps) =>
            OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new(readings, calls, gaps, []), window, at);
        static string Show(OpenAiPerModelCalibration? f) => f is { } v
            ? $"Astra {Usd(v.Astra63RoundUsd)} @ {v.Astra63UsdPerM}/M, Sol {Usd(v.Sol62RoundUsd)}" : "null";
        static bool Same(decimal? a, decimal? b) =>
            a is { } x ? b is { } y && Math.Abs(x - y) <= 0.000001m * Math.Abs(y) : b is null;

        var oracle = Fit(Clean(1), [TickAt(7)]);
        RequireUsd(oracle?.Astra63RoundUsd, 1800m, 1845m,
            "The gap oracle must keep the clean steps on both sides of t7 (~$1,822; $1,600 would ban all after it)");
        var wrong = new List<string>();
        foreach (var order in new double[][] { [40, 42, 42], [42, 40, 42], [42, 42, 40] })
        {
            var fit = Fit([.. Clean(2), .. order.Select(used => OwnerReading(owner, 7, used, reset))], []);
            if (!(fit is { } f && oracle is { } o && Same(f.Astra63RoundUsd, o.Astra63RoundUsd)
                  && Same(f.Sol62RoundUsd, o.Sol62RoundUsd) && Same(f.OtherRoundUsd, o.OtherRoundUsd)
                  && Same(f.Astra63UsdPerM, o.Astra63UsdPerM) && Same(f.Sol62UsdPerM, o.Sol62UsdPerM)))
                wrong.Add($"t7 [{string.Join(", ", order)}] -> {Show(fit)}");
        }
        Require(wrong.Count == 0, $"A same-instant conflict became a step end or depended on row order " +
            $"(gap oracle {Show(oracle)}): {string.Join("; ", wrong)}.");
    }

    // The meter moves by plan units, so the fit stays in units; API dollars and $/1M come from CodexQuote.ApiEquivalent
    // on each call's own composition and tier (repository card codex-individual-2026-12-11, before the 2027-03-01
    // ultrafast change). Every tick moves the meter one point: ticks 1-10 spend Astra 2M standard input (400 units),
    // ticks 11-20 Sol 1M ultrafast input (300 units, included x6, API x3). Round A writes all Astra input to cache and
    // sends Sol fresh: $20 / $6 a tick, so $10 / $6 per 1M and $2,000 / $600 a round, where units x $0.04 says $8 / $12
    // per 1M and $1,600 / $1,200. Round B alternates each model between the two compositions: identical units and tokens
    // every tick, so the same 200M / 100M round tokens on the page, at $9 / $6.75 per 1M ($1,800 / $675). Fitting API
    // dollars instead of units would tilt B by ~1.2%; units for the round with API for $/1M would move the tokens.
    private static void ApiDollarsFollowCompositionWhilePlanUnitsSetTheRound()
    {
        const string owner = "owner-api", sol = "gpt-6.2-sol";
        var reset = Base.AddDays(5);
        var at = TickAt(20).AddMinutes(1);
        var window = OwnerWeek(owner, TickAt(20), reset, used: 30);
        var readings = Enumerable.Range(0, 21).Select(k => OwnerReading(owner, k, 10 + k, reset)).ToArray();
        ForecastCall[] Round(Func<int, bool> writes) => [.. Enumerable.Range(1, 20).Select(k => k <= 10
            ? OwnerCall(owner, k, CodexRateLedger.Astra63, "standard", 2_000_000, writes(k) ? 2_000_000 : 0, reset)
            : OwnerCall(owner, k, sol, "ultrafast", 1_000_000, writes(k) ? 1_000_000 : 0, reset))];
        var pure = Round(k => k <= 10);
        var mixed = Round(k => k % 2 == 1);
        static CodexQuote Card(ForecastCall c) => CodexRateLedger.Quote(c.Model, c.At, "pro", c.Tier);
        static decimal Api(ForecastCall c) => Card(c).ApiEquivalent(c.Input, c.Cached, c.CacheWrite, c.Output) ?? -1m;
        static decimal Units(ForecastCall c) => Card(c).Included(c.Input, c.Cached, c.Output) ?? -1m;
        // Independent answer: one call per one-point tick, so a whole round is 100 ticks of that model.
        static (decimal PerM, decimal RoundUsd, decimal RoundTokens) Expect(ForecastCall[] calls, string model)
        {
            var own = calls.Where(c => c.Model == model).ToArray();
            decimal api = own.Sum(c => Api(c)), tokens = own.Sum(c => (decimal)c.Tokens);
            return (api / tokens * 1_000_000m, api / own.Length * 100m, tokens / own.Length * 100m);
        }
        Require(Expect(pure, CodexRateLedger.Astra63).PerM == 10m && Expect(pure, sol).PerM == 6m
            && Units(pure[0]) * 0.04m / 2m == 8m && Units(pure[^1]) * 0.04m / 1m == 12m
            && pure.Zip(mixed).All(p => Units(p.First) > 0m && Units(p.First) == Units(p.Second)
                && p.First.Tokens == p.Second.Tokens)
            && pure.Zip(mixed).Any(p => Api(p.First) != Api(p.Second)),
            "Fixture no longer separates the card routes: API $10 / $6 per 1M vs units x $0.04 $8 / $12, same units in A and B.");

        var raw = new CodexCapacity([new(CodexRateLedger.Astra63, null, null, "price"), new(sol, null, null, "price")], "base");
        var wrong = new List<string>();
        var shownTokens = new Dictionary<string, long?>();
        foreach (var (name, calls) in new[] { ("A", pure), ("B", mixed) })
        {
            var fit = OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new(readings, calls, [], []), window, at);
            var page = fit is { } f ? OverviewHeroEstimates.WithModelEstimates(raw, window, f, at) : raw;
            foreach (var model in new[] { CodexRateLedger.Astra63, sol })
            {
                var want = Expect(calls, model);
                var astra = model == CodexRateLedger.Astra63;
                var perM = astra ? fit?.Astra63UsdPerM : fit?.Sol62UsdPerM;
                var round = astra ? fit?.Astra63RoundUsd : fit?.Sol62RoundUsd;
                var shown = page.Models.Single(m => m.ModelId == model).Metered;
                static bool Near(decimal? got, decimal expected) =>
                    got is { } g && Math.Abs(g - expected) <= 0.001m * expected;
                if (!(Near(perM, want.PerM) && Near(round, want.RoundUsd) && Near(shown?.FullTokens, want.RoundTokens)
                      && Near(shown?.RemainingTokens, want.RoundTokens * 0.7m)))
                    wrong.Add($"{name} {model}: ${perM}/M want ${want.PerM:0.###}; round {Usd(round)} want " +
                        $"{Usd(want.RoundUsd)}; page tokens {shown?.FullTokens}/{shown?.RemainingTokens} want " +
                        $"{want.RoundTokens:0}/{want.RoundTokens * 0.7m:0}");
                if (name == "A") shownTokens[model] = shown?.FullTokens;
                else if (!(shownTokens[model] is { } a && shown?.FullTokens is { } b && Math.Abs(a - b) <= a / 1_000_000))
                    wrong.Add($"{model}: same plan units, page tokens A {shownTokens[model]} vs B {shown?.FullTokens}");
            }
        }
        Require(wrong.Count == 0, $"OpenAI API dollars or page tokens left the plan-unit fit: {string.Join("; ", wrong)}.");
    }

    private static void PriceAndTokenSamplesSwitchTogether()
    {
        const string owner = "mix-cutover";
        var reset = Base.AddDays(5);
        var window = OwnerWeek(owner, TickAt(20), reset, 30);
        var reads = Enumerable.Range(0, 21).Select(i => OwnerReading(owner, i, i + 10, reset)).ToArray();
        var calls = Enumerable.Range(0, 200).Select(i =>
            OwnerCall(owner, 1 + i / 10, CodexRateLedger.Astra63, "standard", 100_000, 0, reset) with
                { At = TickAt(1 + i / 10).AddSeconds(-1 - i % 10) }).ToArray();
        var old = OwnerCall(owner, -300, CodexRateLedger.Astra63, "standard", 19_900_000, 19_900_000, reset.AddDays(-7));
        var beforeCard = old with { At = TickAt(-800).AddMinutes(-1) };
        Require(old.At < old.PairedReset && CodexRateLedger.Quote(old.Model, old.At, "pro", old.Tier).Api is not null
            && CodexRateLedger.Quote(beforeCard.Model, beforeCard.At, "pro", beforeCard.Tier).Api is null,
            "The prior sample must be in its own window and the replayable price period.");
        OpenAiPerModelCalibration? Fit(int n) => OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(
            new ForecastInput(reads, [beforeCard, old, .. calls.Take(n)], [], []), window, TickAt(20).AddMinutes(1));
        // The historical calls land outside the fitted intervals, regardless
        // of whether this round has reached the former 200-call cutoff.
        Require(Fit(199)?.Astra63UsdPerM == 8m &&
            Fit(200) is { Astra63UsdPerM: 8m, Astra63RoundUsd: > 799.99m and < 800.01m },
            "The model rate combined API spend, units and tokens from different periods.");
    }

    private static void FixedRatiosDoNotInventModelPrices()
    {
        // Every observation of Sol includes the same proportional amount
        // of another model. Only Astra has independent evidence here.
        OpenAiQuotaJump[] jumps = [.. Enumerable.Range(0, 10).Select(i =>
            new OpenAiQuotaJump(1, i < 5 ? 400m : 0m, i < 5 ? 0m : 200m, i < 5 ? 0m : 150m, TickAt(i)))];
        var fitted = OverviewHeroEstimates.FitOpenAiPerModelCalibration(jumps, jumps,
            StandardMix(8m), StandardMix(2m), StandardMix(1m));
        Require(fitted.Astra63RoundUsd is > 1599.99m and < 1600.01m &&
            fitted.Sol62RoundUsd is null && fitted.OtherRoundUsd is null,
            "Proportional columns produced individual model prices or removed an independently measured model.");
        var pair = jumps.Select(j => j with { Astra63Units = 200m, Sol62Units = 50m, OtherUnits = 0m }).ToArray();
        var ambiguous = OverviewHeroEstimates.FitOpenAiPerModelCalibration(pair, pair, StandardMix(8m), StandardMix(2m));
        Require(ambiguous.Astra63RoundUsd is null && ambiguous.Sol62RoundUsd is null,
            "Two models that always moved together were priced as if independently observed.");
    }

    private static void OpenAiFitStaysWithinOneNativeAccount()
    {
        var at = Base.AddHours(3);
        var reset = at.AddDays(4);
        var window = new ForecastWindow("primary", 10080, "codex", at, at, reset, 16, 84,
            new Estimate(84, 83, 85), new("round", ""), "active", new(0, "fresh", []))
            { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = "same-plan-A" };
        var ticks = Enumerable.Range(0, 17).Select(i => new ForecastReading(Base.AddMinutes(i * 10),
            Base.AddMinutes(i * 10), reset, i, "codex_rollout", window.AccountKey,
            HasNativeAccountId: true)).ToArray();
        var paid = ticks.Skip(1).Select(r => new ForecastCall(r.At.AddMinutes(-1),
            "gpt-6.3-astra", "standard", 2_000_000, 0, 0, 0, 2_000_000,
            Account: window.AccountKey, PairedReset: reset) { HasNativeAccountId = true }).ToArray();
        OpenAiPerModelCalibration? Fit(ForecastInput input, ForecastWindow? selected = null) =>
            OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(input, selected ?? window, at);
        var clean = new ForecastInput(ticks, paid, [], []);
        var first = Fit(clean);
        Require(first?.Astra63RoundUsd is > 0m && first?.Sol62RoundUsd is null, "No same-owner fit.");
        var other = "same-plan-B";
        var noisy = clean with
        {
            Readings = [.. ticks, .. ticks.Select(r => r with { Account = other, Used = r.Used * 3 }),
                .. ticks.Select(r => r with { HasNativeAccountId = false, Used = r.Used * 5 })],
            Calls = [.. paid.Reverse(), .. paid.Select(c => c with { Account = other, Model = "gpt-6.2-sol" }),
                .. paid.Select(c => c with { AvailableAt = at.AddSeconds(1), Model = "gpt-6.2-sol" }),
                .. paid.Select(c => c with { At = at.AddSeconds(1), Model = "gpt-6.2-sol" })]
        };
        Require(Fit(noisy) == first, "Other users or future events changed this account's model costs.");
        Require(Fit(clean, window with { AccountKeySource = null }) is null
            && Fit(clean, window with { AccountKey = other }) is null
            && Fit(clean, window with { HasConflict = true }) is null, "Account proof was optional.");
        foreach (var invalid in new[] { paid[0] with { HasNativeAccountId = false },
            paid[0] with { Account = null }, paid[0] with { PairedReset = null },
            paid[0] with { PairedReset = reset.AddDays(-7) } })
        {
            var mixed = clean with { Calls = [.. paid, .. paid.Select(c => invalid with { At = c.At })] };
            Require(Fit(mixed)?.Astra63RoundUsd is null, "An unproved call affected a model fit.");
        }
        Require(Fit(clean with { Gaps = paid.Select(c => c.At).ToArray() })?.Astra63RoundUsd is null,
            "An interval crossing a meter gap was priced.");
    }

    private static async Task BothPagesUseTheSameModelQuoteAsync()
    {
        var reset = Base.AddDays(3);
        var fresh = Base.AddSeconds(-1);
        var win = new ForecastWindow("primary", 10080, "codex", fresh, fresh, reset, 56, 44,
            new Estimate(44, 43, 45), new("round", ""), "active", new(1, "fresh", []))
            { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = "owner-A", WindowKey = "week-a" };
        var fit = new OpenAiPerModelCalibration(2251.0794m, 959.497m, null, 0.53356m, 0.302984m);
        var lead = new QuotaWindowStatus("primary", 56, 10080, reset, "pro", QuotaSources.CodexLocalJsonl,
            fresh, fresh, false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = win.AccountKey };
        var raw = new CodexCapacity([new("gpt-6.3-astra", null, null, "price"),
            new("gpt-6.2-sol", null, null, "price"), new("other", null, null, "price")], "base");
        foreach (var pct in new[] { 44.0, 0.0, 99.4 })
        {
            var live = win with { UsedPercent = 100 - pct, RemainingPercent = pct };
            var priced = OverviewHeroEstimates.WithModelEstimates(raw, live, fit, Base);
            var hero = await OverviewHeroEstimates.BuildAsync(Base, null, live, priced, lead with { UsedPercent = 100 - pct },
                null, null, null, null, null, new SnapshotRevisionTracker("prices"), OverviewT3.Missing,
                default, openAiFit: fit);
            Require(hero.Openai.Models.Length == 2 && priced.Models.Count(m => m.Metered is not null) == 2,
                "An unsupported model borrowed a price or a supported one was dropped.");
            foreach (var item in hero.Openai.Models)
            {
                var detail = priced.Models.Single(m => m.ModelId == item.ModelId).Metered;
                Require(detail is not null && detail.RemainingTokens == item.LeftTokens
                    && detail.FullTokens == item.RoundTokens && detail.RemainingPercent == item.RemainingPercent
                    && detail.ApiRefRoundUsd == item.ApiRefRoundUsd && detail.UsdPerMillion == item.UsdPerMillion,
                    "The same official reading returned two different model estimates.");
            }
        }
        foreach (var invalid in new[] { win with { AccountKeySource = null }, win with { HasConflict = true },
            win with { ObservedAt = Base.AddMinutes(-15) }, win with { ResetsAt = Base },
            win with { WindowName = "secondary" } })
            Require(ReferenceEquals(raw, OverviewHeroEstimates.WithModelEstimates(raw, invalid, fit, Base)),
                "A stale, conflicting or unrelated capacity was repriced.");
    }

    private static async Task CacheNeedsOwnerAsync()
    {
        var weekly = new ClaudeSchemeBPool("w", "weekly_all", null, "native", Base.AddSeconds(-3),
            Base.AddDays(1), 93, 100, 7, "active", []);
        var shortPool = weekly with { Scope = "five_hour", PoolKey = "s", RemainingPercent = 0, UsedPercent = 100 };
        Require(OverviewHeroEstimates.SelectClaudeWindow([weekly, shortPool], Base)?.RemainingPercent == 0,
            "A real exhausted five-hour window was lost.");
        foreach (var old in new[] { shortPool with { ResetAt = Base }, shortPool with { ObservedAt = Base.AddMinutes(-15) },
            shortPool with { ObservedAt = Base.AddHours(1) }, shortPool with { State = "conflict" },
            shortPool with { State = "inactive" },shortPool with { ResetAt = null } })
        {
            Require(OverviewHeroEstimates.SelectClaudeWindow([old, weekly], Base) == weekly,
                "An unavailable five-hour reading displaced the active weekly pool.");
            Require(OverviewHeroEstimates.SelectClaudeWindow([old], Base) is null,
                "An expired session was treated as a new 100% session.");
        }
        Require(OverviewHeroEstimates.SelectClaudeWindow([shortPool, shortPool with { PoolKey = "other" }], Base) is null,
            "Two competing pools cannot supply a single calibrated reading.");
        var idle = shortPool with { Source = ClaudeQuotaSources.ClaudeConfigCache,
            ResetAt = null, UsedPercent = 0, RemainingPercent = 100 };
        var exhausted = weekly with { RemainingPercent = 0, UsedPercent = 100 };
        var dated = exhausted with { State = "stale", RemainingPercent = null, ObservedAt = Base.AddHours(-2) };
        Require(OverviewHeroEstimates.SelectClaudeWindow([idle, exhausted], Base) == exhausted
            && OverviewHeroEstimates.SelectClaudeWindow([idle, dated], Base) is null
            && OverviewHeroEstimates.SelectClaudeWindow([idle, weekly with { State = "inactive" }], Base) == idle
            && OverviewHeroEstimates.SelectClaudeWindow([idle with { ObservedAt = Base.AddMinutes(-15) }], Base) is null
            && OverviewHeroEstimates.SelectClaudeWindow([idle, idle], Base) is null,
            "An idle pool hid a weekly limit, ambiguity or expiry.");
        var disk = new HeroLastObservation(Base.AddHours(-14), 0);
        var last = OverviewHeroEstimates.LatestClaudeObservation([dated,
            dated with { State = "conflict", ObservedAt = Base },
            dated with { Scope = "weekly_scoped", ObservedAt = Base, UsedPercent = 94.5 },
            dated with { ObservedAt = Base.AddMinutes(1) }], Base, disk);
        Require(last == new HeroLastObservation(dated.ObservedAt, 0, "weekly_all", dated.ResetAt)
            && OverviewHeroEstimates.LatestClaudeObservation([dated], Base, null) == last
            && OverviewHeroEstimates.LatestClaudeObservation([dated with { State = "inactive" }], Base, disk) == disk,
            "A dated account reading was replaced with an older disk clock, a future observation or another pool.");
        var resetPassed = shortPool with { ObservedAt = Base.AddHours(-4), ResetAt = Base.AddHours(-2),
            State = "reset_pending", UsedPercent = 40, RemainingPercent = null };
        Require(OverviewHeroEstimates.LatestClaudeObservation([resetPassed], Base, disk)
                == new HeroLastObservation(resetPassed.ObservedAt, 60, "five_hour", resetPassed.ResetAt),
            "A passed reset restored an older disk quote instead of the latest actual reading.");
        var expiredWeekly = dated with { UsedPercent = 60, ObservedAt = Base.AddMinutes(-16) };
        var expiredSession = expiredWeekly with { Scope = "five_hour", UsedPercent = 20, ResetAt = Base.AddHours(1) };
        foreach (var pair in new[] { new[] { expiredSession, expiredWeekly }, new[] { expiredWeekly, expiredSession } })
        {
            var known = new HeroLastObservation(expiredSession.ObservedAt, 80);
            Require(OverviewHeroEstimates.LatestClaudeObservation(pair, Base, known)?.RemainingPercent == 80
                && OverviewHeroEstimates.LatestClaudeObservation(pair, Base, null) is { RemainingPercent: 80, WindowScope: "five_hour" },
                "Unchanged readings switched from the five-hour window to a smaller weekly percentage at expiry.");
        }
        Require(OverviewHeroEstimates.LatestClaudeObservation(
            [expiredSession, expiredWeekly with { UsedPercent = 100 }], Base, disk)?.RemainingPercent == 0,
            "Expiry hid the exhausted shared week.");
        Require(OverviewHeroEstimates.LatestClaudeObservation(
            [expiredSession, expiredWeekly with { ObservedAt = Base.AddMinutes(-15) }], Base, disk)?.RemainingPercent == 40,
            "A historical window preference displaced a genuinely newer reading.");
        var staleIdle = idle with { ObservedAt = Base.AddMinutes(-16), RemainingPercent = null, State = "stale" };
        Require(OverviewHeroEstimates.LatestClaudeObservation([staleIdle, dated], Base, disk)
                == new HeroLastObservation(dated.ObservedAt, 0, "weekly_all", dated.ResetAt)
            && OverviewHeroEstimates.LatestClaudeObservation([staleIdle, weekly with { State = "conflict" }], Base, null) is null,
            "An idle five-hour pool displaced the weekly cap after its own expiry.");
        Require(OverviewHeroEstimates.SelectClaudeWindow(
            [shortPool with { UsedPercent = 40, RemainingPercent = 60 }, exhausted], Base) == exhausted,
            "An exhausted shared week was hidden behind a running session.");
        var oldModel = new HeroModelQuote(Opus, "Opus 5.5", "5 小时", 20, Base.AddHours(1), 999, 1000, 8, 20, 100);
        Require(OverviewHeroEstimates.SameClaudeReset(Base, Base.AddMilliseconds(950))
            && !OverviewHeroEstimates.SameClaudeReset(Base, Base.AddHours(5))
            && !OverviewHeroEstimates.SameClaudeReset(null, null), "Mixed timestamp precision mistook a reset.");
        var saved = new HeroAnthropicAccount("personal", "five_hour", "5 小时", 20, Base, Base.AddHours(1),
            20, 100, [oldModel]);
        Require(OverviewHeroEstimates.SavedRound(saved, "claude-opus-5-6") is null
            && OverviewHeroEstimates.SavedRound(saved, Opus) == 100, "The 5.5 disk quote was reused for 5.6.");
        var root = Directory.CreateTempSubdirectory("hero-scope-");
        try
        {
            var fresh = Base.AddSeconds(-5);
            var reset = Base.AddHours(2);
            var oldQuote = new HeroModelQuote("gpt-6.3-astra", "Astra", "7 天主窗", 36, reset,
                36_000_000, 100_000_000, 10, 360, 1000);
            var old = new HeroOpenAiColumn("7 天主窗", 36, fresh, reset, "calibrated", 360, 1000, [oldQuote]);
            var account = new HeroAnthropicAccount("personal", "five_hour", "5 小时", 46, fresh, reset, 460, 1000, []);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "hero-calibration-cache.json"),
                System.Text.Json.JsonSerializer.Serialize(new { OpenAi = old,
                    AnthropicBySlot = new Dictionary<string, HeroAnthropicAccount> { ["personal"] = account } }));
            Task<HeroEstimatesResponse> Read(QuotaWindowStatus? lead) => OverviewHeroEstimates.BuildAsync(
                Base, null, null, null, lead, root.FullName, null, null, null, null, new SnapshotRevisionTracker("cache"),
                OverviewT3.Missing, default);
            var empty = await Read(null);
            Require(empty.Anthropic.Accounts.Length == 0 && empty.Openai.RemainingPercent is null,
                "An old cache without a verified live identity supplied a current balance.");
            var lead = new QuotaWindowStatus("primary", 100, 10080, reset, "pro", QuotaSources.CodexLocalJsonl,
                fresh, fresh, false, false, false, ProvenanceGrade.LocalExact) { AccountKey = "new-account" };
            var next = (await Read(lead)).Openai;
            Require((await Read(lead with { AccountKey = null, IsLastGood = true })).Openai.LastObservation is null,
                "An anonymous last-good reading appeared under the new account.");
            Require((await Read(lead with { IsStale = true })).Openai.LastObservation is null,
                "The last reading lacked evidence that this account is still selected.");
            Require((await Read(lead with { AccountKey = null, VerifiedPeer = ("new-account", fresh.AddSeconds(-2)),
                IsStale = true })).Openai.LastObservation is null, "A peer cannot identify an anonymous historical reading.");
            Require(next.RemainingPercent == 0 && !next.Models.Any(q => q.RoundTokens == oldQuote.RoundTokens),
                "A new account borrowed a previous model price or lost an explicit zero.");
            Require((await Read(lead with { WindowName = "secondary" })).Openai.WindowLabel == "次窗",
                "Duration silently converted the secondary window to a primary one.");
            foreach (var invalid in new[] { lead with { HasConflict = true }, lead with { IsLastGood = true },
                lead with { ObservedAt = Base.AddSeconds(1) }, lead with { ResetsAt = Base.AddSeconds(-1) } })
                Require((await Read(invalid)).Openai.RemainingPercent is null, "Unverified window was presented as current.");
        }
        finally { root.Delete(recursive: true); }
    }

    // Saved OpenAI figures belong to the round whose reset they were read under. The cache scope names only the owner,
    // plan and window, so after a weekly reset a cold or lagging page shows the live percentage without the previous
    // round's model rounds until the forecast's own fit (which admits closed earlier rounds itself) prices the new one.
    // Inside one round the saved figures still serve a cold glance, second-level reset jitter neither splits the round
    // nor rewrites the file, and an exhausted round keeps its explicit zero. All directories are temporary.
    private static async Task OpenAiSavedFiguresStayInTheirRoundAsync()
    {
        const string owner = "owner-round", cacheFile = "hero-calibration-cache.json";
        var reset1 = Base.AddDays(3);
        var seen1 = Base.AddSeconds(-5);
        var fit = new OpenAiPerModelCalibration(2300m, 950m, null, 0.5m, 0.3m);
        decimal?[] both = [2300m, 950m], astraAlone = [2300m];
        ForecastWindow Window(DateTimeOffset seen, DateTimeOffset reset) =>
            new("primary", 10080, "codex", seen, seen, reset, 56, 44, new Estimate(44, 43, 45), new("round", ""),
                "active", new(5, "fresh", []))
            {
                AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = owner,
                WindowKey = "week-" + reset.ToUnixTimeSeconds()
            };
        QuotaWindowStatus Lead(DateTimeOffset seen, DateTimeOffset reset, double used = 56, string? account = owner) =>
            new("primary", used, 10080, reset, "pro", QuotaSources.CodexAppServerV2, seen, seen, false, false, false,
                ProvenanceGrade.OfficialLive) { AccountKey = account };
        Task<HeroEstimatesResponse> Read(string dataDir, DateTimeOffset at, QuotaWindowStatus lead,
            ForecastWindow? seed = null, OpenAiPerModelCalibration? seedFit = null) =>
            OverviewHeroEstimates.BuildAsync(at, null, seed, null, lead, dataDir, null, null, null, null,
                new SnapshotRevisionTracker("round"), OverviewT3.Missing, default, openAiFit: seedFit);
        static decimal?[] Rounds(HeroOpenAiColumn column) => column.Models.Select(m => m.ApiRefRoundUsd).ToArray();
        static string Show(HeroOpenAiColumn column) =>
            $"{column.Basis} {column.RemainingPercent}% [{string.Join(", ", column.Models.Select(m => m.ModelId + " $" + m.ApiRefRoundUsd))}]";

        var made = new List<string>();
        string Fresh()
        {
            var created = Directory.CreateTempSubdirectory("hero-round-").FullName;
            made.Add(created);
            return created;
        }
        // A restart: the saved file only, none of this process's memory.
        string Restart(string from)
        {
            var copy = Fresh();
            File.Copy(Path.Combine(from, cacheFile), Path.Combine(copy, cacheFile));
            return copy;
        }
        async Task<string> ProvenRound()
        {
            var proved = Fresh();
            var first = (await Read(proved, Base, Lead(seen1, reset1), Window(seen1, reset1), fit)).Openai;
            Require(first.Basis == "calibrated" && first.RemainingPercent == 44 && Rounds(first).SequenceEqual(both)
                && File.Exists(Path.Combine(proved, cacheFile)),
                $"A verified round did not price and save both models from its own fit: {Show(first)}.");
            return proved;
        }
        try
        {
            // A fresh ledger can invalidate an earlier fit. A mathematical
            // ambiguity must not look like a cold start with no ledger yet.
            var mixedRoot = await ProvenRound();
            var pair = Enumerable.Range(0, 12).Select(i =>
                new OpenAiQuotaJump(1, 200m, 50m, 0m, TickAt(i))).ToArray();
            var ambiguous = OverviewHeroEstimates.FitOpenAiPerModelCalibration(pair, pair,
                StandardMix(8m), StandardMix(2m));
            var nextSeen = Base.AddMinutes(1);
            var withdrawn = (await Read(mixedRoot, nextSeen, Lead(nextSeen, reset1),
                Window(nextSeen, reset1), ambiguous)).Openai;
            Require(withdrawn.RemainingPercent == 44 && withdrawn.Models.Length == 0
                && withdrawn.ApiRefRoundUsd is null, $"An unidentifiable pair borrowed old prices: {Show(withdrawn)}.");
            var reopened = (await Read(Restart(mixedRoot), nextSeen, Lead(nextSeen, reset1))).Openai;
            Require(reopened.RemainingPercent == 44 && reopened.Models.Length == 0,
                "A restart restored an unidentifiable price.");
            var recovered = (await Read(mixedRoot, nextSeen, Lead(nextSeen, reset1), Window(nextSeen, reset1), fit)).Openai;
            Require(Rounds(recovered).SequenceEqual(both), "Independent evidence did not restore prices.");

            // 1. Same round: a cold glance, in memory and after a restart, keeps the saved figures through
            //    second-level reset jitter; an exhausted round keeps its explicit zero; nothing is rewritten.
            var root = await ProvenRound();
            var saved = await File.ReadAllTextAsync(Path.Combine(root, cacheFile));
            var glanceAt = Base.AddMinutes(2);
            foreach (var source in new[] { root, Restart(root) })
            {
                var glance = (await Read(source, glanceAt, Lead(glanceAt.AddSeconds(-3), reset1.AddSeconds(2)))).Openai;
                Require(glance.Basis == "calibrated" && Rounds(glance).SequenceEqual(both),
                    $"A cold glance inside the same round lost its saved model rounds: {Show(glance)}.");
                var exhausted = (await Read(source, glanceAt,
                    Lead(glanceAt.AddSeconds(-3), reset1.AddSeconds(-1), used: 100))).Openai;
                Require(exhausted.RemainingPercent == 0 && exhausted.Models.Length == 2
                    && exhausted.Models.All(m => m.LeftTokens == 0 && m.RoundTokens > 0 && m.ApiRefLeftUsd == 0m),
                    $"An exhausted round lost its explicit zero or its saved round: {Show(exhausted)}.");
            }
            await Read(root, glanceAt, Lead(glanceAt.AddSeconds(-3), reset1.AddSeconds(2)),
                Window(glanceAt.AddSeconds(-3), reset1.AddSeconds(2)), fit);
            Require(await File.ReadAllTextAsync(Path.Combine(root, cacheFile)) == saved,
                "Second-level reset jitter inside one round rewrote the saved figures.");

            // 2. Reset: the same verified owner, plan, window and percentage, but nothing proves the new round. A cold
            //    page and a page whose forecast still describes the old round show the live percentage (or a real
            //    zero) alone, never the previous round's model rounds.
            var at2 = reset1.AddHours(1);
            var reset2 = reset1.AddDays(7);
            foreach (var used in new[] { 56.0, 100.0 })
            {
                foreach (var (source, seed, seedFit) in new (string, ForecastWindow?, OpenAiPerModelCalibration?)[]
                    { (root, null, null), (Restart(root), Window(seen1, reset1), fit) })
                {
                    var next = (await Read(source, at2, Lead(at2.AddSeconds(-5), reset2, used), seed, seedFit)).Openai;
                    Require(next.RemainingPercent == 100 - used && next.ResetsAt == reset2 && next.Models.Length == 0
                        && next.ApiRefRoundUsd is null && next.ApiRefLeftUsd is null && next.Basis == "unavailable",
                        $"After a reset the previous round's saved model rounds were reported as current " +
                        $"({(seed is null ? "cold" : "old-round forecast")}): {Show(next)}.");
                }
            }

            // 3. The forecast reaches the new round but proves only Astra. Sol stays unpriced instead of borrowing
            //    the previous round, and the file then holds what the new round proved, nothing more.
            var seen2 = at2.AddSeconds(-5);
            var later2 = at2.AddMinutes(3);
            var proven2 = (await Read(root, at2, Lead(seen2, reset2), Window(seen2, reset2),
                fit with { Sol62RoundUsd = null, Sol62UsdPerM = null })).Openai;
            Require(proven2.Basis == "calibrated" && Rounds(proven2).SequenceEqual(astraAlone),
                $"A model without proof in the new round borrowed the previous round's saved figure: {Show(proven2)}.");
            var cold2 = (await Read(Restart(root), later2, Lead(later2.AddSeconds(-4), reset2.AddSeconds(1)))).Openai;
            Require(Rounds(cold2).SequenceEqual(astraAlone),
                $"A restart inside the new round did not keep exactly what that round proved: {Show(cold2)}.");

            // 4. A new round whose proven figures equal the old ones still records its reset, so a restart inside
            //    the new round keeps them instead of mistaking them for the previous round's.
            var same = await ProvenRound();
            var proven3 = (await Read(same, at2, Lead(seen2, reset2), Window(seen2, reset2), fit)).Openai;
            var cold3 = (await Read(Restart(same), later2, Lead(later2.AddSeconds(-4), reset2.AddSeconds(1)))).Openai;
            Require(Rounds(proven3).SequenceEqual(both) && Rounds(cold3).SequenceEqual(both),
                $"A new round with unchanged figures kept the old reset on file: {Show(proven3)} then {Show(cold3)}.");

            // 5. Another owner, an anonymous reading without a corroborating peer and saved evidence dated after now
            //    never lend the saved figures; an expired reading stays a dated observation without a balance.
            var guard = await ProvenRound();
            foreach (var (at, lead, what) in new[]
            {
                (glanceAt, Lead(glanceAt.AddSeconds(-3), reset1, account: "owner-other"), "another owner"),
                (glanceAt, Lead(glanceAt.AddSeconds(-3), reset1, account: null), "an anonymous reading"),
                (Base.AddMinutes(-1), Lead(Base.AddMinutes(-2), reset1), "evidence saved after now")
            })
            {
                var view = (await Read(guard, at, lead)).Openai;
                Require(view.RemainingPercent == 44 && view.Models.Length == 0 && view.ApiRefRoundUsd is null,
                    $"Saved figures were lent to {what}: {Show(view)}.");
            }
            var expired = (await Read(guard, reset1.AddMinutes(1), Lead(reset1.AddMinutes(-4), reset1))).Openai;
            Require(expired.Basis == "historical" && expired.RemainingPercent is null && expired.Models.Length == 0
                && expired.LastObservation is { RemainingPercent: 44.0 } last && last.ObservedAt == reset1.AddMinutes(-4),
                $"An expired reading lost its dated observation or kept a balance: {Show(expired)}.");

            // A small reset correction may straddle the old deadline. Jitter does not renew an
            // expired seed, and a later observation must not travel backwards after a clock change.
            var edge = reset1.AddMinutes(1);
            var corrected = reset1.AddMinutes(8);
            var live = Lead(edge.AddSeconds(-5), corrected);
            foreach (var invalid in new[] {
                Window(reset1.AddMinutes(-1), reset1),
                Window(edge.AddMinutes(1), corrected),
                Window(edge.AddSeconds(-5), corrected) with { FetchedAt = edge.AddMinutes(1) }
            })
            {
                var view = (await Read(Fresh(), edge, live, invalid, fit)).Openai;
                Require(view.RemainingPercent == 44 && view.Models.Length == 0 && view.ApiRefRoundUsd is null,
                    $"An expired or future in-memory forecast priced a live reading: {Show(view)}.");
            }
            var near = await ProvenRound();
            var correctedView = (await Read(near, edge, live, Window(live.ObservedAt, corrected), fit)).Openai;
            var restored = (await Read(Restart(near), edge.AddSeconds(1), live)).Openai;
            Require(Rounds(correctedView).SequenceEqual(both) && Rounds(restored).SequenceEqual(both),
                $"An expired reset survived a renewed fit with the same amount: {Show(restored)}.");
        }
        finally
        {
            foreach (var path in made) Directory.Delete(path, recursive: true);
        }
    }

    private static async Task ClaudeOpusWindowNeedsItsOwnEvidenceAsync()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        using var q = db.CreateCommand();
        q.CommandText = """
            CREATE TABLE cc_messages(message_key TEXT PRIMARY KEY, observed_at TEXT, model TEXT, input_tokens INTEGER,
                output_tokens INTEGER, cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER, cache_read_tokens INTEGER, speed TEXT);
            CREATE TABLE cc_message_attribution(message_key TEXT PRIMARY KEY, account TEXT);
            CREATE TABLE cc_quota_readings(account_hash TEXT, limit_scope TEXT, is_active INTEGER, observed_at TEXT,
                used_percent REAL, resets_at TEXT);
            INSERT INTO cc_quota_readings VALUES
                ('aaaaaaaaaa','weekly_all',1,'2026-12-21T19:00:00.000Z',0,'2026-12-25T12:00:00Z'),
                ('aaaaaaaaaa','weekly_all',1,'2026-12-21T19:10:00.000Z',10,'2026-12-25T12:00:00Z'),
                ('aaaaaaaaaa','weekly_all',1,'2026-12-21T19:20:00.000Z',20,'2026-12-25T12:00:00Z'),
                ('aaaaaaaaaa','weekly_all',1,'2026-12-21T19:30:00.000Z',30,'2026-12-25T12:00:00Z'),
                ('aaaaaaaaaa','weekly_all',1,'2026-12-21T19:40:00.000Z',40,'2026-12-25T12:00:00Z');
            INSERT INTO cc_messages VALUES
                ('a','2026-12-21T19:05:00.000Z','claude-opus-5-5',0,1000000,0,0,0,NULL),
                ('b','2026-12-21T19:15:00.000Z','claude-opus-5-5',0,1250000,0,0,0,NULL),
                ('c','2026-12-21T19:16:00.000Z','claude-opus-5-6',0,1000000,0,0,0,NULL),
                ('d','2026-12-21T19:25:00.000Z','unknown',0,1000000,0,0,0,NULL),
                ('e','2026-12-21T19:26:00.000Z','claude-opus-5-6',0,1000000,0,0,0,NULL);
            INSERT INTO cc_message_attribution SELECT message_key,'aaaaaaaaaa001122' FROM cc_messages;
            """;
        await q.ExecuteNonQueryAsync();
        Task<OverviewHeroEstimates.ClaudePoolCalibration> Fit() =>
            OverviewHeroEstimates.CalibrateClaudePoolUsdAsync(db, "aaaaaaaaaa", "weekly_all", 60, default);
        Require((await Fit()).StandardRoundUsd is null,
            "Only 5.5, mixed-generation or unpriced intervals were available, but 5.6 received a conversion.");
        q.CommandText = """
            UPDATE cc_quota_readings SET used_percent=0 WHERE observed_at='2026-12-21T19:30:00.000Z';
            UPDATE cc_quota_readings SET used_percent=10 WHERE observed_at='2026-12-21T19:40:00.000Z';
            INSERT INTO cc_messages VALUES
                ('g','2026-12-21T19:35:00.000Z','claude-opus-5-6',0,500000,0,0,0,NULL),
                ('h','2026-12-21T19:36:00.000Z','claude-opus-5-6',0,900000,0,0,0,NULL);
            INSERT INTO cc_message_attribution VALUES ('g','aaaaaaaaaa001122'),('h','bbbbbbbbbb001122');
            """;
        await q.ExecuteNonQueryAsync();
        Require(await Fit() is { StandardRoundUsd: 100m, StandardLeftUsd: 60m },
            "The 5.6 debit must use only its own account, list price and observed 10-point drop.");
        const string current = "claude-opus-5-6";
        OverviewHeroEstimates.ClaudeDebitSegment[] mixed =
        [
            new(new() { [Opus] = 6, [current] = 2 }, 5),
            new(new() { [Opus] = 2, [current] = 6 }, 7)
        ];
        Require(OverviewHeroEstimates.ClaudeRound(mixed, current) == 100m
            && OverviewHeroEstimates.ClaudeRound(mixed, Opus) == 200m
            && OverviewHeroEstimates.ClaudeRound([mixed[0], mixed[0]], current) is null,
            "Joint consumption must separate two changing model shares and reject identical mixtures.");
        // One 0.3pt settlement discrepancy should not erase an identifiable Fable rate.
        const string fable = "claude-fable-5-2";
        var joint = OverviewHeroEstimates.ClaudeRound([
            new(new() { [Opus] = 6, [fable] = 2 }, 5),
            new(new() { [Opus] = 2, [fable] = 6 }, 7),
            new(new() { [Opus] = 4, [fable] = 4 }, 6.3)], fable);
        async Task<decimal?> Cycle(int day, int[] levels, params (int Minute, string Name, long Output, string Speed)[] calls)
        {
            q.Parameters.Clear();
            q.CommandText = """
                INSERT INTO cc_quota_readings
                VALUES ('aaaaaaaaaa','weekly_all',1,$clock,$used,$reset)
                """;
            var start = new DateTimeOffset(2026, 12, day, 10, 0, 0, TimeSpan.Zero);
            q.Parameters.AddWithValue("$reset", ClaudeCodeStore.Format(start.AddDays(7)));
            var time = q.Parameters.Add("$clock", Microsoft.Data.Sqlite.SqliteType.Text);
            var used = q.Parameters.Add("$used", Microsoft.Data.Sqlite.SqliteType.Real);
            for (int i = 0; i < levels.Length; i++)
            {
                time.Value = ClaudeCodeStore.Format(start.AddMinutes(2 * i));
                used.Value = levels[i] / 10m;
                await q.ExecuteNonQueryAsync();
            }
            foreach (var (minute, name, output, speed) in calls)
            {
                q.Parameters.Clear();
                q.CommandText = """
                    INSERT INTO cc_messages VALUES($id,$time,$name,0,$output,0,0,0,$speed);
                    INSERT INTO cc_message_attribution VALUES($id,'aaaaaaaaaa001122');
                    """;
                q.Parameters.AddWithValue("$id", $"{day}-{minute}-{name}-{speed}");
                q.Parameters.AddWithValue("$time", ClaudeCodeStore.Format(start.AddMinutes(minute)));
                q.Parameters.AddWithValue("$name", name);
                q.Parameters.AddWithValue("$output", output);
                q.Parameters.AddWithValue("$speed", speed);
                await q.ExecuteNonQueryAsync();
            }
            return (await Fit()).StandardRoundUsd;
        }
        var bounce = await Cycle(22, [0, 300, 290, 300], (1, current, 1500000, "standard"), (5, current, 2500, "standard"));
        var unresolved = await Cycle(23, [0, 100], (1, current, 490000, "standard"), (1, "claude-haiku-5-5", 4000, "standard"));
        var sparse = await Cycle(24, [1, 9], (1, current, 65000, "standard"));
        var speeds = await Cycle(25, [0, 100], (1, current, 500000, "standard"), (1, current, 250000, "fast"));
        var reset = await Cycle(26, [0, 100, 200, 0, 100, 200], (1, current, 1500000, "standard"),
            (3, current, 1500000, "standard"), (7, current, 250000, "standard"), (9, current, 250000, "standard"));
        Require(joint is > 97 and < 100 && bounce == 100 && unresolved == 100 && sparse == 100 && speeds == 100 && reset == 50,
            $"Unexpected Fable fit {joint}, rebound {bounce}, mixed {unresolved}, sparse {sparse}, fast {speeds}, manual reset {reset}.");
        var missedZero = await Cycle(27, [0, 100, 200, 10, 110, 210], (1, current, 1500000, "standard"),
            (3, current, 1500000, "standard"), (5, current, 25000, "standard"),
            (7, current, 250000, "standard"), (9, current, 250000, "standard"));
        OverviewHeroEstimates.ClaudeDebitSegment[] delayed =
        [
            new(new() { [current] = 4, [fable] = 4 }, 5.7),
            new(new() { [current] = 4.2m, [fable] = 4 }, 6.4),
            new(new() { [current] = 4, [fable] = 4.2m }, 6.2),
            new(new() { [current] = 4.2m, [fable] = 4.2m }, 6.3)
        ];
        var similarOpus = OverviewHeroEstimates.ClaudeRound(delayed, current);
        var similarFable = OverviewHeroEstimates.ClaudeRound(delayed, fable);
        Require(missedZero == 50 && similarOpus is null && similarFable is null,
            $"First post-reset reading 1% gave {missedZero}, nearly constant mixtures gave {similarOpus} and {similarFable}.");


    }

    private static async Task ClaudeRatesStayPerAccountAsync()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        using var q = db.CreateCommand();
        q.CommandText = """
            CREATE TABLE cc_messages (message_key TEXT PRIMARY KEY, observed_at TEXT, model TEXT, input_tokens INTEGER,
                output_tokens INTEGER, cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER, cache_read_tokens INTEGER, speed TEXT);
            CREATE TABLE cc_message_attribution (message_key TEXT PRIMARY KEY, account TEXT);
            CREATE TABLE cc_attribution_decisions (decision_id INTEGER PRIMARY KEY AUTOINCREMENT, message_key TEXT, account TEXT);
            INSERT INTO cc_messages VALUES
                ('aa',$recent,'claude-opus-5-5',100,1,0,0,0,NULL),
                ('ab',$recent,'claude-opus-5-5',0,0,10,5,100,NULL),
                ('a6',$recent,'claude-opus-5-6',100,0,0,0,0,NULL),
                ('ba',$recent,'claude-opus-5-5',0,100,0,0,0,NULL),
                ('bc',$older,'claude-opus-5-5',600,0,0,0,0,NULL),
                ('ca',$older,'claude-fable-5-2',40,0,0,0,0,NULL),
                ('cc',$recent,'deepseek-v4.1-flash-1214',700,0,0,0,0,NULL),
                ('dd',$recent,'claude-opus-5-5',123,0,0,0,0,NULL),
                ('xx',$recent,'claude-fable-5-2',234,0,0,0,0,NULL);
            INSERT INTO cc_message_attribution VALUES
                ('aa','aaaaaaaaaa001122'),('ab','AAAAAAAAAA001122'),('a6','aaaaaaaaaa001122'),('ba','bbbbbbbbbb001122'),
                ('bc','bbbbbbbbbb001122'),('ca','cccccccccc001122'),('cc','cccccccccc001122'),
                ('dd','dddddddddd001122'),('xx',NULL);
            -- A hundred of each, so that every model stands on its own calls.
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 99)
            INSERT INTO cc_messages SELECT m.message_key || i, m.observed_at, m.model, m.input_tokens, m.output_tokens,
                m.cache_write_5m_tokens, m.cache_write_1h_tokens, m.cache_read_tokens, m.speed FROM cc_messages m, n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 99)
            INSERT INTO cc_message_attribution SELECT a.message_key || i, a.account FROM cc_message_attribution a, n;
            """;
        q.Parameters.AddWithValue("$recent", TokenScope.Core.ClaudeCode.ClaudeCodeStore.Format(Base.AddDays(-5)));
        q.Parameters.AddWithValue("$older", TokenScope.Core.ClaudeCode.ClaudeCodeStore.Format(Base.AddDays(-60)));
        await q.ExecuteNonQueryAsync();
        const string a = "aaaaaaaaaa", b = "bbbbbbbbbb", c = "cccccccccc", absent = "eeeeeeeeee";
        static bool Costs(decimal usdPerToken, decimal usd, decimal tokens) =>
            Math.Abs(usdPerToken * 1_000_000m - usd / tokens) < 0.000001m;
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        try
        {
            var rows = await OverviewHeroEstimates.ReadAccountModelRatesKeptAsync(db, [a, b, a], Base, default);
            Require(rows.Count == 2 && rows[a].Count == 2 && rows[b].Count == 1, "Only requested accounts are returned.");
            Require(Costs(rows[a]["claude-opus-5-6"], 400m, 100m) && !rows[b].ContainsKey("claude-opus-5-6"),
                "Opus 5.6 borrowed a different account or 5.5 token mix.");
            Require(Costs(rows[a][Opus], 530m, 216m), "Opus input, output and cache TTLs must stay separate.");
            Require(Costs(rows[b][Opus], 2000m, 100m), "Recent messages take precedence within each account.");
            var mixed = await OverviewHeroEstimates.ReadAccountModelRatesKeptAsync(db, [a, c, absent], Base, default);
            Require(mixed[a][Opus] == rows[a][Opus] && mixed[c].Single().Key == "claude-fable-5-2"
                && Costs(mixed[c]["claude-fable-5-2"], 320m, 40m) && mixed[absent].Count == 0,
                "A warm account must not block a cold account's 90-day fallback or lend its rates to an empty one.");
            q.CommandText = "DROP TABLE cc_messages;";
            await q.ExecuteNonQueryAsync();
            var warm = await OverviewHeroEstimates.ReadAccountModelRatesKeptAsync(db, [a, b, c], Base, default);
            Require(warm[a][Opus] == rows[a][Opus] && warm[b][Opus] == rows[b][Opus], "An all-warm request must not scan messages.");
        }
        finally { OverviewHeroEstimates.ForgetKeptClaudeFigures(); }
    }

    private static void BounceBacksDoNotCrushWeeklyCapacity()
    {
        var reset = Base.AddDays(7);
        var weekly = new List<AgCalibrationSample>();
        var turns = new List<AgTurnSample>();
        var t = Base.AddMinutes(30);
        for (var k = 0; k < 20; k++)
        {
            var level = 4.0 + 0.8 * k;
            weekly.Add(new(t, level, reset));
            weekly.Add(new(t.AddMinutes(5), level + 0.96, reset));   // bounce up
            weekly.Add(new(t.AddMinutes(10), level, reset));         // bounce back
            turns.Add(new(t.AddMinutes(30), Gemini, 36_000_000m));
            t = t.AddMinutes(60);
        }
        weekly.Add(new(t, 20.0, reset));
        var at = t.AddMinutes(5);

        var (_, week) = OverviewHeroEstimates.CalibrateAntigravityWindows(None, null, weekly, 80.0, turns, at);

        RequireRange(week.RoundTokens, 4.2e9, 4.8e9, "Weekly RoundTokens must ignore bounce-back spikes (~4.5e9, not ~1.3e9-2e9)");
        RequireRange(week.LeftTokens, 0.8 * 4.2e9, 0.8 * 4.8e9, "Weekly LeftTokens at 80% remaining");
    }

    // Test 2: polls every 5 min; turns land 2-3 min before a flat poll, the increment shows one poll later.
    // Per-interval attribution drops every turn; whole-cycle calibration gets 1e8 / 0.10 = 1.0e9.
    private static void PollingLagTurnsAreCapturedByWholeCycle()
    {
        var start = Base.AddMinutes(30);
        var reset = Base.AddHours(5);
        var fiveHour = new List<AgCalibrationSample>();
        for (var minute = 0; minute <= 60; minute += 5)
            fiveHour.Add(new(start.AddMinutes(minute), 10.0 + 2.5 * (minute / 15), reset));
        var turns = new List<AgTurnSample>();
        foreach (var flat in new[] { 5, 20, 35, 50 })   // intervals [5,10], [20,25], ... have dp = 0
        {
            turns.Add(new(start.AddMinutes(flat + 2), Gemini, 12_500_000m));
            turns.Add(new(start.AddMinutes(flat + 3), Gemini, 12_500_000m));
        }
        var at = start.AddMinutes(61);

        var (five, _) = OverviewHeroEstimates.CalibrateAntigravityWindows(fiveHour, 80.0, None, null, turns, at);

        RequireRange(five.RoundTokens, 0.95e9, 1.05e9, "5h RoundTokens must capture lagged turns from flat intervals (~1.0e9)");
    }

    // Test 3: Claude turns share the timeline but do not draw on the Antigravity Gemini quota.
    private static void NonGeminiTurnsAreExcluded()
    {
        var reset = Base.AddHours(5);
        AgCalibrationSample[] fiveHour = [new(Base.AddMinutes(10), 20.0, reset), new(Base.AddHours(2), 30.0, reset)];
        var turns = new List<AgTurnSample>();
        for (var i = 0; i < 5; i++)
            turns.Add(new(Base.AddMinutes(20 + 20 * i), Opus, 100_000_000m));
        turns.Add(new(Base.AddMinutes(30), Gemini, 50_000_000m));
        turns.Add(new(Base.AddMinutes(70), Gemini, 50_000_000m));
        var at = Base.AddHours(2).AddMinutes(5);

        var (five, _) = OverviewHeroEstimates.CalibrateAntigravityWindows(fiveHour, 70.0, None, null, turns, at);

        RequireRange(five.RoundTokens, 0.95e9, 1.05e9, "5h RoundTokens must count only Gemini turns (~1.0e9, not ~6.0e9)");
        Require(five.LeftTokens is { } left && left <= five.RoundTokens, "5h LeftTokens must not exceed RoundTokens.");
    }

    // Test 4: four clean 5h cycles (10% per 1e8 => 1e9) and one cycle where unobserved external usage moved
    // the meter 3% for only 3e6 observed tokens (=> 1e8, 10x low). The contaminated cycle must not drag capacity down.
    private static void ExternalUsageCycleIsRejectedAsDownwardOutlier()
    {
        var fiveHour = new List<AgCalibrationSample>();
        var turns = new List<AgTurnSample>();
        DateTimeOffset last = Base;
        for (var k = 0; k < 5; k++)
        {
            var windowStart = Base.AddHours(5 * k);
            var reset = windowStart.AddHours(5);
            var contaminated = k == 2;
            double dp = contaminated ? 3.0 : 10.0;
            decimal half = contaminated ? 1_500_000m : 50_000_000m;
            fiveHour.Add(new(windowStart.AddMinutes(20), 5.0, reset));
            turns.Add(new(windowStart.AddHours(1), Gemini, half));
            turns.Add(new(windowStart.AddHours(3), Gemini, half));
            last = windowStart.AddHours(4);
            fiveHour.Add(new(last, 5.0 + dp, reset));
        }
        var at = last.AddMinutes(10);

        var (five, _) = OverviewHeroEstimates.CalibrateAntigravityWindows(fiveHour, 85.0, None, null, turns, at);

        RequireRange(five.RoundTokens, 9.0e8, 1.1e9, "5h RoundTokens must reject the external-usage outlier cycle (~1.0e9)");
    }

    // Test 5: three clean 5h cycles (d5 = 10%, dw = 2.5%, 1e8 tokens) fix the physical 4:1 weekly/5h ratio,
    // then the weekly meter resets (dp = 0, 100% remaining). Weekly must stay calibrated at ~4.0e9 with Left == Round.
    private static void WeeklyResetCarriesForwardThroughFiveHourRatio()
    {
        var weeklyReset1 = Base.AddHours(16);
        var fiveHour = new List<AgCalibrationSample>();
        var weekly = new List<AgCalibrationSample>();
        var turns = new List<AgTurnSample>();
        for (var k = 0; k < 3; k++)
        {
            var windowStart = Base.AddHours(5 * k);
            var reset = windowStart.AddHours(5);
            DateTimeOffset begin = windowStart.AddMinutes(20), end = windowStart.AddHours(4);
            fiveHour.Add(new(begin, 0.0, reset));
            fiveHour.Add(new(end, 10.0, reset));
            weekly.Add(new(begin, 10.0 + 2.5 * k, weeklyReset1));
            weekly.Add(new(end, 12.5 + 2.5 * k, weeklyReset1));
            turns.Add(new(windowStart.AddHours(1), Gemini, 50_000_000m));
            turns.Add(new(windowStart.AddHours(3), Gemini, 50_000_000m));
        }
        var fresh = weeklyReset1.AddMinutes(10);
        fiveHour.Add(new(fresh, 0.0, Base.AddHours(20)));
        weekly.Add(new(fresh, 0.0, weeklyReset1.AddDays(7)));
        var at = fresh.AddMinutes(10);

        var (five, week) = OverviewHeroEstimates.CalibrateAntigravityWindows(fiveHour, 100.0, weekly, 100.0, turns, at);

        RequireRange(five.RoundTokens, 0.9e9, 1.1e9, "5h RoundTokens from clean cycles (~1.0e9)");
        RequireRange(week.RoundTokens, 3.5e9, 4.5e9, "Weekly RoundTokens after reset must carry forward via 4:1 ratio (~4.0e9)");
        Require(week.LeftTokens is not null && week.LeftTokens == week.RoundTokens,
            $"Weekly LeftTokens must equal RoundTokens at 100% remaining; got Left={week.LeftTokens}, Round={week.RoundTokens}.");
        Require(week.RemainingPercent is { } remaining && Math.Abs(remaining - 100.0) < 1e-9,
            $"Weekly RemainingPercent must be 100 after reset; got {week.RemainingPercent}.");
    }

    // Test 6: Gemini 4 Neon Global Standard API reference ($3.00 fresh / $0.15 cached / $15.00 output per 1M tokens).
    // Every turn is 5% fresh, 94% cached, 1% output: 0.05 * 3.00 + 0.94 * 0.15 + 0.01 * 15.00 = $0.441 per 1M tokens.
    // One weekly cycle climbs 0% -> 20% across four clean 5h cycles (each 0% -> 20%, 2e8 tokens). Weekly 8e8 / 0.20 =
    // 4.0e9 tokens => $1,764.00 round, $1,411.20 left at 80%; 5h 2e8 / 0.20 = 1.0e9 => $441.00 round, $352.80 left.
    // Pricing the mix with the old 0.1 / 6.0 weights at $3.00 fresh would give 0.204 * $3.00 = $0.612/M (weekly ~$2,448).
    private static void GoogleGeminiOfficialApiUsdMatchesMix()
    {
        const decimal blendedUsdPerM = 0.441m;
        var weeklyReset = Base.AddDays(7);
        var fiveHour = new List<AgCalibrationSample>();
        var weekly = new List<AgCalibrationSample>();
        var turns = new List<AgTurnSample>();
        for (var k = 0; k < 4; k++)
        {
            var windowStart = Base.AddHours(5 * k);
            var reset = windowStart.AddHours(5);
            DateTimeOffset begin = windowStart.AddMinutes(20), end = windowStart.AddHours(4);
            fiveHour.Add(new(begin, 0.0, reset));
            fiveHour.Add(new(end, 20.0, reset));
            weekly.Add(new(begin, 5.0 * k, weeklyReset));
            weekly.Add(new(end, 5.0 * (k + 1), weeklyReset));
            for (var i = 0; i < 4; i++)   // 4 x 5e7 = 2e8 tokens per 5h cycle, complete breakdown on every turn
                turns.Add(new(windowStart.AddMinutes(60 + 45 * i), Gemini, 50_000_000m,
                    FreshInput: 2_500_000m, CachedInput: 47_000_000m, OutputTokens: 500_000m));
        }
        var at = Base.AddHours(19).AddMinutes(10);

        var (five, week) = OverviewHeroEstimates.CalibrateAntigravityWindows(fiveHour, 80.0, weekly, 80.0, turns, at);

        RequireRange(week.RoundTokens, 3.9e9, 4.1e9, "Weekly RoundTokens for the 0% -> 20% cycle (~4.0e9)");
        RequireUsd(week.ApiRefRoundUsd, 1740m, 1790m, "Weekly ApiRefRoundUsd at the $0.441/M Gemini 4 Neon mix (~$1,764.00)");
        RequireUsd(week.ApiRefLeftUsd, 1390m, 1435m, "Weekly ApiRefLeftUsd at 80% remaining (~$1,411.20)");
        RequireRange(five.RoundTokens, 0.95e9, 1.05e9, "5h RoundTokens from four clean 0% -> 20% cycles (~1.0e9)");
        RequireUsd(five.ApiRefRoundUsd, 430m, 452m, "5h ApiRefRoundUsd at the $0.441/M Gemini 4 Neon mix (~$441.00)");
        RequireUsd(five.ApiRefLeftUsd, 343m, 362m, "5h ApiRefLeftUsd at 80% remaining (~$352.80)");
        foreach (var (window, est) in new[] { ("5h", five), ("Weekly", week) })
        {
            Require(est.ApiRefRoundUsd is { } roundUsd && est.RoundTokens is { } roundTokens && roundTokens > 0
                    && Math.Abs(roundUsd / (roundTokens / 1_000_000m) - blendedUsdPerM) <= 0.009m,
                $"{window} ApiRefRoundUsd must price RoundTokens at ~$0.441/M; got {Usd(est.ApiRefRoundUsd)} for {est.RoundTokens} tokens.");
            Require(est.ApiRefRoundUsd is { } round && est.ApiRefLeftUsd is { } left && est.RemainingPercent is { } rem
                    && left <= round && Math.Abs(left - round * (decimal)rem / 100m) <= 0.05m + 0.005m * round,
                $"{window} ApiRefLeftUsd must equal ApiRefRoundUsd x remaining; got {Usd(est.ApiRefLeftUsd)} of {Usd(est.ApiRefRoundUsd)} at {est.RemainingPercent}%.");
        }
    }

    // Test 7: OpenAI per-model separation. True rounds: gpt-6.3-astra $2,300 ($23 per 1%), gpt-6.2-sol $950 ($9.50 per 1%).
    // 15 Astra-heavy ticks ($20-$23 Astra + $0-$1.2 Sol) and 15 Sol-heavy ticks ($2-$5 Astra + $7.4-$8.7 Sol), dp = 1 each.
    // Pooled spend / dp quotes ~$1,678 for both; splitting dp by USD share ~$1,964 / ~$1,187; pooling price-converted
    // tokens ~$1,969 / ~$1,182. Only a joint per-model fit recovers both rounds.
    private static void OpenAiPerModelSeparationIsolatesAstraFromSol()
    {
        var start = Base.AddHours(1);
        OpenAiQuotaJump[] jumps = [.. Ticks(15, 20.0m, 0.2m, start), .. Ticks(15, 2.0m, 0.2m, start.AddHours(3), phase: 2)];

        var fit = OverviewHeroEstimates.FitOpenAiPerModelCalibration(jumps, jumps, StandardMix(AstraUsdPerM), StandardMix(SolUsdPerM));

        RequireUsd(fit.Astra63RoundUsd, 2200m, 2400m, "Astra63RoundUsd must not be dragged down by Sol-heavy ticks (~$2,300)");
        RequireUsd(fit.Sol62RoundUsd, 900m, 1010m, "Sol62RoundUsd must not be inflated by Astra-heavy ticks (~$950)");

        // 20 more pure-Sol ticks ($9.50 Sol, dp = 1) carry no Astra signal; pooled spend / dp would sink Astra to ~$1,387.
        OpenAiQuotaJump[] solHeavier = [.. jumps, .. Ticks(20, 0m, 0m, start.AddHours(6), phase: 1)];
        var moreSol = OverviewHeroEstimates.FitOpenAiPerModelCalibration(solHeavier, solHeavier, StandardMix(AstraUsdPerM), StandardMix(SolUsdPerM));

        RequireUsd(moreSol.Astra63RoundUsd, 2200m, 2400m, "Astra63RoundUsd must hold after 20 extra pure-Sol ticks (~$2,300)");
        RequireUsd(moreSol.Sol62RoundUsd, 900m, 1010m, "Sol62RoundUsd must hold after 20 extra pure-Sol ticks (~$950)");
    }

    // Test 8a: 20 clean ticks plus 2 external-usage ticks (web usage moved the meter 1% while only $3.00 Astra + $0.50 Sol
    // were logged locally, ~$350 per round). The fit must keep both rounds (Huber ~$2,300 / ~$950; even unweighted OLS
    // only slips to ~$2,247 / ~$945, since $3.50 ticks carry little leverage). Pooled spend / dp sinks to ~$1,531, and a
    // set-membership LP that widens its tolerance until the outliers fit drops to ~$1,420 / ~$632.
    // Test 8b: right after a reset the current round holds only two partial (quantized 0% -> 1%) ticks; solving them
    // exactly would quote ~$680 / ~$340. The fit must take the prior round unchanged.
    private static void OpenAiHuberOutlierResistanceAndFallback()
    {
        var start = Base.AddHours(1);
        OpenAiQuotaJump[] contaminated =
        [
            .. Ticks(10, 20.0m, 0.2m, start),
            Jump(3.00m, 0.50m, start.AddMinutes(95)),
            Jump(3.00m, 0.50m, start.AddMinutes(105)),
            .. Ticks(10, 2.0m, 0.2m, start.AddHours(2), phase: 2)
        ];

        var robust = OverviewHeroEstimates.FitOpenAiPerModelCalibration(contaminated, contaminated, StandardMix(AstraUsdPerM), StandardMix(SolUsdPerM));

        RequireUsd(robust.Astra63RoundUsd, 2150m, 2400m, "Astra63RoundUsd must resist 2 external-usage outlier ticks (~$2,300)");
        RequireUsd(robust.Sol62RoundUsd, 880m, 1020m, "Sol62RoundUsd must resist 2 external-usage outlier ticks (~$950)");

        OpenAiQuotaJump[] priorRound = [.. Ticks(15, 20.0m, 0.2m, start), .. Ticks(15, 2.0m, 0.2m, start.AddHours(3), phase: 2)];
        var nextRound = Base.AddDays(7);
        OpenAiQuotaJump[] afterReset = [Jump(6.00m, 0.40m, nextRound.AddMinutes(20)), Jump(0.80m, 3.00m, nextRound.AddMinutes(45))];

        var expected = OverviewHeroEstimates.FitOpenAiPerModelCalibration(priorRound, priorRound, StandardMix(AstraUsdPerM), StandardMix(SolUsdPerM));
        var fallback = OverviewHeroEstimates.FitOpenAiPerModelCalibration(afterReset, priorRound, StandardMix(AstraUsdPerM), StandardMix(SolUsdPerM));

        RequireUsd(fallback.Astra63RoundUsd, 2200m, 2400m, "Astra63RoundUsd with 2 post-reset ticks must come from the prior round (~$2,300)");
        RequireUsd(fallback.Sol62RoundUsd, 900m, 1010m, "Sol62RoundUsd with 2 post-reset ticks must come from the prior round (~$950)");
        RequireSameUsd(fallback.Astra63RoundUsd, expected.Astra63RoundUsd, "Astra63RoundUsd fallback must equal the fallback-only fit");
        RequireSameUsd(fallback.Sol62RoundUsd, expected.Sol62RoundUsd, "Sol62RoundUsd fallback must equal the fallback-only fit");
    }

    // Test 9: <brainRoot>/conv-live/.system_generated/logs/transcript.jsonl while Antigravity still holds it open for
    // writing: a USER_INPUT line (no counters), one PLANNER_RESPONSE step (100,000 fresh + 900,000 cached + 5,000 output
    // = 1,005,000) and the unterminated head of the next CHECKPOINT step. That half line already carries created_at and
    // input_tokens, so only JSON rejection keeps it out. An unchanged re-read keeps the fingerprint; once the writer
    // appends the tail, the CHECKPOINT (no model, 20,000 + 80,000 + 2,000 = 102,000) joins for 1,107,000 under a new
    // fingerprint. A disabled reader returns nothing even when handed the same root.
    private static void AntigravityTranscriptLedgerIncrementalAndExact()
    {
        const string userInput = """{"type":"USER_INPUT","created_at":"2026-12-16T20:10:02Z","content":"synthetic prompt"}""";
        const string planner = """{"type":"PLANNER_RESPONSE","created_at":"2026-12-16T20:10:15Z","model":"gemini-4-neon-xhigh","input_tokens":100000,"cache_read_tokens":900000,"output_tokens":5000}""";
        const string checkpointHead = """{"type":"CHECKPOINT","created_at":"2026-12-16T20:15:40Z","input_tokens":20""";
        const string checkpointTail = """000,"cache_read_tokens":80000,"output_tokens":2000}""";
        DateTimeOffset plannerAt = new(2026, 12, 16, 20, 10, 15, TimeSpan.Zero), checkpointAt = new(2026, 12, 16, 20, 15, 40, TimeSpan.Zero);
        var at = new DateTimeOffset(2026, 12, 16, 20, 30, 0, TimeSpan.Zero);
        var brainRoot = Directory.CreateTempSubdirectory("tokenscope-ag-brain-").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(brainRoot, "conv-live", ".system_generated", "logs"));
            var transcript = Path.Combine(logs.FullName, "transcript.jsonl");
            var ledger = new AntigravityTranscriptLedger([brainRoot]);
            long fp1;
            using (var writer = new StreamWriter(
                       new FileStream(transcript, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite)))
            {
                writer.Write(userInput + "\n" + planner + "\n" + checkpointHead);
                writer.Flush();

                var snap1 = ledger.ReadSnapshot(at);
                Require(snap1.Steps.Length == 1,
                    $"Open transcript ending in a half-written line must yield its 1 complete step; got {snap1.Steps.Length} " +
                    $"from {snap1.Steps.Select(s => s.ConversationId).Distinct().Count()} conversation(s).");
                var step = snap1.Steps[0];
                Require(step.ConversationId == "conv-live" && step.At == plannerAt && step.Model == Gemini,
                    $"Step identity: expected conv-live @ {plannerAt:O} {Gemini}; got {step.ConversationId} @ {step.At:O} {step.Model}.");
                Require(step is { FreshInput: 100_000, CachedInput: 900_000, OutputTokens: 5_000, TotalTokens: 1_005_000 },
                    $"Step counters: expected 100,000 + 900,000 + 5,000 = 1,005,000; got {step.FreshInput} + " +
                    $"{step.CachedInput} + {step.OutputTokens} = {step.TotalTokens}.");
                Require(snap1.Ledger.Complete, "A readable brain root must mark the native ledger complete.");
                Require(snap1.Ledger.Rows is [{ Session: "conv-live", Tokens: 1_005_000m, Estimated: false } row] && row.At == plannerAt,
                    $"The native row must carry the step time, its total and the conversation id the projector deduplicates by; " +
                    $"got {string.Join("; ", snap1.Ledger.Rows.Select(r => r.ToString()))}.");
                fp1 = snap1.Fingerprint;
                var unchanged = ledger.ReadSnapshot(at);
                Require(unchanged.Fingerprint == fp1 && unchanged.Steps.Length == 1,
                    $"An unchanged transcript must keep its fingerprint; got {fp1} then {unchanged.Fingerprint}.");

                writer.Write(checkpointTail + "\n");
            }
            File.SetLastWriteTimeUtc(transcript, checkpointAt.UtcDateTime.AddSeconds(1));

            var snap2 = ledger.ReadSnapshot(at);
            Require(snap2.Steps.Length == 2 && snap2.Steps.Sum(s => s.TotalTokens) == 1_107_000,
                $"The completed CHECKPOINT must join: expected 2 steps / 1,107,000; got {snap2.Steps.Length} / " +
                $"{snap2.Steps.Sum(s => s.TotalTokens)}.");
            Require(snap2.Steps[1] is { ConversationId: "conv-live", Model: null, FreshInput: 20_000, CachedInput: 80_000, OutputTokens: 2_000 }
                    && snap2.Steps[1].At == checkpointAt,
                $"The CHECKPOINT step must keep its own time, no model and 20,000 + 80,000 + 2,000; got {snap2.Steps[1]}.");
            Require(snap2.Fingerprint != fp1, $"An appended step must change the fingerprint; still {fp1}.");

            var off = new AntigravityTranscriptLedger([brainRoot], disabled: true).ReadSnapshot(at);
            Require(off.Steps.Length == 0 && off.Ledger.Rows.Length == 0 && !off.Ledger.Complete,
                $"A disabled reader must not read any brain root; got {off.Steps.Length} steps.");
        }
        finally
        {
            Directory.Delete(brainRoot, recursive: true);
        }
    }

    // Test 10: native transcript rows for conv-A (4,000,000 at -20m, 6,000,000 at -5m) next to T3's two turns for the
    // same conversation: the completed one (10,000,000 over [-20m, -5m]) and a still-running stub at -1m with no usage
    // yet. Both are overlap, so the 1h flow keeps the two per-call spikes (no smear over the minutes between them, no
    // partial tail) and today counts conv-A once. conv-B has no transcript, so its T3 turn (1,200,000 at -40m) stays
    // T3-unique: 10,000,000 native + 1,200,000 = 11,200,000 exact.
    private static void OverviewGoogleNativeLedgerDeduplicatesAndPreservesMinuteWaveform()
    {
        var at = new DateTimeOffset(2026, 12, 16, 20, 30, 0, TimeSpan.Zero);
        var googleLedger = new OverviewLedger(
            [new(at.AddMinutes(-20), Gemini, 4_000_000m, "conv-A"), new(at.AddMinutes(-5), Gemini, 6_000_000m, "conv-A")],
            [], Complete: true);
        var t3 = new OverviewT3(
        [
            new("google", "antigravity", "conv-A", "a1", "a1", at.AddMinutes(-5), Gemini, 10_000_000m, true,
                StartedAt: at.AddMinutes(-20)),
            new("google", "antigravity", "conv-A", "a2", "a2", at.AddMinutes(-1), Gemini, null, false),
            new("google", "antigravity", "conv-B", "b1", "b1", at.AddMinutes(-40), Gemini, 1_200_000m, true,
                StartedAt: at.AddMinutes(-40))
        ], Complete: true);
        var query = new OverviewQuery("token-flow", TimeZoneInfo.Utc, "overview", 1, "1h", 1, 60);

        // The Google ledger is passed positionally (8th argument) so the spec does not depend on the parameter's name.
        var views = OverviewUsageProjector.Build(query, at, OverviewLedger.Missing, OverviewLedger.Missing, t3,
            new([], []), null, googleLedger);

        var today = views.Google.Usage[0];
        Require(today.Exact == 11_200_000,
            $"Google today must count conv-A once from its native steps plus conv-B's T3 turn (11,200,000); got {today.Exact}.");
        Require(today is { Coverage: "complete", Parts: [{ NativeExact: 10_000_000, T3Unique: 1_200_000, PendingKnown: 0 }] },
            $"Google today: expected complete, native 10,000,000 + T3-unique 1,200,000; got {today.Coverage}: " +
            $"{string.Join("; ", today.Parts.Select(p => p.ToString()))}.");
        var flow = views.Google.TokenFlow.Single();
        string Wave() => string.Join(", ", flow.Buckets.Where(b => b.Exact != 0)
            .Select(b => $"{(b.From - at).TotalMinutes}m={(b.Exact is { } v ? v.ToString() : "null")}"));
        Require(flow.BucketSeconds == 60 && flow.Buckets.Length == 60 && flow.Buckets.Sum(b => b.Exact) == 11_200_000,
            $"1h flow must be 60 x 60s buckets summing to 11,200,000; got {flow.Buckets.Length} x {flow.BucketSeconds}s: {Wave()}.");
        long? Minute(int offset) => flow.Buckets.Single(b => b.From == at.AddMinutes(offset)).Exact;
        Require(Minute(-20) == 4_000_000 && Minute(-5) == 6_000_000 && Minute(-40) == 1_200_000,
            $"Each native step must land whole in its own minute and conv-B at -40m; got {Wave()}.");
        Require(Enumerable.Range(-19, 14).All(m => Minute(m) == 0),
            $"No minute between the two native steps may carry a smear of the deduplicated T3 turn; got {Wave()}.");
        Require(flow.Buckets.All(b => b.Exact is not null && b.Gap is null),
            "The still-running conv-A stub must not leave a no_coverage or partial bucket.");
    }
}
