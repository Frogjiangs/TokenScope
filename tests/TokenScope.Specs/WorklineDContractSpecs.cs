using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class WorklineDContractSpecs
{
    public static async Task RunAllAsync()
    {
        AccountUsageRemainsSeparateOfficialActivity();
        AccountUsageParserFailsClosedOnInvalidFields();
        await IdleQuotaLoopDoesNotInvokeFetcherAsync();
        await QuotaBackoffWakesOnDemandChangeAsync();
        QuotaPollingUsesActivityRevisionInsteadOfPersistentProcess();
        QuotaFailurePolicyIsClassifiedAndJitteredDeterministically();
        await SuccessfulQuotaCooldownCoalescesActivityAsync();
        await TransientQuotaCooldownCannotBeBypassedByActivityAsync();
        await EnvironmentQuotaBackoffIgnoresActivityAndDemandCloseAsync();
        await QuotaThrownFailuresRetainTheirRetryDispositionAsync();
        await QuotaCollectorBridgesScopedAndUnscopedV12Async();
        await ReconciliationActivityRequiresFreshOrIncrementalEvidenceAsync();
        RateCardsExposeCoverageAndStaleness();
        UsageReportSeparatesCostAndTokenProvenance();
        ProcessRootsDeduplicateNestedCodexNames();
        OtelStatesAndOwnershipAreExplicit();
    }

    private static async Task QuotaCollectorBridgesScopedAndUnscopedV12Async()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-quota-v12-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "quota.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var fetchedAt = new DateTimeOffset(2026, 8, 11, 5, 20, 10, TimeSpan.Zero);
        var scope = TelemetryRepository.CreateAccountReadEmailScopeV12(
            "chatgpt",
            "owner@example.test")!;
        var scopedUsedPercent = 10d;
        var scopedCollector = new CodexQuotaCollector(
            repository,
            _ => Task.FromResult(
                new CodexQuotaFetchResult(
                    "ready",
                    null,
                    new[]
                    {
                        BridgeQuota(
                            "primary",
                            scopedUsedPercent,
                            fetchedAt,
                            fetchedAt.AddHours(5))
                    },
                    fetchedAt,
                    "fixture")
                {
                    AccountScopeHash = scope.AccountScopeHash,
                    AccountScopeProvenance =
                        CodexAppServerQuotaClient
                            .AccountScopeProvenanceAccountReadEmailV1
                }),
            isCodexActive: () => true,
            jitterSample: () => 0.5);
        try
        {
            await scopedCollector.CollectOnceAsync();
            scopedUsedPercent = 11;
            await scopedCollector.CollectOnceAsync();

            var unscopedCollector = new CodexQuotaCollector(
                repository,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "ready",
                        null,
                        new[]
                        {
                            BridgeQuota(
                                "secondary",
                                20,
                                fetchedAt,
                                fetchedAt.AddDays(7))
                        },
                        fetchedAt,
                        "fixture")
                    {
                        AccountScopeFailureCode = "account_read_unavailable"
                    }),
                isCodexActive: () => true,
                jitterSample: () => 0.5);
            await unscopedCollector.CollectOnceAsync();

            var windows = await repository.GetQuotaWindowsAsync();
            Expect(
                await repository.CountAsync("quota_samples") == 3
                && await ScalarLongAsync(
                    databasePath,
                    """
                    SELECT COUNT(*)
                    FROM quota_sample_admissions
                    WHERE account_scope_source = 'account_read_email_v1'
                      AND admission_state = 'accepted';
                    """) == 2
                && await ScalarLongAsync(
                    databasePath,
                    """
                    SELECT COUNT(DISTINCT material_fingerprint)
                    FROM quota_sample_admissions
                    WHERE account_scope_source = 'account_read_email_v1';
                    """) == 2
                && await ScalarLongAsync(
                    databasePath,
                    """
                    SELECT COUNT(DISTINCT series_key)
                    FROM quota_sample_admissions
                    WHERE account_scope_source = 'account_read_email_v1';
                    """) == 1,
                "Scoped quota bridge lost admission identity or a same-minute material change.");
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    """
                    SELECT COUNT(*)
                    FROM quota_sample_admissions
                    WHERE reason_code = 'legacy_current_v12';
                    """) == 1
                && await ScalarLongAsync(
                    databasePath,
                    """
                    SELECT occurrences
                    FROM metering_anomalies
                    WHERE anomaly_code = 'quota.account_scope_unavailable';
                    """) >= 1
                && windows.Any(
                    static window => window.WindowName == "secondary"
                        && window.Source == QuotaSources.CodexAppServerV2),
                "Unscoped valid quota disappeared instead of remaining legacy_current_v12.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static QuotaWindow BridgeQuota(
        string windowName,
        double usedPercent,
        DateTimeOffset fetchedAt,
        DateTimeOffset resetsAt) =>
        new(
            windowName,
            usedPercent,
            windowName == "primary" ? 300 : 10_080,
            resetsAt,
            "pro",
            ProvenanceGrade.OfficialLive)
        {
            Source = QuotaSources.CodexAppServerV2,
            FetchedAt = fetchedAt
        };

    private static async Task<long> ScalarLongAsync(
        string databasePath,
        string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task EnvironmentQuotaBackoffIgnoresActivityAndDemandCloseAsync()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-quota-environment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var repository = new TelemetryRepository(Path.Combine(directory, "quota.db"));
        await repository.InitializeAsync();
        var timeProvider = new ManualQuotaTimeProvider(
            new DateTimeOffset(2026, 8, 11, 0, 0, 0, TimeSpan.Zero));
        var runtimeMetrics = new RuntimeOperationMetrics();
        var dashboardDemand = 1;
        var fetchCount = 0;
        var secondFetch = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new CodexQuotaCollector(
            repository,
            _ =>
            {
                if (Interlocked.Increment(ref fetchCount) == 2)
                {
                    secondFetch.TrySetResult();
                }

                throw new UnauthorizedAccessException("fixture denied");
            },
            isCodexActive: () => true,
            options: new CodexQuotaCollectorOptions
            {
                ActiveInterval = TimeSpan.FromMinutes(1),
                IdleInterval = TimeSpan.FromMinutes(1),
                DormantInterval = TimeSpan.FromMinutes(1),
                DemandObservationInterval = TimeSpan.FromMinutes(1),
                InitialFailureBackoff = TimeSpan.FromMinutes(1),
                MaximumFailureBackoff = TimeSpan.FromMinutes(15),
                EnvironmentFailureProbeInterval = TimeSpan.FromMinutes(30),
                MinimumActivityWakeCooldown = TimeSpan.FromSeconds(30),
                RetryJitterRatio = 0
            },
            timeProvider: timeProvider,
            runtimeMetrics: runtimeMetrics,
            isQuotaDemanded: () => Volatile.Read(ref dashboardDemand) == 1,
            jitterSample: () => 0.5);

        using var cancellation = new CancellationTokenSource();
        var run = collector.RunAsync(cancellation.Token);
        try
        {
            await WaitForConditionWithoutDelayAsync(
                () => Volatile.Read(ref fetchCount) == 1
                    && timeProvider.CreatedTimerCount >= 1,
                "Environment failure did not enter its slow probe interval.");
            Volatile.Write(ref dashboardDemand, 0);
            runtimeMetrics.MarkCodexActivity();
            runtimeMetrics.MarkCodexActivity();
            timeProvider.Advance(TimeSpan.FromMinutes(1));
            await WaitForConditionWithoutDelayAsync(
                () => timeProvider.CreatedTimerCount >= 2,
                "Environment wait did not continue after ignored activity.");
            Expect(
                Volatile.Read(ref fetchCount) == 1,
                "Activity or dashboard close caused an immediate environment retry.");

            Volatile.Write(ref dashboardDemand, 1);
            timeProvider.Advance(TimeSpan.FromMinutes(1));
            await secondFetch.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Expect(
                Volatile.Read(ref fetchCount) == 2,
                "A positive dashboard-demand edge could not interrupt environment backoff.");
        }
        finally
        {
            cancellation.Cancel();
            timeProvider.Advance(TimeSpan.FromHours(1));
            try
            {
                await run;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task SuccessfulQuotaCooldownCoalescesActivityAsync()
    {
        await RunDeterministicQuotaCooldownAsync(
            successful: true,
            expectedCooldown: TimeSpan.FromMinutes(1));
    }

    private static async Task TransientQuotaCooldownCannotBeBypassedByActivityAsync()
    {
        await RunDeterministicQuotaCooldownAsync(
            successful: false,
            expectedCooldown: TimeSpan.FromSeconds(30));
    }

    private static async Task RunDeterministicQuotaCooldownAsync(
        bool successful,
        TimeSpan expectedCooldown)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-quota-cooldown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var repository = new TelemetryRepository(Path.Combine(directory, "quota.db"));
        await repository.InitializeAsync();
        var timeProvider = new ManualQuotaTimeProvider(
            new DateTimeOffset(2026, 8, 11, 0, 0, 0, TimeSpan.Zero));
        var runtimeMetrics = new RuntimeOperationMetrics();
        var fetchCount = 0;
        var secondFetch = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new CodexQuotaCollector(
            repository,
            _ =>
            {
                var count = Interlocked.Increment(ref fetchCount);
                if (count == 2)
                {
                    secondFetch.TrySetResult();
                }

                var fetchedAt = timeProvider.GetUtcNow();
                return Task.FromResult(
                    successful
                        ? new CodexQuotaFetchResult(
                            "ready",
                            null,
                            new[]
                            {
                                new QuotaWindow(
                                    "primary",
                                    10 + count,
                                    300,
                                    fetchedAt.AddHours(1),
                                    "pro",
                                    ProvenanceGrade.OfficialLive)
                                {
                                    Source = QuotaSources.CodexAppServerV2,
                                    FetchedAt = fetchedAt
                                }
                            },
                            fetchedAt,
                            "fixture")
                        : new CodexQuotaFetchResult(
                            "degraded",
                            "app_server_timeout",
                            Array.Empty<QuotaWindow>(),
                            fetchedAt,
                            "fixture"));
            },
            isCodexActive: () => true,
            options: new CodexQuotaCollectorOptions
            {
                ActiveInterval = TimeSpan.FromMinutes(1),
                IdleInterval = TimeSpan.FromMinutes(1),
                DormantInterval = TimeSpan.FromMinutes(1),
                DemandObservationInterval = expectedCooldown,
                InitialFailureBackoff = TimeSpan.FromMinutes(1),
                MaximumFailureBackoff = TimeSpan.FromMinutes(15),
                MinimumActivityWakeCooldown = TimeSpan.FromSeconds(30),
                RetryJitterRatio = 0
            },
            timeProvider: timeProvider,
            runtimeMetrics: runtimeMetrics,
            jitterSample: () => 0.5);

        using var cancellation = new CancellationTokenSource();
        var run = collector.RunAsync(cancellation.Token);
        try
        {
            await WaitForConditionWithoutDelayAsync(
                () => Volatile.Read(ref fetchCount) == 1
                    && timeProvider.CreatedTimerCount >= 1,
                "Quota collector did not enter its deterministic cooldown.");
            runtimeMetrics.MarkCodexActivity();
            runtimeMetrics.MarkCodexActivity();
            runtimeMetrics.MarkCodexActivity();

            timeProvider.Advance(expectedCooldown - TimeSpan.FromTicks(1));
            await Task.Yield();
            Expect(
                Volatile.Read(ref fetchCount) == 1,
                successful
                    ? "Activity bypassed the successful refresh interval."
                    : "Activity bypassed the minimum transient cooldown.");

            timeProvider.Advance(TimeSpan.FromTicks(1));
            await secondFetch.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Expect(
                Volatile.Read(ref fetchCount) == 2,
                "Accumulated activity was not coalesced into exactly one due fetch.");
        }
        finally
        {
            cancellation.Cancel();
            timeProvider.Advance(TimeSpan.FromHours(1));
            try
            {
                await run;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WaitForConditionWithoutDelayAsync(
        Func<bool> condition,
        string failureMessage)
    {
        for (var attempt = 0; attempt < 256 && !condition(); attempt++)
        {
            await Task.Yield();
        }

        Expect(condition(), failureMessage);
    }

    private static async Task QuotaThrownFailuresRetainTheirRetryDispositionAsync()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-quota-thrown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "quota.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        try
        {
            var fetchFailureCollector = new CodexQuotaCollector(
                repository,
                _ => throw new TimeoutException("fixture timeout"),
                isCodexActive: () => true,
                jitterSample: () => 0.5);
            var fetchAttempt = await fetchFailureCollector.ExecuteAttemptAsync();
            Expect(
                fetchAttempt.Result?.FailureCode == "quota_fetch_timeout"
                && fetchAttempt.FailureDisposition
                    == CodexQuotaFailureDisposition.Transient,
                "A thrown fetch failure did not survive the integrated attempt as transient.");

            var deniedFetchCollector = new CodexQuotaCollector(
                repository,
                _ => throw new UnauthorizedAccessException("fixture denied"),
                isCodexActive: () => true,
                jitterSample: () => 0.5);
            var deniedFetchAttempt = await deniedFetchCollector.ExecuteAttemptAsync();
            Expect(
                deniedFetchAttempt.Result?.FailureCode == "quota_fetch_access_denied"
                && deniedFetchAttempt.FailureDisposition
                    == CodexQuotaFailureDisposition.Environment,
                "A thrown fetch permission failure entered the transient hot-retry path.");

            var policyMetrics = new RuntimeOperationMetrics();
            var dashboardDemand = 1;
            var environmentPolicyCollector = new CodexQuotaCollector(
                repository,
                _ => throw new UnauthorizedAccessException("fixture denied"),
                isCodexActive: () => true,
                runtimeMetrics: policyMetrics,
                isQuotaDemanded: () => Volatile.Read(ref dashboardDemand) == 1,
                jitterSample: () => 0.5);
            var demandAtFailure = environmentPolicyCollector.GetDemandState();
            var environmentAttempt =
                await environmentPolicyCollector.ExecuteAttemptAsync();
            environmentPolicyCollector.RecordAttempt(
                demandAtFailure,
                retryPending: environmentAttempt.FailureDisposition
                    != CodexQuotaFailureDisposition.None);
            Volatile.Write(ref dashboardDemand, 0);
            policyMetrics.MarkCodexActivity();
            policyMetrics.MarkCodexActivity();
            var afterClosedDashboardAndActivity =
                environmentPolicyCollector.GetDemandState();
            Expect(
                !CodexQuotaCollector.HasDemandChanged(
                    demandAtFailure,
                    afterClosedDashboardAndActivity,
                    allowActivityWake: false),
                "Closing dashboard demand or continuous activity bypassed environment backoff.");
            Expect(
                CodexQuotaCollector.HasDemandChanged(
                    demandAtFailure,
                    afterClosedDashboardAndActivity,
                    allowActivityWake: true),
                "Transient backoff stopped responding to a newer real activity revision.");

            var closedDemandBaseline = afterClosedDashboardAndActivity;
            Volatile.Write(ref dashboardDemand, 1);
            Expect(
                CodexQuotaCollector.HasDemandChanged(
                    closedDemandBaseline,
                    environmentPolicyCollector.GetDemandState(),
                    allowActivityWake: false),
                "A positive dashboard-demand edge could not interrupt environment backoff.");

            var inaccessibleStore = new TelemetryRepository(directory);
            var storeFailureCollector = new CodexQuotaCollector(
                inaccessibleStore,
                _ => Task.FromResult(
                    new CodexQuotaFetchResult(
                        "ready",
                        null,
                        new[]
                        {
                            new QuotaWindow(
                                "primary",
                                10,
                                300,
                                DateTimeOffset.UtcNow.AddHours(1),
                                "pro",
                                ProvenanceGrade.OfficialLive)
                            {
                                Source = QuotaSources.CodexAppServerV2,
                                FetchedAt = DateTimeOffset.UtcNow
                            }
                        },
                        DateTimeOffset.UtcNow,
                        "fixture")),
                isCodexActive: () => true,
                jitterSample: () => 0.5);
            var storeAttempt = await storeFailureCollector.ExecuteAttemptAsync();
            Expect(
                storeAttempt.Result is null
                && storeAttempt.FailureDisposition
                    == CodexQuotaFailureDisposition.Environment,
                "An inaccessible durable store was collapsed into the transient hot-retry path.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task ReconciliationActivityRequiresFreshOrIncrementalEvidenceAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-activity-reconcile-" + Guid.NewGuid().ToString("N"));
        var sessionsRoot = Path.Combine(root, "sessions", "2026", "08", "11");
        Directory.CreateDirectory(sessionsRoot);
        var initialId = "00000000-0000-0000-0000-00000000a401";
        var initialPath = Path.Combine(sessionsRoot, $"rollout-{initialId}.jsonl");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            initialPath,
            ActivityMetaLine(initialId, now.AddDays(-8)) + "\n"
            + ActivityTokenLine(now.AddDays(-8), 100) + "\n");
        File.SetLastWriteTimeUtc(initialPath, now.AddDays(-8).UtcDateTime);

        var repository = new TelemetryRepository(Path.Combine(root, "activity.db"));
        await repository.InitializeAsync();
        var runtimeMetrics = new RuntimeOperationMetrics();
        var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = Path.Combine(root, "sessions"),
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 1,
                RuntimeMetrics = runtimeMetrics
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        try
        {
            await collector.StartAsync();
            Expect(
                runtimeMetrics.GetCodexActivitySignal().Revision == 0,
                "Warm indexing historical JSONL incorrectly signaled live activity.");
            Expect(
                !collector.HasRecentSourceActivity(TimeSpan.FromMinutes(2)),
                "Warm indexing historical JSONL incorrectly marked recent source activity.");

            var oldId = "00000000-0000-0000-0000-00000000a402";
            var oldPath = Path.Combine(sessionsRoot, $"rollout-{oldId}.jsonl");
            await File.WriteAllTextAsync(
                oldPath,
                ActivityMetaLine(oldId, now.AddDays(-7)) + "\n"
                + ActivityTokenLine(now.AddDays(-7), 50) + "\n");
            File.SetLastWriteTimeUtc(oldPath, now.AddDays(-7).UtcDateTime);
            await collector.ReconcileAsync();
            await collector.ReconcileAsync();
            Expect(
                runtimeMetrics.GetCodexActivitySignal().Revision == 0,
                "A historical checkpoint-less file or repeated unchanged pass woke quota polling.");

            var freshId = "00000000-0000-0000-0000-00000000a403";
            var freshPath = Path.Combine(sessionsRoot, $"rollout-{freshId}.jsonl");
            await File.WriteAllTextAsync(
                freshPath,
                ActivityMetaLine(freshId, now) + "\n"
                + ActivityTokenLine(now, 25) + "\n");
            await collector.ReconcileAsync();
            var afterFresh = runtimeMetrics.GetCodexActivitySignal().Revision;
            Expect(
                afterFresh == 1,
                "A genuinely fresh accepted JSONL source did not signal activity exactly once.");
            Expect(
                collector.HasRecentSourceActivity(TimeSpan.FromMinutes(2)),
                "A genuinely fresh accepted JSONL source was not visible to maintenance scheduling.");

            await collector.ReconcileAsync();
            Expect(
                runtimeMetrics.GetCodexActivitySignal().Revision == afterFresh,
                "An unchanged follow-up reconciliation duplicated the activity signal.");

            await File.AppendAllTextAsync(
                initialPath,
                ActivityTokenLine(DateTimeOffset.UtcNow, 110) + "\n");
            await collector.ReconcileAsync();
            Expect(
                runtimeMetrics.GetCodexActivitySignal().Revision == afterFresh + 1,
                "A durable accepted JSONL append did not signal activity exactly once.");
        }
        finally
        {
            await collector.StopAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string ActivityMetaLine(
        string sessionId,
        DateTimeOffset timestamp) =>
        System.Text.Json.JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    cwd = @"C:\workspace",
                    cli_version = "fixture"
                }
            });

    private static string ActivityTokenLine(
        DateTimeOffset timestamp,
        long total)
    {
        var usage = new
        {
            input_tokens = total,
            cached_input_tokens = 0,
            cache_write_input_tokens = 0,
            output_tokens = 0,
            reasoning_output_tokens = 0,
            total_tokens = total
        };
        return System.Text.Json.JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        last_token_usage = usage,
                        total_token_usage = usage,
                        model_context_window = 1000
                    }
                }
            });
    }

    private static void QuotaPollingUsesActivityRevisionInsteadOfPersistentProcess()
    {
        var runtimeMetrics = new RuntimeOperationMetrics();
        var isDemanded = 0;
        var repository = new TelemetryRepository(
            Path.Combine(
                Path.GetTempPath(),
                "tokenscope-quota-activity-" + Guid.NewGuid().ToString("N") + ".db"));
        var collector = new CodexQuotaCollector(
            repository,
            _ => throw new InvalidOperationException("Policy test must not fetch."),
            isCodexActive: () => true,
            runtimeMetrics: runtimeMetrics,
            isQuotaDemanded: () => Volatile.Read(ref isDemanded) == 1,
            jitterSample: () => 0.5);

        var activation = collector.GetDemandState();
        Expect(
            activation.ShouldFetch
            && activation.IsProcessActivation
            && activation.Reason == "codex_process_activated",
            "A newly observed Codex process did not permit its one initial quota probe.");

        collector.RecordAttempt(activation, retryPending: false);
        var persistent = collector.GetDemandState();
        Expect(
            persistent.IsCodexActive
            && !persistent.ShouldFetch
            && !persistent.IsProcessActivation,
            "A persistent Codex app process was treated as continuing task activity.");

        runtimeMetrics.MarkCodexActivity();
        runtimeMetrics.MarkCodexActivity();
        var activity = collector.GetDemandState();
        Expect(
            activity.ShouldFetch
            && activity.HasNewActivity
            && activity.ActivityRevision == persistent.ActivityRevision + 2
            && activity.Reason == "codex_activity_advanced"
            && CodexQuotaCollector.HasDemandChanged(persistent, activity),
            "A newly accepted JSONL activity revision did not wake quota polling.");
        Expect(
            !CodexQuotaCollector.HasDemandChanged(
                persistent,
                activity,
                allowActivityWake: false),
            "Continuous activity bypassed the successful refresh interval.");

        collector.RecordAttempt(activity, retryPending: false);
        Expect(
            !collector.GetDemandState().ShouldFetch,
            "An acknowledged activity revision remained permanently active.");

        Volatile.Write(ref isDemanded, 1);
        var dashboard = collector.GetDemandState();
        Expect(
            dashboard.ShouldFetch
            && dashboard.IsQuotaDemanded
            && dashboard.Reason == "quota_consumer_active",
            "Explicit dashboard demand did not override the dormant activity gate.");
    }

    private static void QuotaFailurePolicyIsClassifiedAndJitteredDeterministically()
    {
        static CodexQuotaFetchResult Failed(string code) =>
            new(
                "degraded",
                code,
                Array.Empty<QuotaWindow>(),
                DateTimeOffset.UnixEpoch,
                null);

        foreach (var code in new[]
                 {
                     "app_server_timeout",
                     "rate_limits_connection_closed",
                     "app_server_exit_failed",
                     "rate_limits_rpc_-32001",
                     "sqlite_busy",
                     "quota_fetch_failed"
                 })
        {
            Expect(
                CodexQuotaCollector.ClassifyFailure(Failed(code))
                    == CodexQuotaFailureDisposition.Transient,
                $"Retryable quota failure '{code}' was not classified as transient.");
        }

        Expect(
            CodexQuotaCollector.ClassifyStorageFailure(new IOException("fixture"))
                == CodexQuotaFailureDisposition.Environment
            && CodexQuotaCollector.ClassifyStorageFailure(
                new UnauthorizedAccessException("fixture"))
                == CodexQuotaFailureDisposition.Environment,
            "I/O or permission storage failures were not conservatively slow-probed.");

        foreach (var code in new[]
                 {
                     "cli_access_denied",
                     "cli_unavailable",
                     "rate_limits_missing",
                     "rate_limits_rpc_-32601",
                     "invalid_response_json"
                 })
        {
            Expect(
                CodexQuotaCollector.ClassifyFailure(Failed(code))
                    == CodexQuotaFailureDisposition.Environment,
                $"Environment/schema quota failure '{code}' was put in the hot retry loop.");
        }

        var options = new CodexQuotaCollectorOptions
        {
            InitialFailureBackoff = TimeSpan.FromMinutes(1),
            MaximumFailureBackoff = TimeSpan.FromMinutes(15),
            EnvironmentFailureProbeInterval = TimeSpan.FromMinutes(30),
            RetryJitterRatio = 0.2
        };
        Expect(
            CodexQuotaCollector.CalculateFailureDelay(
                CodexQuotaFailureDisposition.Transient,
                1,
                options,
                0) == TimeSpan.FromSeconds(48)
            && CodexQuotaCollector.CalculateFailureDelay(
                CodexQuotaFailureDisposition.Transient,
                2,
                options,
                0.5) == TimeSpan.FromMinutes(2)
            && CodexQuotaCollector.CalculateFailureDelay(
                CodexQuotaFailureDisposition.Transient,
                99,
                options,
                1) == TimeSpan.FromMinutes(15)
            && CodexQuotaCollector.CalculateFailureDelay(
                CodexQuotaFailureDisposition.Environment,
                0,
                options,
                0.5) == TimeSpan.FromMinutes(30),
            "Quota retry delay lost exponential cap, slow environment probe, or deterministic jitter.");

        var rejectedNaN = false;
        try
        {
            _ = new CodexQuotaCollector(
                new TelemetryRepository(
                    Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db")),
                _ => throw new InvalidOperationException(),
                options: options with { RetryJitterRatio = double.NaN });
        }
        catch (ArgumentOutOfRangeException)
        {
            rejectedNaN = true;
        }

        Expect(rejectedNaN, "NaN retry jitter was accepted into the polling loop.");
    }

    private static async Task QuotaBackoffWakesOnDemandChangeAsync()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-quota-wakeup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "quota.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var isActive = 1;
        var isDemanded = 0;
        var fetchCount = 0;
        var firstFetch = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFetch = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new CodexQuotaCollector(
            repository,
            _ =>
            {
                var current = Interlocked.Increment(ref fetchCount);
                if (current == 1)
                {
                    firstFetch.TrySetResult();
                }
                else if (current == 2)
                {
                    secondFetch.TrySetResult();
                }

                return Task.FromResult(
                    new CodexQuotaFetchResult(
                        "degraded",
                        "fixture_unavailable",
                        Array.Empty<QuotaWindow>(),
                        DateTimeOffset.UtcNow,
                        null));
            },
            isCodexActive: () => Volatile.Read(ref isActive) == 1,
            options: new CodexQuotaCollectorOptions
            {
                ActiveInterval = TimeSpan.FromSeconds(5),
                IdleInterval = TimeSpan.FromSeconds(5),
                DormantInterval = TimeSpan.FromSeconds(5),
                DemandObservationInterval = TimeSpan.FromMilliseconds(20),
                InitialFailureBackoff = TimeSpan.FromSeconds(5),
                MaximumFailureBackoff = TimeSpan.FromSeconds(5)
            },
            isQuotaDemanded: () => Volatile.Read(ref isDemanded) == 1);

        using var cancellation = new CancellationTokenSource();
        var run = collector.RunAsync(cancellation.Token);
        try
        {
            await firstFetch.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Volatile.Write(ref isActive, 0);
            Volatile.Write(ref isDemanded, 1);
            await secondFetch.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Expect(
                fetchCount >= 2,
                "Quota backoff did not wake when dashboard demand replaced Codex activity.");
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await run;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AccountUsageRemainsSeparateOfficialActivity()
    {
        var fetchedAt = new DateTimeOffset(2026, 8, 10, 4, 0, 0, TimeSpan.Zero);
        var result = CodexAppServerAccountUsageClient.ParseResult(
            """
            {
              "summary": {
                "lifetimeTokens": 123456,
                "peakDailyTokens": null,
                "longestRunningTurnSec": 321,
                "currentStreakDays": 4,
                "longestStreakDays": 12
              },
              "dailyUsageBuckets": [
                { "startDate": "2026-08-09", "tokens": 70 },
                { "startDate": "2026-08-08", "tokens": 50 }
              ]
            }
            """,
            fetchedAt,
            "0.147.0");

        Expect(
            result.State == "ready"
            && result.FailureCode is null
            && result.Summary?.LifetimeTokens == 123456
            && result.Summary.PeakDailyTokens is null
            && result.DailyUsageBuckets.Count == 2
            && result.DailyUsageBuckets[0].StartDate == new DateOnly(2026, 8, 8)
            && result.Source == OfficialAccountActivitySnapshot.SourceId
            && result.Provenance == ProvenanceGrade.OfficialLive,
            "Official account activity did not retain its independent source contract.");
        Expect(
            !string.Equals(
                result.Source,
                QuotaSources.CodexLocalJsonl,
                StringComparison.Ordinal),
            "Account activity was mislabeled as local exact evidence.");
        Expect(
            CodexAppServerProtocolContract.ProtocolVersion == 2
            && !CodexAppServerProtocolContract.ExperimentalApiEnabled
            && CodexAppServerProtocolContract.Lifetime == "one_shot",
            "App-server protocol drifted from the stable, one-shot contract.");
    }

    private static void AccountUsageParserFailsClosedOnInvalidFields()
    {
        var result = CodexAppServerAccountUsageClient.ParseResult(
            """
            {
              "summary": {
                "lifetimeTokens": 10,
                "peakDailyTokens": -1,
                "longestRunningTurnSec": null,
                "currentStreakDays": 2147483648,
                "longestStreakDays": 2
              },
              "dailyUsageBuckets": [
                { "startDate": "not-a-date", "tokens": 20 }
              ]
            }
            """,
            DateTimeOffset.UtcNow);

        var summary = result.Summary;
        Expect(
            result.State == "partial"
            && result.FailureCode == "invalid_peak_daily_tokens"
            && summary is not null
            && summary.PeakDailyTokens is null
            && summary.CurrentStreakDays is null
            && result.DailyUsageBuckets.Count == 0,
            "Invalid account activity fields were coerced into official evidence.");
    }

    private static async Task IdleQuotaLoopDoesNotInvokeFetcherAsync()
    {
        var fetchCount = 0;
        var repository = new TelemetryRepository(
            Path.Combine(
                Path.GetTempPath(),
                "tokenscope-quota-demand-" + Guid.NewGuid().ToString("N") + ".db"));
        var collector = new CodexQuotaCollector(
            repository,
            _ =>
            {
                Interlocked.Increment(ref fetchCount);
                return Task.FromResult(
                    new CodexQuotaFetchResult(
                        "degraded",
                        "unexpected_fetch",
                        Array.Empty<QuotaWindow>(),
                        DateTimeOffset.UtcNow,
                        null));
            },
            isCodexActive: () => false,
            options: new CodexQuotaCollectorOptions
            {
                ActiveInterval = TimeSpan.FromMilliseconds(10),
                IdleInterval = TimeSpan.FromMilliseconds(10),
                DormantInterval = TimeSpan.FromMilliseconds(20),
                InitialFailureBackoff = TimeSpan.FromMilliseconds(10),
                MaximumFailureBackoff = TimeSpan.FromMilliseconds(20)
            },
            isQuotaDemanded: () => false);

        var demand = collector.GetDemandState();
        using var cancellation = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(75));
        try
        {
            await collector.RunAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }

        Expect(
            !demand.ShouldFetch
            && demand.Reason == "idle_without_quota_demand"
            && fetchCount == 0,
            "An idle quota loop invoked the app-server fetcher without demand.");

        var demandedCollector = new CodexQuotaCollector(
            repository,
            _ => Task.FromResult(
                new CodexQuotaFetchResult(
                    "degraded",
                    "not_executed",
                    Array.Empty<QuotaWindow>(),
                    DateTimeOffset.UtcNow,
                    null)),
            isCodexActive: () => false,
            isQuotaDemanded: () => true);
        Expect(
            demandedCollector.GetDemandState() is
            {
                ShouldFetch: true,
                Reason: "quota_consumer_active"
            },
            "The quota consumer demand hook did not enable an on-demand poll.");
    }

    private static void RateCardsExposeCoverageAndStaleness()
    {
        var verifiedAt = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
        var staleAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var beforeCardAt = new DateTimeOffset(2026, 8, 10, 12, 0, 0, TimeSpan.Zero);
        Expect(
            CodexCreditRateCard.Metadata.VerificationStatus == "verified_official"
            && CodexCreditRateCard.Metadata.EffectiveOn == new DateOnly(2026, 10, 24)
            && CodexCreditRateCard.EvaluateCoverage("gpt-6.1-sol", verifiedAt)
                == RateCardCoverageState.Verified
            && CodexCreditRateCard.EvaluateCoverage("gpt-5.6-sol", verifiedAt)
                == RateCardCoverageState.Verified
            && CodexCreditRateCard.EvaluateCoverage("gpt-5.6-sol", beforeCardAt)
                == RateCardCoverageState.NotYetEffective
            && CodexCreditRateCard.EvaluateCoverage("gpt-5.6-sol", staleAt)
                == RateCardCoverageState.Stale
            && CodexCreditRateCard.EvaluateCoverage("gpt-future", verifiedAt)
                == RateCardCoverageState.UnknownModel
            && CodexCreditRateCard.Estimate("gpt-future", 1, 0, 1, 0) is null
            && CodexCreditRateCard.Estimate(
                "gpt-5.6-sol",
                1,
                0,
                1,
                0,
                staleAt) is null,
            "Codex credit rate-card coverage did not fail closed.");
        Expect(
            OpenAiApiStandardRateCard.Metadata.CoveragePolicy.Contains(
                "standard_api",
                StringComparison.Ordinal)
            && OpenAiApiStandardRateCard.EvaluateCoverage("gpt-future", verifiedAt)
                == RateCardCoverageState.UnknownModel
            && OpenAiApiStandardRateCard.Estimate(
                "gpt-future",
                1,
                0,
                0,
                1,
                0) is null
            && OpenAiApiStandardRateCard.Estimate(
                "gpt-5.6-sol",
                1,
                0,
                0,
                1,
                0,
                staleAt) is null,
            "API equivalent rates guessed an unknown model or lost coverage metadata.");
    }

    private static void UsageReportSeparatesCostAndTokenProvenance()
    {
        var from = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var row = new UsageReportRow(
            from,
            from.AddHours(1),
            "all",
            "All",
            1,
            0,
            0,
            1,
            0,
            2,
            1,
            1,
            "full",
            0.01m,
            "credits",
            CodexCreditRateCard.SourceId,
            ProvenanceGrade.LocalExact);
        var totals = new UsageReportTotals(
            1,
            0,
            0,
            1,
            0,
            2,
            1,
            1,
            0.01m,
            "credits",
            CodexCreditRateCard.SourceId,
            ProvenanceGrade.LocalExact);
        var report = new UsageReportSnapshot(
            from,
            from,
            from.AddHours(1),
            "hour",
            "UTC",
            "none",
            "fixture",
            new TokenAnalyticsFilter(),
            [row],
            totals,
            false);
        var csv = UsageReportService.ToCsv(report);

        Expect(
            row.CostProvenance == ProvenanceGrade.DerivedEstimate
            && totals.CostProvenance == ProvenanceGrade.DerivedEstimate
            && row.Provenance == ProvenanceGrade.LocalExact
            && csv.Contains(
                "cost_provenance,token_provenance",
                StringComparison.Ordinal)
            && csv.Contains(
                "DerivedEstimate,LocalExact",
                StringComparison.Ordinal),
            "A rate-card estimate inherited local-exact token provenance.");
    }

    private static void ProcessRootsDeduplicateNestedCodexNames()
    {
        var names = new Dictionary<int, string>
        {
            [10] = "Codex",
            [11] = "codex.exe",
            [12] = "node",
            [20] = "Codex",
            [30] = "CodexBar",
            [31] = "mycodex"
        };
        var parents = new Dictionary<int, int>
        {
            [11] = 10,
            [12] = 11
        };
        var classified = CodexProcessMonitor.ClassifyProcessTree(names, parents);

        Expect(
            classified.Values.Count(static item => item.ProcessRole == "codex-root") == 2
            && classified[11].ProcessRole == "descendant"
            && classified[11].RootProcessId == 10
            && classified[11].ClassificationReason
                == "nested_codex_name_deduplicated_by_parent"
            && classified[12].TreeDepth == 2
            && classified[12].ClassificationTrusted
            && !classified.ContainsKey(30)
            && !classified.ContainsKey(31),
            "Nested Codex processes were double-counted or lost classification reasons.");

        var desktopNames = new Dictionary<int, string>
        {
            [39] = "explorer",
            [40] = "ChatGPT.exe",
            [41] = "codex.exe",
            [42] = "node_repl.exe",
            [43] = "ChatGPT.exe"
        };
        var desktopParents = new Dictionary<int, int>
        {
            [40] = 39,
            [41] = 40,
            [42] = 41,
            [43] = 40
        };
        var desktopClassified = CodexProcessMonitor.ClassifyProcessTree(
            desktopNames,
            desktopParents,
            trustedDesktopParentIds: new HashSet<int> { 40 });
        Expect(
            desktopClassified.Values.Count(static item =>
                item.ProcessRole == "codex-root") == 1
            && desktopClassified[40].ClassificationReason
                == "trusted_codex_desktop_direct_parent"
            && desktopClassified[41].RootProcessId == 40
            && desktopClassified[42].RootProcessId == 40
            && desktopClassified[43].RootProcessId == 40
            && !desktopClassified.ContainsKey(39),
            "A trusted Codex desktop parent was not promoted without its shell ancestor.");

        var shellNames = new Dictionary<int, string>
        {
            [50] = "powershell.exe",
            [51] = "codex.exe",
            [52] = "python.exe"
        };
        var shellParents = new Dictionary<int, int>
        {
            [51] = 50,
            [52] = 51
        };
        var shellClassified = CodexProcessMonitor.ClassifyProcessTree(
            shellNames,
            shellParents);
        Expect(
            shellClassified[51].ProcessRole == "codex-root"
            && shellClassified[52].RootProcessId == 51
            && !shellClassified.ContainsKey(50),
            "A generic shell was incorrectly promoted into a Codex process root.");

        var programFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);
        var packageRoot = Path.Combine(
            programFiles,
            "WindowsApps",
            "OpenAI.Codex_26.803.10989.0_x64__fixture");
        var parentIdentity = new CodexProcessMonitor.ProcessIdentityEvidence(
            "ChatGPT.exe",
            Path.Combine(packageRoot, "app", "ChatGPT.exe"),
            "OpenAI OpCo, LLC",
            "Codex",
            "Codex",
            new DateTimeOffset(2026, 8, 12, 1, 0, 0, TimeSpan.Zero));
        var childIdentity = new CodexProcessMonitor.ProcessIdentityEvidence(
            "codex.exe",
            Path.Combine(packageRoot, "app", "resources", "codex.exe"),
            null,
            null,
            null,
            new DateTimeOffset(2026, 8, 12, 1, 0, 1, TimeSpan.Zero));
        // Store packages exist on Windows only. Anywhere else the same evidence has to be refused.
        Expect(
            CodexProcessMonitor.IsTrustedCodexDesktopParentIdentity(
                parentIdentity,
                childIdentity) == OperatingSystem.IsWindows(),
            "The official same-package Codex desktop identity was rejected on Windows, or trusted elsewhere.");
        Expect(
            !CodexProcessMonitor.IsTrustedCodexDesktopParentIdentity(
                parentIdentity with
                {
                    ExecutablePath = Path.Combine(
                        Path.GetTempPath(),
                        "OpenAI.Codex_fixture",
                        "app",
                        "ChatGPT.exe")
                },
                childIdentity)
            && !CodexProcessMonitor.IsTrustedCodexDesktopParentIdentity(
                parentIdentity with { ProductName = "ChatGPT" },
                childIdentity)
            && !CodexProcessMonitor.IsTrustedCodexDesktopParentIdentity(
                parentIdentity,
                childIdentity with
                {
                    StartedAt = parentIdentity.StartedAt.AddSeconds(-1)
                }),
            "A spoofed path, product, or impossible start order was trusted.");
    }

    private static void OtelStatesAndOwnershipAreExplicit()
    {
        var acceptedAt = new DateTimeOffset(2026, 8, 10, 5, 0, 0, TimeSpan.Zero);
        Expect(EvaluateOtel().State == CodexOtelStatusContract.Disabled,
            "OTel disabled state was not explicit.");
        Expect(EvaluateOtel(configured: true).State == CodexOtelStatusContract.Configured,
            "OTel configured state was not explicit.");
        Expect(EvaluateOtel(configured: true, listening: true).State
            == CodexOtelStatusContract.Listening,
            "OTel listening state was not explicit.");
        Expect(EvaluateOtel(
                configured: true,
                listening: true,
                accepted: true,
                acceptedAt: acceptedAt).State == CodexOtelStatusContract.Accepted,
            "OTel accepted state was not explicit.");
        Expect(EvaluateOtel(
                configured: true,
                listening: true,
                accepted: true,
                stale: true,
                acceptedAt: acceptedAt).State == CodexOtelStatusContract.Stale,
            "OTel stale state was not explicit.");
        var conflict = EvaluateOtel(
            configured: true,
            conflict: true,
            ownership: CodexOtelConfigurationOwnership.UserOwned);
        Expect(
            conflict.State == CodexOtelStatusContract.Conflict
            && !conflict.ConfigurationMutationAllowed,
            "A user-owned OTel conflict was eligible for automatic mutation.");
        var mixed = EvaluateOtel(
            configured: true,
            ownership: CodexOtelConfigurationOwnership.Mixed);
        Expect(
            !mixed.ConfigurationMutationAllowed,
            "A mixed-ownership OTel configuration was eligible for mutation.");
    }

    private static CodexOtelStatusContract EvaluateOtel(
        bool configured = false,
        bool listening = false,
        bool accepted = false,
        bool stale = false,
        bool conflict = false,
        DateTimeOffset? acceptedAt = null,
        CodexOtelConfigurationOwnership ownership =
            CodexOtelConfigurationOwnership.None)
    {
        return CodexOtelStatusContract.Evaluate(
            new CodexOtelStatusInput(
                ReceiverEnabled: configured || listening,
                ConfigurationComplete: configured,
                ConfigurationOwnership: ownership,
                ConfigurationConflict: conflict,
                ListenerActive: listening,
                AcceptedBatchObserved: accepted,
                AcceptedBatchStale: stale,
                LastAcceptedAtUtc: acceptedAt));
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

internal sealed class ManualQuotaTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _utcNow = initialUtc;
    private int _createdTimerCount;

    public int CreatedTimerCount => Volatile.Read(ref _createdTimerCount);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_sync)
        {
            _timers.Add(timer);
            timer.ChangeCore(dueTime, period, _utcNow);
            _createdTimerCount++;
        }

        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta));
        }

        ManualTimer[] due;
        lock (_sync)
        {
            _utcNow += delta;
            due = _timers
                .Where(timer => timer.IsDue(_utcNow))
                .ToArray();
            foreach (var timer in due)
            {
                timer.AdvanceCore(_utcNow);
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    private void Remove(ManualTimer timer)
    {
        lock (_sync)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(
        ManualQuotaTimeProvider owner,
        TimerCallback callback,
        object? state) : ITimer
    {
        private DateTimeOffset? _dueAt;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private int _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._sync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                ChangeCore(dueTime, period, owner._utcNow);
                return true;
            }
        }

        internal void ChangeCore(
            TimeSpan dueTime,
            TimeSpan period,
            DateTimeOffset now)
        {
            _dueAt = dueTime == Timeout.InfiniteTimeSpan
                ? null
                : now + dueTime;
            _period = period;
        }

        internal bool IsDue(DateTimeOffset now) =>
            Volatile.Read(ref _disposed) == 0
            && _dueAt is not null
            && _dueAt <= now;

        internal void AdvanceCore(DateTimeOffset now)
        {
            _dueAt = _period == Timeout.InfiniteTimeSpan
                ? null
                : now + _period;
        }

        internal void Fire()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                callback(state);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
