using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;

/// <summary>
/// Cold-start non-blocking guarantees for OverviewSnapshotService and repository
/// read paths, plus transient .claude.json read-failure preservation on OverviewSnapshot.
/// </summary>
internal static class ColdStartNonBlockingSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly OverviewQuery BootstrapUtc = new("bootstrap", TimeZoneInfo.Utc);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task ColdStartOverviewDoesNotBlockOnReadAheadAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var tracker = new SnapshotRevisionTracker("cold-start");
        var pendingReadAhead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;

        var service = new OverviewSnapshotService(
            tracker,
            (query, at, _) =>
            {
                Interlocked.Increment(ref readCount);
                var views = OverviewUsageProjector.Build(
                    query,
                    at,
                    new([new(at.AddMinutes(-5), "gpt-6.3-astra", 2_500)], [], true),
                    OverviewLedger.Missing,
                    OverviewT3.Missing,
                    new([], []));
                return Task.FromResult(new OverviewRead(views, new(at, null, null, null)));
            },
            stop.Token,
            startup: pendingReadAhead.Task);

        // First-screen bootstrap must publish real data without waiting on the 30 s read-ahead gate.
        _ = service.Get(BootstrapUtc);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (service.Rebuilding(BootstrapUtc) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10, stop.Token);
        }

        Check(!service.Rebuilding(BootstrapUtc),
            "Overview bootstrap rebuild stayed blocked behind the pending StartupReadAhead task.");
        var settled = service.Get(BootstrapUtc);
        Check(settled.RefreshState == "ready" && !settled.RefreshPending && Volatile.Read(ref readCount) >= 1,
            $"Expected ready overview snapshot while read-ahead is still running, got state={settled.RefreshState}, pending={settled.RefreshPending}, reads={readCount}.");
        Check(settled.Data.Views.Overview.Usage.Single(p => p.Period == "today").Parts.Sum(p => p.Exact) == 2_500,
            "Overview bootstrap snapshot missed live ledger usage during concurrent read-ahead.");
        Check(!pendingReadAhead.Task.IsCompleted,
            "The synthetic read-ahead task should still be running when the first screen finishes.");

        // On-demand range queries (quota-history / token-flow) must likewise complete without awaiting read-ahead.
        var rangeQuery = new OverviewQuery("token-flow", TimeZoneInfo.Utc, Range: "1h", Hours: 1, BucketSeconds: 60);
        using var rangeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var rangeSnapshot = await service.GetRangeAsync(rangeQuery, rangeTimeout.Token);
        Check(rangeSnapshot.RefreshState == "ready" && !rangeSnapshot.RefreshPending && !pendingReadAhead.Task.IsCompleted,
            $"On-demand range rebuild blocked behind read-ahead: state={rangeSnapshot.RefreshState}, pending={rangeSnapshot.RefreshPending}.");
        Console.WriteLine("PASS cold start overview rebuild does not block on pending read-ahead");
    }

    public static Task TransientClaudeNullPreservesLastFigureAsync()
    {
        var tracker = new SnapshotRevisionTracker("claude-null");
        var fence = tracker.Capture();
        var at = Start;
        var balance = new OverviewBalance(
            "anthropic",
            "S",
            "school",
            "week",
            null,
            at,
            at.AddDays(3),
            30,
            70,
            null,
            null,
            ["opus"],
            "active",
            "native",
            at.AddHours(1),
            [])
        {
            Owner = "school-owner",
            Pool = new("school", "weekly_all")
        };
        var line = new OverviewLine(
            "anthropic",
            "S",
            "week",
            [new(at.AddMinutes(-5), 30, at.AddDays(3), null)],
            [])
        {
            Pool = new("school", "weekly_all", WindowSeconds: 604800)
        };
        var quota = new OverviewQuota([balance], [line]);
        var views = OverviewUsageProjector.Build(
            BootstrapUtc,
            at,
            OverviewLedger.Missing,
            new([new(at.AddMinutes(-3), ClaudeModelPricing.CurrentOpus, 1_000)], [], true),
            OverviewT3.Missing,
            quota);
        var read = new OverviewRead(views, new(null, at, null, null))
        {
            QuickLook = QuickLookProjector.Build(quota, null, at, TimeZoneInfo.Utc),
            Quota = QuotaFigures.Read(quota, at)
        };
        var snapshot = new OverviewSnapshot(fence, 1, at, read, "ready", false);

        // Transient .claude.json / settings.json read failure returns null (LoginPending):
        // drop current unverified balance, keep history/owners, and retain the last QuotaFigure as unconfirmed.
        var transient = snapshot.WithoutAccountsOf(
            SnapshotSource.Claude,
            static (provider, scope, _, _) => provider == "anthropic" && scope == "S" ? null : true,
            at.AddSeconds(5));
        Check(transient.Data.Views.Anthropic.Balances.All(b => b.RemainingPercent is null),
            "Transient null read must not leave a confirmed current balance.");
        Check(transient.Data.Views.Anthropic.QuotaHistory.Any(l => l.Points.Length > 0),
            "Transient null read dropped verified Claude history.");
        Check(transient.Data.Quota is { Owners.Length: 1, Figures.Length: 1 },
            $"Transient .claude.json null cleared QuotaFigures to {transient.Data.Quota?.Figures.Length ?? -1} instead of preserving the last figure.");
        var degraded = transient.Data.Quota!.Figures[0];
        Check(degraded.Left == 70 && degraded.Hold == "unconfirmed" && degraded.State == "last",
            $"Expected degraded last figure (70 / unconfirmed / last), got left={degraded.Left}, hold={degraded.Hold}, state={degraded.State}.");

        // Confirmed sign-out / account switch returns false: withdraw everything immediately to prevent cross-account leaks.
        var departed = transient.WithoutAccountsOf(
            SnapshotSource.Claude,
            static (provider, scope, _, _) => provider == "anthropic" && scope == "S" ? false : true,
            at.AddSeconds(10));
        Check(departed.Data.Views.Anthropic.QuotaHistory.All(l => l.Points.Length == 0)
            && departed.Data.Quota is { Owners.Length: 0, Figures.Length: 0 },
            "Confirmed sign-out (false) did not withdraw the departed Claude account's figures and history.");

        Console.WriteLine("PASS overview transient claude null preserves last figure as unconfirmed while sign-out withdraws it");
        return Task.CompletedTask;
    }

    public static async Task ColdStartRepositoryReadsWithoutBlockingGateAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-cold-repo-");
        try
        {
            var dbPath = Path.Combine(root.FullName, "tokenscope.db");
            var repository = new TelemetryRepository(dbPath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            Check(repository.StartupReadAhead.IsCompletedSuccessfully,
                "TelemetryRepository.StartupReadAhead should remain completed when background warm-up does not install a blocking gate.");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var summaryTask = repository.GetUsageSummaryAsync(Start, timeout.Token);
            var snapshotTask = repository.GetConsistentDashboardSnapshotAsync(false, timeout.Token);
            await Task.WhenAll(summaryTask, snapshotTask);
            Check(summaryTask.Result.Periods.Count > 0 && snapshotTask.Result.Usage.Periods.Count > 0,
                "Cold-start SQLite summary or dashboard snapshot returned empty period lists.");
            Console.WriteLine("PASS cold start repository queries succeed concurrently without blocking StartupReadAhead");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
