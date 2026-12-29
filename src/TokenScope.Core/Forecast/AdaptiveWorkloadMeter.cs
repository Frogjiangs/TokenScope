using System.Runtime.InteropServices;

namespace TokenScope.Core.Forecast;

internal readonly record struct WorkloadComponentProfile(
    double Fresh,
    double Cached,
    double CacheWrite5m,
    double CacheWrite1h,
    double Output);

internal readonly record struct AdaptiveWorkloadRates(
    Dictionary<string, decimal> UsdPerMillionByModel,
    WorkloadComponentProfile PlatformFallback);

/// <summary>
/// Layer 5: what a million tokens of each model costs in the user's own mix of fresh input, cache and output,
/// restated at the newest price of the same speed tier, plus the mix of the whole platform for models without calls.
/// The dollars and tokens of the model's last day of use are summed as they are. A quota forecast looks hours to days
/// ahead, while parallel conversations put dozens of calls into one minute: the last few calls say nothing about it.
/// The first calls of a model have little cache to read, so what it lacks to <see cref="MinCalls"/> is made up of
/// average calls of the platform at its own price, in the speed tiers it was used at.
/// </summary>
internal static class AdaptiveWorkloadMeter
{
    internal static readonly TimeSpan Look = TimeSpan.FromHours(24); // counted back from the newest call, not from now
    internal const int MinCalls = 100;                               // a model used less than this in a day looks further back
    private const double MaxDecimalUsdPerMillion = 1e20;

    /// <param name="pricedCalls">Oldest call first.</param>
    public static AdaptiveWorkloadRates Compute(IReadOnlyList<PricedUnifiedCall> pricedCalls)
    {
        ReadOnlySpan<PricedUnifiedCall> calls = pricedCalls switch
        {
            PricedUnifiedCall[] array => array,
            List<PricedUnifiedCall> list => CollectionsMarshal.AsSpan(list),
            _ => pricedCalls.ToArray()
        };

        var models = new Dictionary<string, ModelSum>(StringComparer.Ordinal);
        double fresh = 0.0, cached = 0.0, write5m = 0.0, write1h = 0.0, output = 0.0;
        int platformCalls = 0;
        DateTimeOffset platformFrom = default;

        // Walking back meets the newest call and the newest price of every model and speed tier first.
        for (int i = calls.Length - 1; i >= 0; i--)
        {
            ref readonly var pc = ref calls[i];
            var c = pc.Call;
            // Side charges and rows with a tool fee only (Claude web search) are no part of the price of tokens.
            long tokens = c.SideChargeUsd is null ? c.TotalTokens : 0L;
            if (tokens <= 0L)
                continue;

            if (platformCalls == 0)
                platformFrom = Before(c.At);
            if (c.At > platformFrom || platformCalls < MinCalls)
            {
                platformCalls++;
                fresh += Math.Max(0L, c.FreshInput);
                cached += Math.Max(0L, c.CachedInput);
                write5m += Math.Max(0L, c.CacheWrite5m);
                write1h += Math.Max(0L, c.CacheWrite1h);
                output += Math.Max(0L, c.OutputTokens);
            }

            if (pc.Quote.ApiUsd <= 0m)
                continue;
            if (!models.TryGetValue(pc.NormalizedModel, out var sum))
                models.Add(pc.NormalizedModel, sum = new ModelSum(Before(c.At)));
            if (c.At > sum.From || sum.Calls < MinCalls)
                sum.Add(in pc, tokens);
        }

        double all = fresh + cached + write5m + write1h + output;
        var profile = all > 0.0
            ? new WorkloadComponentProfile(fresh / all, cached / all, write5m / all, write1h / all, output / all)
            : new WorkloadComponentProfile(0.20, 0.70, 0.02, 0.0, 0.08);

        var rates = new Dictionary<string, decimal>(models.Count, StringComparer.Ordinal);
        foreach (var (model, sum) in models)
        {
            double lacking = Math.Max(0, MinCalls - sum.Calls) * (all / platformCalls);
            double usdPerMillion = (sum.Usd * 1_000_000.0 + lacking * sum.PerMillion(in profile)) / (sum.Tokens + lacking);
            if (usdPerMillion > 0.0 && double.IsFinite(usdPerMillion))
            {
                decimal rate = (decimal)Math.Min(usdPerMillion, MaxDecimalUsdPerMillion);
                if (rate > 0m)
                    rates[model] = rate;
            }
        }

        return new AdaptiveWorkloadRates(rates, profile);
    }

