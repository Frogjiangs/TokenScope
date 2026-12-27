using TokenScope.Core.Analytics;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

// The quota of Google is read anew within seconds of a start, the calls that moved it only by the first reading of T3.
internal static class T3LastTurnsGoogleSpecs
{
    private const string Gemini = "gemini-4-neon-xhigh";

    // One weekly round of 1,000 M tokens: ten a point. The program ends at 5 %, Antigravity goes on to 45 %, and the
    // next start has the calls up to 5 % beside a quota of 45 %.
    public static async Task NewQuotaIsNotPricedWithOldCallsAsync()
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-last-google-");
        try
        {
            var at = DateTimeOffset.UtcNow;
            var ended = at.AddHours(-5);
            var reset = at.AddDays(6);
            var revisions = new SnapshotRevisionTracker("start");
            var store = new AntigravityObservationStore(Path.Combine(folder.FullName, "ag"), revisions);
            void Quota(DateTimeOffset checkedAt, double used) => store.Apply(new([new(AntigravityObservationStore.SourceSlot(folder.FullName), null,
                [new("one", checkedAt, [new(new("Weekly", "Gemini Models", 604800), used, reset) { GeminiById = true }], [])])], []), default);
            AntigravityStepUsage Step(DateTimeOffset time, long tokens) => new("a", time, Gemini, tokens / 10, tokens * 8 / 10, tokens / 10);

            Quota(ended.AddHours(-3), 0);
            Quota(ended.AddMinutes(-90), 2.5);
            Quota(ended, 5);
            Quota(at.AddMinutes(-1), 45);
            AntigravityStepUsage[] old = [Step(ended.AddHours(-2), 25_000_000), Step(ended.AddMinutes(-1), 25_000_000)];
            AntigravityStepUsage[] all = [.. old, Step(at.AddHours(-3), 200_000_000), Step(at.AddMinutes(-2), 200_000_000)];

            var path = Path.Combine(folder.FullName, T3CodeAnalyticsService.LastTurnsFile);
            T3CodeAnalyticsService.WriteLastTurns(path, new([], true), old);
            var service = new T3CodeAnalyticsService([Path.Combine(folder.FullName, "t3")]) { KeepsLastTurns = true };
            service.StandInLastTurns(folder.FullName, revisions);

            async Task<HeroObservedWindow> Weekly(OverviewT3 turns, AntigravityStepUsage[] steps, DateTimeOffset? through = null) =>
                (await OverviewHeroEstimates.BuildAsync(at, null, null, null, null, null, null, null, null, store, revisions,
                    turns, default, steps, googleThrough: through)).Google.Windows.Single();
            var whole = await Weekly(new([], true), all);
            var start = await Weekly(service.OverviewTurns, service.AntigravityLedger.Steps, service.GoogleCallsThrough);
            Check(whole is { RoundTokens: 1_000_000_000, RemainingPercent: 55 }, "The example itself is wrong.");
            Check(start is { RoundTokens: 1_000_000_000, RemainingPercent: 55, LeftTokens: 550_000_000 },
                $"A round of 1,000,000,000 became {start.RoundTokens:N0} right after a start.");
            await service.RefreshOverviewTurnsAsync(revisions, default);
            Check(service.GoogleCallsThrough is null, "The sources have been read and the quota is still cut off.");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
