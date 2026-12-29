namespace TokenScope.Core.Forecast;

internal readonly record struct ModelBetaPosterior(
    double LogMean,
    double LogVar,
    double CombinedLogRateVar,
    double OwnPoints,
    bool HasOrthogonalEvidence);

internal readonly record struct HierarchicalGlsResult(
    double Theta,
    double LogThetaVar,
    Dictionary<string, ModelBetaPosterior> Betas,
    Func<NormalizedStep, StepPrediction>? Predict = null);

internal readonly record struct StepPrediction(double Mean, double Variance)
{
    public bool Contains(double points) =>
        Math.Abs(points - Mean) <= UnifiedForecastEngine.Z90 * Math.Sqrt(Variance);
}

/// <summary>
/// Layer 4: O(n) tridiagonal MA(1) Generalized Least Squares whitening + Hierarchical
/// Empirical-Bayes MAP (shared pool burn rate theta + shrunk model multipliers beta_m -> 1)
/// + local MA(1) boundary-dipole variance refinement for transient reservation spikes
/// + exact Laplace posterior covariance for calibrated 90% confidence intervals.
/// </summary>
internal static class HierarchicalGlsPoolSolver
{
    private const double HuberK = 2.8;

    // One row of the MA(1) system. The two variance passes reuse its storage.
    private struct Row
    {
        public double Points, StartVar, EndVar, ZeroBonus, RelativeVar;
        public double Diag, Sub, Residual;
        public bool Adjacent;
    }

