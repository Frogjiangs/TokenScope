using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

internal static class OpenAiProjectionSpecs
{
    private const string Owner = "mix";
    private const string Sol = "gpt-6.2-sol";

    public static async Task RunAsync()
    {
        var failures = new List<string>();
        void Check(bool ok, string detail) { if (!ok) failures.Add(detail); }

        ForecastWindow Window(DateTimeOffset at, DateTimeOffset reset, double used = 30, int minutes = 10080) =>
            new("primary", minutes, "codex", at, at, reset, used, 100 - used,
                new Estimate(100 - used, 99 - used, 101 - used), new("round", ""), "active", new(0, "fresh", []))
            { AccountKeySource = "codex_account_id", Plan = "pro", AccountKey = Owner, WindowKey = "preview" };
        var baseline = new CodexCapacity([new(Sol, null, null, "fixture")], "fixture");
        OpenAiPerModelCalibration? Projection(DateTimeOffset now, DateTimeOffset reset, bool prior, bool plateau = false)
        {
            var ticks = Enumerable.Range(0, 11).Select(i => {
                var at = now.AddMinutes(i - 12);
                return new ForecastReading(at, at, reset, 20 + i, "codex_rollout", Owner, HasNativeAccountId: true);
            }).ToArray();
            ForecastCall Call(DateTimeOffset at, string tier, DateTimeOffset end) =>
                new(at, Sol, tier, 1_000_000, 0, 0, 0, 1_000_000,
                    Account: Owner, PairedReset: end) { HasNativeAccountId = true };
            var paid = ticks.Skip(1).Select(r => Call(r.At.AddSeconds(-10), "ultrafast", reset)).ToList();
            if (plateau)
            {
                // 30 plan units and $0.75 of API at this tier, less than a
                // single point. This confirmed call updates mix, not slope.
                paid.Add(Call(now.AddSeconds(-40), "ultrafast", reset) with
                    { Input = 100_000, CacheWrite = 100_000, Tokens = 100_000 });
                ticks = [.. ticks, ticks[^1] with { At = now, Fetched = now }];
            }
            if (prior) paid.AddRange(Enumerable.Range(1, 50).Select(i =>
                Call(reset.AddDays(-7).AddMinutes(-i), "standard", reset.AddDays(-7))));
            return OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(new(ticks, paid, [], []), Window(now, reset), now);
        }
        var at = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var live = Window(at, at.AddDays(4));
        var known = Projection(at, at.AddDays(4), true);
        var projected = known is { } k ? OverviewHeroEstimates.WithModelEstimates(baseline, live, k, at).Models[0].Metered : null;
        Check(projected is { FullTokens: 100_000_000, ApiRefRoundUsd: 600, UsdPerMillion: 6 },
            $"This round's 10 ultrafast calls borrowed 50 standard calls: {projected}.");
        var updated = Projection(at, at.AddDays(4), true, plateau: true);
        Check(updated is { Sol62UsdPerM: > 6.0148m and < 6.0149m, Sol62RoundUsd: > 601.48m and < 601.49m },
            $"A verified call between meter steps disappeared from the model mix: {updated?.Sol62UsdPerM}.");
        var cut = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);
        var reset = cut.AddDays(2);
        var before = Projection(cut.AddSeconds(-1), reset, false);
        var after = Projection(cut, reset, false);
        Check(before?.Sol62UsdPerM == 6 && after?.Sol62UsdPerM == 12,
            $"The live API projection did not switch cards: {before?.Sol62UsdPerM} -> {after?.Sol62UsdPerM}.");
        var root = Directory.CreateTempSubdirectory("meter-preview-");
        try
        {
            async Task<HeroOpenAiColumn> Read(ForecastWindow w, CodexCapacity? raw, OpenAiPerModelCalibration? fit = null)
            {
                var seen = w.ObservedAt!.Value;
                var lead = new QuotaWindowStatus("primary", w.UsedPercent!.Value, w.WindowMinutes, w.ResetsAt, "pro",
                    "codex_jsonl", seen, seen, false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = Owner };
                return (await OverviewHeroEstimates.BuildAsync(seen, null, raw is null ? null : w, raw, lead, root.FullName,
                    null, null, null, null, new SnapshotRevisionTracker("mix"), OverviewT3.Missing, default, openAiFit: fit)).Openai;
            }
            var old = await Read(Window(cut.AddSeconds(-1), reset), baseline, before);
            var cold = await Read(Window(cut, reset), null);
            Check(old.Models.Length == 1 && cold.Models.Length == 0, "A cold glance crossed the API schedule change.");
            var current = await Read(Window(cut, reset), baseline, after);
            Check(current.Models.Length == 1, "A valid new card was not admitted.");
            var empty = await Read(Window(cut, reset), baseline);
            Check(empty.Models.Length == 0 && (await Read(Window(cut, reset), null)).Models.Length == 0,
                "A completed empty fit was replaced by a cached quote.");
            var fractional = Window(cut, reset, 0.15);
            var hero = await Read(fractional, baseline, after);
            var detail = OverviewHeroEstimates.WithModelEstimates(baseline, fractional, after!.Value, cut).Models[0].Metered;
            Check(hero.RemainingPercent == 99.9 && detail?.RemainingPercent == 99.9,
                $"Tenths differ from the browser: {hero.RemainingPercent}, {detail?.RemainingPercent}.");
        }
        finally { root.Delete(recursive: true); }
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(" | ", failures));
    }
}
