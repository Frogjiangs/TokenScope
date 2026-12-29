import { formatTokens as tokenAmount } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { quotaHistoryHasGap } from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";
import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { readFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { runInNewContext } from "node:vm";

const root = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "..",
  "..",
);
const webRoot = path.join(root, "src", "TokenScope.App", "wwwroot");
const [
  html,
  js,
  css,
  host,
  settings,
  app,
  dashboardWindow,
  trayIcon,
  nativeTelemetry,
  nativeSampler,
  nativeCompact,
  nativeOverlay,
  nativeTelemetryRepository,
  dashboardSnapshots,
  dashboardSnapshotRepository,
  quotaModels,
  usageCapacityRepository,
  apiRateCard,
  repository,
] = await Promise.all([
  readFile(path.join(webRoot, "index.html"), "utf8"),
  readFile(path.join(webRoot, "app.js"), "utf8"),
  readFile(path.join(webRoot, "styles.css"), "utf8"),
  readFile(
    path.join(root, "src", "TokenScope.Core", "Hosting", "LocalDashboardHost.cs"),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.Core", "Configuration", "TokenScopeSettings.cs"),
    "utf8",
  ),
  readFile(path.join(root, "src", "TokenScope.App", "App.xaml.cs"), "utf8"),
  readFile(
    path.join(root, "src", "TokenScope.App", "Desktop", "DashboardWindow.cs"),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.App", "Desktop", "TrayIconController.cs"),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.App", "Desktop", "NativeTelemetryWindowBase.cs"),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.Core", "Monitoring", "NativeTelemetrySampler.cs"),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.App", "Desktop", "NativeCompactWindow.cs"),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.App", "Desktop", "NativeOverlayWindow.cs"),
    "utf8",
  ),
  readFile(
    path.join(
      root,
      "src",
      "TokenScope.Core",
      "Storage",
      "TelemetryRepository.NativeTelemetry.cs",
    ),
    "utf8",
  ),
  readFile(
    path.join(
      root,
      "src",
      "TokenScope.Core",
      "Monitoring",
      "DashboardSnapshotProvider.cs",
    ),
    "utf8",
  ),
  readFile(
    path.join(
      root,
      "src",
      "TokenScope.Core",
      "Storage",
      "TelemetryRepository.DashboardSnapshot.cs",
    ),
    "utf8",
  ),
  readFile(
    path.join(root, "src", "TokenScope.Core", "Domain", "QuotaModels.cs"),
    "utf8",
  ),
  readFile(
    path.join(
      root,
      "src",
      "TokenScope.Core",
      "Storage",
      "TelemetryRepository.UsageCapacity.cs",
    ),
    "utf8",
  ),
  readFile(
    path.join(
      root,
      "src",
      "TokenScope.Core",
      "Accounting",
      "OpenAiApiStandardRateCard.cs",
    ),
    "utf8",
  ),
  readFile(
    path.join(
      root,
      "src",
      "TokenScope.Core",
      "Storage",
      "TelemetryRepository.cs",
    ),
    "utf8",
  ),
]).then(files => files.map(text => text.replace(/\r\n/g, "\n")));
const providers = await readFile(path.join(webRoot, "providers.js"), "utf8");