    public static HierarchicalGlsResult Solve(
        IReadOnlyList<NormalizedStep> steps,
        RegimePriorState? prior,
        IReadOnlyDictionary<string, double> modelPriorSigma,
        bool enablePrediction = false,
        double empiricalBoundaryVar = 0.0)
    {
        double empBVar = BocpdRegimeTracker.EffectiveBoundaryVariance(empiricalBoundaryVar);
        int n = steps.Count;
        var models = CollectModels(steps);
        int mCount = models.Length;
        int pDim = 1 + mCount; // param 0 = log(theta), params 1..M = delta_m = log(beta_m)
        int entries = checked(n * mCount);
        Span<double> x = entries <= 256 ? stackalloc double[entries] : new double[entries];
        Span<Row> rows = n <= 64 ? stackalloc Row[n] : new Row[n];
        double points = 0.0, usd = 0.0;
        NormalizedStep? previous = null;
        for (int i = 0; i < n; i++)
        {
            var s = steps[i];
            points += s.DeltaPoints;
            usd += s.TotalUsd;
            for (int m = 0; m < mCount; m++)
                s.ModelUsd.TryGetValue(models[m], out x[i * mCount + m]);

            // Dropping a glitch breaks adjacency even when the run id is unchanged.
            rows[i] = new Row
            {
                Points = s.DeltaPoints,
                Adjacent = previous is not null && previous.RunId == s.RunId
                    && previous.ToAt == s.FromAt && !s.FromExactZero,
                StartVar = BocpdRegimeTracker.BoundaryVariance(s.StepPrev, s.FromExactZero, empBVar),
                EndVar = BocpdRegimeTracker.BoundaryVariance(s.StepCurr, false, empBVar),
                ZeroBonus = s.HalfStepAdjusted ? s.StepCurr * s.StepCurr / 8.0 : 0.0,
                RelativeVar = (0.03 * s.DeltaPoints) * (0.03 * s.DeltaPoints)
            };
            previous = s;
        }

        // Prior means & precisions for phi = [logTheta, delta_1, ..., delta_M]
        Span<double> vectors = pDim <= 8 ? stackalloc double[4 * pDim] : new double[4 * pDim];
        var priorMean = vectors[..pDim];
        var priorPrec = vectors.Slice(pDim, pDim);
        var phi = vectors.Slice(2 * pDim, pDim);
        var wJ = vectors[(3 * pDim)..];
        double logThetaInit = Math.Log(Math.Clamp(points / Math.Max(1e-6, usd), 1e-5, 100.0));
        bool useThetaPrior = prior is not null && !prior.ThetaUninformative;
        priorMean[0] = useThetaPrior ? prior!.LogThetaMean : logThetaInit;
        priorPrec[0] = useThetaPrior ? 1.0 / Math.Max(1e-4, prior!.LogThetaVar) : 1e-4;
        phi[0] = n == 0 ? priorMean[0] : logThetaInit;
        for (int m = 0; m < mCount; m++)
        {
            if (prior is not null && prior.LogBetaByModel.TryGetValue(models[m], out var bv))
            {
                priorMean[1 + m] = bv.Mean;
                priorPrec[1 + m] = 1.0 / Math.Max(1e-4, bv.Var);
            }
            else
            {
                double sig = modelPriorSigma.GetValueOrDefault(models[m], UnifiedRateCardRegistry.ExactOfficialPriorLogSigma);
                priorMean[1 + m] = 0.0;
                priorPrec[1 + m] = 1.0 / (sig * sig);
            }
            phi[1 + m] = priorMean[1 + m];
        }

        int square = checked(pDim * pDim);
        Span<double> h = pDim <= 8 ? stackalloc double[square] : new double[square];
        Span<double> factor = pDim <= 8 ? stackalloc double[square] : new double[square];

        // Pass 1: Nominal MA(1) quantization GLS.
        double wRes = RunGaussNewton(rows, x, priorMean, priorPrec, phi, h, factor, wJ, maxIter: 10);

        // Pass 2: a transient spike at a shared boundary creates opposite residuals.
        // Refine both incident variances together to preserve telescoping cancellation.
        bool refinedBoundary = false;
        for (int k = 1; k < n; k++)
        {
            if (!rows[k].Adjacent) continue;
            double dipoleSq = -rows[k - 1].Residual * rows[k].Residual;
            if (dipoleSq > 1.5 * rows[k].StartVar)
            {
                double vBound = Math.Min(2.0, dipoleSq);
                if (vBound > rows[k - 1].EndVar)
                {
                    rows[k - 1].EndVar = vBound;
                    rows[k].StartVar = vBound;
                    refinedBoundary = true;
                }
            }
        }

        if (refinedBoundary)
        {
            double lastResidual = rows[^1].Residual;
            if (lastResidual > steps[^1].StepCurr)
            {
                double endpointHedge = Math.Min(1.0, 0.5 * lastResidual * lastResidual);
                if (endpointHedge > rows[^1].EndVar) rows[^1].EndVar = endpointHedge;
            }
            wRes = RunGaussNewton(rows, x, priorMean, priorPrec, phi, h, factor, wJ, maxIter: 6);
        }

        // Exact Laplace posterior covariance. The final H buffer can now hold H^{-1}.
        bool hasCov = InvertSpd(h, factor, pDim);
        var cov = h;
        double logThetaVar = hasCov ? Math.Clamp(cov[0], 1e-5, 2.0) : 0.25;
        double finalTheta = Math.Exp(phi[0]);
        var betas = new Dictionary<string, ModelBetaPosterior>(mCount, StringComparer.Ordinal);
        for (int m = 0; m < mCount; m++)
        {
            int k = 1 + m;
            double bMean = phi[k];
            double bVar = hasCov ? Math.Clamp(cov[k * pDim + k], 1e-5, 4.0) : 0.25;
            double combVar = hasCov
                ? Math.Clamp(cov[0] + cov[k * pDim + k] + 2.0 * cov[k], 1e-5, 4.0)
                : logThetaVar + bVar;
            double priorVar = 1.0 / priorPrec[k];
            // Under Pseudo-Huber prior on delta_m, effective prior curvature at phi[k] is
            // priorPrec[k] / (1 + (diff/delta0)^2)^(3/2) <= priorPrec[k]. Test orthogonal data
            // information directly: (1 / bVar) - effPriorPrec >= 0.25 * priorPrec[k], which reduces
            // identically to bVar <= 0.80 * priorVar when diff = 0 and remains exact when |diff| > 0.
            double diffK = bMean - priorMean[k];
            double delta0SqK = 2.25 / Math.Max(1e-6, priorPrec[k]);
            double invRootK = 1.0 / Math.Sqrt(1.0 + (diffK * diffK) / delta0SqK);
            double effPriorPrecK = priorPrec[k] * invRootK * invRootK * invRootK;
            double dataOrthoPrec = (1.0 / Math.Max(1e-9, bVar)) - effPriorPrecK;
            double ownPts = 0.0;
            double rate = finalTheta * Math.Exp(bMean);
            for (int i = 0; i < n; i++)
                ownPts += rate * x[i * mCount + m];
            bool ortho = bVar <= 0.80 * priorVar || dataOrthoPrec >= 0.25 * priorPrec[k] || mCount == 1;
            betas[models[m]] = new ModelBetaPosterior(bMean, bVar, combVar, ownPts, ortho);
        }

        if (!enablePrediction || !hasCov)
            return new HierarchicalGlsResult(finalTheta, logThetaVar, betas);

        // Only the final whitened row is needed to append a new observation.
        var predict = CreatePredictor(previous, prior, modelPriorSigma, models, finalTheta,
            phi.ToArray(), cov.ToArray(), n == 0 ? default : rows[^1], wRes, wJ.ToArray(), empBVar);
        return new HierarchicalGlsResult(finalTheta, logThetaVar, betas, predict);
    }

