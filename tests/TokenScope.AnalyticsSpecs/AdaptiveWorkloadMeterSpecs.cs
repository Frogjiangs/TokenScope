using TokenScope.Core.Accounting;
using TokenScope.Core.Forecast;

internal static class AdaptiveWorkloadMeterSpecs
{
    private static readonly DateTimeOffset Base = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
    private const string Astra = "gpt-6.3-astra";

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    // The price of a million tokens is the last day's dollars over the last day's tokens: a burst of calls that missed
    // the cache moves it by its share of the tokens, whatever comes last, and a new way of working takes over within a day.
    public static Task LastDayOfUseAsync()
    {
        // Parallel conversations: 40 calls a minute from the cache at $0.60/M, then five cold calls at $8/M come last.
        var calls = new List<PricedUnifiedCall>();
        for (int i = 0; i < 4000; i++)
            calls.Add(MakeSyntheticPricedCall(Base.AddSeconds(i * 1.5), Astra, 200_000, 0.12m));
        decimal steady = Rate(calls);
        Require(Math.Abs(steady - 0.60m) <= 0.000001m, $"Steady use must cost $0.60/M, got {steady}.");
        for (int i = 0; i < 5; i++)
            calls.Add(MakeSyntheticPricedCall(Base.AddSeconds(6000 + i), Astra, 200_000, 1.60m));
        decimal after = Rate(calls);
        decimal exact = (4000 * 0.12m + 5 * 1.60m) / (4005 * 0.2m);
        Require(Math.Abs(after - exact) <= 0.000001m && after < 0.62m,
            $"Five cold calls among 4,000 must weigh as much as their tokens (${exact:F4}/M), got {after}.");

        // Another way of working: gone from the price once a day of use lies behind it.
        var shift = new List<PricedUnifiedCall>();
        for (int h = 0; h < 48; h++)
            for (int k = 0; k < 10; k++)
                shift.Add(MakeSyntheticPricedCall(Base.AddHours(h).AddMinutes(k * 6), Astra, 1_000_000, 0.60m));
        decimal last = 0.60m;
        for (int h = 48; h < 73; h++)
        {
            for (int k = 0; k < 10; k++)
                shift.Add(MakeSyntheticPricedCall(Base.AddHours(h).AddMinutes(k * 6), Astra, 1_000_000, 1.20m));
            decimal now = Rate(shift);
            Require(now >= last - 0.000001m && now <= 1.200001m, $"The price must move towards the new use without overshooting: {last} -> {now} at hour {h}.");
            last = now;
        }
        Require(Math.Abs(last - 1.20m) <= 0.000001m, $"A day after the change only the new use may count, got {last}.");

        // Counted back from the newest call: a pause of three weeks changes nothing by itself, the first call afterwards
        // does not decide alone, and a hundred calls after the pause do.
        var pause = new List<PricedUnifiedCall>(calls);
        var again = Base.AddDays(21);
        pause.Add(MakeSyntheticPricedCall(again, Astra, 200_000, 1.60m));
        decimal first = Rate(pause);
        decimal hundred = (94 * 0.12m + 6 * 1.60m) / (100 * 0.2m);
        Require(Math.Abs(first - hundred) <= 0.000001m, $"The first call after a pause joins the 99 before it (${hundred}/M), got {first}.");
        for (int i = 1; i < 100; i++)
            pause.Add(MakeSyntheticPricedCall(again.AddMinutes(i), Astra, 200_000, 1.60m));
        Require(Math.Abs(Rate(pause) - 8.00m) <= 0.000001m, $"A hundred calls after a pause stand on their own ($8/M), got {Rate(pause)}.");

        // A model used for the first time: its cold first call costs ten times what it will cost with its cache. What it
        // lacks to a hundred calls is the platform's mix at its own price, so the estimate starts near it and ends on its own calls.
        const string sol = "gpt-6.2-sol";
        var fresh = new List<PricedUnifiedCall>();
        for (int i = 0; i < 1000; i++)
            fresh.Add(CallOf(sol, Base.AddMinutes(i), 4_000, 194_000, 2_000));
        double unseen = Usd(Astra, 0.02, 0.97, 0.01);
        for (int i = 0; i < 100; i++)
        {
            fresh.Add(CallOf(Astra, Base.AddMinutes(1000 + i), i < 5 ? 190_000 : 8_000, i < 5 ? 0 : 182_000, 2_000));
            double got = (double)Rate(fresh);
            Require(i >= 5 || got > unseen * 0.99 && got < unseen * 1.6, $"Cold call {i + 1} of a new model must not take over: {got} against ${unseen:F3}/M.");
        }
        double own = Usd(Astra, (5 * 190.0 + 95 * 8) / 19_200, 95 * 182.0 / 19_200, 200.0 / 19_200);
        Require(Math.Abs((double)Rate(fresh) - own) <= 0.0001, $"After a hundred calls only its own count (${own:F4}/M), got {Rate(fresh)}.");

        // Every kind of list gives the same answer.
        var array = AdaptiveWorkloadMeter.Compute(calls.ToArray());
        var other = AdaptiveWorkloadMeter.Compute(new System.Collections.ObjectModel.ReadOnlyCollection<PricedUnifiedCall>(calls));
        Require(array.UsdPerMillionByModel[Astra] == after && other.UsdPerMillionByModel[Astra] == after,
            "Array, list and read-only collection must agree.");

        // A model nobody used yet takes the platform's mix of the same day, not of the last few calls.
        var mix = new List<PricedUnifiedCall>();
        for (int i = 0; i < 1000; i++)
            mix.Add(Call(Base.AddMinutes(i), 20_000, 970_000, 10_000));
        for (int i = 0; i < 10; i++)
            mix.Add(Call(Base.AddMinutes(1000 + i), 990_000, 0, 10_000));
        var profile = AdaptiveWorkloadMeter.Compute(mix).PlatformFallback;
        Require(Math.Abs(profile.Cached - 970.0 / 1010) <= 1e-9 && Math.Abs(profile.Output - 0.01) <= 1e-9
                && Math.Abs(profile.Fresh + profile.Cached + profile.Output - 1.0) <= 1e-12,
            $"Ten calls without cache among 1,010 must not become the platform's mix: {profile}.");
        // After two days without any use, one cold call is not the mix either: the 99 calls before it still count.
        mix.Add(Call(Base.AddDays(3), 990_000, 0, 10_000));
        double kept = AdaptiveWorkloadMeter.Compute(mix).PlatformFallback.Cached;
        Require(Math.Abs(kept - 89 * 0.97 / 100) <= 1e-9, $"The first call after a pause must not be the platform's mix, got {kept:F4} cached.");

        // The day of a model ends with its own newest call, not with that of the platform.
        var left = new List<PricedUnifiedCall>();
        for (int i = 0; i < 1000; i++)
            left.Add(MakeSyntheticPricedCall(Base.AddMinutes(i), Astra, 1_000_000, i < 500 ? 0.60m : 1.20m));
        for (int i = 0; i < 1000; i++)
            left.Add(MakeSyntheticPricedCall(Base.AddDays(2).AddMinutes(i), sol, 1_000_000, 3m));
        Require(Math.Abs(Rate(left) - 0.90m) <= 0.000001m, $"A model left two days ago keeps the average of its own last day ($0.90/M), got {Rate(left)}.");
        return Task.CompletedTask;

        static decimal Rate(List<PricedUnifiedCall> calls) => AdaptiveWorkloadMeter.Compute(calls).UsdPerMillionByModel[Astra];

        static PricedUnifiedCall Call(DateTimeOffset at, long fresh, long cached, long output) => CallOf(Astra, at, fresh, cached, output);

        static PricedUnifiedCall CallOf(string model, DateTimeOffset at, long fresh, long cached, long output)
        {
            var c = new UnifiedCall(at, "openai", model, "standard", fresh, cached, 0, 0, output);
            return new(c, model, UnifiedRateCardRegistry.Default.Price(c, "pro"));
        }

        static double Usd(string model, double fresh, double cached, double output)
        {
            var card = CallOf(model, Base, 1, 0, 0).Quote;
            return fresh * (double)card.InputPerMillion + cached * (double)card.CachedPerMillion + output * (double)card.OutputPerMillion;
        }
    }

