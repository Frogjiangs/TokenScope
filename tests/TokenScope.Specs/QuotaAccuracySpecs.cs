using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using Microsoft.Data.Sqlite;

public static class QuotaAccuracySpecs
{
    public static async Task RunAllAsync()
    {
        SharedAssessmentPolicyIsDeterministic();
        ParserKeepsQuotaWindowsIndependent();
        AppServerParserNeverInventsAbsentQuota();
        await RepositoryTracksSourcesStalenessAndConflictsAsync();
        await RepositoryKeepsLowFrequencyQuotaSourcesAsync();
        await CollectorDegradesWithoutBlockingOrInventingSamplesAsync();
        await CollectorSlowProbesCantOpenUntilExplicitDemandAsync();
        await CollectorUsesMinuteBucketIdempotencyAsync();
        await SourceDiagnosticLifecycleColumnsMigrateAsync();
        await QuotaRetentionPreviewIsReadOnlyAsync();
        await RunLiveAppServerProbeWhenRequestedAsync();
    }

    private static async Task CollectorSlowProbesCantOpenUntilExplicitDemandAsync()
    {
        var root = CreateTemporaryDirectory("quota-storage-retry");
        var dataDirectory = Path.Combine(root, "data");
        var unavailableDirectory = Path.Combine(root, "data-unavailable");
        Directory.CreateDirectory(dataDirectory);
        var databasePath = Path.Combine(dataDirectory, "quota.db");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task? runTask = null;
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var observedAt = new DateTimeOffset(2026, 7, 30, 12, 0, 0, TimeSpan.Zero);
            await repository.InsertQuotaSampleAsync(
                "existing-last-good",
                "codex",
                sessionId: null,
                observedAt,
                Window(
                    "primary",
                    20,
                    300,
                    observedAt.AddHours(1),
                    QuotaSources.CodexAppServerV2,
                    observedAt));
            SqliteConnection.ClearAllPools();
            Directory.Move(dataDirectory, unavailableDirectory);

            var attempts = 0;
            var dashboardDemand = 0;
            var firstAttempt = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var recovered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var oldSnapshotWasUnchanged = false;
            var timeProvider = new ManualQuotaTimeProvider(observedAt);
            var collector = new CodexQuotaCollector(
                repository,
                async token =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    if (attempt == 1)
                    {
                        firstAttempt.TrySetResult(true);
                    }
                    if (attempt == 2)
                    {
                        var unavailableRepository = new TelemetryRepository(
                            Path.Combine(unavailableDirectory, "quota.db"));
                        oldSnapshotWasUnchanged =
                            await unavailableRepository.CountAsync("quota_samples", token) == 1;
                        SqliteConnection.ClearAllPools();
                        Directory.Move(unavailableDirectory, dataDirectory);
                    }

                    var fetchedAt = observedAt.AddMinutes(attempt);
                    return new CodexQuotaFetchResult(
                        "ready",
                        null,
                        new[]
                        {
                            Window(
                                "primary",
                                20 + attempt,
                                300,
                                observedAt.AddHours(1),
                                QuotaSources.CodexAppServerV2,
                                fetchedAt)
                        },
                        fetchedAt,
                        "test");
                },
                notifyDataChanged: () => recovered.TrySetResult(true),
                options: new CodexQuotaCollectorOptions
                {
                    ActiveInterval = TimeSpan.FromHours(1),
                    IdleInterval = TimeSpan.FromHours(1),
                    InitialFailureBackoff = TimeSpan.FromMilliseconds(10),
                    MaximumFailureBackoff = TimeSpan.FromMilliseconds(20),
                    EnvironmentFailureProbeInterval = TimeSpan.FromMinutes(30),
                    DemandObservationInterval = TimeSpan.FromMinutes(1)
                },
                timeProvider: timeProvider,
                isQuotaDemanded: () => Volatile.Read(ref dashboardDemand) == 1,
                jitterSample: () => 0.5);