    private static string[] CollectModels(IReadOnlyList<NormalizedStep> steps)
    {
        string? first = null, second = null;
        HashSet<string>? many = null;
        for (int i = 0; i < steps.Count; i++)
        {
            foreach (var (model, _) in steps[i].ModelUsd)
            {
                if (model == first || model == second) continue;
                if (first is null) first = model;
                else if (second is null) second = model;
                else (many ??= new HashSet<string>(StringComparer.Ordinal) { first, second }).Add(model);
            }
        }
        if (many is not null)
        {
            var models = many.ToArray();
            Array.Sort(models, StringComparer.Ordinal);
            return models;
        }
        if (first is null) return [];
        if (second is null) return [first];
        return string.CompareOrdinal(first, second) < 0 ? [first, second] : [second, first];
    }

    private static Func<NormalizedStep, StepPrediction> CreatePredictor(
        NormalizedStep? last, RegimePriorState? prior, IReadOnlyDictionary<string, double> modelPriorSigma,
        string[] models, double finalTheta, double[] phi, double[] cov, Row boundary, double wRes, double[] wJ,
        double empBVar = 0.0)
    {
        int pDim = phi.Length;
        return Predict;

        StepPrediction Predict(NormalizedStep next)
        {
            // One-step predictive distribution, conditional on the fitted prefix only.
            // J Cov(phi) J' includes the theta/beta and between-model cross terms, so
            // a known mix can be predictable even when its individual prices are not.
            Span<double> gradient = pDim <= 8 ? stackalloc double[pDim] : new double[pDim];
            gradient.Clear();
            double extraVar = 0.0;
            foreach (var (model, usd) in next.ModelUsd)
            {
                int m = Array.BinarySearch(models, model, StringComparer.Ordinal);
                if (m >= 0)
                {
                    gradient[1 + m] = finalTheta * Math.Exp(phi[1 + m]) * usd;
                    gradient[0] += gradient[1 + m];
                }
                else
                {
                    double sigma = modelPriorSigma.GetValueOrDefault(model, UnifiedRateCardRegistry.ExactOfficialPriorLogSigma);
                    var (mean, variance) = prior?.LogBetaByModel.GetValueOrDefault(model, (0.0, sigma * sigma))
                        ?? (0.0, sigma * sigma);
                    double contribution = finalTheta * Math.Exp(mean) * usd;
                    gradient[0] += contribution;
                    extraVar += contribution * contribution * variance;
                }
            }

            double expected = gradient[0];
            double processVariance = BocpdRegimeTracker.ProcessVariance(expected);
            double start = BocpdRegimeTracker.BoundaryVariance(next.StepPrev, next.FromExactZero, empBVar);
            if (last is not null && !next.FromExactZero && last.RunId == next.RunId && last.ToAt == next.FromAt)
            {
                // Append one row of the same bidiagonal Cholesky factor. The shared
                // boundary enters with opposite signs. A gap or skipped step breaks it.
                double sub = -boundary.EndVar / boundary.Diag;
                expected += sub * wRes;
                start = boundary.EndVar - sub * sub;
                for (int k = 0; k < pDim; k++)
                    gradient[k] -= sub * wJ[k];
            }
            double varianceNext = start + BocpdRegimeTracker.BoundaryVariance(next.StepCurr, false, empBVar) + extraVar + processVariance
                + (next.HalfStepAdjusted ? next.StepCurr * next.StepCurr / 8.0 : 0.0);
            for (int a = 0; a < pDim; a++)
                for (int b = 0; b < pDim; b++)
                    varianceNext += gradient[a] * cov[a * pDim + b] * gradient[b];
            return new StepPrediction(expected, Math.Max(1e-4, varianceNext));
        }
    }