    // Other accounts, other models, tool fees, side charges, calls from the future and calls not known yet stay out,
    // and the price of tokens never moves the round's dollars or what is left.
    public static Task IsolationAndCapacityAsync()
    {
        // Cross-model, cross-account, pure tool-fee/SideCharge, future & late-available isolation.
        {
            var engine = new UnifiedForecastEngine();
            var reset = Base.AddDays(7);
            var t0 = Base;
            var ownCalls = new List<UnifiedCall>();
            var ownReadings = new List<UnifiedReading>
            {
                new(t0, 0.0, reset, 0.1, "round", "max", "acct-A")
            };
            double used = 0.0;
            var t = t0;
            for (int s = 1; s <= 10; s++)
            {
                t = t.AddMinutes(10);
                long cached = s == 9 ? 100_000 : 850_000;
                long fresh = 950_000 - cached;
                var c = new UnifiedCall(t.AddSeconds(-30), "claude", "claude-opus-5-6", "standard",
                    fresh, cached, 0, 0, 50_000);
                ownCalls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c, "max").ApiUsd / 500.0 * 100.0;
                ownReadings.Add(new(t, Math.Round(used, 1), reset, 0.1, "round", "max", "acct-A"));
            }

            var asOf = t;
            var cleanRes = engine.EvaluatePool(
                new("claude", "acct-A", "max", "weekly_all", "Weekly", 10080, ownReadings, ownCalls, ["claude-opus-5-6"]),
                asOf);
            var cleanModel = cleanRes.FindModel("claude-opus-5-6")!;

            // Inject distractors:
            // (a) other model with 10x price
            // (b) pure tool-fee zero-token WebSearch rows & SideChargeUsd rows on same model (inserted before cycle start or after asOf so capacity stays clean, plus pure meter check!)
            // (c) foreign account B episode in an earlier cycle
            // (d) future call (At > asOf) and late-available call (At <= asOf < AvailableAt)
            var pricedClean = Enumerable.Range(-9, 10) // a hundred calls, which stand on their own
                .SelectMany(k => ownCalls.Select(c => c with { At = c.At.AddMinutes(k * 100) }))
                .Select(c => new PricedUnifiedCall(c, "claude-opus-5-6", UnifiedRateCardRegistry.Default.Price(c, "max")))
                .ToArray();
            var pricedPolluted = new List<PricedUnifiedCall>(pricedClean);
            for (int k = 0; k < 15; k++)
            {
                var otherModelCall = new UnifiedCall(t0.AddMinutes(k), "claude", "claude-fable-5-2", "fast",
                    500_000, 0, 0, 0, 500_000);
                pricedPolluted.Add(new(otherModelCall, "claude-fable-5-2",
                    UnifiedRateCardRegistry.Default.Price(otherModelCall, "max")));

                var toolOnly = new UnifiedCall(t0.AddMinutes(k), "claude", "claude-opus-5-6", "standard",
                    0, 0, 0, 0, 0, WebSearchRequests: 200);
                pricedPolluted.Add(new(toolOnly, "claude-opus-5-6",
                    UnifiedRateCardRegistry.Default.Price(toolOnly, "max")));

                var sideRow = new UnifiedCall(t0.AddMinutes(k), "claude", "claude-opus-5-6", "standard",
                    0, 0, 0, 0, 0, SideChargeUsd: 99.0m);
                pricedPolluted.Add(new(sideRow, "claude-opus-5-6",
                    UnifiedRateCardRegistry.Default.Price(sideRow, "max")));
            }
            var wClean = AdaptiveWorkloadMeter.Compute(pricedClean);
            var wPolluted = AdaptiveWorkloadMeter.Compute(pricedPolluted);
            Require(wClean.UsdPerMillionByModel["claude-opus-5-6"] == wPolluted.UsdPerMillionByModel["claude-opus-5-6"],
                $"Other-model/tool-fee/SideCharge rows altered target workload rate: {wClean.UsdPerMillionByModel["claude-opus-5-6"]} vs {wPolluted.UsdPerMillionByModel["claude-opus-5-6"]}.");

            // Engine-level isolation: foreign account B before acct-A + future & late-available calls on acct-A
            var rPrev = Base.AddDays(-7);
            var pollutedReadings = new List<UnifiedReading>
            {
                new(rPrev.AddHours(-4), 0.0, rPrev, 0.1, "round", "max", "acct-B"),
                new(rPrev.AddHours(-2), 15.0, rPrev, 0.1, "round", "max", "acct-B"),
            };
            pollutedReadings.AddRange(ownReadings);
            var pollutedCalls = new List<UnifiedCall>(ownCalls)
            {
                new(rPrev.AddHours(-3), "claude", "claude-opus-5-6", "fast", 2_000_000, 0, 0, 0, 2_000_000),
                new(asOf.AddMinutes(5), "claude", "claude-opus-5-6", "standard", 2_000_000, 0, 0, 0, 2_000_000),
                new(asOf.AddMinutes(-1), "claude", "claude-opus-5-6", "standard", 2_000_000, 0, 0, 0, 2_000_000,
                    AvailableAt: asOf.AddMinutes(3)),
            };
            var isolatedRes = engine.EvaluatePool(
                new("claude", "acct-A", "max", "weekly_all", "Weekly", 10080, pollutedReadings, pollutedCalls, ["claude-opus-5-6"]),
                asOf);
            var isolatedModel = isolatedRes.FindModel("claude-opus-5-6")!;
            Require(isolatedModel == cleanModel && isolatedRes.PoolRoundUsd == cleanRes.PoolRoundUsd
                    && isolatedRes.RemainingPercent == cleanRes.RemainingPercent,
                $"Foreign account / future / late-available calls leaked into target model: clean={cleanModel}, isolated={isolatedModel}.");
        }

