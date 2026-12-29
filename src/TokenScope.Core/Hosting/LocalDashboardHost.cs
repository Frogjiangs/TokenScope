using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Contracts;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.History;
using TokenScope.Core.Monitoring;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost : IAsyncDisposable
{
    private static readonly TimeSpan SessionTitleCatalogWait =
        TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan LiveOverviewCacheLifetime =
        TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UsageCapacityCacheLifetime =
        TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SessionCatalogCacheLifetime =
        TimeSpan.FromMinutes(10);
    private const int SessionCatalogCacheEntryLimit = 8;
    private static readonly TimeSpan OfficialAccountActivityCacheLifetime =
        TimeSpan.FromMinutes(1);
    private readonly TelemetryRepository _repository;
    private readonly CodexCollector _collector;
    private CodexSpeedMonitor? _codexSpeed;
    public void AttachCodexSpeed(CodexSpeedMonitor monitor) => _codexSpeed = monitor;
    private sealed record AttachedHarnessServices(
        IHarnessUsageStore? UsageStore,
        HarnessDiscoveryService? DiscoveryService);
    private AttachedHarnessServices _attachedHarnessServices = new(null, null);
    public void AttachHarnessServices(
        IHarnessUsageStore? usageStore,
        HarnessDiscoveryService? discoveryService = null)
    {
        Volatile.Write(
            ref _attachedHarnessServices,
            new AttachedHarnessServices(usageStore, discoveryService));
        // A previous run's active registration cannot prove this run is collecting usage.
        _repository.CurrentHarnessCoverage = discoveryService is null
            ? null
            : () => discoveryService.CurrentDedupContext;
    }
    private readonly SettingsStore _settings;
    private readonly CodexProcessMonitor _processMonitor;
    private readonly CodexOtelRuntime? _otelRuntime;
    private readonly CodexOtelConfigurationInspector? _otelConfigurationInspector;
    private readonly SessionTitleMaintenanceService _sessionTitleMaintenance;
    private readonly bool _ownsSessionTitleMaintenance;
    private readonly ContentAnalyticsService _contentAnalytics;
    private readonly TokenFlowAnalyticsService _tokenFlowAnalytics;
    private readonly RunwayAnalyticsService _runwayAnalytics;
    private readonly UsageReportService _usageReports;
    private readonly SourceDoctorService _sourceDoctor;
    private readonly RuntimeOperationMetrics _runtimeMetrics;
    private readonly BackgroundMaintenanceCoordinator? _maintenanceCoordinator;
    private readonly DashboardSnapshotProvider _dashboardSnapshots;
    private readonly bool _ownsDashboardSnapshots;
    private readonly Func<CancellationToken, Task<OfficialAccountActivitySnapshot>>?
        _officialAccountActivityLoader;
    private readonly Func<CancellationToken, Task<HistoryBackfillBatchResult>>?
        _runHistoryBackfillNow;
    private readonly Func<HistoryBackfillSchedulerStatus?>?
        _getHistoryBackfillSchedulerStatus;
    private readonly string _webRoot;
    private string _accessToken;
    private readonly TimeSpan _dashboardIdleResourceReleaseDelay;
    private int? _preferredPort;
    private readonly object _dashboardActivityGate = new();
    private readonly SemaphoreSlim _liveOverviewCacheGate = new(1, 1);
    private readonly SemaphoreSlim _heavyOverviewCacheGate = new(1, 1);
    private readonly SemaphoreSlim _activityCacheGate = new(1, 1);
    private readonly SemaphoreSlim _usageCapacityCacheGate = new(1, 1);
    private readonly SemaphoreSlim _sessionCatalogCacheGate = new(1, 1);
    private readonly SemaphoreSlim _usageAnalyticsCacheGate = new(1, 1);
    private readonly SemaphoreSlim _contentAnalyticsCacheGate = new(1, 1);
    private readonly SemaphoreSlim _contentMaintenanceGate = new(1, 1);
    private readonly SemaphoreSlim _officialAccountActivityCacheGate = new(1, 1);
    private readonly SemaphoreSlim _manualHistoryBackfillGate = new(1, 1);
    private DashboardLiveSnapshot? _cachedLiveOverview;
    private DashboardOverview? _cachedHeavyOverview;
    private IReadOnlyList<SessionActivityDay>? _cachedActivityDays;
    private UsageCapacityEstimateSnapshot? _cachedUsageCapacity;
    private readonly ConcurrentDictionary<
        SessionCatalogQuery,
        SessionCatalogCacheEntry> _sessionCatalogCache = new();
    private UsageAnalyticsSnapshot? _cachedUsageAnalytics;
    private ContentAnalyticsSnapshot? _cachedContentAnalytics;
    private OfficialAccountActivitySnapshot? _cachedOfficialAccountActivity;
    private long _liveOverviewCachedAtTimestamp;
    private long _liveOverviewPublishedGeneration = -1;
    private long _heavyOverviewCachedAtTimestamp;
    private long _activityCachedAtTimestamp;
    private long _usageCapacityCachedAtTimestamp;
    private long _usageCapacityInvalidationGeneration;
    private long _usageCapacityPublishedGeneration = -1;
    private long _sessionCatalogInvalidationGeneration;
    private long _usageAnalyticsCachedAtTimestamp;
    private long _contentAnalyticsCachedAtTimestamp;
    private long _contentAnalyticsInvalidationGeneration;
    private long _contentAnalyticsPublishedGeneration = -1;
    private long _officialAccountActivityCachedAtTimestamp;
    private int _liveOverviewTitleMode = -1;
    private int _usageAnalyticsCachedHours;
    private int _usageAnalyticsCachedLimit;
    private int _contentAnalyticsCachedHours;
    private int _contentAnalyticsCachedDimensionLimit;
    private int _contentAnalyticsCachedSessionLimit;
    private int _contentAnalyticsCachedCaptureEnabled = -1;
    private ContentRetentionRuntimeStatus _contentRetentionStatus =
        new("not_started", null, 0, "保留任务尚未运行。");
    private readonly object _lifecycleGate = new();
    private CancellationTokenSource? _retentionLoopCancellation;
    private Task? _retentionLoopTask;
    private CancellationTokenSource? _idleResourceReleaseCancellation;
    private Task? _idleResourceReleaseTask;
    private long _idleResourceReleaseGeneration;
    private long _hostGeneration;
    private long _activeHostGeneration;
    private long _latestActivityHostGeneration;
    private int _activeDashboardEventStreams;
    private int _activeDashboardRequests;
    private long _dashboardActivityVersion;
    private long _lastDashboardActivityTimestamp;
    private long _lastReleasedDashboardActivityVersion = -1;
    private long _idleDashboardResourceReleaseCount;
    private CancellationTokenSource? _dashboardLifetimeCancellation;
    // Outlives the source above, so a request that arrives while the host stops sees a cancelled token.
    private CancellationToken _sharedReadLifetime;
    private WebApplication? _application;

    private sealed record SessionCatalogCacheEntry(
        SessionCatalogPage Page,
        long CachedAtTimestamp,
        long Generation);

    // Preserve the pre-manual-backfill public constructor for callers that
    // were compiled against the original optional idle-delay position.
    public LocalDashboardHost(
        TelemetryRepository repository,
        CodexCollector collector,
        SettingsStore settings,
        CodexProcessMonitor processMonitor,
        string webRoot,
        CodexOtelRuntime? otelRuntime,
        CodexOtelConfigurationInspector? otelConfigurationInspector,
        CodexSessionTitleIndex? sessionTitleIndex,
        SessionTitleMaintenanceService? sessionTitleMaintenance,
        TimeSpan? dashboardIdleResourceReleaseDelay)
        : this(
            repository,
            collector,
            settings,
            processMonitor,
            webRoot,
            otelRuntime,
            otelConfigurationInspector,
            sessionTitleIndex,
            sessionTitleMaintenance,
            runHistoryBackfillNow: null,
            dashboardIdleResourceReleaseDelay,
            preferredPort: null,
            runtimeMetrics: null,
            maintenanceCoordinator: null,
            officialAccountActivityLoader: null,
            dashboardSnapshots: null,
            getHistoryBackfillSchedulerStatus: null)
    {
    }

    // Preserve the original optional public surface. Scheduler status is a new
    // additive capability and must not replace the CLR signature used by
    // existing hosts and tests.
    public LocalDashboardHost(
        TelemetryRepository repository,
        CodexCollector collector,
        SettingsStore settings,
        CodexProcessMonitor processMonitor,
        string webRoot,
        CodexOtelRuntime? otelRuntime = null,
        CodexOtelConfigurationInspector? otelConfigurationInspector = null,
        CodexSessionTitleIndex? sessionTitleIndex = null,
        SessionTitleMaintenanceService? sessionTitleMaintenance = null,
        Func<CancellationToken, Task<HistoryBackfillBatchResult>>?
            runHistoryBackfillNow = null,
        TimeSpan? dashboardIdleResourceReleaseDelay = null,
        int? preferredPort = null,
        RuntimeOperationMetrics? runtimeMetrics = null,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator = null,
        Func<CancellationToken, Task<OfficialAccountActivitySnapshot>>?
            officialAccountActivityLoader = null)
        : this(
            repository,
            collector,
            settings,
            processMonitor,
            webRoot,
            otelRuntime,
            otelConfigurationInspector,
            sessionTitleIndex,
            sessionTitleMaintenance,
            runHistoryBackfillNow,
            dashboardIdleResourceReleaseDelay,
            preferredPort,
            runtimeMetrics,
            maintenanceCoordinator,
            officialAccountActivityLoader,
            dashboardSnapshots: null,
            getHistoryBackfillSchedulerStatus: null)
    {
    }

    // Preserve the provider-injection constructor as a distinct non-optional
    // surface; the scheduler provider is wired only by the desktop host.
    public LocalDashboardHost(
        TelemetryRepository repository,
        CodexCollector collector,
        SettingsStore settings,
        CodexProcessMonitor processMonitor,
        string webRoot,
        CodexOtelRuntime? otelRuntime,
        CodexOtelConfigurationInspector? otelConfigurationInspector,
        CodexSessionTitleIndex? sessionTitleIndex,
        SessionTitleMaintenanceService? sessionTitleMaintenance,
        Func<CancellationToken, Task<HistoryBackfillBatchResult>>?
            runHistoryBackfillNow,
        TimeSpan? dashboardIdleResourceReleaseDelay,
        int? preferredPort,
        RuntimeOperationMetrics? runtimeMetrics,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator,
        Func<CancellationToken, Task<OfficialAccountActivitySnapshot>>?
            officialAccountActivityLoader,
        DashboardSnapshotProvider? dashboardSnapshots)
        : this(
            repository,
            collector,
            settings,
            processMonitor,
            webRoot,
            otelRuntime,
            otelConfigurationInspector,
            sessionTitleIndex,
            sessionTitleMaintenance,
            runHistoryBackfillNow,
            dashboardIdleResourceReleaseDelay,
            preferredPort,
            runtimeMetrics,
            maintenanceCoordinator,
            officialAccountActivityLoader,
            dashboardSnapshots,
            getHistoryBackfillSchedulerStatus: null)
    {
    }

    // The scheduler provider is appended after the original snapshot provider
    // so the pre-existing 16-argument source signature remains unambiguous even
    // when callers pass a positional null for the snapshot provider.
    public LocalDashboardHost(
        TelemetryRepository repository,
        CodexCollector collector,
        SettingsStore settings,
        CodexProcessMonitor processMonitor,
        string webRoot,
        CodexOtelRuntime? otelRuntime,
        CodexOtelConfigurationInspector? otelConfigurationInspector,
        CodexSessionTitleIndex? sessionTitleIndex,
        SessionTitleMaintenanceService? sessionTitleMaintenance,
        Func<CancellationToken, Task<HistoryBackfillBatchResult>>?
            runHistoryBackfillNow,
        TimeSpan? dashboardIdleResourceReleaseDelay,
        int? preferredPort,
        RuntimeOperationMetrics? runtimeMetrics,
        BackgroundMaintenanceCoordinator? maintenanceCoordinator,
        Func<CancellationToken, Task<OfficialAccountActivitySnapshot>>?
            officialAccountActivityLoader,
        DashboardSnapshotProvider? dashboardSnapshots,
        Func<HistoryBackfillSchedulerStatus?>?
            getHistoryBackfillSchedulerStatus)
    {
        var resolvedIdleDelay =
            dashboardIdleResourceReleaseDelay ?? TimeSpan.FromSeconds(15);
        if (resolvedIdleDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dashboardIdleResourceReleaseDelay),
                "Dashboard idle resource release delay must be positive.");
        }

        if (preferredPort is <= 0 or > 65_535)
        {
            throw new ArgumentOutOfRangeException(
                nameof(preferredPort),
                "Preferred dashboard port must be between 1 and 65535.");
        }

        _repository = repository;
        _repository.SnapshotRevisions = _snapshotRevisions;
        _collector = collector;
        _settings = settings;
        _processMonitor = processMonitor;
        _otelRuntime = otelRuntime;
        _otelConfigurationInspector = otelConfigurationInspector;
        _ownsSessionTitleMaintenance = sessionTitleMaintenance is null;
        _sessionTitleMaintenance = sessionTitleMaintenance
                                   ?? new SessionTitleMaintenanceService(
                                       repository,
                                       sessionTitleIndex
                                       ?? new CodexSessionTitleIndex(
                                           repository,
                                           CodexSessionTitleIndex.GetDefaultIndexPath()));
        _contentAnalytics = new ContentAnalyticsService(repository, settings);
        _tokenFlowAnalytics = new TokenFlowAnalyticsService(repository);
        _runwayAnalytics = new RunwayAnalyticsService(repository) { Forecast = token => GetQuotaForecastAsync(token) };
        _usageReports = new UsageReportService(repository);
        _sourceDoctor = new SourceDoctorService(
            repository,
            collector.SourcePathStatuses,
            settings,
            maintenanceCoordinator: maintenanceCoordinator);
        _runtimeMetrics = runtimeMetrics ?? new RuntimeOperationMetrics();
        _repository.CollectorMetrics = _runtimeMetrics;
        _maintenanceCoordinator = maintenanceCoordinator;
        _ownsDashboardSnapshots = dashboardSnapshots is null;
        _dashboardSnapshots = dashboardSnapshots
                              ?? new DashboardSnapshotProvider(
                                  repository,
                                  () => IncludeDetailedSessionText());
        _officialAccountActivityLoader = officialAccountActivityLoader;
        _runHistoryBackfillNow = runHistoryBackfillNow;
        _getHistoryBackfillSchedulerStatus =
            getHistoryBackfillSchedulerStatus;
        _webRoot = Path.GetFullPath(webRoot);
        _accessToken = NewAccessToken();
        _dashboardIdleResourceReleaseDelay = resolvedIdleDelay;
        _preferredPort = preferredPort;
        _collector.DataChanged += HandleCollectorDataChanged;
        _sessionTitleMaintenance.TitlesChanged += HandleSessionTitlesChanged;
    }

    public Uri? BaseUri { get; private set; }

    public DashboardSnapshotProvider DashboardSnapshots =>
        _dashboardSnapshots;

    public int ActiveDashboardEventStreamCount
    {
        get
        {
            lock (_dashboardActivityGate)
            {
                return _activeDashboardEventStreams;
            }
        }
    }

    public int ActiveDashboardRequestCount
    {
        get
        {
            lock (_dashboardActivityGate)
            {
                return _activeDashboardRequests;
            }
        }
    }

    public bool HasRecentFiniteDashboardActivity(TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        lock (_dashboardActivityGate)
        {
            return _activeDashboardRequests > 0
                   || (_lastDashboardActivityTimestamp != 0
                       && Stopwatch.GetElapsedTime(
                           _lastDashboardActivityTimestamp) < window);
        }
    }

    public long IdleDashboardResourceReleaseCount
    {
        get
        {
            lock (_dashboardActivityGate)
            {
                return _idleDashboardResourceReleaseCount;
            }
        }
    }

    public int CachedDashboardReadModelCount =>
        (Volatile.Read(ref _cachedLiveOverview) is null ? 0 : 1)
        + (Volatile.Read(ref _cachedHeavyOverview) is null ? 0 : 1)
        + (Volatile.Read(ref _cachedActivityDays) is null ? 0 : 1)
        + (Volatile.Read(ref _cachedUsageCapacity) is null ? 0 : 1)
        + (Volatile.Read(ref _cachedUsageAnalytics) is null ? 0 : 1)
        + (Volatile.Read(ref _cachedOfficialAccountActivity) is null ? 0 : 1);

    public Uri GetDashboardUri(string view = "full")
    {
        if (BaseUri is null)
        {
            throw new InvalidOperationException("Dashboard host is not running.");
        }

        return new Uri(BaseUri, $"?view={Uri.EscapeDataString(view)}#token={_accessToken}");
    }

    public void StartContentRetentionMaintenance(TimeSpan? initialDelay = null)
    {
        var resolvedInitialDelay = initialDelay ?? TimeSpan.FromSeconds(1);
        if (resolvedInitialDelay < TimeSpan.Zero
            || resolvedInitialDelay > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelay));
        }

        lock (_lifecycleGate)
        {
            if (_retentionLoopTask is not null)
            {
                return;
            }

            _retentionLoopCancellation = new CancellationTokenSource();
            _retentionLoopTask = RunContentRetentionLoopAsync(
                resolvedInitialDelay,
                _retentionLoopCancellation.Token);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (BaseUri is not null)
        {
            return;
        }

        try
        {
            if (!Directory.Exists(_webRoot))
            {
                throw new DirectoryNotFoundException(_webRoot);
            }

            if (_preferredPort is not { } preferredPort)
            {
                await StartOnPortAsync(0, cancellationToken);
                return;
            }

            try
            {
                await StartOnPortAsync(preferredPort, cancellationToken);
                return;
            }
            catch (Exception exception) when (IsAddressAlreadyInUse(exception))
            {
                // Another program answers there now, or Windows has set the port aside.
            }

            if (_continuesAddress && await StartOnKeptPortAsync(cancellationToken))
            {
                return;
            }

            await StartOnPortAsync(0, cancellationToken);
        }
        catch
        {
            // Startup failed after every port fallback: stop any host-owned Claude
            // signal loop before releasing the pools it could otherwise reopen.
            try
            {
                await StopClaudeQuotaSignalsAsync();
            }
            catch
            {
                // Preserve the startup failure while still releasing managed pools.
            }
            finally
            {
                // If the loop did not finish within Stop's wait, keep the pools until
                // DisposeAsync can await its actual exit before clearing them.
                if (!HasRunningClaudeQuotaSignalTask)
                {
                    ClearManagedConnectionPoolsBestEffort();
                }
            }

            throw;
        }
    }

    private async Task StartOnPortAsync(
        int selectedPort,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(
            options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.UseUrls($"http://127.0.0.1:{selectedPort}");
        builder.WebHost.ConfigureKestrel(
            options => options.Limits.MaxRequestBodySize = 32 * 1024);
        builder.Services.Configure<JsonOptions>(
            options =>
            {
                options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
            });
        var app = builder.Build();
        var dashboardLifetimeCancellation = new CancellationTokenSource();
        _sharedReadLifetime = dashboardLifetimeCancellation.Token;
        var hostGeneration = Interlocked.Increment(ref _hostGeneration);
        var harnessRescanLifecycle = BeginHarnessRescanGeneration(dashboardLifetimeCancellation.Token);
        app.Use(
            async (context, next) =>
            {
                context.Response.Headers.Append(
                    "Content-Security-Policy",
                    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
                    + "img-src 'self' data:; connect-src 'self'; object-src 'none'; "
                    + "base-uri 'none'; frame-ancestors 'none'");
                context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
                context.Response.Headers.Append("Referrer-Policy", "no-referrer");
                context.Response.Headers.Append(
                    "Permissions-Policy",
                    "camera=(), microphone=(), geolocation=(), payment=(), usb=()");
                var isApiRequest = context.Request.Path.StartsWithSegments("/api");
                if (isApiRequest)
                {
                    context.Response.Headers.CacheControl = "no-store, private";
                    context.Response.Headers.Pragma = "no-cache";
                    context.Response.Headers.Expires = "0";
                    if (PageVersion is { } version)
                    {
                        // An open page of another build learns from this that its program was replaced.
                        context.Response.Headers.Append("X-TokenScope-Page", version);
                    }

                    if (!IsAuthorized(context.Request))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsJsonAsync(
                            new { error = "Missing or invalid local access token." },
                            cancellationToken);
                        return;
                    }
                }

                var isFiniteDashboardRequest =
                    isApiRequest
                    && !string.Equals(
                        context.Request.Path.Value,
                        "/api/v1/events",
                        StringComparison.OrdinalIgnoreCase);
                if (!isFiniteDashboardRequest)
                {
                    await next();
                    return;
                }

                BeginDashboardActivity(isEventStream: false, hostGeneration);
                using var measurement = _runtimeMetrics.Measure("dashboard.api.request");
                try
                {
                    await next();
                    if (context.Response.StatusCode >= 500)
                    {
                        measurement.MarkFailed();
                    }
                }
                catch (OperationCanceledException)
                {
                    measurement.MarkCancelled();
                    throw;
                }
                catch
                {
                    measurement.MarkFailed();
                    throw;
                }
                finally
                {
                    EndDashboardActivity(isEventStream: false, hostGeneration);
                }
            });

        // Read with the program rather than with the first request, so that this service only ever
        // answers with the page it was started with.
        UsePageFiles(app, _webRoot);
        var provider = new PhysicalFileProvider(_webRoot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
        app.UseStaticFiles(
            new StaticFileOptions
            {
                FileProvider = provider,
                OnPrepareResponse = context =>
                {
                    context.Context.Response.Headers.CacheControl =
                        "no-store, private";
                    context.Context.Response.Headers.Pragma = "no-cache";
                    context.Context.Response.Headers.Expires = "0";
                }
            });

        app.MapGet(
            "/health",
            () => Results.Ok(
                new
                {
                    status = "ok",
                    provider = "codex",
                    kind = "liveness"
                }));
        MapOtelConfigurationWizardEndpoints(app);
        MapModelForecastEndpoints(app);
        MapQuotaForecastV2(app);
        MapClaudeCodeEndpoints(app);
        MapClaudeQuotaSignalEndpoints(app);
        MapT3CodeEndpoints(app);
        MapActiveBackfillEndpoints(app);
        MapClaudeSchemeBEndpoints(app);
        MapAntigravityObservationEndpoints(app);
        MapOverviewEndpoints(app);
        MapUnifiedForecastEndpoints(app);
        MapRateLimitObservationEndpoints(app);
        MapCodexResponseLedgerEndpoints(app);
        MapTodaySubagentEndpoints(app);
        MapReliabilityEndpoints(app);
        MapHarnessEndpoints(app, harnessRescanLifecycle);
        app.MapGet(
            "/api/v1/health",
            async (CancellationToken token) =>
                await GetOperationalHealthAsync(token));
        app.MapGet(
            "/api/v1/runtime/metrics",
            () => Results.Ok(_runtimeMetrics.Snapshot()));
        app.MapPost(
            "/api/v1/runtime/exit",
            () =>
            {
                var requestExit = _requestExit;
                if (requestExit is null)
                {
                    return Results.StatusCode(StatusCodes.Status501NotImplemented);
                }

                // Answer first: the exit stops this host.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250));
                    requestExit();
                });
                return Results.Accepted();
            });
        // Payload-free process and GC figures: tells managed heap from native memory.
        app.MapGet(
            "/api/v1/runtime/memory",
            () =>
            {
                var gc = GC.GetGCMemoryInfo();
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                var generations = gc.GenerationInfo.ToArray();
                return Results.Ok(new
                {
                    generatedAt = DateTimeOffset.UtcNow,
                    privateBytes = process.PrivateMemorySize64,
                    workingSetBytes = process.WorkingSet64,
                    threadCount = process.Threads.Count,
                    managedHeapBytes = gc.HeapSizeBytes,
                    managedCommittedBytes = gc.TotalCommittedBytes,
                    managedFragmentedBytes = gc.FragmentedBytes,
                    totalAllocatedBytes = GC.GetTotalAllocatedBytes(false),
                    pauseTimePercentage = gc.PauseTimePercentage,
                    pinnedObjects = gc.PinnedObjectsCount,
                    collections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
                    // 0–2 are the generations, 3 the large object heap, 4 the pinned heap.
                    generationSizeBytes = generations.Select(static g => g.SizeAfterBytes).ToArray(),
                    generationFragmentedBytes = generations.Select(static g => g.FragmentationAfterBytes).ToArray()
                });
            });
        app.MapGet("/api/v1/live", async (CancellationToken token) =>
        {
            await _sessionTitleMaintenance.StartAsync(dashboardLifetimeCancellation.Token);
            return Results.Ok(await GetCachedLiveOverviewForApiAsync(token));
        });
        app.MapGet("/api/v1/speed", (int? hours) =>
            Results.Ok(_codexSpeed?.GetSnapshot(hours ?? 24)
                ?? new CodexSpeedSnapshot(DateTimeOffset.UtcNow, null, [], 300, false)));
        app.MapPost(
            "/api/v1/live/foreground-refresh",
            async (CancellationToken token) =>
            {
                await _collector.FlushForegroundChangesAsync(token);
                // Foreground recovery is a freshness boundary for the cheap
                // live projection only. Clearing the full-ledger summary and
                // capacity caches here made ordinary focus changes launch
                // hundreds of MiB of reads and starve the live cards.
                return Results.Ok(
                    await GetCachedLiveOverviewForApiAsync(
                        token,
                        forceRefresh: true));
            });
        app.MapGet("/api/v1/overview", async (CancellationToken token) =>
            Results.Ok(await GetCachedOverviewAsync(token)));
        app.MapGet(
            "/api/v1/sessions",
            async (
                int? offset,
                int? limit,
                string? sort,
                string? direction,
                string? filter,
                string? projectId,
                string? model,
                string? sessionKind,
                string? taskVisibility,
                string? tag,
                string? filterTag,
                string? sortTag,
                string? titleMode,
                string? scope,
                bool? includeHistoricalGhosts,
                bool? visibleTitledOnly,
                bool? includeActivityAggregate,
                CancellationToken token) =>
                Results.Ok(
                    (await GetSessionCatalogForApiAsync(
                        offset,
                        limit,
                        sort,
                        direction,
                        filter,
                        projectId,
                        model,
                        sessionKind,
                        taskVisibility,
                        tag,
                        filterTag,
                        sortTag,
                        titleMode,
                        scope,
                        includeHistoricalGhosts,
                        visibleTitledOnly,
                        includeActivityAggregate,
                        cacheCompleteCatalog: false,
                        cancellationToken: token)).Items));
        app.MapGet(
            "/api/v1/sessions/page",
            async (
                int? offset,
                int? limit,
                string? sort,
                string? direction,
                string? filter,
                string? projectId,
                string? model,
                string? sessionKind,
                string? taskVisibility,
                string? tag,
                string? filterTag,
                string? sortTag,
                string? titleMode,
                string? scope,
                bool? includeHistoricalGhosts,
                bool? visibleTitledOnly,
                bool? includeActivityAggregate,
                CancellationToken token) =>
                Results.Ok(
                    await GetSessionCatalogForApiAsync(
                        offset,
                        limit,
                        sort,
                        direction,
                        filter,
                        projectId,
                        model,
                        sessionKind,
                        taskVisibility,
                        tag,
                        filterTag,
                        sortTag,
                        titleMode,
                        scope,
                        includeHistoricalGhosts,
                        visibleTitledOnly,
                        includeActivityAggregate,
                        cacheCompleteCatalog: true,
                        cancellationToken: token)));
        app.MapGet(
            "/api/v1/project-aliases",
            async (CancellationToken token) =>
                Results.Ok(await _repository.GetProjectAliasesAsync(token)));
        app.MapPut(
            "/api/v1/projects/{projectId}/alias",
            async (
                string projectId,
                ProjectAliasUpdate update,
                CancellationToken token) =>
            {
                try
                {
                    await _repository.SetProjectAliasAsync(
                        projectId,
                        update.DisplayAlias,
                        token);
                    InvalidateSessionPresentationCaches();
                    return Results.NoContent();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapDelete(
            "/api/v1/projects/{projectId}/alias",
            async (string projectId, CancellationToken token) =>
            {
                try
                {
                    var removed = await _repository.DeleteProjectAliasAsync(
                        projectId,
                        token);
                    InvalidateSessionPresentationCaches();
                    return removed ? Results.NoContent() : Results.NotFound();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapPut(
            "/api/v1/sessions/{provider}/{sessionId}/title",
            async (
                string provider,
                string sessionId,
                SessionTitleAliasUpdate update,
                CancellationToken token) =>
            {
                try
                {
                    await _repository.SetSessionManualAliasAsync(
                        provider,
                        sessionId,
                        update.DisplayAlias,
                        token);
                    InvalidateSessionPresentationCaches();
                    return Results.NoContent();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapGet(
            "/api/v1/tags",
            async (CancellationToken token) =>
                Results.Ok(await _repository.GetTagSummariesAsync(token)));
        app.MapGet(
            "/api/v1/sessions/{provider}/{sessionId}/tags",
            async (
                string provider,
                string sessionId,
                CancellationToken token) =>
            {
                try
                {
                    return Results.Ok(
                        await _repository.GetSessionTagsAsync(
                            provider,
                            sessionId,
                            token));
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapPut(
            "/api/v1/sessions/{provider}/{sessionId}/tags",
            async (
                string provider,
                string sessionId,
                TagUpdate update,
                CancellationToken token) =>
            {
                try
                {
                    var added = await _repository.AddSessionTagAsync(
                        provider,
                        sessionId,
                        update.Tag,
                        token);
                    InvalidateSessionPresentationCaches();
                    return added ? Results.NoContent() : Results.NotFound();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapDelete(
            "/api/v1/sessions/{provider}/{sessionId}/tags",
            async (
                string provider,
                string sessionId,
                string? tag,
                CancellationToken token) =>
            {
                try
                {
                    if (tag is null)
                    {
                        return Results.BadRequest(new { error = "tag is required." });
                    }

                    var removed = await _repository.RemoveSessionTagAsync(
                        provider,
                        sessionId,
                        tag,
                        token);
                    InvalidateSessionPresentationCaches();
                    return removed ? Results.NoContent() : Results.NotFound();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapGet(
            "/api/v1/projects/{projectId}/tags",
            async (string projectId, CancellationToken token) =>
            {
                try
                {
                    return Results.Ok(
                        await _repository.GetProjectTagsAsync(projectId, token));
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapPut(
            "/api/v1/projects/{projectId}/tags",
            async (
                string projectId,
                TagUpdate update,
                CancellationToken token) =>
            {
                try
                {
                    await _repository.AddProjectTagAsync(projectId, update.Tag, token);
                    InvalidateSessionPresentationCaches();
                    return Results.NoContent();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapDelete(
            "/api/v1/projects/{projectId}/tags",
            async (
                string projectId,
                string? tag,
                CancellationToken token) =>
            {
                try
                {
                    if (tag is null)
                    {
                        return Results.BadRequest(new { error = "tag is required." });
                    }

                    var removed = await _repository.RemoveProjectTagAsync(
                        projectId,
                        tag,
                        token);
                    InvalidateSessionPresentationCaches();
                    return removed ? Results.NoContent() : Results.NotFound();
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapGet("/api/v1/history", async (int? hours, CancellationToken token) =>
            Results.Ok(await _repository.GetHistoryAsync(hours ?? 24, token)));
        app.MapGet(
            "/api/v1/history/series",
            async (
                int? hours,
                int? bucketMinutes,
                bool? fill,
                DateTimeOffset? from,
                DateTimeOffset? to,
                bool? all,
                CancellationToken token) =>
            {
                try
                {
                    return Results.Ok(
                        await _repository.GetTokenFlowSeriesRangeAsync(
                            hours ?? 24,
                            bucketMinutes ?? 5,
                            fill ?? true,
                            from,
                            to,
                            all ?? false,
                            token));
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapPost(
            "/api/v1/history/backfill/run",
            async (CancellationToken token) =>
            {
                if (_runHistoryBackfillNow is null)
                {
                    return Results.Json(
                        new { error = "Manual history backfill is unavailable." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                if (!await _manualHistoryBackfillGate.WaitAsync(0, token))
                {
                    return Results.Conflict(
                        new
                        {
                            error =
                                "A manual history backfill batch is already running."
                        });
                }

                try
                {
                    using var linkedCancellation =
                        CancellationTokenSource.CreateLinkedTokenSource(
                            token,
                            dashboardLifetimeCancellation.Token);
                    var result = await _runHistoryBackfillNow(
                        linkedCancellation.Token);
                    if (result.TokenEvents > 0 || result.ExactSamplesWritten > 0)
                    {
                        InvalidateTokenUsageCaches();
                        InvalidateSessionCatalogCache();
                    }
                    var status = result.Status switch
                    {
                        HistoryBackfillBatchStatus.Disabled => "disabled",
                        HistoryBackfillBatchStatus.WaitingForIdle =>
                            "waiting_for_idle",
                        HistoryBackfillBatchStatus.NoEligibleFiles =>
                            "no_eligible_files",
                        HistoryBackfillBatchStatus.Progress => "progress",
                        HistoryBackfillBatchStatus.Complete => "complete",
                        _ => "unknown"
                    };
                    return Results.Ok(
                        new
                        {
                            status,
                            result.BytesInspected,
                            result.FilesTouched,
                            result.FilesCompleted,
                            result.TokenEvents,
                            result.ExactSamplesWritten,
                            result.ParseErrors,
                            result.SkippedOversizedLines,
                            result.CoveragePercent
                        });
                }
                finally
                {
                    _manualHistoryBackfillGate.Release();
                }
            });
        app.MapGet(
            "/api/v1/analytics/token-flow",
            async (HttpRequest request, CancellationToken token) =>
            {
                try
                {
                    return Results.Ok(
                        await _tokenFlowAnalytics.GetSnapshotAsync(
                            TokenAnalyticsApiQueryParser.ParseFlow(request.Query),
                            token));
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapGet(
            "/api/v1/analytics/runway",
            async (HttpRequest request, CancellationToken token) =>
                Results.Ok(
                    await GetCachedRunwayAsync(
                        TokenAnalyticsApiQueryParser.ParseFilter(request.Query),
                        token)));
        app.MapGet(
            "/api/v1/quota/history",
            async (HttpRequest request, int? days, CancellationToken token) =>
            {
                var range = Math.Clamp(days ?? 90, 1, 366);
                return Results.Ok(request.Headers["X-TokenScope-Account-Runs"] == "1"
                    ? await _repository.GetQuotaHistoryWithAccountsAsync(range, token)
                    : await _repository.GetQuotaHistoryAsync(range, token));
            });
        app.MapGet(
            "/api/v1/reports/usage",
            async (HttpRequest request, CancellationToken token) =>
            {
                try
                {
                    var report = await _usageReports.GetSnapshotAsync(
                        TokenAnalyticsApiQueryParser.ParseReport(request.Query),
                        token);
                    if (TokenAnalyticsApiQueryParser.ParseFormat(request.Query) == "csv")
                    {
                        return Results.File(
                            Encoding.UTF8.GetBytes(
                                "\uFEFF" + UsageReportService.ToCsv(report)),
                            "text/csv; charset=utf-8",
                            "tokenscope-usage.csv");
                    }

                    return Results.Ok(report);
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapGet("/api/v1/activity/daily", async (int? days, CancellationToken token) =>
            Results.Ok(
                await GetCachedActivityDaysAsync(
                    Math.Clamp(days ?? 90, 1, 366),
                    token)));
        app.MapGet(
            "/api/v1/usage/summary",
            async (CancellationToken token) =>
            {
                var recent = await _repository.GetRecentLedgerAsync(DateTimeOffset.UtcNow, token);
                return Results.Ok(new { generatedAt = recent.To, recentLedger = recent });
            });
        app.MapGet(
            "/api/v1/usage/capacity",
            async (CancellationToken token) =>
                Results.Ok(await GetCachedUsageCapacityAsync(token)));
        app.MapGet(
            "/api/v1/account/activity",
            async (CancellationToken token) =>
                Results.Ok(await GetOfficialAccountActivityAsync(token)));
        app.MapGet("/api/v1/processes", () => Results.Ok(_processMonitor.Sample()));
        app.MapGet("/api/v1/diagnostics", async (CancellationToken token) =>
            Results.Ok(await _repository.GetDiagnosticsAsync(token)));
        app.MapGet("/api/v1/support/summary", async (CancellationToken token) =>
            Results.Ok(await GetSupportSummaryAsync(token)));
        app.MapGet(
            "/api/v1/quota/retention/preview",
            async (CancellationToken token) =>
                Results.Ok(
                    await _repository.PreviewQuotaRetentionAsync(
                        cancellationToken: token)));
        app.MapGet(
            "/api/v1/doctor",
            async (string? level, CancellationToken token) =>
            {
                var full = string.Equals(
                    level,
                    "full",
                    StringComparison.OrdinalIgnoreCase);
                var titleRefreshTask =
                    _sessionTitleMaintenance.RefreshNowAsync(token);
                try
                {
                    await titleRefreshTask.WaitAsync(
                        SessionTitleCatalogWait,
                        token);
                }
                catch (TimeoutException)
                {
                    // Source Doctor remains bounded while the independent
                    // runtime refresh continues. The stored title-index
                    // diagnostic remains explicit about partial progress.
                }

                return Results.Ok(
                    await _runtimeMetrics.MeasureAsync(
                        full ? "doctor.inspect.full" : "doctor.inspect.quick",
                        async () => full
                            ? await _sourceDoctor.InspectFullAsync(token)
                            : await _sourceDoctor.InspectAsync(token)));
            });
        app.MapPost(
            "/api/v1/doctor/database/repair",
            async (DatabaseRepairRequest request, CancellationToken token) =>
            {
                try
                {
                    await using var maintenanceLease =
                        _maintenanceCoordinator is null
                            ? null
                            : await _maintenanceCoordinator.AcquireAsync(
                                "doctor.repair",
                                token);
                    var result = await _runtimeMetrics.MeasureAsync(
                        "doctor.database_repair",
                        async () => await _sourceDoctor.RepairAsync(request, token));
                    return result.State is "failed" or "blocked" or "retry_required"
                        ? Results.Json(
                            result,
                            statusCode: StatusCodes.Status409Conflict)
                        : Results.Ok(result);
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }
            });
        app.MapGet(
            "/api/v1/otel/status",
            async (CancellationToken token) =>
            {
                if (_otelRuntime is null)
                {
                    var unavailableEvidence = CodexOtelStatusContract.FromSnapshots(
                        runtime: null,
                        configuration: null,
                        settingsConflict: false,
                        configurationInspectionReliable: false);
                    return Results.Ok(
                        new
                        {
                            enabled = false,
                            state = "unavailable",
                            listenerState = "unavailable",
                            freshnessState = "unknown",
                            lastBatchAgeSeconds = (double?)null,
                            errorCode = "runtime_unavailable",
                            compatibilityWarningCode = (string?)null,
                            lastRejectedRequestAtUtc = (DateTimeOffset?)null,
                            lastRejectedRequestCode = (string?)null,
                            rejectedRequestCount = 0L,
                            evidenceState = unavailableEvidence.State,
                            evidenceReason = unavailableEvidence.Reason,
                            configurationOwnership =
                                CodexOtelStatusContract.FormatOwnership(
                                    unavailableEvidence.ConfigurationOwnership),
                            configurationMutationAllowed =
                                unavailableEvidence.ConfigurationMutationAllowed,
                            evidenceProvenance = unavailableEvidence.Provenance.ToString(),
                            lastAcceptedAtUtc = unavailableEvidence.LastAcceptedAtUtc
                        });
                }

                var snapshot = await _otelRuntime.GetSnapshotAsync(cancellationToken: token);
                var configured = _settings.Current;
                var restartRequired =
                    configured.CodexOtelEnabled != snapshot.Enabled
                    || (configured.CodexOtelEnabled
                        && configured.CodexOtelPort != snapshot.Port);
                CodexOtelConfigurationDiagnostic? integration = null;
                string? integrationErrorCode = null;
                if (_otelConfigurationInspector is not null)
                {
                    try
                    {
                        integration = await _otelConfigurationInspector.InspectAsync(
                            snapshot.Port,
                            snapshot.LastAcceptedCleanBatchAtUtc,
                            token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        integrationErrorCode = "integration_diagnostic_failed";
                    }
                }

                var evidence = CodexOtelStatusContract.FromSnapshots(
                    snapshot,
                    integration,
                    settingsConflict: restartRequired,
                    configurationInspectionReliable:
                        _otelConfigurationInspector is not null
                        && integrationErrorCode is null);

                return Results.Ok(
                    new
                    {
                        snapshot.Enabled,
                        snapshot.State,
                        snapshot.ListenerState,
                        snapshot.FreshnessState,
                        snapshot.LastBatchAgeSeconds,
                        snapshot.Port,
                        snapshot.Endpoint,
                        snapshot.StartedAt,
                        snapshot.LastReceivedAtUtc,
                        snapshot.ErrorCode,
                        snapshot.CompatibilityWarningCode,
                        snapshot.LastRejectedRequestAtUtc,
                        snapshot.LastRejectedRequestCode,
                        snapshot.RejectedRequestCount,
                        snapshot.LastBatch,
                        snapshot.Summary,
                        evidenceState = evidence.State,
                        evidenceReason = evidence.Reason,
                        configurationOwnership =
                            CodexOtelStatusContract.FormatOwnership(
                                evidence.ConfigurationOwnership),
                        configurationMutationAllowed =
                            evidence.ConfigurationMutationAllowed,
                        evidenceProvenance = evidence.Provenance.ToString(),
                        lastAcceptedAtUtc = evidence.LastAcceptedAtUtc,
                        configuredEnabled = configured.CodexOtelEnabled,
                        configuredPort = configured.CodexOtelPort,
                        restartRequired,
                        integration,
                        integrationErrorCode
                    });
            });
        app.MapPost(
            "/api/v1/otel/config-snippet",
            async (CancellationToken token) =>
            {
                if (_otelRuntime is null || !_otelRuntime.Enabled)
                {
                    return Results.BadRequest(
                        new
                        {
                            error = "请先启用 Codex 官方 OpenTelemetry 接收器并重启 TokenScope。"
                        });
                }

                var configured = _settings.Current;
                if (!configured.CodexOtelEnabled
                    || configured.CodexOtelPort != _otelRuntime.Port)
                {
                    return Results.Conflict(
                        new
                        {
                            error =
                                "OTel 设置尚未应用。请先重启 TokenScope，再复制与当前接收器一致的配置。",
                            restartRequired = true,
                            configuredEnabled = configured.CodexOtelEnabled,
                            configuredPort = configured.CodexOtelPort,
                            runtimeEnabled = _otelRuntime.Enabled,
                            runtimePort = _otelRuntime.Port
                        });
                }

                var runtime = await _otelRuntime.GetSnapshotAsync(cancellationToken: token);
                if (!string.Equals(runtime.State, "running", StringComparison.Ordinal)
                    && !string.Equals(runtime.State, "listening", StringComparison.Ordinal))
                {
                    return Results.Json(
                        new
                        {
                            error =
                                "OTel 接收器当前未运行。请先解决端口或启动诊断，再复制 Codex 配置。",
                            runtime.State,
                            runtime.ErrorCode
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var snippet = await _otelRuntime.CreateConfigurationSnippetAsync(token);
                return Results.Ok(
                    new
                    {
                        snippet,
                        logUserPrompt = false,
                        restartRequired = true,
                        notice =
                            "请手动合并到 Codex config.toml；若已存在 [otel]，请合并字段而非重复创建表。"
                            + "保存后重启 Codex。TokenScope 不会自动修改配置。"
                    });
            });
        app.MapGet(
            "/api/v1/compatibility",
            async (CancellationToken token) =>
                Results.Ok(
                    CodexSchemaCompatibility.CreateReport(
                        await _repository.GetDiagnosticsAsync(token))));
        app.MapPost(
            "/api/v1/messages/search",
            async (MessageSearchRequest request, CancellationToken token) =>
            {
                if (!_settings.Current.CaptureMessageContent)
                {
                    return Results.Ok(Array.Empty<MessageSearchResult>());
                }

                var boundedQuery = (request.Query ?? string.Empty).Trim();
                if (boundedQuery.Length > 256)
                {
                    boundedQuery = boundedQuery[..256];
                }

                if (boundedQuery.Length == 0)
                {
                    return Results.Ok(Array.Empty<MessageSearchResult>());
                }

                return Results.Ok(
                    await _repository.SearchMessagesAsync(
                        boundedQuery,
                        Math.Clamp(request.Limit ?? 50, 1, 200),
                        token));
            });
        app.MapPost(
            "/api/v1/analytics/content",
            async (ContentAnalyticsRequest request, CancellationToken token) =>
                Results.Ok(
                    await GetCachedContentAnalyticsAsync(
                        Math.Clamp(
                            request.Hours ?? ContentAnalyticsService.DefaultWindowHours,
                            1,
                            ContentAnalyticsService.MaximumWindowHours),
                        Math.Clamp(
                            request.Limit ?? 12,
                            1,
                            ContentAnalyticsService.MaximumDimensionLimit),
                        Math.Clamp(
                            request.SessionLimit ?? 24,
                            1,
                            ContentAnalyticsService.MaximumSessionLimit),
                        BoundKeywords(request.Keywords),
                        request.Refresh == true,
                        token)));
        app.MapGet(
            "/api/v1/analytics/content/sessions",
            async (int? hours, int? limit, CancellationToken token) =>
                Results.Ok(await _contentAnalytics.GetSessionSummariesAsync(hours, limit, token)));
        app.MapGet(
            "/api/v1/analytics/usage",
            async (
                int? hours,
                int? limit,
                bool? refresh,
                CancellationToken token) =>
                Results.Ok(
                    await GetCachedUsageAnalyticsAsync(
                        (hours ?? TelemetryRepository.DefaultUsageAnalyticsHours) == 0
                            ? 0
                            : Math.Clamp(
                                hours ?? TelemetryRepository.DefaultUsageAnalyticsHours,
                                1,
                                TelemetryRepository.MaximumUsageAnalyticsHours),
                        Math.Clamp(
                            limit ?? TelemetryRepository.DefaultUsageAnalyticsLimit,
                            1,
                            TelemetryRepository.MaximumUsageAnalyticsLimit),
                        refresh == true,
                        token)));
        app.MapGet(
            "/api/v1/content/storage",
            async (CancellationToken token) =>
            {
                var storage = await _repository.GetContentStorageSnapshotAsync(token);
                return Results.Ok(
                    new
                    {
                        storage.GeneratedAt,
                        storage.MessageCount,
                        storage.OldestMessageAt,
                        storage.NewestMessageAt,
                        storage.DatabaseBytes,
                        storage.WalBytes,
                        storage.PageCount,
                        storage.FreePageCount,
                        storage.EstimatedReclaimableBytes,
                        analyticsGeneration = Interlocked.Read(
                            ref _contentAnalyticsInvalidationGeneration),
                        retentionDays = _settings.Current.ContentRetentionDays,
                        retention = Volatile.Read(ref _contentRetentionStatus)
                    });
            });
        app.MapGet(
            "/api/v1/content/search-capability",
            async (CancellationToken token) =>
                Results.Ok(
                    await _repository.GetContentSearchCapabilityAsync(token)));
        app.MapPost(
            "/api/v1/content/purge",
            async (ContentPurgeRequest request, CancellationToken token) =>
            {
                if (!string.Equals(
                        request.Confirmation,
                        ContentPurgeRequest.RequiredConfirmation,
                        StringComparison.Ordinal))
                {
                    return Results.BadRequest(
                        new
                        {
                            error = $"Typed confirmation must exactly match "
                                + ContentPurgeRequest.RequiredConfirmation + "."
                        });
                }

                await using var maintenanceLease =
                    _maintenanceCoordinator is null
                        ? null
                        : await _maintenanceCoordinator.AcquireAsync(
                            "content.purge",
                            token);
                await _contentMaintenanceGate.WaitAsync(token);
                long deletedMessages;
                try
                {
                    var purge = await _repository.PurgeMessageContentLogicallyAsync(
                        cancellationToken: token);
                    deletedMessages = purge.DeletedMessages;
                }
                finally
                {
                    // The repository may commit the logical delete before a
                    // cancellation is observed by its post-commit snapshot.
                    // Invalidate unconditionally so a pre-purge aggregate can
                    // never remain authoritative after an ambiguous outcome.
                    Interlocked.Exchange(ref _liveOverviewCachedAtTimestamp, 0);
                    InvalidateContentAnalyticsCache();
                    InvalidateSessionCatalogCache();
                    _contentMaintenanceGate.Release();
                }

                var storage = await _repository.GetContentStorageSnapshotAsync(token);
                return Results.Ok(
                    new
                    {
                        deletedMessages,
                        analyticsGeneration = Interlocked.Read(
                            ref _contentAnalyticsInvalidationGeneration),
                        logicalDeleteCompleted = deletedMessages > 0,
                        physicalReclaimPending = storage.EstimatedReclaimableBytes is > 0,
                        notice = deletedMessages > 0
                            ? "Content rows were logically deleted. Physical storage reclaim was not run."
                            : "No content rows existed. Physical storage reclaim was not run.",
                        storage
                    });
            });
        app.MapPost(
            "/api/v1/content/reclaim",
            async (ContentReclaimRequest request, CancellationToken token) =>
            {
                if (!string.Equals(
                        request.Confirmation,
                        ContentReclaimRequest.RequiredConfirmation,
                        StringComparison.Ordinal))
                {
                    return Results.BadRequest(
                        new
                        {
                            error = $"Typed confirmation must exactly match "
                                + ContentReclaimRequest.RequiredConfirmation + "."
                        });
                }

                await using var maintenanceLease =
                    _maintenanceCoordinator is null
                        ? null
                        : await _maintenanceCoordinator.AcquireAsync(
                            "content.reclaim",
                            token);
                var result = await _repository.ReclaimContentStorageAsync(token);
                return result.State is "blocked" or "failed"
                    ? Results.Json(result, statusCode: StatusCodes.Status409Conflict)
                    : Results.Ok(result);
            });
        app.MapGet(
            "/api/v1/backfill/status",
            async (CancellationToken token) =>
            {
                var settings = _settings.Current;
                var checkpoints = await _repository.GetHistoryBackfillCheckpointsAsync(token);
                var diagnostics = await _repository.GetDiagnosticsAsync(token);
                var diagnostic = diagnostics.FirstOrDefault(
                    static item => item.SourceId == "codex-history-backfill");
                var completedFiles = checkpoints.Values.Count(
                    static item => string.Equals(
                        item.State,
                        "complete",
                        StringComparison.OrdinalIgnoreCase));
                var observedBytes = checkpoints.Values.Sum(
                    static item => Math.Min(Math.Max(item.ByteOffset, 0), Math.Max(item.FileLength, 0)));
                var observedTotalBytes = checkpoints.Values.Sum(
                    static item => Math.Max(item.FileLength, 0));
                var checkpointProgress = observedTotalBytes > 0
                    ? Math.Clamp(observedBytes * 100d / observedTotalBytes, 0, 100)
                    : 0;
                var diagnosticCoverage = diagnostic?.CoveragePercent;
                var coveragePercent = diagnosticCoverage is not null
                    && double.IsFinite(diagnosticCoverage.Value)
                    && diagnosticCoverage.Value is >= 0 and <= 100
                        ? diagnosticCoverage.Value
                        : checkpointProgress;
                var parseErrors = diagnostic?.ParseErrors
                    ?? checkpoints.Values.Sum(static item => item.ParseErrors);
                var skippedOversizedLines = diagnostic?.SkippedOversizedLines
                    ?? checkpoints.Values.Sum(
                        static item => item.SkippedOversizedLines);
                var manualAvailable = _runHistoryBackfillNow is not null;
                var schedulerStatus =
                    _getHistoryBackfillSchedulerStatus?.Invoke();
                var automaticSchedulerAvailable =
                    _getHistoryBackfillSchedulerStatus is not null;
                var hasCompleteObservedCoverage = diagnostic is not null
                    && coveragePercent >= 100d - 0.001d;
                var observedInventoryState = checkpoints.Count == 0
                    ? "not_started"
                    : completedFiles == checkpoints.Count
                      && hasCompleteObservedCoverage
                        ? "complete"
                        : "progress_observed";
                var executionState = !settings.HistoryBackfillEnabled
                    ? "disabled"
                    : schedulerStatus is not null
                      && !string.IsNullOrWhiteSpace(schedulerStatus.State)
                        ? schedulerStatus.State.Trim()
                        : !automaticSchedulerAvailable
                            ? checkpoints.Count == 0
                                ? "unavailable"
                                : observedInventoryState
                            : observedInventoryState;
                // Scheduling is an execution axis only. Disabling the worker
                // must not erase a previously observed partial/degraded
                // history-quality diagnostic, and missing evidence must not be
                // promoted to healthy merely because a scan reported complete.
                var qualityState = diagnostic?.State ?? "unknown";
                // Preserve `state` as the compatibility alias for source
                // health. New clients can read executionState independently.
                var state = qualityState;
                var message = executionState == "disabled"
                    ? "历史回填已关闭；已保存的检查点仅代表此前观察到的清单。"
                    : diagnostic?.Message
                        ?? (checkpoints.Count == 0
                            ? "尚未收到历史回填检查点。"
                            : "状态仅依据最后观察到的清单和检查点；不证明正式精确历史已经完整。");
                if (!manualAvailable && !settings.HistoryBackfillEnabled)
                {
                    message = "历史回填已关闭，且当前宿主不提供手动回填；已保存的检查点仅代表此前观察到的清单。";
                }
                else if (!automaticSchedulerAvailable
                         && settings.HistoryBackfillEnabled)
                {
                    message = checkpoints.Count == 0
                        ? "当前宿主未运行历史回填调度器。"
                        : "当前宿主未运行历史回填调度器；这里仅显示最后观察到的清单，不证明正式精确历史已经完整。";
                }
                else if (observedInventoryState == "complete")
                {
                    message = "最后观察到的清单已到达记录边界；这不证明正式精确历史已经完整。";
                }
                var sourceInventory = _getHistorySourceInventory?.Invoke();
                var sourceInventorySummary =
                    DescribeHistorySourceInventory(sourceInventory);
                if (sourceInventorySummary is not null)
                {
                    message = message + " " + sourceInventorySummary;
                }
                var oversized = await _repository.GetOversizedHistoryLineCountsAsync(token);
                var oversizedSummary = DescribeOversizedHistoryLines(oversized, skippedOversizedLines);
                if (oversizedSummary is not null)
                {
                    message = message + " " + oversizedSummary;
                }
                return Results.Ok(
                    new
                    {
                        semanticContractId = CodexSemanticContract.ContractId,
                        tokenAccountingContractId =
                            CodexSemanticContract.TokenAccountingContractId,
                        tokenOrdinalContractId =
                            CodexSemanticContract.TokenOrdinalContractId,
                        historyReplayContractVersion =
                            CodexSemanticContract.HistoryReplayContractVersion,
                        sessionIdentityContractId =
                            CodexSemanticContract.SessionIdentityContractId,
                        projectIdentityContractId =
                            CodexSemanticContract.ProjectIdentityContractId,
                        sessionTitleContractId =
                            CodexSemanticContract.SessionTitleContractId,
                        enabled = settings.HistoryBackfillEnabled,
                        manualAvailable,
                        automaticSchedulerAvailable,
                        onlyWhenIdle = settings.HistoryBackfillOnlyWhenIdle,
                        state,
                        executionState,
                        qualityState,
                        message,
                        observedFiles = checkpoints.Count,
                        completedFiles,
                        observedBytes,
                        observedTotalBytes,
                        checkpointProgressPercent = checkpointProgress,
                        observedProgressPercent = coveragePercent,
                        coveragePercent,
                        parseErrors,
                        skippedOversizedLines,
                        diagnosticUpdatedAt = diagnostic?.UpdatedAt,
                        schedulerState = schedulerStatus?.State,
                        schedulerLastAttemptAt = schedulerStatus?.LastAttemptAt,
                        schedulerNextAttemptAt = schedulerStatus?.NextAttemptAt,
                        schedulerLastResult = schedulerStatus?.LastResult,
                        sourceInventory,
                        sourceInventorySummary,
                        skippedOversizedNonTokenRecords = oversized.NonTokenRecordsSkipped,
                        skippedOversizedTokenCapableChunks = oversized.TokenCapableChunks,
                        oversizedFailClosedSources = oversized.FailClosedSources,
                        oversizedSummary
                    });
            });
        app.MapGet("/api/v1/settings", () => Results.Ok(_settings.Current));
        app.MapPost(
            "/api/v1/settings",
            async (TokenScopeSettings settings, CancellationToken token) =>
            {
                var previousRetentionDays = _settings.Current.ContentRetentionDays;
                var previousCaptureMessageContent =
                    _settings.Current.CaptureMessageContent;
                var previousSessionTitleDisplayMode =
                    _settings.Current.SessionTitleDisplayMode;
                var saved = await _settings.SaveAsync(settings, token);
                _collector.SetCaptureMessageContent(saved.CaptureMessageContent);
                // Claude roots and attribution rules follow the new settings
                // on the collector's next pass.
                _claudeCollector?.RequestRefresh();
                ReleaseClaudeCodeCache();
                if (saved.CaptureMessageContent != previousCaptureMessageContent
                    || !string.Equals(
                        saved.SessionTitleDisplayMode,
                        previousSessionTitleDisplayMode,
                        StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Exchange(ref _liveOverviewCachedAtTimestamp, 0);
                    InvalidateSessionCatalogCache();
                }
                if (saved.CaptureMessageContent != previousCaptureMessageContent)
                {
                    InvalidateContentAnalyticsCache();
                }

                if (saved.ContentRetentionDays != previousRetentionDays)
                {
                    Volatile.Write(
                        ref _contentRetentionStatus,
                        saved.ContentRetentionDays <= 0
                            ? new ContentRetentionRuntimeStatus(
                                "disabled",
                                DateTimeOffset.UtcNow,
                                0,
                                "自动保留已关闭；未删除内容。")
                            : new ContentRetentionRuntimeStatus(
                                "pending",
                                null,
                                0,
                                $"新的 {saved.ContentRetentionDays} 天保留策略将在下次后台检查应用。"));
                }

                return Results.Ok(saved);
            });
        app.MapGet(
            "/api/v1/events",
            (HttpContext context) =>
                StreamEventsAsync(context, dashboardLifetimeCancellation.Token));

        var started = false;
        try
        {
            await app.StartAsync(cancellationToken);
            started = true;
            var addresses = app.Services
                .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.SingleOrDefault();
            if (address is null)
            {
                throw new InvalidOperationException("Local dashboard address was not assigned.");
            }

            if (_ownsSessionTitleMaintenance)
            {
                await _sessionTitleMaintenance.RefreshNowAsync(
                    cancellationToken);
                await _sessionTitleMaintenance.StartAsync(cancellationToken);
            }

            await _repository.RecordServingLedgerAsync(cancellationToken);
            var assignedBaseUri = new Uri(address.EndsWith('/') ? address : address + "/");
            StartAntigravityObservations(_repository.DatabaseDirectory, _snapshotRevisions);
            StartContentRetentionMaintenance();
            await ResumeHostOwnedClaudeQuotaSignalLoopAsync(cancellationToken);
            StartUnifiedForecastWorkers();
            var quotaCalibrationTask = RunQuotaCalibrationAsync(dashboardLifetimeCancellation.Token);
            lock (_lifecycleGate)
            {
                _application = app;
                _dashboardLifetimeCancellation = dashboardLifetimeCancellation;
                _quotaCalibrationTask = quotaCalibrationTask;
                _activeHostGeneration = hostGeneration;
                BaseUri = assignedBaseUri;
            }
        }
        catch
        {
            AbortHarnessRescanGeneration(harnessRescanLifecycle);
            await dashboardLifetimeCancellation.CancelAsync();
            try
            {
                await StopAntigravityObservationsAsync();
            }
            catch
            {
                // Preserve the startup failure while cleaning up background observation workers.
            }
            if (started)
            {
                try
                {
                    using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await app.StopAsync(stopTimeout.Token);
                }
                catch
                {
                    // Preserve the startup failure while still disposing the failed host.
                }
            }

            try
            {
                await app.DisposeAsync();
            }
            catch
            {
                // Preserve the original startup failure for diagnosis.
            }

            Task? failedQuotaTask = null;
            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_application, app))
                {
                    _application = null;
                    _dashboardLifetimeCancellation = null;
                    failedQuotaTask = _quotaCalibrationTask;
                    _quotaCalibrationTask = null;
                    if (_activeHostGeneration == hostGeneration)
                    {
                        _activeHostGeneration = 0;
                    }

                    BaseUri = null;
                }
            }

            if (failedQuotaTask is not null)
            {
                try
                {
                    await failedQuotaTask;
                }
                catch
                {
                    // Preserve the original startup failure for diagnosis.
                }
            }

            await CancelIdleResourceReleaseAsync(hostGeneration);
            await DrainHarnessRescanLifecycleAsync(harnessRescanLifecycle, CancellationToken.None);
            dashboardLifetimeCancellation.Dispose();
            try
            {
                if (_ownsSessionTitleMaintenance)
                {
                    await _sessionTitleMaintenance.DisposeAsync();
                }
            }
            catch
            {
                // Preserve the attempt's failure so an address-in-use fallback can proceed.
            }

            try
            {
                await CloseClaudeLedgerAsync();
            }
            catch
            {
                // Preserve the attempt's failure so an address-in-use fallback can proceed.
            }

            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Close this host generation's harness rescan gate and snapshot every per-generation
            // background task/handle (including idle resource release) BEFORE clearing BaseUri or
            // awaiting any teardown work, so an overlapping StartAsync cannot have its tasks or
            // newly scheduled idle resource release awaited or canceled by this StopAsync.
            var harnessRescanLifecycle = DetachHarnessRescanLifecycleForShutdown();
            CancellationTokenSource? retentionLoopCancellation;
            Task? retentionLoopTask;
            WebApplication? application;
            CancellationTokenSource? dashboardLifetimeCancellation;
            Task? quotaCalibrationTask;
            AntigravityObservationGeneration? agObservations;
            CancellationTokenSource? initialIdleReleaseCancellation;
            Task? initialIdleReleaseTask;
            long stoppedGeneration;
            lock (_lifecycleGate)
            {
                retentionLoopCancellation = _retentionLoopCancellation;
                retentionLoopTask = _retentionLoopTask;
                _retentionLoopCancellation = null;
                _retentionLoopTask = null;

                application = _application;
                dashboardLifetimeCancellation = _dashboardLifetimeCancellation;
                quotaCalibrationTask = _quotaCalibrationTask;
                _application = null;
                _dashboardLifetimeCancellation = null;
                _quotaCalibrationTask = null;

                stoppedGeneration = _activeHostGeneration;
                _activeHostGeneration = 0;

                agObservations = DetachAntigravityObservationsLocked();
                (initialIdleReleaseCancellation, initialIdleReleaseTask) =
                    DetachIdleResourceRelease(stoppedGeneration);
                BaseUri = null;
            }

            await CancelDetachedIdleResourceReleaseAsync(
                initialIdleReleaseCancellation,
                initialIdleReleaseTask);
            if (retentionLoopCancellation is not null)
            {
                await retentionLoopCancellation.CancelAsync();
                if (retentionLoopTask is not null)
                {
                    try
                    {
                        await retentionLoopTask;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                retentionLoopCancellation.Dispose();
            }

            if (application is null && dashboardLifetimeCancellation is null)
            {
                await StopAntigravityObservationsAsync(agObservations);
                await DrainHarnessRescanLifecycleAsync(harnessRescanLifecycle, cancellationToken);
                return;
            }

            try
            {
                await StopAntigravityObservationsAsync(agObservations);
                if (dashboardLifetimeCancellation is not null)
                {
                    await dashboardLifetimeCancellation.CancelAsync();
                    if (quotaCalibrationTask is not null)
                    {
                        await quotaCalibrationTask;
                    }

                    // It runs on the host's token, not on a request. Let it leave the database first.
                    await _forecastReads.DrainAsync(SharedReadDrainLimit);
                    await DrainUnifiedForecastReadsAsync();
                }

                if (application is not null)
                {
                    await application.StopAsync(cancellationToken);
                }
            }
            finally
            {
                await DrainHarnessRescanLifecycleAsync(harnessRescanLifecycle, cancellationToken);
                _t3CodeAnalytics.KeepLastTurns(_repository.DatabaseDirectory, ending: true);
                _overviewSnapshots?.Quota.Keep(ending: true);
                if (_ownsSessionTitleMaintenance)
                {
                    await _sessionTitleMaintenance.DisposeAsync();
                }

                await CloseClaudeLedgerAsync();
                if (application is not null)
                {
                    await application.DisposeAsync();
                }

                dashboardLifetimeCancellation?.Dispose();
                await CancelIdleResourceReleaseAsync(stoppedGeneration);
            }
        }
        finally
        {
            try
            {
                // Stop and await the host-owned Claude signal loop before the final
                // pool clear so no later pass can reopen the signal store.
                await StopClaudeQuotaSignalsAsync();
            }
            catch
            {
                // Preserve an earlier stop failure while still releasing pools.
            }
            finally
            {
                // A timed-out loop keeps the pools until DisposeAsync awaits its exit.
                if (!HasRunningClaudeQuotaSignalTask)
                {
                    ClearManagedConnectionPoolsBestEffort();
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
            _collector.DataChanged -= HandleCollectorDataChanged;
            _sessionTitleMaintenance.TitlesChanged -=
                HandleSessionTitlesChanged;
            if (_ownsSessionTitleMaintenance)
            {
                await _sessionTitleMaintenance.DisposeAsync();
            }

            if (_ownsDashboardSnapshots)
            {
                await _dashboardSnapshots.StopAsync();
            }
        }
        finally
        {
            try
            {
                await StopClaudeQuotaSignalsAsync();
            }
            catch
            {
                // Preserve the disposal failure while still releasing pools.
            }
            finally
            {
                // Wait for a loop that outlived Stop's timeout before the final pool clear.
                await WaitForClaudeQuotaSignalExitAsync();
                ClearManagedConnectionPoolsBestEffort();
            }
        }
    }

    private void ClearManagedConnectionPoolsBestEffort()
    {
        try
        {
            _repository.ClearIdleConnectionPool();
        }
        catch
        {
            // Shutdown cleanup is best-effort if a provider-specific pool trim fails.
        }

        var claudePath = _claudeAnalytics?.Store.DatabasePath ?? _claudeQuotaSignals?.Store.DatabasePath;
        if (!string.IsNullOrWhiteSpace(claudePath))
        {
            try
            {
                ClaudeSchemeBService.ClearIdleConnectionPool(claudePath);
            }
            catch
            {
                // Shutdown cleanup is best-effort if a provider-specific pool trim fails.
            }
        }

        if (_claudeAnalytics?.Store is { } claudeStore)
        {
            try
            {
                claudeStore.ClearIdleConnectionPool();
            }
            catch
            {
                // Shutdown cleanup is best-effort if a provider-specific pool trim fails.
            }
        }

        if (_claudeQuotaSignals?.Store is { } signalStore)
        {
            try
            {
                signalStore.ClearIdleConnectionPool();
            }
            catch
            {
                // Shutdown cleanup is best-effort if a provider-specific pool trim fails.
            }
        }
    }

    private static bool IsAddressAlreadyInUse(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is Microsoft.AspNetCore.Connections.AddressInUseException
                || current is SocketException
                {
                    // Windows denies a port inside a block it has set aside for virtual machines.
                    SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                })
            {
                return true;
            }
        }

        return false;
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var suppliedValues = request.Headers["X-TokenScope-Token"];
        if (suppliedValues.Count != 1)
        {
            return false;
        }

        var supplied = suppliedValues[0];
        if (supplied is null)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(_accessToken);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        try
        {
            return expectedBytes.Length == suppliedBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedBytes);
            CryptographicOperations.ZeroMemory(suppliedBytes);
        }
    }

    private async Task<DashboardOverview> GetCachedOverviewAsync(
        CancellationToken cancellationToken)
    {
        var presentationGeneration = Interlocked.Read(
            ref _sessionCatalogInvalidationGeneration);
        var liveTask = GetCachedLiveOverviewAsync(cancellationToken);
        var heavyTask = GetCachedHeavyOverviewAsync(cancellationToken);
        await Task.WhenAll(liveTask, heavyTask);
        var live = await liveTask;
        var heavy = await heavyTask;
        var activeSessions = IncludeDetailedSessionText()
            && Interlocked.Read(ref _sessionCatalogInvalidationGeneration)
                == presentationGeneration
            ? live.ActiveSessions
            : RemovePromptPreviews(live.ActiveSessions);
        return new DashboardOverview(
            live.GeneratedAt,
            WithQuotaSeverity(live.Codex),
            activeSessions,
            heavy.RecentHistory,
            heavy.TopTools,
            live.Diagnostics);
    }

    private async Task<DashboardLiveSnapshot> GetCachedLiveOverviewForApiAsync(
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var presentationGeneration = Interlocked.Read(
            ref _sessionCatalogInvalidationGeneration);
        var live = await GetCachedLiveOverviewAsync(
            cancellationToken,
            forceRefresh);
        var includeDetailedText = IncludeDetailedSessionText()
            && Interlocked.Read(ref _sessionCatalogInvalidationGeneration)
                == presentationGeneration;
        return live with
        {
            Codex = WithQuotaSeverity(live.Codex) with
            {
                Coverage = await GetCodexSourceCoverageAsync(cancellationToken)
            },
            CapacityPreview = LatestCapacity(live.Codex.QuotaAssessment.Lead),
            ActiveSessions = includeDetailedText
                ? live.ActiveSessions
                : RemovePromptPreviews(live.ActiveSessions)
        };
    }

    private bool IncludeDetailedSessionText(string? requestedTitleMode = null)
    {
        if (!_settings.Current.CaptureMessageContent)
        {
            return false;
        }

        var titleMode = requestedTitleMode
            ?? _settings.Current.SessionTitleDisplayMode;
        return string.Equals(
            titleMode?.Trim(),
            "official",
            StringComparison.OrdinalIgnoreCase);
    }

    private ProviderOverview WithQuotaSeverity(ProviderOverview overview)
    {
        var settings = _settings.Current;
        var severity = QuotaAssessmentPolicy.GetSeverity(
            overview.QuotaAssessment,
            settings.QuotaWarningPercent,
            settings.QuotaCriticalPercent);
        return overview with
        {
            QuotaSeverity = severity.ToString().ToLowerInvariant()
        };
    }

    private async Task<DashboardLiveSnapshot> GetCachedLiveOverviewAsync(
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var includeDetailedTitles = IncludeDetailedSessionText();
        var expectedTitleMode = includeDetailedTitles ? 1 : 0;
        var presentationGeneration = Interlocked.Read(
            ref _sessionCatalogInvalidationGeneration);
        var cached = Volatile.Read(ref _cachedLiveOverview);
        var cachedAt = Interlocked.Read(ref _liveOverviewCachedAtTimestamp);
        if (!forceRefresh
            && cached is not null
            && cachedAt != 0
            && Volatile.Read(ref _liveOverviewTitleMode) == expectedTitleMode
            && Interlocked.Read(ref _liveOverviewPublishedGeneration)
                == presentationGeneration
            && Interlocked.Read(ref _sessionCatalogInvalidationGeneration)
                == presentationGeneration
            && Stopwatch.GetElapsedTime(cachedAt) < LiveOverviewCacheLifetime)
        {
            return cached;
        }

        await _liveOverviewCacheGate.WaitAsync(cancellationToken);
        try
        {
            DashboardLiveSnapshot? lastSnapshot = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                includeDetailedTitles = IncludeDetailedSessionText();
                expectedTitleMode = includeDetailedTitles ? 1 : 0;
                presentationGeneration = Interlocked.Read(
                    ref _sessionCatalogInvalidationGeneration);
                cached = Volatile.Read(ref _cachedLiveOverview);
                cachedAt = Interlocked.Read(ref _liveOverviewCachedAtTimestamp);
                if (!forceRefresh
                    && cached is not null
                    && cachedAt != 0
                    && Volatile.Read(ref _liveOverviewTitleMode)
                        == expectedTitleMode
                    && Interlocked.Read(ref _liveOverviewPublishedGeneration)
                        == presentationGeneration
                    && Interlocked.Read(
                            ref _sessionCatalogInvalidationGeneration)
                        == presentationGeneration
                    && Stopwatch.GetElapsedTime(cachedAt)
                        < LiveOverviewCacheLifetime)
                {
                    return cached;
                }

                // The counts of today and of all time are the overview's. They would
                // take the whole ledger here.
                lastSnapshot = await _runtimeMetrics.MeasureAsync(
                    "dashboard.query.live",
                    async () => await _repository.GetDashboardLiveSnapshotAsync(
                        sessionLimit: 24,
                        includeDerivedTitles: includeDetailedTitles,
                        withTotals: false,
                        cancellationToken: cancellationToken));
                if (Interlocked.Read(
                        ref _sessionCatalogInvalidationGeneration)
                    != presentationGeneration)
                {
                    continue;
                }

                Volatile.Write(ref _cachedLiveOverview, lastSnapshot);
                Volatile.Write(ref _liveOverviewTitleMode, expectedTitleMode);
                Interlocked.Exchange(
                    ref _liveOverviewCachedAtTimestamp,
                    Stopwatch.GetTimestamp());
                Interlocked.Exchange(
                    ref _liveOverviewPublishedGeneration,
                    presentationGeneration);
                return lastSnapshot;
            }

            return lastSnapshot! with
            {
                ActiveSessions = RemovePromptPreviews(
                    lastSnapshot.ActiveSessions)
            };
        }
        finally
        {
            _liveOverviewCacheGate.Release();
        }
    }

    private async Task<SessionCatalogPage> GetSessionCatalogForApiAsync(
        int? offset,
        int? limit,
        string? sort,
        string? direction,
        string? filter,
        string? projectId,
        string? model,
        string? sessionKind,
        string? taskVisibility,
        string? tag,
        string? filterTag,
        string? sortTag,
        string? titleMode,
        string? scope,
        bool? includeHistoricalGhosts,
        bool? visibleTitledOnly,
        bool? includeActivityAggregate,
        bool cacheCompleteCatalog,
        CancellationToken cancellationToken)
    {
        var requestPresentationGeneration = Interlocked.Read(
            ref _sessionCatalogInvalidationGeneration);
        var includeDerivedTitle = IncludeDetailedSessionText(titleMode);
        var query = new SessionCatalogQuery
        {
            Offset = offset ?? 0,
            // Keep the public paging surface bounded even though repository
            // callers may deliberately request larger internal batches.
            Limit = Math.Clamp(limit ?? 100, 1, 200),
            Sort = sort ?? "lastEvent",
            Direction = direction ?? "desc",
            Filter = filter,
            ProjectId = projectId,
            Model = model,
            SessionKind = sessionKind,
            TaskVisibility = taskVisibility,
            Tag = tag,
            FilterTag = filterTag,
            SortTag = sortTag,
            TitleMode = titleMode ?? "smart",
            CatalogScope = scope ?? "current",
            IncludeHistoricalGhosts = includeHistoricalGhosts == true,
            IncludeDerivedTitle = includeDerivedTitle,
            VisibleTitledOnly = visibleTitledOnly == true,
            IncludeActivityAggregate = includeActivityAggregate != false
        };
        var page = cacheCompleteCatalog && query.IncludeActivityAggregate
            ? await GetCachedSessionCatalogPageAsync(query, cancellationToken)
            : await QuerySessionCatalogGenerationSafeAsync(
                query,
                cancellationToken);
        if (includeDerivedTitle
            && IncludeDetailedSessionText(titleMode)
            && Interlocked.Read(ref _sessionCatalogInvalidationGeneration)
                == requestPresentationGeneration)
        {
            return page;
        }

        return page with { Items = RemovePromptPreviews(page.Items) };
    }

    private async Task<SessionCatalogPage> GetCachedSessionCatalogPageAsync(
        SessionCatalogQuery query,
        CancellationToken cancellationToken)
    {
        var generation = Interlocked.Read(
            ref _sessionCatalogInvalidationGeneration);
        if (_sessionCatalogCache.TryGetValue(query, out var cached)
            && cached.Generation == generation
            && Stopwatch.GetElapsedTime(cached.CachedAtTimestamp)
                < SessionCatalogCacheLifetime)
        {
            return cached.Page;
        }

        await _sessionCatalogCacheGate.WaitAsync(cancellationToken);
        try
        {
            SessionCatalogPage? lastPage = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                generation = Interlocked.Read(
                    ref _sessionCatalogInvalidationGeneration);
                if (_sessionCatalogCache.TryGetValue(query, out cached)
                    && cached.Generation == generation
                    && Stopwatch.GetElapsedTime(cached.CachedAtTimestamp)
                        < SessionCatalogCacheLifetime)
                {
                    return cached.Page;
                }

                lastPage = await QuerySessionCatalogAsync(
                    query,
                    cancellationToken);
                if (Interlocked.Read(ref _sessionCatalogInvalidationGeneration)
                    != generation)
                {
                    continue;
                }

                foreach (var entry in _sessionCatalogCache)
                {
                    if (entry.Value.Generation != generation
                        || Stopwatch.GetElapsedTime(
                            entry.Value.CachedAtTimestamp)
                            >= SessionCatalogCacheLifetime)
                    {
                        _sessionCatalogCache.TryRemove(entry.Key, out _);
                    }
                }
                if (_sessionCatalogCache.Count >= SessionCatalogCacheEntryLimit
                    && !_sessionCatalogCache.ContainsKey(query))
                {
                    var oldest = _sessionCatalogCache
                        .OrderBy(static entry => entry.Value.CachedAtTimestamp)
                        .FirstOrDefault();
                    if (oldest.Key is not null)
                    {
                        _sessionCatalogCache.TryRemove(oldest.Key, out _);
                    }
                }
                _sessionCatalogCache[query] = new SessionCatalogCacheEntry(
                    lastPage,
                    Stopwatch.GetTimestamp(),
                    generation);
                return lastPage;
            }

            // Repeated invalidation can outpace both attempts. Never return
            // prompt-derived text from a generation that may have been purged
            // or disabled while it was being read.
            return query.IncludeDerivedTitle
                ? lastPage! with
                {
                    Items = RemovePromptPreviews(lastPage.Items)
                }
                : lastPage!;
        }
        finally
        {
            _sessionCatalogCacheGate.Release();
        }
    }

    private async Task<SessionCatalogPage> QuerySessionCatalogAsync(
        SessionCatalogQuery query,
        CancellationToken cancellationToken) =>
        await _runtimeMetrics.MeasureAsync(
            "dashboard.query.session_catalog",
            async () => await _repository.GetSessionCatalogAsync(
                query,
                cancellationToken));

    private async Task<SessionCatalogPage>
        QuerySessionCatalogGenerationSafeAsync(
            SessionCatalogQuery query,
            CancellationToken cancellationToken)
    {
        SessionCatalogPage? lastPage = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var generation = Interlocked.Read(
                ref _sessionCatalogInvalidationGeneration);
            lastPage = await QuerySessionCatalogAsync(query, cancellationToken);
            if (Interlocked.Read(ref _sessionCatalogInvalidationGeneration)
                == generation)
            {
                return lastPage;
            }
        }

        return query.IncludeDerivedTitle
            ? lastPage! with
            {
                Items = RemovePromptPreviews(lastPage.Items)
            }
            : lastPage!;
    }

    private static IReadOnlyList<SessionListItem> RemovePromptPreviews(
        IReadOnlyList<SessionListItem> sessions)
    {
        return sessions.Any(static session => session.PromptPreview is not null)
            ? sessions.Select(
                    static session => session with
                    {
                        PromptPreview = null,
                        DerivedTitle = session.DisplayTitle,
                        TitleProvenance = session.DisplayTitle is null
                            ? null
                            : session.TitleProvenance,
                        TitleUpdatedAt = session.DisplayTitle is null
                            ? null
                            : session.TitleUpdatedAt
                    })
                .ToArray()
            : sessions;
    }

    private void HandleSessionTitlesChanged(
        object? sender,
        EventArgs args)
    {
        InvalidateSessionPresentationCaches();
    }

    private void HandleCollectorDataChanged(
        object? sender,
        EventArgs args)
    {
        MarkIngestRevision();
        // The SSE stream is only a signal. Keep established snapshots until
        // their short TTL expires. Clearing
        // them for every accepted JSONL delta made an active dashboard scan
        // the complete usage ledger continuously. Only an initial empty state
        // is invalidated immediately so first-use data is never hidden.
        var live = Volatile.Read(ref _cachedLiveOverview);
        if (live is null || live.Codex.IndexedSessions == 0)
        {
            Volatile.Write(ref _cachedLiveOverview, null);
            Interlocked.Exchange(ref _liveOverviewCachedAtTimestamp, 0);
        }

        if (Volatile.Read(ref _cachedUsageCapacity) is null)
        {
            Interlocked.Exchange(ref _usageCapacityCachedAtTimestamp, 0);
        }

        if (_sessionCatalogCache.Values.Any(
                static entry => entry.Page.Total == 0))
        {
            InvalidateSessionCatalogCache();
        }
    }

    private void InvalidateTokenUsageCaches()
    {
        _dashboardSnapshots.Invalidate();
        InvalidateUsageCapacityCache();
    }

    private void InvalidateSessionPresentationCaches()
    {
        _dashboardSnapshots.Invalidate();
        InvalidateSessionCatalogCache();
        Volatile.Write(ref _cachedLiveOverview, null);
        Volatile.Write(ref _cachedHeavyOverview, null);
        Interlocked.Exchange(ref _liveOverviewCachedAtTimestamp, 0);
        Interlocked.Exchange(ref _heavyOverviewCachedAtTimestamp, 0);
    }

    private void InvalidateSessionCatalogCache()
    {
        Interlocked.Increment(ref _sessionCatalogInvalidationGeneration);
        _sessionCatalogCache.Clear();
    }

    private async Task<IResult> GetOperationalHealthAsync(
        CancellationToken cancellationToken)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        IReadOnlyList<SourceDiagnostic> diagnostics = Array.Empty<SourceDiagnostic>();
        var databaseReadable = true;
        string? databaseErrorCode = null;
        try
        {
            diagnostics = await _repository.GetDiagnosticsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            databaseReadable = false;
            databaseErrorCode = "diagnostics_read_failed";
        }

        IReadOnlyList<QuotaWindowStatus> quotaWindows = Array.Empty<QuotaWindowStatus>();
        string? quotaErrorCode = null;
        if (databaseReadable)
        {
            try
            {
                quotaWindows = await _repository.GetQuotaWindowsAsync(
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                quotaErrorCode = "quota_read_failed";
            }
        }
        else
        {
            quotaErrorCode = "database_unreadable";
        }

        CodexOtelRuntimeSnapshot? otelSnapshot = null;
        string? otelSnapshotErrorCode = null;
        if (_otelRuntime is not null)
        {
            try
            {
                otelSnapshot = await _otelRuntime.GetSnapshotAsync(
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                otelSnapshotErrorCode = "runtime_snapshot_failed";
            }
        }

        var coreDiagnostics = diagnostics
            .Where(static item => !IsOperationalOptionalSource(item.SourceId))
            .ToArray();
        var optionalDiagnostics = diagnostics
            .Where(static item => IsOperationalOptionalSource(item.SourceId))
            .ToArray();
        var coreState = !databaseReadable
                        || quotaErrorCode is not null
                        || !string.IsNullOrWhiteSpace(_settings.LastLoadIssue)
                        || coreDiagnostics.Any(
                            static item => IsOperationalBlockingState(item.State))
            ? "degraded"
            : coreDiagnostics.Any(
                    static item => IsOperationalPartialState(item.State))
                || quotaWindows.Any(static item => item.IsStale || item.HasConflict)
                ? "partial"
                : "healthy";

        var configuredOtelEnabled = _settings.Current.CodexOtelEnabled;
        var otelListenerState = otelSnapshot?.ListenerState
                                ?? (configuredOtelEnabled ? "unavailable" : "disabled");
        var otelFreshnessState = otelSnapshot?.FreshnessState ?? "unknown";
        var optionalState =
            otelSnapshotErrorCode is not null
            || (configuredOtelEnabled && otelSnapshot is null)
            || optionalDiagnostics.Any(
                static item => IsOperationalBlockingState(item.State))
            || IsOperationalBlockingState(otelListenerState)
            || string.Equals(otelFreshnessState, "stale", StringComparison.OrdinalIgnoreCase)
                ? "degraded"
                : optionalDiagnostics.Any(
                    static item => IsOperationalPartialState(item.State))
                  || string.Equals(
                      otelFreshnessState,
                      "partial",
                      StringComparison.OrdinalIgnoreCase)
                    ? "partial"
                    : otelSnapshot is { Enabled: true }
                      && string.Equals(
                          otelListenerState,
                          "running",
                          StringComparison.OrdinalIgnoreCase)
                      && string.Equals(
                          otelFreshnessState,
                          "fresh",
                          StringComparison.OrdinalIgnoreCase)
                        ? "healthy"
                        : "neutral";

        var staleQuotaWindows = quotaWindows.Count(static item => item.IsStale);
        var conflictingQuotaWindows = quotaWindows.Count(static item => item.HasConflict);
        var quotaState = quotaErrorCode is not null
            ? "degraded"
            : quotaWindows.Count == 0
                ? "waiting"
                : conflictingQuotaWindows > 0 || staleQuotaWindows > 0
                    ? "partial"
                    : "healthy";
        var quotaFreshness = quotaErrorCode is not null
            ? "unknown"
            : quotaWindows.Count == 0
                ? "unknown"
                : staleQuotaWindows == 0
                    ? "fresh"
                    : staleQuotaWindows == quotaWindows.Count
                        ? "stale"
                        : "partial";
        var newestQuotaObservation = quotaWindows.Count == 0
            ? (DateTimeOffset?)null
            : quotaWindows.Max(static item => item.FetchedAt);
        var payload = new
        {
            status = coreState,
            provider = "codex",
            kind = "operational",
            checkedAt,
            core = new
            {
                state = coreState,
                sources = coreDiagnostics.Select(ToOperationalSourceStatus)
            },
            optional = new
            {
                state = optionalState,
                sources = optionalDiagnostics.Select(ToOperationalSourceStatus)
            },
            database = new
            {
                readable = databaseReadable,
                state = databaseReadable ? "readable" : "unreadable",
                errorCode = databaseErrorCode
            },
            quota = new
            {
                state = quotaState,
                freshness = quotaFreshness,
                windowCount = quotaWindows.Count,
                staleWindowCount = staleQuotaWindows,
                conflictingWindowCount = conflictingQuotaWindows,
                newestObservationAt = newestQuotaObservation,
                errorCode = quotaErrorCode
            },
            otel = new
            {
                enabled = otelSnapshot?.Enabled ?? false,
                configuredEnabled = configuredOtelEnabled,
                state = otelSnapshot?.State
                        ?? (configuredOtelEnabled ? "unavailable" : "disabled"),
                listenerState = otelListenerState,
                freshnessState = otelFreshnessState,
                lastBatchAgeSeconds = otelSnapshot?.LastBatchAgeSeconds,
                compatibilityWarningCode = otelSnapshot?.CompatibilityWarningCode,
                errorCode = otelSnapshotErrorCode ?? otelSnapshot?.ErrorCode
            }
        };

        return string.Equals(coreState, "degraded", StringComparison.Ordinal)
            ? Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(payload);
    }

    private static object ToOperationalSourceStatus(SourceDiagnostic diagnostic)
    {
        return new
        {
            diagnostic.SourceId,
            diagnostic.State,
            diagnostic.UpdatedAt,
            diagnostic.LastAttemptAt,
            diagnostic.LastSuccessAt,
            diagnostic.LastFailureCode
        };
    }

    private static bool IsOperationalOptionalSource(string sourceId)
    {
        return sourceId is
            "codex-official-otel"
            or "codex-fork-lineage"
            or SessionTitleMaintenanceService.IndexDiagnosticSourceId
            or SessionTitleMaintenanceService.CoverageDiagnosticSourceId;
    }

    private static bool IsOperationalBlockingState(string state)
    {
        return state.ToLowerInvariant() switch
        {
            "degraded"
                or "error"
                or "failed"
                or "unavailable"
                or "stale"
                or "unhealthy"
                or "critical"
                or "corrupt" => true,
            _ => false
        };
    }

    private static bool IsOperationalPartialState(string state)
    {
        return string.Equals(state, "partial", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DashboardOverview> GetCachedHeavyOverviewAsync(
        CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _cachedHeavyOverview);
        var cachedAt = Interlocked.Read(ref _heavyOverviewCachedAtTimestamp);
        if (cached is not null
            && cachedAt != 0
            && Stopwatch.GetElapsedTime(cachedAt) < TimeSpan.FromSeconds(30))
        {
            return cached;
        }

        await _heavyOverviewCacheGate.WaitAsync(cancellationToken);
        try
        {
            cached = _cachedHeavyOverview;
            cachedAt = _heavyOverviewCachedAtTimestamp;
            if (cached is not null
                && cachedAt != 0
                && Stopwatch.GetElapsedTime(cachedAt) < TimeSpan.FromSeconds(30))
            {
                return cached;
            }

            cached = await _runtimeMetrics.MeasureAsync(
                "dashboard.query.overview",
                async () => await _repository.GetOverviewAsync(
                    cancellationToken: cancellationToken));
            Volatile.Write(ref _cachedHeavyOverview, cached);
            Interlocked.Exchange(ref _heavyOverviewCachedAtTimestamp, Stopwatch.GetTimestamp());
            return cached;
        }
        finally
        {
            _heavyOverviewCacheGate.Release();
        }
    }

    private async Task<IReadOnlyList<SessionActivityDay>> GetCachedActivityDaysAsync(
        int days,
        CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _cachedActivityDays);
        var cachedAt = Interlocked.Read(ref _activityCachedAtTimestamp);
        if (days == 90
            && cached is not null
            && cachedAt != 0
            && Stopwatch.GetElapsedTime(cachedAt) < TimeSpan.FromSeconds(30))
        {
            return cached;
        }

        if (days != 90)
        {
            return await _runtimeMetrics.MeasureAsync(
                "dashboard.query.activity_days",
                async () => await _repository.GetSessionActivityDaysAsync(
                    days,
                    cancellationToken));
        }

        await _activityCacheGate.WaitAsync(cancellationToken);
        try
        {
            cached = _cachedActivityDays;
            cachedAt = _activityCachedAtTimestamp;
            if (cached is not null
                && cachedAt != 0
                && Stopwatch.GetElapsedTime(cachedAt) < TimeSpan.FromSeconds(30))
            {
                return cached;
            }

            cached = await _runtimeMetrics.MeasureAsync(
                "dashboard.query.activity_days",
                async () => await _repository.GetSessionActivityDaysAsync(
                    days,
                    cancellationToken));
            Volatile.Write(ref _cachedActivityDays, cached);
            Interlocked.Exchange(ref _activityCachedAtTimestamp, Stopwatch.GetTimestamp());
            return cached;
        }
        finally
        {
            _activityCacheGate.Release();
        }
    }

    private async Task<ContentAnalyticsSnapshot> GetCachedContentAnalyticsAsync(
        int hours,
        int dimensionLimit,
        int sessionLimit,
        string? keywords,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        // This aggregate scans a large history. Keep one key-stable snapshot for
        // the active dashboard lifetime; idle release, settings/purge changes,
        // or a different request key are the explicit regeneration boundaries.
        // Reads and publication share the same gate so a multi-tab request can
        // never observe a snapshot paired with another request key.
        await _contentAnalyticsCacheGate.WaitAsync(cancellationToken);
        try
        {
            // Keyword searches are explicit user actions. Do not retain their
            // terms in the long-lived cache. They still share the gate and the
            // generation check so a purge cannot bless an older query result
            // with the newer post-purge generation.
            if (!string.IsNullOrWhiteSpace(keywords))
            {
                for (var attempt = 0; attempt < 2; attempt += 1)
                {
                    var generation = Interlocked.Read(
                        ref _contentAnalyticsInvalidationGeneration);
                    var snapshot = (await _contentAnalytics.GetSnapshotAsync(
                        hours,
                        dimensionLimit,
                        sessionLimit,
                        keywords,
                        cancellationToken)) with
                    {
                        AnalyticsGeneration = generation
                    };
                    if (generation == Interlocked.Read(
                            ref _contentAnalyticsInvalidationGeneration))
                    {
                        return snapshot;
                    }
                }

                throw new InvalidOperationException(
                    "Content analytics was invalidated repeatedly while building.");
            }

            for (var attempt = 0; attempt < 2; attempt += 1)
            {
                var generation = Interlocked.Read(
                    ref _contentAnalyticsInvalidationGeneration);
                var captureEnabled =
                    _settings.Current.CaptureMessageContent ? 1 : 0;
                var cached = _cachedContentAnalytics;
                var cachedAt = _contentAnalyticsCachedAtTimestamp;
                if (!forceRefresh
                    && cached is not null
                    && hours == _contentAnalyticsCachedHours
                    && dimensionLimit == _contentAnalyticsCachedDimensionLimit
                    && sessionLimit == _contentAnalyticsCachedSessionLimit
                    && captureEnabled == _contentAnalyticsCachedCaptureEnabled
                    && generation == _contentAnalyticsPublishedGeneration
                    && cachedAt != 0)
                {
                    return cached;
                }

                cached = (await _runtimeMetrics.MeasureAsync(
                    "dashboard.query.content_analytics",
                    async () => await _contentAnalytics.GetSnapshotAsync(
                        hours,
                        dimensionLimit,
                        sessionLimit,
                        keywords: null,
                        cancellationToken: cancellationToken))) with
                {
                    AnalyticsGeneration = generation
                };
                if (generation != Interlocked.Read(
                        ref _contentAnalyticsInvalidationGeneration))
                {
                    continue;
                }

                Volatile.Write(ref _cachedContentAnalytics, cached);
                Volatile.Write(ref _contentAnalyticsCachedHours, hours);
                Volatile.Write(
                    ref _contentAnalyticsCachedDimensionLimit,
                    dimensionLimit);
                Volatile.Write(
                    ref _contentAnalyticsCachedSessionLimit,
                    sessionLimit);
                Volatile.Write(
                    ref _contentAnalyticsCachedCaptureEnabled,
                    captureEnabled);
                Interlocked.Exchange(
                    ref _contentAnalyticsCachedAtTimestamp,
                    Stopwatch.GetTimestamp());
                Interlocked.Exchange(
                    ref _contentAnalyticsPublishedGeneration,
                    generation);
                return cached;
            }

            throw new InvalidOperationException(
                "Content analytics was invalidated repeatedly while building.");
        }
        finally
        {
            _contentAnalyticsCacheGate.Release();
        }
    }

    private async Task<UsageAnalyticsSnapshot> GetCachedUsageAnalyticsAsync(
        int hours,
        int limit,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        // The all-history attribution query is intentionally not time-expired
        // while a dashboard is active. Its generatedAt remains visible in the
        // UI; idle cache release or a range change starts a new generation.
        await _usageAnalyticsCacheGate.WaitAsync(cancellationToken);
        try
        {
            var cached = _cachedUsageAnalytics;
            var cachedAt = _usageAnalyticsCachedAtTimestamp;
            if (!forceRefresh
                && cached is not null
                && hours == _usageAnalyticsCachedHours
                && limit == _usageAnalyticsCachedLimit
                && cachedAt != 0)
            {
                return cached;
            }

            cached = await _runtimeMetrics.MeasureAsync(
                "dashboard.query.usage_analytics",
                async () => await _repository.GetUsageAnalyticsAsync(
                    hours,
                    limit,
                    cancellationToken));
            Volatile.Write(ref _cachedUsageAnalytics, cached);
            Volatile.Write(ref _usageAnalyticsCachedHours, hours);
            Volatile.Write(ref _usageAnalyticsCachedLimit, limit);
            Interlocked.Exchange(
                ref _usageAnalyticsCachedAtTimestamp,
                Stopwatch.GetTimestamp());
            return cached;
        }
        finally
        {
            _usageAnalyticsCacheGate.Release();
        }
    }

    private async Task<UsageCapacityEstimateSnapshot> GetCachedUsageCapacityAsync(
        CancellationToken cancellationToken)
    {
        var requested = _repository.ForecastInputRevision;
        var generation = Interlocked.Read(
            ref _usageCapacityInvalidationGeneration);
        var cached = Volatile.Read(ref _cachedUsageCapacity);
        var cachedAt = Interlocked.Read(ref _usageCapacityCachedAtTimestamp);
        if (cached is not null
            && cachedAt != 0
            && Interlocked.Read(ref _usageCapacityPublishedGeneration)
                == generation
            && Stopwatch.GetElapsedTime(cachedAt) < UsageCapacityCacheLifetime
            && FindForecast(requested)?.GeneratedAt == cached.GeneratedAt)
        {
            return cached;
        }

        await _usageCapacityCacheGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                generation = Interlocked.Read(
                    ref _usageCapacityInvalidationGeneration);
                cached = _cachedUsageCapacity;
                cachedAt = _usageCapacityCachedAtTimestamp;
                if (cached is not null
                    && cachedAt != 0
                    && Interlocked.Read(ref _usageCapacityPublishedGeneration)
                        == generation
                    && Stopwatch.GetElapsedTime(cachedAt)
                        < UsageCapacityCacheLifetime
                    && FindForecast(requested)?.GeneratedAt == cached.GeneratedAt)
                {
                    return cached;
                }

                cached = await _runtimeMetrics.MeasureAsync(
                    "dashboard.query.usage_capacity",
                    async () => TelemetryRepository.GetUsageCapacityEstimate(
                        await GetQuotaForecastAsync(cancellationToken)));
                if (TryPublishUsageCapacity(generation, cached))
                {
                    return cached;
                }
            }

            throw new InvalidOperationException(
                "Usage capacity changed during both build attempts.");
        }
        finally
        {
            _usageCapacityCacheGate.Release();
        }
    }

    private bool TryPublishUsageCapacity(
        long generation,
        UsageCapacityEstimateSnapshot snapshot)
    {
        if (Interlocked.Read(ref _usageCapacityInvalidationGeneration)
            != generation)
        {
            return false;
        }

        Volatile.Write(ref _cachedUsageCapacity, snapshot);
        Interlocked.Exchange(
            ref _usageCapacityCachedAtTimestamp,
            Stopwatch.GetTimestamp());
        Interlocked.Exchange(
            ref _usageCapacityPublishedGeneration,
            generation);
        return true;
    }

    private async Task<OfficialAccountActivitySnapshot>
        GetOfficialAccountActivityAsync(CancellationToken cancellationToken)
    {
        if (_officialAccountActivityLoader is null)
        {
            return new OfficialAccountActivitySnapshot(
                "unavailable",
                "runtime_unavailable",
                null,
                Array.Empty<OfficialAccountDailyUsageBucket>(),
                DateTimeOffset.UtcNow,
                null)
            {
                Provenance = ProvenanceGrade.StaleOrUnknown
            };
        }

        var cached = Volatile.Read(ref _cachedOfficialAccountActivity);
        var cachedAt = Interlocked.Read(ref _officialAccountActivityCachedAtTimestamp);
        if (cached is not null
            && cachedAt != 0
            && Stopwatch.GetElapsedTime(cachedAt)
                < OfficialAccountActivityCacheLifetime)
        {
            return cached;
        }

        await _officialAccountActivityCacheGate.WaitAsync(cancellationToken);
        try
        {
            cached = _cachedOfficialAccountActivity;
            cachedAt = _officialAccountActivityCachedAtTimestamp;
            if (cached is not null
                && cachedAt != 0
                && Stopwatch.GetElapsedTime(cachedAt)
                    < OfficialAccountActivityCacheLifetime)
            {
                return cached;
            }

            cached = await _runtimeMetrics.MeasureAsync(
                "account.activity.fetch",
                async () => await _officialAccountActivityLoader(cancellationToken));
            Volatile.Write(ref _cachedOfficialAccountActivity, cached);
            Interlocked.Exchange(
                ref _officialAccountActivityCachedAtTimestamp,
                Stopwatch.GetTimestamp());
            return cached;
        }
        finally
        {
            _officialAccountActivityCacheGate.Release();
        }
    }

    private async Task RunContentRetentionLoopAsync(
        TimeSpan initialDelay,
        CancellationToken cancellationToken)
    {
        // SQLite permits only one writer at a time. An elapsed-time guess cannot
        // prove that a large warm index has released its write phase, so wait for
        // the collector's explicit first-attempt boundary. The collector releases
        // this signal from finally, including cancellation and degraded failures.
        await _collector.WarmIndexCompletion.WaitAsync(cancellationToken);

        // Retention is background housekeeping, not startup-critical work.
        // Production gives the first dashboard and collector a real startup
        // grace period; focused fixtures keep the one-second default.
        await Task.Delay(initialDelay, cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            while (ActiveDashboardRequestCount > 0
                   || HasRecentFiniteDashboardActivity(TimeSpan.FromSeconds(30)))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }

            try
            {
                await RunContentRetentionSweepAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Volatile.Write(
                    ref _contentRetentionStatus,
                    new ContentRetentionRuntimeStatus(
                        "error",
                        DateTimeOffset.UtcNow,
                        0,
                        $"保留任务失败：{exception.GetType().Name}。"));
            }

            await Task.Delay(TimeSpan.FromHours(6), cancellationToken);
        }
    }

    private async Task RunContentRetentionSweepAsync(CancellationToken cancellationToken)
    {
        var retentionDays = _settings.Current.ContentRetentionDays;
        if (retentionDays <= 0)
        {
            Volatile.Write(
                ref _contentRetentionStatus,
                new ContentRetentionRuntimeStatus(
                    "disabled",
                    DateTimeOffset.UtcNow,
                    0,
                    "自动保留已关闭；未删除内容。"));
            return;
        }

        await using var maintenanceLease =
            _maintenanceCoordinator is null
                ? null
                : await _maintenanceCoordinator.AcquireAsync(
                    "content.retention",
                    cancellationToken);
        await _contentMaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            var deleted = await _repository.PurgeMessageContentAsync(
                DateTimeOffset.UtcNow.AddDays(-retentionDays),
                compactStorage: false,
                cancellationToken: cancellationToken);
            if (deleted > 0)
            {
                Interlocked.Exchange(ref _liveOverviewCachedAtTimestamp, 0);
                InvalidateContentAnalyticsCache();
                InvalidateSessionCatalogCache();
            }

            Volatile.Write(
                ref _contentRetentionStatus,
                new ContentRetentionRuntimeStatus(
                    "healthy",
                    DateTimeOffset.UtcNow,
                    deleted,
                    $"已应用 {retentionDays} 天保留策略并逻辑移除到期内容；"
                    + "安全清除与压缩仅在手动清除时执行。"));
        }
        finally
        {
            _contentMaintenanceGate.Release();
        }
    }

    private static readonly JsonSerializerOptions WindowJson = new(JsonSerializerDefaults.Web);

    private async Task StreamEventsAsync(
        HttpContext context,
        CancellationToken dashboardLifetimeCancellation)
    {
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            dashboardLifetimeCancellation);
        var cancellationToken = streamCancellation.Token;
        context.Response.Headers.CacheControl = "no-store, private";
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.Append("X-Accel-Buffering", "no");
        var telemetryEvents = Channel.CreateBounded<DateTimeOffset>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
        var sessionTitleEvents = Channel.CreateBounded<DateTimeOffset>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

        void HandleChanged(object? sender, EventArgs args)
        {
            telemetryEvents.Writer.TryWrite(DateTimeOffset.UtcNow);
        }

        void HandleSessionTitlesChanged(object? sender, EventArgs args)
        {
            sessionTitleEvents.Writer.TryWrite(DateTimeOffset.UtcNow);
        }

        // Use the existing authenticated stream. Old clients only receive their
        // original notifications. The channel carries no private account data.
        var windows = context.Request.Headers["X-TokenScope-QuickLook"] == "1" ? _overviewSnapshots : null;
        var windowWake = windows is null ? null : Channel.CreateBounded<bool>(1);
        void WakeWindows() => windowWake?.Writer.TryWrite(true);
        var figures = context.Request.Headers["X-TokenScope-Quota"] == "1" ? _overviewSnapshots : null;
        var figureWake = Channel.CreateBounded<bool>(1);
        void WakeFigures() => figureWake.Writer.TryWrite(true);
        if (figures is not null) figures.QuotaChanged += WakeFigures;
        if (windows is not null)
        {
            windows.CurrentWindowsChanged += WakeWindows;
            WakeWindows();
        }

        BeginDashboardActivity(isEventStream: true);
        _collector.DataChanged += HandleChanged;
        _sessionTitleMaintenance.TitlesChanged +=
            HandleSessionTitlesChanged;
        try
        {
            await context.Response.WriteAsync("retry: 2000\n\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var titleEventTask = sessionTitleEvents.Reader
                    .WaitToReadAsync(waitCancellation.Token)
                    .AsTask();
                var telemetryEventTask = telemetryEvents.Reader
                    .WaitToReadAsync(waitCancellation.Token)
                    .AsTask();
                var heartbeatTask = Task.Delay(TimeSpan.FromSeconds(20), waitCancellation.Token);
                var figureTask = figureWake.Reader.WaitToReadAsync(waitCancellation.Token).AsTask();
                if (windowWake is null)
                    await Task.WhenAny(titleEventTask, telemetryEventTask, heartbeatTask, figureTask);
                else
                    await Task.WhenAny(titleEventTask, telemetryEventTask, heartbeatTask, figureTask,
                        windowWake.Reader.WaitToReadAsync(waitCancellation.Token).AsTask());
                await waitCancellation.CancelAsync();
                DashboardStreamEvent? dashboardEvent = null;
                if (sessionTitleEvents.Reader.TryRead(out var titleObservedAt))
                {
                    dashboardEvent = new DashboardStreamEvent(
                        "session_titles",
                        titleObservedAt);
                }
                else if (telemetryEvents.Reader.TryRead(out var telemetryObservedAt))
                {
                    dashboardEvent = new DashboardStreamEvent(
                        "telemetry",
                        telemetryObservedAt);
                }

                if (dashboardEvent is not null)
                {
                    await context.Response.WriteAsync(
                        $"event: {dashboardEvent.Name}\n"
                        + $"data: {dashboardEvent.ObservedAt:O}\n\n",
                        cancellationToken);
                }
                // The same list as in a packet, for a page that need not wait for the next one.
                var figuresSent = figureWake.Reader.TryRead(out _);
                if (figuresSent)
                {
                    var fence = _snapshotRevisions.Capture();
                    var list = figures!.Quota.Peek(DateTimeOffset.UtcNow);
                    // An account changed meanwhile: the list would have the scope of the one and the figures of the other.
                    figuresSent = _snapshotRevisions.Capture().ScopeEpoch == fence.ScopeEpoch;
                    if (figuresSent)
                        await context.Response.WriteAsync("event: quota\ndata: " + JsonSerializer.Serialize(
                            new { fence.BootId, fence.ScopeEpoch, Quota = list }, WindowJson) + "\n\n", cancellationToken);
                    else WakeFigures();
                }
                if (windowWake?.Reader.TryRead(out _) == true && windows?.PeekWindowUpdate() is { } update)
                {
                    await context.Response.WriteAsync(
                        "event: quick_windows\ndata: " + JsonSerializer.Serialize(update, WindowJson) + "\n\n",
                        cancellationToken);
                }
                else if (dashboardEvent is null && !figuresSent)
                {
                    await context.Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                }

                await context.Response.Body.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            _collector.DataChanged -= HandleChanged;
            _sessionTitleMaintenance.TitlesChanged -=
                HandleSessionTitlesChanged;
            if (windows is not null) windows.CurrentWindowsChanged -= WakeWindows;
            if (figures is not null) figures.QuotaChanged -= WakeFigures;
            windowWake?.Writer.TryComplete();
            telemetryEvents.Writer.TryComplete();
            sessionTitleEvents.Writer.TryComplete();
            EndDashboardActivity(isEventStream: true);
        }
    }

    private sealed record DashboardStreamEvent(
        string Name,
        DateTimeOffset ObservedAt);

    private void BeginDashboardActivity(bool isEventStream, long hostGeneration = 0)
    {
        CancellationTokenSource? pendingRelease;
        lock (_dashboardActivityGate)
        {
            if (isEventStream)
            {
                _activeDashboardEventStreams++;
                // An SSE connection is only a notification channel. Keeping one
                // open must not pin every cached read model indefinitely while the
                // page is otherwise idle.
                return;
            }

            if (hostGeneration > _latestActivityHostGeneration)
            {
                _latestActivityHostGeneration = hostGeneration;
            }

            _activeDashboardRequests++;
            _dashboardActivityVersion++;
            _lastDashboardActivityTimestamp = Stopwatch.GetTimestamp();
            pendingRelease = _idleResourceReleaseCancellation;
            _idleResourceReleaseCancellation = null;
            _idleResourceReleaseTask = null;
            _idleResourceReleaseGeneration = 0;
        }

        CancelReleaseSafely(pendingRelease);
    }

    private void EndDashboardActivity(bool isEventStream, long hostGeneration = 0)
    {
        CancellationTokenSource? previousRelease;
        lock (_dashboardActivityGate)
        {
            if (isEventStream)
            {
                _activeDashboardEventStreams = Math.Max(
                    0,
                    _activeDashboardEventStreams - 1);
                return;
            }

            if (hostGeneration > _latestActivityHostGeneration)
            {
                _latestActivityHostGeneration = hostGeneration;
            }

            _activeDashboardRequests = Math.Max(
                0,
                _activeDashboardRequests - 1);
            _dashboardActivityVersion++;
            _lastDashboardActivityTimestamp = Stopwatch.GetTimestamp();
            previousRelease = _idleResourceReleaseCancellation;
            _idleResourceReleaseCancellation = null;
            _idleResourceReleaseTask = null;
            _idleResourceReleaseGeneration = 0;
            if (_activeDashboardRequests == 0)
            {
                var releaseCancellation = new CancellationTokenSource();
                var activityVersion = _dashboardActivityVersion;
                _idleResourceReleaseCancellation = releaseCancellation;
                _idleResourceReleaseTask = ReleaseIdleResourcesAfterDelayAsync(
                    activityVersion,
                    releaseCancellation);
                _idleResourceReleaseGeneration = _latestActivityHostGeneration;
            }
        }

        CancelReleaseSafely(previousRelease);
    }

    private async Task ReleaseIdleResourcesAfterDelayAsync(
        long activityVersion,
        CancellationTokenSource releaseCancellation)
    {
        try
        {
            var remainingDelay = _dashboardIdleResourceReleaseDelay;
            while (true)
            {
                await Task.Delay(remainingDelay, releaseCancellation.Token);
                lock (_dashboardActivityGate)
                {
                    if (releaseCancellation.IsCancellationRequested
                        || _activeDashboardRequests != 0
                        || activityVersion != _dashboardActivityVersion
                        || activityVersion == _lastReleasedDashboardActivityVersion)
                    {
                        return;
                    }

                    var elapsed =
                        Stopwatch.GetElapsedTime(_lastDashboardActivityTimestamp);
                    if (elapsed < _dashboardIdleResourceReleaseDelay)
                    {
                        remainingDelay =
                            _dashboardIdleResourceReleaseDelay - elapsed;
                        continue;
                    }

                    using var releaseMeasurement =
                        _runtimeMetrics.Measure("dashboard.idle.release");
                    ReleaseDashboardReadCaches();

                    _lastReleasedDashboardActivityVersion = activityVersion;
                    _idleDashboardResourceReleaseCount++;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (releaseCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_dashboardActivityGate)
            {
                if (ReferenceEquals(
                        _idleResourceReleaseCancellation,
                        releaseCancellation))
                {
                    _idleResourceReleaseCancellation = null;
                    _idleResourceReleaseTask = null;
                    _idleResourceReleaseGeneration = 0;
                }
            }

            releaseCancellation.Dispose();
        }
    }

    private (CancellationTokenSource? Cancellation, Task? Task) DetachIdleResourceRelease(
        long expectedGeneration)
    {
        if (expectedGeneration <= 0)
        {
            return (null, null);
        }

        lock (_dashboardActivityGate)
        {
            if (_idleResourceReleaseCancellation is null
                || _idleResourceReleaseGeneration != expectedGeneration)
            {
                return (null, null);
            }

            var releaseCancellation = _idleResourceReleaseCancellation;
            var releaseTask = _idleResourceReleaseTask;
            _idleResourceReleaseCancellation = null;
            _idleResourceReleaseTask = null;
            _idleResourceReleaseGeneration = 0;
            _dashboardActivityVersion++;
            _lastDashboardActivityTimestamp = Stopwatch.GetTimestamp();
            return (releaseCancellation, releaseTask);
        }
    }

    private static async Task CancelDetachedIdleResourceReleaseAsync(
        CancellationTokenSource? releaseCancellation,
        Task? releaseTask)
    {
        if (releaseCancellation is null)
        {
            return;
        }

        CancelReleaseSafely(releaseCancellation);
        if (releaseTask is not null)
        {
            try
            {
                await releaseTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private Task CancelIdleResourceReleaseAsync(long expectedGeneration)
    {
        var (releaseCancellation, releaseTask) = DetachIdleResourceRelease(expectedGeneration);
        return CancelDetachedIdleResourceReleaseAsync(releaseCancellation, releaseTask);
    }

    private void ReleaseDashboardReadCaches()
    {
        _dashboardSnapshots.Invalidate();
        Volatile.Write(ref _cachedLiveOverview, null);
        Volatile.Write(ref _cachedHeavyOverview, null);
        Volatile.Write(ref _cachedActivityDays, null);
        InvalidateUsageCapacityCache(keepDisplay: true);
        Volatile.Write(ref _cachedUsageAnalytics, null);
        ReleaseClaudeCodeCache();
        InvalidateContentAnalyticsCache();
        Volatile.Write(ref _cachedOfficialAccountActivity, null);
        InvalidateSessionCatalogCache();
        Interlocked.Exchange(ref _liveOverviewCachedAtTimestamp, 0);
        Interlocked.Exchange(ref _heavyOverviewCachedAtTimestamp, 0);
        Interlocked.Exchange(ref _activityCachedAtTimestamp, 0);
        Interlocked.Exchange(ref _liveOverviewPublishedGeneration, -1);
        Interlocked.Exchange(ref _usageAnalyticsCachedAtTimestamp, 0);
        Interlocked.Exchange(ref _officialAccountActivityCachedAtTimestamp, 0);
        Volatile.Write(ref _liveOverviewTitleMode, -1);
        Volatile.Write(ref _usageAnalyticsCachedHours, 0);
        Volatile.Write(ref _usageAnalyticsCachedLimit, 0);
    }

    private void InvalidateContentAnalyticsCache()
    {
        Interlocked.Increment(ref _contentAnalyticsInvalidationGeneration);
        Volatile.Write(ref _cachedContentAnalytics, null);
        Interlocked.Exchange(ref _contentAnalyticsCachedAtTimestamp, 0);
        Volatile.Write(ref _contentAnalyticsCachedHours, 0);
        Volatile.Write(ref _contentAnalyticsCachedDimensionLimit, 0);
        Volatile.Write(ref _contentAnalyticsCachedSessionLimit, 0);
        Volatile.Write(ref _contentAnalyticsCachedCaptureEnabled, -1);
        Interlocked.Exchange(ref _contentAnalyticsPublishedGeneration, -1);
    }

    private void InvalidateUsageCapacityCache(bool keepDisplay = false)
    {
        lock (_quotaPublication)
        {
            Interlocked.Increment(ref _usageCapacityInvalidationGeneration);
            if (!keepDisplay)
                Interlocked.Exchange(ref _releasedForecastRevision, -1);
            else if (_cachedQuotaV2 is { } dropped)
                Interlocked.Exchange(ref _releasedForecastRevision, dropped.InputRevision);
            Volatile.Write(ref _cachedQuotaV2, null);
            if (!keepDisplay) Volatile.Write(ref _lastDisplay, null);
        }
        Volatile.Write(ref _cachedUsageCapacity, null);
        Interlocked.Exchange(ref _usageCapacityCachedAtTimestamp, 0);
        Interlocked.Exchange(ref _usageCapacityPublishedGeneration, -1);
    }

    private static void CancelReleaseSafely(
        CancellationTokenSource? releaseCancellation)
    {
        if (releaseCancellation is null)
        {
            return;
        }

        try
        {
            releaseCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string? BoundKeywords(string? keywords)
    {
        if (string.IsNullOrWhiteSpace(keywords))
        {
            return null;
        }

        const int maximumKeywordPayloadLength =
            ContentAnalyticsService.MaximumKeywordCount
            * (ContentAnalyticsService.MaximumKeywordLength + 1);
        var trimmed = keywords.Trim();
        return trimmed.Length <= maximumKeywordPayloadLength
            ? trimmed
            : trimmed[..maximumKeywordPayloadLength];
    }

}

public sealed record MessageSearchRequest(string? Query, int? Limit);

public sealed record ContentAnalyticsRequest(
    int? Hours,
    int? Limit,
    int? SessionLimit,
    string? Keywords,
    bool? Refresh);

public sealed record ContentPurgeRequest(string? Confirmation)
{
    public const string RequiredConfirmation = "DELETE CONTENT";
}

public sealed record ContentReclaimRequest(string? Confirmation)
{
    public const string RequiredConfirmation = "RECLAIM STORAGE";
}

public sealed record ContentRetentionRuntimeStatus(
    string State,
    DateTimeOffset? LastRunAt,
    long LastDeletedMessages,
    string Message);