    private static double RunGaussNewton(
        Span<Row> rows, ReadOnlySpan<double> x, ReadOnlySpan<double> priorMean, ReadOnlySpan<double> priorPrec,
        Span<double> phi, Span<double> h, Span<double> factor, Span<double> wJ, int maxIter)
    {
        int pDim = phi.Length;
        // Bidiagonal Cholesky factor of the tridiagonal MA(1) covariance R = L L^T.
        for (int i = 0; i < rows.Length; i++)
        {
            ref var row = ref rows[i];
            double rDiag = Math.Max(1e-4, row.StartVar + row.EndVar + row.ZeroBonus + row.RelativeVar);
            double rSub = row.Adjacent ? -row.StartVar : 0.0;
            if (rSub == 0.0)
            {
                row.Sub = 0.0;
                row.Diag = Math.Sqrt(rDiag);
            }
            else
            {
                row.Sub = rSub / rows[i - 1].Diag;
                row.Diag = Math.Sqrt(Math.Max(1e-5, rDiag - row.Sub * row.Sub));
            }
        }

        // The right-hand side becomes the update after the two triangular solves.
        Span<double> step = pDim <= 8 ? stackalloc double[pDim] : new double[pDim];
        Span<double> rates = pDim <= 8 ? stackalloc double[pDim - 1] : new double[pDim - 1];
        for (int iter = 0; ; iter++)
        {
            double wRes = EvaluateCurvature(rows, x, priorMean, priorPrec, phi, h, step, rates, wJ);
            // Evaluate once more at the final phi, even after the iteration limit.
            if (iter == maxIter || !Cholesky(h, factor, pDim)) return wRes;
            SolveFactored(factor, step);
            double maxStep = 0.0;
            foreach (double delta in step) maxStep = Math.Max(maxStep, Math.Abs(delta));
            double alpha = maxStep > 0.7 ? 0.7 / maxStep : 1.0;
            for (int k = 0; k < pDim; k++)
                phi[k] = Math.Clamp(phi[k] + alpha * step[k], k == 0 ? -12.0 : -3.5, k == 0 ? 5.0 : 3.5);

            if (maxStep < 1e-6)
                return EvaluateCurvature(rows, x, priorMean, priorPrec, phi, h, step, rates, wJ);
        }
    }