        // Two histories with the same dollars and readings, one of them in cheaper tokens on two steps.
        {
            var engine = new UnifiedForecastEngine();
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 0.1, "round", "pro", "inv-7") };
            var callsSteady = new List<UnifiedCall>();
            var callsCheap = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            for (int s = 1; s <= 12; s++)
            {
                t = t.AddMinutes(10);
                // $4.00 either way: 500k fresh at $8/M, or 10M cached at $0.40/M.
                var steady = new UnifiedCall(t.AddSeconds(-20), "openai", Astra, "standard", 500_000, 0, 0, 0, 0);
                callsSteady.Add(steady);
                callsCheap.Add(s is 9 or 10
                    ? new UnifiedCall(t.AddSeconds(-20), "openai", Astra, "standard", 0, 10_000_000, 0, 0, 0)
                    : steady);
                used += 4.0 / 200.0 * 100.0;
                readings.Add(new(t, Math.Round(used, 1), reset, 0.1, "round", "pro", "inv-7"));
                if (s < 8) continue;

                var rSteady = engine.EvaluatePool(
                    new("openai", "inv-7", "pro", "primary", "Weekly", 10080, readings, callsSteady, [Astra]), t);
                var rCheap = engine.EvaluatePool(
                    new("openai", "inv-7", "pro", "primary", "Weekly", 10080, readings, callsCheap, [Astra]), t);
                var mSteady = rSteady.FindModel(Astra)!;
                var mCheap = rCheap.FindModel(Astra)!;
                Require(rSteady.PoolRoundUsd == rCheap.PoolRoundUsd
                        && mSteady.RoundUsd == mCheap.RoundUsd
                        && mSteady.LeftUsd == mCheap.LeftUsd
                        && rSteady.RemainingPercent == rCheap.RemainingPercent
                        && rSteady.Regime == rCheap.Regime
                        && mSteady.ConfidenceTier == mCheap.ConfidenceTier,
                    $"Cheaper tokens altered the capacity at step {s}: steady={mSteady}, cheap={mCheap}.");
                int cheap = Math.Clamp(s - 8, 0, 2);
                decimal expected = Math.Round(4m * s / ((s - cheap) * 0.5m + cheap * 10m), 4);
                Require(mSteady.UsdPerMillion == 8.00m && Math.Abs(mCheap.UsdPerMillion - expected) <= 0.0001m,
                    $"Step {s}: expected $8/M and ${expected}/M, got {mSteady.UsdPerMillion} and {mCheap.UsdPerMillion}.");
            }
        }
        return Task.CompletedTask;
    }

    // A new price of the same speed tier counts for the whole day at once; another speed tier is another way of working.
    public static Task RateCardRestatementAndCodexLedgerAsync()
    {
        // (a) Real CodexRateLedger 2027-03-01 ultrafast 3x -> 6x change on gpt-6.2-astra and gpt-6.2-sol
        var reg = UnifiedRateCardRegistry.Default;
        var beforeChange = new DateTimeOffset(2027, 2, 28, 12, 0, 0, TimeSpan.Zero);
        var afterChange = new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

        foreach (string model in new[] { "gpt-6.2-astra", "gpt-6.2-sol" })
        {
            var priced = new List<PricedUnifiedCall>(11);
            for (int i = 0; i < 10; i++)
            {
                long mult = i % 2 == 0 ? 2 : 1;
                var c = new UnifiedCall(beforeChange.AddMinutes(i * 10), "openai", model, "ultrafast",
                    FreshInput: 100_000 * mult,
                    CachedInput: 800_000 * mult,
                    CacheWrite5m: 50_000 * mult,
                    CacheWrite1h: 0,
                    OutputTokens: 50_000 * mult);
                priced.Add(new(c, model, reg.Price(c, "pro")));
            }

            var postCall = new UnifiedCall(afterChange, "openai", model, "ultrafast",
                FreshInput: 100_000, CachedInput: 800_000, CacheWrite5m: 50_000, CacheWrite1h: 0, OutputTokens: 50_000);
            var postQuote = reg.Price(postCall, "pro");
            priced.Add(new(postCall, model, postQuote));

            // Confirm CodexRateLedger actually doubled API multiplier (3x -> 6x) and all 5 unit prices on 2027-03-01.
            var ledgerPre = CodexRateLedger.Quote(model, beforeChange, "pro", "ultrafast");
            var ledgerPost = CodexRateLedger.Quote(model, afterChange, "pro", "ultrafast");
            Require(ledgerPre.ApiMultiplier == 3m && ledgerPost.ApiMultiplier == 6m,
                $"CodexRateLedger 2027-03-01 ultrafast API multiplier prerequisite mismatch for {model}: {ledgerPre.ApiMultiplier} -> {ledgerPost.ApiMultiplier}.");
            var preQuote = priced[0].Quote;
            Require(postQuote.InputPerMillion == preQuote.InputPerMillion * 2m
                    && postQuote.CachedPerMillion == preQuote.CachedPerMillion * 2m
                    && postQuote.CacheWrite5mPerMillion == preQuote.CacheWrite5mPerMillion * 2m
                    && postQuote.CacheWrite1hPerMillion == preQuote.CacheWrite1hPerMillion * 2m
                    && postQuote.OutputPerMillion == preQuote.OutputPerMillion * 2m,
                $"CodexRateLedger 2027-03-01 ultrafast prerequisite mismatch for {model}: pre={preQuote}, post={postQuote}.");

            decimal expectedNewRate = postQuote.ApiUsd; // postCall has exactly 1,000,000 tokens
            var computed = AdaptiveWorkloadMeter.Compute(priced);
            decimal gotRate = computed.UsdPerMillionByModel[model];
            Require(Math.Abs(gotRate - expectedNewRate) <= 0.00001m,
                $"CodexRateLedger 2027-03-01 ultrafast {model} must restate immediately to ${expectedNewRate}/M, got ${gotRate}/M.");
        }

        // (b) Synthetic all-5-component rate-card doubling (incl. CacheWrite5m + CacheWrite1h) with flat tool fee preserved.
        {
            var oldQuote = new UnifiedPricingQuote(
                ApiUsd: 6.30m, // 0.1*4 + 0.5*0.2 + 0.1*5 + 0.1*8 + 0.2*20 = 5.80 + 0.50 tool fee
                Tier: ForecastPriceTier.ExactOfficial,
                PriorLogSigma: 0.30,
                Family: "opus",
                InputPerMillion: 4m,
                CachedPerMillion: 0.2m,
                CacheWrite5mPerMillion: 5m,
                CacheWrite1hPerMillion: 8m,
                OutputPerMillion: 20m);
            var newQuote = new UnifiedPricingQuote(
                ApiUsd: 12.10m, // 2*5.80 + 0.50 flat tool fee (tool fee not doubled!)
                Tier: ForecastPriceTier.ExactOfficial,
                PriorLogSigma: 0.30,
                Family: "opus",
                InputPerMillion: 8m,
                CachedPerMillion: 0.4m,
                CacheWrite5mPerMillion: 10m,
                CacheWrite1hPerMillion: 16m,
                OutputPerMillion: 40m);

            var priced = new List<PricedUnifiedCall>(9);
            for (int i = 0; i < 120; i++)
            {
                var c = new UnifiedCall(Base.AddMinutes(i), "claude", "claude-opus-5-6", "standard",
                    100_000, 500_000, 100_000, 100_000, 200_000, WebSearchRequests: 50);
                priced.Add(new(c, "claude-opus-5-6", oldQuote));
            }
            var cNew = new UnifiedCall(Base.AddMinutes(120), "claude", "claude-opus-5-6", "standard",
                100_000, 500_000, 100_000, 100_000, 200_000, WebSearchRequests: 50);
            priced.Add(new(cNew, "claude-opus-5-6", newQuote));

            var res = AdaptiveWorkloadMeter.Compute(priced);
            Require(Math.Abs(res.UsdPerMillionByModel["claude-opus-5-6"] - 12.10m) <= 0.00001m,
                $"5-component card doubling with flat tool fee must restate to $12.10/M, got ${res.UsdPerMillionByModel["claude-opus-5-6"]}/M.");
        }

        // Fast calls keep their own price next to standard ones.
        {
            var calls = new List<PricedUnifiedCall>(100);
            decimal usd = 0m;
            for (int i = 0; i < 100; i++)
            {
                var c = new UnifiedCall(Base.AddMinutes(i), "openai", Astra, i < 80 ? "standard" : "fast", 100_000, 850_000, 0, 0, 50_000);
                var quote = reg.Price(c, "pro");
                usd += quote.ApiUsd;
                calls.Add(new(c, Astra, quote));
            }
            Require(calls[99].Quote.ApiUsd > calls[0].Quote.ApiUsd, "Prerequisite: fast costs more than standard.");
            decimal got = AdaptiveWorkloadMeter.Compute(calls).UsdPerMillionByModel[Astra];
            Require(Math.Abs(got - usd / 100m) <= 0.00001m, $"Eighty standard and twenty fast calls must average ${usd / 100m}/M, got {got}.");
        }

        // What ten calls lack to a hundred is spread over the speed tiers as they are: all ten have the same mix, so it
        // changes nothing, and it makes no difference whether the one Fast call came first or last.
        foreach (var (provider, model) in new[] { ("openai", Astra), ("claude", "claude-opus-5-6") })
        {
            foreach (int fast in new[] { 0, 4, 9 })
            {
                var calls = new List<PricedUnifiedCall>(10);
                for (int i = 0; i < 10; i++)
                {
                    var c = new UnifiedCall(Base.AddMinutes(i), provider, model, i == fast ? "fast" : "standard", 100_000, 850_000, 0, 0, 50_000);
                    calls.Add(new(c, model, reg.Price(c, "pro")));
                }
                decimal want = calls.Sum(c => c.Quote.ApiUsd) / 10m, got = AdaptiveWorkloadMeter.Compute(calls).UsdPerMillionByModel[model];
                Require(calls[fast].Quote.ApiUsd > calls[(fast + 1) % 10].Quote.ApiUsd, "Prerequisite: fast costs more than standard.");
                Require(Math.Abs(got - want) <= 0.00001m, $"One Fast call among ten of {model}, as call {fast + 1}, must count for a tenth (${want}/M), got {got}.");
            }
        }

        // A restated amount that is not positive falls back to what the call was charged.
        {
            var call = new UnifiedCall(Base, "custom", "m-guard", "standard", 1_000_000, 0, 0, 0, 0);
            var dear = new UnifiedPricingQuote(1.0m, ForecastPriceTier.ExactOfficial, 0.30, "custom", 10m, 10m, 10m, 10m, 10m);
            var cheap = new UnifiedPricingQuote(1.0m, ForecastPriceTier.ExactOfficial, 0.30, "custom", 1m, 1m, 1m, 1m, 1m);
            double restated = AdaptiveWorkloadMeter.Restate(new PricedUnifiedCall(call, "m-guard", dear), cheap);
            Require(restated == 1.0, $"A restated amount below zero must fall back to the charged $1, got {restated}.");
        }
        return Task.CompletedTask;
    }

    public static Task ExtremesAsync()
    {
        // 5,000 calls at wild prices: always a price between the lowest and the highest seen.
        {
            var rng = new Random(94701);
            var priced = new List<PricedUnifiedCall>(5000);
            decimal low = 8m, high = 8m; // the card's own price fills up the first hundred calls
            for (int i = 0; i < 5000; i++)
            {
                long tok = i % 10 == 0 ? 10 : 1_000_000;
                decimal usd = Math.Max(0.00000001m, (decimal)(Math.Pow(10.0, rng.NextDouble() * 8.0 - 4.0) * tok / 1_000_000.0));
                low = Math.Min(low, usd / tok * 1_000_000m);
                high = Math.Max(high, usd / tok * 1_000_000m);
                priced.Add(MakeSyntheticPricedCall(Base.AddSeconds(i * 40), "stress", tok, usd));
                if (i % 250 == 0 || i < 40)
                {
                    decimal rate = AdaptiveWorkloadMeter.Compute(priced).UsdPerMillionByModel["stress"];
                    Require(rate >= low * 0.999999m && rate <= high * 1.000001m, $"Call {i + 1}: {rate} is outside {low}..{high}.");
                }
            }
        }

        // One token at $40/M next to a billion at $0.40/M, an absurd amount, and times at both ends of the calendar.
        {
            var calls = new List<PricedUnifiedCall>();
            for (int i = 0; i < 120; i++)
                calls.Add(i % 3 == 2
                    ? MakeSyntheticPricedCall(Base.AddMinutes(i), Astra, 1, 0.00004m)
                    : MakeSyntheticPricedCall(Base.AddMinutes(i), Astra, 1_000_000_000, 400m));
            decimal rate = AdaptiveWorkloadMeter.Compute(calls).UsdPerMillionByModel[Astra];
            Require(Math.Abs(rate - 0.40m) <= 0.0001m, $"Single tokens must not move the price of billions: {rate}.");

            var huge = AdaptiveWorkloadMeter.Compute([MakeSyntheticPricedCall(Base, "huge", 1L, 1_000_000_000_000_000_000m)]);
            Require(huge.UsdPerMillionByModel["huge"] is > 0m and <= 100_000_000_000_000_000_000m, "A huge price must be clamped.");

            var ends = AdaptiveWorkloadMeter.Compute([
                MakeSyntheticPricedCall(DateTimeOffset.MinValue, "ends", 1_000_000, 1m),
                MakeSyntheticPricedCall(DateTimeOffset.MinValue.AddHours(1), "ends", 1_000_000, 3m)]);
            decimal filled = (1m + 3m + 98 * 8m) / 100m; // 98 of the hundred calls are the platform's: all fresh input at the card's $8/M
            Require(Math.Abs(ends.UsdPerMillionByModel["ends"] - filled) <= 0.000001m, $"The first day of the calendar must work, got {ends.UsdPerMillionByModel["ends"]}.");
        }

        // Zero-sample platform fallback (empty input + filtered-out rows).
        {
            var empty = AdaptiveWorkloadMeter.Compute([]);
            Require(empty.UsdPerMillionByModel.Count == 0
                    && empty.PlatformFallback == new WorkloadComponentProfile(0.20, 0.70, 0.02, 0.0, 0.08),
                $"Empty input fallback mismatch: {empty.PlatformFallback}.");

            var onlySide = new PricedUnifiedCall(
                new UnifiedCall(Base, "claude", "claude-opus-5-6", "standard", 0, 0, 0, 0, 0, SideChargeUsd: 10m),
                "claude-opus-5-6",
                new UnifiedPricingQuote(10m, ForecastPriceTier.ExactOfficial, 0.30, "opus", 4m, 0.2m, 5m, 8m, 20m));
            var filtered = AdaptiveWorkloadMeter.Compute([onlySide]);
            Require(filtered.UsdPerMillionByModel.Count == 0
                    && filtered.PlatformFallback == new WorkloadComponentProfile(0.20, 0.70, 0.02, 0.0, 0.08),
                $"Side-charge-only input must keep default platform fallback, got {filtered.PlatformFallback}.");

            // Zero-USD call with positive tokens does not emit a model rate, yet still contributes to PlatformFallback.
            var zeroUsdWithTokens = new PricedUnifiedCall(
                new UnifiedCall(Base, "openai", "m-zero", "standard", 0, 1_000_000, 0, 0, 0),
                "m-zero",
                new UnifiedPricingQuote(0m, ForecastPriceTier.UnlistedPrior, 1.40, "unknown", 0m, 0m, 0m, 0m, 0m));
            var zeroRes = AdaptiveWorkloadMeter.Compute([zeroUsdWithTokens]);
            Require(zeroRes.UsdPerMillionByModel.Count == 0 && Math.Abs(zeroRes.PlatformFallback.Cached - 1.0) <= 1e-12,
                $"Zero-USD token call should omit model rate while updating PlatformFallback: count={zeroRes.UsdPerMillionByModel.Count}, cached={zeroRes.PlatformFallback.Cached}.");
        }

        return Task.CompletedTask;
    }

    private static PricedUnifiedCall MakeSyntheticPricedCall(
        DateTimeOffset at, string model, long totalTokens, decimal apiUsd)
    {
        var call = new UnifiedCall(at, "openai", model, "standard", totalTokens, 0, 0, 0, 0);
        // One card for all of them, so nothing is restated and ApiUsd counts as it is.
        var quote = new UnifiedPricingQuote(
            apiUsd, ForecastPriceTier.ExactOfficial, 0.30, "astra",
            8m, 0.4m, 10m, 10m, 40m);
        return new PricedUnifiedCall(call, model, quote);
    }
}
