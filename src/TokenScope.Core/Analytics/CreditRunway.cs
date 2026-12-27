using System.Globalization;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

internal static class CreditRunway
{
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(5);

    public static CreditBurn Calculate(PricedCall[] paid, ForecastBalance[] balances,
        DateTimeOffset since, DateTimeOffset now, DateTimeOffset reset, decimal balance)
    {
        static bool Sol61(PricedCall c) => c.Call is { Model: "gpt-6.1-sol", Tier: "fast" };
        CreditPace Pace(int hours, ForecastValue? ratio = null, bool single = false)
        {
            var from = now.AddHours(-hours);
            if (from < since) from = since;
            var active = paid.Where(c => c.Call.At > from && c.Call.At <= now).ToArray();
            if (ratio is Unavailable missing) return new(missing, missing, missing);
            if (active.Length == 0 || active.Any(c => c.Paid is null))
            {
                var reason = active.Length == 0 ? new Unavailable("idle", "该时段无付费阶段本机调用。")
                    : new Unavailable(active.Any(c => c.Call.Tier == "unknown") ? "unknown_tier" : "unpriced",
                        "付费阶段有无法计价的调用。");
                return new(reason, reason, reason);
            }
            var speed = active.Sum(c => single && Sol61(c) ? c.Standard!.Value : c.Paid!.Value)
                / (now - from).TotalHours;
            var factor = ratio as Estimate ?? Estimate.Exact(1);
            var duration = (double)balance / speed;
            var until = speed * (reset - now).TotalHours;
            return new(speed * factor.Value, new Estimate(duration / factor.Value, duration / factor.High!.Value,
                    factor.Low > 0 ? duration / factor.Low : null),
                new Estimate(Math.Min((double)balance, until * factor.Value),
                    Math.Min((double)balance, until * factor.Low),
                    Math.Min((double)balance, until * factor.High.Value)));
        }

        var scenarios = new List<CreditScenario>();
        var runs = Settled(paid, balances, since);
        ForecastValue empirical = new Unavailable("no_closed_span", "本窗尚无两端均已结算的付费运行段。");
        if (runs.Count > 0 && runs.Sum(r => r.Charge) > 0)
        {
            var factor = runs.Sum(r => r.Charge) / runs.Sum(r => r.Card);
            var band = RatioBand.From(runs.Select(r => r.Charge / r.Card))!.Value;
            empirical = new Estimate(factor, Math.Min(factor, band.Low), Math.Max(factor, band.High));
        }
        scenarios.Add(new("local_paid", "按本窗实测折算", empirical, Pace(1, empirical), Pace(24, empirical), runs.Count));
        if (paid.Any(Sol61))
        {
            scenarios.Add(new("sol61_fast_1x", "6.1 Sol 付费 Fast 1×", Estimate.Exact(1),
                Pace(1, single: true), Pace(24, single: true), 0));
            scenarios.Add(new("sol61_fast_2x", "6.1 Sol 付费 Fast 2×", Estimate.Exact(2), Pace(1), Pace(24), 0));
        }
        return new(Pace(1), Pace(24), "卡价为单笔上限，段级实测通常更低。按触顶后付费卡价固定速度推演（credits/小时）。",
            scenarios);
    }

    internal static List<(double Charge, double Card)> Settled(PricedCall[] paid,
        ForecastBalance[] observations, DateTimeOffset since)
    {
        var runs = new List<(double Charge, double Card)>();
        var points = new List<(DateTimeOffset Time, decimal Amount)>();
        foreach (var b in observations.Where(x => x.At >= since && x.Used is null or >= 100))
        {
            if (b.BalanceE10 is { } e10) points.Add((b.At, e10 / 10_000_000_000m));
            else if (decimal.TryParse(b.Balance, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                points.Add((b.At, amount));
        }
        int cursor = 0, start = 0;
        decimal? previous = null;
        for (var i = 1; i < paid.Length; i++)
        {
            var prior = paid[i - 1].Call.At;
            if (paid[i].Call.At - prior < Settle) continue;
            while (cursor < points.Count && points[cursor].Time < prior + Settle / 2) cursor++;
            var sample = points.Skip(cursor).Take(3).Select(p => p.Amount).Order().ToArray();
            if (sample.Length < 3) break;
            var boundary = sample[1]; // mode for a repeated value, median otherwise
            if (previous is { } opening && opening >= boundary)
            {
                var run = paid[start..i];
                if (run.All(c => c.Paid.HasValue))
                    runs.Add(((double)(opening - boundary), run.Sum(c => c.Paid!.Value)));
            }
            previous = boundary;
            start = i;
        }
        return runs;
    }
}
