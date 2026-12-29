using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// The official polls of one login are one line. A poll that was stored without a series is a line of its own, and when it
/// is of the same login it proves that nothing changed around it. On 12-15 a single one cut the line of thirty days and
/// left ten minutes blank. All readings here are made up.
/// </summary>
internal static class QuotaHistorySeriesBreakSpecs
{
    /// <param name="Login">Null: nothing says whose the poll is.</param>
    /// <param name="Series">Null: it was stored without a series.</param>
    /// <param name="Next">It is of the round after the first one.</param>
    private sealed record Poll(int Minute, int Used, string? Login = "fixture-A", char? Series = 'a', bool Next = false);

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-series-break-");
        try
        {
            var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60).AddMinutes(-60);
            var end = start.AddMinutes(50);
            string At(DateTimeOffset at) => (at - start).TotalMinutes.ToString("0", CultureInfo.InvariantCulture);

            async Task<QuotaHistorySnapshot> ReadAsync(string name, Poll[] polls)
            {
                var db = new TelemetryRepository(Path.Combine(root.FullName, name + ".db"));
                await db.InitializeAsync(runAccountingQualityDiagnostic: false);
                foreach (var poll in polls)
                {
                    var at = start.AddMinutes(poll.Minute);
                    var primary = new { usedPercent = poll.Used, windowDurationMins = 10080, resetsAt = start.AddDays(poll.Next ? 7 : 2).ToUnixTimeSeconds() };
                    var json = JsonSerializer.Serialize(new
                    {
                        accountId = poll.Login ?? "fixture-A",
                        rateLimitsByLimitId = new { codex = new { planType = "pro", primary, secondary = (object?)null } },
                        rateLimits = new { limitId = "premium", planType = "pro", primary }
                    });
                    var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
                    var found = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at) with
                    {
                        AccountScopeHash = poll.Series is { } series ? new string(series, 64) : null,
                        AccountScopeProvenance = poll.Series is null ? null : TelemetryRepository.AccountReadEmailScopeSourceV12,
                        RateLimitObservations = native.Observations, RateLimitAccountLinks = poll.Login is null ? [] : native.AccountLinks
                    };
                    await new CodexQuotaCollector(db, _ => Task.FromResult(found)).CollectOnceAsync();
                }
                var history = await QuotaHistoryOwnerSpecs.ReadAsync(db, 1, end);
                Require(history.Points.Count == polls.Length, $"{name}: {history.Points.Count} of {polls.Length} readings are left");
                return history;
            }

            // The runs of each line, and where the overview breaks one or marks a reset.
            async Task<string> LinesAsync(string name, params Poll[] polls)
            {
                var history = await ReadAsync(name, polls);
                var runs = history.AccountRuns!.OrderBy(r => r.SeriesKey is null).ThenBy(r => r.From)
                    .Select(r => (r.SeriesKey is null ? "without " : "series ") + At(r.From) + "-" + At(r.Through)
                        + string.Concat(r.ResetTimes.Select(t => " reset " + At(t))));
                var points = LocalDashboardHost.OpenAiLines(history, start.AddHours(-1), end).SelectMany(l => l.Points).ToArray();
                return string.Join(", ", runs) + string.Concat(points.Where(p => p.Gap == "gap").Select(p => "; gap " + At(p.At)))
                    + string.Concat(points.Where(p => p.Reset).Select(p => "; reset " + At(p.At)));
            }

            var failures = new List<string>();
            async Task Expect(string name, string expected, params Poll[] polls)
            {
                var found = await LinesAsync(name, polls);
                if (found != expected) failures.Add($"{name}: [{found}] instead of [{expected}]");
            }

            await Expect("same-login", "series 0-20, without 10-10",
                new(0, 40), new(5, 41), new(10, 41, Series: null), new(15, 41), new(20, 42));
            await Expect("several", "series 0-30, without 10-25",
                new(0, 40), new(5, 41), new(10, 41, Series: null), new(15, 42, Series: null), new(20, 42), new(25, 42, Series: null), new(30, 43));
            await Expect("other-way", "series 10-10, without 0-20",
                new(0, 40, Series: null), new(5, 41, Series: null), new(10, 41), new(15, 41, Series: null), new(20, 42, Series: null));
            // Read apart, neither half knows that the round has changed in between, and the reset is lost from the page.
            await Expect("reset", "series 0-20 reset 15, without 10-10; reset 15",
                new(0, 80), new(5, 80), new(10, 80, Series: null), new(15, 1, Next: true), new(20, 1, Next: true));

            // Whose it is decides. Another login, or one that nobody knows, still ends the line on both sides of it.
            await Expect("other-login", "series 0-5, series 15-20, without 10-10; gap 15",
                new(0, 40), new(5, 41), new(10, 41, "fixture-B", null), new(15, 41), new(20, 42));
            await Expect("unknown-login", "series 0-5, series 15-20; gap 15",
                new(0, 40), new(5, 41), new(10, 41, null, null), new(15, 41), new(20, 42));
            await Expect("other-login-reset", "series 0-5, series 15-20, without 10-10; gap 15",
                new(0, 80), new(5, 80), new(10, 1, "fixture-B", null, Next: true), new(15, 80), new(20, 80));
            // And a line that is another series is no part of this one, whoever it is of.
            var moved = await ReadAsync("other-series", [new(0, 40), new(5, 41), new(10, 41, Series: 'b'), new(15, 41), new(20, 42)]);
            if (moved.AccountRuns!.Any(r => r.From < start.AddMinutes(10) && r.Through > start.AddMinutes(10)))
                failures.Add("other-series: a run goes on across another series");
            Require(failures.Count == 0, string.Join("\n", failures));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
