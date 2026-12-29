using System.Net;
using System.Reflection;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// Item 3 & Blocker 2 regression guard:
/// 1. Dashboard idle resource release drops in-memory dashboard read caches without
///    clearing SQLite connection pools (neither ReadWriteCreate nor ReadOnly status).
/// 2. StopAsync clears ALL pooled connections belonging to this host's database
///    (both ReadWriteCreate and ReadOnly status pools, including never-started hosts)
///    so the database file can immediately be opened exclusively / renamed without
///    calling global SqliteConnection.ClearAllPools(), while leaving warm pooled
///    connections for unrelated database paths untouched.
/// </summary>
internal static class DashboardIdlePoolRetentionSpecs
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-idle-pool-");
        try
        {
            var dbPath = Path.Combine(root.FullName, "idle-pool.db");
            var otherDbPath = Path.Combine(root.FullName, "other-warm.db");
            var neverStartedDbPath = Path.Combine(root.FullName, "never-started.db");
            var sessionsRoot = Path.Combine(root.FullName, "sessions");
            var webRoot = Path.Combine(root.FullName, "web");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(webRoot);

            // Warm an unrelated database pool to verify StopAsync never relies on global ClearAllPools().
            var otherRepo = new TelemetryRepository(otherDbPath);
            await otherRepo.InitializeAsync(runAccountingQualityDiagnostic: false);
            var otherPoolConnString = BuildPoolConnectionString(otherDbPath, SqliteOpenMode.ReadWriteCreate);
            const long otherSentinelCacheSize = -4321;
            await TagPooledConnectionsAsync(otherPoolConnString, count: 1, otherSentinelCacheSize);

            var repository = new TelemetryRepository(dbPath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            await repository.EnsureCodexRateLimitObservationSchemaAsync();
            var settings = new SettingsStore(Path.Combine(root.FullName, "settings.json"));
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false,
                    WarmSessionLimit = 4
                },
                new TelemetryIngestor(new CodexEventParser(), repository),
                repository);
            await using var host = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                dashboardIdleResourceReleaseDelay: TimeSpan.FromMilliseconds(350));
            await host.StartAsync();

            var token = host.GetDashboardUri().Fragment["#token=".Length..];
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.Add("X-TokenScope-Token", token);

            var rwPoolConnString = BuildPoolConnectionString(dbPath, SqliteOpenMode.ReadWriteCreate);
            var roPoolConnString = BuildPoolConnectionString(dbPath, SqliteOpenMode.ReadOnly);
            const long sentinelRwCacheSize = -1234;
            const long sentinelRoCacheSize = -2345;

            // Tag BOTH pools BEFORE issuing the requests that arm the idle release timer,
            // eliminating any race with the idle callback firing before tagging finishes.
            await TagPooledConnectionsAsync(rwPoolConnString, count: 6, sentinelRwCacheSize);
            await TagPooledConnectionsAsync(roPoolConnString, count: 2, sentinelRoCacheSize);

            // Warm the ReadOnly observation status pool and the ReadWrite dashboard read caches.
            foreach (var route in new[]
                     {
                         "api/v1/codex/rate-limit-observations/status",
                         "api/v1/activity/daily?days=7"
                     })
            {
                using var response = await client.GetAsync(new Uri(host.BaseUri!, route));
                Require(response.StatusCode == HttpStatusCode.OK, $"Warm request {route} failed: {response.StatusCode}.");
            }

            // Capture baseline idle count immediately before the final warm request so we wait
            // strictly for a post-tag idle release increment (never an earlier accumulated count).
            var baselineIdleReleaseCount = host.IdleDashboardResourceReleaseCount;
            using (var finalWarm = await client.GetAsync(new Uri(host.BaseUri!, "api/v1/live")))
            {
                Require(finalWarm.StatusCode == HttpStatusCode.OK,
                    $"Final warm request api/v1/live failed: {finalWarm.StatusCode}.");
            }

            Require(host.CachedDashboardReadModelCount > 0
                || host.IdleDashboardResourceReleaseCount > baselineIdleReleaseCount,
                "Expected warm dashboard read caches before idle release.");

            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (host.IdleDashboardResourceReleaseCount <= baselineIdleReleaseCount
                && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(25);
            }
            Require(host.IdleDashboardResourceReleaseCount > baselineIdleReleaseCount,
                $"Idle resource release count did not advance past baseline {baselineIdleReleaseCount}.");
            Require(host.CachedDashboardReadModelCount == 0,
                "Idle resource release must still drop in-memory dashboard read caches.");

            // Verify neither the ReadWriteCreate pool nor the ReadOnly status pool was cleared on idle.
            var retainedRw = await CountTaggedConnectionsAsync(rwPoolConnString, count: 6, sentinelRwCacheSize);
            Require(retainedRw > 0,
                "Idle resource release cleared the ReadWriteCreate SQLite connection pool (0 of 6 tagged connections retained).");
            var retainedRo = await CountTaggedConnectionsAsync(roPoolConnString, count: 2, sentinelRoCacheSize);
            Require(retainedRo > 0,
                "Idle resource release cleared the ReadOnly observation status SQLite pool (0 of 2 tagged connections retained).");

            // Hit the ReadOnly status endpoint right before StopAsync so its pool holds an active idle handle.
            using (var statusBeforeStop = await client.GetAsync(
                       new Uri(host.BaseUri!, "api/v1/codex/rate-limit-observations/status")))
            {
                Require(statusBeforeStop.StatusCode == HttpStatusCode.OK,
                    $"Status request before StopAsync failed: {statusBeforeStop.StatusCode}.");
            }

            // StopAsync must release BOTH ReadWriteCreate and ReadOnly pools WITHOUT calling ClearAllPools().
            await host.StopAsync();

            // Verify exclusive open and file rename succeed immediately BEFORE any ClearAllPools() call.
            VerifyExclusiveOpenAndRename(dbPath, Path.Combine(root.FullName, "idle-pool-renamed.db"));

            // Also verify via PRAGMA cache_size on both pools (covers Linux where FileShare.None is advisory).
            Require(await ReadSingleCacheSizeAsync(rwPoolConnString) != sentinelRwCacheSize,
                "StopAsync did not clear the idle ReadWriteCreate SQLite connection pool on shutdown.");
            Require(await ReadSingleCacheSizeAsync(roPoolConnString) != sentinelRoCacheSize,
                "StopAsync did not clear the idle ReadOnly observation status SQLite pool on shutdown.");

            // Verify the unrelated database's warm pooled connection is completely untouched.
            Require(await ReadSingleCacheSizeAsync(otherPoolConnString) == otherSentinelCacheSize,
                "StopAsync cleared an unrelated database's warm SQLite pool (must not call ClearAllPools).");

            // Verify StopAsync on a NEVER-STARTED host still cleans up both pools via outer finally.
            var neverStartedRepo = new TelemetryRepository(neverStartedDbPath);
            await neverStartedRepo.InitializeAsync(runAccountingQualityDiagnostic: false);
            await neverStartedRepo.EnsureCodexRateLimitObservationSchemaAsync();
            var nsRwConn = BuildPoolConnectionString(neverStartedDbPath, SqliteOpenMode.ReadWriteCreate);
            var nsRoConn = BuildPoolConnectionString(neverStartedDbPath, SqliteOpenMode.ReadOnly);
            await TagPooledConnectionsAsync(nsRwConn, count: 1, sentinelRwCacheSize);
            await TagPooledConnectionsAsync(nsRoConn, count: 1, sentinelRoCacheSize);
            _ = await neverStartedRepo.GetCodexRateLimitObservationStatsAsync();

            await using var nsCollector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false,
                    WarmSessionLimit = 4
                },
                new TelemetryIngestor(new CodexEventParser(), neverStartedRepo),
                neverStartedRepo);
            await using var neverStartedHost = new LocalDashboardHost(
                neverStartedRepo,
                nsCollector,
                settings,
                new CodexProcessMonitor(),
                webRoot);
            await neverStartedHost.StopAsync();

            VerifyExclusiveOpenAndRename(neverStartedDbPath, Path.Combine(root.FullName, "never-started-renamed.db"));
            Require(await ReadSingleCacheSizeAsync(nsRwConn) != sentinelRwCacheSize,
                "Never-started host StopAsync did not clear the ReadWriteCreate pool.");
            Require(await ReadSingleCacheSizeAsync(nsRoConn) != sentinelRoCacheSize,
                "Never-started host StopAsync did not clear the ReadOnly pool.");
            Require(await ReadSingleCacheSizeAsync(otherPoolConnString) == otherSentinelCacheSize,
                "Never-started host StopAsync disturbed an unrelated database's warm pool.");

            await ClaudeAttachedShutdownAsync(root.FullName, sessionsRoot, webRoot);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task ClaudeAttachedShutdownAsync(string rootDir, string sessionsRoot, string webRoot)
    {
        var fixtureRoot = Path.Combine(rootDir, "claude-fixture");
        Directory.CreateDirectory(fixtureRoot);
        var fixture = FixtureSources.Open(fixtureRoot);

        async Task<(TelemetryRepository Repo, string RepoPath, CodexCollector Collector,
            LocalDashboardHost Host, ClaudeCodeStore Store, ClaudeCodeCollector Claude)> CreateHostAsync(
                string dbName, string claudeName, string? webRootOverride = null)
        {
            var repoPath = Path.Combine(rootDir, dbName);
            var repo = new TelemetryRepository(repoPath);
            await repo.InitializeAsync(runAccountingQualityDiagnostic: false);
            var store = new ClaudeCodeStore(Path.Combine(rootDir, claudeName));
            await store.InitializeAsync();
            var claude = new ClaudeCodeCollector(store, Array.Empty<string>());
            var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false,
                    WarmSessionLimit = 4
                },
                new TelemetryIngestor(new CodexEventParser(), repo),
                repo);
            var settings = new SettingsStore(Path.Combine(rootDir, "claude-settings.json"));
            var host = new LocalDashboardHost(
                repo,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRootOverride ?? webRoot);
            host.AttachFixtureSources(fixture);
            return (repo, repoPath, collector, host, store, claude);
        }

        // 1. Never-started host with a host-owned Claude signal loop: StopAsync must
        // stop and await the loop before clearing pools, leaving no task to reopen them.
        {
            var (_, repoPath, collector, host, store, claude) =
                await CreateHostAsync("claude-never.db", "claude-never-store.db");
            await using (collector)
            await using (claude)
            await using (host)
            {
                host.AttachClaudeCode(store, claude);
                var signals = ReadPrivateField<ClaudeQuotaSignalCollector>(host, "_claudeQuotaSignals");
                await WaitUntilAsync(
                    () => signals.GetStatus().State is not ("not_started" or "catching_up"),
                    "Host-owned Claude signal loop did not complete an initial pass.");
                _ = await signals.Store.GetCountsAsync();
                var loopTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                Require(loopTask is not null,
                    "Never-started host did not start the host-owned Claude signal task.");

                await host.StopAsync();
                Require(signals.GetStatus().State == "stopped",
                    "Never-started host StopAsync left the host-owned Claude signal loop running.");
                Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                    "Never-started host StopAsync did not wait for and clear the Claude signal task.");
                Require(loopTask!.IsCompleted,
                    "Never-started host StopAsync returned before the Claude signal task exited.");
                VerifyExclusiveOpenAndRename(store.DatabasePath, store.DatabasePath + ".renamed");
                VerifyExclusiveOpenAndRename(repoPath, repoPath + ".renamed");
            }
        }

        // 2. Started host normal StopAsync with a host-owned Claude signal loop.
        {
            var (_, repoPath, collector, host, store, claude) =
                await CreateHostAsync("claude-started.db", "claude-started-store.db");
            await using (collector)
            await using (claude)
            await using (host)
            {
                host.AttachClaudeCode(store, claude);
                var signals = ReadPrivateField<ClaudeQuotaSignalCollector>(host, "_claudeQuotaSignals");
                await host.StartAsync();
                await WaitUntilAsync(
                    () => signals.GetStatus().State is not ("not_started" or "catching_up"),
                    "Started host's Claude signal loop did not complete an initial pass.");
                _ = await signals.Store.GetCountsAsync();
                var loopTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                Require(loopTask is not null,
                    "Started host did not start the host-owned Claude signal task.");

                await host.StopAsync();
                Require(signals.GetStatus().State == "stopped",
                    "Started host StopAsync left the host-owned Claude signal loop running.");
                Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                    "Started host StopAsync did not wait for and clear the Claude signal task.");
                Require(loopTask!.IsCompleted,
                    "Started host StopAsync returned before the Claude signal task exited.");
                VerifyExclusiveOpenAndRename(store.DatabasePath, store.DatabasePath + ".renamed");
                VerifyExclusiveOpenAndRename(repoPath, repoPath + ".renamed");
            }
        }

        // 3. StopAsync failure path: even when stopping the web application throws,
        // the owned Claude signal loop stops and all pools clear before leaving.
        {
            var (_, repoPath, collector, host, store, claude) =
                await CreateHostAsync("claude-throwing.db", "claude-throwing-store.db");
            await using (collector)
            await using (claude)
            await using (host)
            {
                host.AttachClaudeCode(store, claude);
                var signals = ReadPrivateField<ClaudeQuotaSignalCollector>(host, "_claudeQuotaSignals");
                await host.StartAsync();
                await WaitUntilAsync(
                    () => signals.GetStatus().State is not ("not_started" or "catching_up"),
                    "Throwing host's Claude signal loop did not complete an initial pass.");
                _ = await signals.Store.GetCountsAsync();
                var loopTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                Require(loopTask is not null,
                    "Throwing host did not start the host-owned Claude signal task.");

                try
                {
                    await host.StopAsync(new CancellationToken(canceled: true));
                }
                catch (OperationCanceledException)
                {
                }

                Require(signals.GetStatus().State == "stopped",
                    "StopAsync exception path left the host-owned Claude signal loop running.");
                Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                    "StopAsync exception path did not wait for and clear the Claude signal task.");
                Require(loopTask!.IsCompleted,
                    "StopAsync exception path returned before the Claude signal task exited.");
                VerifyExclusiveOpenAndRename(store.DatabasePath, store.DatabasePath + ".renamed");
                VerifyExclusiveOpenAndRename(repoPath, repoPath + ".renamed");
            }
        }

        // 4. Startup failure (missing webRoot) with an attached host-owned loop releases
        // both the Claude signal task and the pools without a manual StopAsync.
        {
            var missingWebRoot = Path.Combine(rootDir, "missing-web-root");
            Require(!Directory.Exists(missingWebRoot), "Missing webRoot unexpectedly exists.");
            var (_, repoPath, collector, host, store, claude) =
                await CreateHostAsync("claude-startup-failed.db", "claude-startup-failed-store.db", missingWebRoot);
            await using (collector)
            await using (claude)
            await using (host)
            {
                host.AttachClaudeCode(store, claude);
                var signals = ReadPrivateField<ClaudeQuotaSignalCollector>(host, "_claudeQuotaSignals");
                await WaitUntilAsync(
                    () => signals.GetStatus().State is not ("not_started" or "catching_up"),
                    "Failing host's Claude signal loop did not complete an initial pass.");
                _ = await signals.Store.GetCountsAsync();
                var originalTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                Require(originalTask is not null,
                    "Failing host did not start the host-owned Claude signal task.");

                var threw = false;
                try
                {
                    await host.StartAsync();
                }
                catch (DirectoryNotFoundException)
                {
                    threw = true;
                }

                Require(threw, "StartAsync with a missing webRoot did not throw DirectoryNotFoundException.");
                Require(signals.GetStatus().State == "stopped",
                    "Failed StartAsync left the host-owned Claude signal loop running.");
                Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                    "Failed StartAsync did not wait for and clear the Claude signal task.");
                Require(originalTask!.IsCompleted,
                    "Failed StartAsync returned before the Claude signal task exited.");
                Require(host.BaseUri is null, "Failed StartAsync still published a dashboard URI.");
                VerifyExclusiveOpenAndRename(store.DatabasePath, store.DatabasePath + ".renamed");
                VerifyExclusiveOpenAndRename(repoPath, repoPath + ".renamed");

                var previousPassAt = signals.GetStatus().LastPassAt
                    ?? throw new InvalidOperationException(
                        "Failed host's Claude signal loop did not record its initial pass.");
                Directory.CreateDirectory(missingWebRoot);
                await host.StartAsync();
                Require(host.BaseUri is not null,
                    "Retried StartAsync with the created webRoot did not publish a dashboard URI.");
                var restartedTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                Require(restartedTask is not null && !ReferenceEquals(restartedTask, originalTask),
                    "Retried StartAsync did not start a new host-owned Claude signal loop.");
                await WaitUntilAsync(
                    () => signals.GetStatus().LastPassAt is { } lastPass
                        && lastPass > previousPassAt
                        && signals.GetStatus().State is not ("not_started" or "catching_up" or "stopped"),
                    "Retried host's Claude signal loop did not complete a new collection pass.");

                await host.StopAsync();
                Require(signals.GetStatus().State == "stopped",
                    "Retried host StopAsync left the host-owned Claude signal loop running.");
                Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                    "Retried host StopAsync did not wait for and clear the Claude signal task.");
                Require(restartedTask!.IsCompleted,
                    "Retried host StopAsync returned before the restarted Claude signal task exited.");
                VerifyExclusiveOpenAndRename(store.DatabasePath, store.DatabasePath + ".renamed");
                VerifyExclusiveOpenAndRename(repoPath, repoPath + ".renamed");
            }
        }

        // 5. Externally injected Claude signal collector remains caller-owned across
        // failed StartAsync, successful retry, and StopAsync.
        {
            var missingWebRoot = Path.Combine(rootDir, "external-missing-web-root");
            Require(!Directory.Exists(missingWebRoot), "External missing webRoot unexpectedly exists.");
            var repo = new TelemetryRepository(Path.Combine(rootDir, "claude-external.db"));
            await repo.InitializeAsync(runAccountingQualityDiagnostic: false);
            var signalPath = Path.Combine(rootDir, "claude-external-signals.db");
            var externalSignals = new ClaudeQuotaSignalCollector(
                new ClaudeQuotaSignalStore(signalPath),
                fixture.ClaudeSignalOptions());
            var store = new ClaudeCodeStore(Path.Combine(rootDir, "claude-external-store.db"));
            await store.InitializeAsync();
            await using var claude = new ClaudeCodeCollector(store, Array.Empty<string>());
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false,
                    WarmSessionLimit = 4
                },
                new TelemetryIngestor(new CodexEventParser(), repo),
                repo);
            await using var host = new LocalDashboardHost(
                repo,
                collector,
                new SettingsStore(Path.Combine(rootDir, "claude-settings.json")),
                new CodexProcessMonitor(),
                missingWebRoot);
            host.AttachFixtureSources(fixture);
            host.AttachClaudeQuotaSignals(externalSignals);
            host.AttachClaudeCode(store, claude);
            Require(ReferenceEquals(
                    ReadPrivateField<ClaudeQuotaSignalCollector>(host, "_claudeQuotaSignals"),
                    externalSignals),
                "AttachClaudeCode replaced an externally injected Claude signal collector.");

            var startFailed = false;
            try
            {
                await host.StartAsync();
            }
            catch (DirectoryNotFoundException)
            {
                startFailed = true;
            }

            Require(startFailed, "External collector host StartAsync with missing webRoot did not fail.");
            Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                "Failed StartAsync started a task for an externally injected Claude signal collector.");
            Require(externalSignals.GetStatus().State != "stopped",
                "Failed StartAsync stopped an externally injected Claude signal collector.");

            Directory.CreateDirectory(missingWebRoot);
            await host.StartAsync();
            Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                "Retried StartAsync took over an externally injected Claude signal collector.");
            Require(host.BaseUri is not null,
                "Retried StartAsync with an externally injected collector did not start the dashboard.");
            Require(externalSignals.GetStatus().State != "stopped",
                "Retried StartAsync changed the state of an externally injected Claude signal collector.");

            await host.StopAsync();
            Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                "StopAsync started or retained a task for an externally injected Claude signal collector.");
            Require(externalSignals.GetStatus().State != "stopped",
                "StopAsync stopped an externally injected Claude signal collector.");
            await externalSignals.RunOnceAsync();
            Require(externalSignals.GetStatus().State != "stopped",
                "Externally injected Claude signal collector became unusable after host StopAsync.");
        }

        // 6. Startup failure whose Claude signal stop times out while the old loop is still
        // winding down: a subsequent StartAsync retry must wait for the dying loop to finish,
        // then start a fresh host-owned loop that advances LastPassAt and cleanly stops.
        {
            var missingWebRoot = Path.Combine(rootDir, "timeout-retry-web-root");
            Require(!Directory.Exists(missingWebRoot), "Timeout-retry missing webRoot unexpectedly exists.");
            var (_, repoPath, collector, host, store, claude) =
                await CreateHostAsync("claude-timeout-retry.db", "claude-timeout-retry-store.db", missingWebRoot);
            await using (collector)
            await using (claude)
            await using (host)
            {
                var firstPassDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseOldLoop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var loopRuns = 0;
                host.ClaudeQuotaSignalStopTimeout = TimeSpan.FromMilliseconds(50);
                host.ClaudeQuotaSignalLoopRunner = async (signalCollector, ct) =>
                {
                    if (Interlocked.Increment(ref loopRuns) == 1)
                    {
                        await signalCollector.RunOnceAsync(ct);
                        firstPassDone.TrySetResult(true);
                        await releaseOldLoop.Task;
                    }

                    await signalCollector.RunAsync(ct);
                };

                try
                {
                    host.AttachClaudeCode(store, claude);
                    var signals = ReadPrivateField<ClaudeQuotaSignalCollector>(host, "_claudeQuotaSignals");
                    await firstPassDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var previousPassAt = signals.GetStatus().LastPassAt
                        ?? throw new InvalidOperationException(
                            "Timeout-retry host's Claude signal loop did not record its initial pass.");
                    var originalTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                    Require(originalTask is not null,
                        "Timeout-retry host did not start the host-owned Claude signal task.");

                    var threw = false;
                    try
                    {
                        await host.StartAsync();
                    }
                    catch (DirectoryNotFoundException)
                    {
                        threw = true;
                    }

                    Require(threw, "Timeout-retry StartAsync with missing webRoot did not throw DirectoryNotFoundException.");
                    Require(!originalTask!.IsCompleted,
                        "Blocked old Claude signal task unexpectedly completed before release.");
                    Require(ReferenceEquals(ReadPrivateTaskField(host, "_claudeQuotaSignalTask"), originalTask),
                        "Timed-out startup cleanup dropped the still-running Claude signal task reference.");
                    Require(host.BaseUri is null,
                        "Failed timeout-retry StartAsync still published a dashboard URI.");

                    Directory.CreateDirectory(missingWebRoot);
                    var retryStartTask = host.StartAsync();
                    await Task.Delay(120);
                    Require(!retryStartTask.IsCompleted,
                        "Retried StartAsync finished before the timed-out Claude signal task exited.");

                    releaseOldLoop.TrySetResult(true);
                    await retryStartTask.WaitAsync(TimeSpan.FromSeconds(5));
                    Require(originalTask.IsCompleted,
                        "Retried StartAsync returned before the timed-out Claude signal task completed.");
                    Require(host.BaseUri is not null,
                        "Retried StartAsync after stop timeout did not publish a dashboard URI.");

                    var restartedTask = ReadPrivateTaskField(host, "_claudeQuotaSignalTask");
                    Require(restartedTask is not null && !ReferenceEquals(restartedTask, originalTask),
                        "Retried StartAsync after stop timeout did not start a fresh host-owned Claude signal loop.");
                    await WaitUntilAsync(
                        () => signals.GetStatus().LastPassAt is { } lastPass
                            && lastPass > previousPassAt
                            && signals.GetStatus().State is not ("not_started" or "catching_up" or "stopped"),
                        "Fresh Claude signal loop after stop timeout did not complete a new collection pass.");

                    host.ClaudeQuotaSignalStopTimeout = TimeSpan.FromSeconds(5);
                    await host.StopAsync();
                    Require(signals.GetStatus().State == "stopped",
                        "StopAsync after timeout-retry left the host-owned Claude signal loop running.");
                    Require(ReadPrivateTaskField(host, "_claudeQuotaSignalTask") is null,
                        "StopAsync after timeout-retry did not clear the Claude signal task.");
                    Require(restartedTask!.IsCompleted,
                        "StopAsync after timeout-retry returned before the fresh Claude signal task exited.");
                    VerifyExclusiveOpenAndRename(store.DatabasePath, store.DatabasePath + ".renamed");
                    VerifyExclusiveOpenAndRename(repoPath, repoPath + ".renamed");
                }
                finally
                {
                    host.ClaudeQuotaSignalStopTimeout = TimeSpan.FromSeconds(5);
                    releaseOldLoop.TrySetResult(true);
                }
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Require(condition(), message);
    }

    private static T ReadPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Require(field is not null, $"Private field {name} was not found.");
        var value = field!.GetValue(target);
        if (value is T typed) return typed;
        throw new InvalidOperationException($"Private field {name} was not a {typeof(T).Name}.");
    }

    private static Task? ReadPrivateTaskField(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Require(field is not null, $"Private field {name} was not found.");
        return field!.GetValue(target) as Task;
    }

    private static string BuildPoolConnectionString(string dbPath, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(dbPath),
            Mode = mode,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();

    private static async Task TagPooledConnectionsAsync(string connectionString, int count, long sentinelCacheSize)
    {
        var opened = new List<SqliteConnection>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var conn = new SqliteConnection(connectionString);
                opened.Add(conn);
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"PRAGMA cache_size = {sentinelCacheSize};";
                await cmd.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            foreach (var conn in opened) await conn.DisposeAsync();
        }
    }

    private static async Task<int> CountTaggedConnectionsAsync(string connectionString, int count, long sentinelCacheSize)
    {
        var retained = 0;
        var checkedConns = new List<SqliteConnection>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var conn = new SqliteConnection(connectionString);
                checkedConns.Add(conn);
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA cache_size;";
                if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) == sentinelCacheSize) retained++;
            }
        }
        finally
        {
            foreach (var conn in checkedConns) await conn.DisposeAsync();
        }

        return retained;
    }

    private static async Task<long> ReadSingleCacheSizeAsync(string connectionString)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA cache_size;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static void VerifyExclusiveOpenAndRename(string dbPath, string renamedPath)
    {
        using (var exclusive = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Require(exclusive.Length > 0, $"Expected non-empty database file at {dbPath}.");
        }

        File.Move(dbPath, renamedPath);
        Require(File.Exists(renamedPath) && !File.Exists(dbPath),
            $"Failed to rename stopped database file {dbPath} -> {renamedPath}.");
        File.Move(renamedPath, dbPath);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
