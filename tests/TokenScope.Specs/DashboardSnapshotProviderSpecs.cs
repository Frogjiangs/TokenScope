using System.Reflection;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class DashboardSnapshotProviderSpecs
{
    public static async Task RunAllAsync()
    {
        await ConstructorCompatibilityAsync();
        await ColdNativeReadsDoNotRunLoaderOnCallerThreadAsync();
        await TrayReadsNoDashboardAsync();
        var firstBuildStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstBuild = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var includeDetailedTitles = false;
        var loadCount = 0;
        var provider = new DashboardSnapshotProvider(
            async (_, cancellationToken) =>
            {
                var call = Interlocked.Increment(ref loadCount);
                if (call == 1)
                {
                    firstBuildStarted.TrySetResult(true);
                    await releaseFirstBuild.Task.WaitAsync(cancellationToken);
                }

                return CreateSnapshot(call);
            },
            () => includeDetailedTitles);

        using var cancelledCaller = new CancellationTokenSource();
        var abandoned = provider.GetSnapshotAsync(cancelledCaller.Token);
        await firstBuildStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var survivingCallers = Enumerable.Range(0, 8)
            .Select(_ => provider.GetSnapshotAsync())
            .ToArray();
        cancelledCaller.Cancel();
        provider.Invalidate();
        releaseFirstBuild.TrySetResult(true);

        try
        {
            await abandoned;
            throw new InvalidOperationException(
                "A cancelled dashboard caller did not observe cancellation.");
        }
        catch (OperationCanceledException)
        {
        }

        var snapshots = await Task.WhenAll(survivingCallers);
        Expect(loadCount == 2, "Concurrent callers or invalidation forked the shared rebuild.");
        Expect(
            snapshots.All(snapshot => snapshot.GeneratedAt == snapshots[0].GeneratedAt),
            "Concurrent callers did not receive one immutable snapshot instance.");
        Expect(
            snapshots[0].Live.Codex.ExactDeltaTokensToday == 2,
            "A snapshot invalidated during build was published instead of retried.");

        includeDetailedTitles = true;
        var detailed = await provider.GetSnapshotAsync();
        Expect(
            loadCount == 3 && detailed.Live.Codex.ExactDeltaTokensToday == 3,
            "A title-mode key change reused an incompatible dashboard snapshot.");

        long clock = 0;
        var consistencyLoadCount = 0;
        var failConsistency = false;
        var consistencyProvider = new DashboardSnapshotProvider(
            (_, _) =>
            {
                Interlocked.Increment(ref consistencyLoadCount);
                return failConsistency
                    ? Task.FromException<DashboardSnapshot>(
                        new DashboardSnapshotConsistencyException(
                            "fixture source churn"))
                    : Task.FromResult(CreateSnapshot(10));
            },
            timestampProvider: () => Interlocked.Read(ref clock),
            consistencyRetryThrottle: TimeSpan.FromSeconds(5),
            maximumLastGoodAge: TimeSpan.FromSeconds(3));
        var lastGood = await consistencyProvider.GetSnapshotAsync();
        failConsistency = true;
        consistencyProvider.Invalidate();
        var fallbackReaders = Enumerable.Range(0, 8)
            .Select(
                _ => consistencyProvider.GetSnapshotAsync(
                    maximumAge: TimeSpan.Zero))
            .ToArray();
        var fallbacks = await Task.WhenAll(fallbackReaders);
        Expect(
            consistencyLoadCount == 2
            && fallbacks.All(item => ReferenceEquals(item, lastGood)),
            "Consistency churn did not coalesce to one failed rebuild and one last-good snapshot.");
        for (var index = 0; index < 16; index++)
        {
            var polled = await consistencyProvider.GetSnapshotAsync(
                maximumAge: TimeSpan.Zero);
            Expect(
                ReferenceEquals(polled, lastGood),
                "Retry-throttled polling changed the preserved last-good snapshot.");
        }

        Expect(
            consistencyLoadCount == 2,
            "Retry-throttled polling started a sequential rebuild storm.");
        Interlocked.Exchange(
            ref clock,
            (long)(TimeSpan.FromSeconds(4).TotalSeconds
                   * System.Diagnostics.Stopwatch.Frequency));
        try
        {
            await consistencyProvider.GetSnapshotAsync(
                maximumAge: TimeSpan.Zero);
            throw new InvalidOperationException(
                "An over-age last-good snapshot was returned during retry throttle.");
        }
        catch (DashboardSnapshotConsistencyException)
        {
        }

        Expect(
            consistencyLoadCount == 2,
            "An over-age throttled read bypassed fail-closed behavior and rebuilt again.");

        DashboardSnapshotProvider? invalidationProvider = null;
        var invalidateEveryLoad = false;
        var invalidationLoadCount = 0;
        invalidationProvider = new DashboardSnapshotProvider(
            (_, _) =>
            {
                var call = Interlocked.Increment(ref invalidationLoadCount);
                if (invalidateEveryLoad)
                {
                    invalidationProvider!.Invalidate();
                }

                return Task.FromResult(CreateSnapshot(20 + call));
            });
        var invalidationLastGood =
            await invalidationProvider.GetSnapshotAsync();
        invalidateEveryLoad = true;
        invalidationProvider.Invalidate();
        var boundedFallback = await invalidationProvider
            .GetSnapshotAsync(maximumAge: TimeSpan.Zero)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Expect(
            ReferenceEquals(boundedFallback, invalidationLastGood)
            && invalidationLoadCount == 4,
            "Repeated provider-generation invalidation spun or replaced last-good instead of stopping after three attempts.");
        for (var index = 0; index < 8; index++)
        {
            Expect(
                ReferenceEquals(
                    await invalidationProvider.GetSnapshotAsync(
                        maximumAge: TimeSpan.Zero),
                    invalidationLastGood),
                "Generation retry throttle did not retain the original last-good snapshot.");
        }

        Expect(
            invalidationLoadCount == 4,
            "Generation retry throttle allowed a sequential rebuild storm.");

        var shutdownStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdownProvider = new DashboardSnapshotProvider(
            async (_, cancellationToken) =>
            {
                shutdownStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return CreateSnapshot(99);
            });
        var pending = shutdownProvider.GetSnapshotAsync();
        await shutdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await shutdownProvider.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await pending;
            throw new InvalidOperationException(
                "Stopping the snapshot provider left its rebuild alive.");
        }
        catch (OperationCanceledException)
        {
        }

        await provider.StopAsync();
        await consistencyProvider.StopAsync();
        await invalidationProvider.StopAsync();
    }

    // A completed task can still do all the database work before returning.
    // Initiate each read on a dedicated thread so a pool thread cannot be reused as the caller.
    private static async Task ColdNativeReadsDoNotRunLoaderOnCallerThreadAsync()
    {
        var blocked = new List<string>();
        foreach (var tray in new[] { false, true })
        {
            var loader = 0;
            var provider = new DashboardSnapshotProvider((_, _) =>
            {
                loader = Environment.CurrentManagedThreadId;
                return Task.FromResult(CreateSnapshot(31));
            });
            try
            {
                var sampler = new NativeTelemetrySampler(provider, new CodexProcessMonitor(false), activity: _ =>
                {
                    loader = Environment.CurrentManagedThreadId;
                    return Task.FromResult(new SessionActivity(31, 0));
                });
                var caller = await Task.Factory.StartNew(async () =>
                {
                    var id = Environment.CurrentManagedThreadId;
                    Expect(tray ? (await sampler.GetTraySummaryAsync(CancellationToken.None)).ActiveSessionCount == 31
                        : (await sampler.GetSnapshotAsync(CancellationToken.None, TimeSpan.Zero)).GeneratedAt == DateTimeOffset.UnixEpoch.AddSeconds(31),
                        "Cold read lost the loaded snapshot.");
                    return id;
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                if (loader == caller) blocked.Add(tray ? "tray" : "visible");
            }
            finally
            {
                await provider.StopAsync();
            }
        }
        Expect(blocked.Count == 0, "Dashboard loader ran on the caller thread: " + string.Join(", ", blocked));
    }

    // A dashboard snapshot goes through the whole usage ledger. The tray asks every few seconds, for as long as the program runs.
    private static async Task TrayReadsNoDashboardAsync()
    {
        var (loadCount, asked) = (0, 0);
        var provider = new DashboardSnapshotProvider(
            (_, _) => Task.FromResult(
                CreateSnapshot(Interlocked.Increment(ref loadCount))));
        var sampler = new NativeTelemetrySampler(
            provider,
            new CodexProcessMonitor(), activity: _ => Task.FromResult(new SessionActivity(++asked, 40)));

        for (var i = 0; i < 20; i++)
            Expect(await sampler.GetTraySummaryAsync(CancellationToken.None) is { ActiveSessionCount: 1, MaxActiveContextPercent: 40 }, "The tray shows other conversations.");
        Expect(loadCount == 0 && asked == 1, $"The tray loaded {loadCount} dashboard snapshots and counted the conversations {asked} times.");

        var visible = await sampler.GetSnapshotAsync(
            CancellationToken.None,
            TimeSpan.Zero);
        Expect(
            loadCount == 1
            && visible.ExactDeltaTokensToday == 1,
            "A visible native surface did not refresh the canonical snapshot.");

        // The strip and the details have the percentage of the small windows, not one of their own from the ledger.
        var now = DateTimeOffset.UtcNow;
        QuotaFigure Of(string id, int minutes, double left, string name, DateTimeOffset staleAt) =>
            new QuotaFigure(id, "openai", "current", minutes, QuotaSources.CodexAppServerV2, left, now.AddMinutes(-1), staleAt, now.AddDays(1)) { WindowName = name }.At(now);
        var look = new QuickLookSnapshot(now, now.AddDays(1), [], null, "unavailable")
            { Quota = [Of("openai.5h", 300, 20, "secondary", now.AddMinutes(-1)), Of("openai.7d", 10080, 60, "primary", now.AddMinutes(14))] };
        var strip = (await new NativeTelemetrySampler(provider, new CodexProcessMonitor(), () => look).GetSnapshotAsync(CancellationToken.None, TimeSpan.Zero)).QuotaAssessment;
        Expect(strip is { Primary: { UsedPercent: 40, IsStale: false }, Secondary: { UsedPercent: 80, IsStale: true }, MaximumFreshUsedPercent: 40 },
            $"The strip shows {strip.Primary?.UsedPercent} and {strip.Secondary?.UsedPercent} instead of 40 and 80, the second one an old one.");
        await provider.StopAsync();
    }

    private static async Task ConstructorCompatibilityAsync()
    {
        var constructors = typeof(LocalDashboardHost).GetConstructors();
        var legacy = constructors.SingleOrDefault(
            static constructor =>
                constructor.GetParameters().Length == 15
                && constructor.GetParameters()[14].ParameterType
                   == typeof(Func<
                       CancellationToken,
                       Task<OfficialAccountActivitySnapshot>>));
        Expect(
            legacy is not null
            && legacy.GetParameters().Skip(5).All(static item => item.IsOptional),
            "The original 15-parameter optional dashboard constructor CLR signature was not preserved.");
        var injectable = constructors.SingleOrDefault(
            static constructor =>
                constructor.GetParameters().Length == 16
                && constructor.GetParameters()[15].ParameterType
                   == typeof(DashboardSnapshotProvider));
        Expect(
            injectable is not null
            && injectable.GetParameters().All(static item => !item.IsOptional),
            "The 16-parameter provider injection constructor is missing or remains optional/ambiguous.");
        var injectableSnapshotNullability = injectable is null
            ? NullabilityState.Unknown
            : new NullabilityInfoContext()
                .Create(injectable.GetParameters()[15])
                .ReadState;
        Expect(
            injectableSnapshotNullability == NullabilityState.Nullable,
            "The original nullable provider annotation was not preserved on the 16-parameter constructor.");
        var schedulerAware = constructors.SingleOrDefault(
            static constructor =>
                constructor.GetParameters().Length == 17
                && constructor.GetParameters()[15].ParameterType
                   == typeof(DashboardSnapshotProvider)
                && constructor.GetParameters()[16].ParameterType
                   == typeof(Func<HistoryBackfillSchedulerStatus?>));
        var ambiguousSchedulerOnly = constructors.Any(
            static constructor =>
                constructor.GetParameters().Length == 16
                && constructor.GetParameters()[15].ParameterType
                   == typeof(Func<HistoryBackfillSchedulerStatus?>));
        Expect(
            schedulerAware is not null
            && schedulerAware.GetParameters().All(static item => !item.IsOptional)
            && !ambiguousSchedulerOnly,
            "The scheduler-aware host surface broke the original 16-parameter provider signature.");

        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-dashboard-snapshot-ctor",
            Guid.NewGuid().ToString("N"));
        var sessionsRoot = Path.Combine(root, "sessions");
        var webRoot = Path.Combine(root, "wwwroot");
        Directory.CreateDirectory(sessionsRoot);
        Directory.CreateDirectory(webRoot);
        try
        {
            var repository = new TelemetryRepository(
                Path.Combine(root, "snapshot-ctor.db"));
            await repository.InitializeAsync();
            var settings = new SettingsStore(Path.Combine(root, "settings.json"));
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    EnableFileSystemWatcher = false
                },
                new TelemetryIngestor(new CodexEventParser(), repository),
                repository);
            var injected = new DashboardSnapshotProvider(repository);
            await using (var host = new LocalDashboardHost(
                             repository,
                             collector,
                             settings,
                             new CodexProcessMonitor(),
                             webRoot,
                             null,
                             null,
                             new CodexSessionTitleIndex(
                                 repository,
                                 Path.Combine(root, "titles.jsonl")),
                             null,
                             null,
                             null,
                             null,
                             null,
                             null,
                             null,
                             injected))
            {
                Expect(
                    ReferenceEquals(host.DashboardSnapshots, injected),
                    "The explicit dashboard snapshot provider was not retained by the host.");
            }

            await injected.StopAsync();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static DashboardSnapshot CreateSnapshot(int marker)
    {
        var generatedAt = DateTimeOffset.UnixEpoch.AddSeconds(marker);
        var provider = new ProviderOverview(
            "codex",
            0,
            0,
            marker,
            marker,
            null,
            null,
            null,
            null,
            generatedAt,
            ProvenanceGrade.StaleOrUnknown,
            100);
        var live = new DashboardLiveSnapshot(
            generatedAt,
            provider,
            Array.Empty<SessionListItem>(),
            Array.Empty<SourceDiagnostic>());
        var usage = new UsageSummarySnapshot(
            generatedAt,
            TimeZoneInfo.Utc.Id,
            "fixture",
            Array.Empty<UsagePeriodSummary>());
        var native = new NativeTelemetrySummary(
            generatedAt,
            null,
            null,
            ProvenanceGrade.StaleOrUnknown,
            Array.Empty<QuotaWindowStatus>(),
            marker,
            0,
            0,
            null,
            null,
            null,
            null,
            null);
        return new DashboardSnapshot(generatedAt, live, usage, native);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
