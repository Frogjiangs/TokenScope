using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

/// <summary>How often a pool was reset: the same number for every provider, on the overview and on its own page.</summary>
internal static class QuotaResetSpecs
{
    private static readonly DateTimeOffset At = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly OverviewQuery Day = new("quota-history", TimeZoneInfo.Utc);

    public static Task RunAsync()
    {
        var wrong = new List<string>();
        DateTimeOffset first = At.AddHours(-10), next = first.AddHours(5);
        Count("a reading without a reset time is no reset", 0,
            P(first, -60, 10), P(null, -55, 12), P(first, -50, 14));
        Count("a reset seen only long afterwards still counts", 1,
            P(first, -60, 40), P(next.AddHours(3), 420, 30, "gap"));
        Count("an early reset counts when it is read", 1,
            P(first, -180, 60), P(next, -175, 0), P(next, -170, 2));
        Count("a reset time a few seconds off is the same one", 0,
            P(first, -60, 10), P(first.AddSeconds(3), -55, 12), P(first.AddSeconds(-2), -50, 14), P(first.AddSeconds(1), -45, 15));
        Count("two readings of the new round are one reset", 1,
            P(first, -5, 80), P(next, 1, 0), P(next.AddSeconds(2), 2, 1));
        Count("a round that starts late is not a second reset", 1,
            P(first, -5, 80), P(null, 1, 0), P(null, 30, 0), P(next.AddHours(1), 60, 2));
        Count("the old reset time read once more is not a second reset", 1,
            P(first, -5, 80), P(first, 1, 80), P(next, 6, 0));
        // OpenAI and Google move the reset time of an unused window on with every reading.
        Count("an unused window that moves on is no reset", 0,
            [.. Enumerable.Range(0, 12).Select(n => P(first.AddMinutes(20 * n), -300 + 20 * n, 0)), P(first.AddMinutes(225), -75, 4)]);
        Count("a round filled up before its end counts once", 1,
            P(first, -200, 90), P(first, -190, 100), P(first, -185, 0), P(first, -175, 0), P(first, -160, 1), P(first, -100, 6));
        Count("one low reading does not fill a round up", 0,
            P(first, -200, 50), P(first, -195, 10), P(first, -190, 50), P(first, -150, 51));
        Count("a fall that has only just been read is not yet a reset", 0,
            P(first, -200, 80), P(first, -195, 3), P(first, -190, 3));
        // The clock of the provider can be a little ahead, and an idle Claude pool names no reset time.
        Count("a reset read a moment before its time counts once", 1,
            P(first, -5, 80), P(null, -1, 0), P(null, 4, 0), P(null, 30, 0), P(next.AddHours(1), 60, 2));
        Count("a round filled up early and ended later was reset twice", 2,
            P(first, -200, 90), P(first, -185, 0), P(first, -160, 2), P(first, -5, 20), P(next, 1, 0), P(next, 30, 1));
        if (wrong.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, wrong));
        return Task.CompletedTask;

        void Count(string what, int expected, params OverviewPoint[] points) => wrong.AddRange(Miscounted(what, expected, points));

        OverviewPoint P(DateTimeOffset? reset, int minutes, double used, string? gap = null) =>
            new(first.AddMinutes(minutes), used, reset, gap);
    }

    /// <summary>The OpenAI page reads the history itself; the overview draws the same history.</summary>
    public static async Task OpenAiPageAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-resets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var now = DateTimeOffset.UtcNow;
            DateTimeOffset first = now.AddHours(-12), next = first.AddDays(7);
            var scope = TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "resets@example.test")!;
            // The computer was off when the week ended. Afterwards more was used than before, so nothing fell to zero.
            (double Minutes, double Used, DateTimeOffset Reset)[] readings =
                [(-90, 20, first), (-60, 21, first.AddSeconds(2)), (300, 34, next), (301, 35, next.AddSeconds(1)), (400, 40, next)];
            await repository.StoreQuotaSamplesV12Async([.. readings.Select((r, n) => TelemetryRepository.CreateQuotaEnvelopeV12(
                new QuotaSampleWrite("reset-" + n, "codex", null, first.AddMinutes(r.Minutes),
                    new QuotaWindow("primary", r.Used, 10_080, r.Reset, "pro", ProvenanceGrade.OfficialLive)
                        { Source = QuotaSources.CodexAppServerV2, FetchedAt = first.AddMinutes(r.Minutes) }), scope))]);
            var history = await repository.GetQuotaHistoryAsync(1);
            var overview = OverviewUsageProjector.Build(Day, now, OverviewLedger.Missing, OverviewLedger.Missing, OverviewT3.Missing,
                new([], LocalDashboardHost.OpenAiLines(history, now.AddDays(-1), now))).Overview.QuotaHistory.Single(l => l.Provider == "openai");
            if (history.Points.Count != 5 || history.ResetEvents is not [{ BeforeUsedPercent: 21, AfterUsedPercent: 34 } reset]
                || overview.Points.Where(p => p.Reset).Select(p => p.At).SingleOrDefault() != reset.ObservedAt
                || overview.Pool?.WindowSeconds != 604_800)
                throw new InvalidOperationException($"{history.ResetEvents.Count} resets on the OpenAI page, "
                    + $"{overview.Points.Count(p => p.Reset)} on the overview, {history.Points.Count} readings.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static List<string> Miscounted(string what, int expected, OverviewPoint[] points)
    {
        var wrong = new List<string>();
        foreach (var provider in new[] { "openai", "anthropic", "google" })
        {
            var views = OverviewUsageProjector.Build(Day, At, OverviewLedger.Missing, OverviewLedger.Missing,
                OverviewT3.Missing, new([], [new OverviewLine(provider, "scope", "pool", points, [])]));
            var shown = views.Overview.QuotaHistory.Single(line => line.PoolKey == "pool").Points;
            var counted = shown.Count(p => p.Reset);
            if (counted != expected) wrong.Add($"{provider}: {what}; {expected} expected, {counted} counted.");
        }
        return wrong;
    }
}