            runTask = collector.RunAsync(cancellation.Token);
            await firstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(2));
            for (var wait = 0;
                 wait < 256 && timeProvider.CreatedTimerCount == 0;
                 wait++)
            {
                await Task.Yield();
            }
            var unavailableRepository = new TelemetryRepository(
                Path.Combine(unavailableDirectory, "quota.db"));
            oldSnapshotWasUnchanged =
                await unavailableRepository.CountAsync("quota_samples") == 1;
            Expect(
                attempts == 1
                && timeProvider.CreatedTimerCount >= 1
                && oldSnapshotWasUnchanged,
                "SQLITE_CANTOPEN bypassed the environment slow-probe interval.");

            Volatile.Write(ref dashboardDemand, 1);
            timeProvider.Advance(TimeSpan.FromMinutes(1));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            try
            {
                await runTask;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            Expect(
                attempts == 2,
                "A transient quota repository failure permanently stopped the polling loop.");
            Expect(
                oldSnapshotWasUnchanged,
                "A failed quota storage pass changed the durable last-good snapshot.");
            Expect(
                await repository.CountAsync("quota_samples") == 2,
                "The recovered quota pass did not persist exactly one new sample.");
        }
        finally
        {
            cancellation.Cancel();
            if (runTask is not null)
            {
                try
                {
                    await runTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(unavailableDirectory)
                && !Directory.Exists(dataDirectory))
            {
                Directory.Move(unavailableDirectory, dataDirectory);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static void SharedAssessmentPolicyIsDeterministic()
    {
        var observedAt = DateTimeOffset.Parse("2026-07-30T00:00:00Z");
        var resetAt = observedAt.AddMinutes(5);
        var fresh = QuotaAssessmentPolicy.Assess(
            Array.Empty<QuotaWindowStatus>(),
            0,
            resetAt,
            ProvenanceGrade.LocalExact,
            observedAt,
            observedAt,
            legacyWindowMinutes: 300,
            legacyPlanType: "pro");
        Expect(
            fresh.Windows.Count == 1
            && fresh.Primary == fresh.Lead
            && fresh.Primary?.UsedPercent == 0
            && fresh.Primary.WindowMinutes == 300
            && fresh.Primary.PlanType == "pro"
            && fresh.Primary.Source == QuotaSources.LegacyFlat
            && fresh.HasFresh
            && !fresh.HasStale
            && fresh.MaximumFreshUsedPercent == 0,
            "The shared assessment did not preserve a valid zero-percent legacy window.");

        var stale = QuotaAssessmentPolicy.Assess(
            Array.Empty<QuotaWindowStatus>(),
            42,
            resetAt,
            ProvenanceGrade.LocalExact,
            observedAt,
            resetAt);
        Expect(
            stale.Lead is { IsStale: true, IsLastGood: true }
            && stale.Lead.Provenance == ProvenanceGrade.StaleOrUnknown
            && !stale.HasFresh
            && stale.HasStale
            && stale.MaximumFreshUsedPercent is null,
            "The shared assessment did not evaluate the reset boundary deterministically.");
        Expect(
            QuotaAssessmentPolicy.GetSeverity(stale, 75, 90)
                == QuotaAssessmentSeverity.Stale,
            "The shared severity policy did not preserve stale/unknown semantics.");

        var mixed = QuotaAssessmentPolicy.Assess(
            new[]
            {
                Status("zeta", 25, QuotaSources.CodexAppServerV2),
                Status(
                    "secondary",
                    95,
                    QuotaSources.CodexLocalJsonl,
                    isStale: true),
                Status(
                    "primary",
                    40,
                    QuotaSources.CodexAppServerV2,
                    hasConflict: true),
                Status("alpha", 70, QuotaSources.CodexLocalJsonl),
                Status("invalid", double.NaN, QuotaSources.CodexLocalJsonl)
            },
            null,
            null,
            ProvenanceGrade.StaleOrUnknown,
            observedAt,
            observedAt);
        Expect(
            mixed.Windows.Select(static item => item.WindowName)
                .SequenceEqual(new[] { "primary", "secondary", "alpha", "zeta" })
            && mixed.Lead == mixed.Primary
            && mixed.MaximumFreshUsedPercent == 70
            && mixed.HasFresh
            && mixed.HasStale
            && mixed.HasConflict
            && mixed.Sources.SequenceEqual(
                new[]
                {
                    QuotaSources.CodexAppServerV2,
                    QuotaSources.CodexLocalJsonl
                }),
            "The shared assessment did not canonicalize ordering, freshness, sources, and lead.");
        Expect(
            QuotaAssessmentPolicy.GetSeverity(mixed, 75, 90)
                == QuotaAssessmentSeverity.Warning,
            "A source conflict did not retain warning severity.");

        QuotaWindowStatus Status(
            string name,
            double usedPercent,
            string source,
            bool isStale = false,
            bool hasConflict = false)
        {
            return new QuotaWindowStatus(
                name,
                usedPercent,
                300,
                resetAt,
                "pro",
                source,
                observedAt,
                observedAt,
                isStale,
                isStale,
                hasConflict,
                isStale
                    ? ProvenanceGrade.StaleOrUnknown
                    : ProvenanceGrade.OfficialLive);
        }
    }

    private static void ParserKeepsQuotaWindowsIndependent()
    {
        const string bothWindows =
            """
            {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10,"output_tokens":3,"total_tokens":13}},"rate_limits":{"plan_type":"pro","primary":{"used_percent":42.5,"window_minutes":300,"resets_at":1785049200},"secondary":{"used_percent":17,"window_minutes":10080,"resets_at":1785654000}}}}
            """;
        var parsed = new CodexEventParser().Parse(
            "quota-both.jsonl",
            bothWindows,
            includeContent: false);
        Expect(parsed?.PrimaryQuota?.UsedPercent == 42.5, "Primary quota was not parsed.");
        Expect(parsed?.SecondaryQuota?.UsedPercent == 17, "Secondary quota was not parsed.");
        Expect(
            parsed?.SecondaryQuota?.WindowMinutes == 10080,
            "Secondary window duration was lost.");
        Expect(
            parsed?.PrimaryQuota?.Source == QuotaSources.CodexLocalJsonl
            && parsed.SecondaryQuota?.Source == QuotaSources.CodexLocalJsonl,
            "Local quota source provenance was not retained.");
        Expect(
            parsed?.PrimaryQuota?.FetchedAt
                == DateTimeOffset.Parse("2026-07-26T02:25:57.606Z"),
            "Local quota fetchedAt did not retain the source timestamp.");

        const string modelSpecificLimit =
            """
            {"timestamp":"2026-08-07T12:17:26.764Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10,"output_tokens":3,"total_tokens":13}},"rate_limits":{"limit_id":"codex_bengalfox","limit_name":"GPT-5.3-Codex-Spark","plan_type":"pro","primary":{"used_percent":0,"window_minutes":10080,"resets_at":1786709844},"secondary":null}}}
            """;
        var parsedModelSpecific = new CodexEventParser().Parse(
            "quota-model-specific.jsonl",
            modelSpecificLimit,
            includeContent: false);
        Expect(
            parsedModelSpecific?.TotalTokenUsage?.ReportedTotalTokens == 13
            && parsedModelSpecific.PrimaryQuota is null
            && parsedModelSpecific.SecondaryQuota is null,
            "A model-specific quota was mixed into the canonical account window.");

        const string identifiedAccountLimit =
            """
            {"timestamp":"2026-08-07T12:18:26.764Z","type":"event_msg","payload":{"type":"token_count","info":null,"rate_limits":{"limit_id":"codex","plan_type":"pro","primary":{"used_percent":86,"window_minutes":10080,"resets_at":1786152142},"secondary":null}}}
            """;
        var parsedAccountLimit = new CodexEventParser().Parse(
            "quota-account.jsonl",
            identifiedAccountLimit,
            includeContent: false);
        Expect(
            parsedAccountLimit?.PrimaryQuota?.UsedPercent == 86,
            "The explicitly identified canonical account quota was dropped.");

        const string quotaOnly =
            """
            {"timestamp":"2026-07-26T02:26:27.606Z","type":"event_msg","payload":{"type":"token_count","info":null,"rate_limits":{"plan_type":"pro","primary":{"used_percent":43,"window_minutes":300,"resets_at":1785049200},"secondary":{"used_percent":18,"window_minutes":10080,"resets_at":1785654000}}}}
            """;
        var parsedQuotaOnly = new CodexEventParser().Parse(
            "quota-only.jsonl",
            quotaOnly,
            includeContent: false);
        Expect(
            parsedQuotaOnly?.Kind == "token_count"
            && parsedQuotaOnly.TotalTokenUsage is null
            && parsedQuotaOnly.PrimaryQuota?.UsedPercent == 43
            && parsedQuotaOnly.SecondaryQuota?.UsedPercent == 18
            && parsedQuotaOnly.CompatibilityWarnings.Count == 0,
            "An info=null quota-only event was dropped or degraded.");

        const string invalidPrimary =
            """
            {"timestamp":"2026-07-26T02:26:57.606Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":11,"output_tokens":3,"total_tokens":14}},"rate_limits":{"plan_type":"pro","primary":{"used_percent":150},"secondary":{"used_percent":19,"window_minutes":10080,"resets_at":1785654000}}}}
            """;
        var independent = new CodexEventParser().Parse(
            "quota-independent.jsonl",
            invalidPrimary,
            includeContent: false);
        Expect(independent?.PrimaryQuota is null, "Invalid primary quota was retained.");
        Expect(
            independent?.SecondaryQuota?.UsedPercent == 19,
            "Invalid primary quota suppressed the valid secondary window.");
        Expect(
            independent?.CompatibilityWarnings.Any(
                static warning =>
                    warning.FieldPath == "payload.rate_limits.primary.used_percent") == true,
            "Invalid primary quota did not emit a compatibility warning.");
    }

    private static void AppServerParserNeverInventsAbsentQuota()
    {
        var fetchedAt = DateTimeOffset.UtcNow;
        const string result =
            """
            {"rateLimits":{"planType":"pro","primary":{"usedPercent":35,"windowDurationMins":300,"resetsAt":1785049200},"secondary":{"usedPercent":12,"windowDurationMins":10080,"resetsAt":1785654000},"credits":{"hasCredits":true,"unlimited":true}}}
            """;
        var parsed = CodexAppServerQuotaClient.ParseRateLimitsResult(
            result,
            fetchedAt,
            "0.146.0");
        Expect(parsed.State == "ready", "Valid app-server quota did not parse cleanly.");
        Expect(parsed.Windows.Count == 2, "App-server did not retain both quota windows.");
        Expect(
            parsed.Windows.All(
                static window => window.Source == QuotaSources.CodexAppServerV2),
            "App-server source provenance was lost.");
        Expect(
            parsed.Windows.Single(static window => window.WindowName == "secondary").ResetsAt
                == DateTimeOffset.FromUnixTimeSeconds(1785654000),
            "Secondary reset time was not independent.");

        const string identifiedLimits =
            """
            {"rateLimits":{"planType":"pro","primary":{"usedPercent":0,"windowDurationMins":10080,"resetsAt":1786711601},"secondary":null},"rateLimitsByLimitId":{"codex_bengalfox":{"planType":"pro","primary":{"usedPercent":0,"windowDurationMins":10080,"resetsAt":1786711601},"secondary":null},"codex":{"planType":"pro","primary":{"usedPercent":87,"windowDurationMins":10080,"resetsAt":1786180942},"secondary":null}}}
            """;
        var identified = CodexAppServerQuotaClient.ParseRateLimitsResult(
            identifiedLimits,
            fetchedAt,
            "0.146.0");
        Expect(
            identified.State == "ready"
            && identified.Windows.Single().UsedPercent == 87
            && identified.Windows.Single().ResetsAt
                == DateTimeOffset.FromUnixTimeSeconds(1786180942),
            "App-server selected the active model limit instead of the canonical account limit.");

        const string identifiedWithoutAccount =
            """
            {"rateLimits":{"planType":"pro","primary":{"usedPercent":0,"windowDurationMins":10080,"resetsAt":1786711601},"secondary":null},"rateLimitsByLimitId":{"codex_bengalfox":{"planType":"pro","primary":{"usedPercent":0,"windowDurationMins":10080,"resetsAt":1786711601},"secondary":null}}}
            """;
        var missingAccount = CodexAppServerQuotaClient.ParseRateLimitsResult(
            identifiedWithoutAccount,
            fetchedAt,
            "0.146.0");
        Expect(
            missingAccount.State == "degraded"
            && missingAccount.FailureCode == "canonical_rate_limits_missing"
            && missingAccount.Windows.Count == 0,
            "App-server fell back to an unkeyed model limit after identity became available.");

        const string absent =
            """
            {"rateLimits":{"planType":"pro","primary":null,"secondary":null,"credits":{"hasCredits":true,"unlimited":true}}}
            """;
        var unknown = CodexAppServerQuotaClient.ParseRateLimitsResult(absent, fetchedAt);
        Expect(unknown.State == "degraded", "Absent quota windows were treated as ready.");
        Expect(
            unknown.Windows.Count == 0,
            "Absent quota windows were converted into zero usage or unlimited quota.");
    }

    private static async Task RepositoryTracksSourcesStalenessAndConflictsAsync()
    {
        var root = CreateTemporaryDirectory("quota-repository");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root, "quota.db"));
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await repository.InsertQuotaSampleAsync(
                "local-primary",
                "codex",
                "session-local",
                now.AddSeconds(-5),
                Window(
                    "primary",
                    40,
                    300,
                    now.AddHours(1),
                    QuotaSources.CodexLocalJsonl,
                    now.AddSeconds(-5)));
            await repository.InsertQuotaSampleAsync(
                "server-primary",
                "codex",
                null,
                now,
                Window(
                    "primary",
                    55,
                    300,
                    now.AddHours(2),
                    QuotaSources.CodexAppServerV2,
                    now));
            await repository.InsertQuotaSampleAsync(
                "server-secondary",
                "codex",
                null,
                now,
                Window(
                    "secondary",
                    12,
                    10080,
                    now.AddDays(7),
                    QuotaSources.CodexAppServerV2,
                    now));
            await repository.InsertQuotaSampleAsync(
                "stale-monthly",
                "codex",
                null,
                now.AddMinutes(-20),
                Window(
                    "monthly",
                    77,
                    300,
                    now.AddDays(10),
                    QuotaSources.CodexAppServerV2,
                    now.AddMinutes(-20)));

            var windows = await repository.GetQuotaWindowsAsync();
            Expect(windows.Count == 3, "Repository omitted an independently named window.");
            var primary = windows.Single(static item => item.WindowName == "primary");
            Expect(
                primary.Source == QuotaSources.CodexAppServerV2
                && primary.UsedPercent == 55,
                "Newest official app-server primary was not selected.");
            Expect(primary.HasConflict, "Cross-source quota disagreement was not flagged.");
            Expect(!primary.IsStale && !primary.IsLastGood, "Fresh primary was marked stale.");

            var secondary = windows.Single(static item => item.WindowName == "secondary");
            Expect(
                secondary.Source == QuotaSources.CodexAppServerV2
                && secondary.ResetsAt == now.AddDays(7),
                "Secondary source/reset metadata was coupled to primary.");
            var monthly = windows.Single(static item => item.WindowName == "monthly");
            Expect(
                monthly.UsedPercent == 77 && monthly.IsStale && monthly.IsLastGood,
                "Stale last-good quota was not retained with an explicit state.");

            var overview = await repository.GetOverviewAsync();
            var native = await repository.GetNativeTelemetrySummaryAsync();
            Expect(
                overview.Codex.QuotaUsedPercent == 55
                && overview.Codex.QuotaWindows.Count == 3,
                "Legacy primary projection and multi-window projection diverged.");
            Expect(
                AssessmentsMatch(
                    overview.Codex.QuotaAssessment,
                    native.QuotaAssessment),
                "Web and native read models did not receive the same shared quota assessment.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static bool AssessmentsMatch(
        QuotaAssessment left,
        QuotaAssessment right)
    {
        return left.Windows.SequenceEqual(right.Windows)
               && left.Primary == right.Primary
               && left.Secondary == right.Secondary
               && left.Lead == right.Lead
               && left.Sources.SequenceEqual(
                   right.Sources,
                   StringComparer.OrdinalIgnoreCase)
               && left.MaximumFreshUsedPercent == right.MaximumFreshUsedPercent
               && left.HasFresh == right.HasFresh
               && left.HasStale == right.HasStale
               && left.HasConflict == right.HasConflict;
    }

    private static async Task CollectorDegradesWithoutBlockingOrInventingSamplesAsync()
    {
        var root = CreateTemporaryDirectory("quota-collector");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root, "quota.db"));
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var callbackCount = 0;
            var failedCollector = new CodexQuotaCollector(
                repository,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "degraded",
                        "cli_access_denied",
                        Array.Empty<QuotaWindow>(),
                        now,
                        null)),
                notifyDataChanged: () => callbackCount++);
            var failed = await failedCollector.CollectOnceAsync();
            Expect(failed.Windows.Count == 0, "A failed fetch invented a quota window.");
            Expect(
                await repository.CountAsync("quota_samples") == 0,
                "A failed fetch inserted a zero-valued quota sample.");
            var failedDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-app-server-quota");
            Expect(
                failedDiagnostic.LastAttemptAt == now
                && failedDiagnostic.LastSuccessAt is null
                && failedDiagnostic.LastFailureCode == "cli_access_denied",
                "A failed quota attempt did not publish bounded lifecycle metadata.");

            var successAt = now.AddSeconds(10);
            var successfulCollector = new CodexQuotaCollector(
                repository,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "ready",
                        null,
                        new[]
                        {
                            Window(
                                "primary",
                                31,
                                300,
                                now.AddHours(1),
                                QuotaSources.CodexAppServerV2,
                                successAt),
                            Window(
                                "secondary",
                                9,
                                10080,
                                now.AddDays(7),
                                QuotaSources.CodexAppServerV2,
                                successAt)
                        },
                        successAt,
                        "0.146.0")),
                notifyDataChanged: () => callbackCount++);
            await successfulCollector.CollectOnceAsync();
            Expect(
                await repository.CountAsync("quota_samples") == 2,
                "Collector did not persist both official quota windows.");
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-app-server-quota");
            Expect(
                diagnostic.State == "healthy"
                && !diagnostic.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase),
                "Collector did not recover its bounded source diagnostic.");
            Expect(
                diagnostic.LastAttemptAt == successAt
                && diagnostic.LastSuccessAt == successAt
                && diagnostic.LastFailureCode is null,
                "A successful quota attempt did not advance success or clear failure metadata.");

            var partialAt = now.AddSeconds(20);
            var partialCollector = new CodexQuotaCollector(
                repository,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "partial",
                        "invalid_secondary",
                        new[]
                        {
                            Window(
                                "primary",
                                32,
                                300,
                                now.AddHours(1),
                                QuotaSources.CodexAppServerV2,
                                partialAt)
                        },
                        partialAt,
                        "0.146.0")),
                notifyDataChanged: () => callbackCount++);
            await partialCollector.CollectOnceAsync();
            var partialDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-app-server-quota");
            Expect(
                partialDiagnostic.State == "degraded"
                && partialDiagnostic.LastAttemptAt == partialAt
                && partialDiagnostic.LastSuccessAt == partialAt
                && partialDiagnostic.LastFailureCode == "invalid_secondary",
                "A partial usable quota batch did not publish both success and failure metadata.");

            var laterFailureAt = now.AddSeconds(30);
            var laterFailedCollector = new CodexQuotaCollector(
                repository,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "degraded",
                        "app_server_timeout",
                        Array.Empty<QuotaWindow>(),
                        laterFailureAt,
                        "0.146.0")),
                notifyDataChanged: () => callbackCount++);
            await laterFailedCollector.CollectOnceAsync();
            var laterFailureDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-app-server-quota");
            Expect(
                laterFailureDiagnostic.LastAttemptAt == laterFailureAt
                && laterFailureDiagnostic.LastSuccessAt == partialAt
                && laterFailureDiagnostic.LastFailureCode == "app_server_timeout",
                "A failed retry did not preserve the most recent usable batch timestamp.");
            Expect(callbackCount == 4, "Quota changes did not notify dashboard consumers.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RepositoryKeepsLowFrequencyQuotaSourcesAsync()
    {
        var root = CreateTemporaryDirectory("quota-source-cardinality");
        var databasePath = Path.Combine(root, "quota.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await repository.InsertQuotaSampleAsync(
                "low-frequency",
                "codex",
                null,
                now.AddSeconds(-3),
                // More than the other source has a moment later, which no use explains.
                Window(
                    "primary",
                    90,
                    300,
                    now.AddHours(1),
                    "low-frequency-source",
                    now.AddSeconds(-3)));

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath
            }.ToString();
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var command = connection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText =
                    """
                    INSERT INTO quota_samples (
                        event_key, provider, session_id, observed_at, window_name,
                        used_percent, window_minutes, resets_at, plan_type,
                        provenance, source, fetched_at, quality_epoch
                    ) VALUES (
                        $event_key, 'codex', NULL, $observed_at, 'primary',
                        60, 300, $resets_at, 'pro',
                        'OfficialLive', 'high-frequency-source', $fetched_at, 1
                    );
                    """;
                var eventKey = command.Parameters.Add("$event_key", SqliteType.Text);
                var observedAt = command.Parameters.Add("$observed_at", SqliteType.Text);
                command.Parameters.AddWithValue(
                    "$resets_at",
                    now.AddHours(1).UtcDateTime.ToString("O"));
                var fetchedAt = command.Parameters.Add("$fetched_at", SqliteType.Text);
                for (var index = 0; index < 620; index++)
                {
                    var timestamp = now.AddSeconds(-2).AddMilliseconds(index);
                    eventKey.Value = $"high-frequency-{index:D4}";
                    observedAt.Value = timestamp.UtcDateTime.ToString("O");
                    fetchedAt.Value = timestamp.UtcDateTime.ToString("O");
                    await command.ExecuteNonQueryAsync();
                }

                await using var admit = connection.CreateCommand();
                admit.Transaction = (SqliteTransaction)transaction;
                admit.CommandText =
                    """
                    UPDATE quota_sample_admissions
                    SET admission_state = 'accepted',
                        reason_code = 'legacy_current_v12',
                        decided_at = created_at
                    WHERE event_key LIKE 'high-frequency-%'
                      AND admission_state = 'pending';
                    """;
                await admit.ExecuteNonQueryAsync();

                await transaction.CommitAsync();
            }

            var windows = await repository.GetQuotaWindowsAsync();
            var primary = windows.Single(static item => item.WindowName == "primary");
            Expect(
                primary.Source == "high-frequency-source"
                && primary.UsedPercent == 60,
                "The stable latest row per source was not selected.");
            Expect(
                primary.HasConflict,
                "More than 512 samples from one source hid a fresh low-frequency source.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CollectorUsesMinuteBucketIdempotencyAsync()
    {
        var root = CreateTemporaryDirectory("quota-minute-idempotency");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root, "quota.db"));
            await repository.InitializeAsync();
            var minute = new DateTimeOffset(
                2026,
                7,
                29,
                6,
                15,
                0,
                TimeSpan.Zero);
            var fetchedAt = minute.AddSeconds(5);
            var resetAt = minute.AddHours(5);
            var collector = new CodexQuotaCollector(
                repository,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "ready",
                        null,
                        new[]
                        {
                            Window(
                                "primary",
                                fetchedAt.Second,
                                300,
                                resetAt,
                                QuotaSources.CodexAppServerV2,
                                fetchedAt)
                        },
                        fetchedAt,
                        "0.146.0")));

            await collector.CollectOnceAsync();
            fetchedAt = minute.AddSeconds(45);
            await collector.CollectOnceAsync();
            Expect(
                await repository.CountAsync("quota_samples") == 1,
                "Two app-server reads in one UTC minute created duplicate quota samples.");

            fetchedAt = minute.AddMinutes(1).AddSeconds(5);
            await collector.CollectOnceAsync();
            Expect(
                await repository.CountAsync("quota_samples") == 2,
                "A quota read in the next UTC minute did not create a new sample.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task SourceDiagnosticLifecycleColumnsMigrateAsync()
    {
        var root = CreateTemporaryDirectory("source-diagnostic-lifecycle-migration");
        var databasePath = Path.Combine(root, "quota.db");
        try
        {
            await using (var connection = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = databasePath
                             }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    CREATE TABLE source_diagnostics (
                        source_id TEXT PRIMARY KEY,
                        provider TEXT NOT NULL,
                        state TEXT NOT NULL,
                        message TEXT NOT NULL,
                        updated_at TEXT NOT NULL,
                        parsed_events INTEGER NOT NULL,
                        parse_errors INTEGER NOT NULL,
                        skipped_oversized_lines INTEGER NOT NULL,
                        coverage_percent REAL NOT NULL
                    );
                    PRAGMA user_version = 7;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var attemptAt = DateTimeOffset.UtcNow;
            await repository.UpsertSourceDiagnosticAsync(
                new SourceDiagnostic(
                    "migration-probe",
                    "codex",
                    "degraded",
                    "bounded",
                    attemptAt,
                    0,
                    1,
                    0,
                    0,
                    LastAttemptAt: attemptAt,
                    LastSuccessAt: null,
                    LastFailureCode: "probe_failed"));
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "migration-probe");
            Expect(
                diagnostic.LastAttemptAt == attemptAt
                && diagnostic.LastSuccessAt is null
                && diagnostic.LastFailureCode == "probe_failed",
                "The additive source-diagnostic lifecycle migration did not round-trip.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task QuotaRetentionPreviewIsReadOnlyAsync()
    {
        var root = CreateTemporaryDirectory("quota-retention-preview");
        var databasePath = Path.Combine(root, "quota.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var futureReset = now.AddHours(2);

            await repository.InsertQuotaSampleAsync(
                "retention-app-primary-old",
                "codex",
                null,
                now.AddMinutes(-2),
                Window(
                    "primary",
                    20,
                    300,
                    futureReset,
                    QuotaSources.CodexAppServerV2,
                    now.AddMinutes(-2)));
            await repository.InsertQuotaSampleAsync(
                "retention-app-primary-latest",
                "codex",
                null,
                now.AddMinutes(-1),
                Window(
                    "primary",
                    25,
                    300,
                    futureReset,
                    QuotaSources.CodexAppServerV2,
                    now.AddMinutes(-1)));
            await repository.InsertQuotaSampleAsync(
                "retention-jsonl-primary",
                "codex",
                "retention-session",
                now.AddSeconds(-30),
                Window(
                    "primary",
                    24,
                    300,
                    futureReset,
                    QuotaSources.CodexLocalJsonl,
                    now.AddSeconds(-30)));
            await repository.InsertQuotaSampleAsync(
                "retention-app-secondary",
                "codex",
                null,
                now,
                new QuotaWindow(
                    "secondary",
                    7,
                    10080,
                    ResetsAt: null,
                    "pro",
                    ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = now
                });
            await repository.InsertQuotaSampleAsync(
                "retention-other-provider",
                "other",
                null,
                now,
                Window(
                    "primary",
                    80,
                    300,
                    futureReset,
                    QuotaSources.CodexAppServerV2,
                    now));
            await using (var connection = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = databasePath
                             }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    INSERT INTO quota_samples (
                        event_key, provider, session_id, observed_at, window_name,
                        used_percent, window_minutes, resets_at, plan_type,
                        provenance, source, fetched_at, quality_epoch
                    ) VALUES (
                        'retention-legacy-jsonl', 'codex', 'legacy-session',
                        $observed_at, 'legacy-only', 99, 300, $resets_at, 'pro',
                        'StaleOrUnknown', $source, $fetched_at, 0
                    );
                    """;
                command.Parameters.AddWithValue(
                    "$observed_at",
                    now.UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue(
                    "$resets_at",
                    futureReset.UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue(
                    "$source",
                    QuotaSources.CodexLocalJsonl);
                command.Parameters.AddWithValue(
                    "$fetched_at",
                    now.UtcDateTime.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            var beforeRows = await ReadQuotaRowsAsync(databasePath);
            var beforeCount = await repository.CountAsync("quota_samples");
            var preview = await repository.PreviewQuotaRetentionAsync(" codex ");
            var afterRows = await ReadQuotaRowsAsync(databasePath);
            var afterCount = await repository.CountAsync("quota_samples");

            Expect(
                beforeCount == 6
                && afterCount == beforeCount
                && beforeRows.SequenceEqual(afterRows, StringComparer.Ordinal),
                "Quota retention preview changed raw quota evidence.");
            Expect(
                preview.Provider == "codex"
                && preview.TotalRows == 5
                && preview.ProtectedRows == 5
                && preview.EligibleDeleteRows == 0,
                "Quota retention preview did not protect current and legacy raw rows.");
            Expect(
                preview.LatestWindowSourceRows == 3
                && preview.MinuteBucketedAppServerRows == 3
                && preview.RawJsonlRows == 2,
                "Quota retention preview misclassified source/window groups.");
            Expect(
                preview.UnfinishedResetCycleRows == 4
                && preview.RunwayInputRows == 4
                && preview.AuditEvidenceRows == 5,
                "Legacy evidence was not protected or contaminated current Runway inputs.");
            Expect(
                preview.PolicyVersion == TelemetryRepository.QuotaRetentionPolicyVersion
                && !preview.DestructiveActionExecuted
                && preview.BackupRequiredBeforePurge
                && preview.Strategy.Contains(
                    "Keep every raw quota row for this provider",
                    StringComparison.Ordinal)
                && preview.Strategy.Contains(
                    "No hourly compaction or purge",
                    StringComparison.Ordinal),
                "Quota retention preview omitted its policy, backup, or non-destructive contract.");
            Expect(
                preview.GeneratedAt >= now
                && preview.GeneratedAt <= DateTimeOffset.UtcNow,
                "Quota retention preview returned an invalid generation timestamp.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<IReadOnlyList<string>> ReadQuotaRowsAsync(
        string databasePath)
    {
        var rows = new List<string>();
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                event_key,
                provider,
                COALESCE(session_id, ''),
                observed_at,
                window_name,
                used_percent,
                COALESCE(window_minutes, -1),
                COALESCE(resets_at, ''),
                COALESCE(plan_type, ''),
                provenance,
                source,
                COALESCE(fetched_at, ''),
                quality_epoch
            FROM quota_samples
            ORDER BY event_key;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(
                string.Join(
                    "\u001f",
                    Enumerable.Range(0, reader.FieldCount)
                        .Select(index => reader.GetValue(index).ToString())));
        }

        return rows;
    }

    private static async Task RunLiveAppServerProbeWhenRequestedAsync()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("TOKENSCOPE_LIVE_QUOTA_PROBE"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        var result = await new CodexAppServerQuotaClient().FetchAsync();
        Expect(
            result.Windows.Count > 0,
            "Live app-server quota probe degraded with safe code: "
            + (result.FailureCode ?? "unknown"));
        Expect(
            result.Windows.All(
                static window =>
                    window.UsedPercent is >= 0 and <= 100
                    && window.Source == QuotaSources.CodexAppServerV2),
            "Live app-server returned an invalid or unversioned quota window.");
    }

    private static QuotaWindow Window(
        string name,
        double usedPercent,
        int windowMinutes,
        DateTimeOffset resetsAt,
        string source,
        DateTimeOffset fetchedAt)
    {
        return new QuotaWindow(
            name,
            usedPercent,
            windowMinutes,
            resetsAt,
            "pro",
            ProvenanceGrade.OfficialLive)
        {
            Source = source,
            FetchedAt = fetchedAt
        };
    }

    private static string CreateTemporaryDirectory(string suffix)
    {
        var root = Path.GetFullPath(
            Path.Combine(
                Path.GetTempPath(),
                "tokenscope-specs",
                suffix,
                Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