    private static double EvaluateCurvature(
        Span<Row> rows, ReadOnlySpan<double> x, ReadOnlySpan<double> priorMean, ReadOnlySpan<double> priorPrec,
        ReadOnlySpan<double> phi, Span<double> h, Span<double> g, Span<double> rates, Span<double> wJ)
    {
        int pDim = phi.Length;
        double theta = Math.Exp(phi[0]);
        for (int m = 0; m < rates.Length; m++)
            rates[m] = theta * Math.Exp(phi[1 + m]);

        // Forward substitution needs only the previous row. Accumulate in observation
        // order so each entry of J'WJ and J'Wr has the same sequence of additions.
        double wRes = 0.0;
        if (rates.Length == 1)
        {
            // For one model both Jacobian columns equal the prediction, also after
            // whitening. Only the separate priors below distinguish the parameters.
            double rate = rates[0], jac = 0.0, information = 0.0, gradient = 0.0;
            for (int i = 0; i < rows.Length; i++)
            {
                ref var row = ref rows[i];
                double pred = rate * x[i];
                row.Residual = row.Points - pred;
                wRes = (row.Residual - row.Sub * wRes) / row.Diag;
                jac = (pred - row.Sub * jac) / row.Diag;
                double absR = Math.Abs(wRes);
                double weighted = (absR <= HuberK ? 1.0 : HuberK / absR) * jac;
                gradient += weighted * wRes;
                information += weighted * jac;
            }
            wJ[0] = wJ[1] = jac;
            g[0] = g[1] = gradient;
            h[0] = h[1] = h[2] = h[3] = information;
        }
        else
        {
            h.Clear();
            g.Clear();
            wJ.Clear();
            int offset = 0;
            foreach (ref var row in rows)
            {
                double pred = 0.0;
                for (int m = 0; m < rates.Length; m++)
                {
                    double contrib = rates[m] * x[offset++];
                    pred += contrib;
                    wJ[1 + m] = (contrib - row.Sub * wJ[1 + m]) / row.Diag;
                }
                wJ[0] = (pred - row.Sub * wJ[0]) / row.Diag;
                row.Residual = row.Points - pred;
                wRes = (row.Residual - row.Sub * wRes) / row.Diag;
                double absR = Math.Abs(wRes);
                double hw = absR <= HuberK ? 1.0 : HuberK / absR;
                for (int a = 0; a < pDim; a++)
                {
                    double jwa = hw * wJ[a];
                    g[a] += jwa * wRes;
                    for (int b = a; b < pDim; b++)
                        h[a * pDim + b] += jwa * wJ[b];
                }
            }
        }
        for (int a = 0; a < pDim; a++)
        {
            for (int b = 0; b < a; b++) h[a * pDim + b] = h[b * pDim + a];
            double diff = phi[a] - priorMean[a];
            if (a == 0)
            {
                h[0] += priorPrec[0];
                g[0] -= priorPrec[0] * diff;
            }
            else
            {
                // Strictly convex Pseudo-Huber prior on model log-multipliers delta_m:
                // behaves identically to Gaussian N(mu, sigma^2) near mu (preserving shrinkage on
                // small/noisy samples) while smoothly transitioning to linear tails when real
                // orthogonal evidence proves a large rate-card divergence (e.g. 2.5x quota weight).
                double delta0Sq = 2.25 / Math.Max(1e-6, priorPrec[a]); // (1.5 * sigma)^2
                double invRoot = 1.0 / Math.Sqrt(1.0 + (diff * diff) / delta0Sq);
                h[a * pDim + a] += priorPrec[a] * invRoot * invRoot * invRoot;
                g[a] -= priorPrec[a] * diff * invRoot;
            }
        }
        return wRes;
    }

    private static void SolveFactored(ReadOnlySpan<double> l, Span<double> rhs)
    {
        int n = rhs.Length;
        for (int i = 0; i < n; i++)
        {
            double s = rhs[i];
            for (int j = 0; j < i; j++) s -= l[i * n + j] * rhs[j];
            rhs[i] = s / l[i * n + i];
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double s = rhs[i];
            for (int j = i + 1; j < n; j++) s -= l[j * n + i] * rhs[j];
            rhs[i] = s / l[i * n + i];
        }
    }

    private static bool InvertSpd(Span<double> h, Span<double> factor, int n)
    {
        if (!Cholesky(h, factor, n)) return false;
        Span<double> column = n <= 8 ? stackalloc double[n] : new double[n];
        for (int col = 0; col < n; col++)
        {
            column.Clear();
            column[col] = 1.0;
            SolveFactored(factor, column);
            for (int row = 0; row < n; row++) h[row * n + col] = column[row];
        }
        return true;
    }

    private static bool Cholesky(ReadOnlySpan<double> h, Span<double> l, int n)
    {
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double s = h[i * n + j];
                for (int k = 0; k < j; k++) s -= l[i * n + k] * l[j * n + k];
                if (i == j)
                {
                    if (s <= 1e-12) return false;
                    l[i * n + j] = Math.Sqrt(s);
                }
                else
                {
                    l[i * n + j] = s / l[j * n + j];
                }
            }
        }
        return true;
    }
}
