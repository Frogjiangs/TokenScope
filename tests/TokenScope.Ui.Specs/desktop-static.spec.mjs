import assert from "node:assert/strict";
import { readFile, readdir } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "..",
  "..",
);
const read = (...segments) =>
  readFile(path.join(root, ...segments), "utf8");
const desktopDirectory = path.join(root, "src", "TokenScope.App", "Desktop");
const desktopSources = (
  await Promise.all(
    (await readdir(desktopDirectory))
      .filter((name) => name.endsWith(".cs"))
      .map((name) => readFile(path.join(desktopDirectory, name), "utf8")),
  )
).join("\n");

const [
  app,
  appProject,
  manifest,
  launchOptions,
  ipc,
  tray,
  clickArbitrator,
  overlay,
  nativeBase,
  nativeSampler,
  compact,
  settings,
  settingsStore,
  collector,
  repository,
] = await Promise.all([
  read("src", "TokenScope.App", "App.xaml.cs"),
  read("src", "TokenScope.App", "TokenScope.App.csproj"),
  read("src", "TokenScope.App", "app.manifest"),
  read("src", "TokenScope.Core", "Configuration", "AppLaunchOptions.cs"),
  read("src", "TokenScope.App", "Desktop", "SingleInstanceIpc.cs"),
  read("src", "TokenScope.App", "Desktop", "TrayIconController.cs"),
  read("src", "TokenScope.App", "Desktop", "TrayClickArbitrator.cs"),
  read("src", "TokenScope.App", "Desktop", "NativeOverlayWindow.cs"),
  read("src", "TokenScope.App", "Desktop", "NativeTelemetryWindowBase.cs"),
  read("src", "TokenScope.Core", "Monitoring", "NativeTelemetrySampler.cs"),
  read("src", "TokenScope.App", "Desktop", "NativeCompactWindow.cs"),
  read("src", "TokenScope.Core", "Configuration", "TokenScopeSettings.cs"),
  read("src", "TokenScope.Core", "Configuration", "SettingsStore.cs"),
  read("src", "TokenScope.Core", "Collectors", "CodexCollector.cs"),
  read("src", "TokenScope.Core", "Storage", "TelemetryRepository.cs"),
]);

