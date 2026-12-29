namespace TokenScope.Core.Forecast;

/// <summary>
/// Marginal capacity while the latest observation is unresolved. Conditional on
/// a run and its excluded steps, log capacity has the solver's Laplace distribution.
/// </summary>
internal sealed class RegimeCapacityMixture(int capacity = 0)
{
    private readonly List<(double Weight, HierarchicalGlsResult Fit)> _fits = new(capacity);

    public void Add(double weight, HierarchicalGlsResult fit) => _fits.Add((weight, fit));

    private readonly record struct Component(double Weight, double Mean, double Sd);

    public (double Value, double Low, double High) Estimate(
        string? model = null,
        double priorSigma = 0.0,
        double carriedLogBetaMean = 0.0,
        double? carriedLogBetaVar = null)
    {
        Span<Component> components = _fits.Count <= 72 ? stackalloc Component[_fits.Count] : new Component[_fits.Count];
        Component seed = default;
        double lower = double.PositiveInfinity;
        double upper = double.NegativeInfinity;
        for (int i = 0; i < _fits.Count; i++)
        {
            var (weight, fit) = _fits[i];
            double mean = Math.Log(100.0 / fit.Theta);
            double variance = fit.LogThetaVar;
            if (model is not null)
            {
                if (fit.Betas.TryGetValue(model, out var beta))
                {
                    mean -= beta.LogMean;
                    variance = beta.CombinedLogRateVar;
                }
                else
                {
                    mean -= carriedLogBetaMean;
                    variance += carriedLogBetaVar ?? (priorSigma * priorSigma);
                }
            }
            double sd = Math.Sqrt(variance);
            components[i] = new Component(weight, mean, sd);
            if (i == 0 || weight > seed.Weight) seed = components[i];
            // Every mixture quantile is bracketed by the extreme component quantiles.
            lower = Math.Min(lower, mean - UnifiedForecastEngine.Z90 * sd);
            upper = Math.Max(upper, mean + UnifiedForecastEngine.Z90 * sd);
        }
        return (Math.Clamp(Quantile(components, lower, upper, 0.5, seed.Mean), 0.01, 1e9),
            Quantile(components, lower, upper, 0.05, seed.Mean - UnifiedForecastEngine.Z90 * seed.Sd),
            Quantile(components, lower, upper, 0.95, seed.Mean + UnifiedForecastEngine.Z90 * seed.Sd));
    }

    private static double Quantile(ReadOnlySpan<Component> components, double lower, double upper,
        double probability, double x)
    {
        const double tolerance = 1e-12;
        double lo = lower, hi = upper;
        for (int i = 0; i < 8 && hi - lo > tolerance; i++)
        {
            double error = Evaluate(components, x, out double density) - probability;
            if (error < 0.0) lo = x;
            else hi = x;
            double correction = error / density;
            if (Math.Abs(correction) <= tolerance)
            {
                // Tighten the other side too. A flat CDF or a rounded zero residual
                // alone cannot certify the position of the quantile.
                double probe = error < 0.0 ? Math.Min(hi, x + tolerance) : Math.Max(lo, x - tolerance);
                if (Evaluate(components, probe, out _) < probability) lo = probe;
                else hi = probe;
                break;
            }
            double next = x - correction;
            x = next > lo && next < hi ? next : (lo + hi) / 2.0;
        }

        // Preserve the original bisection grid, including its last midpoint before
        // exp/rounding. Newton bounds let us skip all CDF calls outside the bracket.
        while (upper - lower > tolerance)
        {
            double mid = (lower + upper) / 2.0;
            if (mid <= lo || (mid < hi && Evaluate(components, mid, out _) < probability))
                lower = mid;
            else
                upper = mid;
        }
        return Math.Exp((lower + upper) / 2.0);
    }

    private static double Evaluate(ReadOnlySpan<Component> components, double x, out double density)
    {
        double cdf = 0.0;
        density = 0.0;
        foreach (ref readonly var c in components)
        {
            double z = (x - c.Mean) / c.Sd;
            cdf += c.Weight * NormalCdf(z, out double pdf);
            density += c.Weight * pdf / c.Sd;
        }
        return cdf;
    }

    private static double NormalCdf(double z, out double pdf)
    {
        // Cody's rational Chebyshev approximations for erf and erfc. Reuse the
        // exponential for the Newton derivative and retain the original tail cutoff.
        double abs = Math.Abs(z);
        if (abs >= 9.0)
        {
            pdf = 0.0;
            return z < 0.0 ? 0.0 : 1.0;
        }
        double exp = Math.Exp(-0.5 * z * z);
        pdf = exp * 0.39894228040143267794;
        double y = abs * 0.70710678118654752440;
        double t = 0.5 * z * z;
        if (y <= 0.46875)
        {
            double a = (((0.185777706184603153 * t + 3.16112374387056560) * t
                + 113.864154151050156) * t + 377.485237685302021) * t + 3209.37758913846947;
            double b = (((t + 23.6012909523441209) * t + 244.024637934444173) * t
                + 1282.61652607737228) * t + 2844.23683343917062;
            return 0.5 + z * 0.35355339059327376220 * (a / b);
        }
        double tail;
        if (y <= 4.0)
        {
            double c = (((((((2.15311535474403846e-8 * y + 0.564188496988670089) * y
                + 8.88314979438837594) * y + 66.1191906371416295) * y + 298.635138197400131) * y
                + 881.952221241769090) * y + 1712.04761263407058) * y + 2051.07837782607147) * y
                + 1230.33935479799725;
            double d = (((((((y + 15.7449261107098347) * y + 117.693950891312499) * y
                + 537.181101862009858) * y + 1621.38957456669019) * y + 3290.79923573345963) * y
                + 4362.61909014324716) * y + 3439.36767414372164) * y + 1230.33935480374942;
            tail = 0.5 * exp * (c / d);
        }
        else
        {
            double r = 1.0 / t;
            double p = ((((0.0163153871373020978 * r + 0.305326634961232344) * r
                + 0.360344899949804439) * r + 0.125781726111229246) * r
                + 0.0160837851487422766) * r + 0.000658749161529837803;
            double q = ((((r + 2.56852019228982242) * r + 1.87295284992346047) * r
                + 0.527905102951428412) * r + 0.0605183413124413191) * r + 0.00233520497626869185;
            tail = 0.5 * exp * (0.56418958354775628695 - r * (p / q)) / y;
        }
        return z < 0.0 ? tail : 1.0 - tail;
    }
}
