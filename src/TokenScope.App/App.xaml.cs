using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using TokenScope.App.Desktop;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Harnesses.Collectors;
using TokenScope.Core.Hosting;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Parsing;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

namespace TokenScope.App;

public partial class App : System.Windows.Application
{
    private static readonly TimeSpan BrowserLaunchDebounceWindow =
        TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitBackgroundTaskTimeout =
        TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DirectExitIpcTimeout =
        TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BackgroundPreloadDelay =
        TimeSpan.FromSeconds(10);
    private const int StableDashboardPort = 48_271;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _logGate = new(1, 1);
    private readonly SemaphoreSlim _dashboardStartGate = new(1, 1);
    private readonly SemaphoreSlim _historyBackfillSchedulingGate = new(1, 1);
    private readonly object _browserLaunchGate = new();
    private readonly string _browserInstanceId = Guid.NewGuid().ToString("N");
    private readonly RuntimeOperationMetrics _runtimeMetrics = new();
    private BackgroundMaintenanceCoordinator? _maintenanceCoordinator;
    private DatabaseProcessLease? _databaseProcessLease;
    private Mutex? _singleInstanceMutex;
    private SingleInstanceIpc? _singleInstanceIpc;
    private TelemetryRepository? _repository;
    private SettingsStore? _settings;
    private CodexProcessMonitor _processMonitor = new();
    private FixtureSources? _fixtureSources;
    private CodexCollector? _collector;
    private CodexQuotaCollector? _quotaCollector;
    private CodexHistoryBackfill? _historyBackfill;
    private CodexQuotaHistoryBackfill? _quotaHistoryBackfill;
    private CodexOtelRuntime? _otelRuntime;
    private SessionTitleMaintenanceService? _sessionTitleMaintenance;
    private LocalDashboardHost? _dashboardHost;
    private DashboardWindow? _mainWindow;
    private NativeCompactWindow? _compactWindow;
    private NativeOverlayWindow? _overlayWindow;
    private NativeTelemetrySampler? _nativeSampler;
    private TrayIconController? _tray;
    private Task? _collectorStartTask;
    private Task? _quotaCollectorTask;
    private Task? _historyBackfillTask;
    private CodexResponseLedgerService? _codexResponseLedger;
    private Task? _codexResponseLedgerTask;
    private ClaudeCodeCollector? _claudeCodeCollector;
    private Task? _claudeCodeCollectorTask;
    private HarnessDiscoveryService? _harnessDiscovery;
    private Task? _harnessDiscoveryTask;
    private HistoryBackfillSchedulerStatus? _historyBackfillSchedulerStatus;
    private RuntimeJournal? _runtimeJournal;
    private Task? _runtimeJournalTask;
    private bool _isExiting;
    private bool _ownsSingleInstanceMutex;
    private string? _appDataPath;
    private string? _logPath;
    private string? _smokeResultPath;
    private bool _smokeTest;
    private string? _startView;
    private bool _browserLaunchInProgress;
    private long _lastSuccessfulBrowserLaunchTimestamp;
    private bool _desktopReady;
    private bool _pendingDashboardHostStart;
    private SingleInstanceCommand? _pendingActivationCommand;

    public bool IsExiting => _isExiting;