const specs = [
  ["launch parsing is strict and remains inside startup protection", () => {
    assert.match(app, /try\s*\{\s*var launchOptions = AppLaunchOptions\.Parse\(e\.Args\)/s);
    assert.doesNotMatch(app, /GetOptionalStartView|GetOptionalPathArgument/);
    assert.match(launchOptions, /Unknown argument/);
    assert.match(launchOptions, /specified more than once/);
    assert.match(launchOptions, /--startup cannot be combined with --start-view/);
  }],
  ["a first launch opens what a second launch would request from a running instance", () => {
    assert.match(launchOptions, /public SingleInstanceCommand\? InitialCommand\(bool startMinimized\)/);
    assert.match(launchOptions, /SmokeTest \|\| Startup \|\| \(StartView is null && startMinimized\)/);
    assert.match(
      app,
      /_desktopReady = true;[\s\S]*if \(!smokeTest\)[\s\S]*pendingActivation\s*\?\?\s*launchOptions\.InitialCommand\(\s*_settings\.Current\.StartMinimized\)[\s\S]*DispatchSingleInstanceCommand\(activation\.Value\)/,
    );
    // Nothing after the production branch may be unreachable again.
    assert.doesNotMatch(app, /else if \(_startView is not null\)/);
  }],
  ["second instances use current-user IPC before collector startup", () => {
    assert.match(ipc, /PipeOptions\.CurrentUserOnly/);
    assert.match(ipc, /AppLaunchOptions\.TryParseWireCommand/);
    assert.match(
      app,
      /if \(!createdNew\)[\s\S]*SingleInstanceIpc\.TrySendAsync[\s\S]*Shutdown\(\);[\s\S]*return;[\s\S]*_singleInstanceIpc = new SingleInstanceIpc/s,
    );
    assert.match(app, /SingleInstanceCommand\.StartupNoop/);
    assert.match(app, /SingleInstanceCommand\.ShowCompact/);
    assert.match(app, /SingleInstanceCommand\.ShowOverlay/);
    assert.match(app, /SingleInstanceCommand\.OpenDashboard/);
    assert.match(app, /_pendingActivationCommand = command/);
    assert.match(app, /_desktopReady = true/);
  }],
  ["hidden startup defers title indexing until a visible product surface", () => {
    const startupPrefix = app.slice(0, app.indexOf("public void ShowMainWindow"));
    assert.doesNotMatch(
      startupPrefix,
      /_sessionTitleMaintenance\.StartAsync\(_lifetime\.Token\)/,
    );
    assert.match(
      app,
      /private async Task EnsureSessionTitleMaintenanceStartedAsync\(bool refreshNow\)[\s\S]*maintenance\.RefreshNowAsync\(_lifetime\.Token\)[\s\S]*maintenance\.StartAsync\(_lifetime\.Token\)/,
    );
    const quick = app.slice(app.indexOf("public void ShowCompactWindow"),app.indexOf("public void ToggleOverlay"));
    assert.match(quick, /DetailsRequested \+= StartSessionTitleMaintenanceForVisibleSurface/);
    assert.doesNotMatch(quick, /StartSessionTitleMaintenanceForVisibleSurface\(\);/);
    assert.match(compact, /_processDetails\.Expanded [\s\S]*?DetailsRequested\?\.Invoke\(\)/);
    assert.match(app, /ToggleOverlay\(bool balances\)[\s\S]*?if \(!balances\) StartSessionTitleMaintenanceForVisibleSurface\(\);/);
    assert.match(app, /void ShowOverlayWindow\(\)[\s\S]*?StartSessionTitleMaintenanceForVisibleSurface\(\);/);
    assert.match(
      app,
      /private async Task OpenInBrowserSafelyAsync\(\)[\s\S]*EnsureSessionTitleMaintenanceStartedAsync\(refreshNow: true\)[\s\S]*Process\.Start\(/,
    );
    // The refresh waits for the lock of the history replay, up to 16 seconds: the browser must not wait with it.
    assert.doesNotMatch(app, /await EnsureSessionTitleMaintenanceStartedAsync/);
  }],
  ["hidden runtime never schedules full history fingerprint compaction", () => {
    assert.doesNotMatch(
      app,
      /RunHistoryFingerprintCompactionLoopAsync|_historyFingerprintCompactionTask|CompactHistoryFingerprintSourcesAsync/,
    );
  }],
  ["automatic history replay is bounded, idle-aware, and starts after a grace period", () => {
    assert.match(
      app,
      /_historyBackfillTask = Task\.Run\([\s\S]*RunHistoryBackfillLoopAsync\([\s\S]*sessionsRoot,[\s\S]*archivedSessionsRoot/,
    );
    assert.match(
      app,
      /RunHistoryBackfillLoopAsync\([\s\S]*Task\.Delay\(startupDelay, cancellationToken\)/,
    );
    assert.match(
      app,
      /HistoryBackfillOptions\.FromSettings\([\s\S]*settings\.Current\)[\s\S]*AdditionalSessionsRoots =/,
    );
    assert.match(
      app,
      /_historyBackfillSchedulingGate\.WaitAsync\([\s\S]*_maintenanceCoordinator\.AcquireAsync\([\s\S]*!collector\.HasRecentSourceActivity\([\s\S]*TimeSpan\.FromMinutes\(2\)\)[\s\S]*_processMonitor\.Sample\(\)\.TotalCpuPercent < 10[\s\S]*RunCombinedHistoryBatchAsync/,
      "Automatic replay must re-sample idle state after waiting for shared coordination.",
    );
    assert.match(
      app,
      /_historyBackfillSchedulingGate\.WaitAsync\([\s\S]*_maintenanceCoordinator\.AcquireAsync\([\s\S]*"history\.backfill"[\s\S]*var isSystemIdle[\s\S]*RunCombinedHistoryBatchAsync\([\s\S]*options,[\s\S]*isSystemIdle/,
    );
    assert.match(
      app,
      /SetHistoryBackfillSchedulerStatus\(\s*"queued"[\s\S]*_historyBackfillSchedulingGate\.WaitAsync\([\s\S]*_maintenanceCoordinator\.AcquireAsync\([\s\S]*SetHistoryBackfillSchedulerStatus\(\s*"running"/,
      "The scheduler must report queued until it owns both execution gates.",
    );
    const automaticLoop = app.slice(
      app.indexOf("private async Task RunHistoryBackfillLoopAsync"),
      app.indexOf("private DashboardWindow CreateMainWindow"),
    );
    for (const userIoOverride of [
      "MaxFilesPerBatch =",
      "MaxBytesPerBatch =",
      "ReadChunkBytes =",
      "DelayBetweenChunksMilliseconds =",
      "MinimumFileAge =",
    ]) {
      assert.doesNotMatch(automaticLoop, new RegExp(userIoOverride));
    }
    // App runtime specs verify timely automatic follow-up, including after
    // completion; the previous 30-minute pause is no longer required here.
    assert.match(automaticLoop,
      /nextDelay = result\.ActiveLane \? _activeDelay : result\.Status switch[\s\S]*HistoryBackfillBatchStatus\.Progress[\s\S]*HistoryBackfillBatchStatus\.WaitingForIdle[\s\S]*HistoryBackfillBatchStatus\.Complete/);
    assert.match(
      automaticLoop,
      /catch \(Exception exception\)[\s\S]*TimeSpan\.FromMinutes\(1\)[\s\S]*"failed"/,
    );
    assert.doesNotMatch(app, /RefreshAccountingQualityDiagnosticAsync/);
  }],
  ["automatic and manual history replay share shutdown-safe coordination", () => {
    assert.match(app, /private async Task<HistoryBackfillBatchResult> RunHistoryBackfillNowAsync/);
    assert.match(
      app,
      /if \(_historyBackfillTask is not null\)[\s\S]*await _historyBackfillTask;[\s\S]*Collector stop failed/,
    );
    assert.match(
      app,
      /protected override void OnExit[\s\S]*_lifetime\.Cancel\(\)[\s\S]*_historyBackfillTask\.GetAwaiter\(\)\.GetResult\(\)[\s\S]*_historyBackfillSchedulingGate\.Dispose\(\)/,
    );
    assert.match(
      app,
      /getHistoryBackfillSchedulerStatus:[\s\S]*GetHistoryBackfillSchedulerStatus/,
    );
    assert.match(
      app,
      /FormatHistoryBackfillStatus\([\s\S]*Disabled => "disabled"[\s\S]*WaitingForIdle => "waiting_for_idle"[\s\S]*NoEligibleFiles => "no_eligible_files"[\s\S]*Progress => "progress"[\s\S]*Complete => "complete"/,
    );
    assert.match(
      app,
      /lastResult = FormatHistoryBackfillStatus\(result\.Status\)/,
    );
  }],
  ["cold replay waits for startup grace and recent dashboard quiet", () => {
    assert.match(app, /var coldIndexNotBefore = Stopwatch\.GetTimestamp\(\)/);
    assert.match(
      app,
      /DeferSourceLifecycleUntilColdIndex = true,[\s\S]*CanRunColdIndex = \(\) =>[\s\S]*Stopwatch\.GetElapsedTime\(coldIndexNotBefore\)[\s\S]*TimeSpan\.FromMinutes\(2\)[\s\S]*WindowsIdleDetector\.IsIdle\(TimeSpan\.FromMinutes\(2\)\)[\s\S]*HasRecentFiniteDashboardActivity\([\s\S]*TimeSpan\.FromSeconds\(30\)/,
    );
  }],
  ["live collection coalesces bursts and bounds diagnostic and WAL churn", () => {
    assert.match(app, /ChangeDebounceMilliseconds = 1000/);
    assert.match(app, /MaximumChangeDebounceMilliseconds = 5000/);
    assert.match(app, /LiveTailDiagnosticIntervalMilliseconds = 30_000/);
    assert.match(
      collector,
      /WriteLiveTailDiagnosticIfDueAsync\(\)[\s\S]*Stopwatch\.GetElapsedTime\(previous\) < interval/,
    );
    assert.match(repository, /WalAutoCheckpointPages = 8192/);
    assert.match(repository, /PRAGMA wal_autocheckpoint=\{WalAutoCheckpointPages\}/);
  }],
  ["hidden startup defers OTel history scans and retention writes", () => {
    assert.match(
      app,
      /_otelRuntime\.StartAsync\([\s\S]*_lifetime\.Token,[\s\S]*loadHistoricalSummary: false\)/,
    );
    assert.match(
      app,
      /StartContentRetentionMaintenance\([\s\S]*TimeSpan\.FromMinutes\(2\)\)/,
    );
  }],
  ["tray click arbitration defers single click and cancels it on double click", () => {
    assert.match(tray, /Forms\.SystemInformation\.DoubleClickTime/);
    assert.match(tray, /RegisterSingleClick/);
    assert.match(tray, /RegisterDoubleClick/);
    assert.match(clickArbitrator, /CancelSingleForDoubleClick/);
    assert.match(clickArbitrator, /TryConsumeSingle/);
    assert.doesNotMatch(tray, /在浏览器中打开/);
    assert.match(tray, /打开完整仪表盘（浏览器）/);
  }],
  ["DPI and no-activate behavior are declared exactly once", () => {
    assert.match(manifest, />true\/pm<\/dpiAware>/);
    assert.match(manifest, />PerMonitorV2, PerMonitor<\/dpiAwareness>/);
    assert.doesNotMatch(appProject, /ApplicationHighDpiMode/);
    assert.doesNotMatch(appProject, /NoWarn[\s\S]*WFAC010/);
    assert.doesNotMatch(appProject, /<UseWindowsForms>/);
    assert.match(
      appProject,
      /FrameworkReference Include="Microsoft\.WindowsDesktop\.App\.WindowsForms"/,
    );
    assert.match(overlay, /ShowActivated = false/);
    assert.match(overlay, /NoActivateExtendedStyle = 0x08000000L/);
    assert.match(app, /_overlayWindow\.ShowWithoutActivation\(\)/);
  }],
  ["overlay keeps the primary and secondary quota readable", () => {
    assert.match(
      overlay,
      /ColumnDefinition \{ Width = new GridLength\(136\) \}/,
    );
    assert.match(overlay, /NativeQuotaSemantics\.FormatAllWindows\(quota\)/);
    assert.match(nativeBase, /100d - usedPercent\.Value/);
    assert.match(nativeBase, /% 剩余/);
    assert.match(overlay, /_quotaValue\.FontSize = windows\.Length <= 12 \? 20 : quota\.Windows\.Count > 2 \? 10 : 13;/);
    assert.match(overlay, /CreateMetricPanel\("项目 \/ 模型", 6\)/);
    assert.doesNotMatch(overlay, /最近项目 \/ 模型/);
  }],
  ["native close actions retain a 32 DIP target", () => {
    for (const source of [compact, overlay]) {
      assert.match(source, /Width = 32,[\s\S]*Height = 32,/);
    }
  }],
  ["settings writes are durable, versioned, recoverable, and forward-compatible", () => {
    assert.match(settings, /CurrentSchemaVersion = 2/);
    assert.match(settings, /\[JsonExtensionData\]/);
    assert.match(settingsStore, /FileOptions\.Asynchronous \| FileOptions\.WriteThrough/);
    assert.match(settingsStore, /Flush\(flushToDisk: true\)/);
    assert.match(settingsStore, /File\.Replace/);
    assert.match(settingsStore, /TryLoad\(backupPath/);
    assert.match(settingsStore, /_current = normalized/);
  }],
  ["quick look reuses memory, has a direct entrance and never activates on refresh", () => {
    assert.match(app, /_dashboardHost\.PeekQuickLook/);
    assert.match(compact, /NativeQuickLookPanel/);
    assert.match(compact, /Key\.Escape/);
    assert.match(compact, /Deactivated/);
    assert.match(overlay, /NativeQuickLookPanel/);
    assert.match(tray, /四家额度条/);
    assert.match(nativeBase, /RenderQuickLook\(_sampler\.PeekQuickLook\(\)\)/);
    assert.doesNotMatch(nativeBase.slice(nativeBase.indexOf("private async Task RefreshAsync")), /\bActivate\s*\(/);
    assert.doesNotMatch(desktopSources,/GetQuotaForecastAsync|GetQuotaHistoryAsync|GetOverviewSnapshotAsync/);
  }],
  ["visible native snapshots are fresh and failures retain stale evidence", () => {
    assert.match(
      nativeBase,
      /GetSnapshotAsync\(\s*_disposeCancellation\.Token,\s*TimeSpan\.FromMilliseconds\(1500\)\)/s,
    );
    assert.match(nativeSampler, /TimeSpan\? maximumAge = null/);
    assert.match(nativeBase, /_lastSuccessfulSnapshotAt = snapshot\.GeneratedAt/);
    assert.match(compact, /"数据陈旧 · 最后成功/);
    assert.match(overlay, /"数据陈旧 · /);
    for (const legacyLabel of [
      "CONTEXT",
      "WORKING SET",
      "STALE",
      "Primary",
      "Secondary",
      "App-server v2",
    ]) {
      assert.doesNotMatch(
        `${compact}\n${overlay}`,
        new RegExp(`"${legacyLabel.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}`),
      );
    }
  }],
  ["native desktop views depend only on the Core read model boundary", () => {
    assert.doesNotMatch(
      // NativeStrings reads two public label constants. Calls into the resolver remain forbidden.
      desktopSources.replace(/\bProjectIdentityResolver\.(?:UnknownSource|UnattributedDisplayName)\b/g, ""),
      /TokenScope\.Core\.Storage|TelemetryRepository|ProjectIdentityResolver/,
    );
    assert.match(
      nativeSampler,
      /namespace TokenScope\.Core\.Monitoring;[\s\S]*sealed record NativeTelemetrySnapshot/s,
    );
    assert.match(
      nativeSampler,
      /ProjectIdentityResolver\.Resolve\(\s*summary\.RecentRootProjectPath,\s*summary\.RecentRootSessionId \?\? "native-empty",\s*summary\.RecentRootProjectName\)/s,
    );
    assert.match(
      nativeSampler,
      /Volatile\.Write\(\s*ref _entry,\s*new NativeTelemetryCacheEntry\(snapshot, publishedAt\)\)/s,
    );
    assert.doesNotMatch(nativeSampler, /_cachedAt/);
  }],
  ["manual history replay includes active and archived Codex roots", () => {
    assert.match(
      app,
      /var sessionsRoot = _fixtureSources\?\.CodexSessionsRoot\s*\?\? sessionsRootOverride\s*\?\? CodexPathResolver\.GetSessionsRoot\(\);/s,
    );
    assert.match(
      app,
      /var archivedSessionsRoot = _fixtureSources\?\.CodexArchiveRoot\s*\?\? \(sessionsRootOverride is null\s*\? CodexPathResolver\.GetArchiveRoot\(\)\s*:\s*null\);/s,
    );
    assert.match(
      app,
      /runHistoryBackfillNow:\s*token\s*=>\s*RunHistoryBackfillNowAsync\(\s*sessionsRoot,\s*archivedSessionsRoot,\s*token\)/s,
    );
    assert.match(app, /archivedSessionsRoot is not null[\s\S]*Directory\.Exists\(archivedSessionsRoot\)/);
    assert.doesNotMatch(app, /RunDeferredStartupAccountingDiagnosticAsync/);
  }],
];

const failures = [];
for (const [name, run] of specs) {
  try {
    run();
    console.log(`PASS ${name}`);
  } catch (error) {
    failures.push(`${name}: ${error.message}`);
    console.error(`FAIL ${name}`);
    console.error(error);
  }
}

console.log(
  `RESULT total=${specs.length} passed=${specs.length - failures.length} failed=${failures.length}`,
);
if (failures.length > 0) process.exitCode = 1;