const specs = [
  ["C3: summary, quota and model forecast remain in basic view", () => {
    const sections = [...html.matchAll(/<section\b[^>]*>/g)].map(m=>m[0]);
    for (const id of ["usage-summary","quota","runway-analytics"]) {
      const cards = sections.filter(tag=>tag.includes('data-card-id="' + id + '"'));
      assert.equal(cards.length,1,id+" needs one dashboard card");
      assert.doesNotMatch(cards[0],/data-display-tier\s*=\s*["']?advanced\b/i,id+" must remain in basic view");
    }
  }],
  ["fragment token is consumed and removed from the visible URL", () => {
    assert.match(js, /fragment\.get\("token"\)/);
    assert.doesNotMatch(js, /query\.get\("token"\)/);
    assert.match(js, /history\.replaceState/);
  }],
  ["API auth remains header-only and SSE remains fetch-based", () => {
    assert.match(js, /"X-TokenScope-Token": token/);
    assert.match(js, /fetch\("\/api\/v1\/events"/);
    assert.doesNotMatch(js, /new\s+EventSource\s*\(/);
  }],
  ["web refreshes are paced and hidden advanced cards stay cold", () => {
    assert.match(js, /const telemetryRefreshMinimumMilliseconds = 10000;/);
    assert.match(
      js,
      /const auxiliaryRefreshMilliseconds = Object\.freeze\(\{\s*visible: 60000,\s*hidden: 120000,\s*\}\);/s,
    );
    assert.match(
      js,
      /const advancedAnalyticsRefreshMilliseconds = Object\.freeze\(\{\s*active: 30000,\s*idle: 120000,\s*\}\);/s,
    );
    assert.match(
      js,
      /const telemetrySliceRefreshMilliseconds = Object\.freeze\(\{\s*history: 15000,\s*advanced: 15000,\s*quota: 60000,\s*\}\);/s,
    );
    assert.match(
      js,
      /function requestTelemetryRefresh\(\)[\s\S]*markTelemetrySlicesDirty\(\)/,
    );
    assert.match(
      js,
      /function scheduleTelemetrySliceRefresh\(\)[\s\S]*refreshHistorySeriesOnly[\s\S]*refreshAdvancedAnalytics[\s\S]*refreshQuotaHistory/,
    );
    const sliceSchedulerStart = js.indexOf("function scheduleTelemetrySliceRefresh");
    const sliceSchedulerEnd = js.indexOf("\nfunction stopPageActivity", sliceSchedulerStart);
    const sliceSchedulerSource = js.slice(sliceSchedulerStart, sliceSchedulerEnd);
    assert.match(
      sliceSchedulerSource,
      /runIfDue\(\s*"history",\s*dashboardCardIsVisible\("history"\),\s*refreshHistorySeriesOnly,\s*\)/s,
    );
    assert.doesNotMatch(
      sliceSchedulerSource,
      /runIfDue\(\s*"history"[\s\S]*?refreshAuxiliary/s,
      "The 15-second history slice must not refetch usage, capacity, and sessions.",
    );
    assert.match(
      js,
      /const eventReconnectDelaysMilliseconds = Object\.freeze\(\[\s*5000,\s*10000,\s*20000,\s*30000,\s*\]\);/s,
    );
    const cardVisibilityStart = js.indexOf("function dashboardCardIsVisible");
    const cardVisibilityEnd = js.indexOf(
      "\nasync function refresh(",
      cardVisibilityStart,
    );
    let visibleRectCount = 0;
    const cardVisibilityContext = {
      state: {},
      CSS: { escape: value => value },
      $: () => ({
        classList: { contains: () => false },
        getClientRects: () => ({ length: visibleRectCount }),
      }),
      getComputedStyle: () => ({ display: "block" }),
      result: null,
    };
    runInNewContext(
      `${js.slice(cardVisibilityStart, cardVisibilityEnd)}
      result = [dashboardCardIsVisible("sessions")];`,
      cardVisibilityContext,
    );
    visibleRectCount = 1;
    runInNewContext(
      `${js.slice(cardVisibilityStart, cardVisibilityEnd)}
      result.push(dashboardCardIsVisible("sessions"));`,
      cardVisibilityContext,
    );
    assert.deepEqual(
      [...cardVisibilityContext.result],
      [false, true],
      "A card hidden by an ancestor (including overlay) must stay cold.",
    );
    assert.match(
      js,
      /elapsed >= telemetryRefreshMinimumMilliseconds[\s\S]*telemetryRefreshMinimumMilliseconds - elapsed/,
    );
    assert.match(
      js,
      /finally \{[\s\S]*state\.loading = false;[\s\S]*state\.lastTelemetryRefresh = Date\.now\(\);[\s\S]*clearTimeout\(state\.telemetryRefreshTimer\);[\s\S]*state\.telemetryRefreshTimer = null;[\s\S]*scheduleRefresh\(\);\s*\}/,
      "live refresh cooldown must start after the previous query completes",
    );
    assert.match(
      js,
      /const lastAuxiliaryActivity = Math\.max\(\s*state\.lastAuxiliaryRefresh,\s*state\.lastAuxiliaryAttempt,\s*\);[\s\S]*Date\.now\(\) - lastAuxiliaryActivity >= \([\s\S]*auxiliaryRefreshMilliseconds\.hidden[\s\S]*auxiliaryRefreshMilliseconds\.visible/,
      "historical and catalog recovery reads must not run on every live refresh",
    );
    assert.match(
      js,
      /state\.auxiliaryLoading = true;\s*state\.lastAuxiliaryAttempt = Date\.now\(\);/,
      "a slow auxiliary attempt must back off live-loop retries before it finishes",
    );
    const liveRefreshStart = js.indexOf("async function refresh({");
    const auxiliaryRefreshStart = js.indexOf(
      "async function refreshAuxiliary",
      liveRefreshStart,
    );
    const liveRefreshSource = js.slice(liveRefreshStart, auxiliaryRefreshStart);
    assert.match(
      liveRefreshSource,
      /if \(state\.refreshQueued[\s\S]*queuedForceAuxiliary[\s\S]*queueMicrotask\(\(\) => void refresh\(\{[\s\S]*forceAuxiliary: queuedForceAuxiliary/,
    );
    assert.doesNotMatch(
      liveRefreshSource,
      /state\.refreshQueued[\s\S]*refresh\(\{ forceAuxiliary: true \}\)/,
      "A queued live retry must not force another full auxiliary generation.",
    );
    assert.match(
      js,
      /function dashboardCardIsVisible\(cardId\)[\s\S]*!card\.classList\.contains\("layout-hidden"\)/,
    );
    assert.match(
      js,
      /function advancedAnalyticsCardIsVisible\(cardId\)[\s\S]*return dashboardCardIsVisible\(cardId\);/,
    );
    assert.match(
      js,
      /const quotaVisible = advancedAnalyticsCardIsVisible\("quota-history"\);[\s\S]*if \(!visibleCards\.flow && !visibleCards\.runway && !quotaVisible\) return;/,
    );
    assert.match(
      js,
      /visibleCards\.flow \? api\(flowPath\) : Promise\.resolve\(null\)/,
    );
    assert.match(
      js,
      /visibleCards\.runway \? api\(runwayPath\) : Promise\.resolve\(null\)/,
    );
    assert.match(
      js,
      /if \(visibleCards\.flow && currentVisibleCards\.flow\)[\s\S]*renderAdvancedTokenFlow\(\)/,
    );
    assert.match(
      js,
      /if \(visibleCards\.runway && currentVisibleCards\.runway\)[\s\S]*renderAdvancedRunway\(\)/,
    );
    assert.match(
      js,
      /Math\.floor\(Math\.random\(\) \* eventReconnectJitterMilliseconds\)/,
    );
    assert.match(
      js,
      /if \(!response\.ok \|\| !response\.body\)[\s\S]*state\.eventReconnectAttempt = 0;/,
    );
  }],
  ["page lifecycle pauses hidden polling without poisoning in-flight reads", () => {
    assert.match(js, /pageRequestController: new AbortController\(\)/);
    assert.match(
      js,
      /function combineApiRequestSignals\(includePageSignal, \.\.\.externalSignals\)[\s\S]*includePageSignal \? state\.pageRequestController\?\.signal : null/,
    );
    assert.match(
      js,
      /signal: externalSignal,[\s\S]*timeoutMilliseconds: requestedTimeoutMilliseconds,[\s\S]*pageScoped = true,[\s\S]*\.\.\.requestOptions/s,
    );
    assert.match(js, /signal: requestSignals\.signal/);
    assert.match(
      js,
      /finally \{\s*clearTimeout\(timeoutHandle\);\s*markReading\(blocks, -1\);\s*requestSignals\.dispose\(\);\s*\}/s,
    );
    assert.match(
      js,
      /function abortPageApiRequests\(\)[\s\S]*state\.pageRequestController\?\.abort\(\)/,
    );
    assert.match(
      js,
      /function renewPageRequestController\(\)[\s\S]*!state\.pageRequestController\.signal\.aborted[\s\S]*state\.pageRequestController = new AbortController\(\)/,
    );
    assert.match(
      js,
      /if \(document\.hidden\) \{\s*\/\/[\s\S]*stopPageActivity\(\);\s*writeLastGoodDashboardSlices\(\);\s*\} else \{/,
    );
    assert.match(
      js,
      /beforeunload"[\s\S]*stopPageActivity\(\{ abortRequests: true \}\)/,
    );
    assert.match(
      js,
      /visibilitychange"[\s\S]*else \{[\s\S]*prepareSlowAnalyticsForVisibleResume\(\);[\s\S]*resumeDashboardFromForeground\(\);/,
    );
    const visibleResumeStart = js.indexOf(
      "function prepareSlowAnalyticsForVisibleResume",
    );
    const visibleResumeEnd = js.indexOf(
      "async function refreshLowPriorityAuxiliary",
      visibleResumeStart,
    );
    const visibleResumeSource = js.slice(visibleResumeStart, visibleResumeEnd);
    assert.match(
      visibleResumeSource,
      /usageAnalyticsValidatedRequestKey[\s\S]*!state\.usageAnalyticsError[\s\S]*usageAnalyticsLastAutomaticAttempt = 0/,
    );
    assert.match(
      visibleResumeSource,
      /contentAnalyticsValidatedRequestKey[\s\S]*!state\.contentAnalyticsError[\s\S]*contentAnalyticsLastAutomaticAttempt = 0/,
    );
    const visibleResumeContext = {
      state: {
        usageAnalyticsValidatedRequestKey: "usage-key",
        usageAnalyticsLastAutomaticAttempt: 123,
        usageAnalyticsError: null,
        contentAnalyticsValidatedRequestKey: "content-key",
        contentAnalyticsLastAutomaticAttempt: 456,
        contentAnalyticsError: "real timeout",
      },
    };
    runInNewContext(
      `${visibleResumeSource}\nprepareSlowAnalyticsForVisibleResume();`,
      visibleResumeContext,
    );
    assert.equal(visibleResumeContext.state.usageAnalyticsValidatedRequestKey, null);
    assert.equal(visibleResumeContext.state.usageAnalyticsLastAutomaticAttempt, 0);
    assert.equal(
      visibleResumeContext.state.contentAnalyticsValidatedRequestKey,
      "content-key",
    );
    assert.equal(visibleResumeContext.state.contentAnalyticsLastAutomaticAttempt, 456);
    assert.match(js, /sessionCatalogRevision: 0,/);
    assert.match(
      js,
      /catalogRevision = \+\+state\.sessionCatalogRevision;[\s\S]*catalogRevision !== state\.sessionCatalogRevision/s,
    );
    assert.match(js, /auxiliarySliceLastAttempt:[\s\S]*usageSummary:[\s\S]*usageCapacity:[\s\S]*sessionCatalog:/s);
    assert.match(js, /function auxiliarySliceIsDue\([\s\S]*auxiliarySliceRefreshMilliseconds\[slice\][\s\S]*lastAttempt[\s\S]*lastSuccess/s);
    assert.match(js, /state\.auxiliaryRefreshQueuedForce \|\|= force;/);
    assert.match(
      js,
      /catalogRevision !== null[\s\S]*catalogRevision === state\.sessionCatalogRevision[\s\S]*state\.sessionCatalogLoading = false;/s,
    );
    assert.match(
      js,
      /scheduleLowPriorityAuxiliary\(\s*requestedUsageAnalyticsPath,[\s\S]*?3000\s*:\s*0/s,
    );
    const lowPriorityStart = js.indexOf("async function refreshLowPriorityAuxiliary");
    const lowPriorityEnd = js.indexOf("async function refreshSelectedHistory", lowPriorityStart);
    assert.ok(lowPriorityStart >= 0 && lowPriorityEnd > lowPriorityStart);
    assert.doesNotMatch(
      js.slice(lowPriorityStart, lowPriorityEnd),
      /lastAuxiliaryRefresh\s*=/,
      "Low-priority successes must not delay retry of a failed catalog or usage summary.",
    );
  }],
  ["foreground commit refreshes the visible usage summary even inside its normal cadence", async () => {
    const start = js.indexOf("async function refreshForegroundVisibleSlices");
    const end = js.indexOf("async function runForegroundTelemetryCatchUp", start);
    const helperStart = js.indexOf("function acceptUsageSummary(");
    const helperSource = helperStart >= 0 ? js.slice(helperStart, start) : "";
    const context = {
      document: { hidden: false }, token: "local-test-token",
      state: {
        usageSummary: { marker: "pre-commit" }, cacheProvenance: {},
        lastAuxiliaryRefresh: Date.now(), lastAuxiliaryAttempt: Date.now(),
        auxiliarySliceLastAttempt: {}, auxiliarySliceLastSuccess: {},
      },
      auxiliaryRefreshMilliseconds: { visible: 60000 },
      dashboardCardIsVisible: card => card === "usage-summary",
      api: async route => {
        assert.equal(route, "/api/v1/usage/summary");
        return { marker: "post-commit", generatedAt: new Date().toISOString() };
      },
      recentLedger: {}, saveLastGoodDashboardSlice: () => {}, window: { dispatchEvent() {} }, Event,
      usageAnalyticsSnapshotDate: value => value?.generatedAt ? new Date(value.generatedAt) : null,
      apiRequestWasAborted: () => false,
      refreshHistorySeriesOnly: async () => {}, refreshAdvancedAnalytics: async () => {},
      refreshQuotaHistory: async () => {}, acknowledgeTelemetrySliceRefreshes: () => {},
    };
    await runInNewContext(`${helperSource}\n${js.slice(start, end)}\nrefreshForegroundVisibleSlices({includeAuxiliary:false});`, context);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(context.state.usageSummary.marker, "post-commit", "The API can be fresh after a hidden append while the visible summary still shows its pre-commit value.");
  }],
  ["foreground commit releases the post-commit slices before a slow process sample", async () => {
    const start = js.indexOf("async function refresh({");
    const end = js.indexOf("async function refreshAuxiliary(", start);
    let finishProcesses, finishCommit;
    const state = {loading:false, refreshRevision:0, cacheProvenance:{}, telemetrySliceDirty:{}};
    const launched = [];
    const context = {
      state, token:"local-test-token", document:{hidden:false}, AbortController,
      api: path => {
        launched.push(path);
        return path === "/api/v1/processes" ? new Promise(ok => { finishProcesses=ok; })
          : new Promise(ok => { finishCommit=ok; });
      },
      renderStaleDashboardBlocker(){}, renderLiveOverview(){}, renderProcesses(){},
      saveLastGoodDashboardSlice(){}, scheduleTelemetrySliceRefresh(){}, scheduleRefresh(){},
      dashboardCardIsVisible:()=>false, clearTimeout,
    };
    const refresh = runInNewContext(js.slice(start, end)+"\nrefresh", context);
    let ready = false;
    const work = refresh({foreground:true, deferAuxiliary:true}).then(()=>{ready=true;});
    assert.deepEqual(launched,["/api/v1/live/foreground-refresh","/api/v1/processes"]);
    assert.equal(ready,false);
    finishCommit({codex:{}});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(ready,true,"A slow process sample blocked the committed ledger read.");
    assert.equal(state.processes,undefined);
    finishProcesses({count:1});
    await work;
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(state.processes.count,1,"The separate process response was lost.");
  }],
  ["ordinary live polling recovers the visible history curve without SSE", async () => {
    const start = js.indexOf("async function refresh({");
    const end = js.indexOf("async function refreshAuxiliary", start);
    const timerStart = js.indexOf("function scheduleTelemetrySliceRefresh()");
    const timerEnd = js.indexOf("function stopPageActivity", timerStart);
    const clock = { now: 1_000_000 };
    const timers = new Map();
    let timerId = 0;
    let historyReads = 0;
    const context = {
      document: { hidden: false },
      token: "local-test-token",
      AbortController,
      Date: class extends Date { static now() { return clock.now; } },
      auxiliaryRefreshMilliseconds: { visible: 60000, hidden: 120000 },
      telemetrySliceRefreshMilliseconds: { history: 15000, advanced: 15000, quota: 60000 },
      state: {
        loading: false, refreshRevision: 0, refreshQueued: false,
        lastAuxiliaryRefresh: clock.now, lastAuxiliaryAttempt: clock.now,
        cacheProvenance: {},
        telemetrySliceDirty: { history: false, advanced: false, quota: false },
        lastTelemetrySliceRefresh: { history: clock.now, advanced: clock.now, quota: clock.now },
      },
      api: async request => request === "/api/v1/live" ? { codex: { activeSessionCount: 1 } } : {},
      renderStaleDashboardBlocker: () => {}, renderLiveOverview: () => {}, renderProcesses: () => {},
      saveLastGoodDashboardSlice: () => {}, scheduleRefresh: () => {},
      dashboardCardIsVisible: card => card === "history",
      advancedAnalyticsCardIsVisible: () => false,
      refreshHistorySeriesOnly: async () => { historyReads++; },
      refreshAdvancedAnalytics: async () => {}, refreshQuotaHistory: async () => {},
      setTimeout: (callback, delay) => { const id = ++timerId; timers.set(id, { callback, delay }); return id; },
      clearTimeout: id => timers.delete(id),
    };
    await runInNewContext(`${js.slice(timerStart, timerEnd)}\n${js.slice(start, end)}\nrefresh();`, context);
    assert.equal(timers.size, 1, "A successful live recovery poll must schedule visible history even if no SSE event arrives.");
    const timer = [...timers.values()][0];
    assert.equal(timer.delay, 15000, "Recovery must retain the existing curve cooldown.");
    assert.equal(historyReads, 0, "Recovery cannot bypass the curve cooldown.");
    timers.clear();
    clock.now += timer.delay;
    timer.callback();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(historyReads, 1, "The recovery timer did not read the curve.");
    assert.equal(timers.size, 0, "One recovery poll must not create an unbounded graph loop.");
  }],
  ["heavy auxiliary slices keep independent snapshot-aged cadences", () => {
    assert.match(
      js,
      /const generatedAt = usageAnalyticsSnapshotDate\(value\);[\s\S]*state\.auxiliarySliceLastSuccess\[slice\] = generatedAt[\s\S]*Math\.min\(Date\.now\(\), generatedAt\.getTime\(\)\)/,
      "A server-cache hit must not reset the full freshness interval.",
    );
    const helperStart = js.indexOf("function auxiliarySliceIsDue");
    const helperEnd = js.indexOf("\nfunction formatBytes", helperStart);
    assert.ok(helperStart >= 0 && helperEnd > helperStart);
    const context = {
      auxiliaryRefreshMilliseconds: { visible: 60000 },
      auxiliarySliceRefreshMilliseconds: {
        usageSummary: 5 * 60000,
        usageCapacity: 15 * 60000,
        sessionCatalog: 10 * 60000,
      },
      state: {
        auxiliarySliceLastAttempt: {
          usageSummary: 0,
          usageCapacity: 0,
          sessionCatalog: 0,
        },
        auxiliarySliceLastSuccess: {
          usageSummary: 0,
          usageCapacity: 0,
          sessionCatalog: 0,
        },
      },
      result: null,
    };
    runInNewContext(
      `${js.slice(helperStart, helperEnd)}
      const base = 1_000_000;
      result = {
        cold: auxiliarySliceIsDue("usageSummary", base),
        forced: auxiliarySliceIsDue("usageCapacity", base, true),
      };
      state.auxiliarySliceLastAttempt.usageSummary = base;
      result.failedBeforeRetry = auxiliarySliceIsDue(
        "usageSummary", base + 59_999,
      );
      result.failedAtRetry = auxiliarySliceIsDue(
        "usageSummary", base + 60_000,
      );
      state.auxiliarySliceLastSuccess = {
        usageSummary: base,
        usageCapacity: base,
        sessionCatalog: base,
      };
      state.auxiliarySliceLastAttempt = {
        usageSummary: base,
        usageCapacity: base,
        sessionCatalog: base,
      };
      result.summaryBefore = auxiliarySliceIsDue(
        "usageSummary", base + 5 * 60_000 - 1,
      );
      result.summaryAt = auxiliarySliceIsDue(
        "usageSummary", base + 5 * 60_000,
      );
      result.catalogAt = auxiliarySliceIsDue(
        "sessionCatalog", base + 10 * 60_000,
      );
      result.capacityBefore = auxiliarySliceIsDue(
        "usageCapacity", base + 15 * 60_000 - 1,
      );
      result.capacityAt = auxiliarySliceIsDue(
        "usageCapacity", base + 15 * 60_000,
      );
      state.auxiliarySliceLastSuccess.usageSummary = base - 4 * 60_000;
      state.auxiliarySliceLastAttempt.usageSummary = base;
      state.auxiliarySliceLastSuccess.usageCapacity = base - 14 * 60_000;
      state.auxiliarySliceLastAttempt.usageCapacity = base;
      result.cachedSummaryBeforeRetry = auxiliarySliceIsDue(
        "usageSummary", base + 59_999,
      );
      result.cachedSummaryAtRetry = auxiliarySliceIsDue(
        "usageSummary", base + 60_000,
      );
      result.cachedCapacityAtRetry = auxiliarySliceIsDue(
        "usageCapacity", base + 60_000,
      );`,
      context,
    );
    assert.deepEqual(
      { ...context.result },
      {
        cold: true,
        forced: true,
        failedBeforeRetry: false,
        failedAtRetry: true,
        summaryBefore: false,
        summaryAt: true,
        catalogAt: true,
        capacityBefore: false,
        capacityAt: true,
        cachedSummaryBeforeRetry: false,
        cachedSummaryAtRetry: true,
        cachedCapacityAtRetry: true,
      },
    );
  }],
  ["API timeout releases a never-settling request with a distinct failure", async () => {
    const apiStart = js.indexOf("function combineApiRequestSignals");
    const apiEnd = js.indexOf("\nfunction apiRequestWasAborted", apiStart);
    assert.ok(apiStart >= 0 && apiEnd > apiStart, "API helpers could not be isolated.");
    const apiSource = js.slice(apiStart, apiEnd);
    const timers = new Map();
    let nextTimer = 0;
    let clearedTimer = null;
    const context = {
      AbortController,
      apiRequestTimeoutMilliseconds: 30000,
      token: "local-test-token",
      state: { pageRequestController: new AbortController() },
      setTimeout: handler => {
        const handle = ++nextTimer;
        timers.set(handle, handler);
        return handle;
      },
      clearTimeout: handle => {
        clearedTimer = handle;
        timers.delete(handle);
      },
      fetch: (_path, options) => new Promise((resolve, reject) => {
        const rejectFromAbort = () => reject(options.signal.reason);
        if (options.signal.aborted) rejectFromAbort();
        else options.signal.addEventListener("abort", rejectFromAbort, { once: true });
      }),
      fireTimeouts: () => {
        for (const handler of [...timers.values()]) handler();
      },
      result: null,
    };
    await runInNewContext(
      `${apiSource}\n(async () => {
        const pending = api("/api/v1/never", { timeoutMilliseconds: 1000 });
        fireTimeouts();
        try {
          await pending;
          result = { settled: false };
        } catch (error) {
          result = {
            settled: true,
            name: error.name,
            code: error.code,
            message: error.message,
          };
        }
      })()`,
      context,
    );
    assert.deepEqual(
      { ...context.result },
      {
        settled: true,
        name: "TimeoutError",
        code: "api_timeout",
        message: "本地数据请求超过 1 秒未完成",
      },
    );
    assert.equal(clearedTimer, 1, "The API deadline timer was not released.");
  }],
  ["foreground slices and hidden-visible recovery cannot retain an old lock", async () => {
    const visibleStart = js.indexOf("async function refreshForegroundVisibleSlices");
    const catchUpStart = js.indexOf(
      "\nasync function runForegroundTelemetryCatchUp",
      visibleStart,
    );
    const foregroundStart = js.indexOf("async function runForegroundRefresh", catchUpStart);
    const resumeStart = js.indexOf("function resumeDashboardFromForeground", foregroundStart);
    const visibilityStart = js.indexOf(
      "\ndocument.addEventListener(\"visibilitychange\"",
      resumeStart,
    );
    assert.ok(
      visibleStart >= 0
        && catchUpStart > visibleStart
        && foregroundStart > catchUpStart
        && resumeStart > foregroundStart
        && visibilityStart > resumeStart,
      "Foreground lifecycle helpers could not be isolated.",
    );

    let auxiliaryCalls = 0;
    let acknowledgements = 0;
    const visibleContext = {
      document: { hidden: false },
      token: "local-test-token",
      state: {
        lastAuxiliaryRefresh: 1,
        auxiliaryHistoryRevision: 0,
        auxiliaryRefreshQueuedIncludeHistory: false,
      },
      dashboardCardIsVisible: cardId => cardId === "history",
      refreshHistorySeriesOnly: () => Promise.resolve(),
      refreshAuxiliary: () => {
        auxiliaryCalls++;
        return new Promise(() => {});
      },
      refreshAdvancedAnalytics: () => Promise.resolve(),
      refreshQuotaHistory: () => Promise.resolve(),
      acknowledgeTelemetrySliceRefreshes: () => { acknowledgements++; },
      result: null,
    };
    await runInNewContext(
      `${js.slice(visibleStart, catchUpStart)}\n(async () => {
        await refreshForegroundVisibleSlices();
        result = true;
      })()`,
      visibleContext,
    );
    assert.equal(visibleContext.result, true);
    assert.equal(auxiliaryCalls, 1);
    assert.equal(acknowledgements, 1);

    let firstSliceRelease = null;
    let sliceCalls = 0;
    let abortCalls = 0;
    const foregroundContext = {
      document: { hidden: false },
      token: "local-test-token",
      state: {
        foregroundRefreshRunning: false,
        foregroundRefreshQueued: false,
        foregroundTelemetryCatchUpArmed: false,
        foregroundTelemetryCatchUpQueued: false,
      },
      abortPageApiRequests: () => {
        abortCalls++;
        firstSliceRelease?.();
        firstSliceRelease = null;
      },
      renewPageRequestController: () => {},
      connectEvents: () => {},
      refresh: () => Promise.resolve(),
      refreshForegroundVisibleSlices: () => {
        sliceCalls++;
        if (sliceCalls !== 1) return Promise.resolve();
        return new Promise(resolve => { firstSliceRelease = resolve; });
      },
      runForegroundTelemetryCatchUp: () => {},
      queueMicrotask,
      result: null,
    };
    await runInNewContext(
      `${js.slice(foregroundStart, resumeStart)}\n(async () => {
        const first = runForegroundRefresh();
        await Promise.resolve();
        await Promise.resolve();
        await runForegroundRefresh();
        await first;
        result = {
          running: state.foregroundRefreshRunning,
          queued: state.foregroundRefreshQueued,
        };
      })()`,
      foregroundContext,
    );
    assert.deepEqual(
      { ...foregroundContext.result },
      { running: false, queued: false },
    );
    assert.ok(abortCalls >= 2, "The superseded foreground generation was not aborted.");
    assert.ok(sliceCalls >= 3, "The queued foreground generation did not run.");

    let visibleAbortCalls = 0;
    const resumeContext = {
      document: { hidden: false },
      token: "local-test-token",
      state: {
        foregroundRefreshRunning: true,
        foregroundRefreshQueued: false,
      },
      abortPageApiRequests: () => { visibleAbortCalls++; },
      Date,
      clearTimeout: () => {},
      setTimeout: () => 1,
      scheduleSlowAnalyticsAgeRefresh: () => {},
      scheduleSessionTitleRefresh: () => {},
      runForegroundRefresh: () => {},
    };
    runInNewContext(js.slice(resumeStart, visibilityStart), resumeContext);
    resumeContext.resumeDashboardFromForeground();
    assert.equal(resumeContext.state.foregroundRefreshQueued, true);
    assert.equal(visibleAbortCalls, 1, "Visible resume did not cancel the old page generation.");
  }],
  ["visible content analytics use POST while the standalone message search surface stays removed", () => {
    assert.match(js, /api\("\/api\/v1\/analytics\/content",\s*\{\s*method:\s*"POST"/s);
    assert.match(js, /keywords:\s*null/);
    assert.doesNotMatch(html, /data-card-id="search"|id="search-form"/);
    assert.doesNotMatch(html, /content-keyword-form|content-keyword-input|content-keyword-summary|关键词计数/);
    assert.doesNotMatch(js, /contentKeywords|content-keyword-form|content-keyword-input|content-keyword-summary/);
    assert.match(html, /保存消息正文（数据治理）/);
    assert.match(html, /界面不提供提示词或响应搜索/);
    assert.doesNotMatch(js, /api\("\/api\/v1\/messages\/search"/);
    assert.doesNotMatch(js, /messages\/search\?q=/);
    assert.doesNotMatch(js, /analytics\/content\?keywords=/);
    assert.match(host, /MapPost\(\s*"\/api\/v1\/messages\/search"/s);
    assert.match(host, /MapPost\(\s*"\/api\/v1\/analytics\/content"/s);
  }],
  ["all API responses are private and non-cacheable", () => {
    assert.match(host, /StartsWithSegments\("\/api"\)/);
    assert.match(host, /CacheControl\s*=\s*"no-store, private"/);
  }],
  ["live reuses the single-flight usage summary instead of rescanning the full ledger", async () => {
    assert.match(host, /GetCachedLiveOverviewAsync/);
    assert.match(host, /MapGet\("\/api\/v1\/live"[\s\S]*?GetCachedLiveOverviewForApiAsync/s);
    assert.match(host, /GetCachedHeavyOverviewAsync/);
    assert.match(js, /foreground \? "\/api\/v1\/live\/foreground-refresh" : "\/api\/v1\/live"/);
    assert.doesNotMatch(
      js.slice(js.indexOf("async function refresh("), js.indexOf("async function refreshAuxiliary(")),
      /api\("\/api\/v1\/overview"\)/,
    );
    assert.match(
      dashboardSnapshots,
      /DefaultCacheLifetime\s*=\s*\n?\s*TimeSpan\.FromSeconds\(5\)/,
    );
    assert.match(
      host,
      /GetCachedLiveOverviewAsync[\s\S]*?_repository\.GetDashboardLiveSnapshotAsync\([\s\S]*?includeDerivedTitles[\s\S]*?withTotals: false/s,
    );
    assert.match(host, /"\/api\/v1\/usage\/summary",[\s\S]*?_repository\.GetRecentLedgerAsync\(DateTimeOffset\.UtcNow, token\)/);
    assert.doesNotMatch(
      host.slice(
        host.indexOf("private async Task<DashboardLiveSnapshot> GetCachedLiveOverviewAsync"),
        host.indexOf("private async Task<SessionCatalogPage> GetSessionCatalogForApiAsync"),
      ),
      /_dashboardSnapshots\.GetSnapshotAsync/,
    );
    assert.match(host, /UsageCapacityCacheLifetime\s*=\s*TimeSpan\.FromSeconds\(60\)/);
    const capacityCache = host.match(/private async Task<UsageCapacityEstimateSnapshot> GetCachedUsageCapacityAsync\([\s\S]*?\n    \}/)?.[0];
    assert.ok(capacityCache, "Missing capacity cache path.");
    const validHit = /_usageCapacityPublishedGeneration\)\s*== generation\s*&& Stopwatch\.GetElapsedTime\(cachedAt\)\s*< UsageCapacityCacheLifetime\s*&& FindForecast\(requested\)\?\.GeneratedAt == cached\.GeneratedAt\)\s*\{\s*return cached;/;
    const cacheReads = capacityCache.split("await _usageCapacityCacheGate.WaitAsync(cancellationToken);");
    assert.equal(cacheReads.length, 2, "Capacity reads must coalesce behind a single gate.");
    for (const read of cacheReads) assert.match(read, validHit, "Both reads must check the generation, 60-second TTL and current forecast origin.");
    assert.match(capacityCache, /TelemetryRepository\.GetUsageCapacityEstimate\(\s*await GetQuotaForecastAsync\(cancellationToken\)\)/);
    assert.match(host, /SessionCatalogCacheLifetime\s*=\s*\n?\s*TimeSpan\.FromMinutes\(10\)/);
    const usageAnalyticsCacheStart = host.indexOf(
      "private async Task<UsageAnalyticsSnapshot> GetCachedUsageAnalyticsAsync",
    );
    const usageAnalyticsCacheEnd = host.indexOf(
      "Task<UsageCapacityEstimateSnapshot> GetCachedUsageCapacityAsync",
      usageAnalyticsCacheStart,
    );
    assert.ok(usageAnalyticsCacheStart >= 0 && usageAnalyticsCacheEnd > usageAnalyticsCacheStart);
    assert.doesNotMatch(
      host.slice(usageAnalyticsCacheStart, usageAnalyticsCacheEnd),
      /CacheLifetime|Stopwatch\.GetElapsedTime/,
      "Heavy usage attribution must not cold-expire on a fixed timer while the dashboard is active.",
    );
    const contentAnalyticsCacheStart = host.indexOf(
      "private async Task<ContentAnalyticsSnapshot> GetCachedContentAnalyticsAsync",
    );
    assert.doesNotMatch(
      host.slice(contentAnalyticsCacheStart, usageAnalyticsCacheStart),
      /CacheLifetime|Stopwatch\.GetElapsedTime/,
      "Heavy content analytics must not cold-expire on a fixed timer while the dashboard is active.",
    );
    const contentCacheSource = host.slice(
      contentAnalyticsCacheStart,
      usageAnalyticsCacheStart,
    );
    assert.match(
      contentCacheSource,
      /contentAnalyticsInvalidationGeneration[\s\S]*for \(var attempt = 0; attempt < 2;[\s\S]*MeasureAsync\([\s\S]*generation != Interlocked\.Read\([\s\S]*contentAnalyticsInvalidationGeneration[\s\S]*continue;[\s\S]*Volatile\.Write\(ref _cachedContentAnalytics/,
      "An in-flight pre-invalidation content aggregate must not republish into the active cache.",
    );
    assert.match(
      contentCacheSource,
      /!string\.IsNullOrWhiteSpace\(keywords\)[\s\S]*generation = Interlocked\.Read\([\s\S]*GetSnapshotAsync\([\s\S]*AnalyticsGeneration = generation[\s\S]*generation == Interlocked\.Read/,
      "Keyword analytics must not label a pre-purge query with a post-purge generation.",
    );
    assert.match(
      host,
      /private void InvalidateContentAnalyticsCache\(\)[\s\S]*Interlocked\.Increment\(ref _contentAnalyticsInvalidationGeneration\)[\s\S]*_cachedContentAnalytics, null/,
    );
    assert.doesNotMatch(
      host.slice(
        contentAnalyticsCacheStart,
        host.indexOf(
          "await _contentAnalyticsCacheGate.WaitAsync",
          contentAnalyticsCacheStart,
        ),
      ),
      /_cachedContentAnalytics|_contentAnalyticsCachedHours/,
      "Content cache reads must not observe a snapshot/key pair outside its publication gate.",
    );
    assert.doesNotMatch(
      host.slice(
        usageAnalyticsCacheStart,
        host.indexOf(
          "await _usageAnalyticsCacheGate.WaitAsync",
          usageAnalyticsCacheStart,
        ),
      ),
      /_cachedUsageAnalytics|_usageAnalyticsCachedHours/,
      "Usage cache reads must not observe a snapshot/key pair outside its publication gate.",
    );
    const tokenInvalidationStart = host.indexOf(
      "private void InvalidateTokenUsageCaches",
    );
    const tokenInvalidationEnd = host.indexOf(
      "private void InvalidateSessionPresentationCaches",
      tokenInvalidationStart,
    );
    assert.doesNotMatch(
      host.slice(tokenInvalidationStart, tokenInvalidationEnd),
      /_cachedUsageAnalytics|_usageAnalyticsCachedAtTimestamp/,
      "Foreground freshness must not cold-invalidate the active dimensional aggregate.",
    );
    assert.match(
      repository,
      /GetLiveSessionsAsync[\s\S]*?IncludeExactDelta\s*=\s*false[\s\S]*?IncludeActivityAggregate\s*=\s*false[\s\S]*?allowDerivedReadModel:\s*false/s,
    );
    assert.match(
      js,
      /preserveWhenMissing\s*=\s*\[[\s\S]*?"exactDeltaTokens"[\s\S]*?if \(missing && existing\[key\] != null\)/s,
    );
  }],
  ["layout order and bounded width-height settings persist on the server", () => {
    const layoutPersistenceStart = js.indexOf("async function persistLayoutValue");
    const layoutPersistenceEnd = js.indexOf("\nfunction persistLayout()", layoutPersistenceStart);
    const layoutPersistence = js.slice(layoutPersistenceStart, layoutPersistenceEnd);
    assert.doesNotMatch(layoutPersistence, /localStorage/);
    assert.match(js, /const layout = currentLayout\(\);[\s\S]*persistLayoutValue\(layout\)/);
    assert.match(settings, /CardOrder/);
    assert.match(settings, /CardSpans/);
    assert.match(settings, /CardHeights/);
    assert.match(settings, /SupportedCardSpans/);
    assert.match(settings, /MinimumCardHeight/);
    assert.match(settings, /MaximumCardHeight/);
    assert.match(layoutPersistence, /schemaVersion:\s*2/);
    assert.match(layoutPersistence, /cardHeights:\s*\{\s*\.\.\.\(layout\.cardHeights/);
    assert.match(js, /function normalizeLayoutCardOrder\(savedOrder\)/);
    assert.match(
      js,
      /normalizeLayoutCardOrder\(layout\.cardOrder\)\.forEach\(id =>/,
    );
    assert.match(
      js,
      /for \(const id of defaultOrder\)[\s\S]*result\.splice\(anchor \+ 1, 0, id\)/,
    );
    assert.match(settings, /"processes",\s*\n\s*"sessions"/);
    assert.match(settings, /"quota-history"/);
    assert.match(settings, /"usage-summary"/);
    assert.match(settings, /SupportedCardSpans\s*=\s*\n?\s*\[2,/);
    assert.match(settings, /\["processes"\]\s*=\s*5/);
    const balancedStart = js.indexOf("  balanced: {");
    const balancedEnd = js.indexOf("  monitoring: {", balancedStart);
    const balanced = js.slice(balancedStart, balancedEnd);
    assert.ok(balanced.indexOf('"processes"') < balanced.indexOf('"sessions"'));
    assert.ok(balanced.indexOf('"runway-analytics"') < balanced.indexOf('"quota"'));
    assert.ok(balanced.indexOf('"usage-summary"') < balanced.indexOf('"quota-history"'));
    assert.ok(balanced.indexOf('"history"') < balanced.indexOf('"quota"'));
    assert.doesNotMatch(balanced, /"search"|"tokens"|"heatmap"/);
    assert.ok(balanced.indexOf('"quota"') < balanced.indexOf('"advanced-token-flow"'));
  }],
  ["layouts use zoom-stable display profiles and support bounded import export", () => {
    assert.match(settings, /DashboardLayoutProfile/);
    assert.match(settings, /LayoutProfiles/);
    assert.match(settings, /HiddenCards/);
    assert.match(js, /function monitorLayoutKey\(\)/);
    assert.doesNotMatch(
      js.match(/function monitorLayoutKey\(\)[\s\S]*?\n\}/)?.[0] || "",
      /devicePixelRatio/,
    );
    const profileStart = js.indexOf("function monitorLayoutKey()");
    const profileEnd = js.indexOf("\nfunction activeLayout", profileStart);
    assert.ok(profileStart >= 0 && profileEnd > profileStart);
    const profileContext = {
      view: "full",
      window: {
        screen: {
          availLeft: 48,
          availTop: 0,
          availWidth: 2512,
          availHeight: 1440,
        },
        innerWidth: 2200,
        innerHeight: 1200,
        devicePixelRatio: 1.25,
      },
      result: null,
    };
    runInNewContext(
      `${js.slice(profileStart, profileEnd)}
       const first = monitorLayoutKey();
       window.devicePixelRatio = 1.5;
       result = {
         first,
         second: monitorLayoutKey(),
         legacy: legacyLayoutProfileForKey({
           "full:48:0:2512:1440:125": { updatedAt: "2026-08-01T00:00:00Z", id: "old" },
           "full:48:0:2512:1440:150": { updatedAt: "2026-08-07T00:00:00Z", id: "new" },
           "native-full|monitor-id": { updatedAt: "2026-08-08T00:00:00Z", id: "native" },
         }, first)?.id,
       };`,
      profileContext,
    );
    assert.deepEqual(
      { ...profileContext.result },
      {
        first: "full:48:0:2512:1440",
        second: "full:48:0:2512:1440",
        legacy: "new",
      },
    );
    assert.match(js, /const legacyPrefix = `\$\{key\}:`/);
    assert.match(js, /forEach\(candidate => delete layoutProfiles\[candidate\]\)/);
    assert.match(js, /sourceProfileKey:\s*monitorLayoutKey\(\)/);
    assert.match(js, /file\.size\s*>\s*256\s*\*\s*1024/);
    assert.match(js, /kind:\s*"tokenscope-layout"/);
    assert.match(html, /id="layout-export"/);
    assert.match(html, /id="layout-import"/);
    assert.match(html, /id="layout-reset"/);
  }],
  ["card visibility and accessible themes are first-class settings", () => {
    assert.match(html, /id="card-visibility-settings"/);
    assert.match(js, /data-card-visibility/);
    assert.match(js, /至少保留一张可见卡片/);
    assert.match(css, /\.card\.layout-hidden\s*\{\s*display:\s*none\s*!important/);
    assert.match(settings, /"colorblind"/);
    assert.match(settings, /"high-contrast"/);
    assert.match(html, /id="setting-reduce-motion"/);
    assert.match(css, /data-reduce-motion="true"/);
  }],
  ["keyboard-accessible layout presets reuse bounded server settings", () => {
    assert.match(html, /data-layout-preset="balanced"/);
    assert.match(html, /data-layout-preset="monitoring"/);
    assert.match(html, /data-layout-preset="analysis"/);
    assert.match(html, /role="group" aria-label="完整仪表盘布局预设"/);
    assert.match(js, /const layoutPresets = Object\.freeze/);
    assert.match(js, /cardOrder:\s*\[\.\.\.preset\.cardOrder\]/);
    assert.match(js, /cardSpans:\s*\{\s*\.\.\.preset\.cardSpans\s*\}/);
  }],
  ["diagnostics translate backend facts without probing Codex CLI", () => {
    assert.match(html, /界面不会探测或执行 Codex CLI/);
    assert.match(html, /路径、权限错误与 OTel 状态仅在 API 实际提供时显示/);
    assert.match(js, /function diagnosticPresentation\(item\)/);
    assert.match(js, /const message = String\(item\.message/);
    assert.match(js, /后端报告访问被拒绝/);
    assert.match(js, /Codex 官方 OTel 接收器/);
    assert.match(js, /"codex-fork-lineage": "Codex 分叉链路完整性"/);
    assert.match(js, /"codex-session-lifecycle": "Codex 会话来源生命周期"/);
    assert.match(js, /"codex-session-title-index": "Codex 官方标题索引读取"/);
    assert.match(js, /"codex-session-title-coverage": "Codex 主任务标题覆盖"/);
    assert.match(js, /partial: "部分链路"/);
    assert.match(
      js,
      /"neutral", "partial", "paused", "disabled"/,
    );
    assert.match(js, /部分历史分叉或子代理缺少可验证父链/);
    assert.match(js, /访问被拒绝或扫描不完整时会按“未知”保守保留/);
    assert.match(js, /可随时用“显示历史空壳”恢复查看/);
    assert.match(js, /官方标题索引缺失、被锁定、访问被拒绝或尚未读完/);
    assert.match(js, /缺失标题会明确标为待索引并附带短 ID/);
    assert.match(js, /索引读取状态与标题覆盖率分开计算/);
    assert.match(js, /查看后端原始信息/);
    assert.match(
      js,
      /function normalizeDiagnosticState[\s\S]*return "degraded";\s*\n\}/,
    );

    const presentationStart = js.indexOf("function normalizeDiagnosticState");
    const presentationEnd = js.indexOf("\nfunction renderDiagnostics");
    assert.ok(
      presentationStart >= 0 && presentationEnd > presentationStart,
      "The diagnostic presentation functions could not be isolated.",
    );
    const context = {
      item: {
        sourceId: "codex-accounting-quality",
        state: "degraded",
        message: "A conflicting observation was quarantined and excluded.",
      },
      result: null,
    };
    runInNewContext(
      `${js.slice(presentationStart, presentationEnd)}
      result = diagnosticPresentation(item);`,
      context,
    );
    assert.equal(context.result.label, "Token 统计一致性");
    assert.equal(
      context.result.normalizedState,
      "degraded",
      "A quarantined accounting conflict was allowed to render as healthy.",
    );
    assert.equal(
      context.result.affectsGlobalHealth,
      true,
      "Accounting quality was excluded from global health.",
    );
    assert.match(context.result.guidance, /隔离|排除|保守/);

    context.item = {
      sourceId: "codex-otel-integration",
      state: "action_required",
      message: "Optional OTel setup needs attention.",
    };
    runInNewContext(
      "result = diagnosticPresentation(item);",
      context,
    );
    assert.equal(
      context.result.normalizedState,
      "degraded",
      "Optional OTel attention was hidden inside its own row.",
    );
    assert.equal(
      context.result.affectsGlobalHealth,
      false,
      "Optional OTel setup still degraded global data health.",
    );
    // Optional for collection is not equivalent to healthy in diagnostics.
    context.item = {
      sourceId: "claude-attribution-worker", state: "healthy", coveragePercent: 0,
      lastFailureCode: "worker_not_running", message: "此安装没有 Claude 账户归属 worker，不做监管。",
    };
    runInNewContext("result = diagnosticPresentation(item);", context);
    assert.equal(context.result.stateLabel, "未安装");
    assert.equal(context.result.normalizedState, "neutral");
    context.item = { ...context.item, state: "degraded", message: "归属服务没有在运行" };
    runInNewContext("result = diagnosticPresentation(item);", context);
    assert.equal(context.result.normalizedState, "degraded");
    runInNewContext('result = ["healthy","partial","disabled","action_required","failed"].map(state => { const item = {state}; return diagnosticPriority({item, ...diagnosticPresentation(item)}); });', context);
    assert.deepEqual([...context.result], [3, 1, 2, 0, 0]);
  }],
  ["Source Doctor is user-triggered dry-run-first and gates destructive repair", () => {
    assert.match(html, /id="source-doctor-panel"[^>]*class="source-doctor"/);
    assert.match(html, /展开前不会读取该接口/);
    assert.match(html, /id="doctor-run"/);
    assert.match(html, /id="doctor-repair-dry-run"/);
    assert.match(html, /id="doctor-repair-confirmation"/);
    assert.match(html, /REPAIR DATABASE/);
    assert.match(html, /id="doctor-allow-data-loss"/);
    assert.match(html, /id="doctor-repair-apply"[^>]*disabled/);
    assert.match(html, /id="doctor-backup-path"|id="doctor-repair-paths"/);
    assert.match(html, /数据来源深度检查/);
    assert.match(html, /先执行安全演练/);
    assert.doesNotMatch(html, /Source Doctor|Dry Run/);
    assert.match(js, /async function doctorInspect\(\)/);
    assert.match(js, /function doctorSettingsRecoveryLabel\(value\)/);
    assert.match(js, /主设置文件无法读取；损坏文件已隔离，并已从备份安全恢复。/);
    assert.match(js, /function doctorRecommendationLabel\(value\)/);
    assert.match(js, /当前无需执行修复。/);
    assert.match(js, /设置已通过备份恢复；替换当前配置前/);
    assert.match(js, /function doctorDatabaseMessage\(value\)/);
    assert.match(js, /SQLite 快速检查和完整性检查均正常。/);
    assert.match(js, /doctorRequest\("\/api\/v1\/doctor"\)/);
    assert.match(js, /event\.currentTarget\.open[\s\S]*doctorInspect\(\)/);
    assert.match(js, /"\/api\/v1\/doctor\/database\/repair"/);
    assert.match(js, /dryRun:\s*true/);
    assert.match(js, /confirmation !== "REPAIR DATABASE"/);
    assert.match(js, /allowDataLoss/);
    assert.match(js, /backupPath/);
    assert.match(js, /candidatePath/);
    assert.match(js, /pendingManifestPath/);
    assert.match(js, /restartRequired/);
    assert.match(js, /nextRetryAt/);
    assert.match(js, /recoveredAt/);
    assert.match(js, /settingsLoadIssue/);
    assert.match(js, /const sources = Array\.isArray\(snapshot\.sources\)/);
    assert.match(js, /"codex-session-title-index"/);
    assert.match(js, /"codex-session-title-coverage"/);
    assert.match(js, /会话标题状态/);
    assert.match(js, /覆盖率 \$\{Number\.isFinite\(source\.item\.coveragePercent\)/);
    assert.match(js, /Number\.isFinite\(database\.pageCount\)\s*\?\s*integer\.format\(database\.pageCount\)\s*:\s*"未知"/);
    assert.match(js, /Number\.isFinite\(database\.freePageCount\)\s*\?\s*integer\.format\(database\.freePageCount\)\s*:\s*"未知"/);
    assert.doesNotMatch(js, /database\.(?:pageCount|freePageCount)\s*\|\|\s*0/);
    const refreshStart = js.indexOf("async function refreshAuxiliary");
    const refreshEnd = js.indexOf("async function refreshSelectedHistory", refreshStart);
    const refreshSource = js.slice(
      refreshStart,
      refreshEnd > refreshStart ? refreshEnd : refreshStart + 9000,
    );
    assert.doesNotMatch(
      refreshSource,
      /\/api\/v1\/doctor/,
      "Source Doctor must not run during routine dashboard refresh.",
    );
    assert.match(css, /\.source-doctor\s*\{/);
    assert.match(css, /\.doctor-risk-confirm\s*\{/);
  }],
  ["redacted support summary has an authenticated user-facing download path", () => {
    assert.match(html, /id="support-summary-download"/);
    assert.match(html, /不包含标题、路径、正文或访问令牌/);
    assert.match(js, /async function downloadSupportSummary\(\)/);
    assert.match(js, /api\("\/api\/v1\/support\/summary"\)/);
    assert.match(js, /tokenscope-support-\$\{timestamp\}\.json/);
    assert.match(
      js,
      /#support-summary-download"\)\.addEventListener\("click"[\s\S]*downloadSupportSummary\(\)/,
    );
  }],
  ["OTel integration diagnostics expose API facts without headers or CLI execution", () => {
    assert.match(js, /function otelIntegrationDiagnosticRow\(\)/);
    assert.match(host, /snapshot\.LastAcceptedCleanBatchAtUtc/);
    assert.match(js, /function cliAccessPresentation\(cli\)/);
    assert.match(js, /function describeResolvedCli\(cli\)/);
    assert.match(js, /state\.otel\?\.integration/);
    assert.match(js, /state\.otel\?\.integrationErrorCode/);
    assert.match(js, /"codex-otel-integration": "Codex CLI 与 OTel 配置"/);
    assert.match(js, /ready: "Codex CLI、config\.toml 与遥测接收均已由状态 API 确认。"/);
    assert.match(js, /restart_required: "配置已变更；请重启 Codex/);
    assert.match(js, /awaiting_telemetry: "配置已就绪，正在等待 Codex 上报首批遥测。"/);
    assert.match(js, /action_required: "CLI 或 OTel 配置需要处理/);
    assert.match(js, /cli\.executablePath/);
    assert.match(js, /cli\.version/);
    assert.match(js, /cli\.discoverySource/);
    assert.match(js, /integration\.configPath/);
    assert.match(js, /integration\.issueCodes/);
    assert.match(js, /integration\.endpointState/);
    assert.match(js, /integration\.protocolState/);
    assert.match(js, /integration\.logUserPromptState/);
    assert.doesNotMatch(js, /integration\.authorizationState/);
    assert.doesNotMatch(js, /integration\.(?:headers?|secret)/i);
    assert.doesNotMatch(js, /\b(?:execFile|spawn)\s*\(/);
    assert.match(css, /\.diagnostic-facts dd\s*\{[^}]*overflow-wrap:\s*anywhere/s);
    assert.match(
      css,
      /@media\s*\(max-width:\s*420px\)[\s\S]*\.diagnostic-facts\s*>\s*div\s*\{[^}]*grid-template-columns:\s*1fr/s,
    );
  }],
  ["CLI access failures have actionable Chinese guidance while raw codes remain available", () => {
    for (const code of [
      "probe_access_denied",
      "candidate_access_denied",
      "windowsapps_candidate_skipped",
      "local_install_scan_failed",
    ]) {
      assert.match(js, new RegExp(`"${code}"`));
    }
    assert.match(js, /summary: "已绕过受限入口"/);
    assert.match(js, /summary: "CLI访问被拒绝"/);
    assert.match(js, /%LOCALAPPDATA%\\\\OpenAI\\\\Codex\\\\bin\\\\\*\\\\codex\.exe/);
    assert.match(js, /TOKENSCOPE_CODEX_CLI_PATH/);
    assert.match(js, /修复\/重装 Codex/);
    assert.match(js, /不建议提权运行 TokenScope/);
    assert.match(js, /不要关闭 Windows 安全策略/);
    assert.match(js, /accessPresentation\?\.guidance/);
    assert.match(js, /if \(item\.guidance\)/);
    assert.match(js, /cli\.failureCodes\.join\(" · "\)/);
    assert.doesNotMatch(js, /accessPresentation\?\.(?:secret|header)/i);

    const diagnosticSource = js.match(
      /const cliAccessFailureCodes = new Set\([\s\S]*?(?=\nfunction diagnosticPresentation\()/,
    )?.[0];
    assert.ok(diagnosticSource, "The OTel diagnostic functions could not be isolated.");
    const renderIntegration = integration => {
      const context = {
        state: { otel: { integration } },
        result: null,
      };
      runInNewContext(
        `${diagnosticSource}\nresult = otelIntegrationDiagnosticRow();`,
        context,
      );
      return context.result;
    };

    const restartRequired = renderIntegration({
      state: "restart_required",
      cli: {
        state: "ready",
        discoverySource: "local_install",
        failureCodes: ["windowsapps_candidate_skipped"],
      },
    });
    assert.equal(restartRequired.summary, "需重启");
    assert.match(restartRequired.guidance, /^配置已变更/);
    assert.match(restartRequired.guidance, /补充：已绕过受限入口/);

    const actionRequired = renderIntegration({
      state: "action_required",
      cli: {
        state: "unavailable",
        failureCodes: ["probe_access_denied"],
      },
    });
    assert.equal(actionRequired.summary, "需要处理");
    assert.match(actionRequired.guidance, /^CLI 或 OTel 配置需要处理/);
    assert.match(actionRequired.guidance, /补充：CLI访问被拒绝/);

    const ready = renderIntegration({
      state: "ready",
      cli: {
        state: "ready",
        discoverySource: "explicit_fallback",
        failureCodes: ["candidate_access_denied"],
      },
    });
    assert.equal(ready.summary, "已绕过受限入口");
    assert.match(ready.guidance, /TOKENSCOPE_CODEX_CLI_PATH/);
  }],
  ["usage tabs and status controls expose keyboard and live-region semantics", () => {
    assert.match(html, /id="usage-tab-projects"[^>]*aria-controls="usage-list"[^>]*tabindex="0"/);
    assert.match(html, /id="usage-list"[^>]*role="tabpanel"/);
    assert.match(html, /id="source-health"[^>]*role="status"[^>]*aria-live="polite"/);
    assert.match(html, /id="settings-dialog"[^>]*aria-labelledby="settings-title"/);
    assert.match(js, /"ArrowLeft", "ArrowRight", "Home", "End"/);
    assert.match(js, /tabs\[next\]\.focus\(\)/);
    assert.match(css, /button:focus-visible/);
  }],
  ["dashboard navigation visual states and accessibility follow the S5 information architecture", () => {
    for (const anchor of [
      "usage-summary-strip",
      "realtime",
      "sessions",
      "analytics",
      "health",
    ]) {
      assert.match(html, new RegExp(`href="#${anchor}"`));
      assert.match(html, new RegExp(`id="${anchor}"`));
    }
    assert.doesNotMatch(html, /<h2>任务启动热力图<\/h2>|id="activity-heatmap"/);
    assert.match(html, /data-dashboard-mode="basic"/);
    assert.match(html, /data-dashboard-mode="advanced"/);
    assert.match(
      js,
      /\$\$\("button\[data-dashboard-mode\]"\)\.forEach\(button => \{/,
      "dashboard mode listeners must bind only to real buttons, never the body state attribute",
    );
    assert.doesNotMatch(
      js,
      /\$\$\("\[data-dashboard-mode\]"\)\.forEach\(button => \{/,
      "a body-level mode attribute must not turn every ordinary click into an analysis refresh",
    );
    assert.match(
      css,
      /body\[data-view="full"\]\[data-dashboard-mode="basic"\][\s\S]*\.card\[data-display-tier="advanced"\][\s\S]*display:\s*none !important/s,
    );
    assert.match(js, /function setDashboardMode\(mode,/);
    assert.match(js, /dashboardMode:\s*state\.dashboardMode/);
    assert.match(js, /liveCard\?\.classList\.toggle\("idle", idle\)/);
    assert.match(js, /pulse\?\.classList\.toggle\("idle", !hasActiveSession\)/);
    assert.match(js, /"活动主任务状态未知"/);
    assert.match(css, /\.pulse-dot\.idle\s*\{[^}]*animation:\s*none/s);
    assert.match(css, /--subtle:\s*#9aafa8/);
    assert.match(css, /@media\s*\(max-width:\s*1240px\)/);
    assert.match(
      css,
      /data-dashboard-mode="basic"\] \.metric-card\s*\{[^}]*align-self:\s*start[^}]*display:\s*flex/s,
    );
    assert.doesNotMatch(
      css,
      /data-dashboard-mode="basic"\] \[data-card-id="history"\]\s*\{[^}]*grid-column:\s*span 12/s,
    );
  }],
  ["the low-value task-start heatmap is absent from layout and startup work", () => {
    assert.doesNotMatch(html, /data-card-id="heatmap"|activity-heatmap/);
    assert.doesNotMatch(settings, /"heatmap"/);
    for (const source of [js, css]) {
      assert.doesNotMatch(
        source,
        /activity-heatmap|refreshActivityHeatmap|\/api\/v1\/activity\/daily|renderHeatmap/,
      );
    }
    assert.doesNotMatch(js, /activityDays|activityRanges|activityRangeKey/);
    assert.doesNotMatch(css, /\.heatmap(?:-|\b)|\.heat-cell\b|--heatmap-/);
  }],
  ["S10 live flow is full-width, bounded, gently smoothed, and gap preserving", () => {
    const helperStart = js.indexOf("function tokenFlowTimeCoverageState");
    const helperEnd = js.indexOf("\nfunction historyGapPresentation", helperStart);
    const start = js.indexOf("function advancedAnalyticsPathData");
    const end = js.indexOf(
      "\nfunction advancedAnalyticsProvenanceLabel",
      start,
    );
    assert.ok(
      helperStart >= 0 && helperEnd > helperStart && start >= 0 && end > start,
      "Advanced flow geometry helper is missing.",
    );
    const context = { result: null };
    runInNewContext(
      `${js.slice(helperStart, helperEnd)}
      ${js.slice(start, end)}
      result = advancedAnalyticsPathData([
        { bucketStart: "1970-01-01T00:00:00.000Z", totalTokens: 0, hasSamples: true },
        { bucketStart: "1970-01-01T00:00:00.250Z", totalTokens: 80, hasSamples: true },
        { bucketStart: "1970-01-01T00:00:00.500Z", totalTokens: 0, hasSamples: false, timeCoverageState: "source_gap" },
        { bucketStart: "1970-01-01T00:00:01.000Z", totalTokens: 120, hasSamples: true },
      ], 0, 1000, 100);`,
      context,
    );
    assert.equal(context.result.paths.length, 2);
    assert.equal(context.result.points[0].x, 0);
    assert.equal(context.result.points.at(-1).x, 900);
    assert.match(context.result.paths[0], /\sC/);
    assert.ok(context.result.points.every(point => point.y >= 20 && point.y <= 225));
    assert.match(html, /<line x1="0" y1="20" x2="900" y2="20"/);
    assert.match(css, /\.advanced-flow-point\s*\{[\s\S]*aspect-ratio:\s*1 \/ 1/s);
  }],
  ["one-hour flow uses real bucket bounds without right-edge overlap", () => {
    const helperStart = js.indexOf("function tokenFlowPlotWindow");
    const helperEnd = js.indexOf("\nfunction historyGapPresentation", helperStart);
    assert.ok(helperStart >= 0 && helperEnd > helperStart);
    const context = { result: null };
    runInNewContext(
      `${js.slice(helperStart, helperEnd)}
      result = tokenFlowPlotWindow([
        { bucketStart: "2026-08-09T00:39:00.000Z" },
        { bucketStart: "2026-08-09T01:38:00.000Z" },
        { bucketStart: "2026-08-09T01:39:00.000Z" },
      ], Date.parse("2026-08-09T00:39:41.000Z"), Date.parse("2026-08-09T01:39:41.000Z"));`,
      context,
    );
    assert.equal(context.result.start, Date.parse("2026-08-09T00:39:00.000Z"));
    assert.equal(context.result.end, Date.parse("2026-08-09T01:39:00.000Z"));
    assert.match(js, /const basePlotWindow = tokenFlowPlotWindow\(points, start, end\)/);
    assert.match(js, /const plotDuration = Math\.max\(1, end - start\)/);
    assert.match(js, /state\.historyPlot = \{[\s\S]*?start,\s*end,/);
    assert.doesNotMatch(js, /const plotEnd = end - bucketMilliseconds/);
    assert.doesNotMatch(js, /const geometryWindowEnd = actualBucket/);
  }],
  ["S10 layout editing is explicit and ordinary cards are never draggable", () => {
    assert.doesNotMatch(html, /data-card-id="[^"]+"[^>]*draggable="true"/);
    assert.match(html, /id="layout-edit-toggle"[^>]*aria-pressed="false"/s);
    assert.match(js, /function setLayoutEditing\(enabled\)/);
    assert.match(js, /card\.draggable = false/);
    assert.match(js, /handle\.draggable = false/);
    assert.match(js, /grid\.addEventListener\("pointerdown"/);
    assert.match(js, /Math\.hypot\([\s\S]*?\) < 5/);
    assert.match(css, /body\.layout-editing \.layout-drag-handle/);
  }],
  ["DIY layout exposes live movement and independent width-height controls", () => {
    assert.match(css, /\[hidden\]\s*\{\s*display:\s*none\s*!important;\s*\}/);
    assert.match(html, /id="layout-edit-toggle"[^>]*>布局 DIY<\/button>/s);
    assert.match(html, /id="layout-auto-pack"[^>]*>自动填空<\/button>/s);
    assert.match(html, /id="layout-edit-status"[^>]*class="layout-edit-status"/s);
    assert.match(js, /handle\.textContent = "⠿ 移动"/);
    assert.match(js, /data-layout-width="-1"/);
    assert.match(js, /data-layout-width="1"/);
    assert.match(js, /data-layout-height="-1"/);
    assert.match(js, /data-layout-height="1"/);
    assert.match(js, /data-layout-height="auto"/);
    assert.match(js, /resizeHandle\.className = "layout-resize-handle"/);
    assert.match(js, /function layoutUsesGridColumns\(\)/);
    assert.match(js, /widthLabel\.textContent = widthAdjustable \? `\$\{span\}\/12` : "全宽"/);
    assert.match(js, /widthDecrease\.disabled = !widthAdjustable/);
    assert.match(js, /窄屏卡片固定全宽/);
    assert.match(js, /placeholder\.className = `layout-drop-preview span-/);
    assert.match(js, /正在移动：虚线区域是最终落位/);
    assert.match(js, /animateLayoutReflow\(positions\)/);
    assert.match(js, /function autoArrangeLayout\(/);
    assert.match(js, /autoArrangeLayout\(\{ persist: true, announce: true \}\)/);
    assert.doesNotMatch(
      js.match(/\$\("#layout-auto-pack"\)[\s\S]*?\n\s*\}\);/)?.[0] || "",
      /if \(!state\.layoutEditing\) return/,
    );
    assert.match(js, /所有卡片宽高保持原值/);
    assert.match(js, /其他卡片宽高没有变化/);
    assert.match(
      js,
      /const withinHorizontalBand = Math\.abs\(event\.clientY - middleY\)[\s\S]*\? event\.clientX < rect\.left \+ rect\.width \/ 2[\s\S]*: event\.clientY < middleY/s,
    );
    assert.match(js, /\.filter\(className => \/\^span-/);
    assert.doesNotMatch(js, /next === "basic" && state\.layoutEditing/);
    assert.match(css, /\.layout-auto-pack\s*\{[\s\S]*?display:\s*inline-flex/s);
    assert.match(css, /body\.layout-editing \.layout-size-controls/);
    assert.match(css, /\.layout-size-controls\s*\{[^}]*position:\s*absolute[^}]*bottom:\s*7px[^}]*transform:\s*translateX\(-50%\)/s);
    assert.match(css, /grid-auto-flow:\s*row dense/);
    assert.match(css, /grid-auto-rows:\s*8px/);
    assert.match(css, /\.layout-drop-preview\s*\{/);
    assert.match(css, /\.card\.layout-floating\s*\{/);
    assert.match(css, /\.layout-resize-handle\s*\{/);
    assert.match(js, /const layoutScrollRegionSelectors = Object\.freeze/);
    assert.match(
      js,
      /new ResizeObserver\(entries => \{[\s\S]*layoutResizePendingCards\.add\(entry\.target\)[\s\S]*requestAnimationFrame\(\(\) => \{[\s\S]*pendingCards\.forEach\(updateLayoutMasonryCard\)/,
    );
    assert.doesNotMatch(
      js,
      /new ResizeObserver\(entries => \{\s*entries\.forEach\(entry => updateLayoutMasonryCard\(entry\.target\)\)/,
    );
    assert.match(js, /"runway-analytics":\s*"\.layout-card-content"/);
    assert.match(html, /id="quota-rate-observations" class="quota-rate-observations"/);
    assert.doesNotMatch(js, /panel\.className\s*=\s*"runway-modes"/);
    assert.match(js, /card\.classList\.toggle\("layout-scroll-managed", Boolean\(scrollRegion\)\)/);
    assert.match(
      css,
      /\.card\.layout-height-fixed\s*\{[^}]*display:\s*flex[^}]*flex-direction:\s*column/s,
    );
    assert.match(
      css,
      /\.card\.layout-height-fixed > \.layout-card-content\s*\{[^}]*flex:\s*1 1 auto[^}]*min-height:\s*0/s,
    );
    assert.doesNotMatch(
      css.match(/\.card\.layout-height-fixed > \.layout-card-content\s*\{[^}]*\}/s)?.[0] || "",
      /height:\s*100%/,
    );
    assert.match(
      css,
      /\.card\.layout-height-fixed\.metric-card\.span-2\s*\{[^}]*padding:\s*14px/s,
    );
    assert.match(
      css,
      /\.card\.layout-height-fixed\.metric-card\.span-2 \.card-head\s*\{[^}]*margin-bottom:\s*12px/s,
    );
    assert.match(
      css,
      /\.card\.layout-height-fixed\.layout-scroll-managed > \.layout-card-content\s*\{[^}]*overflow:\s*hidden/s,
    );
    assert.match(
      css,
      /\.layout-card-scroll-region\s*\{[^}]*flex:\s*1 1 auto[^}]*overflow:\s*auto/s,
    );
    assert.match(
      css,
      /@container\s*\(min-width:\s*481px\)\s*and\s*\(max-width:\s*720px\)[\s\S]*?\.advanced-control-grid,[\s\S]*?grid-template-columns:\s*repeat\(2/s,
    );
    assert.match(
      css,
      /@container\s*\(max-width:\s*980px\)[\s\S]*?\.report-summary\s*\{[^}]*grid-template-columns:\s*repeat\(2/s,
    );
    assert.match(
      css,
      /@media\s*\(max-width:\s*900px\)[\s\S]*?\.dashboard-grid\s*\{[^}]*display:\s*block[\s\S]*?grid-row-end:\s*auto !important/s,
    );
    assert.match(
      css,
      /@container\s*\(max-width:\s*480px\)[\s\S]*?\.process-tree-row,[\s\S]*?grid-template-columns:\s*minmax\(0, 1fr\)/s,
    );
    assert.match(
      css,
      /@container\s*\(max-width:\s*480px\)[\s\S]*?\[data-card-id="sessions"\] \.table-wrap,[\s\S]*?overflow-x:\s*hidden[\s\S]*?\.advanced-report-table,[\s\S]*?min-width:\s*0/s,
    );
    assert.match(css, /\[data-card-id="sessions"\] tbody td:nth-child\(2\)::before\s*\{\s*content:\s*"任务名称"/);
    assert.match(css, /\.advanced-report-table tbody td:nth-child\(8\)::before\s*\{\s*content:\s*"数据覆盖"/);
    assert.match(
      js,
      /function setDashboardMode[\s\S]*if \(state\.settings\) applySavedLayout\(\)/,
    );
    assert.match(
      js,
      /function applySavedLayout[\s\S]*scheduleLayoutAutoArrange\(\)/,
    );
    assert.match(
      js,
      /card\?\.classList\.toggle\("layout-hidden", !input\.checked\);[\s\S]*autoArrangeLayout\(\{[\s\S]*preferredId: input\.checked/s,
    );
    assert.match(
      js,
      /window\.addEventListener\("resize"[\s\S]*if \(!state\.settings\) return;[\s\S]*applySavedLayout\(\)/s,
    );
    assert.doesNotMatch(
      css,
      /@media\s*\(max-width:\s*1240px\)\s*\{[\s\S]{0,180}\.span-3\s*\{\s*grid-column:\s*span 6/s,
      "Responsive CSS must not collapse every adjustable width into the same half-width card.",
    );
  }],
  ["DIY layout constrains both axes and never grows or shrinks peer cards", () => {
    const supportedStart = js.indexOf("const layoutSupportedSpans");
    const supportedEnd = js.indexOf(";", supportedStart) + 1;
    const minimumStart = js.indexOf("const layoutMinimumSpans");
    const minimumEnd = js.indexOf("\n});", minimumStart) + 4;
    const heightStepStart = js.indexOf("const layoutHeightStep");
    const heightMinimumEnd = js.indexOf("\n});", heightStepStart) + 4;
    const normalizeStart = js.indexOf("function layoutMinimumSpan");
    const normalizeEnd = js.indexOf("\nfunction layoutCardSpan", normalizeStart);
    const heightNormalizeStart = js.indexOf("function layoutMinimumHeight");
    const heightNormalizeEnd = js.indexOf("\nfunction layoutCardHeight", heightNormalizeStart);
    assert.ok(supportedStart >= 0 && minimumStart >= 0 && heightStepStart >= 0);
    const context = {};
    runInNewContext(
      `${js.slice(supportedStart, supportedEnd)}\n`
      + `${js.slice(minimumStart, minimumEnd)}\n`
      + `${js.slice(heightStepStart, heightMinimumEnd)}\n`
      + `${js.slice(normalizeStart, normalizeEnd)}\n`
      + `${js.slice(heightNormalizeStart, heightNormalizeEnd)}\n`
      + `result = {
        widthNine: normalizeLayoutSpan(9, 2),
        widthMinimum: normalizeLayoutSpan(2, 2),
        allMinimums: Object.values(layoutMinimumSpans),
        heightMinimum: normalizeLayoutHeight(40, "quota"),
        heightMinimumStable: normalizeLayoutHeight(
          normalizeLayoutHeight(40, "quota"),
          "quota",
        ),
        heightRounded: normalizeLayoutHeight(257, "processes"),
        heightMaximum: normalizeLayoutHeight(5000, "history"),
        heightAuto: normalizeLayoutHeight(null, "history"),
      };`,
      context,
    );
    const result = JSON.parse(JSON.stringify(context.result));
    assert.deepEqual(result, {
      widthNine: 9,
      widthMinimum: 2,
      allMinimums: Array(16).fill(2),
      heightMinimum: 220,
      heightMinimumStable: 220,
      heightRounded: 260,
      heightMaximum: 1400,
      heightAuto: null,
    });
    const arrangement = js.slice(
      js.indexOf("function autoArrangeLayout"),
      js.indexOf("\nfunction scheduleLayoutAutoArrange"),
    );
    assert.doesNotMatch(arrangement, /setLayoutCardSpan|setLayoutCardHeight/);
    assert.doesNotMatch(js, /shrinkLayoutRowToFit|expandLayoutRowToFill|autoPackLayoutEntries/);
    assert.match(js, /setLayoutCardSpan\(current\.card, current\.originalSpan\)/);
    assert.match(js, /setLayoutCardHeight\(current\.card, current\.originalHeight\)/);
    assert.match(js, /captureTarget\.setPointerCapture\?\.\(event\.pointerId\)/);
    assert.match(js, /applyResize\(current, finalPointer \|\| current\.pendingEvent\)/);
    assert.match(js, /finishInteraction\(true, event\)/);
    assert.match(css, /\.span-2\s*\{\s*grid-column:\s*span 2/);
    assert.match(css, /container-type:\s*inline-size/);
    assert.match(
      css,
      /@container\s*\(max-width:\s*480px\)[\s\S]*\.usage-summary-periods,[\s\S]*\.usage-capacity-estimate,[\s\S]*grid-template-columns:\s*1fr/s,
    );
    assert.match(
      css,
      /@container\s*\(max-width:\s*360px\)[\s\S]*\.layout-size-controls\s*\{ flex-wrap: wrap;/s,
    );
    assert.match(
      html,
      /<main id="dashboard-grid"[^>]*>\s*<section id="forecast-models"[^>]*class="[^"]*\bspan-5\b[^"]*"[^>]*data-card-id="runway-analytics"/s,
    );
    assert.match(html, /id="usage-summary-strip"[\s\S]*class="card-head usage-summary-head"/s);
    assert.doesNotMatch(
      css,
      /data-dashboard-mode="basic"[^}]*data-card-id="history"[^}]*grid-column/s,
    );
  }],
  ["OpenAI paints the model balance first and keeps monitoring and billing below usage and quota", () => {
    const grid = html.match(/<main id="dashboard-grid"[^>]*>([\s\S]*?)<\/main>/)[1];
    const cards = [...grid.matchAll(/^      <section [^>]*data-card-id="([^"]+)"/gm)].map(([, id]) => id);
    assert.equal(cards[0], "runway-analytics");
    assert.match(html, /data-nav="codex">\s*<a href="#forecast-models">余额预测<\/a>/);
    assert.match(html, /<h2 id="forecast-title">模型余额预测<\/h2>/);
    const first = grid.slice(0, grid.indexOf('\n      </section>'));
    assert.match(first, /class="card runway-card span-5"/);
    assert.match(first, /id="model-forecast-panel"/);
    assert.doesNotMatch(first, /runway-context|runway-legacy|capacity-support/);
    const details = grid.match(/<section id="capacity-details"[^>]*>([\s\S]*?)\n      <\/section>\s*<section id="ledger-change"/)[1];
    assert.match(details, /用量与计费明细[\s\S]*id="capacity-support"[\s\S]*class="runway-context"[\s\S]*class="runway-legacy"/);
    assert.match(js, /state\.layoutResizeObserver\.observe\(\$\("#capacity-details"\)\)/);
    assert.match(js, /if \(cardId === "runway-analytics"\) return Boolean\(\$\("#capacity-details"\)\?\.getClientRects\(\)\.length\)/);
    assert.doesNotMatch(css, /#forecast-models\.layout-hidden\) > #capacity-details/);

    const consts = js.slice(js.indexOf("const layoutPresets ="), js.indexOf("const layoutSupportedSpans ="));
    const { balanced } = runInNewContext(consts + "\nlayoutPresets");
    assert.deepEqual(Array.from(balanced.cardOrder), cards, "HTML and the saved default must paint in the same order");
    assert.deepEqual(cards.slice(0,6), ["runway-analytics","usage-summary","quota-history","history","quota","usage-reports"]);
    assert.deepEqual(cards.slice(0,6).map(id => balanced.cardSpans[id]), [5,7,6,6,12,12]);
    assert.match(grid, /id="quota-trend"[^>]*data-card-id="quota-history">/);
    assert.ok(grid.indexOf('id="model-comparison"') > grid.indexOf('id="realtime"'));
    assert.doesNotMatch(grid, /id="quota-(quick|runway|ring)"/);
    for (const id of ["runtime", "processes", "sessions", "live", "speed", "advanced-token-flow"]) {
      assert.ok(cards.indexOf("usage-reports") < cards.indexOf(id), `${id} belongs after the report`);
    }
  }],
  ["only exact stock layouts are updated for the first paint and when settings arrive", () => {
    assert.match(js, /function layoutExactlyMatches\(layout, preset\)[\s\S]*\(layout\.hiddenCards \|\| \[\]\)\.length !== 0[\s\S]*Object\.keys\(layout\.cardHeights \|\| \{\}\)\.length !== 0[\s\S]*order\.length !== expectedOrder\.length[\s\S]*actualSpanKeys\.length === expectedSpans\.length/s);
    const cardOrder = [...settings.match(/DefaultCardOrder\s*=\s*\[([^\]]+)\];/s)[1].matchAll(/"([^"]+)"/g)]
      .map(([, id]) => id);
    const cardSpans = Object.fromEntries([...settings.match(/DefaultCardSpans\s*=[\s\S]*?\{([^}]+)\}/)[1]
      .matchAll(/\["([^"]+)"\]\s*=\s*(\d+)/g)].map(([, id, span]) => [id, Number(span)]));
    const server = { cardOrder, cardSpans };
    const consts = js.slice(js.indexOf("const layoutPresets ="), js.indexOf("const layoutSupportedSpans ="));
    const extract = name => js.match(new RegExp(`function ${name}\\([^]*?\\n\\}`))[0];
    const state = { settings: server };
    const placed = [];
    const context = {
      state,
      dbDefaults: server,
      placed,
      localStorage: { getItem: () => JSON.stringify({ theme: "graphite", layout: server }) },
      applyTheme: () => {},
      placeCards: layout => placed.push(layout),
      monitorLayoutKey: () => "full:0:0:1440:900",
    };
    runInNewContext([
      consts, ...["layoutExactlyMatches", "presentationLayout", "activeLayout", "restoreAppearance", "legacyLayoutProfileForKey"].map(extract),
      `const balanced = layoutPresets.balanced;
       const migratedServerLegacy = {
         cardOrder: [...legacyBalancedLayout.cardOrder, "speed"],
         cardSpans: { ...legacyBalancedLayout.cardSpans, speed: 12 },
       };
       const custom = [
         { ...dbDefaults, cardOrder: [...dbDefaults.cardOrder].reverse() },
         { ...dbDefaults, cardSpans: { ...dbDefaults.cardSpans, quota: 5 } },
         { ...dbDefaults, cardHeights: { quota: 480 } },
         { ...dbDefaults, hiddenCards: ["runtime"] },
       ];
       result = {
         live: activeLayout() === balanced,
         cached: restoreAppearance() && placed[0] === balanced,
         older: [narrowPairLayout, previousBalancedLayout, legacyBalancedLayout, migratedServerLegacy]
           .every(layout => presentationLayout(layout) === balanced),
         custom: custom.every(layout => {
           state.settings = { ...dbDefaults, layoutProfiles: { [monitorLayoutKey()]: layout } };
           return activeLayout() === layout && presentationLayout(layout) === layout;
         }),
       };`,
    ].join("\n"), context);
    assert.deepEqual({ ...context.result }, { live: true, cached: true, older: true, custom: true });
  }],
  ["session table uses the full server-paged catalog and keeps eight accessible sort controls", () => {
    const sortKeys = [...html.matchAll(/data-session-sort="([^"]+)"/g)]
      .map(match => match[1]);
    assert.deepEqual(
      sortKeys,
      [
        "status",
        "title",
        "project",
        "model",
        "tokens",
        "context",
        "lastEventAt",
        "coverage",
      ],
      "The eight visible columns must keep their exact server-sort keys.",
    );
    assert.match(html, /data-session-sort="title">任务名称<\/button>/);
    assert.match(html, /data-session-sort="project">项目<\/button>/);
    assert.match(html, /data-session-sort="lastEventAt">最近活动<\/button>/);
    assert.match(html, /<td colspan="8" class="empty-state">/);
    assert.match(
      html,
      /id="session-sort-summary"[^>]*role="status"[^>]*aria-live="polite"/,
    );
    assert.match(
      html,
      /id="session-page-summary"[^>]*role="status"[^>]*aria-live="polite"/,
    );
    assert.match(html, /id="session-page-prev"/);
    assert.match(html, /id="session-page-next"/);
    assert.match(html, /id="session-page-size"/);
    assert.doesNotMatch(html, /id="session-scope"/);
    assert.match(html, /每行是一项当前可见任务/);
    assert.match(html, /已归档与不可见活动单独汇总/);
    assert.match(
      js,
      /function sessionSourceScopeLabel[\s\S]*active: ""[\s\S]*archived: "原始记录已归档"[\s\S]*missing: "原始记录已移出或缺失"/,
    );
    assert.match(js, /const scopeLabel = "Codex 当前可见且有正式名称的任务"/);
    assert.match(js, /第 \$\{integer\.format\(pageNumber\)\} \/ \$\{integer\.format\(pageCount\)\} 页/);
    assert.match(js, /\$\("#session-page-size"\)\.value = String\(state\.sessionLimit\)/);
    assert.doesNotMatch(js.slice(js.indexOf("function renderSessionCatalogControls"), js.indexOf("function renderSessions(")), /每页/);
    assert.match(html, /<label for="session-page-size">每页<\/label>/);
    assert.match(html, /id="session-filter-form"/);
    assert.match(js, /return `\/api\/v1\/sessions\/page\?\$\{parameters\}`/);
    assert.match(js, /offset:\s*String\(state\.sessionOffset\)/);
    assert.match(js, /limit:\s*String\(state\.sessionLimit\)/);
    assert.match(js, /sort:\s*state\.sessionSort\.key/);
    assert.match(js, /direction:\s*state\.sessionSort\.direction/);
    assert.match(js, /titleMode:\s*state\.settings\?\.sessionTitleDisplayMode \|\| "smart"/);
    assert.match(js, /scope:\s*"current"/);
    assert.match(js, /visibleTitledOnly:\s*"true"/);
    assert.match(js, /includeActivityAggregate:\s*String\(includeActivityAggregate\)/);
    assert.doesNotMatch(js, /parameters\.set\("sortTag"/);
    assert.doesNotMatch(js, /parameters\.set\("sort",\s*"sessionId"\)/);
    assert.doesNotMatch(js, /parameters\.set\("filterTag"/);
    assert.doesNotMatch(js, /parameters\.set\("includeHistoricalGhosts"/);
    assert.doesNotMatch(js, /parameters\.set\("taskVisibility"/);
    assert.doesNotMatch(js, /parameters\.set\("tag",\s*state\./);
    assert.match(
      js,
      /api\(requestedSessionCatalogPath\)[\s\S]*applySessionCatalogPage\(value\)[\s\S]*state\.sessionCatalogRequestKey = requestedSessionCatalogPath/s,
    );
    assert.match(js, /refreshSessionCatalog\(\{\s*resetOffset:\s*true\s*\}\)/);
    assert.doesNotMatch(js, /\/api\/v1\/sessions\?limit=200/);
    assert.doesNotMatch(js, /sortSessionRows\(/);
    assert.doesNotMatch(js, /sortedSessions\.slice\(0,\s*50\)/);
    assert.match(js, /catalogAuthoritative:\s*true/);
    assert.match(js, /scope:\s*nonBlank\(page\?\.scope\) \|\| state\.sessionScope/);
    assert.match(
      js,
      /archivedAndOther:\s*page\?\.archivedAndOther\s*\?\?\s*state\.sessionCatalog\?\.archivedAndOther\s*\?\?\s*null/,
    );
    assert.match(
      js,
      /sessionSortExplicit: false[\s\S]*if \(!state\.sessionSortExplicit \|\| state\.sessionSort\.key !== key\)[\s\S]*direction: "asc"[\s\S]*direction: "desc"[\s\S]*key: "lastEventAt", direction: "desc"[\s\S]*state\.sessionSortExplicit = false/s,
    );
    assert.match(
      js,
      /const sortText =[\s\S]*"默认：最近活动"[\s\S]*"升序" : "降序"[\s\S]*if \(sortSummary\.textContent !== sortText\) sortSummary\.textContent = sortText/,
    );
    const catalogHelpersStart = js.indexOf("function sessionCatalogPath(");
    const catalogHelpersEnd = js.indexOf(
      "\nfunction sessionRowsForRender",
      catalogHelpersStart,
    );
    assert.ok(
      catalogHelpersStart >= 0 && catalogHelpersEnd > catalogHelpersStart,
      "Session catalog request/response helpers could not be isolated.",
    );
    const catalogContext = {
      URLSearchParams,
      nonBlank: value => typeof value === "string" && value.trim()
        ? value.trim()
        : null,
      state: {
        sessionOffset: 0,
        sessionLimit: 50,
        sessionSort: { key: "lastEventAt", direction: "desc" },
        sessionFilter: "",
        sessionScope: "current",
        settings: { sessionTitleDisplayMode: "smart" },
      },
      result: null,
    };
    runInNewContext(
      `${js.slice(catalogHelpersStart, catalogHelpersEnd)}
      result = {
         path: sessionCatalogPath(),
         fastPath: sessionCatalogPath({ includeActivityAggregate: false })
       };
       applySessionCatalogPage({
         items: [], offset: 0, limit: 50, total: 0,
         sort: "lastEvent", direction: "desc", scope: "current",
         archivedAndOther: { exactDeltaTokens: 12 }
       });
       result.aggregate = state.sessionCatalog.archivedAndOther;`,
      catalogContext,
    );
    const request = new URL(catalogContext.result.path, "http://localhost");
    assert.equal(request.searchParams.get("scope"), "current");
    assert.equal(request.searchParams.get("visibleTitledOnly"), "true");
    assert.equal(request.searchParams.get("includeActivityAggregate"), "true");
    assert.equal(
      new URL(catalogContext.result.fastPath, "http://localhost")
        .searchParams.get("includeActivityAggregate"),
      "false",
    );
    assert.equal(request.searchParams.get("taskVisibility"), null);
    assert.equal(catalogContext.result.aggregate.exactDeltaTokens, 12);
    assert.match(js, /const visibleSessions = visibleSessionRows\(sessions\)/);
    assert.match(js, /project\.observedPath/);
    assert.doesNotMatch(js, /projectName\s*\|\|\s*item\.projectPath/);
    assert.match(
      css,
      /\[data-card-id="sessions"\]\s+\.table-wrap\s*\{[^}]*max-height:\s*min\(62vh,\s*900px\)[^}]*overflow:\s*auto[^}]*scrollbar-gutter:\s*stable[^}]*overscroll-behavior:\s*contain/s,
    );
    assert.match(
      css,
      /\[data-card-id="sessions"\]\s+thead th\s*\{[^}]*position:\s*sticky[^}]*top:\s*0[^}]*z-index:\s*2/s,
    );
    assert.match(
      css,
      /\.dashboard-grid\s*\{[^}]*grid-auto-flow:\s*row dense[^}]*align-items:\s*start/s,
    );
    assert.doesNotMatch(html, /id="session-lineage-toggle"/);
    assert.doesNotMatch(html, /id="session-historical-ghost-toggle"/);
    assert.match(html, /id="session-lineage-summary"[^>]*role="status"[^>]*aria-live="polite"/);
    assert.doesNotMatch(html, /id="session-tag-index"|id="session-tag-index-status"/);
    assert.match(js, /raw === "subagent"/);
    assert.doesNotMatch(js, />ID \$\{escapeHtml\(sessionShortId\(item\)\)\}<\/span>/);
    assert.match(js, /有来源关系 · 独立计量/);
    assert.match(js, /function renderArchivedAndOtherSessionRow\(summary\)/);
    assert.match(js, /data-session-summary="archived-and-other"/);
    assert.match(js, /分叉时继承的上下文不重复计算/);
    assert.doesNotMatch(css, /\.session-row\.child\s+\.session-title-stack::before/);
    assert.doesNotMatch(js, /function sessionHierarchyForRender\(sessions\)/);
    assert.doesNotMatch(js, /data-session-tree-toggle/);
    assert.match(js, /function optimisticallySortSessionCatalog\(\)/);
    assert.match(js, /state\.sessionCatalogRequestController\?\.abort\(\)/);
    assert.match(js, /当前页已即时排序 · 正在核对全部任务/);
    assert.match(css, /\.session-sort-button\.active\[data-direction="asc"\]::after/);
    assert.match(css, /\.session-sort-button\.active\[data-direction="desc"\]::after/);
    assert.match(
      css,
      /@media \(max-width: 1000px\)[\s\S]*?\.dashboard-nav\s*\{[^}]*overflow-y:\s*auto[^}]*flex-wrap:\s*wrap/s,
    );
    assert.match(
      css,
      /\.sr-only\s*\{[^}]*position:\s*absolute\s*!important[^}]*clip:\s*rect\(0, 0, 0, 0\)\s*!important/s,
    );
  }],
  ["task activity shows only active sessions with official Codex titles", () => {
    const start = js.indexOf("function visibleSessionRows(sessions)");
    const end = js.indexOf("\nfunction optimisticSessionSortValue", start);
    assert.ok(start >= 0 && end > start, "Visible-task filter could not be isolated.");
    const context = {
      sessionOfficialTitle: item => item.officialTitle || null,
      result: null,
    };
    runInNewContext(
      `${js.slice(start, end)}
       result = visibleSessionRows([
         { sessionId: "active-titled", officialTitle: "Visible", sourceScope: "active" },
         { sessionId: "active-untitled", sourceScope: "active" },
         { sessionId: "archived-titled", officialTitle: "Archived", sourceScope: "archived" },
       ]).map(item => item.sessionId);`,
      context,
    );
    assert.deepEqual([...context.result], ["active-titled"]);
  }],
  ["session sorting responds locally before the authoritative catalog refresh", () => {
    const start = js.indexOf("function optimisticSessionSortValue(item, key)");
    const end = js.indexOf("\nfunction projectTrustLabel", start);
    assert.ok(start >= 0 && end > start, "Optimistic session sort could not be isolated.");
    const context = {
      state: {
        sessionCatalog: {
          items: [
            { sessionId: "low", exactDeltaTokens: 10 },
            { sessionId: "high", exactDeltaTokens: 80 },
          ],
        },
        sessionSort: { key: "tokens", direction: "desc" },
        sessionCatalogOptimistic: false,
      },
      sessionExactDeltaTokens: item => item.exactDeltaTokens,
      isSessionActive: () => false,
      sessionDisplayTitle: item => item.sessionId,
      projectIdentityOf: () => ({ displayName: "project" }),
      sessionCoverageLabel: () => "",
      result: null,
    };
    runInNewContext(
      `${js.slice(start, end)}
       result = {
         changed: optimisticallySortSessionCatalog(),
         ids: state.sessionCatalog.items.map(item => item.sessionId),
         optimistic: state.sessionCatalogOptimistic,
       };`,
      context,
    );
    assert.equal(context.result.changed, true);
    assert.deepEqual([...context.result.ids], ["high", "low"]);
    assert.equal(context.result.optimistic, true);
  }],
  ["session catalog keeps naming provenance internally but removes inline editing and tag clutter", () => {
    const titleSource = js.match(
      /function sessionDisplayTitle\(item\)\s*\{[\s\S]*?\n\}/,
    )?.[0];
    assert.ok(titleSource, "Session title selection could not be isolated.");
    assert.match(titleSource, /item\?\.displayTitle/);
    assert.doesNotMatch(titleSource, /derivedTitle|promptPreview/);
    assert.match(js, /function sessionPromptPreview\(item\)/);
    assert.match(
      host,
      /private bool IncludeDetailedSessionText\(string\? requestedTitleMode = null\)[\s\S]*CaptureMessageContent[\s\S]*StringComparison\.OrdinalIgnoreCase/s,
    );
    assert.match(
      host,
      /var includeDerivedTitle = IncludeDetailedSessionText\(titleMode\);[\s\S]*TitleMode = titleMode \?\? "smart",[\s\S]*IncludeDerivedTitle = includeDerivedTitle/s,
    );
    assert.match(
      host,
      /_dashboardSnapshots = dashboardSnapshots[\s\S]*new DashboardSnapshotProvider\([\s\S]*repository,[\s\S]*\(\) => IncludeDetailedSessionText\(\)/s,
    );
    assert.match(
      dashboardSnapshotRepository,
      /GetDashboardLiveSnapshotAsync\([\s\S]*includeDerivedTitles: includeDetailedTitles/s,
    );
    assert.match(js, /function sessionOfficialTitle\(item\)/);
    assert.match(js, /item\?\.officialTitle/);
    assert.match(html, /id="setting-session-title-mode"/);
    assert.match(html, /优先使用 Codex 官方会话标题/);
    assert.match(html, /同名任务可在标题悬停提示中查看技术标识/);
    assert.match(html, /详细模式额外展示提示词上下文/);
    assert.match(js, /"displayTitle",\s*\n\s*"officialTitle",\s*\n\s*"officialTitleProvenance",\s*\n\s*"officialTitleUpdatedAt"/);
    assert.doesNotMatch(html, /session-tag-index|session-active-tag/);
    const catalogRender = js.slice(js.indexOf("function renderSessions("), js.indexOf("function renderArchivedAndOtherSessionRow"));
    assert.doesNotMatch(catalogRender, /data-session-tag|data-project-tag|data-project-alias|data-session-title-edit|data-session-runway/);
    assert.doesNotMatch(js, /\/api\/v1\/tags|\/tags`|\/alias`|\/title`/);
    assert.doesNotMatch(catalogRender, /data-session-title-edit/);
    assert.doesNotMatch(
      js,
      /refreshTagIndex|renderGlobalTagIndex|tagChips|addSessionTag|addProjectTag|removeCatalogTag|editProjectAlias|editSessionTitleAlias|selectSessionTagSort|toggleSessionTagFilter|handleSessionTagSelection/,
    );
    assert.doesNotMatch(js, /sessionFilterTag|sessionSortTag|tagIndexRevision/);
    assert.doesNotMatch(
      css,
      /\.session-tag-index|\.tag-chip|\.tag-sort-direction|\.inline-edit-action|\.search-form|\.search-results|\.search-hit|\.session-title-id/,
    );
    assert.match(js, /project\.repositoryId/);
    assert.match(js, /仓库 · \$\{escapeHtml\(project\.repositoryDisplayName/);
    assert.match(js, /临时工作副本 · \$\{escapeHtml\(project\.worktreeDisplayName/);
    assert.doesNotMatch(catalogRender, /工作树改名|仓库改名|data-project-alias-scope/);
    assert.doesNotMatch(
      js,
      /data-project-alias="[^"\n]*project\.displayAlias/,
      "An effective project alias must not prefill a different alias scope.",
    );
    assert.doesNotMatch(js, /留空恢复该层原名/);
    assert.match(css, /\.session-title-row/);
    assert.match(css, /\.session-prompt-preview span/);
  }],
  ["session identity distinguishes forks and subagents without fabricating missing deltas", () => {
    const helperStart = js.indexOf("function nonBlank");
    const helperEnd = js.indexOf("function selectedHistoryRange");
    assert.ok(helperStart >= 0 && helperEnd > helperStart, "Session helpers could not be isolated.");
    const helperSource = js.slice(helperStart, helperEnd);
    const rows = [
      {
        provider: "codex",
        sessionId: "root-session-01",
        sessionKind: "root",
        officialTitle: "Root official title",
        sourceScope: "active",
        exactDeltaTokens: 0,
        derivedTitle: "不得成为标题的正文",
        promptPreview: "不得成为标题的 Prompt 预览",
      },
      {
        provider: "codex",
        sessionId: "child-subagent-01",
        sessionKind: "subagent",
        parentSessionId: "root-session-01",
        agentNickname: "索引代理",
        sourceScope: "active",
      },
      {
        provider: "codex",
        sessionId: "child-fork-01",
        sessionKind: "fork",
        parentSessionId: "root-session-01",
        officialTitle: "Fork official title",
        sourceScope: "active",
      },
      {
        provider: "codex",
        sessionId: "technical-root-01",
        sessionKind: "root",
        taskVisibility: "technical_unattributed",
        officialTitle: "Archived task",
        sourceScope: "archived",
      },
    ];
    const context = {
      state: { settings: { sessionTitleDisplayMode: "stable" } },
      rows: structuredClone(rows),
      result: null,
    };
    runInNewContext(
      `const textCollator = new Intl.Collator("zh-CN", { numeric: true, sensitivity: "base" });\n`
        + `${helperSource}\n`
        + `result = {\n`
        + `  roots: visibleSessionRows(rows).map(item => item.sessionId),\n`
        + `  rootTitle: sessionDisplayTitle(rows[0]),\n`
        + `  untrustedRootTitle: sessionDisplayTitle({ sessionId: "named-root", sessionKind: "root", displayTitle: "来源不明标题", promptPreview: "正文" }),\n`
        + `  manualRootTitle: sessionDisplayTitle({ sessionId: "manual-root", sessionKind: "root", displayTitle: "手工名称", titleProvenance: "manual_alias" }),\n`
        + `  stableOfficialTitle: sessionDisplayTitle({ sessionId: "official-root", sessionKind: "root", officialTitle: "自动内容摘要", officialTitleProvenance: "codex_session_index" }),\n`
        + `  manualOfficialSecondary: sessionOfficialTitle({ sessionId: "manual-root", sessionKind: "root", displayTitle: "手工名称", titleProvenance: "manual_alias", officialTitle: "自动内容摘要", officialTitleProvenance: "codex_session_index" }),\n`
        + `  uuidShortId: shortSessionId("00000000-0000-4000-8000-00000000f001"),\n`
        + `  subagentTitle: sessionDisplayTitle(rows[1]),\n`
        + `  forkTitle: sessionDisplayTitle(rows[2]),\n`
        + `  technicalRootTitle: sessionDisplayTitle(rows[3]),\n`
        + `  manualChildTitle: sessionDisplayTitle({ sessionId: "manual-child", sessionKind: "subagent", displayTitle: "手工子任务名", titleProvenance: "manual_alias", agentNickname: "自动昵称" }),\n`
        + `  manualChildProvenance: sessionTitleProvenance({ sessionId: "manual-child", sessionKind: "subagent", displayTitle: "手工子任务名", titleProvenance: "manual_alias", agentNickname: "自动昵称" }),\n`
        + `  subagentIsRoot: isRootSession(rows[1]),\n`
        + `  zeroDelta: sessionExactDeltaTokens(rows[0]),\n`
        + `  missingDelta: sessionExactDeltaTokens(rows[1]),\n`
        + `  lowConfidenceProject: projectTrustLabel({ source: "observed_cwd", confidence: "low" }),\n`
        + `  unknownProject: projectTrustLabel({ source: "unknown", confidence: "unknown" }),\n`
        + `  merged: mergeSessionRows(\n`
        + `    [{ provider: "CODEX", sessionId: "ABC", lastEventAt: "2026-07-26T00:00:00Z" }],\n`
        + `    [{ provider: "codex", sessionId: "abc", derivedTitle: "保留标题" }],\n`
        + `  ),\n`
        + `  mergedPresentation: mergeSessionRows(\n`
        + `    [{ provider: "codex", sessionId: "stable", displayTitle: "错误实时正文", promptPreview: "错误实时预览", titleUpdatedAt: "2026-07-27T02:00:00Z", project: { displayName: "错误项目", tags: ["live"] } }],\n`
        + `    [{ provider: "codex", sessionId: "stable", displayTitle: "目录标题", promptPreview: "目录预览", titleUpdatedAt: "2026-07-27T01:00:00Z", project: { displayName: "目录项目", tags: ["catalog"] } }],\n`
        + `    { catalogAuthoritative: true },\n`
        + `  )[0],\n`
        + `  mergedExactDelta: mergeSessionRows(\n`
        + `    [{ provider: "codex", sessionId: "exact", exactDeltaTokens: null }],\n`
        + `    [{ provider: "codex", sessionId: "exact", exactDeltaTokens: 123 }],\n`
        + `  )[0].exactDeltaTokens,\n`
        + `};\n`
        + `state.settings.sessionTitleDisplayMode = "smart";\n`
        + `result.smartModeTitle = sessionDisplayTitle({ sessionId: "official-root", sessionKind: "root", officialTitle: "Codex 官方任务名", officialTitleProvenance: "codex_session_index" });\n`
        + `result.smartUnnamedRoot = sessionDisplayTitle({ sessionId: "unnamed-root", sessionKind: "root" });\n`
        + `result.smartUnnamedChild = sessionDisplayTitle({ sessionId: "unnamed-child", sessionKind: "subagent" });\n`
        + `result.smartMetadataRoot = sessionDisplayTitle({ sessionId: "metadata-root", sessionKind: "root", startedAt: "2026-07-27T01:23:00Z", project: { displayName: "tokenscope", source: "project_manifest" } });\n`
        + `result.smartRoleChild = sessionDisplayTitle({ sessionId: "role-child", sessionKind: "subagent", agentRole: "compatibility audit", project: { displayName: "tokenscope", source: "project_manifest" } });\n`
        + `result.smartTitledChild = sessionDisplayTitle({ sessionId: "titled-child", sessionKind: "subagent", officialTitle: "索引修复", officialTitleProvenance: "codex_session_index" });\n`
        + `result.smartTitledFork = sessionDisplayTitle({ sessionId: "titled-fork", sessionKind: "fork", officialTitle: "并行分支", officialTitleProvenance: "codex_session_index" });\n`
        + `state.settings.sessionTitleDisplayMode = "official";\n`
        + `result.officialModeTitle = sessionDisplayTitle({ sessionId: "official-root", sessionKind: "root", officialTitle: "自动内容摘要", officialTitleProvenance: "codex_session_index" });\n`
        + `result.all = visibleSessionRows(rows).map(item => item.sessionId);`,
      context,
    );
    assert.deepEqual(context.result.roots, ["root-session-01", "child-fork-01"]);
    assert.deepEqual(context.result.all, ["root-session-01", "child-fork-01"]);
    assert.equal(context.result.rootTitle, "任务");
    assert.equal(context.result.untrustedRootTitle, "任务");
    assert.equal(context.result.manualRootTitle, "手工名称");
    assert.equal(context.result.stableOfficialTitle, "任务");
    assert.equal(context.result.manualOfficialSecondary, "自动内容摘要");
    assert.equal(context.result.uuidShortId, "00000000f001");
    assert.equal(context.result.smartModeTitle, "Codex 官方任务名");
    assert.equal(context.result.smartUnnamedRoot, "未命名任务");
    assert.equal(context.result.smartUnnamedChild, "子代理");
    assert.equal(context.result.technicalRootTitle, "未命名后台活动");
    assert.match(
      context.result.smartMetadataRoot,
      /^未命名任务 · tokenscope · /,
    );
    assert.doesNotMatch(context.result.smartMetadataRoot, /metadata-roo/);
    assert.doesNotMatch(js, /class="session-title-id"/);
    assert.equal(
      context.result.smartRoleChild,
      "子代理 · compatibility audit",
    );
    assert.equal(context.result.smartTitledChild, "索引修复");
    assert.equal(context.result.smartTitledFork, "并行分支");
    assert.equal(context.result.officialModeTitle, "自动内容摘要");
    assert.equal(context.result.subagentTitle, "索引代理");
    assert.equal(context.result.forkTitle, "分支");
    assert.equal(context.result.manualChildTitle, "手工子任务名");
    assert.equal(context.result.manualChildProvenance, "manual_alias");
    assert.equal(context.result.subagentIsRoot, false);
    assert.equal(context.result.zeroDelta, 0);
    assert.equal(context.result.missingDelta, null);
    assert.equal(context.result.lowConfidenceProject, "按文件夹推测");
    assert.equal(context.result.unknownProject, "未归属");
    assert.equal(context.result.merged.length, 1);
    assert.equal(context.result.merged[0].derivedTitle, "保留标题");
    assert.equal(context.result.mergedPresentation.displayTitle, "目录标题");
    assert.equal(context.result.mergedPresentation.promptPreview, "目录预览");
    assert.equal(context.result.mergedPresentation.titleUpdatedAt, "2026-07-27T01:00:00Z");
    assert.equal(context.result.mergedPresentation.project.displayName, "目录项目");
    assert.equal(context.result.mergedPresentation.project.tags.join(","), "catalog");
    assert.equal(context.result.mergedExactDelta, 123);
  }],
  ["smart title helpers remain stable while the task table stays visually concise", () => {
    const helperStart = js.indexOf("function nonBlank");
    const helperEnd = js.indexOf("function selectedHistoryRange");
    assert.ok(helperStart >= 0 && helperEnd > helperStart, "Session helpers could not be isolated.");
    const helperSource = js.slice(helperStart, helperEnd);
    const context = {
      state: { settings: { sessionTitleDisplayMode: "stable" } },
      result: null,
    };
    runInNewContext(
      `${helperSource}\n`
        + `const item = {\n`
        + `  sessionId: "00000000-0000-4000-8000-00000000f001",\n`
        + `  sessionKind: "root",\n`
        + `  officialTitle: "来自会话内容的自动摘要",\n`
        + `  officialTitleProvenance: "codex_session_index",\n`
        + `  promptPreview: "来自 Prompt 的内容预览",\n`
        + `};\n`
        + `const manual = { ...item, displayTitle: "我的固定别名", titleProvenance: "manual_alias" };\n`
        + `result = {\n`
        + `  stable: {\n`
        + `    title: sessionDisplayTitle(item),\n`
        + `    manualTitle: sessionDisplayTitle(manual),\n`
        + `    showContentDerivedContext: sessionUsesOfficialTitle(),\n`
        + `  },\n`
        + `};\n`
        + `state.settings.sessionTitleDisplayMode = "smart";\n`
        + `result.smart = {\n`
        + `  title: sessionDisplayTitle(item),\n`
        + `  manualTitle: sessionDisplayTitle(manual),\n`
        + `  showContentDerivedContext: sessionShowsContentContext(),\n`
        + `  showOfficialSubtitle: sessionShowsOfficialSubtitle(),\n`
        + `};\n`
        + `state.settings.sessionTitleDisplayMode = "official";\n`
        + `result.official = {\n`
        + `  title: sessionDisplayTitle(item),\n`
        + `  manualTitle: sessionDisplayTitle(manual),\n`
        + `  officialTitle: sessionOfficialTitle(item),\n`
        + `  prompt: sessionPromptPreview(item),\n`
        + `  showContentDerivedContext: sessionShowsContentContext(),\n`
        + `};`,
      context,
    );
    assert.deepEqual(
      { ...context.result.smart },
      {
        title: "来自会话内容的自动摘要",
        manualTitle: "我的固定别名",
        showContentDerivedContext: false,
        showOfficialSubtitle: true,
      },
    );
    assert.deepEqual(
      { ...context.result.stable },
      {
        title: "任务",
        manualTitle: "我的固定别名",
        showContentDerivedContext: false,
      },
    );
    assert.deepEqual(
      { ...context.result.official },
      {
        title: "来自会话内容的自动摘要",
        manualTitle: "我的固定别名",
        officialTitle: "来自会话内容的自动摘要",
        prompt: "来自 Prompt 的内容预览",
        showContentDerivedContext: true,
      },
    );

    const catalogRenderStart = js.indexOf("const taskRows = visibleSessions.map");
    const catalogRenderEnd = js.indexOf("}).join(\"\");", catalogRenderStart);
    const catalogRender = catalogRenderStart >= 0 && catalogRenderEnd > catalogRenderStart
      ? js.slice(catalogRenderStart, catalogRenderEnd)
      : null;
    assert.ok(catalogRender, "Session-catalog rendering could not be isolated.");
    assert.doesNotMatch(catalogRender, /官方副标题|提示词摘要|Codex 官方标题/);
    assert.doesNotMatch(
      catalogRender,
      /class="session-title-id"[\s\S]*?ID \$\{escapeHtml\(sessionShortId\(item\)\)\}/,
    );

    const contentSessionStart = js.indexOf("sessionContainer.innerHTML =");
    const contentSessionEnd = js.indexOf(
      "\n}\n\nfunction normalizeDiagnosticState",
      contentSessionStart,
    );
    const contentSessionRender =
      contentSessionStart >= 0 && contentSessionEnd > contentSessionStart
        ? js.slice(contentSessionStart, contentSessionEnd)
        : null;
    assert.ok(contentSessionRender, "Content-session rendering could not be isolated.");
    assert.match(
      contentSessionRender,
      /const showOfficialTitleSubtitle = sessionShowsOfficialSubtitle\(\)/,
    );
    assert.match(
      contentSessionRender,
      /\$\{showOfficialTitleSubtitle && officialTitle && officialTitle !== title \? `<small class="session-official-title"[\s\S]*?<span>官方副标题<\/span>/,
    );
    assert.match(
      contentSessionRender,
      /\$\{officialTitleIsPrimary \? '<span class="session-title-source">Codex 官方标题<\/span>' : ""\}/,
    );
    assert.match(
      contentSessionRender,
      /const officialTitleSource =[\s\S]*?officialTitleProvenance[\s\S]*?titleSource === officialTitleSource/,
    );
    assert.match(
      contentSessionRender,
      /const promptPreview = sessionPromptPreview\(item\)[\s\S]*?showContentDerivedTitleContext && promptPreview[\s\S]*?<span>提示词摘要<\/span>/,
    );
    assert.doesNotMatch(
      contentSessionRender,
      /class="session-title-id"[\s\S]*?ID \$\{escapeHtml\(sessionShortId\(item\)\)\}/,
    );
  }],
  ["session-title SSE coalesces bursts into one authoritative trailing refresh", async () => {
    assert.match(
      js,
      /const sessionTitleRefreshMinimumMilliseconds = 5000;/,
    );
    assert.match(
      js,
      /function requestSessionTitleRefresh\(\)[\s\S]*state\.sessionTitleRefreshQueued = true;[\s\S]*scheduleSessionTitleRefresh\(\)/,
    );
    assert.match(
      js,
      /async function runSessionTitleRefresh\(\)[\s\S]*state\.sessionCatalogLoading[\s\S]*await refreshSessionCatalog\(\{ renderAfter: true \}\)[\s\S]*state\.lastSessionTitleRefresh = Date\.now\(\)/,
    );
    assert.match(
      js,
      /function acknowledgeSessionTitleRefresh\(revision\)[\s\S]*sessionTitleRefreshCommittedRevision[\s\S]*sessionTitleRefreshRevision/,
    );
    assert.match(
      js,
      /async function refreshSessionCatalog[\s\S]*const sessionTitleRevision = state\.sessionTitleRefreshRevision[\s\S]*acknowledgeSessionTitleRefresh\(sessionTitleRevision\)/,
    );
    assert.match(
      js,
      /async function refreshAuxiliary[\s\S]*const sessionTitleRevision = requestedCards\.sessions[\s\S]*acknowledgeSessionTitleRefresh\(sessionTitleRevision\)/,
    );
    assert.match(js, /eventName === "session_titles"/);
    assert.match(js, /eventName === "telemetry"\) requestTelemetryRefresh\(\)/);
    assert.match(host, /sessionTitleEvents = Channel\.CreateBounded<DateTimeOffset>/);
    assert.match(host, /telemetryEvents = Channel\.CreateBounded<DateTimeOffset>/);
    assert.match(
      host,
      /if \(sessionTitleEvents\.Reader\.TryRead[\s\S]*?else if \(telemetryEvents\.Reader\.TryRead/,
    );

    const schedulerStart = js.indexOf("function scheduleSessionTitleRefresh");
    const schedulerEnd = js.indexOf("\nfunction connectEvents", schedulerStart);
    assert.ok(
      schedulerStart >= 0 && schedulerEnd > schedulerStart,
      "Session-title scheduler could not be isolated.",
    );
    const timers = new Map();
    const catalogResolvers = [];
    let nextTimer = 0;
    let now = 10000;
    let catalogCalls = 0;
    let sessionsVisible = true;
    const context = {
      document: { hidden: false },
      token: "local-test-token",
      sessionTitleRefreshMinimumMilliseconds: 5000,
      state: {
        sessionTitleRefreshTimer: null,
        sessionTitleRefreshRunning: false,
        sessionTitleRefreshQueued: false,
        sessionTitleRefreshRevision: 0,
        sessionTitleRefreshCommittedRevision: 0,
        lastSessionTitleRefresh: 0,
        sessionCatalogLoading: false,
      },
      dashboardCardIsVisible: cardId =>
        cardId === "sessions" && sessionsVisible,
      Date: { now: () => now },
      setTimeout: (handler, delay) => {
        const handle = ++nextTimer;
        timers.set(handle, { handler, delay });
        return handle;
      },
      refreshSessionCatalog: () => {
        catalogCalls++;
        const revision = context.state.sessionTitleRefreshRevision;
        return new Promise(resolve => catalogResolvers.push(() => {
          context.acknowledgeSessionTitleRefresh(revision);
          resolve();
        }));
      },
      acknowledgeSessionTitleRefresh: revision => {
        context.state.sessionTitleRefreshCommittedRevision = Math.max(
          context.state.sessionTitleRefreshCommittedRevision,
          revision,
        );
        context.state.sessionTitleRefreshQueued =
          context.state.sessionTitleRefreshCommittedRevision
            < context.state.sessionTitleRefreshRevision;
      },
    };
    runInNewContext(js.slice(schedulerStart, schedulerEnd), context);
    const fireOnlyTimer = () => {
      assert.equal(timers.size, 1, "Expected exactly one coalesced title timer.");
      const [handle, timer] = [...timers.entries()][0];
      timers.delete(handle);
      now += timer.delay;
      timer.handler();
      return timer.delay;
    };

    for (let index = 0; index < 100; index++) {
      context.requestSessionTitleRefresh();
    }
    assert.equal(timers.size, 1, "A title burst scheduled more than one timer.");
    assert.equal(fireOnlyTimer(), 0, "The first title refresh was not immediate.");
    await Promise.resolve();
    assert.equal(catalogCalls, 1);
    assert.equal(context.state.sessionTitleRefreshRunning, true);

    for (let index = 0; index < 100; index++) {
      context.requestSessionTitleRefresh();
    }
    assert.equal(timers.size, 0, "An in-flight title refresh spawned parallel timers.");
    assert.equal(context.state.sessionTitleRefreshQueued, true);
    now += 100;
    catalogResolvers.shift()();
    await Promise.resolve();
    await Promise.resolve();
    assert.equal(timers.size, 1, "A burst during flight lost its one trailing refresh.");
    assert.equal(fireOnlyTimer(), 5000, "The trailing refresh ignored the minimum interval.");
    await Promise.resolve();
    assert.equal(catalogCalls, 2);
    catalogResolvers.shift()();
    await Promise.resolve();
    await Promise.resolve();
    assert.equal(context.state.sessionTitleRefreshRunning, false);
    assert.equal(context.state.sessionTitleRefreshQueued, false);
    assert.equal(timers.size, 0);

    context.state.sessionCatalogLoading = true;
    const authoritativeRevisionAtStart = context.state.sessionTitleRefreshRevision;
    context.requestSessionTitleRefresh();
    assert.equal(fireOnlyTimer(), 5000);
    await Promise.resolve();
    assert.equal(catalogCalls, 2, "Title SSE aborted a concurrent authoritative catalog read.");
    assert.equal(context.state.sessionTitleRefreshQueued, true);
    context.state.sessionCatalogLoading = false;
    context.acknowledgeSessionTitleRefresh(authoritativeRevisionAtStart);
    context.scheduleSessionTitleRefresh();
    assert.equal(fireOnlyTimer(), 0);
    await Promise.resolve();
    assert.equal(catalogCalls, 3, "The deferred title refresh did not resume after catalog idle.");
    catalogResolvers.shift()();
    await Promise.resolve();
    await Promise.resolve();

    context.requestSessionTitleRefresh();
    assert.equal(timers.size, 1);
    context.acknowledgeSessionTitleRefresh(context.state.sessionTitleRefreshRevision);
    fireOnlyTimer();
    await Promise.resolve();
    assert.equal(
      catalogCalls,
      3,
      "An authoritative catalog completion did not cancel redundant trailing work.",
    );

    sessionsVisible = false;
    for (let index = 0; index < 20; index++) {
      context.requestSessionTitleRefresh();
    }
    assert.equal(
      timers.size,
      0,
      "An overlay or hidden sessions card scheduled an invisible catalog read.",
    );
    assert.equal(catalogCalls, 3);
    sessionsVisible = true;
    context.scheduleSessionTitleRefresh();
    assert.equal(
      timers.size,
      1,
      "Restoring the sessions card did not coalesce its pending title refresh.",
    );
    fireOnlyTimer();
    await Promise.resolve();
    assert.equal(catalogCalls, 4);
    catalogResolvers.shift()();
    await Promise.resolve();
    await Promise.resolve();

    const stopStart = js.indexOf("function stopPageActivity");
    const stopEnd = js.indexOf("\nfunction requestTelemetryRefresh", stopStart);
    const auxiliaryStart = js.indexOf("async function refreshAuxiliary");
    const auxiliaryEnd = js.indexOf("\nfunction scheduleLowPriorityAuxiliary", auxiliaryStart);
    assert.match(
      js.slice(stopStart, stopEnd),
      /clearTimeout\(state\.sessionTitleRefreshTimer\)[\s\S]*state\.sessionTitleRefreshTimer = null/,
    );
    assert.match(
      js.slice(auxiliaryStart, auxiliaryEnd),
      /state\.sessionTitleRefreshQueued[\s\S]*!state\.sessionTitleRefreshRunning[\s\S]*!state\.sessionCatalogLoading[\s\S]*scheduleSessionTitleRefresh\(\)/,
      "The foreground auxiliary pass did not restore a queued hidden title refresh.",
    );
  }],
  ["history chart uses selectable real-time buckets and preserves observation gaps", () => {
    for (const [hours, minutes] of [
      [1, 1],
      [6, 2],
      [24, 5],
      [168, 240],
      [720, 360],
      [2160, 1440],
    ]) {
      assert.match(html, new RegExp(`data-history-range="${hours}"`));
      assert.match(
        js,
        new RegExp(`${hours}: \\{ key: "${hours}", hours: ${hours}, bucketMinutes: ${minutes}`),
      );
    }
    assert.match(html, /data-history-range="all"/);
    assert.match(html, /data-history-range="custom"/);
    assert.match(html, /id="history-custom-from" type="date"/);
    assert.match(html, /id="history-custom-to" type="date"/);
    assert.match(html, /id="history-coverage"[^>]*aria-live="polite"/);
    assert.match(js, /parameters\.set\("all", "true"\)/);
    assert.match(js, /parameters\.set\("from", range\.from\.toISOString\(\)\)/);
    assert.match(js, /parameters\.set\("to", range\.to\.toISOString\(\)\)/);
    assert.match(js, /dashboardViewPreferencesKey = "tokenscope-dashboard-view-v1"/);
    assert.match(js, /historyRangeKey: state\.historyRangeKey/);
    assert.match(js, /hasSamples:\s*!missingTotal && \(item\.hasSamples\s*===\s*true/);
    assert.match(js, /const observed = points\.filter\(item => item\.hasSamples\)/);
    assert.match(js, /const missing = tokenFlowBreaksContinuity\(point\);\s*if \(missing \|\| gap\)/);
    assert.match(js, /\(item\.time - start\)\s*\/\s*\(end - start\)/);
    assert.match(js, /本地精确事件流在此桶未记录 Token 事件/);
    assert.match(js, /来源链在此重建/);
    assert.match(js, /个无观测桶/);
    assert.match(js, /个来源缺口桶/);
    assert.match(js, /points\.filter\(tokenFlowBreaksContinuity\)\.length/);
    assert.match(js, /missingRun <= maximumShortGapBuckets/);
    assert.match(js, /clearTokenFlowGapPresentation\(gapLine, gapMarkers\)/);
    assert.match(js, /series\.exactCoverageStart/);
    assert.match(js, /series\.estimatedCoverageStart/);
    assert.match(js, /数据库可用覆盖（精确 \+ 估算）/);
    assert.match(js, /数据库精确数据覆盖/);
    assert.match(css, /\.history-chart \.point-marker\s*\{[\s\S]*aspect-ratio:\s*1 \/ 1/s);
    assert.match(
      js,
      /async function refreshHistorySeriesOnly\(\)[\s\S]*?if \(requestedRange\.invalid\)[\s\S]*?historySeriesPath\(requestedRange\)/,
    );
    assert.match(html, /<path class="gap-path"><\/path>/);
    assert.doesNotMatch(css, /\.history-chart \.gap-path\s*\{[^}]*display:\s*none/s);
    assert.match(js, /function tokenFlowGapBridgePath\(\) \{\s*return "";\s*\}/);
    assert.match(html, /未观测断线 · 虚线边界表示已确认的来源缺口/);
    const gapStart = js.indexOf("function tokenFlowTimeCoverageState");
    const gapEnd = js.indexOf("\nfunction clearHistoryHover", gapStart);
    assert.ok(gapStart >= 0 && gapEnd > gapStart, "History gap logic could not be isolated.");
    const gapContext = {
      shortPoints: [
        { hasSamples: true, totalTokens: 10 },
        { hasSamples: false, totalTokens: 0, coverageState: "source_gap" },
        { hasSamples: true, totalTokens: 20 },
      ],
      longPoints: [
        { hasSamples: true },
        { hasSamples: false },
        { hasSamples: false },
        { hasSamples: false },
        { hasSamples: false },
        { hasSamples: true },
      ],
      shortResult: null,
      longResult: null,
    };
    runInNewContext(
      `${js.slice(gapStart, gapEnd)}
      shortResult = historyGapPresentation(shortPoints);
      longResult = historyGapPresentation(longPoints);`,
      gapContext,
    );
    assert.equal(JSON.stringify(gapContext.shortResult.shortGapPairs), "[[0,2]]");
    assert.equal(gapContext.shortResult.maximumMissingRun, 1);
    assert.ok(Math.abs(gapContext.shortResult.coveragePercent - 200 / 3) < 1e-10);
    assert.equal(JSON.stringify(gapContext.longResult.shortGapPairs), "[]");
    assert.equal(gapContext.longResult.maximumMissingRun, 4);
    assert.deepEqual(
      gapContext.shortPoints.map(point => point.totalTokens),
      [10, 0, 20],
      "Gap presentation must not rewrite or count token values.",
    );
    const historyCard = html.match(
      /<section[^>]*data-card-id="history"[\s\S]*?<\/section>/,
    )?.[0];
    assert.ok(historyCard, "The history card could not be isolated.");
    assert.equal(
      [...historyCard.matchAll(/<circle\b/g)].length,
      0,
      "The history series must not allocate one SVG circle per bucket.",
    );
    assert.match(historyCard, /<span class="point-marker"[^>]*hidden/);
    assert.match(js, /left:\s*0,\s*right:\s*900/s);
    assert.match(css, /\.history-chart \.line-path\s*\{[^}]*stroke-linecap:\s*round[^}]*stroke-linejoin:\s*round/s);
    assert.match(css, /\.history-chart \.point-marker\s*\{[^}]*width:\s*9px[^}]*height:\s*9px[^}]*border-radius:\s*50%/s);
    assert.match(html, /id="history-unknown-tail"[^>]*hidden/);
    assert.match(html, /id="history-tail-status"[^>]*aria-live="polite"/);
    assert.match(css, /\.token-flow-unknown-tail rect\s*\{[^}]*fill:/s);
    assert.match(css, /\.token-flow-unknown-tail line\s*\{[^}]*stroke-dasharray:/s);
    assert.match(js, /不延长曲线、不拟合且不补零/);
    assert.match(
      js,
      /state\.accountingMode === "inclusive" && showingEstimate[\s\S]*\? "可用数据截至"[\s\S]*: "精确观测截至"/,
      "Estimated history coverage must not be presented as an exact-observation boundary.",
    );
    const tailStart = js.indexOf("function tokenFlowTimeCoverageState");
    const tailEnd = js.indexOf("\nfunction historyGapPresentation", tailStart);
    const tailContext = {
      tail: null,
      singleTail: null,
      inclusiveSingleTail: null,
      noTailExact: "unset",
      noTailInclusive: "unset",
      allUnknown: "unset",
      singleTailWindow: null,
      twoTailWindow: null,
      noTailWindow: null,
      dataGeometry: null,
    };
    runInNewContext(
      `${js.slice(tailStart, tailEnd)}
      tail = tokenFlowTrailingUnknown([
        { bucketStart: "1970-01-01T00:00:00.000Z", coverageState: "exact", hasSamples: true },
        { bucketStart: "1970-01-01T00:01:00.000Z", coverageState: "no_event" },
        { bucketStart: "1970-01-01T00:02:00.000Z", coverageState: "source_gap" },
        { bucketStart: "1970-01-01T00:03:00.000Z", coverageState: "unavailable" },
      ], 60000, 90000);
      singleTail = tokenFlowTrailingUnknown([
        { bucketStart: "1970-01-01T00:00:00.000Z", coverageState: "exact", hasSamples: true },
        { bucketStart: "1970-01-01T00:01:00.000Z", coverageState: "unavailable" },
      ], 60000);
      inclusiveSingleTail = tokenFlowTrailingUnknown([
        { bucketStart: "1970-01-01T00:00:00.000Z", coverageState: "estimated", hasEstimatedSamples: true },
        { bucketStart: "1970-01-01T00:01:00.000Z", coverageState: "source_gap" },
      ], 60000);
      noTailExact = tokenFlowTrailingUnknown([
        { bucketStart: "1970-01-01T00:00:00.000Z", coverageState: "exact", hasSamples: true },
        { bucketStart: "1970-01-01T00:01:00.000Z", coverageState: "pending" },
      ], 60000);
      noTailInclusive = tokenFlowTrailingUnknown([
        { bucketStart: "1970-01-01T00:00:00.000Z", coverageState: "estimated", hasEstimatedSamples: true },
        { bucketStart: "1970-01-01T00:01:00.000Z", coverageState: "pending" },
      ], 60000);
      allUnknown = tokenFlowTrailingUnknown([
        { bucketStart: "1970-01-01T00:00:00.000Z", coverageState: "unavailable" },
      ], 60000);
      singleTailWindow = tokenFlowUnknownTailPlotWindow(
        tokenFlowPlotWindow([
          { time: 0 }, { time: 60000 },
        ], 0, 120000),
        singleTail,
        120000,
      );
      twoTailWindow = tokenFlowUnknownTailPlotWindow(
        tokenFlowPlotWindow([
          { time: 0 }, { time: 60000 }, { time: 120000 }, { time: 180000 },
        ], 0, 240000),
        tail,
        240000,
      );
      noTailWindow = tokenFlowUnknownTailPlotWindow(
        tokenFlowPlotWindow([{ time: 0 }, { time: 60000 }], 0, 120000),
        noTailExact,
        120000,
      );
      ${js.slice(
        js.indexOf("function advancedAnalyticsPathData("),
        js.indexOf("\nfunction advancedAnalyticsProvenanceLabel", js.indexOf("function advancedAnalyticsPathData(")),
      )}
      dataGeometry = advancedAnalyticsPathData([
        { bucketStart: "1970-01-01T00:00:00.000Z", totalTokens: 10, coverageState: "exact", hasSamples: true },
        { bucketStart: "1970-01-01T00:00:30.000Z", totalTokens: 20, coverageState: "exact", hasSamples: true },
        { bucketStart: "1970-01-01T00:01:00.000Z", totalTokens: 0, coverageState: "unavailable" },
      ], singleTailWindow.start, singleTailWindow.end, 20);`,
      tailContext,
    );
    assert.equal(tailContext.tail.cutoff, 90000);
    assert.equal(tailContext.tail.reason, "source_gap");
    assert.equal(tailContext.tail.unknownBucketCount, 2);
    assert.equal(tailContext.tail.lastUnknownAt, 180000);
    assert.equal(tailContext.singleTail.cutoff, 60000);
    assert.equal(tailContext.singleTail.lastUnknownAt, 60000);
    assert.equal(tailContext.inclusiveSingleTail.cutoff, 60000);
    assert.equal(tailContext.inclusiveSingleTail.reason, "source_gap");
    assert.equal(tailContext.noTailExact, null);
    assert.equal(tailContext.noTailInclusive, null);
    assert.equal(tailContext.allUnknown, null);
    assert.equal(tailContext.singleTailWindow.end, 120000);
    assert.equal(tailContext.twoTailWindow.end, 240000);
    assert.equal(tailContext.noTailWindow.end, 60000);
    assert.equal(tailContext.dataGeometry.points.at(-1).x, 225);
    assert.ok(
      tailContext.dataGeometry.points.every(point => point.x < 450),
      "Expanding the overlay domain must not extend the exact data path to the cutoff line.",
    );
    const renderTailStart = js.indexOf("function clearTokenFlowUnknownTail");
    const renderTailEnd = js.indexOf("\nfunction historyGapPresentation", renderTailStart);
    const lineAttributes = {};
    const rectAttributes = {};
    const renderTailContext = {
      group: {
        hidden: true,
        querySelector(selector) {
          const attributes = selector === "rect" ? rectAttributes : lineAttributes;
          return { setAttribute(name, value) { attributes[name] = value; } };
        },
      },
      label: {
        hidden: true,
        style: {},
        dataset: {},
        removeAttribute(name) { delete this.dataset[name]; },
      },
      result: false,
    };
    runInNewContext(
      `${js.slice(renderTailStart, renderTailEnd)}
      result = renderTokenFlowUnknownTail({
        group, label,
        tail: { cutoff: 995, bucketMilliseconds: 10 },
        start: 0, end: 1000, left: 0, right: 900, top: 20, bottom: 225,
        labelText: "精确观测截至",
      });`,
      renderTailContext,
    );
    assert.equal(renderTailContext.result, true);
    assert.equal(lineAttributes.x1, "895.50");
    assert.equal(lineAttributes.x2, "895.50");
    assert.equal(rectAttributes.x, "895.50");
    assert.equal(rectAttributes.width, "4.50");
    const singleLineAttributes = {};
    const singleRectAttributes = {};
    const singleRenderContext = {
      group: {
        hidden: true,
        querySelector(selector) {
          const attributes = selector === "rect"
            ? singleRectAttributes
            : singleLineAttributes;
          return { setAttribute(name, value) { attributes[name] = value; } };
        },
      },
      label: {
        hidden: true,
        style: {},
        dataset: {},
        removeAttribute(name) { delete this.dataset[name]; },
      },
      result: false,
    };
    runInNewContext(
      `${js.slice(renderTailStart, renderTailEnd)}
      result = renderTokenFlowUnknownTail({
        group, label,
        tail: { cutoff: 60000, lastUnknownAt: 60000, bucketMilliseconds: 60000 },
        start: 0, end: 120000, left: 0, right: 900, top: 20, bottom: 225,
        labelText: "精确观测截至",
      });`,
      singleRenderContext,
    );
    assert.equal(singleRenderContext.result, true);
    assert.equal(singleLineAttributes.x1, "450.00");
    assert.equal(singleLineAttributes.x2, "450.00");
    assert.equal(singleRectAttributes.x, "450.00");
    assert.equal(singleRectAttributes.width, "450.00");
    assert.match(
      js,
      /const basePlotWindow = tokenFlowPlotWindow\(points, start, end\)[\s\S]*tokenFlowUnknownTailPlotWindow\([\s\S]*basePlotWindow,[\s\S]*trailingUnknown,[\s\S]*end,[\s\S]*const plotDuration = Math\.max\(1, end - start\)[\s\S]*\(item\.time - start\) \/ plotDuration/,
      "History bucket starts must scale through the full 0-900 plot width.",
    );
    assert.match(
      js,
      /const basePlotWindow = tokenFlowPlotWindow\([\s\S]*const trailingUnknown = tokenFlowTrailingUnknown\([\s\S]*const plotWindow = tokenFlowUnknownTailPlotWindow\([\s\S]*advancedAnalyticsPathData\([\s\S]*plotWindow\.start,[\s\S]*plotWindow\.end/,
      "Advanced flow must share the expanded unknown-tail time domain without extending the data path.",
    );
  }],
  ["Token flow marks source gaps without drawing a synthetic bridge", () => {
    const gapStart = js.indexOf("function tokenFlowTimeCoverageState");
    const gapEnd = js.indexOf("\nfunction clearHistoryHover", gapStart);
    assert.ok(gapStart >= 0 && gapEnd > gapStart, "History gap logic could not be isolated.");
    const context = { result: null };
    runInNewContext(
      `${js.slice(gapStart, gapEnd)}
      const points = [
        { x: 100, y: 80, hasSamples: true, coverageState: "exact", totalTokens: 30 },
        { x: 200, y: 220, hasSamples: false, coverageState: "source_gap", totalTokens: 0 },
        { x: 300, y: 60, hasSamples: true, coverageState: "exact", totalTokens: 50 },
      ];
      const presentation = historyGapPresentation(points);
      const longPoints = [
        { x: 50, y: 70, hasSamples: true, coverageState: "exact", totalTokens: 40 },
        ...Array.from({ length: 4 }, (_, index) => ({
          x: 150 + index * 100,
          y: 220,
          hasSamples: false,
          coverageState: "source_gap",
          totalTokens: 0,
        })),
        { x: 550, y: 50, hasSamples: true, coverageState: "exact", totalTokens: 60 },
      ];
      const longPresentation = historyGapPresentation(longPoints);
      result = {
        bridgePath: tokenFlowGapBridgePath(),
        markers: tokenFlowGapMarkers(points, presentation.gapSpans),
        shortSpans: presentation.gapSpans,
        longMarkers: tokenFlowGapMarkers(longPoints, longPresentation.gapSpans),
        longSpans: longPresentation.gapSpans,
        tokenValues: points.map(point => point.totalTokens),
      };`,
      context,
    );
    const result = JSON.parse(JSON.stringify(context.result));
    assert.equal(result.bridgePath, "");
    assert.equal(result.markers.length, 1);
    assert.equal(result.shortSpans.length, 1);
    assert.equal(result.shortSpans[0].missingCount, 1);
    assert.equal(result.longMarkers.length, 1);
    assert.equal(result.longSpans.length, 1);
    assert.equal(result.longSpans[0].missingCount, 4);
    assert.match(result.longMarkers[0], /gap-marker long/);
    assert.match(result.longMarkers[0], /4 个时间桶/);
    assert.deepEqual(result.tokenValues, [30, 0, 50]);
    assert.match(result.markers[0], /来源缺口/);
    assert.match(html, /class="gap-markers"/);
    assert.match(css, /\.history-chart \.gap-marker\s*\{/);
  }],
  ["history clearing removes source-gap markers before empty or new ranges render", () => {
    const clearStart = js.indexOf("function clearTokenFlowGapPresentation");
    const clearEnd = js.indexOf("\nfunction clearHistoryHover", clearStart);
    assert.ok(clearStart >= 0 && clearEnd > clearStart, "History gap clear helper could not be isolated.");
    const context = {
      gapLine: {
        value: "old bridge",
        setAttribute(name, value) {
          if (name === "d") this.value = value;
        },
      },
      gapMarkers: { innerHTML: "<g>old range</g>" },
      result: null,
    };
    runInNewContext(
      `${js.slice(clearStart, clearEnd)}
      clearTokenFlowGapPresentation(gapLine, gapMarkers);
      result = { path: gapLine.value, markers: gapMarkers.innerHTML };`,
      context,
    );
    assert.deepEqual(
      JSON.parse(JSON.stringify(context.result)),
      { path: "", markers: "" },
    );
    const renderStart = js.indexOf("function renderHistory(series)");
    const renderEnd = js.indexOf("\nfunction renderDimension", renderStart);
    const renderSource = js.slice(renderStart, renderEnd);
    const clearCall = renderSource.indexOf("clearTokenFlowGapPresentation(gapLine, gapMarkers)");
    const emptyBranch = renderSource.indexOf("if (!series)");
    assert.ok(clearCall >= 0 && clearCall < emptyBranch);
  }],
  ["project ranking selects 24 hours, 7 days, 30 days, or lifetime", () => {
    for (const hours of [24, 168, 720, 0]) {
      assert.match(html, new RegExp(`data-usage-range="${hours}"`));
    }
    assert.match(js, /usageRangeHours:\s*\[0, 24, 168, 720\]\.includes/);
    assert.match(js, /\/api\/v1\/analytics\/usage\?hours=\$\{state\.usageRangeHours\}&limit=12/);
    assert.match(js, /data\.lifetime \? "全部历史"/);
    assert.match(js, /按全部历史精确 Token 排序/);
    assert.match(js, /usageRangeHours: state\.usageRangeHours/);
  }],
  ["content session summaries keep the session title primary and project secondary", () => {
    const contentSessionStart = js.indexOf("sessionContainer.innerHTML =");
    const contentSessionEnd = js.indexOf(
      "\n}\n\nfunction normalizeDiagnosticState",
      contentSessionStart,
    );
    const contentSessionRender = contentSessionStart >= 0 && contentSessionEnd > contentSessionStart
      ? js.slice(contentSessionStart, contentSessionEnd)
      : null;
    assert.ok(contentSessionRender, "Content-session rendering could not be isolated.");
    assert.match(contentSessionRender, /const title = sessionDisplayTitle\(item\)/);
    assert.match(contentSessionRender, /const officialTitle = sessionOfficialTitle\(item\)/);
    assert.match(
      contentSessionRender,
      /<strong title="\$\{escapeHtml\(title\)\}\$\{sessionId \? ` · 技术标识/,
    );
    assert.doesNotMatch(contentSessionRender, /class="session-title-id"/);
    assert.match(contentSessionRender, /Codex 官方标题/);
    assert.match(contentSessionRender, /<span>官方副标题<\/span>/);
    assert.match(contentSessionRender, /<small><span\$\{project\.path/);
    assert.doesNotMatch(contentSessionRender, /<strong[^>]*>\$\{escapeHtml\(label\)\}<\/strong>/);
  }],
  ["the duplicate today-token card is removed while task deltas remain exact", () => {
    assert.doesNotMatch(html, /data-card-id="tokens"|id="today-delta"/);
    assert.doesNotMatch(settings, /"tokens"/);
    assert.match(
      js,
      /function formatCompactCardInteger\(value\)[\s\S]*view === "compact" \? formatInteger\(value\) : formatTokens\(value\)/,
    );
    assert.match(html, /data-session-sort="tokens">Token 用量<\/button>/);
    assert.match(js, /const exactDelta = sessionExactDeltaTokens\(item\)/);
    assert.match(js, /const exactDeltaLabel = exactDelta == null \? "未覆盖" : formatTokens\(exactDelta\)/);
    assert.match(js, /Number\.isFinite\(item\.periodExactDeltaTokens\)/);
    assert.match(
      js,
      /hasExactDelta \? `\$\{formatTokens\(item\.periodExactDeltaTokens\)\} Token` : "未覆盖"/,
    );
    assert.doesNotMatch(html, /indexed-tokens|累计快照|会话累计/);
    assert.doesNotMatch(js, /attributedIndexedTokens|cumulativeSnapshotTokens/);
    assert.doesNotMatch(js, /item\.totalUsage\?\.reportedTotalTokens/);
  }],
  ["unsampled core and auxiliary surfaces never initialize or fail as false zero", () => {
    for (const id of [
      "active-session-count",
      "indexed-session-count",
      "child-session-count",
      "overlay-sessions",
      "content-message-count",
      "content-session-count",
      "content-character-count",
      "content-window",
    ]) {
      assert.match(
        html,
        new RegExp(`id="${id}"[^>]*>读取中<`),
        `${id} must initialize as unknown.`,
      );
    }
    assert.match(js, /const refreshOverview = api\([\s\S]*"\/api\/v1\/live"/);
    assert.match(js, /const refreshProcesses = api\("\/api\/v1\/processes", \{/);
    assert.match(
      js,
      /await Promise\.all\(\[refreshOverview, refreshProcesses\]\)/,
    );
    assert.match(js, /overviewError:\s*null/);
    assert.match(js, /processesError:\s*null/);
    assert.match(js, /contentAnalyticsError:\s*null/);
    assert.match(js, /contentSessionsError:\s*null/);
    assert.match(js, /setUnavailableContent\("等待首次内容聚合状态。"\)/);
    assert.match(
      js,
      /if \(captureState === false\)[\s\S]*setUnavailableContent\("内容分析已停用；没有执行聚合。"\)/,
    );
    assert.match(js, /formatInteger\(snapshot\.messageCount\)/);
    assert.match(js, /formatInteger\(snapshot\.sessionCount\)/);
    assert.match(js, /formatTokens\(snapshot\.characterCount\)/);
    assert.doesNotMatch(
      js,
      /snapshot\.(?:messageCount|sessionCount|characterCount|windowHours)\s*\|\|\s*0/,
    );
  }],
  ["auxiliary refreshes preserve last good values only with explicit stale provenance", () => {
    assert.match(
      js,
      /dashboardLastGoodCacheKey = "tokenscope-dashboard-last-good-v2"/,
    );
    assert.match(js, /function saveLastGoodDashboardSlice\(name, value, requestKey, account = null, receivedAt = Date\.now\(\)\)/);
    assert.match(js, /lastGoodDashboardCache\.slices\[name\] = \{ savedAt: new Date\(receivedAt\)\.toISOString\(\), requestKey, value \}/);
    assert.match(
      js,
      /if \(!slice \|\| slice\.requestKey !== requestKey\) return null;/,
    );
    assert.match(
      js,
      /const cachedUsageAnalyticsAt = hydrateLastGoodSlice\(\s*"usageAnalytics",\s*initialUsageAnalyticsRequestKey/,
      "The slow usage-dimension card must hydrate its last good value before the background refresh.",
    );
    assert.match(
      js,
      /saveLastGoodDashboardSlice\(\s*"usageAnalytics",\s*usage\.value,\s*requestedUsageAnalyticsPath/,
    );
    assert.match(
      js,
      /cacheProvenance:\s*\{\s*overview: false,\s*usageSummary: false,\s*usageCapacity: false,\s*usageAnalytics: false,\s*sessionCatalog: false,\s*historySeries: false/s,
    );
    const usageFreshnessStart = js.indexOf(
      "function usageAnalyticsSnapshotDate",
    );
    const usageFreshnessEnd = js.indexOf(
      "\nfunction formatBytes",
      usageFreshnessStart,
    );
    const usageFreshnessContext = {
      Date,
      formatRelative: () => "2 分钟前",
      result: null,
    };
    runInNewContext(
      `${js.slice(usageFreshnessStart, usageFreshnessEnd)}
      result = {
        fresh: usageAnalyticsFreshnessPresentation(
          { generatedAt: "2026-08-30T00:00:00Z" },
          null,
          false,
          Date.parse("2026-08-30T00:00:10Z"),
        ),
        serverCached: usageAnalyticsFreshnessPresentation(
          { generatedAt: "2026-08-30T00:00:00Z" },
          null,
          false,
          Date.parse("2026-08-30T00:02:00Z"),
        ),
        browserCached: usageAnalyticsFreshnessPresentation(
          { generatedAt: "2026-08-01T00:00:00Z" },
          null,
          true,
          Date.parse("2026-08-30T00:00:00Z"),
        ),
        unknownTime: usageAnalyticsFreshnessPresentation(
          {},
          null,
          false,
          Date.parse("2026-08-30T00:00:00Z"),
        ),
      };`,
      usageFreshnessContext,
    );
    assert.equal(usageFreshnessContext.result.fresh.badge, "精确增量");
    assert.equal(usageFreshnessContext.result.fresh.stale, false);
    assert.equal(usageFreshnessContext.result.serverCached.badge, "缓存 2 分钟");
    assert.equal(usageFreshnessContext.result.serverCached.statusLabel, "服务端缓存");
    assert.equal(usageFreshnessContext.result.serverCached.stale, true);
    assert.match(usageFreshnessContext.result.serverCached.prefix, /服务端缓存快照/);
    assert.equal(usageFreshnessContext.result.browserCached.badge, "本地缓存");
    assert.equal(usageFreshnessContext.result.browserCached.stale, true);
    assert.match(usageFreshnessContext.result.browserCached.prefix, /本地上次有效数据/);
    assert.equal(usageFreshnessContext.result.unknownTime.badge, "时间未知");
    assert.match(usageFreshnessContext.result.unknownTime.prefix, /不把本次取回时间/);
    assert.match(
      js,
      /state\.usageAnalyticsLastSuccess = usageAnalyticsSnapshotDate\(usage\.value\);[\s\S]*?state\.cacheProvenance\.usageAnalytics = false;/,
    );
    assert.match(js, /上次有效数据/);
    assert.match(app, /private const int StableDashboardPort = 48_271;/);
    assert.match(
      app,
      /preferredPort:\s*smokeTest \|\| launchOptions\.IsolatedInstance \? null : StableDashboardPort/,
    );
    assert.doesNotMatch(host, /IsLoopbackPortAvailable/);
    assert.match(
      host,
      /_preferredPort is not \{ \} preferredPort[\s\S]*StartOnPortAsync\(0,[\s\S]*StartOnPortAsync\(preferredPort,[\s\S]*catch \(Exception exception\) when \(IsAddressAlreadyInUse\(exception\)\)[\s\S]*StartOnPortAsync\(0,/s,
    );
    assert.match(
      host,
      /SocketErrorCode:\s*SocketError\.AddressAlreadyInUse/,
    );
    for (const field of [
      "usageAnalyticsLastSuccess",
      "historySeriesLastSuccess",
      "contentAnalyticsLastSuccess",
      "contentSessionsLastSuccess",
      "compatibilityLastSuccess",
      "backfillLastSuccess",
      "contentStorageLastSuccess",
      "sourceDoctorLastSuccess",
    ]) {
      assert.match(js, new RegExp(`${field}:\\s*null`));
    }
    assert.match(js, /服务端缓存快照 · 生成于/);
    assert.match(js, /本地上次有效数据 · 快照/);
    assert.match(js, /数据可能已过期 · 上次成功 \$\{lastSuccessLabel\(state\.historySeriesLastSuccess\)\}/);
    assert.match(js, /state\.compatibilityError\s*\?\s*"stale"/);
    assert.match(js, /state\.backfillError\s*\?\s*"stale"/);
    assert.match(js, /上次有效 · \$\{doctorStateLabel\(snapshot\.state\)\}/);
    assert.match(js, /state\.contentStorageError[\s\S]*消息数未知/);
    assert.match(css, /\.card\.data-stale\s*\{/);
    assert.match(css, /\.doctor-stale-notice\s*\{/);
  }],
  ["a browser page from a stopped app instance gives a recovery instruction instead of raw 401", () => {
    assert.match(js, /const staleDashboardRecoveryMessage =\s*[\s\S]*此页面属于已结束的 TokenScope 实例，请从系统托盘重新打开仪表盘/);
    assert.match(js, /response\.status === 401\s*\? staleDashboardRecoveryMessage/);
    assert.match(js, /error\.code = response\.status === 401 \? "stale_dashboard_token" : "http_error"/);
    assert.match(js, /state\.instanceExpired \|\|= error\?\.code === "stale_dashboard_token"/);
    assert.match(js, /setHealth\("stale", "页面已过期"\)/);
    assert.match(js, /function setHealth\(status, text\) \{\s*if \(state\.instanceExpired\) \{\s*status = "stale";\s*text = "页面已过期";/);
    assert.match(js, /\$\("#freshness"\)\.textContent = state\.instanceExpired\s*\? staleDashboardRecoveryMessage/);
    assert.match(html, /id="stale-dashboard-blocker"[^>]*hidden[^>]*role="alertdialog"/);
    assert.match(html, /本页已停止展示仪表盘内容/);
    assert.match(html, /不会通过无认证网页泄露新实例令牌/);
    assert.match(css, /\.stale-dashboard-blocker\s*\{[^}]*position:\s*fixed[^}]*z-index:\s*10000/s);
    assert.match(js, /function renderStaleDashboardBlocker\(\)[\s\S]*blocker\.hidden = !state\.instanceExpired[\s\S]*shell\.inert = state\.instanceExpired/);
    assert.match(js, /state\.instanceExpired = false;\s*renderStaleDashboardBlocker\(\);/);
    assert.match(js, /function setHealth\(status, text\)[\s\S]*renderStaleDashboardBlocker\(\);/);
  }],
  ["history backfill keeps scheduler, observed execution, and quality truthful", () => {
    const start = js.indexOf("function compatibilityAnomalyCounts(report)");
    const end = js.indexOf("function renderDiagnostics(items)", start);
    assert.ok(start >= 0 && end > start, "Diagnostic presentation helpers were not found.");
    const progressSource = js.match(/function formatProgressPercent\(value\) \{[\s\S]*?\n\}/)?.[0];
    assert.ok(progressSource, "formatProgressPercent was not found.");
    const helperSource = `${progressSource}\n${js.slice(start, end)}`;
    const evaluate = expression => {
      const context = { result: null };
      runInNewContext(`${helperSource}\nresult = ${expression};`, context);
      return context.result;
    };

    const completedWithGaps = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      state: "degraded",
      executionState: "complete",
      qualityState: "partial",
      observedFiles: 12,
      completedFiles: 12,
      observedProgressPercent: 100,
      parseErrors: 2,
      skippedOversizedLines: 1,
      diagnosticUpdatedAt: "2026-08-13T02:03:04Z",
      message: "Replay completed."
    })`);
    assert.equal(completedWithGaps.state, "partial");
    assert.match(completedWithGaps.summary, /上次扫描范围已处理/);
    assert.match(completedWithGaps.summary, /历史质量有缺口/);
    assert.match(completedWithGaps.summary, /诊断更新/);
    assert.match(completedWithGaps.guidance, /2 解析错误 · 1 超大行跳过/);
    assert.match(completedWithGaps.guidance, /不代表 scheduler 正在运行/);
    assert.doesNotMatch(completedWithGaps.summary, /DEGRADED|ERROR|FAILED/);

    const completedClean = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      executionState: "complete",
      qualityState: "healthy",
      observedFiles: 8,
      completedFiles: 8,
      observedProgressPercent: 100,
      parseErrors: 0,
      skippedOversizedLines: 0
    })`);
    assert.equal(completedClean.state, "healthy");
    assert.match(completedClean.summary, /上次扫描范围已处理/);
    assert.match(completedClean.summary, /已观察质量未报缺口/);
    assert.match(completedClean.guidance, /不证明当前全部历史完整/);
    assert.doesNotMatch(
      `${completedClean.summary} ${completedClean.message} ${completedClean.guidance}`,
      /历史已完整|历史回填已完成/,
    );

    const legacyUnknownDegradation = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      state: "degraded",
      observedFiles: 8,
      completedFiles: 8,
      observedProgressPercent: 100
    })`);
    assert.equal(
      legacyUnknownDegradation.state,
      "degraded",
      "A legacy degraded response without quality facts must not be hidden as completed.",
    );
    assert.match(js, /backfill\?\.cumulativeParseErrors/);
    assert.match(js, /backfill\?\.cumulativeSkippedOversizedLines/);

    const observedProgress = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      executionState: "progress_observed",
      qualityState: "healthy",
      observedFiles: 10,
      completedFiles: 4,
      observedProgressPercent: 47,
      parseErrors: 0,
      skippedOversizedLines: 0
    })`);
    assert.equal(observedProgress.state, "healthy");
    assert.match(observedProgress.summary, /上次扫描尚未处理完/);
    assert.match(observedProgress.summary, /已观察质量未报缺口/);
    assert.match(observedProgress.summary, /4 个检查点文件完成 · 47% 全源字节已观察/);
    assert.doesNotMatch(
      observedProgress.summary,
      /4\/10/,
      "Checkpoint cardinality was mislabeled as total source-file coverage.",
    );
    assert.doesNotMatch(observedProgress.summary, /PROGRESS_OBSERVED/i);
    assert.match(observedProgress.guidance, /未知状态不会推断为正在运行或健康/);

    const unknown = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      executionState: "unexpected_future_state",
      observedFiles: 0,
      completedFiles: 0
    })`);
    assert.equal(unknown.state, "unknown");
    assert.match(unknown.summary, /扫描状态未知/);
    assert.match(unknown.summary, /历史质量未知/);
    assert.doesNotMatch(unknown.summary, /运行中|健康/);

    const waitingWithQualityGap = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      schedulerState: "waiting_for_idle",
      executionState: "progress_observed",
      qualityState: "partial",
      observedProgressPercent: 47,
      parseErrors: 1
    })`);
    assert.equal(waitingWithQualityGap.state, "partial");
    assert.match(waitingWithQualityGap.summary, /调度等待低活动/);
    assert.match(waitingWithQualityGap.summary, /上次扫描尚未处理完/);
    assert.match(waitingWithQualityGap.summary, /历史质量有缺口/);

    const runningWithUnknownQuality = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      schedulerState: "running",
      executionState: "running"
    })`);
    assert.equal(runningWithUnknownQuality.state, "unknown");
    assert.match(runningWithUnknownQuality.summary, /调度运行中/);
    assert.match(runningWithUnknownQuality.summary, /历史质量未知/);

    const queuedWithUnknownQuality = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      schedulerState: "queued",
      executionState: "queued"
    })`);
    assert.equal(queuedWithUnknownQuality.state, "unknown");
    assert.match(queuedWithUnknownQuality.summary, /调度排队中/);
    assert.match(queuedWithUnknownQuality.summary, /等待共享执行通道/);
    assert.match(queuedWithUnknownQuality.guidance, /尚未开始新的扫描/);
    assert.doesNotMatch(queuedWithUnknownQuality.summary, /当前批次执行中/);

    const startupScheduler = evaluate(`historyBackfillDiagnosticPresentation({
      enabled: true,
      schedulerState: "startup_buffer",
      executionState: "startup_buffer"
    })`);
    assert.match(startupScheduler.summary, /调度等待启动/);
    assert.match(startupScheduler.summary, /等待首次自动扫描/);

    assert.match(js, /精确入账/);
    assert.match(js, /历史日志已扫描/);
    assert.match(
      js,
      /stale \|\| otherRange \|\| !series \|\| backfillIsPartial[\s\S]*\? "partial"/,
      "An incomplete or degraded history backfill must not retain the exact badge styling.",
    );
    assert.match(js, /本批扫描完成/);
    assert.doesNotMatch(js, /历史已完整/);
  }],
  ["the usage card has its counts from the packet of the overview and adds nothing up", async () => {
    assert.match(html, /id="usage-summary-strip"/);
    assert.match(html, /data-accounting-mode="inclusive"/);
    assert.match(html, /data-accounting-mode="exact"/);
    assert.deepEqual([...html.matchAll(/data-usage-period="(\w+)"/g)].map(match => match[1]), ["today", "yesterday", "7d", "30d", "all"]);
    assert.equal(tokenAmount(5), "5");
    assert.equal(tokenAmount(56_000), "5.6 万");
    assert.equal(tokenAmount(560_000_000), "5.60 亿");
    assert.equal(tokenAmount(null), "未知");
    const card = await readFile(path.join(webRoot, "openai-usage.js"), "utf8");
    assert.doesNotMatch(card, /\.reduce\(|exact \+|\+ period/);
    assert.match(
      js,
      /\$\("#usage-summary-strip"\)\.addEventListener\("click"[\s\S]*data-accounting-mode[\s\S]*renderAccountingMode\(\)[\s\S]*renderHistory\(state\.historySeries\)/s,
    );
  }],
  ["an absent official reading is distinct from zero and from the observed span", () => {
    const source = js.slice(js.indexOf("function quotaRemainingPercent("), js.indexOf("function quotaWindowStatus(")) +
      js.slice(js.indexOf("function renderUsageCapacityEstimate()"), js.indexOf("function speedSampleHasTiming("));
    const fields = new Map();
    const context = {
      state: {cacheProvenance:{}}, renderRolling48(){}, quotaDurationLabel: String, pageFigures: { current: null },
      formatInteger: String, formatCapacityTokens: String,
      usageAnalyticsFreshnessPresentation: () => ({ prefix: "" }),
      $: name => {
        if (!fields.has(name)) fields.set(name, {strong:{},small:{},span:{},querySelector(k){ return this[k]; }});
        return fields.get(name);
      },
    };
    // Each call is a page of its own. What the card keeps from one drawing to the next is in kept-usage.spec.mjs.
    const paint = data => {
      context.state.usageCapacity = data;
      context.state.shownCycle = null;
      runInNewContext(source + "\nrenderUsageCapacityEstimate()", context);
      return ["quota-delta","capacity"].map(key => context.$('[data-capacity-metric="'+key+'"]'));
    };
    const old = {reason:"no_official_readings", currentCycleUsedPercent:null, quotaPercentDelta:0, currentCycleExactTokens:0};
    const [usage,capacity] = paint(old);
    assert.doesNotMatch(usage.strong.textContent, /\d/);
    assert.doesNotMatch(capacity.strong.textContent, /\d/);
    // Even a populated pre-A41 cache must never resurrect a historical estimate.
    paint({...old,reason:"ready",currentCycleUsedPercent:48,estimatedCapacityTokens:222222222});
    assert.equal(usage.strong.textContent,"待读");
    assert.equal(capacity.strong.textContent,"待读");
    const v1 = {version:1,models:[]};
    paint({...old,capacity:v1,reason:"no_closed_span",currentCycleUsedPercent:0,quotaWindowMinutes:300});
    assert.equal(usage.strong.textContent,"0.0%");
    assert.match(usage.small.textContent,/时点未报告/);
    assert.equal(capacity.strong.textContent,"待核");
    paint({...old,capacity:v1,reason:"ready",quotaPercentDelta:4,estimateWindowStart:"2026-12-01",estimateWindowEnd:"2026-12-02"});
    assert.doesNotMatch(usage.strong.textContent, /\d/);
    assert.match(usage.small.textContent, /4\.0 个百分点/);
    const time = Date.now();
    const iso = offset => new Date(time + offset).toISOString();
    const reading = {observedAt:iso(-3600000),freshUntil:iso(-2700000),resetsAt:iso(3600000),
      state:"stale",accountKey:"a",accountKeySource:"codex_account_id"};
    const sample = {capacity:v1,reason:"reported",generatedAt:iso(0),currentCycleReading:reading,quotaWindowName:"primary",
      quotaWindowMinutes:10080,currentCycleUsedPercent:21,estimatedCapacityTokens:5000,estimateCoverageHours:2};
    paint(sample);
    assert.equal(usage.strong.textContent,"21.0%");
    assert.match(usage.small.textContent,/读数过期 · 观测 \d/);
    assert.match(usage.span.textContent,/上次/);
    assert.equal(capacity.strong.textContent,"待核");
    const live = {windowName:"primary",windowMinutes:10080,usedPercent:0,accountKey:"a",
      observedAt:iso(-1000),resetsAt:iso(3600000),accountKeySource:"codex_account_id"};
    const fresh = {...reading,state:"fresh",observedAt:iso(-1000),freshUntil:iso(899000)};
    const native = {...live, source:"codex_jsonl", accountKey:null, accountKeySource:null, usedPercent:45};
    context.state.overview={codex:{quotaAssessment:{lead:native,windows:[native]}}};
    paint(null);
    assert.equal(usage.strong.textContent,"45.0%");
    assert.match(usage.span.textContent,/本机/);
    assert.equal(capacity.strong.textContent,"待核");
    for (const change of [{hasConflict:true}, {isLastGood:true}, {observedAt:iso(3000)}, {resetsAt:iso(-10)}]) {
      context.state.overview.codex.quotaAssessment.lead = { ...native, ...change };
      paint(null);
      assert.doesNotMatch(usage.strong.textContent,/45/);
    }
    context.state.overview={codex:{quotaAssessment:{windows:[live]}}};
    paint({...sample,currentCycleReading:fresh,currentCycleUsedPercent:0});
    assert.equal(usage.strong.textContent,"0.0%");
    assert.equal(capacity.strong.textContent,"暂无");
    v1.completedUsage = {cycles:2,medianTokens:51234567};
    paint({...sample,currentCycleReading:fresh,currentCycleUsedPercent:0});
    assert.equal(capacity.strong.textContent,"51234567");
    assert.match(capacity.small.textContent,/最近 2 次用满一轮/);
    live.accountKeySource=null;
    paint({...sample,currentCycleReading:fresh,currentCycleUsedPercent:0});
    assert.match(capacity.small.textContent,/账户未核对/);
    assert.equal(capacity.strong.textContent,"51234567");
    live.accountKeySource="codex_account_id";
    live.accountKey="b";
    paint({...sample,currentCycleReading:fresh,currentCycleUsedPercent:0});
    assert.equal(usage.strong.textContent,"0.0%", "Use the new account’s official reading, not the previous estimate");
    assert.equal(capacity.strong.textContent,"待读", "No answer about this account yet");
    live.usedPercent = 100;
    paint(sample);
    assert.equal(usage.strong.textContent,"100.0%");
    live.isStale = true;
    paint(sample);
    assert.match(usage.small.textContent,/账户已切换/);
    assert.equal(capacity.strong.textContent,"待读");
    const meter = context.state.overview.codex.quotaAssessment;
    meter.windows = [];
    meter.lead = {...live, isStale:false, usedPercent:100};
    paint(sample);
    assert.equal(usage.strong.textContent,"100.0%");
    meter.lead = null;
    live.accountKey="a";
    paint({...sample,currentCycleReading:{...fresh,resetsAt:iso(-10)}});
    assert.equal(usage.strong.textContent,"已重置");
    assert.match(usage.small.textContent,/重置前已用 21\.0%/);
    assert.equal(capacity.strong.textContent,"51234567");
    paint({...sample,currentCycleReading:null});
    assert.match(capacity.small.textContent,/时点未报告/);
    assert.equal(capacity.strong.textContent,"待核");
    paint(null);
    assert.equal(usage.span.textContent,"本周期已用");
    assert.equal(capacity.span.textContent,"近期满额用量");
    paint({...old,capacity:v1,reason:"reset_pending",previousCycle:{reason:"reset_pending",observedAt:iso(-7200000),
      resetsAt:iso(-3600000),windowMinutes:10080,usedPercent:11,estimatedCapacityTokens:150000000}});
    assert.equal(usage.strong.textContent,"待读");
    assert.equal(capacity.strong.textContent,"待读");
    assert.match(context.$("#usage-capacity-note").textContent,/上窗已用 11\.0% · 观测/);
    assert.doesNotMatch(context.$("#usage-capacity-note").textContent,/150000000/);
    context.state.usageCapacityError = "HTTP 503";
    paint(null);
    assert.equal(usage.strong.textContent,"读取失败");
    assert.doesNotMatch(usage.small.textContent + capacity.small.textContent,/等待/);
  }],
  ["a conflicted capacity reading never shows an older live lead as current cycle usage and a newer same-account reading recovers including true zero", () => {
    const capacitySource = js.slice(
      js.indexOf("const quotaSourceLabels = Object.freeze({"),
      js.indexOf("function speedSampleHasTiming("),
    );
    assert.ok(capacitySource.includes("function renderUsageCapacityEstimate()"));
    const time = Date.now();
    const iso = offset => new Date(time + offset).toISOString();
    const reset = iso(3600000);
    const T1 = iso(-45000), T2 = iso(-30000), T3 = iso(-4000), T4 = iso(-2000), T5 = iso(-1000);
    const state = { cacheProvenance: {}, usageCapacityError: null };
    const paint = data => {
      state.usageCapacity = data;
      state.shownCycle = null;
      const fields = new Map();
      const field = () => ({ textContent: "" });
      const node = selector => {
        if (!fields.has(selector)) {
          fields.set(selector, selector === "#usage-capacity-note" ? field() : {
            span: field(), strong: field(), small: field(),
            querySelector(part) { return this[part]; },
            classList: { toggle() {} },
          });
        }
        return fields.get(selector);
      };
      const context = {
        state, $: node, pageFigures: { current: null },
        quotaDurationLabel: minutes => minutes % 1440 === 0 ? `${minutes / 1440} 天` : String(minutes),
        formatInteger: value => String(value),
        formatCapacityTokens: value => String(value),
        previewResetMatches: () => false,
        usageAnalyticsFreshnessPresentation: () => ({ prefix: "" }),
      };
      runInNewContext(`${capacitySource}\nrenderUsageCapacityEstimate();`, context);
      const usage = node('[data-capacity-metric="quota-delta"]');
      const capacity = node('[data-capacity-metric="capacity"]');
      const note = node("#usage-capacity-note");
      return {
        usage, capacity, note,
        text: [usage.span.textContent, usage.strong.textContent, usage.small.textContent,
          capacity.span.textContent, capacity.strong.textContent, capacity.small.textContent,
          note.textContent].join(" | "),
      };
    };
    const liveLead = (observedAt, usedPercent) => ({
      windowName: "primary", windowMinutes: 10080, limitId: "codex", planType: "pro",
      usedPercent, source: "codex_app_server_v2", observedAt, fetchedAt: observedAt,
      resetsAt: reset, accountKey: "scope-a", accountKeySource: "codex_account_id",
      isStale: false, isLastGood: false, hasConflict: false,
    });
    const overview = lead => ({ codex: { quotaAssessment: { lead, windows: lead ? [lead] : [] } } });
    const conflictEstimate = {
      generatedAt: iso(-25000), state: "unavailable", reason: "conflict",
      quotaWindowName: "primary", quotaWindowMinutes: 10080,
      quotaPercentDelta: null, quotaSampleCount: 0,
      currentCycleReading: {
        observedAt: T2, resetsAt: reset, freshUntil: iso(900000),
        state: "conflict", accountKey: "scope-a", accountKeySource: "codex_account_id",
      },
      currentCycleUsedPercent: null,
      capacity: { version: 1, models: [] },
    };

    // Control: this live lead is the current cycle usage when there is no conflict.
    state.overview = overview(liveLead(T1, 45));
    const control = paint(null);
    assert.equal(control.usage.strong.textContent, "45.0%",
      "the fixture live lead must render as current usage without a conflict");

    for (const oldAt of [T1, T2]) {
      state.overview = overview(liveLead(oldAt, 45));
      const view = paint(conflictEstimate);
      if (!/上次|之前|历史/u.test(view.usage.span.textContent)) {
        assert.doesNotMatch(view.usage.strong.textContent, /\d+(?:\.\d+)?\s*%/u,
          "a live lead at or before the conflicting observation must not be shown as current cycle usage");
      }
      assert.match(view.text, /来源不一致/u, "the conflict must be visible");
      assert.doesNotMatch(view.text, /等待官方读数/u, "a conflict is not a missing reading");
    }

    // A strictly newer same-account live reading (> T2) recovers, including a true zero.
    state.measuredCapacity = { window: { ...liveLead(T1, 45), plan: "pro", freshness: { state: "fresh" },
      remainingPercent: 55 } };
    assert.match(paint(conflictEstimate).text, /上次已用 \| 45\.0% \| 来源不一致/);
    state.measuredCapacity = { window: { ...liveLead(T2, null), hasConflict: true } };
    assert.match(paint(null).text, /上次已用 \| 45\.0% \| 来源不一致/);
    state.measuredCapacity = null;
    state.overview = overview({ ...liveLead(T1, 45), accountKey: "scope-b" });
    assert.equal(paint(conflictEstimate).usage.strong.textContent, "45.0%");
    state.overview = overview({ ...liveLead(T1, 45), windowName: "secondary", windowMinutes: 300 });
    assert.equal(paint(conflictEstimate).usage.strong.textContent, "45.0%");
    for (const [observedAt, usedPercent, expected] of [[T3, 31, "31.0%"], [T4, 0, "0.0%"]]) {
      state.overview = overview(liveLead(observedAt, usedPercent));
      const view = paint(conflictEstimate);
      assert.equal(view.usage.strong.textContent, expected, "a newer same-account reading must recover");
      assert.doesNotMatch(view.text, /冲突|待核|来源不一致|等待官方读数/u,
        "the recovered reading replaces the conflict state");
    }

    // A newer service reading (> T2) also recovers over the old lead, keeping a true zero.
    state.overview = overview(liveLead(T1, 45));
    const confirmed = {
      ...conflictEstimate, generatedAt: iso(-500), state: "reported", reason: "reported",
      currentCycleReading: {
        observedAt: T5, resetsAt: reset, freshUntil: iso(900000),
        state: "fresh", accountKey: "scope-a", accountKeySource: "codex_account_id",
      },
      currentCycleUsedPercent: 0,
    };
    const recovered = paint(confirmed);
    assert.equal(recovered.usage.strong.textContent, "0.0%");
    assert.doesNotMatch(recovered.text, /45(?:\.0)?\s*%|冲突|待核|来源不一致|等待官方读数/u);
    state.overview = overview({ ...liveLead(T2, null), hasConflict: true });
    assert.equal(paint(confirmed).usage.span.textContent, "本周期已用");
    state.measuredCapacity = { window: { ...liveLead(T3, 31), plan: "pro", remainingPercent: 69,
      freshness: { state: "fresh" } } };
    assert.equal(paint(null).usage.strong.textContent, "31.0%");
    assert.equal(paint(confirmed).usage.strong.textContent, "0.0%");
  }],
  ["current-cycle capacity stays reset-aligned and excludes misleading price equivalents", async () => {
    assert.match(html, /id="usage-capacity-estimate"/);
    assert.match(html, /data-capacity-metric="rolling48"/);
    assert.match(html, /data-capacity-metric="quota-delta"/);
    assert.match(html, /data-capacity-metric="capacity"/);
    assert.doesNotMatch(html, /data-capacity-metric="valuation"|等价 Credits|API 标准价/);
    assert.match(host, /"\/api\/v1\/usage\/capacity"/);
    assert.match(
      host,
      /_usageCapacityInvalidationGeneration[\s\S]*_usageCapacityPublishedGeneration[\s\S]*GetCachedUsageCapacityAsync[\s\S]*for \(var attempt = 0; attempt < 2; attempt\+\+\)[\s\S]*TryPublishUsageCapacity[\s\S]*InvalidateUsageCapacityCache/s,
      "Capacity cache publication must be generation-gated across backfill invalidation.",
    );
    assert.match(
      host,
      /HandleCollectorDataChanged[\s\S]*Volatile\.Write\(ref _cachedUsageCapacity, null\)/,
    );
    assert.match(js, /api\("\/api\/v1\/usage\/capacity"\)/);
    assert.match(
      js,
      /state\.usageCapacityLastSuccess\s*=\s*usageAnalyticsSnapshotDate\(value\)/,
      "Capacity freshness must use the payload generation time.",
    );
    const tile = js.slice(js.indexOf("function renderUsageCapacityEstimate()"),js.indexOf("function speedSampleHasTiming("));
    assert.match(tile,/capacityReadingWarning\(estimate, state, Date.now\(\)\)/);
    assert.match(tile,/estimate\?\.capacity\?\.version === 1/);
    assert.match(tile,/dashboard\.cacheProvenance\.usageCapacity/);
    assert.doesNotMatch(tile,/estimatedCapacityTokens|currentCycleCapacityFloorTokens|currentCycleExactTokens|historicalCapacity/);
    assert.match(tile,/currentUsage\([^;]*100 - available/);
    assert.match(tile,/estimate\.capacity\.completedUsage/);
    assert.match(html, /日历“今日”与额度周期是不同时间窗/);
    assert.match(html, /待回填来源不会冒充已完成统计/);
    assert.match(html, /旧来源未提供的缓存写入或推理分量可能以兼容 0 显示/);
    // The selected meter supplies the overview and the alternative model rows.
    // The actual accounting span must remain separately auditable.
    const core = path.join(root, "src", "TokenScope.Core");
    const [forecast, ruler, evidence] = await Promise.all([
      readFile(path.join(core, "Analytics", "QuotaForecastV2Service.cs"), "utf8"),
      readFile(path.join(core, "Analytics", "QuotaRuler.cs"), "utf8"),
      readFile(path.join(core, "Domain", "QuotaWindowEvidence.cs"), "utf8"),
    ]);
    assert.match(forecast, /assigned\.ToLookup\(r => \(r\.Limit, r\.Window\)\)[\s\S]*?GroupBy\(r => \(r\.Plan, r\.Minutes\)\)\s*\.SelectMany\(g => QuotaRuler\.Split\(g, tolerance\)\)/);
    // The service now clusters *distinct reset clocks*. The exact edge
    // and non-transitive grouping are exercised in QuotaForecastV2Specs.Windows.
    assert.match(ruler, /GroupBy\(r => r\.Reset\)\.OrderBy\(g => g\.Key\.UtcTicks\)[\s\S]*?byReset\[end\]\.Key - byReset\[i\]\.Key <= tolerance/);
    assert.match(forecast, /new WindowOverview\(x\.Window, x\.Pace\) \{ Capacity = x\.Capacity \}/);
    assert.match(forecast, /ProjectCapacity\(/);
    assert.match(evidence, /var target = anchor \?\? current;[\s\S]*?var spans = target\.Jumps\.Where\(j => !\(j\.From < cut\)/);
    // A debit can settle in a later jump. Capacity follows the settled
    // jumps; the count of actual activity still follows the occurrence log.
    assert.match(evidence, /var aligned = spans\.SelectMany\(j => j\.Debits\)\.ToArray\(\);/);
    assert.match(evidence, /CycleTokens = current\.Calls\.Where\(c => c\.Call\.At <= highAt\)\.Sum\(c => c\.Call\.Tokens\)/);
    assert.match(evidence, /var points = spans\.Sum\(j => j\.Points\);[\s\S]*?Points = points,[\s\S]*?Aligned = new\([\s\S]*?aligned\.Sum\(c => c\.Call\.Tokens\)\)/);
    assert.match(usageCapacityRepository, /var e = cycle is null \? new QuotaWindowEvidence\(\) : forecast\.CapacityEvidence \?\? forecast\.Evidence;/,
      "Without a live cycle, expired evidence belongs only to the previous cycle.");
    assert.match(usageCapacityRepository, /var now = forecast\.GeneratedAt;/);
    assert.match(usageCapacityRepository, /Capacity = cycle is null \? forecast\.Capacity : cycle\.Capacity,/);
    assert.match(usageCapacityRepository, /e\.From\.HasValue && e\.To\.HasValue \? e\.Points : null,[\s\S]*?e\.Readings, e\.From, e\.To,[\s\S]*?e\.Aligned, null,/);
    assert.doesNotMatch(usageCapacityRepository, /MedianCapacity|e\.Historical|e\.Aligned\.ReportedTotalTokens \* 100|current\.Used \* 100/);
    const directSampleGates = [
      /BuildCanonicalExactTokenEligibilitySql\("samples"\)/,
      /FROM token_samples AS samples[\s\S]*?WHERE samples\.provider = 'codex'\s+AND samples\.quality_epoch = \$quality_epoch/,
      /samples\.observed_at >= \$window_start\s+AND samples\.observed_at < \$window_end/,
    ];
    const capacityRead = usageCapacityRepository.match(/GetRecentLedgerAsync\([\s\S]*?\n    \}/)?.[0];
    assert.ok(capacityRead, "Missing recent ledger query.");
    assert.match(capacityRead, /AddParameter\(command, "\$window_end", now\.UtcDateTime\.ToString\("O"\)\)/);
    const ledgerPartial = path.join(root, "src", "TokenScope.Core", "Storage", "TelemetryRepository.ResponseLedger.cs");
    if (existsSync(ledgerPartial)) {
      // Follow the effective view: the canonical gate moved to its uncovered legacy branch.
      assert.match(capacityRead, /FROM \(\{BuildCodexUsageRowsSql\("\$window_start", "\$window_end"\)\}\) AS usage\s+GROUP BY COALESCE\(usage\.model, ''\)/);
      const ledger = await readFile(ledgerPartial, "utf8");
      const view = ledger.match(/internal static string BuildCodexUsageRowsSql\([\s\S]*?\n    \}/)?.[0];
      assert.ok(view, "Missing effective usage SQL builder.");
      assert.match(view, /\{alias\}\.observed_at >= \{windowStartParameter\}[\s\S]*?\{alias\}\.observed_at < \{windowEndParameter\}/);
      assert.match(view, /ActiveCodexUsageLedgerGeneration == 2;[\s\S]*?var uncovered = effective \?[\s\S]*?AND NOT EXISTS[\s\S]*?BuildCodexResponseSourceCoversSql\("legacy_rs", "legacy_samples"\)/);
      assert.match(view, /FROM token_samples AS legacy_samples\s+WHERE legacy_samples\.provider = 'codex'\s+AND legacy_samples\.quality_epoch = \{CurrentQualityEpoch\}\s+AND \{BuildCanonicalExactTokenEligibilitySql\("legacy_samples"\)\}\{Filter\("legacy_samples"\)\}\s+\{uncovered\}/);
      assert.match(view, /if \(!effective\) return legacy;[\s\S]*?FROM \(\{BuildCodexResponseUsageSql\(\)\}\) AS r\s+WHERE 1 = 1\{Filter\("r"\)\}\s+UNION ALL\s+\{legacy\}/);
      assert.match(ledger, /BuildCodexResponseUsageSql\(\) =>[\s\S]*?WHERE rl\.ledger_epoch = \{CodexResponseLedgerEpoch\}\s+AND \{BuildCodexResponseSelectedVariantSql\("rl"\)\}/);
    } else {
      for (const gate of directSampleGates) assert.match(capacityRead, gate);
    }
    assert.match(usageCapacityRepository, /CurrentCycleReading = e\.Reading/);
    assert.match(usageCapacityRepository, /past\.At, past\.Reset, past\.Used, null, false/);
    assert.doesNotMatch(
      usageCapacityRepository,
      /WindowName\s*==\s*"secondary"|WindowName\s*==\s*"primary"/,
    );
    assert.match(apiRateCard, /official_openai_api_standard_base_2026-08-08/);
    assert.match(apiRateCard, /return null;/);
  }],
  ["compatibility summary counts degrading and safely handled anomalies separately", () => {
    const start = js.indexOf("function compatibilityAnomalyCounts(report)");
    const end = js.indexOf("function historyBackfillDiagnosticPresentation", start);
    assert.ok(start >= 0 && end > start, "Compatibility counting helper was not found.");
    const helperSource = js.slice(start, end);
    const context = { result: null };
    runInNewContext(
      `${helperSource}
       result = compatibilityAnomalyCounts({
         recentAnomalies: [
           { degradesCompatibility: true },
           { degradesCompatibility: false },
           { degradesCompatibility: false },
           {}
         ]
       });`,
      context,
    );
    assert.deepEqual(
      { ...context.result },
      { degrading: 2, safelyHandled: 2 },
    );
    assert.match(js, /个需处理异常 · \$\{anomalyCounts\.safelyHandled\} 个已安全处理提示/);
    assert.match(js, /需处理 \/ \$\{anomalyCounts\.safelyHandled\} 已处理/);
  }],
  ["browser refresh uses SSE-first recovery polling and bounds auxiliary concurrency", async () => {
    assert.match(
      js,
      /Math\.max\([\s\S]*state\.settings\?\.activeRefreshMilliseconds \|\| 1500,[\s\S]*telemetryRefreshMinimumMilliseconds,[\s\S]*\)/,
    );
    assert.match(js, /function allSettledWithConcurrency\(taskFactories,\s*maximumConcurrency\)/);
    const refreshStart = js.indexOf("async function refresh(");
    const auxiliaryStart = js.indexOf("async function refreshAuxiliary(");
    const lowPriorityStart = js.indexOf(
      "async function refreshLowPriorityAuxiliary(",
      auxiliaryStart,
    );
    const auxiliaryEnd = js.indexOf(
      "async function refreshSelectedHistory",
      lowPriorityStart,
    );
    const refreshSource = js.slice(refreshStart, auxiliaryStart);
    const prioritySource = js.slice(auxiliaryStart, lowPriorityStart);
    const lowPrioritySource = js.slice(lowPriorityStart, auxiliaryEnd);
    assert.ok(
      auxiliaryStart >= 0
      && lowPriorityStart > auxiliaryStart
      && auxiliaryEnd > lowPriorityStart,
      "Auxiliary refresh tiers could not be isolated.",
    );
    assert.match(
      refreshSource,
      /if \(auxiliaryDue && !deferAuxiliary\) \{[\s\S]*refreshAuxiliary\(\{[\s\S]*includeHistory: false,[\s\S]*force: forceAuxiliary/s,
    );
    assert.doesNotMatch(refreshSource, /await (?:auxiliary|refreshAuxiliary\()/);
    assert.match(refreshSource, /state\.processesError[\s\S]*render\(\);/);
    assert.match(prioritySource, /const priorityRequest = async/);
    assert.match(
      prioritySource,
      /async function refreshAuxiliary\(\{ includeHistory = true, force = false \} = \{\}\)/,
    );
    const summaryRequest = prioritySource.indexOf('api("/api/v1/usage/summary")');
    const catalogRequest = prioritySource.indexOf("api(requestedSessionCatalogPath)");
    const capacityRequest = prioritySource.indexOf('api("/api/v1/usage/capacity")');
    assert.ok(
      summaryRequest >= 0
      && capacityRequest > summaryRequest
      && catalogRequest > capacityRequest,
      "Heavy slices must execute sequentially in summary/capacity/catalog order.",
    );
    assert.doesNotMatch(
      prioritySource,
      /Promise\.all\([\s\S]*usage\/summary[\s\S]*usage\/capacity/s,
      "Heavy ledger scans must never share one Promise.all boundary.",
    );
    assert.match(prioritySource, /auxiliarySliceIsDue\("usageSummary", now, force\)/);
    assert.match(prioritySource, /auxiliarySliceIsDue\("usageCapacity", now, force\)/);
    assert.match(prioritySource, /auxiliarySliceIsDue\("sessionCatalog", now, force\)/);
    assert.match(
      prioritySource,
      /history: includeHistory && dashboardCardIsVisible\("history"\)/,
    );
    assert.match(
      prioritySource,
      /requestedCards\.history[\s\S]*historyRevision === state\.auxiliaryHistoryRevision[\s\S]*refreshHistorySeriesOnly\(\)/,
    );
    assert.match(
      prioritySource,
      /const queuedIncludeHistory = state\.auxiliaryRefreshQueuedIncludeHistory[\s\S]*const queuedForce = state\.auxiliaryRefreshQueuedForce[\s\S]*refreshAuxiliary\(\{[\s\S]*includeHistory: queuedIncludeHistory,[\s\S]*force: queuedForce/,
    );
    assert.doesNotMatch(prioritySource, /api\(requestedHistoryPath\)/);
    assert.doesNotMatch(prioritySource, /refreshActivityHeatmap|\/api\/v1\/tags/);
    const historyOnlyStart = js.indexOf("async function refreshHistorySeriesOnly");
    const historyOnlyEnd = js.indexOf("\nasync function refreshSelectedUsageAnalytics", historyOnlyStart);
    const historyOnlySource = js.slice(historyOnlyStart, historyOnlyEnd);
    assert.match(historyOnlySource, /state\.historySeriesLoading/);
    assert.match(
      historyOnlySource,
      /if \(state\.historySeriesLoading\) \{[\s\S]*state\.historySeriesRefreshQueued = true;[\s\S]*return;/,
      "A same-range SSE signal during an in-flight history read must queue one follow-up read.",
    );
    assert.match(historyOnlySource, /historyRangeRequestKey\(\) !== requestedKey/);
    assert.match(historyOnlySource, /renderHistory\(state\.historySeries\)/);
    assert.match(historyOnlySource, /saveLastGoodDashboardSlice\("historySeries", series, requestedPath\)/);
    assert.doesNotMatch(historyOnlySource, /\/api\/v1\/usage\/summary|\/api\/v1\/usage\/capacity|sessionCatalogPath/);
    const pendingHistoryRequests = [];
    const historyQueueContext = {
      token: "local-test-token",
      document: { hidden: false },
      state: {
        historySeries: null,
        historySeriesError: null,
        historySeriesLastSuccess: null,
        historySeriesRequestKey: null,
        historySeriesLoading: false,
        historySeriesInFlightRequestKey: null,
        historySeriesRefreshQueued: false,
        cacheProvenance: { historySeries: false },
      },
      selectedHistoryRange: () => ({ key: "24", invalid: false }),
      historyRangeRequestKey: () => "24",
      historySeriesPath: () => "/api/v1/history/series?hours=24",
      api: () => new Promise(resolve => pendingHistoryRequests.push(resolve)),
      apiRequestWasAborted: () => false,
      renderHistory: () => {},
      saveLastGoodDashboardSlice: () => {},
      queueMicrotask,
      firstRequest: null,
      secondSignal: null,
    };
    runInNewContext(
      `${historyOnlySource}
      firstRequest = refreshHistorySeriesOnly();
      secondSignal = refreshHistorySeriesOnly();`,
      historyQueueContext,
    );
    assert.equal(pendingHistoryRequests.length, 1);
    assert.equal(historyQueueContext.state.historySeriesRefreshQueued, true);
    pendingHistoryRequests[0]({ points: [], bucketMinutes: 5 });
    await historyQueueContext.firstRequest;
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(
      pendingHistoryRequests.length,
      2,
      "The coalesced same-key signal must start a second history request after the first settles.",
    );
    pendingHistoryRequests[1]({ points: [], bucketMinutes: 5 });
    await new Promise(resolve => setImmediate(resolve));
    assert.match(
      prioritySource,
      /finally \{[\s\S]*catalogRevision !== null[\s\S]*catalogRevision === state\.sessionCatalogRevision[\s\S]*state\.sessionCatalogLoading = false;[\s\S]*state\.auxiliaryLoading = false;/,
    );
    assert.match(
      prioritySource,
      /state\.auxiliarySliceLastSuccess\[slice\] = generatedAt[\s\S]*state\.lastAuxiliaryRefresh = Date\.now\(\);/,
    );
    assert.match(
      prioritySource,
      /void refreshLowPriorityAuxiliary\(requestedUsageAnalyticsPath\);/,
    );
    assert.match(
      lowPrioritySource,
      /const requestCompatibility = requestedCards\.diagnostics;[\s\S]*const requestBackfill = requestedCards\.diagnostics \|\| requestedCards\.history;[\s\S]*const requestContentAnalytics = requestedCards\.content/,
    );
    assert.match(
      lowPrioritySource,
      /if \([\s\S]*!requestCompatibility[\s\S]*!requestBackfill[\s\S]*!requestOtel[\s\S]*!requestContentAnalytics[\s\S]*!requestContentStorage[\s\S]*!requestUsage[\s\S]*\) return;/,
    );
    assert.match(
      lowPrioritySource,
      /usageAnalyticsValidatedRequestKey !== requestedUsageAnalyticsPath[\s\S]*slowAnalyticsRetryMilliseconds/,
    );
    assert.match(
      lowPrioritySource,
      /contentAnalyticsValidatedRequestKey !== requestedContentAnalyticsKey[\s\S]*slowAnalyticsRetryMilliseconds/,
    );
    assert.match(
      lowPrioritySource,
      /await allSettledWithConcurrency\(requests,\s*1\)/,
    );
    assert.match(
      js,
      /const usageAnalyticsRequestTimeoutMilliseconds = 120000;/,
    );
    assert.match(
      js,
      /const contentAnalyticsRequestTimeoutMilliseconds = 120000;/,
    );
    const slowAgeStart = js.indexOf("function scheduleSlowAnalyticsAgeRefresh");
    const slowAgeEnd = js.indexOf(
      "async function refreshLowPriorityAuxiliary",
      slowAgeStart,
    );
    const slowAgeSource = js.slice(slowAgeStart, slowAgeEnd);
    assert.match(
      slowAgeSource,
      /renderUsageAnalytics\(\);[\s\S]*renderContentAnalytics\(\);[\s\S]*60000/,
    );
    assert.doesNotMatch(slowAgeSource, /\bapi\(|fetch\(/);
    assert.match(
      lowPrioritySource,
      /api\(requestedUsageAnalyticsPath,\s*\{\s*timeoutMilliseconds: usageAnalyticsRequestTimeoutMilliseconds,\s*\}\)/s,
    );
    const lowPriorityFactories = lowPrioritySource.slice(
      lowPrioritySource.indexOf("const requests = ["),
      lowPrioritySource.indexOf("const [", lowPrioritySource.indexOf("const requests = [")),
    );
    assert.ok(
      lowPriorityFactories.indexOf("requestUsage")
        < lowPriorityFactories.indexOf('api("/api/v1/analytics/content"'),
      "The cold usage aggregate must finish before content analytics starts.",
    );
    for (const path of [
      "/api/v1/compatibility",
      "/api/v1/backfill/status",
      "/api/v1/otel/status",
      "/api/v1/analytics/content",
      "/api/v1/content/storage",
    ]) {
      assert.match(
        lowPrioritySource,
        new RegExp(path.replaceAll("/", "\\/")),
      );
      assert.doesNotMatch(
        prioritySource,
        new RegExp(path.replaceAll("/", "\\/")),
      );
    }
    assert.match(lowPrioritySource, /requestedUsageAnalyticsPath/);
    assert.doesNotMatch(lowPrioritySource, /analytics\/content\/sessions/);
    assert.doesNotMatch(prioritySource, /allSettledWithConcurrency/);
    const selectedUsageStart = js.indexOf("async function refreshSelectedUsageAnalytics");
    const selectedUsageEnd = js.indexOf(
      "async function refreshSelectedContentAnalytics",
      selectedUsageStart,
    );
    assert.match(
      js.slice(selectedUsageStart, selectedUsageEnd),
      /force[\s\S]*refresh=true[\s\S]*usageAnalyticsValidatedRequestKey = requestedPath/,
      "Explicit usage refresh must regenerate the current key.",
    );
    assert.doesNotMatch(
      js.slice(selectedUsageStart, selectedUsageEnd),
      /state\.usageAnalytics = null/,
      "A usage refresh must preserve last-good data.",
    );
    assert.match(
      js.slice(selectedUsageStart, selectedUsageEnd),
      /apiRequestWasAborted\(error\)[\s\S]*usageAnalyticsLastAutomaticAttempt = 0[\s\S]*usageAnalyticsValidatedRequestKey = null/,
    );
    const selectedContentStart = selectedUsageEnd;
    const selectedContentEnd = js.indexOf(
      "function scheduleRefresh",
      selectedContentStart,
    );
    const selectedContentSource = js.slice(selectedContentStart, selectedContentEnd);
    assert.match(
      selectedContentSource,
      /refresh: true[\s\S]*contentAnalyticsSnapshotMayCommit\(content\)[\s\S]*contentAnalyticsValidatedRequestKey = requestedKey/,
    );
    assert.match(
      selectedContentSource,
      /apiRequestWasAborted\(error\)[\s\S]*contentAnalyticsLastAutomaticAttempt = 0[\s\S]*contentAnalyticsValidatedRequestKey = null/,
    );
    assert.doesNotMatch(
      selectedContentSource,
      /state\.contentAnalytics = null/,
      "Explicit content refresh must preserve the last-good aggregate while it runs.",
    );
    let releaseOldContent = null;
    const staleContentContext = {
      state: {
        contentAnalyticsRequestRevision: 0,
        contentAnalyticsError: null,
        contentSessionsError: null,
        contentAnalyticsLastAutomaticAttempt: 0,
        contentAnalytics: null,
        contentSessions: null,
      },
      contentAnalyticsRequestKey: () => "content:720:8:8:enabled",
      contentAnalyticsRequestTimeoutMilliseconds: 120000,
      api: () => new Promise(resolve => { releaseOldContent = resolve; }),
      usageAnalyticsSnapshotDate: value => new Date(value.generatedAt),
      renderContentAnalytics: () => {},
      request: null,
    };
    runInNewContext(
      `${selectedContentSource}\nrequest = refreshSelectedContentAnalytics();`,
      staleContentContext,
    );
    staleContentContext.state.contentAnalyticsRequestRevision += 1;
    releaseOldContent({
      generatedAt: "2026-08-30T00:00:00Z",
      messageCount: 99,
    });
    await staleContentContext.request;
    assert.equal(
      staleContentContext.state.contentAnalytics,
      null,
      "A content response superseded by purge/settings invalidation must not restore its old snapshot.",
    );
  }],
  ["nullable Source Doctor file metadata preserves explicit zero and renders unknown explicitly", () => {
    for (const field of ["databaseBytes", "walBytes", "shmBytes"]) {
      assert.match(
        js,
        new RegExp(`Number\\.isFinite\\(database\\.${field}\\)\\s*\\?\\s*formatBytes\\(database\\.${field}\\)\\s*:\\s*"未知"`),
      );
      assert.doesNotMatch(js, new RegExp(`database\\.${field}\\s*\\|\\|\\s*0`));
    }
  }],
  ["hidden auxiliary cards issue no background requests", async () => {
    const start = js.indexOf("async function refreshLowPriorityAuxiliary(");
    const end = js.indexOf("async function refreshSelectedHistory", start);
    assert.ok(start >= 0 && end > start, "Low-priority refresh could not be isolated.");
    const source = js.slice(start, end);
    const settle = async taskFactories => Promise.all(taskFactories.map(async task => {
      try {
        return { status: "fulfilled", value: await task() };
      } catch (error) {
        return { status: "rejected", reason: error };
      }
    }));
    const cold = {
      state: {
        lowPriorityLoading: false,
        lowPriorityRefreshQueued: false,
        settings: null,
        contentAnalyticsValidatedRequestKey: null,
        contentAnalyticsLastAutomaticAttempt: 0,
        contentAnalyticsRequestRevision: 0,
        usageAnalyticsValidatedRequestKey: null,
        usageAnalyticsLastAutomaticAttempt: 0,
      },
      document: { hidden: false },
      token: "local-test-token",
      apiCalls: [],
      dashboardCardIsVisible: () => false,
      api: async path => { cold.apiCalls.push(path); return {}; },
      allSettledWithConcurrency: settle,
      usageAnalyticsPath: () => "/api/v1/analytics/usage?hours=24&limit=12",
      contentAnalyticsRequestKey: () => "content:720:8:8:unknown",
      slowAnalyticsRetryMilliseconds: 300000,
      render: () => {},
    };
    await runInNewContext(
      `${source}\nrefreshLowPriorityAuxiliary(null);`,
      cold,
    );
    assert.deepEqual(cold.apiCalls, []);

    const contentOnly = {
      state: {
        lowPriorityLoading: false,
        lowPriorityRefreshQueued: false,
        settings: { captureMessageContent: true },
        contentAnalyticsValidatedRequestKey: null,
        contentAnalyticsLastAutomaticAttempt: 0,
        contentAnalyticsRequestRevision: 0,
        usageAnalyticsValidatedRequestKey: null,
        usageAnalyticsLastAutomaticAttempt: 0,
        contentAnalytics: null,
        contentAnalyticsError: null,
        contentSessions: null,
        contentSessionsError: null,
      },
      document: { hidden: false },
      token: "local-test-token",
      apiCalls: [],
      dashboardCardIsVisible: id => id === "content",
      api: async path => {
        contentOnly.apiCalls.push(path);
        return path === "/api/v1/content/storage"
          ? { retention: {}, messageCount: 0 }
          : {};
      },
      allSettledWithConcurrency: settle,
      usageAnalyticsPath: () => "/api/v1/analytics/usage?hours=24&limit=12",
      contentAnalyticsRequestKey: () => "content:720:8:8:enabled",
      slowAnalyticsRetryMilliseconds: 300000,
      contentAnalyticsRequestTimeoutMilliseconds: 120000,
      usageAnalyticsSnapshotDate: () => new Date(0),
      contentAnalyticsSnapshotMayCommit: () => true,
      applyContentStorageSnapshot: value => {
        contentOnly.state.contentStorage = value;
      },
      apiRequestWasAborted: () => false,
      render: () => {},
    };
    await runInNewContext(
      `${source}\n(async () => {
        for (let index = 0; index < 10; index++) {
          await refreshLowPriorityAuxiliary(null);
        }
      })();`,
      contentOnly,
    );
    assert.deepEqual(
      contentOnly.apiCalls,
      [
        "/api/v1/analytics/content",
        ...Array.from({ length: 10 }, () => "/api/v1/content/storage"),
      ],
    );
    assert.equal(contentOnly.state.lowPriorityLoading, false);

    const usageOnly = {
      state: {
        lowPriorityLoading: false,
        lowPriorityRefreshQueued: false,
        settings: null,
        contentAnalyticsValidatedRequestKey: null,
        contentAnalyticsLastAutomaticAttempt: 0,
        contentAnalyticsRequestRevision: 0,
        usageAnalyticsValidatedRequestKey: null,
        usageAnalyticsLastAutomaticAttempt: 0,
        usageAnalytics: null,
        usageAnalyticsError: null,
        cacheProvenance: { usageAnalytics: false },
      },
      document: { hidden: false },
      token: "local-test-token",
      apiCalls: [],
      dashboardCardIsVisible: id => id === "tools",
      api: async path => {
        usageOnly.apiCalls.push(path);
        return { generatedAt: new Date().toISOString() };
      },
      allSettledWithConcurrency: settle,
      usageAnalyticsPath: () => "/api/v1/analytics/usage?hours=24&limit=12",
      contentAnalyticsRequestKey: () => "content:720:8:8:unknown",
      slowAnalyticsRetryMilliseconds: 300000,
      usageAnalyticsRequestTimeoutMilliseconds: 120000,
      usageAnalyticsSnapshotDate: value => new Date(value.generatedAt),
      saveLastGoodDashboardSlice: () => {},
      apiRequestWasAborted: () => false,
      render: () => {},
    };
    await runInNewContext(
      `${source}\n(async () => {
        for (let index = 0; index < 10; index++) {
          await refreshLowPriorityAuxiliary(
            "/api/v1/analytics/usage?hours=24&limit=12",
          );
        }
      })();`,
      usageOnly,
    );
    assert.deepEqual(
      usageOnly.apiCalls,
      ["/api/v1/analytics/usage?hours=24&limit=12"],
      "Ten one-minute auxiliary opportunities must validate one usage key only once.",
    );

    const failingUsage = {
      ...usageOnly,
      state: {
        ...usageOnly.state,
        lowPriorityLoading: false,
        usageAnalyticsValidatedRequestKey: null,
        usageAnalyticsLastAutomaticAttempt: 0,
      },
      apiCalls: [],
      api: async path => {
        failingUsage.apiCalls.push(path);
        const error = new Error("fixture timeout");
        error.name = "TimeoutError";
        throw error;
      },
    };
    await runInNewContext(
      `${source}\n(async () => {
        await refreshLowPriorityAuxiliary(
          "/api/v1/analytics/usage?hours=24&limit=12",
        );
        await refreshLowPriorityAuxiliary(
          "/api/v1/analytics/usage?hours=24&limit=12",
        );
      })();`,
      failingUsage,
    );
    assert.equal(
      failingUsage.apiCalls.length,
      1,
      "A failed heavy aggregate must not retry on the next auxiliary minute.",
    );

    let abortedUsageCalls = 0;
    const abortedUsage = {
      ...usageOnly,
      state: {
        ...usageOnly.state,
        lowPriorityLoading: false,
        usageAnalyticsValidatedRequestKey: null,
        usageAnalyticsLastAutomaticAttempt: 0,
        usageAnalyticsError: null,
      },
      apiCalls: [],
      api: async path => {
        abortedUsage.apiCalls.push(path);
        abortedUsageCalls += 1;
        if (abortedUsageCalls === 1) {
          const error = new Error("superseded page generation");
          error.name = "AbortError";
          throw error;
        }
        return { generatedAt: new Date().toISOString() };
      },
      apiRequestWasAborted: error => error?.name === "AbortError",
    };
    await runInNewContext(
      `${source}\n(async () => {
        await refreshLowPriorityAuxiliary(
          "/api/v1/analytics/usage?hours=24&limit=12",
        );
        await refreshLowPriorityAuxiliary(
          "/api/v1/analytics/usage?hours=24&limit=12",
        );
      })();`,
      abortedUsage,
    );
    assert.equal(
      abortedUsage.apiCalls.length,
      2,
      "A lifecycle abort must reset the automatic attempt clock so the next queued pass can retry immediately.",
    );
    assert.equal(abortedUsage.state.usageAnalyticsError, null);
  }],
  ["content card is aggregate-only and has an explicit disabled state", () => {
    assert.match(html, /data-card-id="content"/);
    assert.match(html, /<h2>内容分析<\/h2>/);
    assert.match(html, /id="content-analytics-refresh"/);
    assert.match(html, /id="usage-analytics-refresh"/);
    assert.doesNotMatch(html, /class="eyebrow"/);
    assert.match(html, /内容保存开关已关闭/);
    assert.match(js, /renderContentAnalytics/);
    assert.match(js, /contentSessions/);
    const purgeStart = js.indexOf('$("#content-purge").addEventListener');
    const purgeEnd = js.indexOf(
      "const advancedAnalyticsFilterKeys",
      purgeStart,
    );
    assert.match(
      js.slice(purgeStart, purgeEnd),
      /withdrawSessionCatalogContent\(\);[\s\S]*api\("\/api\/v1\/content\/purge"[\s\S]*resetDisplayedContentAnalytics\(\);[\s\S]*contentAnalyticsObservedGeneration = purgeGeneration[\s\S]*renderContentAnalytics\(\);[\s\S]*await refreshSelectedContentAnalytics\(\);[\s\S]*await refreshSessionCatalog\(\{ renderAfter: true \}\);/,
      "Content purge must immediately withdraw the pre-purge snapshot and directly load the post-purge aggregate.",
    );
    assert.match(
      js.slice(purgeStart, purgeEnd),
      /api\("\/api\/v1\/content\/purge", \{[\s\S]*pageScoped: false[\s\S]*timeoutMilliseconds: contentAnalyticsRequestTimeoutMilliseconds/,
      "A focus refresh must not cancel an in-flight content purge mutation.",
    );
    assert.match(
      js.slice(purgeStart, purgeEnd),
      /catch \(error\) \{[\s\S]*withdrawSessionCatalogContent\(\);[\s\S]*resetDisplayedContentAnalytics\(\);[\s\S]*renderContentAnalytics\(\);[\s\S]*清除结果未确认；旧内容快照已撤下/,
      "An ambiguous purge outcome must fail closed by withdrawing the pre-purge aggregate.",
    );
    assert.match(
      js,
      /applySessionCatalogPage\(value\);[\s\S]*saveLastGoodDashboardSlice\(\s*"sessionCatalog",\s*state\.sessionCatalog,\s*requestedSessionCatalogPath/s,
      "Suppressed catalog responses must persist only the scrubbed state, never the raw payload.",
    );
    assert.match(
      js,
      /state\.overview = state\.sessionContentSuppressed[\s\S]*sessionWithoutCapturedContent[\s\S]*saveLastGoodDashboardSlice\(\s*"overview",\s*state\.overview/s,
      "Suppressed live responses must persist only the scrubbed overview.",
    );
    const purgeHostStart = host.indexOf('"/api/v1/content/purge"');
    const purgeHostEnd = host.indexOf('"/api/v1/content/reclaim"', purgeHostStart);
    assert.match(
      host.slice(purgeHostStart, purgeHostEnd),
      /finally[\s\S]*InvalidateContentAnalyticsCache\(\);[\s\S]*InvalidateSessionCatalogCache\(\);[\s\S]*_contentMaintenanceGate\.Release\(\);/,
      "The server must invalidate content caches even when cancellation is observed after the purge commit.",
    );
    assert.match(
      host,
      /GetCachedSessionCatalogPageAsync[\s\S]*for \(var attempt = 0; attempt < 2; attempt\+\+\)[\s\S]*_sessionCatalogInvalidationGeneration[\s\S]*continue;[\s\S]*RemovePromptPreviews\(lastPage\.Items\)/s,
      "An in-flight pre-purge catalog must retry or return a content-scrubbed page.",
    );
    assert.match(
      host,
      /cacheCompleteCatalog && query\.IncludeActivityAggregate[\s\S]*QuerySessionCatalogGenerationSafeAsync[\s\S]*for \(var attempt = 0; attempt < 2; attempt\+\+\)[\s\S]*_sessionCatalogInvalidationGeneration[\s\S]*RemovePromptPreviews\(lastPage\.Items\)/s,
      "Uncached legacy and lightweight catalog reads must share the same privacy generation gate.",
    );
    assert.match(
      host,
      /if \(includeDerivedTitle[\s\S]*IncludeDetailedSessionText\(titleMode\)[\s\S]*requestPresentationGeneration[\s\S]*return page;[\s\S]*RemovePromptPreviews\(page\.Items\)/s,
      "A settings change during a catalog read must re-check current content visibility before returning it.",
    );
    assert.match(
      host,
      /_liveOverviewPublishedGeneration[\s\S]*GetCachedLiveOverviewAsync[\s\S]*for \(var attempt = 0; attempt < 2; attempt\+\+\)[\s\S]*_sessionCatalogInvalidationGeneration[\s\S]*continue;[\s\S]*_liveOverviewPublishedGeneration[\s\S]*RemovePromptPreviews\([\s\S]*lastSnapshot\.ActiveSessions/s,
      "A live snapshot crossing a content invalidation must retry or return scrubbed sessions.",
    );
    const withdrawStart = js.indexOf("function withdrawSessionCatalogContent");
    const withdrawEnd = js.indexOf("\nfunction renderSessionView", withdrawStart);
    let catalogRequestAborted = false;
    let liveRequestAborted = false;
    let pageControllerRenewed = false;
    let liveRefreshScheduled = false;
    const withdrawContext = {
      state: {
        sessionContentSuppressed: false,
        refreshRevision: 8,
        refreshRequestController: {
          abort: () => { liveRequestAborted = true; },
        },
        loading: true,
        refreshQueued: true,
        refreshQueuedForceAuxiliary: true,
        sessionCatalogRevision: 4,
        sessionCatalogRequestController: {
          abort: () => { catalogRequestAborted = true; },
        },
        sessionCatalogLoading: true,
        auxiliarySliceLastAttempt: { sessionCatalog: 123 },
        auxiliarySliceLastSuccess: { sessionCatalog: 456 },
        sessionCatalog: {
          items: [{
            promptPreview: "private prompt",
            displayTitle: null,
            derivedTitle: "private prompt",
            titleProvenance: "prompt_preview",
            titleUpdatedAt: "2026-08-30T00:00:00Z",
          }],
        },
        overview: {
          activeSessions: [{
            promptPreview: "private live prompt",
            displayTitle: null,
            derivedTitle: "private live prompt",
            titleProvenance: "prompt_preview",
          }],
        },
      },
      nonBlank: value => typeof value === "string" && value.trim()
        ? value.trim()
        : null,
      sessionWithoutCapturedContent: item => ({
        ...item,
        promptPreview: null,
        derivedTitle: null,
        titleProvenance: null,
        titleUpdatedAt: null,
      }),
      discarded: [],
      discardLastGoodDashboardSlice: name => {
        withdrawContext.discarded.push(name);
      },
      renewPageRequestController: () => { pageControllerRenewed = true; },
      scheduleRefresh: () => { liveRefreshScheduled = true; },
      renderSessionView: () => {},
      result: null,
    };
    runInNewContext(
      `${js.slice(withdrawStart, withdrawEnd)}
      withdrawSessionCatalogContent();
      result = {
        suppressed: state.sessionContentSuppressed,
        refreshRevision: state.refreshRevision,
        loading: state.loading,
        refreshQueued: state.refreshQueued,
        revision: state.sessionCatalogRevision,
        loading: state.sessionCatalogLoading,
        attempt: state.auxiliarySliceLastAttempt.sessionCatalog,
        success: state.auxiliarySliceLastSuccess.sessionCatalog,
        item: state.sessionCatalog.items[0],
        liveItem: state.overview.activeSessions[0],
      };`,
      withdrawContext,
    );
    assert.equal(catalogRequestAborted, true);
    assert.equal(liveRequestAborted, true);
    assert.equal(pageControllerRenewed, true);
    assert.equal(liveRefreshScheduled, true);
    assert.deepEqual(withdrawContext.discarded, ["sessionCatalog", "overview"]);
    assert.deepEqual(
      {
        suppressed: withdrawContext.result.suppressed,
        refreshRevision: withdrawContext.result.refreshRevision,
        liveLoading: withdrawContext.result.loading,
        refreshQueued: withdrawContext.result.refreshQueued,
        revision: withdrawContext.result.revision,
        loading: withdrawContext.result.loading,
        attempt: withdrawContext.result.attempt,
        success: withdrawContext.result.success,
        promptPreview: withdrawContext.result.item.promptPreview,
        derivedTitle: withdrawContext.result.item.derivedTitle,
        titleProvenance: withdrawContext.result.item.titleProvenance,
        livePromptPreview: withdrawContext.result.liveItem.promptPreview,
        liveDerivedTitle: withdrawContext.result.liveItem.derivedTitle,
      },
      {
        suppressed: true,
        refreshRevision: 9,
        liveLoading: false,
        refreshQueued: false,
        revision: 5,
        loading: false,
        attempt: 0,
        success: 0,
        promptPreview: null,
        derivedTitle: null,
        titleProvenance: null,
        livePromptPreview: null,
        liveDerivedTitle: null,
      },
    );
    const generationHelperStart = js.indexOf(
      "function contentAnalyticsGeneration",
    );
    const generationHelperEnd = js.indexOf(
      "function usageRangeLabel",
      generationHelperStart,
    );
    const generationContext = {
      state: {
        contentAnalyticsObservedGeneration: 4,
        contentAnalyticsRequestRevision: 0,
        contentAnalyticsValidatedRequestKey: "content:720:8:8:enabled",
        contentAnalyticsLastAutomaticAttempt: 123,
        contentAnalytics: { messageCount: 7, analyticsGeneration: 4 },
        contentAnalyticsError: null,
        contentAnalyticsLastSuccess: new Date(),
        contentSessions: { sessions: [1] },
        contentSessionsError: null,
        contentSessionsLastSuccess: new Date(),
        contentStorage: null,
        contentStorageError: null,
        contentStorageLastSuccess: null,
        lowPriorityRefreshQueued: false,
      },
      result: null,
    };
    runInNewContext(
      `${js.slice(generationHelperStart, generationHelperEnd)}
      applyContentStorageSnapshot({ analyticsGeneration: 5, messageCount: 0 });
      applyContentStorageSnapshot({ analyticsGeneration: 4, messageCount: 99 });
      result = {
        aggregate: state.contentAnalytics,
        generation: state.contentAnalyticsObservedGeneration,
        storageGeneration: state.contentStorage.analyticsGeneration,
        storageMessages: state.contentStorage.messageCount,
        revision: state.contentAnalyticsRequestRevision,
        queued: state.lowPriorityRefreshQueued,
      };`,
      generationContext,
    );
    assert.deepEqual(
      { ...generationContext.result },
      {
        aggregate: null,
        generation: 5,
        storageGeneration: 5,
        storageMessages: 0,
        revision: 1,
        queued: true,
      },
      "A newer cross-page content generation must withdraw the older aggregate and queue one fresh validation.",
    );
  }],
  ["history backfill and retention controls are present and bounded", () => {
    assert.match(html, /setting-backfill-enabled/);
    assert.match(html, /setting-backfill-idle/);
    assert.match(
      html,
      /id="setting-backfill-files"[^>]*min="1"[^>]*max="256"/,
    );
    assert.match(html, /setting-content-retention/);
    assert.match(settings, /ContentRetentionDays[^=]*=\s*90/);
    assert.match(settings, /Math\.Clamp\(ContentRetentionDays,\s*0,\s*3650\)/);
    assert.match(
      settings,
      /HistoryBackfillMaxFilesPerBatch[\s\S]*Math\.Clamp\([\s\S]*1,[\s\S]*256\)/,
    );
    assert.match(html, /id="history-backfill-now"/);
    assert.match(js, /backfillRequestInFlight:\s*false/);
    assert.match(
      js,
      /state\.backfillRequestInFlight\s*\|\|\s*state\.backfill\?\.manualAvailable === false/,
    );
    assert.match(
      js,
      /api\("\/api\/v1\/history\/backfill\/run",\s*\{\s*method:\s*"POST"\s*\}\)/,
    );
    assert.match(
      js,
      /finally\s*\{[\s\S]*state\.backfillRequestInFlight = false;[\s\S]*syncHistoryBackfillAction\(\)/s,
    );
    assert.match(
      js,
      /await Promise\.all\(\[[\s\S]*refreshAuxiliary\(\{ force: true \}\)[\s\S]*refreshAdvancedAnalytics\(\)[\s\S]*refreshQuotaHistory\(\)/s,
      "A completed manual batch must refresh every affected visible chart.",
    );
  }],
  ["manual history backfill stays bounded alongside the automatic scheduler", () => {
    assert.match(app, /RunHistoryBackfillLoopAsync/);
    assert.match(app, /history\.backfill\.automatic_batch/);
    const manualBackfill = app.match(
      /private async Task<HistoryBackfillBatchResult> RunHistoryBackfillNowAsync\([\s\S]*?\n    \}\n\n    private static bool HasHistoryBackfillDataChanges/s,
    )?.[0];
    assert.ok(manualBackfill, "The bounded manual history backfill path was not found.");
    assert.match(manualBackfill, /MaxFilesPerBatch = Math\.Clamp\([\s\S]*?4,[\s\S]*?16\)/s);
    assert.match(manualBackfill, /MaxBytesPerBatch = Math\.Clamp\([\s\S]*?manualMinimumBytes,[\s\S]*?manualMaximumBytes\)/s);
    assert.match(manualBackfill, /HasHistoryBackfillDataChanges\(result\)/);
    assert.match(
      app,
      /private static bool HasHistoryBackfillDataChanges\(\s*HistoryBackfillBatchResult result\)[\s\S]*result\.FilesTouched > 0/s,
    );
  }],
  ["live polling updates live surfaces without rerendering the session catalogue", () => {
    const refreshOverview = js.match(
      /const refreshOverview = api\([\s\S]*?const refreshProcesses =/,
    )?.[0];
    assert.ok(refreshOverview, "The live refresh branch was not found.");
    assert.match(refreshOverview, /renderLiveOverview\(\)/);
    assert.doesNotMatch(refreshOverview, /\brender\(\)/);
    assert.match(
      js,
      /function render\(\)\s*\{[\s\S]*renderLiveOverview\(\);[\s\S]*renderSessionView\(\);/s,
    );
  }],
  ["official OTel is explicit isolated and fully wired through settings", () => {
    assert.match(html, /data-card-id="otel"/);
    assert.match(html, /不并入 JSONL Token 总览/);
    assert.match(html, /24H 官方事件/);
    assert.match(html, /id="otel-events">读取中<\/strong>/);
    assert.match(html, /id="otel-conversations">读取中<\/strong>/);
    assert.match(html, /id="otel-tokens">读取中<\/strong>/);
    assert.match(js, /Number\.isFinite\(summary\?\.eventCount\)/);
    assert.match(js, /Number\.isFinite\(summary\?\.conversationCount\)/);
    assert.match(js, /formatTokens\(usage\?\.reportedTotalTokens\)/);
    assert.doesNotMatch(js, /summary\.(?:eventCount|conversationCount|apiRequestCount|sseEventCount)\s*\|\|\s*0/);
    assert.doesNotMatch(js, /usage\.(?:reportedTotalTokens|inputTokens|cachedInputTokens|outputTokens)\s*\|\|\s*0/);
    assert.match(html, /14 天且最多 25 万行/);
    assert.match(html, /setting-otel-enabled/);
    assert.match(js, /api\("\/api\/v1\/otel\/status"\)/);
    assert.match(js, /api\("\/api\/v1\/otel\/config-snippet",\s*\{\s*method:\s*"POST"/s);
    assert.match(js, /codexOtelEnabled:\s*\$\("#setting-otel-enabled"\)\.checked/);
    assert.match(js, /codexOtelPort:\s*Number\(\$\("#setting-otel-port"\)\.value\)/);
    assert.match(js, /data\.restartRequired/);
    assert.match(js, /const lastReceivedAt\s*=\s*data\.lastReceivedAtUtc/);
    assert.match(js, /const ready\s*=\s*!stale/);
    assert.match(js, /遥测就绪/);
    assert.match(js, /button\.disabled\s*=\s*stale/s);
    assert.match(host, /MapPost\(\s*"\/api\/v1\/otel\/config-snippet"/s);
    assert.match(host, /Results\.Conflict/);
    assert.match(settings, /CodexOtelEnabled[^=]*=\s*true/);
    assert.match(settings, /CodexOtelPort[^=]*=\s*4319/);
  }],
  ["OTel wizard previews confirms backs up and rolls back without persisting secrets", () => {
    assert.match(html, /id="otel-preview-config"/);
    assert.match(html, /id="otel-config-diff"[^>]*aria-label="已脱敏的 Codex 配置差异"/);
    assert.match(html, /id="otel-apply-confirm"/);
    assert.match(html, /id="otel-apply-config"[^>]*disabled/);
    assert.match(html, /id="otel-backup-path"/);
    assert.match(html, /id="otel-rollback-confirm"/);
    assert.match(html, /id="otel-rollback-config"[^>]*disabled/);
    assert.match(html, /复制片段（手工）/);
    assert.match(js, /otelConfigRequest\("\/api\/v1\/otel\/config\/preview"\)/);
    assert.match(js, /"\/api\/v1\/otel\/config\/apply"/);
    assert.match(js, /expectedOriginalSha256:\s*preview\.originalSha256/);
    assert.match(js, /"\/api\/v1\/otel\/config\/rollback"/);
    assert.match(js, /backupPath:\s*wizard\.backupPath/);
    assert.match(js, /expectedCurrentSha256:\s*wizard\.currentSha256/);
    assert.match(js, /confirmed:\s*true/);
    assert.match(js, /preview\?\.diff/);
    assert.match(js, /error\?\.status === 403/);
    assert.match(js, /error\?\.status === 409/);
    assert.match(js, /error\?\.status === 422/);
    assert.match(js, /error\?\.status === 503/);
    assert.match(js, /otel_user_owned_configuration/);
    assert.match(js, /检测到你已有的 \[otel\] 配置/);
    assert.match(js, /自动应用已关闭；请复制手工片段后自行合并/);
    assert.match(css, /\.otel-config-wizard\s*\{/);
    assert.match(css, /\.otel-config-diff\s*\{/);
    const start = js.indexOf("async function otelConfigRequest");
    const end = js.indexOf("function otelDraftMatchesRuntime");
    assert.ok(start >= 0 && end > start, "The OTel wizard functions could not be isolated.");
    const wizardSource = js.slice(start, end);
    assert.doesNotMatch(wizardSource, /localStorage|sessionStorage|console\./);
    assert.doesNotMatch(wizardSource, /\.innerHTML\s*=/);
  }],
  ["OTel copy warns about the secret without pretending to clear the clipboard", () => {
    assert.match(html, /配置片段包含本机接收 secret/);
    assert.match(js, /已复制（包含本机接收 secret）/);
    assert.match(js, /手动用非敏感内容覆盖剪贴板/);
    assert.doesNotMatch(js, /clipboard\.writeText\(\s*["']["']\s*\)/);
  }],
  ["handled fork identity notices remain visible without degrading health", () => {
    assert.match(js, /degradesCompatibility\s*===\s*false/);
    assert.match(js, /已安全处理.*分叉身份提示/);
  }],
  ["settings cancellation cannot submit the form", () => {
    assert.match(html, /id="settings-close"[^>]*type="button"[^>]*autofocus/);
    assert.match(html, /id="settings-cancel"[^>]*type="button"/);
    assert.match(html, /id="settings-save"[^>]*type="submit"/);
  }],
  ["compact view has a no-clipping single-column fallback at 350px", () => {
    assert.match(css, /@media\s*\(max-width:\s*350px\)/);
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\.dashboard-grid\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)/s,
    );
    assert.match(css, /overflow-x:\s*hidden/);
  }],
  ["compact header keeps the live health state visible", () => {
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\.topbar\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)\s+auto\s+auto/s,
    );
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\.topbar-center\s*\{[^}]*display:\s*flex/s,
    );
    assert.doesNotMatch(
      css,
      /body\[data-view="compact"\]\s+\.topbar-center\s+\.freshness\s*\{[^}]*display:\s*none/s,
    );
  }],
  ["compact cards omit full-dashboard resize chrome and keep badges readable on half-width cards", () => {
    assert.match(
      js,
      /function installLayoutEditing\(\)[\s\S]*card\.draggable = false;[\s\S]*if \(view !== "full"\) \{[\s\S]*applySavedLayout\(\);[\s\S]*return;/s,
    );
    assert.match(
      js,
      /if \(view !== "full"\)[\s\S]*return;[\s\S]*handle\.className = "layout-drag-handle"[\s\S]*controls\.className = "layout-size-controls"[\s\S]*data-layout-width="-1"/s,
    );
    assert.doesNotMatch(
      css,
      /body\[data-view="compact"\]\s+\[data-card-id="tokens"\]\s+\.source-badge,[\s\S]*\[data-card-id="runtime"\]\s+\.source-badge\s*\{\s*display:\s*none/s,
    );
  }],
  ["390px compact prioritizes exact usage over the full session table without horizontal overflow", () => {
    assert.match(css, /@media\s*\(max-width:\s*420px\)/);
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\[data-card-id="tokens"\][\s\S]*?display:\s*block/s,
    );
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\.card\s*\{[^}]*display:\s*none/s,
    );
    assert.doesNotMatch(
      css,
      /body\[data-view="compact"\]\s+\[data-card-id="sessions"\][\s\S]{0,180}?display:\s*block/s,
    );
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\.dashboard-grid\s*\{[^}]*grid-template-columns:\s*repeat\(2,\s*minmax\(0,\s*1fr\)\)/s,
    );
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\.card\s*\{[^}]*min-width:\s*0/s,
    );
    assert.match(
      css,
      /@media\s*\(max-width:\s*480px\)[\s\S]*body\[data-view="compact"\]\s+\.usage-summary-strip\s*\{[^}]*display:\s*grid[^}]*overflow-x:\s*hidden/s,
    );
    assert.match(
      css,
      /@media\s*\(max-width:\s*480px\)[\s\S]*body\[data-view="compact"\]\s+\.usage-summary-periods\s*\{[^}]*grid-template-columns:\s*repeat\(2,\s*minmax\(0,\s*1fr\)\)/s,
    );
  }],
  ["overlay strip is absent from normal page flow and only shown in overlay view", () => {
    assert.match(css, /\.overlay-strip\s*\{[^}]*display:\s*none/s);
    assert.match(
      css,
      /body\[data-view="overlay"\]\s+#overlay-strip\s*\{[^}]*display:\s*grid/s,
    );
  }],
  ["hidden pages stop future polling, preserve reads, and reconnect when visible", async () => {
    assert.match(
      js,
      /function stopPageActivity\(\{ abortRequests = false \} = \{\}\)[\s\S]*if \(abortRequests\) abortPageApiRequests\(\)/,
    );
    assert.match(
      js,
      /if\s*\(document\.hidden\)\s*\{\s*\/\/[\s\S]*stopPageActivity\(\)/s,
    );
    assert.match(js, /async function runForegroundRefresh\(\)/);
    assert.match(
      js,
      /abortPageApiRequests\(\);\s*renewPageRequestController\(\);\s*connectEvents\(\);[\s\S]*const foregroundLive = refresh\(\{ foreground: true, deferAuxiliary: true \}\);[\s\S]*const immediateSlices = refreshForegroundVisibleSlices\(\);[\s\S]*await foregroundLive;[\s\S]*const postCommitSlices = refreshForegroundVisibleSlices\(\{\s*includeAuxiliary: false,\s*\}\);[\s\S]*await Promise\.all\(\[immediateSlices, postCommitSlices\]\)/,
    );
    assert.match(
      js,
      /foreground \? "\/api\/v1\/live\/foreground-refresh" : "\/api\/v1\/live"[\s\S]*\? \{ method: "POST", signal: requestController\.signal \}/,
    );
    assert.match(
      js,
      /async function refreshForegroundVisibleSlices\(\{ includeAuxiliary = true \} = \{\}\)[\s\S]*if \(includeAuxiliary\)[\s\S]*refreshAuxiliary\(\{ includeHistory: false \}\)[\s\S]*Promise\.allSettled\(\[[\s\S]*historyVisible \? refreshHistorySeriesOnly\(\)[\s\S]*refreshAdvancedAnalytics\(\)[\s\S]*refreshQuotaHistory\(\)/,
    );
    assert.match(
      js,
      /if \(state\.foregroundRefreshRunning\) \{\s*state\.foregroundRefreshQueued = true;/,
    );
    assert.match(
      js,
      /if \(state\.eventSource && !state\.eventSource\.signal\.aborted\) return;/,
    );
    assert.match(
      js,
      /if \(state\.foregroundTelemetryCatchUpArmed\)[\s\S]*state\.foregroundTelemetryCatchUpQueued = true;[\s\S]*runForegroundTelemetryCatchUp\(\)/,
    );
    const catchUpStart = js.indexOf("async function runForegroundTelemetryCatchUp");
    const foregroundStart = js.indexOf("async function runForegroundRefresh", catchUpStart);
    const foregroundEnd = js.indexOf("\nfunction resumeDashboardFromForeground", foregroundStart);
    const catchUpSource = js.slice(catchUpStart, foregroundStart);
    const foregroundSource = js.slice(foregroundStart, foregroundEnd);
    assert.match(
      catchUpSource,
      /await Promise\.all\(\[\s*refresh\(\{ deferAuxiliary: true \}\),\s*refreshForegroundVisibleSlices\(\{ includeAuxiliary: false \}\),\s*\]\)/s,
      "SSE catch-up must not wait for /live before starting visible telemetry slices.",
    );
    assert.equal(
      [...foregroundSource.matchAll(/await Promise\.all\(\[/g)].length,
      2,
      "Both the initial foreground refresh and its queued catch-up must run /live and visible slices in parallel.",
    );
    assert.doesNotMatch(
      `${catchUpSource}\n${foregroundSource}`,
      /await refresh\(\{ deferAuxiliary: true \}\);\s*await refreshForegroundVisibleSlices\(\);/,
    );
    let singleForegroundSliceOptions = [];
    const singleForegroundContext = {
      document: { hidden: false },
      token: "local-test-token",
      state: {
        foregroundRefreshRunning: false,
        foregroundRefreshQueued: false,
        foregroundTelemetryCatchUpArmed: false,
        foregroundTelemetryCatchUpQueued: false,
      },
      abortPageApiRequests: () => {},
      renewPageRequestController: () => {},
      connectEvents: () => {},
      refresh: () => Promise.resolve(),
      refreshForegroundVisibleSlices: options => {
        singleForegroundSliceOptions.push(options);
        return Promise.resolve();
      },
      runForegroundTelemetryCatchUp: () => {},
      queueMicrotask,
    };
    await runInNewContext(
      `${foregroundSource}\n(async () => { await runForegroundRefresh(); })()`,
      singleForegroundContext,
    );
    assert.deepEqual(
      singleForegroundSliceOptions.map(options => options?.includeAuxiliary ?? true),
      [true, false],
      "One foreground generation must start auxiliary data exactly once.",
    );
    const visibleSlicesStart = js.indexOf("async function refreshForegroundVisibleSlices");
    const visibleSlicesEnd = js.indexOf(
      "\nasync function runForegroundTelemetryCatchUp",
      visibleSlicesStart,
    );
    const visibleSlicesSource = js.slice(visibleSlicesStart, visibleSlicesEnd);
    const foregroundEvents = [];
    let commitSlowAuxiliary;
    let commitHistory;
    const visibleSlicesContext = {
      document: { hidden: false },
      token: "local-test-token",
      state: {
        lastAuxiliaryRefresh: 1,
        auxiliaryHistoryRevision: 3,
        auxiliaryRefreshQueuedIncludeHistory: true,
      },
      dashboardCardIsVisible: cardId => cardId === "history",
      refreshHistorySeriesOnly: () => {
        foregroundEvents.push("history:start");
        return new Promise(resolve => {
          commitHistory = () => {
            foregroundEvents.push("history:commit");
            resolve();
          };
        });
      },
      refreshAuxiliary: options => {
        foregroundEvents.push(`auxiliary:start:${String(options.includeHistory)}`);
        return new Promise(resolve => {
          commitSlowAuxiliary = () => {
            foregroundEvents.push("auxiliary:commit");
            resolve();
          };
        });
      },
      refreshAdvancedAnalytics: () => {
        foregroundEvents.push("advanced:start");
        return Promise.resolve();
      },
      refreshQuotaHistory: () => {
        foregroundEvents.push("quota:start");
        return Promise.resolve();
      },
      acknowledgeTelemetrySliceRefreshes: () => foregroundEvents.push("acknowledge"),
      result: null,
    };
    runInNewContext(
      `${visibleSlicesSource}\nresult = refreshForegroundVisibleSlices();`,
      visibleSlicesContext,
    );
    assert.deepEqual(
      foregroundEvents.slice(0, 4),
      ["auxiliary:start:false", "history:start", "advanced:start", "quota:start"],
      "Foreground history, auxiliary data, advanced flow, and quota history must launch together.",
    );
    assert.equal(visibleSlicesContext.state.auxiliaryHistoryRevision, 4);
    assert.equal(visibleSlicesContext.state.auxiliaryRefreshQueuedIncludeHistory, false);
    commitHistory();
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(
      foregroundEvents,
      [
        "auxiliary:start:false",
        "history:start",
        "advanced:start",
        "quota:start",
        "history:commit",
        "acknowledge",
      ],
      "History must be able to commit while slow summary/session auxiliary work remains unresolved.",
    );
    await visibleSlicesContext.result;
    assert.equal(foregroundEvents.at(-1), "acknowledge");
    commitSlowAuxiliary();
    assert.equal(
      foregroundEvents.filter(event => event === "history:start").length,
      1,
      "The same foreground refresh must not double-read history through refreshAuxiliary.",
    );
    assert.equal(foregroundEvents.at(-1), "auxiliary:commit");
    assert.match(
      js,
      /window\.addEventListener\("beforeunload", \(\) => \{\s*stopPageActivity\(\{ abortRequests: true \}\);\s*writeLastGoodDashboardSlices\(true\);/,
    );
  }],
  ["tray close releases WebView and the next open recreates a window", () => {
    assert.match(app, /_mainWindow\s*\?\?=\s*CreateMainWindow\(\)/);
    assert.match(app, /_mainWindow\s*=\s*null/);
    assert.match(app, /firstWindow\.BrowserReleased/);
    assert.match(dashboardWindow, /CoreWebView2\?\.Stop\(\)/);
    assert.match(dashboardWindow, /_browser\.Dispose\(\)/);
  }],
  ["production browser opens are concurrent-safe and briefly debounced", () => {
    assert.match(
      app,
      /BrowserLaunchDebounceWindow\s*=\s*\n?\s*TimeSpan\.FromSeconds\(3\)/,
    );
    assert.match(app, /private readonly object _browserLaunchGate = new\(\)/);
    assert.match(
      app,
      /private readonly string _browserInstanceId = Guid\.NewGuid\(\)\.ToString\("N"\)/,
    );
    assert.match(app, /private bool _browserLaunchInProgress/);
    assert.match(app, /private long _lastSuccessfulBrowserLaunchTimestamp/);
    assert.match(
      app,
      /if \(!_smokeTest\)\s*\{\s*productionLaunchReserved = TryReserveProductionBrowserLaunch\(\)/s,
    );
    assert.match(
      app,
      /lock \(_browserLaunchGate\)[\s\S]*if \(_browserLaunchInProgress\)[\s\S]*Stopwatch\.GetElapsedTime\(lastLaunch\)[\s\S]*BrowserLaunchDebounceWindow/s,
    );
    assert.match(
      app,
      /_lastSuccessfulBrowserLaunchTimestamp = launched\s*\?\s*Stopwatch\.GetTimestamp\(\)\s*:\s*0;/s,
    );
    assert.match(
      app,
      /var dashboardUri = _dashboardHost\.GetDashboardUri\("full"\);[\s\S]*new UriBuilder\(dashboardUri\)[\s\S]*"&instance="[\s\S]*new ProcessStartInfo\(browserUri\.AbsoluteUri\)/,
    );
    const openStart = app.indexOf("private async Task OpenInBrowserSafelyAsync()");
    const reserveAt = app.indexOf("TryReserveProductionBrowserLaunch()", openStart);
    const lazyStartAt = app.indexOf("await EnsureDashboardStartedAsync()", openStart);
    const processStartAt = app.indexOf("Process.Start(", openStart);
    assert.ok(
      openStart >= 0
        && reserveAt > openStart
        && lazyStartAt > reserveAt
        && processStartAt > lazyStartAt,
      "Production launch reservation must wrap lazy dashboard start and browser launch.",
    );
  }],
  ["critical tray flashing is bounded and can be muted without hiding severity", () => {
    assert.match(trayIcon, /CriticalFlashDuration\s*=\s*TimeSpan\.FromSeconds\(12\)/);
    assert.match(trayIcon, /CriticalAlertCooldown\s*=\s*TimeSpan\.FromMinutes\(10\)/);
    assert.match(trayIcon, /静默提醒（仍显示状态颜色）/);
    assert.match(trayIcon, /AdvanceCriticalFlash/);
    assert.match(trayIcon, /level\s*!=\s*AlertLevel\.Critical/);
    assert.match(trayIcon, /_refreshTimer\.Interval\s*=\s*TimeSpan\.FromSeconds\(1\)/);
  }],
  ["quota surfaces preserve every window, source, freshness, and unknown semantics", () => {
    assert.match(providers, /capacityOverview\(official, summary\.label, formatClock/);
    assert.match(html, /id="quota-windows"[^>]*aria-label="全部额度窗口"/);
    assert.match(html, /id="overlay-quota-detail"/);
    assert.match(html, /id="overlay-pace"/);
    const draw = providers.slice(providers.indexOf("function renderForecast()"), providers.indexOf("function clearClaudeForecast("));
    assert.match(draw, /viewMode === "overlay"[\s\S]*#overlay-pace[\s\S]*summary\.label/);
    assert.doesNotMatch(draw, /paceReading\(|hoursToExhaustion|own_history|lastActiveRate/);
    assert.match(js, /const assessment = codex\?\.quotaAssessment \|\| \{\}/);
    assert.match(js, /Array\.isArray\(assessment\.windows\)/);
    assert.match(js, /Array\.isArray\(assessment\.sources\)/);
    assert.match(js, /assessment\.maximumFreshUsedPercent/);
    assert.match(js, /codex\?\.quotaSeverity/);
    assert.match(host, /QuotaAssessmentPolicy\.GetSeverity\(/);
    assert.match(host, /QuotaSeverity = severity\.ToString\(\)\.ToLowerInvariant\(\)/);
    assert.doesNotMatch(js, /function normalizeQuotaWindows\(/);
    assert.doesNotMatch(js, /function quotaWindowOrder\(/);
    assert.doesNotMatch(js, /windows\.some\(item => item\.isStale\)/);
    assert.match(js, /codex_app_server_v2:\s*"Codex 官方应用服务"/);
    assert.match(js, /codex_jsonl:\s*"Codex 本地会话记录"/);
    assert.match(js, /quotaFetchedLabel\(window\.fetchedAt\)/);
    assert.match(js, /不会按 0 或“无限”处理/);
    assert.doesNotMatch(js, /quota\s*\|\|\s*0/);
    assert.match(css, /\.quota-ring\.unknown/);
    assert.match(css, /\.quota-ring\.warning/);
    assert.match(css, /data-quota-state="warning"/);
    assert.match(nativeTelemetry, /internal static class NativeQuotaSemantics/);
    assert.doesNotMatch(nativeTelemetry, /NativeQuotaSummary|Summarize\(|GetSeverity\(/);
    assert.match(nativeTelemetry, /额度未知（非 0 \/ 非无限）/);
    assert.match(nativeTelemetry, /QuotaSources\.CodexAppServerV2\s*=>\s*"Codex 官方接口"/);
    assert.match(nativeTelemetry, /QuotaSources\.CodexLocalJsonl\s*=>\s*"本地 JSONL"/);
    assert.match(nativeTelemetry, /100d - usedPercent\.Value/);
    assert.match(nativeTelemetry, /% 剩余/);
    assert.match(quotaModels, /public static class QuotaAssessmentPolicy/);
    assert.match(quotaModels, /public sealed record QuotaAssessment\(/);
    assert.match(nativeCompact, /snapshot\.QuotaAssessment/);
    assert.match(nativeOverlay, /snapshot\.QuotaAssessment/);
    assert.doesNotMatch(trayIcon, /summary\.QuotaWindows/);
    assert.match(trayIcon, /summary\.QuotaText/);
    assert.doesNotMatch(trayIcon, /summary\.QuotaUsedPercent\s*\?\?\s*0/);
    assert.match(trayIcon, /SetIcon\(null,\s*AlertLevel\.Stale/);
    assert.match(trayIcon, /SetIcon\(\s*summary\.Left,/);

    const remainingHelperStart = js.indexOf("function quotaRemainingPercent");
    const remainingHelperEnd = js.indexOf("\nfunction quotaWindowStatus", remainingHelperStart);
    assert.ok(remainingHelperStart >= 0 && remainingHelperEnd > remainingHelperStart);
    const remainingContext = { result: null };
    runInNewContext(
      `${js.slice(remainingHelperStart, remainingHelperEnd)}
      result = [
        quotaRemainingPercent({ usedPercent: 0 }),
        quotaRemainingPercent({ usedPercent: 31 }),
        quotaRemainingPercent({ usedPercent: 72 }),
        quotaRemainingPercent({ usedPercent: 100 }),
        quotaRemainingPercent(null),
      ];`,
      remainingContext,
    );
    assert.deepEqual(Array.from(remainingContext.result), [100, 69, 28, 0, null]);

    const quotaHelpers = js.match(
      /const quotaSourceLabels = Object\.freeze\([\s\S]*?(?=\nfunction renderQuota\()/,
    )?.[0];
    assert.ok(quotaHelpers, "Quota normalization helpers could not be isolated.");
    assert.doesNotMatch(quotaHelpers, /freshUsage/);
    const present = codex => {
      const context = { codex, result: null };
      runInNewContext(
        `function nonBlank(value) {
          return typeof value === "string" && value.trim() ? value.trim() : null;
        }
        ${quotaHelpers}
        result = quotaPresentation(codex);`,
        context,
      );
      return context.result;
    };

    const missing = present({ quotaAssessment: { windows: [], sources: [] } });
    assert.equal(missing.windows.length, 0);
    assert.equal(missing.lead, null);
    assert.equal(missing.severity, "stale");

    const legacyWindow = {
      windowName: "primary",
      usedPercent: 0,
      windowMinutes: 300,
      resetsAt: "2099-01-01T00:00:00Z",
      source: "legacy_flat",
    };
    const legacyZero = present({ quotaSeverity: "normal", quotaAssessment: {
      windows: [legacyWindow],
      primary: legacyWindow,
      lead: legacyWindow,
      sources: ["legacy_flat"],
      hasFresh: true,
      hasStale: false,
      hasConflict: false,
      maximumFreshUsedPercent: 0,
    } });
    assert.equal(legacyZero.windows.length, 1);
    assert.equal(legacyZero.lead.usedPercent, 0);
    assert.equal(legacyZero.lead.source, "legacy_flat");
    assert.equal(legacyZero.severity, "normal");

    const primary = {
      windowName: "primary",
      usedPercent: 31,
      source: "codex_app_server_v2",
      fetchedAt: "2026-07-27T00:00:00Z",
    };
    const secondary = {
      windowName: "secondary",
      usedPercent: 72,
      source: "codex_jsonl",
      fetchedAt: "2026-07-27T00:00:00Z",
      isStale: true,
      isLastGood: true,
      hasConflict: true,
    };
    const allWindows = present({ quotaSeverity: "warning", quotaAssessment: {
      windows: [primary, secondary],
      primary,
      secondary,
      lead: primary,
      sources: ["codex_app_server_v2", "codex_jsonl"],
      hasFresh: true,
      hasStale: true,
      hasConflict: true,
      maximumFreshUsedPercent: 31,
    } });
    assert.equal(allWindows.windows.length, 2);
    assert.equal(allWindows.primary.usedPercent, 31);
    assert.equal(allWindows.secondary.usedPercent, 72);
    assert.equal(allWindows.hasStale, true);
    assert.equal(allWindows.hasConflict, true);
    assert.equal(allWindows.severity, "warning");
    const quotaRender = js.slice(
      js.indexOf("function renderQuota("),
      js.indexOf("function renderSessions("),
    );
    assert.doesNotMatch(quotaRender, /quotaCriticalPercent|quotaWarningPercent/);
    assert.match(quotaRender, /liveQuota\.current = \{ key, remainingPercent, lead/);
    assert.match(quotaRender, /historical \? " · 当前待核"/);
    assert.doesNotMatch(quotaRender, /#quota-ring|#quota-value/);
    assert.doesNotMatch(quotaRender, /lead\.usedPercent/);
    const overlayRender = js.slice(
      js.indexOf("function renderOverlay("),
      js.indexOf("async function loadSettings("),
    );
    assert.doesNotMatch(overlayRender, /quotaCriticalPercent|quotaWarningPercent/);
    assert.match(overlayRender, /quotaRemainingPercent\(window\)/);
    assert.doesNotMatch(overlayRender, /window\.usedPercent/);
    assert.doesNotMatch(js, /% 已用|<span>已使用 \$\{Number\(point\.source\.usedPercent\)/);
  }],
  ["process surfaces reconstruct the parent tree and distinguish WS from private bytes", () => {
    assert.match(html, /id="process-private-memory"/);
    assert.match(html, /id="process-list"[^>]*aria-label="Codex 进程父子树"/);
    assert.match(html, /id="overlay-memory-detail"/);
    assert.match(js, /function processTreeEntries\(processes = \[\]\)/);
    assert.match(js, /function processDisplayInfo\(item = \{\}\)/);
    assert.match(js, /function processDisplayEntries\(processes = \[\]\)/);
    assert.match(js, /界面渲染/);
    assert.match(js, /任务协调/);
    assert.match(js, /\^chatgpt\$\/, "界面进程", "Codex 桌面界面与渲染"/);
    assert.match(js, /\^\(node_repl\|node\|nodejs\)\$/);
    assert.match(js, /"任务执行器", "运行工具调用或子任务"/);
    assert.match(js, /groupedProcesses: memberItems/);
    assert.match(js, /groups\.get\(key\) \|\| \[\][\s\S]*members\.length < 3/);
    assert.match(js, /class="process-technical-details"/);
    assert.match(js, /任务终端/);
    assert.match(js, /控制台宿主/);
    assert.match(html, /程序名与 PID 收进“技术详情”/);
    assert.match(js, /samplingIncomplete \? " · 部分未取到"/);
    assert.match(js, /item\.parentProcessId/);
    assert.match(js, /item\.processRole === "descendant"/);
    assert.match(js, /item\.privateMemoryBytes/);
    assert.match(js, /data\.totalPrivateMemoryBytes/);
    assert.match(js, /data\.rootProcessCount/);
    assert.match(js, /data\.descendantProcessCount/);
    assert.match(css, /\.process-tree-name\s*\{[^}]*padding-left:\s*calc\(var\(--tree-depth\) \* 14px\)/s);
    assert.match(css, /\.process-memory-bars \.rank-track\.private-bytes i/);
    assert.match(nativeSampler, /long TotalPrivateMemoryBytes/);
    assert.match(nativeSampler, /int RootProcessCount/);
    assert.match(nativeSampler, /int DescendantProcessCount/);

    const processTreeHelper = js.match(
      /function processTreeEntries\(processes = \[\]\) \{[\s\S]*?(?=\nfunction renderProcesses\()/,
    )?.[0];
    assert.ok(processTreeHelper, "Process tree helper could not be isolated.");
    const context = {
      processes: [
        { processId: 30, parentProcessId: 20, workingSetBytes: 30 },
        { processId: 10, parentProcessId: null, workingSetBytes: 100 },
        { processId: 40, parentProcessId: null, workingSetBytes: 80 },
        { processId: 20, parentProcessId: 10, workingSetBytes: 50 },
      ],
      result: null,
    };
    runInNewContext(
      `${processTreeHelper}
      result = processTreeEntries(processes)
        .map(entry => entry.item.processId + ":" + entry.depth)
        .join(",");`,
      context,
    );
    assert.equal(context.result, "10:0,20:1,30:2,40:0");

    const groupedContext = {
      processes: [
        { processId: 1, parentProcessId: null, processRole: "codex-root", classificationTrusted: true, name: "codex", workingSetBytes: 100 },
        { processId: 2, parentProcessId: 1, processRole: "descendant", classificationTrusted: true, name: "node_repl", workingSetBytes: 10, privateMemoryBytes: 8, cpuPercent: 1, threadCount: 2 },
        { processId: 3, parentProcessId: 1, processRole: "descendant", classificationTrusted: true, name: "node_repl", workingSetBytes: 20, privateMemoryBytes: 16, cpuPercent: 2, threadCount: 3 },
        { processId: 4, parentProcessId: 1, processRole: "descendant", classificationTrusted: true, name: "node_repl", workingSetBytes: 30, privateMemoryBytes: 24, cpuPercent: 3, threadCount: 4 },
      ],
      result: null,
    };
    runInNewContext(
      `function nonBlank(value) {
        return typeof value === "string" && value.trim() ? value.trim() : null;
      }
      ${processTreeHelper}
      result = processDisplayEntries(processes).map(entry => ({
        processId: entry.item.processId,
        groupCount: entry.item.groupedProcesses?.length || 0,
        workingSetBytes: entry.item.workingSetBytes,
        privateMemoryBytes: entry.item.privateMemoryBytes,
        cpuPercent: entry.item.cpuPercent,
        threadCount: entry.item.threadCount,
      }));`,
      groupedContext,
    );
    assert.deepEqual(JSON.parse(JSON.stringify(groupedContext.result)), [
      { processId: 1, groupCount: 0, workingSetBytes: 100 },
      {
        processId: 4,
        groupCount: 3,
        workingSetBytes: 60,
        privateMemoryBytes: 48,
        cpuPercent: 6,
        threadCount: 9,
      },
    ]);
  }],
  ["native compact progress bars replace the animated theme template without losing range accessibility", () => {
    assert.match(nativeCompact, /StaticProgressBarTemplate\s*=\s*\n\s*CreateStaticProgressBarTemplate\(\)/);
    assert.match(nativeCompact, /Template\s*=\s*StaticProgressBarTemplate/);
    assert.match(nativeCompact, /IsIndeterminate\s*=\s*false/);
    assert.match(nativeCompact, /Name\s*=\s*"PART_Track"/);
    assert.match(nativeCompact, /Name\s*=\s*"PART_Indicator"/);
    assert.doesNotMatch(
      nativeCompact,
      /Storyboard|DoubleAnimation|BeginAnimation|VisualStateManager/,
      "The compact progress tracks must not reintroduce a frame-driven animation.",
    );
    assert.match(
      nativeCompact,
      /CreateStaticProgressBar\(\s*"QuotaUsageProgress",\s*"官方额度剩余"\s*\)/,
    );
    assert.match(
      nativeCompact,
      /CreateStaticProgressBar\(\s*"ActiveContextProgress",\s*"最大活动上下文使用率"\s*\)/,
    );
    assert.match(nativeCompact, /AutomationProperties\.SetAutomationId\(progressBar,\s*automationId\)/);
    assert.match(
      nativeCompact,
      /AutomationProperties\.SetName\(progressBar,\s*(?:NativeStrings\.T\()?\s*automationName\s*\)?\)/,
    );
    assert.match(
      nativeCompact,
      /SetProgressValueIfChanged\(\s*_quotaProgress,\s*NativeQuotaSemantics\.RemainingPercent\(primary\)\s*\?\?\s*0\)/,
    );
    assert.match(
      nativeCompact,
      /SetVisibilityIfChanged\(\s*_quotaProgress,\s*primary is null \? Visibility\.Collapsed : Visibility\.Visible\)/,
    );
    assert.match(
      nativeCompact,
      /SetProgressValueIfChanged\(\s*_contextProgress,\s*snapshot\.MaxActiveContextPercent\)/,
    );
  }],
  ["native compact quota rows reuse controls and unchanged snapshots avoid dependency-property writes", () => {
    assert.match(
      nativeCompact,
      /Dictionary<string,\s*TextBlock>\s+_quotaWindowRows[\s\S]*?StringComparer\.OrdinalIgnoreCase/,
    );
    assert.match(nativeCompact, /string\[\]\s+_quotaWindowRowOrder\s*=\s*\[\]/);
    assert.match(
      nativeCompact,
      /if\s*\(!QuotaWindowOrderMatches\(desiredOrder\)\)\s*\{\s*SynchronizeQuotaWindowRows\(desiredOrder\)/,
    );
    assert.match(nativeCompact, /GetOrCreateQuotaWindowRow\(rowState\.Key\)/);
    assert.doesNotMatch(
      nativeCompact,
      /_quotaWindows\.Children\.Clear\(\)/,
      "Quota rows must not be destroyed and rebuilt on every native refresh.",
    );
    const synchronizeStart = nativeCompact.indexOf("private void SynchronizeQuotaWindowRows");
    const synchronizeEnd = nativeCompact.indexOf(
      "private TextBlock GetOrCreateQuotaWindowRow",
      synchronizeStart,
    );
    const synchronizeSource =
      synchronizeStart >= 0 && synchronizeEnd > synchronizeStart
        ? nativeCompact.slice(synchronizeStart, synchronizeEnd)
        : null;
    assert.ok(synchronizeSource, "Quota row synchronization could not be isolated.");
    assert.match(synchronizeSource, /_quotaWindows\.Children\.Remove\(obsoleteRow\)/);
    assert.match(synchronizeSource, /_quotaWindows\.Children\.Insert\(index,\s*row\)/);
    assert.match(nativeCompact, /_quotaWindowRows\.TryGetValue\(key,\s*out var existing\)/);
    assert.match(nativeCompact, /_quotaWindowRows\.Add\(key,\s*created\)/);
    assert.match(
      nativeCompact,
      /if\s*\(string\.Equals\(target\.Text,\s*value,\s*StringComparison\.Ordinal\)\)\s*\{\s*return false/,
    );
    assert.match(nativeCompact, /if\s*\(!target\.Value\.Equals\(value\)\)/);
    assert.match(nativeCompact, /if\s*\(target\.Visibility\s*!=\s*value\)/);
    const renderStart = nativeCompact.indexOf("protected override void RenderSnapshot");
    const renderEnd = nativeCompact.indexOf(
      "protected override void RenderRefreshFailure",
      renderStart,
    );
    const renderSource =
      renderStart >= 0 && renderEnd > renderStart
        ? nativeCompact.slice(renderStart, renderEnd)
        : null;
    assert.ok(renderSource, "Native compact snapshot rendering could not be isolated.");
    assert.doesNotMatch(
      renderSource,
      /_(?:quota|context|active|today|cpu|memory|process|project|model|observed|health)\w*\.(?:Text|Foreground|Value|Visibility|ToolTip)\s*=/,
      "Snapshot rendering must use compare-before-write helpers for mutable UI properties.",
    );
  }],
  ["native compact and overlay keep large exact-token totals visible", () => {
    assert.match(nativeTelemetry, /GetExactTokenFontSize\(/);
    for (const source of [nativeCompact, nativeOverlay]) {
      assert.match(source, /_todayTokens\.TextTrimming\s*=\s*TextTrimming\.None/);
      assert.match(source, /GetExactTokenFontSize\(/);
      assert.match(source, /_todayTokens[\s\S]*ToolTip/);
    }
    assert.match(nativeCompact, /SetFontSizeIfChanged\(\s*_todayTokens/);
    assert.match(
      nativeCompact,
      /GetExactTokenFontSize\(exactTokenText,\s*24,\s*19,\s*16,\s*13\)/,
    );
    assert.match(
      nativeOverlay,
      /GetExactTokenFontSize\(\s*_todayTokens\.Text,\s*18,\s*15,\s*12,\s*9\)/,
    );
    assert.match(
      nativeOverlay,
      /var closeButton = new WpfButton[\s\S]*?Width\s*=\s*32[\s\S]*?Height\s*=\s*32[\s\S]*?NativeStrings\.T\("关闭悬浮条"\)[\s\S]*?closeButton\.ToolTip\s*=/,
    );
  }],
  ["native and tray refreshes coalesce and back off when idle or hidden", () => {
    assert.match(
      nativeSampler,
      /DefaultCacheLifetime\s*=\s*TimeSpan\.FromSeconds\(5\)/,
    );
    assert.match(
      nativeSampler,
      /ActivityLifetime\s*=\s*\n?\s*TimeSpan\.FromSeconds\(30\)/,
    );
    assert.match(
      nativeSampler,
      /TimeSpan\? maximumAge = null/g,
    );
    assert.match(
      nativeTelemetry,
      /GetSnapshotAsync\(\s*_disposeCancellation\.Token,\s*TimeSpan\.FromMilliseconds\(1500\)\)/s,
    );
    assert.match(
      nativeTelemetry,
      /_lastSuccessfulSnapshotAt = snapshot\.GeneratedAt/,
    );
    assert.match(
      nativeTelemetry,
      /RenderRefreshFailure\(_lastSuccessfulSnapshotAt\)/,
    );
    assert.match(nativeSampler, /_dashboardSnapshots\.GetSnapshotAsync/);
    assert.match(
      dashboardSnapshotRepository,
      /GetNativeTelemetrySummaryAsync\(\s*live,/s,
    );
    assert.doesNotMatch(
      nativeSampler,
      /GetDashboardLiveSnapshotAsync|GetSessionCatalogAsync|GetDiagnosticsAsync|CodexSessionTitleIndex/,
      "Native sampling must not load dashboard, catalog, diagnostics, or title-index data.",
    );
    assert.equal(
      (
        nativeTelemetryRepository.match(
          /AND NOT \{BuildHistoricalGhostEligibilitySql\("sessions"\)\}/g,
        ) ?? []
      ).length,
      2,
      "Both native root queries must retain the shared historical-ghost exclusion.",
    );
    assert.match(nativeSampler, /GetTraySummaryAsync/);
    assert.match(nativeSampler, /GetTraySummaryAsync[\s\S]*?PeekQuickLook\(\)\?\.Quota/);
    assert.match(
      trayIcon,
      /GetTraySummaryAsync\(\s*_disposeCancellation\.Token\s*\)/s,
    );
    assert.match(
      nativeTelemetry,
      /public void ShowAndActivate\(\)[\s\S]*?UpdateRefreshInterval\(\);\s*_ = RefreshAsync\(\);/,
    );
    assert.match(
      nativeTelemetry,
      /private void OnLoaded[\s\S]*?_refreshTimer\.Start\(\);\s*_ = RefreshAsync\(\);/,
    );
    assert.match(
      nativeTelemetry,
      /private void OnWindowStateChanged[\s\S]*?WindowState != WindowState\.Minimized[\s\S]*?_ = RefreshAsync\(\);/,
    );
    assert.match(
      nativeTelemetry,
      /private void OnRefreshTimerTick[\s\S]*?_ = RefreshAsync\(\);/,
    );
    assert.match(nativeTelemetry, /settings\.IdleRefreshMilliseconds/);
    assert.match(nativeTelemetry, /settings\.HiddenRefreshMilliseconds/);
    assert.match(trayIcon, /NativeTelemetrySampler/);
    assert.match(
      trayIcon,
      /MinimumActiveRefreshInterval\s*=\s*TimeSpan\.FromSeconds\(5\)/,
    );
    assert.match(trayIcon, /_hasActiveSessions[\s\S]*IdleRefreshMilliseconds/);
  }],
  ["dashboard shutdown cancels its own event streams before Kestrel drains", () => {
    assert.match(host, /_dashboardLifetimeCancellation/);
    assert.match(
      host,
      /CreateLinkedTokenSource\(\s*context\.RequestAborted,\s*dashboardLifetimeCancellation\s*\)/s,
    );
    assert.match(host, /ShutdownTimeout\s*=\s*TimeSpan\.FromSeconds\(2\)/);
  }],
  ["exit cleanup is best-effort and always reaches application shutdown", () => {
    assert.match(app, /RunCleanupStepAsync/);
    assert.match(app, /OpenTelemetry receiver cleanup failed/);
    const exitBody = app.slice(
      app.indexOf("public async Task ExitApplicationAsync"),
      app.indexOf("public void HideWindowInsteadOfClosing"),
    );
    assert.ok(
      exitBody.indexOf("window.Close()")
        < exitBody.indexOf("\"Dashboard host cleanup failed\""),
      "WebView windows must close before the dashboard host drains connections.",
    );
    assert.match(exitBody, /new CancellationTokenSource\(TimeSpan\.FromSeconds\(7\)\)/);
    assert.match(exitBody, /_dashboardHost\.StopAsync\(stopCancellation\.Token\)/);
    assert.match(exitBody, /"Single-instance IPC cleanup failed"[\s\S]*ExitBackgroundTaskTimeout/);
    assert.match(exitBody, /"History backfill scheduler cleanup failed"[\s\S]*ExitBackgroundTaskTimeout/);
    assert.match(exitBody, /"Derived read-model refresh cleanup failed"[\s\S]*ExitBackgroundTaskTimeout/);
    const onExitBody = app.slice(
      app.indexOf("protected override void OnExit"),
      app.indexOf("private async Task RunCollectorAsync"),
    );
    assert.doesNotMatch(
      onExitBody,
      /if \(_historyBackfillTask is not null\)[\s\S]*_historyBackfillTask\.GetAwaiter\(\)\.GetResult\(\)/,
    );
    assert.match(onExitBody, /_historyBackfillTask is \{ IsCompleted: true \}/);
    assert.match(onExitBody, /if \(historyBackfillStopped\)[\s\S]*_historyBackfillSchedulingGate\.Dispose\(\)/);
    assert.match(app, /finally\s*\{[\s\S]*Shutdown\(/);
    assert.match(app, /Cleanup must continue even when the diagnostic log is unavailable/);
  }],
  ["advanced analytics expose exact flow runway and timezone-aware exports", () => {
    for (const [cardId, span] of [
      ["advanced-token-flow", 8],
      ["runway-analytics", 12],
      ["usage-reports", 12],
    ]) {
      assert.match(html, new RegExp(`data-card-id="${cardId}"`));
      assert.match(js, new RegExp(`"${cardId}": ${span}`));
      assert.match(js, new RegExp(`"${cardId}": "[^"]+"`));
    }
    assert.match(html, /id="advanced-flow-bucket"[\s\S]*?<option value="1">1 秒<\/option>/);
    assert.match(html, /<option value="5" selected>5 秒<\/option>/);
    assert.match(html, /<option value="86400">1 天<\/option>/);
    assert.match(html, /<option value="604800">7 天<\/option>/);
    assert.match(html, /<option value="custom">自定义时间<\/option>/);
    assert.match(html, /id="advanced-flow-custom-from" type="datetime-local"/);
    assert.match(html, /id="advanced-flow-custom-to" type="datetime-local"/);
    assert.match(js, /parameters\.set\("from", custom\.from\.toISOString\(\)\)/);
    assert.match(js, /parameters\.set\("to", custom\.to\.toISOString\(\)\)/);
    for (const dimension of ["session", "project", "model", "tool", "agent"]) {
      assert.match(html, new RegExp(`<option value="${dimension}">`));
    }
    assert.match(js, /\/api\/v1\/analytics\/token-flow\?\$\{parameters\}/);
    assert.match(js, /tokenFlowBreaksContinuity\(point\)[\s\S]*?flush\(\)/);
    assert.match(js, /coverage\.filledGapPointCount/);
    assert.match(js, /advancedAnalyticsProvenanceLabel/);
    assert.match(js, /Object\.freeze\(\[1,\s*5,\s*15,\s*30,\s*60\]\)/);
    assert.match(js, /quota_window_has_reset: "已过预计重置时间，等待读取新周期。"/);
    assert.doesNotMatch(js, /mode\.estimatedMinutesRemaining|mode\.estimatedExhaustedAt/);
    assert.match(providers,/officialCapacityRead\(/);
    assert.doesNotMatch(js,/context\.estimatedMinutesRemaining|interval\.minutesLow|interval\.minutesHigh/);
    assert.match(js, /session_filter_required: "输入会话 ID/);
    for (const period of ["day", "week", "month", "total"]) {
      assert.match(html, new RegExp(`<option value="${period}"`));
    }
    assert.match(js, /tz: localZone\(\)/);
    assert.doesNotMatch(js, /tzOffsetMinutes:/);
    assert.match(js, /to\.setDate\(to\.getDate\(\) \+ 1\)/);
    assert.doesNotMatch(html, /Credits 估算/);
    assert.doesNotMatch(js, /advancedAnalyticsCreditAmount|advancedAnalyticsCostSourceLabel/);
    assert.match(html, /<th>推理输出<\/th><th>总量<\/th><th>数据覆盖<\/th>/);
    assert.match(html, /id="usage-report-json"/);
    assert.match(html, /id="usage-report-csv"/);
    assert.equal(
      [...html.matchAll(/<option value="projectId">项目\/仓库 ID<\/option>/g)].length,
      2,
    );
    assert.match(js, /format=csv/);
    assert.match(js, /const revision = \+\+state\.usageReportRevision/);
    assert.match(js, /if \(revision !== state\.usageReportRevision\) return/);
    assert.match(
      js,
      /state\.usageReport = report;\s*state\.usageReportPath = path;/s,
    );
    assert.match(js, /const reportReady = Boolean\(/);
    assert.match(js, /jsonButton\.disabled = !reportReady/);
    assert.match(js, /csvButton\.disabled = !reportReady/);
    assert.match(js, /const committedPath = state\.usageReportPath/);
    assert.match(host, /"\/api\/v1\/analytics\/token-flow"/);
    assert.match(host, /"\/api\/v1\/analytics\/runway"/);
    assert.match(host, /"\/api\/v1\/reports\/usage"/);
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\[data-card-id="quota"\],[^{}]*\{\s*display:\s*block/s,
    );
    assert.match(
      css,
      /body\[data-view="compact"\]\s+\[data-card-id="runway-analytics"\]\s*\{[^}]*display:\s*block/s,
    );
    assert.match(js, /view === "overlay"/);
    assert.match(js, /view === "compact" && cardId !== "runway-analytics"/);
    assert.match(js, /getComputedStyle\(card\)\.display !== "none"/);
    assert.match(js, /seriesLimit:\s*state\.advancedFlowGroupBy === "none" \? "1" : "6"/);
    assert.match(html, /id="advanced-flow-crosshair"/);
    assert.match(html, /id="advanced-flow-tooltip"[^>]*role="status"/);
    assert.match(html, /id="advanced-flow-chart"[^>]*tabindex="0"/s);
    assert.match(html, /id="advanced-flow-unknown-tail"[^>]*hidden/);
    assert.match(html, /id="advanced-flow-unknown-tail-label"[^>]*hidden/);
    assert.match(js, /曲线在此停止，不拟合且不补零/);
    assert.match(
      js,
      /const trailingUnknown = tokenFlowTrailingUnknown\([\s\S]*flowPoints,[\s\S]*actualBucket \* 1000/,
    );
    assert.match(
      js,
      /accessibleSummary\.textContent = hasContinuousCoverage[\s\S]*trailingUnknownDescription/,
    );
    assert.match(js, /"ArrowLeft"/);
    assert.match(js, /"ArrowRight"/);
    assert.match(js, /lowGranularity/);
    assert.match(js, /当前粒度较低/);
    assert.match(
      js,
      /function scheduleVisibleAnalysisRefresh\(delayMilliseconds = 1200\)[\s\S]*advancedAnalyticsCardIsVisible\("usage-reports"\)[\s\S]*void refreshUsageReport\(\)/,
    );
    assert.match(
      js,
      /function advancedAnalyticsScheduleRefresh\(\)[\s\S]*const quotaVisible = advancedAnalyticsCardIsVisible\("quota-history"\)[\s\S]*if \(quotaVisible\) void refreshQuotaHistory\(\)/,
      "Visible quota history must share the bounded analytics refresh cadence.",
    );
    assert.match(js, /state\.advancedFlowRequestKey = flowPath/);
    assert.match(js, /state\.advancedFlowLastSuccess = new Date\(\)/);
    assert.match(js, /state\.runwayRequestKey = runwayPath/);
    assert.match(js, /state\.runwayLastSuccess = new Date\(\)/);
    assert.match(
      js,
      /if \(state\.advancedFlowError && !snapshot\)[\s\S]*paths\.innerHTML = ""/,
      "A transient refresh failure must clear the Token path only when no last-good snapshot exists.",
    );
    assert.match(js, /刷新失败 · 显示上次有效曲线/);
    assert.match(js, /刷新失败 · 上次成功/);
    assert.match(
      js,
      /if \(state\.runwayError && !snapshot\)[\s\S]*renderQuotaRates\(null\)/,
      "A failed speed read clears observations only if no last-good snapshot exists.",
    );
    assert.match(js, /正在更新 · 显示上一范围/);
    assert.match(js, /\$\("#usage-report-form"\)\.addEventListener\("submit"/);
    assert.match(html, /首次打开会自动生成近 30 天报表/);
    assert.match(
      css,
      /@media\s*\(max-width:\s*420px\)[\s\S]*?\.advanced-control-grid,[\s\S]*?grid-template-columns:\s*1fr/s,
    );
  }],
  ["task semantics credits quota history and Chinese presentation stay coherent", () => {
    assert.doesNotMatch(html, /class="eyebrow"/);
    assert.doesNotMatch(html, />[^<]*\bRunway\b[^<]*</);
    assert.match(html, /每行是一项当前可见任务/);
    assert.match(html, /继承上下文不重复计量/);
    assert.match(html, /已归档与不可见活动/);
    assert.match(html, /“项目”指任务实际工作的文件夹或 Git 仓库，不是任务名称/);
    assert.doesNotMatch(html, /任务启动热力图/);
    assert.match(js, /后台活动（已折叠明细）/);
    assert.match(js, /Token 未被删除/);
    assert.match(js, /auxiliarySessionCount/);
    assert.doesNotMatch(html, /data-capacity-metric="valuation"/);
    assert.match(html, /data-card-id="quota-history"/);
    assert.match(html, /id="quota-history-chart"/);
    assert.match(html, /id="quota-history-range"/);
    assert.match(html, /<option value="1">最近 1 天<\/option>/);
    assert.match(html, /<option value="7">最近 7 天<\/option>/);
    assert.match(html, /<option value="custom">自定义日期<\/option>/);
    assert.match(html, /id="quota-history-custom-range"[^>]*hidden/);
    assert.match(html, /id="quota-history-custom-from" type="date"/);
    assert.match(html, /id="quota-history-custom-to" type="date"/);
    assert.match(js, /\/api\/v1\/quota\/history\?days=/);
    assert.match(host, /"\/api\/v1\/quota\/history"/);
    assert.match(js, /resetEvents/);
    assert.match(html, /观测到的额度重置/);
    assert.match(js, /function quotaHistoryRangeSelection\(\)/);
    assert.match(js, /function quotaHistoryLinearPathData\(points\)/);
    assert.match(js, /function quotaHistorySegmentedPathData\(points\)/);
    assert.match(js, /sample\?\.breakBefore === true/);
    assert.match(js, /quotaHistorySegmentedPathData\(displayPlotted\)/);
    assert.match(js, /state\.quotaHistoryPlot = plotted/);
    assert.match(js, /quotaHistoryDisplayBudget\(chartWidth, start, end\)/);
    assert.match(js, /quotaHistoryClusterResetEvents\(/);
    assert.match(js, /个历史读数/);
    assert.doesNotMatch(js, /个原始分钟样本/);
    assert.match(js, /个展示点/);
    assert.match(js, /data \+= ` L/);
    assert.doesNotMatch(js, /function quotaHistoryLinearPathData[\s\S]*data \+= ` C/);
    assert.equal((html.match(/class="quota-history-line"/g) || []).length, 1);
    assert.equal((html.match(/class="quota-history-single-sample"/g) || []).length, 1);
    assert.match(
      js,
      /const singletonDisplaySegments = quotaHistorySplitSegments\(displayPlotted\)[\s\S]*\.filter\(segment => segment\.length === 1\)[\s\S]*singleSampleLayer\.innerHTML = singletonDisplaySegments[\s\S]*<circle/,
    );
    assert.match(css, /\.quota-history-line\s*\{[^}]*filter:\s*none/s);
    assert.doesNotMatch(css, /\.quota-history-line\s*\{[^}]*drop-shadow/s);
    assert.match(js, /quotaHistoryRangeKey:\s*state\.quotaHistoryRangeKey/);
    assert.match(html, /class="quota-reset-points"/);
    assert.doesNotMatch(js, /<circle cx="0" cy=/);
    assert.match(
      css,
      /\.quota-history-point\s*\{[^}]*width:\s*9px[^}]*height:\s*9px[^}]*aspect-ratio:\s*1\s*\/\s*1[^}]*border-radius:\s*999px/s,
    );
    assert.match(
      css,
      /\.quota-reset-point\s*\{[^}]*width:\s*8px[^}]*height:\s*8px[^}]*aspect-ratio:\s*1\s*\/\s*1[^}]*border-radius:\s*999px/s,
    );
    assert.match(js, /recent: "近 1 小时", intermittent: "近 12 小时"/);
    assert.match(js, /sourceMetric === "officialTrend60m" && mode\.horizonMinutes === 60/);
    assert.match(js, /sourceMetric === "officialTrend12h" && mode\.horizonMinutes === 720/);
    assert.doesNotMatch(html, /<span>持续全速使用<\/span>/);
    assert.match(html, /<option value="session" selected>主任务<\/option>/);
    assert.match(js, /function advancedAnalyticsCollapseTechnicalReportRows/);
    assert.match(js, /下载保留原始分组/);
    assert.doesNotMatch(html, />PREVIEW</);
  }],
  ["restoring a layout with only quota history visible starts its data and timer", () => {
    const start = js.indexOf("function placeCards(layout)");
    const end = js.indexOf("function normalizeLayoutCardOrder", start);
    let quotaVisible = false;
    let quotaReads = 0;
    let flowReads = 0;
    let timerStarts = 0;
    const card = { dataset: { cardId: "quota-history" }, classList: { toggle: (_name, hidden) => { quotaVisible = !hidden; } } };
    const context = {
      state: { settings: {} },
      activeLayout: () => ({ cardOrder: [], hiddenCards: [] }),
      dashboardCardIsVisible: () => false,
      advancedAnalyticsVisibleCards: () => ({ flow: false, runway: false }),
      advancedAnalyticsCardIsVisible: cardId => cardId === "quota-history" && quotaVisible,
      normalizeLayoutCardOrder: () => [],
      $: selector => selector === "#dashboard-grid" ? {} : null,
      $$: () => [card],
      setLayoutCardHeight: () => {}, renderCardVisibilitySettings: () => {},
      updateLayoutSizeControls: () => {}, updateLayoutPresetButtons: () => {}, scheduleLayoutAutoArrange: () => {},
      advancedAnalyticsScheduleRefresh: () => { timerStarts++; },
      refreshAdvancedAnalytics: () => { flowReads++; }, refreshQuotaHistory: () => { quotaReads++; },
    };
    runInNewContext(`${js.slice(start, end)}\napplySavedLayout();`, context);
    assert.equal(quotaReads, 1, "A restored visible quota card must not wait for another SSE or user click before loading.");
    assert.equal(timerStarts, 1, "A quota-only layout must restore its refresh timer.");
    assert.equal(flowReads, 0, "Showing quota history cannot scan hidden token-flow analytics.");
    runInNewContext("applySavedLayout();", context);
    assert.equal(quotaReads, 1, "Reapplying an unchanged layout must not duplicate the quota request.");
  }],
  ["quota history keeps account and provenance series visually disconnected", () => {
    const start = js.indexOf("function quotaHistoryLinearPathData(points)");
    const end = js.indexOf("\nfunction clearQuotaHistoryHover", start);
    assert.ok(start >= 0 && end > start, "Quota history path helpers could not be isolated.");
    const context = { result: null };
    runInNewContext(
      `${js.slice(start, end)}
      result = quotaHistorySegmentedPathData([
        { x: 0, y: 10, source: { seriesKey: "account-a" } },
        { x: 10, y: 20, source: { seriesKey: "account-a" } },
        { x: 20, y: 90, source: { seriesKey: "account-b", breakBefore: true } },
        { x: 30, y: 80, source: { seriesKey: "account-b" } },
        { x: 40, y: 30, source: { source: "local", provenance: "legacy" } },
        { x: 50, y: 40, source: { source: "official", provenance: "live" } },
      ]);`,
      context,
    );
    assert.equal((context.result.match(/M/g) || []).length, 4);
    assert.doesNotMatch(context.result, /C/);
    assert.match(context.result, /L10\.00,20\.00/);

    const selectionContext = { result: null };
    runInNewContext(
      `${js.slice(start, end)}
      const scoped = quotaHistorySelectPreferredSeries([
        { time: 1, source: "codex_app_server_v2", seriesKey: "account-a" },
        { time: 2, source: "codex_app_server_v2", seriesKey: "account-a" },
        { time: 3, source: "codex_app_server_v2", seriesKey: null, provenance: "legacy_current_v12" },
      ]);
      const unscopedOnly = quotaHistorySelectPreferredSeries([
        { time: 1, source: "codex_app_server_v2", seriesKey: null },
        { time: 2, source: "codex_app_server_v2", seriesKey: null },
      ]);
      const localOnly = quotaHistorySelectPreferredSeries([
        { time: 1, source: "codex_jsonl", seriesKey: "local-a" },
      ]);
      result = {
        scopedCount: scoped.length,
        scopedKey: scoped.at(-1)?.seriesKey,
        scopedLatestTime: scoped.at(-1)?.time,
        unscopedOnlyCount: unscopedOnly.length,
        localOnlyCount: localOnly.length,
      };`,
      selectionContext,
    );
    assert.deepEqual(
      JSON.parse(JSON.stringify(selectionContext.result)),
      {
        scopedCount: 2,
        scopedKey: "account-a",
        scopedLatestTime: 2,
        unscopedOnlyCount: 2,
        localOnlyCount: 0,
      },
    );
  }],
  ["quota history adapts visible geometry without weakening raw hover or reset meaning", () => {
    const start = js.indexOf("function quotaHistoryLinearPathData(points)");
    const end = js.indexOf("\nfunction clearQuotaHistoryHover", start);
    assert.ok(start >= 0 && end > start, "Quota history display helpers could not be isolated.");
    const context = { result: null };
    runInNewContext(
      `${js.slice(start, end)}
      const raw = Array.from({ length: 1500 }, (_, index) => ({
        x: index,
        y: index === 240 ? 0 : index === 510 ? 100 : 50,
        time: index,
        source: {
          seriesKey: index < 750 ? "account-a" : "account-b",
          breakBefore: index === 750,
        },
      }));
      const displayed = quotaHistoryDisplayPoints(raw, 200);
      const resets = Array.from({ length: 200 }, (_, index) => ({ time: index * 1000 }));
      const clusters = quotaHistoryClusterResetEvents(resets, 0, 200000, 360);
      result = {
        rawCount: raw.length,
        displayCount: displayed.length,
        keepsFirst: displayed[0] === raw[0],
        keepsLast: displayed.at(-1) === raw.at(-1),
        keepsPeak: displayed.includes(raw[240]),
        keepsTrough: displayed.includes(raw[510]),
        keepsBreak: displayed.includes(raw[750]),
        segmentCount: (quotaHistorySegmentedPathData(displayed).match(/M/g) || []).length,
        clusterCount: clusters.length,
        clusteredResetCount: clusters.reduce((sum, item) => sum + item.count, 0),
        oneDayBudget: quotaHistoryDisplayBudget(900, 0, 86400000),
        ninetyDayBudget: quotaHistoryDisplayBudget(900, 0, 90 * 86400000),
      };`,
      context,
    );
    const result = JSON.parse(JSON.stringify(context.result));
    assert.equal(result.rawCount, 1500);
    assert.ok(result.displayCount <= 204 && result.displayCount >= 50);
    assert.equal(result.keepsFirst, true);
    assert.equal(result.keepsLast, true);
    assert.equal(result.keepsPeak, true);
    assert.equal(result.keepsTrough, true);
    assert.equal(result.keepsBreak, true);
    assert.equal(result.segmentCount, 2);
    assert.ok(result.clusterCount <= 10);
    assert.equal(result.clusteredResetCount, 200);
    assert.ok(result.oneDayBudget > result.ninetyDayBudget);
    assert.equal((html.match(/class="quota-history-point"/g) || []).length, 1);
    assert.match(js, /data-reset-count="\$\{cluster\.count\}"/);
    assert.match(js, /applySavedLayout\(\);[\s\S]*renderQuotaHistory\(\);/);
  }],
  ["quota history expands sparse available coverage and breaks at confirmed resets", () => {
    const start = js.indexOf("function quotaHistoryLinearPathData(points)");
    const end = js.indexOf("\nfunction clearQuotaHistoryHover", start);
    assert.ok(start >= 0 && end > start, "Quota history display helpers could not be isolated.");
    const context = { result: null, quotaHistoryHasGap };
    runInNewContext(
      `${js.slice(start, end)}
      const day = 86400000;
      const requestedStart = 0;
      const requestedEnd = 30 * day;
      const raw = [
        { time: 28.5 * day, remainingPercent: 20, source: "codex_app_server_v2", seriesKey: "account-a" },
        { time: 29 * day, remainingPercent: 10, source: "codex_app_server_v2", seriesKey: "account-a" },
        { time: 29.1 * day, remainingPercent: 96, source: "codex_app_server_v2", seriesKey: "account-a" },
        { time: 30 * day, remainingPercent: 80, source: "codex_app_server_v2", seriesKey: "account-a" },
      ];
      const display = quotaHistoryDisplayDomain(raw, requestedStart, requestedEnd);
      const plotted = raw.map(point => ({
        x: (point.time - display.start) / (display.end - display.start) * 900,
        y: 220 - point.remainingPercent / 100 * 206,
        time: point.time,
        source: point,
      }));
      const segmented = quotaHistoryBreakAtResets(plotted, [{ time: 29.05 * day }]);
      result = {
        narrowed: display.narrowed,
        durationDays: (display.end - display.start) / day,
        firstX: plotted[0].x,
        path: quotaHistorySegmentedPathData(segmented),
        resetBreak: segmented[2].source.breakBefore === true,
      };`,
      context,
    );
    const result = JSON.parse(JSON.stringify(context.result));
    assert.equal(result.narrowed, true);
    assert.ok(result.durationDays < 5);
    assert.ok(result.firstX < 150);
    assert.equal(result.resetBreak, true);
    assert.equal((result.path.match(/M/g) || []).length, 4, "All four observations are separated by more than an hour.");
    assert.doesNotMatch(result.path, /C/);
    assert.match(js, /可用跨度/);
  }],
  ["quota history bounds heavily interleaved account series without fragmenting paths", () => {
    const start = js.indexOf("function quotaHistoryLinearPathData(points)");
    const end = js.indexOf("\nfunction clearQuotaHistoryHover", start);
    assert.ok(start >= 0 && end > start, "Quota history display helpers could not be isolated.");
    const context = { result: null };
    runInNewContext(
      `${js.slice(start, end)}
      const raw = Array.from({ length: 4000 }, (_, index) => ({
        x: index,
        y: index === 200 ? 0 : index === 402 ? 100 : 50,
        time: index,
        source: {
          seriesKey: index % 2 === 0 ? "account-a" : "account-b",
          breakBefore: index === 3000,
        },
      }));
      const displayed = quotaHistoryDisplayPoints(raw, 180);
      const path = quotaHistorySegmentedPathData(displayed);
      result = {
        rawCount: raw.length,
        displayCount: displayed.length,
        segmentCount: (path.match(/M/g) || []).length,
        keepsFirst: displayed.includes(raw[0]),
        keepsLast: displayed.includes(raw.at(-1)),
        keepsTrough: displayed.includes(raw[200]),
        keepsPeak: displayed.includes(raw[402]),
        keepsBreak: displayed.includes(raw[3000]),
      };`,
      context,
    );
    const result = JSON.parse(JSON.stringify(context.result));
    assert.equal(result.rawCount, 4000);
    assert.ok(result.displayCount <= 180 && result.displayCount >= 50);
    assert.equal(result.segmentCount, 3);
    assert.equal(result.keepsFirst, true);
    assert.equal(result.keepsLast, true);
    assert.equal(result.keepsTrough, true);
    assert.equal(result.keepsPeak, true);
    assert.equal(result.keepsBreak, true);
    assert.match(js, /state\.quotaHistoryPlot = plotted/);
    assert.doesNotMatch(js, /state\.quotaHistoryPlot = displayPlotted/);
  }],
  ["quota history keeps every high-density break when a segment gets one display point", () => {
    const start = js.indexOf("function quotaHistoryLinearPathData(points)");
    const end = js.indexOf("\nfunction clearQuotaHistoryHover", start);
    assert.ok(start >= 0 && end > start, "Quota history display helpers could not be isolated.");
    const context = { result: null };
    runInNewContext(
      `${js.slice(start, end)}
      const raw = Array.from({ length: 100 }, (_, segment) => [
        {
          x: segment * 2,
          y: 30,
          time: segment * 2,
          source: { seriesKey: "account-a", breakBefore: segment > 0 },
        },
        {
          x: segment * 2 + 1,
          y: 40,
          time: segment * 2 + 1,
          source: { seriesKey: "account-a" },
        },
      ]).flat();
      const displayed = quotaHistoryDisplayPoints(raw, 180);
      const path = quotaHistorySegmentedPathData(displayed);
      const singletonSegments = quotaHistorySplitSegments(displayed)
        .filter(segment => segment.length === 1).length;
      result = {
        displayCount: displayed.length,
        segmentCount: (path.match(/M/g) || []).length,
        singletonSegments,
        curveCommands: (path.match(/[CQSTA]/g) || []).length,
      };`,
      context,
    );
    const result = JSON.parse(JSON.stringify(context.result));
    assert.equal(result.displayCount, 180);
    assert.equal(result.segmentCount, 100);
    assert.equal(result.singletonSegments, 20);
    assert.equal(result.curveCommands, 0);
  }],
  ["dashboard navigation targets visible stable sections on desktop and narrow screens", () => {
    assert.match(html, /<a href="#usage-summary-strip">总览<\/a>/);
    assert.match(html, /<a href="#realtime">实时<\/a>/);
    assert.match(
      html,
      /<section id="realtime" class="card chart-card span-6" data-card-id="history">/,
    );
    assert.match(html, /id="realtime-analysis"[^>]*data-card-id="advanced-token-flow"/);
    assert.match(
      css,
      /html\s*\{\s*scroll-padding-top:\s*calc\(var\(--topbar-height, 0px\) \+ 10px\)/,
    );
    assert.match(
      css,
      /@media\s*\(max-width:\s*480px\)[\s\S]*?\.dashboard-nav a,[\s\S]*?\.layout-edit-toggle,[\s\S]*?\.layout-auto-pack\s*\{[\s\S]*?min-height:\s*40px/,
    );
    assert.match(
      js,
      /new ResizeObserver\(\(\) => \{\s*const height = bar\.offsetHeight;[\s\S]*?"--topbar-height", height \+ "px"[\s\S]*?height > previousBarHeight[\s\S]*?previousBarHeight = height;[\s\S]*?\.observe\(bar\)/,
    );
    assert.match(html, /id="nav-toggle"[^>]*aria-controls="dashboard-nav"/);
    // Every reading shortcut retains a real destination even when data is absent.
    for (const id of ["claude-pools", "claude-recent-title", "claude-comparison", "claude-block", "t3-limits"]) {
      assert.ok(html.includes('href="#' + id + '"'), id);
      assert.equal(html.split('id="' + id + '"').length, 2, id + " must be unique");
    }
    assert.match(html, /href="#claude-pools">额度池<\/a>/);
    assert.match(html, /href="#claude-block">本机预算<\/a>/);
    assert.match(providers, /#t3-quota-link"\)\.hidden = supplier !== "google"/);
    assert.doesNotMatch(providers, /\.style\.scrollMarginTop/);
    assert.match(js, /menu\.hidden = narrow\.matches && !open/);
    assert.match(js, /target\.focus\(\{ preventScroll: true \}\);\s*section\.scrollIntoView/);
    assert.match(providers, /if \(crossSource\) picker\.setAttribute\("aria-current", "page"\)/);
    assert.match(providers, /current\.textContent !== scope/);
    assert.match(providers, /const previous = providerState\.provider;[\s\S]*refreshClaude\(\{ force: true, fromT3: previous === "t3" \}\)/);
    assert.match(
      css,
      /@media\s*\(max-width:\s*480px\)[\s\S]*?\.accounting-mode-switch button,[\s\S]*?\.history-custom-range input\s*\{\s*min-height:\s*36px/,
    );
    assert.match(
      css,
      /@media\s*\(max-width:\s*480px\)[\s\S]*?body\[data-view="full"\] small,[\s\S]*?\.runway-facts span\s*\{\s*font-size:\s*var\(--fs-caption\)/,
    );
  }],
  ["quota history range refresh is latest-wins and never relabels stale data", async () => {
    const start = js.indexOf("async function refreshQuotaHistory()");
    const end = js.indexOf("\nfunction initializeAdvancedAnalyticsControls", start);
    assert.ok(start >= 0 && end > start, "Quota history refresh could not be isolated.");
    const source = js.slice(start, end);
    const context = {
      state: {
        quotaHistory: { marker: "old" },
        quotaHistoryError: null,
        quotaHistoryLoading: false,
        quotaHistoryRequestRevision: 0,
        quotaHistorySnapshotRequestKey: "range:1:1",
        cacheProvenance: {},
      },
      lastGoodDashboardCache: { slices: {} },
      saveLastGoodDashboardSlice() {}, quotaAccountOfNow: () => null,
      token: "local-test-token",
      view: "full",
      selectedDays: 1,
      result: null,
    };
    await runInNewContext(
      `${source}
      (async () => {
        const resolvers = new Map();
        advancedAnalyticsCardIsVisible = () => true;
        quotaHistoryRangeSelection = () => ({ requestDays: selectedDays, label: selectedDays + " 天" });
        quotaHistorySelectionRequestKey = range => "range:" + selectedDays + ":" + range.requestDays;
        renderQuotaHistory = () => {};
        api = path => new Promise(resolve => resolvers.set(path, resolve));
        const first = refreshQuotaHistory();
        selectedDays = 7;
        const second = refreshQuotaHistory();
        resolvers.get("/api/v1/quota/history?days=7")({ marker: "latest" });
        await second;
        resolvers.get("/api/v1/quota/history?days=1")({ marker: "stale" });
        await first;
        result = {
          marker: state.quotaHistory?.marker,
          loading: state.quotaHistoryLoading,
          revision: state.quotaHistoryRequestRevision,
          snapshotRequestKey: state.quotaHistorySnapshotRequestKey,
        };
      })()`,
      context,
    );
    assert.deepEqual(
      { ...context.result },
      {
        marker: "latest",
        loading: false,
        revision: 2,
        snapshotRequestKey: "range:7:7",
      },
    );
    // UX35: a background re-read of the range already on screen keeps the
    // steady badge; a changed range still says the curve is the previous one.
    assert.doesNotMatch(js, /const refreshState = state\.quotaHistoryLoading/);
    assert.match(js, /const refreshState = kept\s*\? lastTimeLabel\([^;]{0,240}?: state\.quotaHistoryError\s*\?\s*"刷新失败 · 显示上次有效曲线"/);
    assert.match(js, /"正在更新 · 显示上一范围"/);
    assert.match(js, /if \(!snapshot\) \{\s*badge\.textContent = state\.quotaHistoryError \? "暂不可用"/);
    assert.match(js, /state\.quotaHistorySnapshotRequestKey = requestKey/);
    assert.match(js, /function quotaHistorySelectionRequestKey\(range\)/);
    assert.match(js, /当前曲线仍为上一范围/);
  }],
  ["usage report requests are latest-wins and commit payload with its export path", async () => {
    const start = js.indexOf("async function refreshUsageReport()");
    const end = js.indexOf(
      "function advancedAnalyticsCoverageLabel",
      start,
    );
    assert.ok(start >= 0 && end > start, "Usage report refresh could not be isolated.");
    const source = js.slice(start, end);
    const context = {
      state: {
        usageReport: null,
        usageReportError: null,
        usageReportPath: null,
        usageReportLoading: false,
        usageReportRevision: 0,
      },
      waitSteps: [],
      token: "local-test-token",
      result: null,
    };
    await runInNewContext(
      `${source}
      (async () => {
        const paths = ["report-a", "report-b"];
        let pathIndex = 0;
        const resolvers = new Map();
        advancedAnalyticsReportPath = () => paths[pathIndex++];
        renderAdvancedUsageReport = () => {};
        api = path => new Promise(resolve => resolvers.set(path, resolve));
        const first = refreshUsageReport();
        const second = refreshUsageReport();
        resolvers.get("report-b")({ marker: "latest" });
        await second;
        resolvers.get("report-a")({ marker: "stale" });
        await first;
        result = {
          marker: state.usageReport?.marker,
          path: state.usageReportPath,
          loading: state.usageReportLoading,
          revision: state.usageReportRevision,
        };
      })()`,
      context,
    );
    assert.deepEqual(
      { ...context.result },
      {
        marker: "latest",
        path: "report-b",
        loading: false,
        revision: 2,
      },
    );
  }],
  ["CSV export feedback survives the report rerender", async () => {
    const start = js.indexOf("async function advancedAnalyticsDownloadCsv()");
    const end = js.indexOf("function quotaHistoryWindowLabel", start);
    assert.ok(start >= 0 && end > start, "CSV export function could not be isolated.");
    const source = js.slice(start, end);
    const meta = { textContent: "" };
    const button = { disabled: false };
    const context = {
      state: {
        usageReportLoading: false,
        usageReportError: null,
        usageReport: { rows: [] },
        usageReportPath: "/api/v1/reports/usage?from=test",
      },
      token: "local-test-token",
      result: null,
      meta,
      button,
    };
    await runInNewContext(
      `${source}
      (async () => {
        $ = selector => selector === "#usage-report-csv" ? button : meta;
        fetch = async () => ({ ok: true, blob: async () => ({}) });
        advancedAnalyticsDownload = () => {};
        advancedAnalyticsDateValue = () => "2026-08-06";
        renderAdvancedUsageReport = () => { meta.textContent = "报表摘要"; button.disabled = false; };
        await advancedAnalyticsDownloadCsv();
        result = { message: meta.textContent, disabled: button.disabled };
      })()`,
      context,
    );
    assert.deepEqual(
      { ...context.result },
      { message: "CSV 已按当前过滤条件导出。", disabled: false },
    );
  }],
  ["content retention starts even when the large dashboard host stays lazy", () => {
    assert.match(
      app,
      /StartContentRetentionMaintenance\([\s\S]*TimeSpan\.FromMinutes\(2\)/,
    );
    assert.match(app, /EnsureDashboardStartedAsync/);
    assert.match(
      host,
      /public void StartContentRetentionMaintenance\(TimeSpan\? initialDelay = null\)/,
    );
    assert.match(host, /RunContentRetentionLoopAsync/);
  }],
  ["the Claude rescan button shows progress and reports what the full re-read found", () => {
    assert.match(html, /id="claude-rescan-status"[^>]*role="status"/);
    assert.match(
      providers,
      /button\.textContent = "正在扫描…"[\s\S]*api\(`\/api\/v1\/claude\/rescan\?account=[\s\S]*timeoutMilliseconds: rescanTimeoutMilliseconds[\s\S]*扫描完成：从头核对[\s\S]*refreshClaude\(\{ force: true \}\)/,
    );
    assert.match(providers, /没有发现遗漏，数据已是最新/);
    assert.match(providers, /finally \{\s*button\.disabled = false;\s*button\.textContent = label;/);
  }],
  ["Claude preserves the observed short and full-window rates without an ETA", () => {
    assert.match(providers,/近 15 分钟计价[\s\S]*?five\.costPerHour[\s\S]*?five\.windowCostPerHour/);
    assert.match(providers,/const hitAt = block\?\.limitHitAt/);
    assert.match(providers,/hitAt \? formatClock\(hitAt\)\+" 记录到触顶"/);
    assert.doesNotMatch(providers,/按本窗口内的平均速度估算|five\.hoursRemaining|five\.estimatedExhaustedAt/);
  }],
  ["unfinished backfill progress never rounds up to 100%", () => {
    const source = js.match(/function formatProgressPercent\(value\) \{[\s\S]*?\n\}/)?.[0];
    assert.ok(source, "formatProgressPercent is missing");
    const format = runInNewContext(`(${source.replace("function formatProgressPercent", "function")})`);
    assert.equal(format(99.99995), "99.9%");
    assert.equal(format(99.4), "99.4%");
    assert.equal(format(42.8), "42%");
    assert.equal(format(100), "100%");
    assert.match(js, /历史日志已扫描 \$\{formatProgressPercent\(backfillFacts\.progress\)\}/);
    assert.doesNotMatch(js, /历史日志已扫描 \$\{backfillFacts\.progress\.toFixed\(0\)\}%/);
  }],
  ["a newer instance's address opened in the same tab replaces the stored token", () => {
    assert.match(
      js,
      /addEventListener\("hashchange", \(\) => \{[\s\S]*?get\("token"\)[\s\S]*?sessionStorage\.setItem\("tokenscope-token", next\);\s*location\.reload\(\);/,
    );
  }],
  ["Claude retains observed limit hits but must not reuse them as personal budgets", () => {
    assert.match(providers, /recent\.map\(item => \{[\s\S]*?item\.limitHitAt \? "触顶"/);
    assert.match(providers, /five\.capacitySource === "budget" \? five\.usedPercent : null/);
    assert.doesNotMatch(providers, /limits\.cacheReadWeight|item\.capacityPercent|hits\.slice\(/);
  }],
  ["Claude history displays measured API equivalents and falls back to actual Token for unknown tariffs", () => {
    assert.match(providers, /historyInTokens = recent\.some\(item => item\.totalTokens > 0 && !item\.costUsd\)/);
    assert.match(providers, /historyInTokens \? item\.totalTokens : item\.costUsd/);
    assert.match(providers, /"按 Token" : "按 API 等价成本"/);
    assert.match(providers, /share\(item\) \/ scale \* 100/);
  }],
  ["the Claude timeline marks windows only where the edges stay readable", () => {
    assert.match(providers, /const markWindows = end - start <= 8 \* 24 \* 3600000;/);
    assert.match(providers, /\} else if \(markWindows\) \{/);
  }],
  ["the Claude timeline can frame the current five-hour window and marks window edges", () => {
    assert.match(html, /data-window="current" data-hours="5" data-bucket="5"[^>]*>本窗口</);
    assert.match(providers, /window: button\.dataset\.window === "current"/);
    assert.match(providers, /currentWindow \? "&window=current" : ""/);
    assert.match(providers, /const windowMode = timeline\.mode === "window";/);
    assert.match(providers, /class="claude-now"[\s\S]*class="claude-window-edge/);
  }],
];

let failures = 0;
for (const [name, run] of specs) {
  try {
    await run();
    console.log(`PASS ${name}`);
  } catch (error) {
    failures++;
    console.error(`FAIL ${name}`);
    console.error(error.message);
  }
}

console.log(`RESULT total=${specs.length} passed=${specs.length - failures} failed=${failures}`);
process.exitCode = failures ? 1 : 0;