    private static double PerMillion(in WorkloadComponentProfile mix, in UnifiedPricingQuote card) =>
        mix.Fresh * (double)card.InputPerMillion
        + mix.Cached * (double)card.CachedPerMillion
        + mix.CacheWrite5m * (double)card.CacheWrite5mPerMillion
        + mix.CacheWrite1h * (double)card.CacheWrite1hPerMillion
        + mix.Output * (double)card.OutputPerMillion;

    private static DateTimeOffset Before(DateTimeOffset at) =>
        at - DateTimeOffset.MinValue > Look ? at - Look : DateTimeOffset.MinValue;

    private sealed class ModelSum(DateTimeOffset from)
    {
        // The newest card of every speed tier, and how many calls ran at it.
        private readonly List<(string Tier, UnifiedPricingQuote Card, int Calls)> _cards = new(1);

        public DateTimeOffset From { get; } = from;
        public double Usd { get; private set; }
        public double Tokens { get; private set; }
        public int Calls { get; private set; }

        public void Add(in PricedUnifiedCall pc, long tokens)
        {
            string tier = string.IsNullOrWhiteSpace(pc.Call.Tier) ? "standard" : pc.Call.Tier.Trim();
            int at = _cards.FindIndex(x => string.Equals(x.Tier, tier, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                at = _cards.Count;
                _cards.Add((tier, pc.Quote, 0));
            }
            _cards[at] = _cards[at] with { Calls = _cards[at].Calls + 1 };
            Usd += Restate(in pc, _cards[at].Card);
            Tokens += tokens;
            Calls++;
        }

        /// <summary>What a mix costs when it is spread over the speed tiers as the calls were: one Fast call among ten is a tenth.</summary>
        public double PerMillion(in WorkloadComponentProfile mix)
        {
            double usd = 0.0;
            foreach (var (_, card, calls) in _cards)
                usd += calls * AdaptiveWorkloadMeter.PerMillion(in mix, in card);
            return usd / Calls;
        }
    }

    /// <summary>The call's cost at another card of its speed tier; a flat tool fee inside the cost stays as it is.</summary>
    internal static double Restate(in PricedUnifiedCall pc, in UnifiedPricingQuote card)
    {
        var q = pc.Quote;
        double charged = (double)q.ApiUsd;
        if (q.InputPerMillion == card.InputPerMillion
            && q.CachedPerMillion == card.CachedPerMillion
            && q.CacheWrite5mPerMillion == card.CacheWrite5mPerMillion
            && q.CacheWrite1hPerMillion == card.CacheWrite1hPerMillion
            && q.OutputPerMillion == card.OutputPerMillion)
            return charged;

        var c = pc.Call;
        double delta =
            Math.Max(0L, c.FreshInput) * (double)(card.InputPerMillion - q.InputPerMillion)
            + Math.Max(0L, c.CachedInput) * (double)(card.CachedPerMillion - q.CachedPerMillion)
            + Math.Max(0L, c.CacheWrite5m) * (double)(card.CacheWrite5mPerMillion - q.CacheWrite5mPerMillion)
            + Math.Max(0L, c.CacheWrite1h) * (double)(card.CacheWrite1hPerMillion - q.CacheWrite1hPerMillion)
            + Math.Max(0L, c.OutputTokens) * (double)(card.OutputPerMillion - q.OutputPerMillion);
        double restated = charged + delta / 1_000_000.0;
        return restated > 0.0 && double.IsFinite(restated) ? restated : charged;
    }
}
