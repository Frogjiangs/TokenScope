using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>Compare a quoted cost to a closed meter band before division, not with a tolerance.</summary>
internal sealed class QuotaCardCoverage
{
    private readonly Dictionary<RulerJump, decimal> _costs = [];

    public QuotaCardCoverage(QuotaRuler window)
    {
        foreach (var jump in window.Jumps)
        {
            if (jump.Reason is not null) continue;
            decimal total = 0;
            foreach (var priced in jump.Debits)
            {
                var call = priced.Call;
                var quote = CodexRateLedger.Quote(call.Model, call.At, window.First.Plan, call.Tier);
                var amount = quote.Included(call.Input, call.Cached, call.Output);
                // A counterfactual injection may deliberately change the priced amount.
                total += (double?)amount == priced.Included ? amount!.Value : (decimal)priced.Included!.Value;
            }
            _costs[jump] = total;
        }
    }

    public decimal Cost(IEnumerable<RulerJump> jumps) => jumps.Sum(j => _costs[j]);

    public static FrozenCardBand? Freeze(decimal? units, double points, int runs,
        Estimate physical, Estimate applied, Estimate? remaining = null)
    {
        if (units is not > 0 || points <= 0) return null;
        var low = applied.Low == physical.Low && remaining?.Low != 0
            ? new FrozenCardEdge(units.Value * (decimal)(remaining?.Low ?? 1), (decimal)points + runs) : null;
        var high = applied.High == physical.High && points > runs
            ? new FrozenCardEdge(units.Value * (decimal)(remaining?.High ?? 1), (decimal)points - runs) : null;
        return new(low, high);
    }

    public static (double Low, double? High) Label(string? family, string? rounding, double startStep,
        ForecastReading to, double points)
    {
        var same = family == (to.Family ?? to.Source) && rounding == to.Rounding && startStep == (to.Step ?? 1);
        var step = startStep + (same ? 0 : to.Step ?? 1);
        return (Math.Max(0, points - step), to.Used >= 100 || to.Censor == "lower" ? null : points + step);
    }

    public static string Outcome(decimal actual, double factor, Estimate shown, FrozenCardBand? band,
        double actualLow, double? actualHigh)
    {
        var numerator = actual * (decimal)factor;
        // The lower predicted spend uses the UPPER cost per point and vice versa.
        int Compare(FrozenCardEdge? edge, double denominator, double target) => edge is not null
            ? (numerator * edge.Points).CompareTo((decimal)target * edge.Units)
            : ((double)numerator / denominator).CompareTo(target);
        int Lower(double x) => shown.High is > 0 ? Compare(band?.High, shown.High.Value, x) : 0d.CompareTo(x);
        int Upper(double x) => shown.Low > 0 ? Compare(band?.Low, shown.Low, x) : 1;
        if (Upper(actualLow) < 0 || actualHigh is { } hi && Lower(hi) > 0) return "miss";
        return Lower(actualLow) <= 0 && (shown.Low <= 0 || actualHigh is { } high && Upper(high) >= 0)
            ? "hit" : "partial";
    }
}