    public string DataDirectory => _appDataPath
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TokenScope");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var launchOptions = AppLaunchOptions.Parse(e.Args);
            if (launchOptions.FixtureRoot is { } fixtureRoot)
            {
                _fixtureSources = FixtureSources.Open(fixtureRoot);
                _processMonitor = new CodexProcessMonitor(sampleHostProcesses: false);
            }
            FixtureSources.ValidateDataDirectory(launchOptions.DataDirectory, _fixtureSources);
            _maintenanceCoordinator ??=
                new BackgroundMaintenanceCoordinator(_runtimeMetrics);
            var smokeTest = launchOptions.SmokeTest;
            _smokeTest = smokeTest;
            _startView = launchOptions.StartView;
            var dataDirectoryOverride = launchOptions.DataDirectory;
            var sessionsRootOverride = launchOptions.SessionsRoot;
            var isolatedInstanceSuffix = launchOptions.IsolatedInstance
                ? CreateIsolatedInstanceSuffix(dataDirectoryOverride!)
                : null;
            var instanceSuffix = smokeTest
                ? "Smoke"
                : isolatedInstanceSuffix is null
                    ? "Production"
                    : $"Isolated.{isolatedInstanceSuffix}";
            var mutexName = smokeTest
                ? @"Local\TokenScope.Desktop.Smoke"
                : isolatedInstanceSuffix is null
                    ? @"Local\TokenScope.Desktop"
                    : $@"Local\TokenScope.Desktop.Isolated.{isolatedInstanceSuffix}";
            var pipeName =
                $"TokenScope.Desktop.{instanceSuffix}.Session"
                + Process.GetCurrentProcess().SessionId;
            NativeStrings.LoadPreference(dataDirectoryOverride ?? DataDirectory);
            _singleInstanceMutex = new Mutex(
                initiallyOwned: true,
                mutexName,
                out var createdNew);
            _ownsSingleInstanceMutex = createdNew;
            if (!createdNew)
            {
                var delivered = await SingleInstanceIpc.TrySendAsync(
                    pipeName,
                    launchOptions.ActivationCommand,
                    TimeSpan.FromSeconds(3));
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                if (!delivered && launchOptions.ActivationCommand
                    is not SingleInstanceCommand.StartupNoop)
                {
                    System.Windows.MessageBox.Show(
                        NativeStrings.T("TokenScope 已在运行，但暂时无法激活现有窗口。请使用系统托盘打开。"),
                        "TokenScope",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }

                Shutdown();
                return;
            }

            _singleInstanceIpc = new SingleInstanceIpc(
                pipeName,
                command => Dispatcher.BeginInvoke(
                    new Action(() => DispatchSingleInstanceCommand(command))));
            _singleInstanceIpc.Start();

            var appData = dataDirectoryOverride ?? DataDirectory;
            var databasePath = Path.Combine(appData, "tokenscope.db");
            var newInstallation = !File.Exists(databasePath);
            _databaseProcessLease = DatabaseProcessLease.AcquireWriter(databasePath, _fixtureSources);
            _fixtureSources?.WriteStatus(appData);
            _appDataPath = appData;
            if (newInstallation && !smokeTest && _fixtureSources is null) NativeStrings.BeginNewInstallation(appData);
            _logPath = Path.Combine(appData, "runtime.log");
            if (smokeTest)
            {
                _smokeResultPath = Path.Combine(appData, "smoke-result.json");
                await WriteSmokeResultAsync("running", null);
            }

            var settingsPath = Path.Combine(appData, "settings.json");
            var pendingRepair =
                await TelemetryRepository.ApplyPendingDatabaseRepairAsync(
                    databasePath,
                    _lifetime.Token,
                    _fixtureSources);
            if (pendingRepair.State is not "none" and not "applied")
            {
                await LogAsync(
                    $"Pending database repair state: {pendingRepair.State}.",
                    new InvalidOperationException(pendingRepair.Message));
            }
            if (pendingRepair.UnsafeToContinue)
            {
                throw new InvalidOperationException(
                    "The pending database repair could not prove rollback of the "
                    + "live database. TokenScope stopped before opening the canonical "
                    + "path; restore from the retained backup or rollback artifact.");
            }
            var codexHome = _fixtureSources?.CodexHome ?? CodexPathResolver.GetHomeDirectory();
            var sessionsRoot = _fixtureSources?.CodexSessionsRoot
                               ?? sessionsRootOverride
                               ?? CodexPathResolver.GetSessionsRoot();
            var archivedSessionsRoot = _fixtureSources?.CodexArchiveRoot
                ?? (sessionsRootOverride is null ? CodexPathResolver.GetArchiveRoot() : null);
            var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            _settings = new SettingsStore(settingsPath);
            if (!ProcessCpuLimit.TryApply(_settings.Current.MaxCpuLogicalProcessors, out var cpuLimitError))
            {
                Debug.WriteLine("CPU limit was not applied: " + cpuLimitError);
            }

            _repository = new TelemetryRepository(
                databasePath,
                maintenanceCoordinator: _maintenanceCoordinator);
            // Service runs and quota poll attempts live in their own small
            // journal (not the token/quota ledgers) so every gap in the
            // official timeline can later be explained.
            var serviceStartedAt = DateTimeOffset.UtcNow;
            _runtimeJournal = new RuntimeJournal(
                Path.Combine(appData, "runtime-journal.db"));
            var launchContext = _fixtureSources is not null ? "fixture"
                : smokeTest ? "smoke"
                : launchOptions.IsolatedInstance ? "isolated" : "default";
            var claudeDatabasePath = Path.Combine(appData, "claude-code.db");

            // Initialize the three independent SQLite stores concurrently off the UI thread
            // after ApplyPendingDatabaseRepairAsync has already passed.
            var repositoryInitTask = Task.Run(
                () => _repository.InitializeAsync(
                    _lifetime.Token,
                    runAccountingQualityDiagnostic: false),
                _lifetime.Token);
            var runtimeJournalInitTask = Task.Run(
                () => StartRuntimeJournalRunAsync(_runtimeJournal, launchContext, _lifetime.Token),
                _lifetime.Token);
            var claudeStoreInitTask = Task.Run(
                () => InitializeClaudeCodeStoreAsync(claudeDatabasePath, _lifetime.Token),
                _lifetime.Token);
            await Task.WhenAll(repositoryInitTask, runtimeJournalInitTask, claudeStoreInitTask);
            var claudeCodeStore = await claudeStoreInitTask;

            // Warm OS page cache strictly in the background at low priority without gating
            // TelemetryRepository.StartupReadAhead, so first-screen indexed queries never stall.
            if (_fixtureSources is null && !smokeTest)
                _ = StartBackgroundDashboardPreload(databasePath, _runtimeMetrics, _lifetime.Token);
            CodexOtelConfigurationInspector? otelConfigurationInspector = null;
            if (_fixtureSources is null)
            {
                _otelRuntime = new CodexOtelRuntime(
                    _repository,
                    appData,
                    _settings.Current.CodexOtelEnabled,
                    _settings.Current.CodexOtelPort);
                // Off the UI thread for the reason given in EnsureDashboardStartedAsync.
                await Task.Run(() => _otelRuntime.StartAsync(
                    _lifetime.Token,
                    loadHistoricalSummary: false));
                otelConfigurationInspector = new CodexOtelConfigurationInspector(codexHome);
            }
            _sessionTitleMaintenance =
                new SessionTitleMaintenanceService(
                    _repository,
                    new CodexSessionTitleIndex(
                        _repository,
                        _fixtureSources?.CodexSessionIndex ?? CodexSessionTitleIndex.GetDefaultIndexPath(),
                        openRead: _fixtureSources is { } titleFixture ? titleFixture.OpenSource : null),
                    maintenanceCoordinator: _maintenanceCoordinator);

            var parser = new CodexEventParser();
            var ingestor = new TelemetryIngestor(parser, _repository, _fixtureSources);
            var sourcePathStatuses = new SourcePathStatusRegistry();
            var coldIndexNotBefore = Stopwatch.GetTimestamp();
            _historyBackfill = new CodexHistoryBackfill(
                parser,
                _repository,
                sourcePathStatuses,
                fixture: _fixtureSources);
            _historyBackfill.EnableIncrementalActiveVerification();
            _quotaHistoryBackfill = new CodexQuotaHistoryBackfill(
                parser, _repository, sourcePathStatuses, fixture: _fixtureSources);
            _collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    Fixture = _fixtureSources,
                    CaptureMessageContent = _settings.Current.CaptureMessageContent,
                    CaptureColdMessageContent = _settings.Current.CaptureMessageContent,
                    WarmSessionLimit = _settings.Current.WarmSessionLimit,
                    RuntimeMetrics = _runtimeMetrics,
                    MaintenanceCoordinator = _maintenanceCoordinator,
                    DeferSourceLifecycleUntilColdIndex = true,
                    ChangeDebounceMilliseconds = 1000,
                    MaximumChangeDebounceMilliseconds = 5000,
                    LiveTailDiagnosticIntervalMilliseconds = 30_000,
                    // Contract codex-rate-limit-observations v0.2: every official
                    // rate-limit reading (all limit ids, exact credits), live
                    // .jsonl and archived .jsonl.zst, written append-only.
                    EnableRateLimitObservations = true,
                    RateLimitObservationRoots = archivedSessionsRoot is null
                        ? new[] { sessionsRoot }
                        : new[] { sessionsRoot, archivedSessionsRoot },
                    CanRunColdIndex = () =>
                        Stopwatch.GetElapsedTime(coldIndexNotBefore)
                            >= TimeSpan.FromMinutes(2)
                        && WindowsIdleDetector.IsIdle(TimeSpan.FromMinutes(2))
                        && _processMonitor.Sample().TotalCpuPercent < 2
                        && (_dashboardHost is null
                            || !_dashboardHost.HasRecentFiniteDashboardActivity(
                                TimeSpan.FromSeconds(30)))
                },
                ingestor,
                _repository,
                sourcePathStatuses);
            Func<CancellationToken, Task<OfficialAccountActivitySnapshot>>?
                officialAccountActivityLoader = null;
            if (!smokeTest && _fixtureSources is null)
            {
                var cli = new CodexCliExecutableResolver(
                    new CodexCliResolverOptions { ReuseVerifiedAppServerVersion = true });
                var quotaClient = new CodexAppServerQuotaClient(cli);
                _quotaCollector = new CodexQuotaCollector(
                    _repository,
                    quotaClient.FetchAsync,
                    isCodexActive: () => _processMonitor.Sample().Processes.Count > 0,
                    notifyDataChanged: _collector.NotifyExternalDataChanged,
                    runtimeMetrics: _runtimeMetrics,
                    isQuotaDemanded: () =>
                        (_dashboardHost?.ActiveDashboardEventStreamCount ?? 0) > 0
                         || (_dashboardHost?.ActiveDashboardRequestCount ?? 0) > 0,
                    recordAttempt: _runtimeJournal.RecordQuotaAttemptAsync);
                var accountUsageClient = new CodexAppServerAccountUsageClient(cli);
                officialAccountActivityLoader = accountUsageClient.FetchAsync;
            }

            _dashboardHost = new LocalDashboardHost(
                _repository,
                _collector,
                _settings,
                _processMonitor,
                webRoot,
                _otelRuntime,
                otelConfigurationInspector,
                sessionTitleIndex: null,
                sessionTitleMaintenance: _sessionTitleMaintenance,
                runHistoryBackfillNow: token =>
                    RunHistoryBackfillNowAsync(
                        sessionsRoot,
                        archivedSessionsRoot,
                        token),
                dashboardIdleResourceReleaseDelay: null,
                // Reusing the installed app's origin would also reuse its browser cache.
                preferredPort: smokeTest || launchOptions.IsolatedInstance ? null : StableDashboardPort,
                runtimeMetrics: _runtimeMetrics,
                maintenanceCoordinator: _maintenanceCoordinator,
                officialAccountActivityLoader: officialAccountActivityLoader,
                dashboardSnapshots: null,
                getHistoryBackfillSchedulerStatus:
                    GetHistoryBackfillSchedulerStatus)
            {
                DefaultPageLanguage = static () => NativeStrings.Preference
            };
            // The program that is used every day runs as an isolated instance. Its pages go on where those of its
            // last run ended.
            if (!smokeTest && launchOptions.IsolatedInstance)
                _dashboardHost.ContinueAddress(Environment.GetEnvironmentVariable("TOKENSCOPE_ENDPOINT_FILE"));
            if (_fixtureSources is { } fixture)
                _dashboardHost.AttachFixtureSources(fixture);
            _dashboardHost.AttachReliability(
                _runtimeJournal,
                appData,
                serviceStartedAt,
                () => _claudeCodeCollector?.ProjectRoots ?? Array.Empty<string>(),
                sessionsRoot,
                archivedSessionsRoot);
            // The tray menu's orderly exit, also reachable by an authenticated local caller.
            _dashboardHost.AttachExitRequest(
                () => Dispatcher.BeginInvoke(new Action(() => _ = ExitApplicationAsync())));
            _dashboardHost.AttachHistorySourceInventory(
                () => _historyBackfill?.SourceInventory);
            var codexSpeed = new CodexSpeedMonitor(
                sessionsRoot,
                archivedSessionsRoot,
                Path.Combine(appData, "codex-speed-index.json"), fixture: _fixtureSources)
            {
                ColdFileTiering = true,
                Metrics = _runtimeMetrics,
                ScanFailed = exception => _ = LogAsync("Speed scan failed; retrying every 30 seconds", exception)
            };
            _dashboardHost.AttachCodexSpeed(codexSpeed);
            // Per-response ledger (token_usage_record, one row per API
            // response). Live tail and backfill share one reader; it wakes on
            // collector changes and sweeps periodically.
            _codexResponseLedger = new CodexResponseLedgerService(
                _repository,
                new[] { sessionsRoot, archivedSessionsRoot },
                notifyDataChanged: _collector.NotifyExternalDataChanged, fixture: _fixtureSources)
            {
                ColdFileTiering = true,
                Metrics = _runtimeMetrics
            };
            _collector.DataChanged += (_, _) => _codexResponseLedger?.NotifySourcesChanged();
            _dashboardHost.AttachCodexResponseLedger(_codexResponseLedger);
            var currentSettings = _settings.Current;
            var discoverHarnesses = _fixtureSources is null && !smokeTest && currentSettings.HarnessDiscoveryEnabled;
            var wslResolver = discoverHarnesses && currentSettings.WslLocalDiscoveryEnabled
                ? new WslLocalHomeResolver()
                : null;
            // Claude Code usage is kept in its own database so the Codex
            // ledger, its migrations and its repair tooling stay untouched.
            // A Claude-side failure must never stop Codex monitoring.
            if (claudeCodeStore is not null)
            {
                try
                {
                    // Roots are the union of ~/.claude, every T3 Code Claude
                    // instance directory and the configured ones; an inherited
                    // CLAUDE_CONFIG_DIR only adds a root.
                    var settingsStore = _settings;
                    _claudeCodeCollector = new ClaudeCodeCollector(
                        claudeCodeStore,
                        new ClaudeCodeCollectorOptions
                        {
                            Fixture = _fixtureSources,
                            Discover = () => ClaudeProjectRootDiscovery.Discover(
                                _fixtureSources?.ClaudeDiscoveryOptions()
                                ?? ClaudeRootDiscoveryOptions.FromEnvironment(
                                    settingsStore.Current.ClaudeConfigDirectories, wslResolver)),
                            Attribution = () => new ClaudeAttributionOptions(
                                settingsStore.Current.ClaudeInstanceDirectoryAttribution)
                        })
                    {
                        ColdFileTiering = true
                    };
                    _dashboardHost.AttachClaudeCode(claudeCodeStore, _claudeCodeCollector);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _claudeCodeCollector = null;
                    await LogAsync("Claude Code monitoring unavailable", exception);
                }
            }
            if (discoverHarnesses)
            {
                var harnessStore = new HarnessUsageStore(_repository.DatabasePath);
                IHarnessCollector[] harnessCollectors =
                [
                    new OpenCodeStandaloneCollector(),
                    new GeminiCliCollector(),
                    new ClineRooCollector(HarnessIds.Cline),
                    new ClineRooCollector(HarnessIds.RooCode),
                    new CursorUsageCollector(),
                    new AiderHistoryCollector(),
                    new ContinueCollector(),
                    new GooseCollector(),
                    new ProbeOnlyHarnessCollector(HarnessIds.Windsurf, "Windsurf",
                        HarnessSourceTier.WrapperHarnessTurn, supportsWsl: false),
                    new ProbeOnlyHarnessCollector(HarnessIds.CopilotCli, "Copilot CLI",
                        HarnessSourceTier.WrapperHarnessTurn, supportsWsl: true)
                ];
                var discoveryOptions = new HarnessDiscoveryOptions
                {
                    Enabled = true,
                    WslDiscoveryEnabled = currentSettings.WslLocalDiscoveryEnabled,
                    InitialDelay = TimeSpan.FromSeconds(3),
                    UserProfileDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    LocalAppDataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    RoamingAppDataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    KnownProjectRoots = currentSettings.AiderProjectRoots,
                    DisabledHarnesses = currentSettings.DisabledHarnesses.ToHashSet(StringComparer.Ordinal)
                };
                _harnessDiscovery = new HarnessDiscoveryService(
                    harnessStore, harnessCollectors, discoveryOptions, wslResolver);
                // Attach the same store/discovery pair atomically before the HTTP host can accept any request.
                _dashboardHost.AttachHarnessServices(harnessStore, _harnessDiscovery);
            }
            if (launchOptions.StartDashboardHost)
            {
                await EnsureDashboardStartedAsync();
            }

            _nativeSampler = new NativeTelemetrySampler(
                _dashboardHost.DashboardSnapshots,
                _processMonitor,
                _dashboardHost.PeekQuickLook,
                _repository.GetSessionActivityAsync);
            _tray = new TrayIconController(this, _nativeSampler, _settings);
            _collectorStartTask = Task.Run(
                RunCollectorAsync,
                _lifetime.Token);
            var speedCancellation = _lifetime.Token;
            _ = Task.Run(() => RunCodexSpeedAsync(codexSpeed, speedCancellation), speedCancellation);
            _quotaCollectorTask = Task.Run(
                RunQuotaCollectorAsync,
                _lifetime.Token);
            _historyBackfillTask = Task.Run(
                () => RunHistoryBackfillLoopAsync(
                    sessionsRoot,
                    archivedSessionsRoot),
                _lifetime.Token);
            var responseLedger = _codexResponseLedger;
            var responseLedgerCancellation = _lifetime.Token;
            _codexResponseLedgerTask = Task.Run(
                () => responseLedger.RunAsync(responseLedgerCancellation),
                responseLedgerCancellation);
            _claudeCodeCollectorTask = Task.Run(
                RunClaudeCodeCollectorAsync,
                _lifetime.Token);
            if (_harnessDiscovery is not null)
            {
                _harnessDiscoveryTask = Task.Run(RunHarnessDiscoveryAsync, _lifetime.Token);
            }
            _runtimeJournalTask = Task.Run(
                () => RunRuntimeJournalAsync(_lifetime.Token),
                _lifetime.Token);
            if (!smokeTest)
            {
                var plannerCancellation = _lifetime.Token;
                _ = Task.Run(
                    () => RunPlannerStatisticsAsync(plannerCancellation),
                    plannerCancellation);
            }
            var retentionHost = _dashboardHost;
            await Task.Run(() => retentionHost.StartContentRetentionMaintenance(
                TimeSpan.FromMinutes(2)));

            _desktopReady = true;
            var pendingDashboardHostStart = _pendingDashboardHostStart;
            _pendingDashboardHostStart = false;
            var pendingActivation = _pendingActivationCommand;
            _pendingActivationCommand = null;
            if (!smokeTest)
            {
                if (pendingDashboardHostStart)
                {
                    DispatchSingleInstanceCommand(
                        SingleInstanceCommand.StartupNoop);
                }

                // A later launch that asked during startup is newer than this
                // launch's own request and takes its place.
                var activation = pendingActivation
                                 ?? launchOptions.InitialCommand(
                                     _settings.Current.StartMinimized);
                if (activation is not null)
                {
                    DispatchSingleInstanceCommand(activation.Value);
                }
            }
            else if (_startView is null)
            {
                _mainWindow = CreateMainWindow();
                MainWindow = _mainWindow;
                _mainWindow.Show();
                _ = RunSmokeTestAsync();
            }
            else
            {
                ShowRequestedNativeView(_startView!);
                _ = RunNativeSmokeTestAsync(_startView!);
            }
        }
        catch (Exception exception) when (_appDataPath is null
            && e.Args.Contains("--fixture-root", StringComparer.OrdinalIgnoreCase)
            && exception is ArgumentException or IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine("TokenScope 夹具模式启动失败：" + exception.Message);
            Shutdown(2);
        }
        catch (Exception exception)
        {
            await LogAsync("Startup failed", exception);
            System.Windows.MessageBox.Show(
                NativeStrings.T("TokenScope 启动失败：\n") + exception.Message,
                "TokenScope",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            await ExitApplicationAsync(1);
        }
    }

    public void ShowMainWindow()
    {
        if (_dashboardHost is null || _settings is null)
        {
            return;
        }

        if (!_smokeTest || _startView is not null)
        {
            OpenInBrowser();
            return;
        }

        _mainWindow ??= CreateMainWindow();
        MainWindow = _mainWindow;
        _mainWindow.ShowAndActivate();
    }

    public void ShowCompactWindow()
    {
        if (_dashboardHost is null || _settings is null || _nativeSampler is null)
        {
            return;
        }

        // Direct --start-view compact launches can precede the first browser.
        // Start the existing producer silently, with no browser navigation.
        if (!_smokeTest && _dashboardHost.BaseUri is null)
            _ = EnsureDashboardStartedFromStartupActivationAsync();

        if (_compactWindow is null)
        {
            _compactWindow = new NativeCompactWindow(
                _nativeSampler,
                _settings,
                OpenInBrowser);
            _compactWindow.DetailsRequested += StartSessionTitleMaintenanceForVisibleSurface;
            _compactWindow.Closed += OnCompactWindowClosed;
            if (_smokeTest)
            {
                ConfigureHiddenSmokeWindow(_compactWindow);
            }
        }

        _compactWindow.ShowAndActivate();
    }

    public void ToggleOverlay() => ToggleOverlay(balances: false);

    public void ToggleOverlay(bool balances)
    {
        if (_dashboardHost is null || _settings is null || _nativeSampler is null)
        {
            return;
        }

        if (_overlayWindow?.ShowsBalances != balances) _overlayWindow?.Close();
        if (!balances) StartSessionTitleMaintenanceForVisibleSurface();
        else if (!_smokeTest && _dashboardHost.BaseUri is null)
            _ = EnsureDashboardStartedFromStartupActivationAsync();

        if (_overlayWindow is null)
        {
            _overlayWindow = new NativeOverlayWindow(
                _nativeSampler,
                _settings,
                OpenInBrowser, balances);
            _overlayWindow.Closed += OnOverlayWindowClosed;
            if (_smokeTest)
            {
                ConfigureHiddenSmokeWindow(_overlayWindow);
            }
        }

        if (_overlayWindow.IsVisible)
        {
            _overlayWindow.Close();
        }
        else
        {
            _overlayWindow.ShowWithoutActivation();
        }
    }

    public void ShowOverlayWindow()
    {
        if (_dashboardHost is null || _settings is null || _nativeSampler is null)
        {
            return;
        }

        if (_overlayWindow?.ShowsBalances == true) _overlayWindow.Close();
        StartSessionTitleMaintenanceForVisibleSurface();

        if (_overlayWindow is null)
        {
            _overlayWindow = new NativeOverlayWindow(
                _nativeSampler,
                _settings,
                OpenInBrowser);
            _overlayWindow.Closed += OnOverlayWindowClosed;
            if (_smokeTest)
            {
                ConfigureHiddenSmokeWindow(_overlayWindow);
            }
        }

        _overlayWindow.ShowWithoutActivation();
    }

    private void StartSessionTitleMaintenanceForVisibleSurface()
    {
        _ = EnsureSessionTitleMaintenanceStartedAsync(refreshNow: false);
    }

    private async Task EnsureSessionTitleMaintenanceStartedAsync(bool refreshNow)
    {
        var maintenance = _sessionTitleMaintenance;
        if (maintenance is null || _lifetime.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (refreshNow)
            {
                await Task.Run(() => maintenance.RefreshNowAsync(_lifetime.Token));
            }

            await maintenance.StartAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await LogAsync("Session-title activation failed", exception);
        }
    }

    public void OpenInBrowser()
    {
        _ = OpenInBrowserSafelyAsync();
    }

    private void DispatchSingleInstanceCommand(SingleInstanceCommand command)
    {
        if (_isExiting)
        {
            return;
        }

        if (!_desktopReady)
        {
            if (command is SingleInstanceCommand.StartupNoop)
            {
                _pendingDashboardHostStart = true;
            }
            else
            {
                _pendingActivationCommand = command;
            }

            return;
        }

        switch (command)
        {
            case SingleInstanceCommand.StartupNoop:
                _ = EnsureDashboardStartedFromStartupActivationAsync();
                return;
            case SingleInstanceCommand.ShowCompact:
                ShowCompactWindow();
                return;
            case SingleInstanceCommand.ShowOverlay:
                ShowOverlayWindow();
                return;
            case SingleInstanceCommand.OpenDashboard:
                ShowMainWindow();
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }
    }

    public async Task ExitApplicationAsync(int exitCode = 0)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        var cleanupFailed = false;
        try
        {
            try
            {
                _tray?.Dispose();
            }
            catch (Exception exception)
            {
                cleanupFailed = true;
                await LogCleanupFailureSafelyAsync("Tray cleanup failed", exception);
            }
            finally
            {
                _tray = null;
            }

            cleanupFailed |= !(await RunCleanupStepAsync(
                "Runtime journal stop failed",
                async () =>
                {
                    if (_runtimeJournal is not null)
                    {
                        await _runtimeJournal.StopRunAsync(
                            exitCode == 0 ? "exit" : "exit_" + exitCode);
                    }
                },
                ExitBackgroundTaskTimeout));

            cleanupFailed |= !(await RunCleanupStepAsync(
                "Single-instance IPC cleanup failed",
                async () =>
                {
                    if (_singleInstanceIpc is not null)
                    {
                        await _singleInstanceIpc.DisposeAsync();
                    }
                },
                ExitBackgroundTaskTimeout));
            _singleInstanceIpc = null;

            try
            {
                _lifetime.Cancel();
            }
            catch (Exception exception)
            {
                cleanupFailed = true;
                await LogCleanupFailureSafelyAsync("Lifetime cancellation failed", exception);
            }

            // Release WebView/SSE clients before stopping Kestrel. Otherwise the
            // dashboard host can spend its whole shutdown window draining a
            // connection owned by a window that is only closed afterwards.
            foreach (var window in Windows.Cast<Window>().ToArray())
            {
                try
                {
                    window.Close();
                }
                catch (Exception exception)
                {
                    cleanupFailed = true;
                    await LogCleanupFailureSafelyAsync("Window cleanup failed", exception);
                }
            }

            cleanupFailed |= !(await RunCleanupStepAsync(
                "History backfill scheduler cleanup failed",
                async () =>
                {
                    if (_historyBackfillTask is not null)
                    {
                        await _historyBackfillTask;
                    }
                },
                ExitBackgroundTaskTimeout));

            cleanupFailed |= !(await RunCleanupStepAsync(
                "Response ledger cleanup failed",
                async () =>
                {
                    if (_codexResponseLedgerTask is not null)
                    {
                        await _codexResponseLedgerTask;
                    }
                },
                ExitBackgroundTaskTimeout));

            cleanupFailed |= !(await RunCleanupStepAsync(
                "Quota collector cleanup failed",
                async () =>
                {
                    if (_quotaCollectorTask is not null)
                    {
                        await _quotaCollectorTask;
                    }
                }));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Claude Code collector cleanup failed",
                async () =>
                {
                    if (_claudeCodeCollectorTask is not null)
                    {
                        await _claudeCodeCollectorTask;
                    }

                    if (_claudeCodeCollector is not null)
                    {
                        await _claudeCodeCollector.DisposeAsync();
                        _claudeCodeCollector = null;
                    }
                },
                ExitBackgroundTaskTimeout));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Collector stop failed",
                async () =>
                {
                    if (_collector is not null)
                    {
                        await _collector.StopAsync();
                    }
                }));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Collector task cleanup failed",
                async () =>
                {
                    if (_collectorStartTask is not null)
                    {
                        await _collectorStartTask;
                    }
                }));
            // Stop the local HTTP host before disposing harness discovery so no in-flight
            // POST /api/v1/harnesses/rescan can race with collector disposal during shutdown.
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Dashboard host cleanup failed",
                async () =>
                {
                    using var stopCancellation =
                        new CancellationTokenSource(TimeSpan.FromSeconds(7));
                    await _dashboardStartGate.WaitAsync(stopCancellation.Token);
                    try
                    {
                        if (_dashboardHost is not null)
                        {
                            await _dashboardHost.StopAsync(stopCancellation.Token);
                        }
                    }
                    finally
                    {
                        _dashboardStartGate.Release();
                    }
                }));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Harness discovery cleanup failed",
                StopHarnessDiscoveryAsync,
                ExitBackgroundTaskTimeout));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Dashboard snapshot cleanup failed",
                async () =>
                {
                    if (_dashboardHost is not null)
                    {
                        await _dashboardHost.DashboardSnapshots.StopAsync();
                    }
                }));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Derived read-model refresh cleanup failed",
                async () =>
                {
                    if (_repository is not null)
                    {
                        await _repository.StopDerivedReadModelRefreshAsync();
                    }
                },
                ExitBackgroundTaskTimeout));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "Session-title maintenance cleanup failed",
                async () =>
                {
                    if (_sessionTitleMaintenance is not null)
                    {
                        await _sessionTitleMaintenance.DisposeAsync();
                        _sessionTitleMaintenance = null;
                    }
                }));
            cleanupFailed |= !(await RunCleanupStepAsync(
                "OpenTelemetry receiver cleanup failed",
                async () =>
                {
                    if (_otelRuntime is not null)
                    {
                        await _otelRuntime.DisposeAsync();
                        _otelRuntime = null;
                    }
                }));
        }
        finally
        {
            foreach (var window in Windows.Cast<Window>().ToArray())
            {
                try
                {
                    window.Close();
                }
                catch (Exception exception)
                {
                    cleanupFailed = true;
                    await LogCleanupFailureSafelyAsync("Window cleanup failed", exception);
                }
            }

            Shutdown(exitCode == 0 && cleanupFailed ? 1 : exitCode);
        }
    }

    public void HideWindowInsteadOfClosing(DashboardWindow window, System.ComponentModel.CancelEventArgs args)
    {
        if (_isExiting)
        {
            return;
        }

        if (window == _mainWindow
            && !_smokeTest
            && _settings?.Current.MinimizeToTray == false)
        {
            args.Cancel = true;
            _ = ExitApplicationAsync();
            return;
        }

        if (window == _mainWindow)
        {
            _mainWindow = null;
            if (ReferenceEquals(MainWindow, window))
            {
                MainWindow = null;
            }
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel)
        {
            // Reject queued single-instance activations during OS shutdown without
            // calling StopRunAsync / writing stopped_at, so SessionGuard can recover
            // the service cleanly if the user cancels Windows shutdown.
            _isExiting = true;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        _tray?.Dispose();
        _tray = null;
        if (!_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
        }
        var historyBackfillStopped = _historyBackfillTask is null
            || _historyBackfillTask.IsCompleted;
        if (_historyBackfillTask is { IsCompleted: true })
        {
            try
            {
                _historyBackfillTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // The async exit path records scheduler failures. A direct WPF
                // shutdown can only guarantee that shared primitives stay alive
                // until the task has unwound.
            }
        }
        try
        {
            if (_dashboardHost is { BaseUri: not null } dashboardHost)
            {
                Task.Run(async () =>
                {
                    using var stopCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await dashboardHost.StopAsync(stopCancellation.Token);
                }).Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch
        {
            // Direct WPF shutdown has no async cleanup or logging loop.
        }
        try
        {
            StopHarnessDiscoveryAsync().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Direct WPF shutdown has no async cleanup or logging loop.
        }
        if (_singleInstanceIpc is not null)
        {
            try
            {
                // Bounded wait prevents the UI thread from ever stalling indefinitely
                // during direct WPF shutdown / WM_QUERYENDSESSION.
                _ = _singleInstanceIpc
                    .DisposeAsync()
                    .AsTask()
                    .Wait(DirectExitIpcTimeout);
            }
            catch
            {
                // Exit is already in progress; IPC cleanup is best-effort here.
            }

            _singleInstanceIpc = null;
        }
        if (historyBackfillStopped)
        {
            _maintenanceCoordinator?.Dispose();
            _maintenanceCoordinator = null;
            _databaseProcessLease?.Dispose();
            _databaseProcessLease = null;
            _lifetime.Dispose();
            _logGate.Dispose();
            _historyBackfillSchedulingGate.Dispose();
        }
        _dashboardStartGate.Dispose();
        if (_singleInstanceMutex is not null && _ownsSingleInstanceMutex)
        {
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    private async Task StartRuntimeJournalRunAsync(
        RuntimeJournal journal,
        string launchContext,
        CancellationToken cancellationToken)
    {
        try
        {
            await journal.StartRunAsync(
                Guid.NewGuid().ToString("N"),
                Environment.ProcessId,
                typeof(App).Assembly.GetName().Version?.ToString(),
                launchContext,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await LogAsync("Runtime journal unavailable", exception).ConfigureAwait(false);
        }
    }

    private async Task<ClaudeCodeStore?> InitializeClaudeCodeStoreAsync(
        string claudeDatabasePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var store = new ClaudeCodeStore(claudeDatabasePath);
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return store;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await LogAsync("Claude Code monitoring unavailable", exception).ConfigureAwait(false);
            return null;
        }
    }

    internal static Task StartBackgroundDashboardPreload(
        string databasePath,
        RuntimeOperationMetrics metrics,
        CancellationToken cancellationToken,
        TimeSpan? initialDelay = null)
    {
        var directory = Path.GetDirectoryName(databasePath)!;
        var files = new[]
        {
            (databasePath, "startup.sequential.codex"),
            (Path.Combine(directory, "claude-code.db"), "startup.sequential.claude")
        };
        return Task.Run(async () =>
        {
            var delay = initialDelay ?? BackgroundPreloadDelay;
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }

            var previousPriority = Thread.CurrentThread.Priority;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            }
            catch (PlatformNotSupportedException)
            {
            }

            try
            {
                var buffer = new byte[1024 * 1024];
                foreach (var (file, operation) in files)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    if (!File.Exists(file)) continue;
                    try
                    {
                        await metrics.MeasureAsync(operation, () =>
                        {
                            using var stream = new FileStream(
                                file,
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete,
                                1,
                                FileOptions.SequentialScan);
                            var through = stream.Length;
                            while (stream.Position < through
                                && !cancellationToken.IsCancellationRequested
                                && stream.Read(
                                    buffer,
                                    0,
                                    (int)Math.Min(through - stream.Position, buffer.Length)) != 0)
                            {
                            }

                            return Task.CompletedTask;
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Failure is counted by runtime metrics; canonical readers still own availability.
                    }
                }
            }
            finally
            {
                try
                {
                    Thread.CurrentThread.Priority = previousPriority;
                }
                catch (PlatformNotSupportedException)
                {
                }
            }
        }, cancellationToken);
    }

    private async Task RunCollectorAsync()
    {
        if (_collector is null)
        {
            return;
        }

        try
        {
            await _runtimeMetrics.MeasureAsync(
                "collector.startup",
                async () => await _collector.StartAsync(_lifetime.Token));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await LogAsync("Collector failed", exception);
        }
    }

    private async Task RunQuotaCollectorAsync()
    {
        if (_quotaCollector is null)
        {
            return;
        }

        try
        {
            await _quotaCollector.RunAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await LogAsync("Quota collector failed", exception);
        }
    }

    private async Task RunRuntimeJournalAsync(
        CancellationToken cancellationToken,
        TimeSpan? interval = null)
    {
        var journal = _runtimeJournal;
        var host = _dashboardHost;
        if (journal is null)
        {
            return;
        }

        // The launcher starts the Claude attribution worker after the service
        // is ready; the service supervises it from then on (restart if it
        // died, at most three times an hour) and reports it in diagnostics.
        var startedAt = DateTimeOffset.UtcNow;
        var installRoot = Path.GetDirectoryName(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var workerSupervisor = _fixtureSources is not null ? null : new ClaudeAttributionWorkerSupervisor(
            DataDirectory,
            installRoot,
            Environment.GetEnvironmentVariable("TOKENSCOPE_ENDPOINT_FILE"),
            Environment.ProcessId);
        await using var diagnosticPublisher = _repository is { } repository
            ? new RuntimeDiagnosticPublisher(DataDirectory, repository, LogAsync)
            : null;
        var loggedFailure = false;
        var heartbeats = 0;
        var cadenceOptions = new CodexQuotaCollectorOptions();
        var cadence = new QuotaSamplingCadence(
            (int)cadenceOptions.ActiveInterval.TotalSeconds,
            (int)cadenceOptions.IdleInterval.TotalSeconds,
            (int)cadenceOptions.NoProcessInterval.TotalSeconds);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await journal.HeartbeatAsync(cancellationToken);
                    if (heartbeats++ % 10 == 9)
                    {
                        // 30-day gap summaries outlive the 7-day attempt detail.
                        await journal.SummarizeGapsAsync(cadence, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    if (!loggedFailure)
                    {
                        loggedFailure = true;
                        await LogAsync("Runtime journal operation failed", exception);
                    }
                }

                if (host is not null && workerSupervisor is not null)
                {
                    var now = DateTimeOffset.UtcNow;
                    var worker = workerSupervisor.Check(
                        now,
                        allowRestart: !_smokeTest && now - startedAt > TimeSpan.FromMinutes(2));
                    host.ReportClaudeAttributionWorker(worker);
                    diagnosticPublisher?.Offer(
                        host.RefreshStartupDiagnosticAsync,
                        workerSupervisor.ToDiagnostic(worker, now),
                        cancellationToken);
                }

                await Task.Delay(interval ?? RuntimeJournal.HeartbeatInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Refreshes SQLite planner statistics three minutes after start (once
    /// the startup reads settled) and every six hours, under the shared
    /// maintenance lease so it never overlaps a backfill batch.
    /// </summary>
    private async Task RunPlannerStatisticsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(3), cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var repository = _repository;
                if (repository is null)
                {
                    return;
                }

                try
                {
                    await using var lease = _maintenanceCoordinator is null
                        ? null
                        : await _maintenanceCoordinator.AcquireAsync(
                            "database.planner_statistics",
                            cancellationToken);
                    // Duration and failures are visible in /api/v1/runtime/metrics.
                    await _runtimeMetrics.MeasureAsync(
                        "maintenance.database.planner_statistics",
                        async () => await repository.RefreshPlannerStatisticsAsync(
                            cancellationToken));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await LogAsync("Planner statistics refresh failed", exception);
                }

                await Task.Delay(TimeSpan.FromHours(6), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// TokenScope-owned directory for byte-exact copies of .jsonl.zst sources
    /// that block history replay (never written inside the Codex folders).
    /// </summary>
    private string? PrepareDecodedSourcesRoot()
    {
        // The fixture backfill owns a private, provenance-tracked scratch
        // directory. The ordinary data directory is never searched in this mode.
        if (_fixtureSources is not null) return null;
        try
        {
            var root = Path.Combine(DataDirectory, "history-decoded");
            Directory.CreateDirectory(root);
            return root;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task RunCodexSpeedAsync(CodexSpeedMonitor monitor, CancellationToken token)
    {
        try { await monitor.RunAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { await LogAsync("Speed monitoring failed", exception); }
    }

    private async Task RunClaudeCodeCollectorAsync()
    {
        if (_claudeCodeCollector is null)
        {
            return;
        }

        try
        {
            await _claudeCodeCollector.RunAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await LogAsync("Claude Code collector failed", exception);
        }
    }

    private async Task RunHarnessDiscoveryAsync()
    {
        var discovery = _harnessDiscovery;
        if (discovery is null) return;
        try { await discovery.RunAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { await LogAsync("Harness discovery failed", exception); }
    }

    private Task StopHarnessDiscoveryAsync()
    {
        var discovery = Interlocked.Exchange(ref _harnessDiscovery, null);
        var runner = Interlocked.Exchange(ref _harnessDiscoveryTask, null);
        if (discovery is null) return Task.CompletedTask;
        // Keep even synchronous SQLite work off the dispatcher during direct shutdown.
        return Task.Run(async () =>
        {
            try
            {
                if (runner is not null)
                {
                    await runner.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // Bound runner wait so DisposeAsync can signal cancellation and drain within shutdown budget.
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            finally
            {
                await discovery.DisposeAsync().ConfigureAwait(false);
            }
        });
    }

    private HistoryBackfillSchedulerStatus? GetHistoryBackfillSchedulerStatus()
    {
        return Volatile.Read(ref _historyBackfillSchedulerStatus);
    }

    private void SetHistoryBackfillSchedulerStatus(
        string state,
        DateTimeOffset? lastAttemptAt,
        DateTimeOffset? nextAttemptAt,
        string? lastResult)
    {
        Volatile.Write(
            ref _historyBackfillSchedulerStatus,
            new HistoryBackfillSchedulerStatus(
                state,
                lastAttemptAt,
                nextAttemptAt,
                lastResult));
    }

    private static string FormatHistoryBackfillStatus(
        HistoryBackfillBatchStatus status)
    {
        return status switch
        {
            HistoryBackfillBatchStatus.Disabled => "disabled",
            HistoryBackfillBatchStatus.WaitingForIdle => "waiting_for_idle",
            HistoryBackfillBatchStatus.NoEligibleFiles => "no_eligible_files",
            HistoryBackfillBatchStatus.Progress => "progress",
            HistoryBackfillBatchStatus.Complete => "complete",
            _ => "unknown"
        };
    }

    private async Task RunHistoryBackfillLoopAsync(
        string sessionsRoot,
        string? archivedSessionsRoot)
    {
        var cancellationToken = _lifetime.Token;
        DateTimeOffset? lastAttemptAt = null;
        string? lastResult = null;
        var consecutiveIdleBatches = 0;
        var startupDelay = TimeSpan.FromSeconds(2);
        using var sourceWakeup = new HistorySourceWakeup(sessionsRoot, archivedSessionsRoot, _fixtureSources, _historyBackfill);
        SetHistoryBackfillSchedulerStatus(
            "startup_buffer",
            lastAttemptAt,
            DateTimeOffset.UtcNow + startupDelay,
            lastResult);

        try
        {
            await Task.Delay(startupDelay, cancellationToken);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var settings = _settings;
                var historyBackfill = _historyBackfill;
                var collector = _collector;
                if (settings is null
                    || historyBackfill is null
                    || collector is null)
                {
                    return;
                }

                var routine = HistoryBackfillOptions.FromSettings(
                    sessionsRoot,
                    settings.Current);
                var options = (routine with
                {
                    AdditionalSessionsRoots =
                        archivedSessionsRoot is not null
                        && Directory.Exists(archivedSessionsRoot)
                            ? new[] { archivedSessionsRoot }
                            : Array.Empty<string>(),
                    DecodedSourcesRoot = PrepareDecodedSourcesRoot()
                }).Normalize();
                // Nothing is queued for the active lane and the last sweep found
                // nothing: there is no batch to run until the sweep is due again.
                // A source signal or a new file still ends this wait at once.
                var paced = options.Enabled && !options.OnlyWhenIdle;
                var sweepWait = paced && !historyBackfill.HasActiveWork
                    ? SweepPacer.Remaining(SweepClock, SweepCeilingActive)
                    : TimeSpan.Zero;
                if (sweepWait > TimeSpan.Zero)
                {
                    if (sweepWait < TimeSpan.FromSeconds(1)) sweepWait = TimeSpan.FromSeconds(1);
                    SetHistoryBackfillSchedulerStatus(
                        lastResult ?? "queued",
                        lastAttemptAt,
                        DateTimeOffset.UtcNow + sweepWait,
                        lastResult);
                    await sourceWakeup.WaitAsync(sweepWait, cancellationToken);
                    if (sourceWakeup.TakeDiscovery()) SweepPacer.Reset();
                    continue;
                }

                SetHistoryBackfillSchedulerStatus(
                    "queued",
                    lastAttemptAt,
                    null,
                    lastResult);

                TimeSpan nextDelay;
                var backlog = false;
                try
                {
                    await _historyBackfillSchedulingGate.WaitAsync(
                        cancellationToken);
                    HistoryBackfillBatchResult result;
                    try
                    {
                        await using var maintenanceLease =
                            _maintenanceCoordinator is null
                                ? null
                                : await _maintenanceCoordinator.AcquireAsync(
                                    "history.backfill",
                                    cancellationToken);
                        lastAttemptAt = DateTimeOffset.UtcNow;
                        SetHistoryBackfillSchedulerStatus(
                            "running",
                            lastAttemptAt,
                            null,
                            lastResult);
                        // The shared gate or maintenance lease can be held by a
                        // manual batch for long enough that a pre-wait idle
                        // observation becomes stale. Re-sample immediately
                        // before the automatic batch starts.
                        var isSystemIdle =
                            !collector.HasRecentSourceActivity(
                                TimeSpan.FromMinutes(2))
                            && _processMonitor.Sample().TotalCpuPercent < 10;
                        result = await _runtimeMetrics.MeasureAsync(
                            "history.backfill.automatic_batch",
                            async () => await RunCombinedHistoryBatchAsync(
                                options,
                                isSystemIdle,
                                cancellationToken,
                                paced));
                    }
                    finally
                    {
                        _historyBackfillSchedulingGate.Release();
                    }

                    if (HasHistoryBackfillDataChanges(result))
                    {
                        collector.NotifyExternalDataChanged();
                    }

                    lastResult = FormatHistoryBackfillStatus(result.Status);
                    backlog = result.CanContinue;
                    nextDelay = result.ActiveLane ? _activeDelay : result.Status switch
                    {
                        HistoryBackfillBatchStatus.Progress
                            when result.FilesTouched > 0
                                 || result.BytesInspected > 0 =>
                            TimeSpan.FromSeconds(1),
                        HistoryBackfillBatchStatus.Progress =>
                            TimeSpan.FromSeconds(10),
                        HistoryBackfillBatchStatus.WaitingForIdle =>
                            TimeSpan.FromSeconds(5),
                        HistoryBackfillBatchStatus.NoEligibleFiles =>
                            TimeSpan.FromSeconds(5),
                        HistoryBackfillBatchStatus.Complete =>
                            TimeSpan.FromSeconds(5),
                        HistoryBackfillBatchStatus.Disabled =>
                            TimeSpan.FromSeconds(10),
                        _ => TimeSpan.FromMinutes(1)
                    };
                    // A batch that read nothing and changed nothing is idle.
                    // Each idle batch still costs about a second of database
                    // reads on the real ledger, so repeated idle batches back
                    // off: up to 30 s while Codex sources are active, up to
                    // 5 min while they are quiet. New files wake the sweep;
                    // any progress resets the backoff.
                    var madeProgress = result.ActiveLane
                        ? result.CommittedCompleteLines > 0
                        : result.FilesTouched > 0 || result.BytesInspected > 0
                            || result.TokenEvents > 0 || result.ExactSamplesWritten > 0;
                    consecutiveIdleBatches = madeProgress ? 0 : consecutiveIdleBatches + 1;
                    if (!result.ActiveLane && !madeProgress
                        && result.Status is HistoryBackfillBatchStatus.Progress
                            or HistoryBackfillBatchStatus.NoEligibleFiles
                            or HistoryBackfillBatchStatus.Complete)
                    {
                        var ceilingSeconds = collector.HasRecentSourceActivity(TimeSpan.FromMinutes(2))
                            ? 30
                            : 300;
                        var idleBackoff = TimeSpan.FromSeconds(
                            Math.Min(ceilingSeconds, 5 << Math.Min(6, consecutiveIdleBatches)));
                        if (idleBackoff > nextDelay)
                        {
                            nextDelay = idleBackoff;
                        }
                    }
                    if (!result.ActiveLane && historyBackfill.HasActiveWork && nextDelay > TimeSpan.FromSeconds(2))
                        nextDelay = TimeSpan.FromSeconds(2);
                    // A stalled active lane waits up to 30 s; an idle sweep that
                    // falls due inside that wait is not held back by it.
                    if (paced && result.ActiveLane)
                    {
                        var untilSweep = SweepPacer.Remaining(SweepClock, SweepCeilingActive);
                        if (untilSweep > TimeSpan.Zero && untilSweep < nextDelay)
                            nextDelay = untilSweep < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : untilSweep;
                    }
                    SetHistoryBackfillSchedulerStatus(
                        lastResult,
                        lastAttemptAt,
                        DateTimeOffset.UtcNow + nextDelay,
                        lastResult);
                }
                catch (OperationCanceledException) when (
                    cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await LogAsync(
                        "Automatic history backfill batch failed",
                        exception);
                    lastResult = "failed";
                    nextDelay = TimeSpan.FromMinutes(1);
                    SetHistoryBackfillSchedulerStatus(
                        "failed",
                        lastAttemptAt,
                        DateTimeOffset.UtcNow + nextDelay,
                        lastResult);
                }

                await sourceWakeup.WaitAsync(nextDelay, cancellationToken, backlog);
                if (sourceWakeup.TakeDiscovery()) SweepPacer.Reset();
            }
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            SetHistoryBackfillSchedulerStatus(
                "stopped",
                lastAttemptAt,
                null,
                lastResult);
        }
    }

    private DashboardWindow CreateMainWindow()
    {
        if (_dashboardHost is null || _settings is null)
        {
            throw new InvalidOperationException("Dashboard host has not started.");
        }

        var window = new DashboardWindow(this, _dashboardHost, _settings, "full")
        {
            Title = "TokenScope · Codex Dashboard",
            Width = 1440,
            Height = 920,
            MinWidth = 980,
            MinHeight = 680
        };
        if (_smokeTest)
        {
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -10000;
            window.Top = -10000;
            window.Opacity = 0;
        }

        return window;
    }

    private async Task EnsureDashboardStartedAsync()
    {
        if (_dashboardHost is null || _dashboardHost.BaseUri is not null)
        {
            return;
        }

        await _dashboardStartGate.WaitAsync(_lifetime.Token);
        try
        {
            if (_dashboardHost.BaseUri is null)
            {
                // The host's own loops (the one-minute quota calculation, content retention)
                // resume wherever they were started. Started from the dispatcher, everything they do
                // between two waits runs on the UI thread, and a slow step freezes every native window.
                var host = _dashboardHost;
                await Task.Run(() => host.StartAsync(_lifetime.Token));
                var endpointPath = Environment.GetEnvironmentVariable("TOKENSCOPE_ENDPOINT_FILE");
                if (!string.IsNullOrWhiteSpace(endpointPath))
                {
                    var fullEndpointPath = Path.GetFullPath(endpointPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(fullEndpointPath)!);
                    var endpointJson = JsonSerializer.Serialize(new
                    {
                        processId = Environment.ProcessId,
                        startedAt = DateTimeOffset.UtcNow,
                        url = _dashboardHost.GetDashboardUri("full").AbsoluteUri
                    });
                    await File.WriteAllTextAsync(fullEndpointPath + ".tmp", endpointJson, _lifetime.Token);
                    File.Move(fullEndpointPath + ".tmp", fullEndpointPath, overwrite: true);
                }
            }
        }
        finally
        {
            _dashboardStartGate.Release();
        }
    }

    private async Task EnsureDashboardStartedFromStartupActivationAsync()
    {
        try
        {
            await EnsureDashboardStartedAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await LogAsync("Dashboard startup activation failed", exception);
        }
    }

    private async Task OpenInBrowserSafelyAsync()
    {
        if (_dashboardHost is null || _isExiting)
        {
            return;
        }

        var productionLaunchReserved = false;
        if (!_smokeTest)
        {
            productionLaunchReserved = TryReserveProductionBrowserLaunch();
            if (!productionLaunchReserved)
            {
                return;
            }
        }

        var launched = false;
        try
        {
            await EnsureDashboardStartedAsync();
            // Not waited for: names are read under the lock of the history replay, and one batch of that
            // held it for up to 16 seconds. The click on the tray showed nothing at all until then.
            _ = EnsureSessionTitleMaintenanceStartedAsync(refreshNow: true);
            if (_isExiting)
            {
                return;
            }

            var dashboardUri = _dashboardHost.GetDashboardUri("full");
            var browserUri = new UriBuilder(dashboardUri)
            {
                Query = dashboardUri.Query.TrimStart('?')
                        + "&instance="
                        + Uri.EscapeDataString(_browserInstanceId)
            }.Uri;
            var browserPath = Environment.GetEnvironmentVariable("TOKENSCOPE_BROWSER_PATH");
            if (string.IsNullOrWhiteSpace(browserPath))
            {
                // The browser is the user's own program: it must not inherit this service's CPU limit.
                ProcessCpuLimit.StartUnlimited(
                    () => Process.Start(new ProcessStartInfo(browserUri.AbsoluteUri) { UseShellExecute = true }));
            }
            else
            {
                if (!Path.IsPathFullyQualified(browserPath) || !File.Exists(browserPath))
                {
                    throw new FileNotFoundException("Configured browser executable was not found.", browserPath);
                }
                var browserLaunch = new ProcessStartInfo(browserPath) { UseShellExecute = false };
                browserLaunch.ArgumentList.Add(browserUri.AbsoluteUri);
                ProcessCpuLimit.StartUnlimited(() => Process.Start(browserLaunch));
            }
            launched = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await LogAsync("Dashboard browser launch failed", exception);
            if (!_isExiting)
            {
                System.Windows.MessageBox.Show(
                    NativeStrings.T("完整仪表盘暂时无法打开，请查看 runtime.log。"),
                    "TokenScope",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            if (productionLaunchReserved)
            {
                CompleteProductionBrowserLaunch(launched);
            }
        }
    }

    private bool TryReserveProductionBrowserLaunch()
    {
        lock (_browserLaunchGate)
        {
            if (_browserLaunchInProgress)
            {
                return false;
            }

            var lastLaunch = _lastSuccessfulBrowserLaunchTimestamp;
            if (lastLaunch != 0
                && Stopwatch.GetElapsedTime(lastLaunch)
                    < BrowserLaunchDebounceWindow)
            {
                return false;
            }

            _browserLaunchInProgress = true;
            return true;
        }
    }

    private void CompleteProductionBrowserLaunch(bool launched)
    {
        lock (_browserLaunchGate)
        {
            _browserLaunchInProgress = false;
            _lastSuccessfulBrowserLaunchTimestamp = launched
                ? Stopwatch.GetTimestamp()
                : 0;
        }
    }

    private void ShowRequestedNativeView(string view)
    {
        if (string.Equals(view, "compact", StringComparison.Ordinal))
        {
            ShowCompactWindow();
            return;
        }

        ToggleOverlay();
    }

    private static void ConfigureHiddenSmokeWindow(Window window)
    {
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -10000;
        window.Top = -10000;
        window.Opacity = 0;
    }

    private void OnCompactWindowClosed(object? sender, EventArgs args)
    {
        if (sender is not NativeCompactWindow window)
        {
            return;
        }

        window.Closed -= OnCompactWindowClosed;
        window.DetailsRequested -= StartSessionTitleMaintenanceForVisibleSurface;
        if (ReferenceEquals(_compactWindow, window))
        {
            _compactWindow = null;
        }
    }

    private void OnOverlayWindowClosed(object? sender, EventArgs args)
    {
        if (sender is not NativeOverlayWindow window)
        {
            return;
        }

        window.Closed -= OnOverlayWindowClosed;
        if (ReferenceEquals(_overlayWindow, window))
        {
            _overlayWindow = null;
        }
    }

    private async Task<HistoryBackfillBatchResult> RunHistoryBackfillNowAsync(
        string sessionsRoot,
        string? archivedSessionsRoot,
        CancellationToken cancellationToken)
    {
        if (_historyBackfill is null || _settings is null)
        {
            throw new InvalidOperationException(
                "History backfill has not been initialized.");
        }

        var routine = HistoryBackfillOptions.FromSettings(
            sessionsRoot,
            _settings.Current);
        const int manualMinimumBytes = 64 * 1024 * 1024;
        const int manualMaximumBytes = 512 * 1024 * 1024;
        var options = routine with
        {
            Enabled = routine.Enabled,
            OnlyWhenIdle = false,
            RecheckQuietTails = true,
            AdditionalSessionsRoots =
                archivedSessionsRoot is not null
                && Directory.Exists(archivedSessionsRoot)
                    ? new[] { archivedSessionsRoot }
                    : Array.Empty<string>(),
            DecodedSourcesRoot = PrepareDecodedSourcesRoot(),
            MaxFilesPerBatch = Math.Clamp(
                routine.MaxFilesPerBatch,
                4,
                16),
            MaxBytesPerBatch = Math.Clamp(
                routine.MaxBytesPerBatch,
                manualMinimumBytes,
                manualMaximumBytes),
            DelayBetweenChunksMilliseconds = Math.Min(
                routine.DelayBetweenChunksMilliseconds,
                25)
        };
        using var linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
        await _historyBackfillSchedulingGate.WaitAsync(
            linkedCancellation.Token);
        try
        {
            await using var maintenanceLease =
                _maintenanceCoordinator is null
                    ? null
                    : await _maintenanceCoordinator.AcquireAsync(
                        "history.backfill",
                        linkedCancellation.Token);
            var attemptedAt = DateTimeOffset.UtcNow;
            var result = await _runtimeMetrics.MeasureAsync(
                "history.backfill.manual_batch",
                async () => await RunCombinedHistoryBatchAsync(
                    options,
                    isSystemIdle: true,
                    linkedCancellation.Token));
            var resultState = FormatHistoryBackfillStatus(result.Status);
            SetHistoryBackfillSchedulerStatus(resultState, attemptedAt,
                GetHistoryBackfillSchedulerStatus()?.NextAttemptAt, resultState);
            if (HasHistoryBackfillDataChanges(result))
            {
                _collector?.NotifyExternalDataChanged();
            }
            return result;
        }
        finally
        {
            _historyBackfillSchedulingGate.Release();
        }
    }

    private static bool HasHistoryBackfillDataChanges(
        HistoryBackfillBatchResult result)
    {
        if (result.ActiveLane) return result.CommittedCompleteLines > 0;
        return result.FilesTouched > 0
            || result.FilesCompleted > 0
            || result.ExactSamplesWritten > 0
            || result.BytesInspected > 0;
    }

    private bool _coldTurn;
    private int _activeStalls;
    private TimeSpan _activeDelay;
    // Created on first use: App-level specs build the scheduler without field initializers.
    private HistorySweepPacer? _sweepPacerValue;
    private HistorySweepPacer SweepPacer =>
        LazyInitializer.EnsureInitialized(ref _sweepPacerValue, static () => new HistorySweepPacer());
    private static TimeSpan SweepClock => TimeSpan.FromMilliseconds(Environment.TickCount64);

    // Queued active-lane work keeps the sweep on the 30 s ceiling even when no
    // source has advanced recently, for example while a restart backlog drains.
    private bool SweepCeilingActive =>
        (_collector?.HasRecentSourceActivity(TimeSpan.FromMinutes(2)) ?? false)
        || (_historyBackfill?.HasActiveWork ?? false);

    // An idle sweep found nothing: only the three statuses the scheduler already
    // backs off on count, so a disabled or unavailable sweep is retried as before.
    private void RecordPacedSweep(HistoryBackfillBatchResult result, long bytesInspected, bool quotaWork)
    {
        var madeProgress = quotaWork || result.FilesTouched > 0 || bytesInspected > 0
            || result.TokenEvents > 0 || result.ExactSamplesWritten > 0;
        if (madeProgress || result.Status is HistoryBackfillBatchStatus.Progress
                or HistoryBackfillBatchStatus.NoEligibleFiles or HistoryBackfillBatchStatus.Complete)
            SweepPacer.Record(SweepClock, madeProgress);
    }

    // Both tracks share the caller's scheduling gate and maintenance lease.
    // A paced caller keeps taking active-lane turns until an idle sweep is due again.
    private async Task<HistoryBackfillBatchResult> RunCombinedHistoryBatchAsync(
        HistoryBackfillOptions options, bool isSystemIdle,
        CancellationToken cancellationToken, bool paced = false)
    {
        var history = _historyBackfill!;
        if (!options.Enabled) return await history.RunBatchAsync(options, isSystemIdle, cancellationToken);
        var maySweep = !options.OnlyWhenIdle || isSystemIdle;
        await history.RestoreActiveSourcesAsync(options, cancellationToken);
        var sweepDue = !paced || SweepPacer.IsDue(SweepClock, SweepCeilingActive);
        var active = !maySweep || history.HasActiveWork && !(_coldTurn && sweepDue);
        _coldTurn = active && maySweep;
        options = options with { ActiveLane = active, ScheduledSweep = !active };
        return paced
            ? await _runtimeMetrics.MeasureAsync(
                active ? "history.backfill.active_turn" : "history.backfill.sweep_turn",
                () => RunCombinedHistoryTurnAsync(options, isSystemIdle, active, paced, cancellationToken))
            : await RunCombinedHistoryTurnAsync(options, isSystemIdle, active, paced, cancellationToken);
    }

    private async Task<HistoryBackfillBatchResult> RunCombinedHistoryTurnAsync(
        HistoryBackfillOptions options, bool isSystemIdle, bool active, bool paced,
        CancellationToken cancellationToken)
    {
        var history = _historyBackfill!;
        var result = await history.RunBatchAsync(options, isSystemIdle, cancellationToken);
        if (_quotaHistoryBackfill is null)
        {
            if (paced && !active) RecordPacedSweep(result, result.BytesInspected, quotaWork: false);
            return result;
        }
        var quota = await _quotaHistoryBackfill.RunBatchAsync(options with
        {
            MaxBytesPerBatch = Math.Min(options.MaxBytesPerBatch, 64 * 1024 * 1024)
        }, isSystemIdle, cancellationToken);
        if (quota.QuotaSamples > 0 && !active) _collector?.NotifyExternalDataChanged();
        if (paced && !active)
            RecordPacedSweep(result, result.BytesInspected + quota.BytesInspected, quota.QuotaSamples > 0);

        var lines = result.CommittedCompleteLines + quota.CommittedCompleteLines;
        var more = result.CanContinue || quota.CanContinue;
        if (active)
        {
            _activeStalls = lines > 0 ? 0 : Math.Min(5, _activeStalls + 1);
            _activeDelay = TimeSpan.FromSeconds(lines > 0 && more ? 1
                : lines > 0 ? 2 : Math.Min(30, 1 << _activeStalls));
        }
        await history.PublishActiveManifestAsync(active ? DateTimeOffset.UtcNow + _activeDelay : null,
            cancellationToken);
        return result with
        {
            Status = active && (more || lines > 0 && history.HasActiveWork)
                || !quota.Complete && result.Status == HistoryBackfillBatchStatus.Complete
                ? HistoryBackfillBatchStatus.Progress : result.Status,
            CommittedCompleteLines = lines,
            CanContinue = more,
            BytesInspected = result.BytesInspected + quota.BytesInspected
        };
    }

    private async Task RunSmokeTestAsync()
    {
        var exitCode = 0;
        try
        {
            if (_collectorStartTask is not null)
            {
                await _collectorStartTask.WaitAsync(TimeSpan.FromSeconds(30));
            }

            if (_mainWindow is null
                || !await _mainWindow.NavigationReady.WaitAsync(TimeSpan.FromSeconds(30)))
            {
                throw new InvalidOperationException("Dashboard navigation did not complete successfully.");
            }

            var firstWindow = _mainWindow;
            firstWindow.Close();
            if (!firstWindow.BrowserReleased || _mainWindow is not null)
            {
                throw new InvalidOperationException(
                    "Closing the dashboard did not release its WebView and window instance.");
            }

            ShowMainWindow();
            if (_mainWindow is null
                || ReferenceEquals(_mainWindow, firstWindow)
                || !await _mainWindow.NavigationReady.WaitAsync(TimeSpan.FromSeconds(30)))
            {
                throw new InvalidOperationException(
                    "Dashboard window did not recreate and navigate successfully.");
            }
        }
        catch (Exception exception)
        {
            exitCode = 2;
            await LogAsync("Smoke test failed", exception);
        }

        try
        {
            await WriteSmokeResultAsync(exitCode == 0 ? "passed" : "failed", exitCode);
        }
        catch (Exception exception)
        {
            exitCode = 3;
            await LogAsync("Smoke result write failed", exception);
        }

        await ExitApplicationAsync(exitCode);
    }

    private async Task RunNativeSmokeTestAsync(string view)
    {
        var exitCode = 0;
        try
        {
            if (_collectorStartTask is not null)
            {
                await _collectorStartTask.WaitAsync(TimeSpan.FromSeconds(30));
            }

            NativeTelemetryWindowBase? window = string.Equals(
                view,
                "compact",
                StringComparison.Ordinal)
                ? _compactWindow
                : _overlayWindow;
            if (window is null
                || !await window.FirstRenderReady.WaitAsync(TimeSpan.FromSeconds(30)))
            {
                throw new InvalidOperationException(
                    $"Native {view} view did not render successfully.");
            }

            window.Close();
            var retained = string.Equals(view, "compact", StringComparison.Ordinal)
                ? _compactWindow is not null
                : _overlayWindow is not null;
            if (!window.ResourcesReleased || retained)
            {
                throw new InvalidOperationException(
                    $"Closing native {view} did not release timers and window references.");
            }
        }
        catch (Exception exception)
        {
            exitCode = 2;
            await LogAsync($"Native {view} smoke test failed", exception);
        }

        try
        {
            await WriteSmokeResultAsync(exitCode == 0 ? "passed" : "failed", exitCode);
        }
        catch (Exception exception)
        {
            exitCode = 3;
            await LogAsync("Native smoke result write failed", exception);
        }

        await ExitApplicationAsync(exitCode);
    }

    private async Task WriteSmokeResultAsync(string status, int? exitCode)
    {
        if (_smokeResultPath is null)
        {
            return;
        }

        var json = JsonSerializer.Serialize(
            new
            {
                status,
                exitCode,
                view = _startView ?? "full-webview",
                observedAt = DateTimeOffset.UtcNow
            });
        await File.WriteAllTextAsync(_smokeResultPath, json);
    }

    private async Task LogAsync(string message, Exception exception)
    {
        if (_logPath is null)
        {
            return;
        }

        var entered = false;
        try
        {
            await _logGate.WaitAsync();
            entered = true;
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length >= 1024 * 1024)
            {
                File.Move(_logPath, _logPath + ".previous", overwrite: true);
            }

            var line = $"{DateTimeOffset.Now:O} {message}: {exception}\n";
            await File.AppendAllTextAsync(_logPath, line);
        }
        catch
        {
            // Logging is best-effort. An unavailable or access-denied runtime log
            // must never hide the original failure or terminate collection.
        }
        finally
        {
            if (entered)
            {
                _logGate.Release();
            }
        }
    }

    private static string CreateIsolatedInstanceSuffix(string dataDirectory)
    {
        var normalized = Path.GetFullPath(dataDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
    }

    private async Task<bool> RunCleanupStepAsync(
        string message,
        Func<Task> cleanup,
        TimeSpan? timeout = null)
    {
        try
        {
            await cleanup().WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            return true;
        }
        catch (Exception exception)
        {
            await LogCleanupFailureSafelyAsync(message, exception);
            return false;
        }
    }

    private async Task LogCleanupFailureSafelyAsync(string message, Exception exception)
    {
        try
        {
            await LogAsync(message, exception);
        }
        catch
        {
            // Cleanup must continue even when the diagnostic log is unavailable.
        }
    }

}
