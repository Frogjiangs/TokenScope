using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;

// Fixed 10-minute synthetic OpenAI plan-unit ticks: rounded near-collinear columns must not be quoted,
// a negative fitted column pollutes its positive partner, and only independent columns yield prices.
internal static class OpenAiSeparationSpecs
{
    private static readonly DateTimeOffset Base = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly OpenAiPriceSample Astra = new(200m, 8m, 1_000_000m);
    private static readonly OpenAiPriceSample Sol = new(50m, 2m, 1_000_000m);
    private static readonly OpenAiPriceSample Other = new(50m, 2m, 1_000_000m);

    private static OpenAiQuotaJump[] Jumps(params (decimal Astra, decimal Sol, decimal Other)[] rows) =>
        [.. rows.Select((r, i) => new OpenAiQuotaJump(1.0, r.Astra, r.Sol, r.Other, Base.AddMinutes(10 * i)))];
    private static (decimal Astra, decimal Sol, decimal Other)[] Alternate(int pairs,
        (decimal Astra, decimal Sol, decimal Other) a, (decimal Astra, decimal Sol, decimal Other) b) =>
        [.. Enumerable.Range(0, pairs).SelectMany(_ => new[] { a, b })];
    private static OpenAiPerModelCalibration Fit(OpenAiQuotaJump[] jumps) =>
        OverviewHeroEstimates.FitOpenAiPerModelCalibration(jumps, jumps, Astra, Sol, Other);
    private static string Show(OpenAiPerModelCalibration f) =>
        $"Astra {f.Astra63RoundUsd?.ToString("F2") ?? "null"}/{f.AstraAmbiguous}, " +
        $"Sol {f.Sol62RoundUsd?.ToString("F2") ?? "null"}/{f.SolAmbiguous}, " +
        $"Other {f.OtherRoundUsd?.ToString("F2") ?? "null"}";
    private static void Check(List<string> failures, string name, OpenAiPerModelCalibration fit, bool ok, string expected)
    {
        if (!ok) failures.Add($"{name}: expected {expected}; got {Show(fit)}.");
    }

    internal static void Run()
    {
        var failures = new List<string>();

        // 10 ticks alternating (312,113,0)/(288,115,0): the apparent solution separates columns only below
        // whole-unit rounding precision, so neither column may be quoted.
        var rounded = Fit(Jumps(Alternate(5, (312m, 113m, 0m), (288m, 115m, 0m))));
        Check(failures, "rounded near-collinear columns", rounded,
            rounded.Astra63RoundUsd is null && rounded.Sol62RoundUsd is null && rounded.OtherRoundUsd is null
            && rounded.Ambiguous(CodexRateLedger.Astra63) && rounded.Ambiguous("gpt-6.2-sol"),
            "both columns unquoted and ambiguous");

        // Same data but an instrument resolving thousandths of a point:
        // this time the independent variation is visible.
        var fine = Fit(Jumps(Alternate(5, (312m, 113m, 0m), (288m, 115m, 0m)))
            .Select(j => j with { MeterStep = .001 }).ToArray());
        Check(failures, "finer source", fine, fine.Astra63RoundUsd > 0 && fine.Sol62RoundUsd > 0,
            "separable at the instrument's higher resolution");

        // 10 ticks alternating (312,115,0)/(288,112,0): one fitted column is negative, so the other positive
        // column is contaminated and cannot pass as a real measurement.
        var polluted = Fit(Jumps(Alternate(5, (312m, 115m, 0m), (288m, 112m, 0m))));
        Check(failures, "negative fitted column", polluted,
            polluted.Astra63RoundUsd is null && polluted.Sol62RoundUsd is null && polluted.OtherRoundUsd is null
            && polluted.Ambiguous(CodexRateLedger.Astra63) && polluted.Ambiguous("gpt-6.2-sol"),
            "both columns unquoted and ambiguous");

        // 5 pure-Astra ticks (575,0,0) then 6 alternating (0,160,160)/(0,155,150): Astra is independently
        // $2,300 while Sol and Other cannot be separated.
        (decimal Astra, decimal Sol, decimal Other)[] partialRows =
        [
            .. Enumerable.Repeat((Astra: 575m, Sol: 0m, Other: 0m), 5),
            .. Alternate(3, (0m, 160m, 160m), (0m, 155m, 150m))
        ];
        var partial = Fit(Jumps(partialRows));
        Check(failures, "independent Astra with confounded Sol/Other", partial,
            partial.Astra63RoundUsd is { } astra && Math.Abs(astra - 2300m) <= 0.01m
            && !partial.Ambiguous(CodexRateLedger.Astra63) && partial.Sol62RoundUsd is null
            && partial.OtherRoundUsd is null && partial.Ambiguous("gpt-6.2-sol"),
            "Astra $2,300 (unambiguous), Sol and Other unquoted with Sol ambiguous");

        // A single jump (500,0,0) with no other history cannot establish a model's whole-round rate.
        var lone = Fit(Jumps((500m, 0m, 0m)));
        Check(failures, "single jump with no history", lone,
            lone.Astra63RoundUsd is null && lone.Sol62RoundUsd is null && lone.OtherRoundUsd is null,
            "no quote without other history");

        if (failures.Count > 0)
            throw new InvalidOperationException("OpenAI separation specs failed: " + string.Join(" | ", failures));
    }
}
